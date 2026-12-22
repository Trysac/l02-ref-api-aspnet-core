using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Aforo.Api;

/// <summary>The business clock (spec §3.8): fixed in test mode, real otherwise.</summary>
public interface IClock
{
    DateTime Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime Now => DateTime.UtcNow;
}

public sealed class FixedClock(DateTime t) : IClock
{
    public DateTime Now { get; } = DateTime.SpecifyKind(t, DateTimeKind.Utc);
}

/// <summary>The R1 family settings (R1-comun §4) from the environment.</summary>
public sealed class Settings
{
    public string Addr { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 8080;
    public required string DbPath { get; init; }
    public string? JwtKeyFile { get; init; }
    public string? WebhookKey { get; init; }
    public bool TestMode { get; init; }
    public DateTime? ClockFixed { get; init; }
    public IReadOnlySet<string> TrustedProxies { get; init; } = new HashSet<string>();
    public string? OtlpEndpoint { get; init; }

    /// <summary>Readiness gate (ADR 0008): /readyz answers 503 until the warm-up has run. AFORO_WARMUP=false turns it off.</summary>
    public bool Warmup { get; init; } = true;

    /// <summary>SQL Server connections the warm-up opens, kept as the pool's minimum (AFORO_WARMUP_POOL, 0 to 100).</summary>
    public int WarmupPool { get; init; } = DefaultWarmupPool;

    public const int DefaultWarmupPool = 32;

    public IClock Clock() => ClockFixed is { } t ? new FixedClock(t) : new SystemClock();

    /// <summary>
    /// HMAC key of cursors and calendar tokens, derived (domain-separated) from the persistent key
    /// material so they survive restarts and work on every replica; random in bare test mode.
    /// </summary>
    public byte[]? SigningKey() =>
        string.IsNullOrEmpty(WebhookKey) ? null : SHA256.HashData(Encoding.UTF8.GetBytes("aforo-signer-v1:" + WebhookKey));

    private static string? EnvOrFile(Func<string, string?> env, string name)
    {
        var v = env(name);
        if (!string.IsNullOrEmpty(v))
        {
            return v;
        }
        var path = env(name + "_FILE");
        return !string.IsNullOrEmpty(path) && File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    private static bool Loopback(string host) =>
        host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>Canonical text of an address (IPv4-mapped IPv6 as IPv4), so proxies match however Kestrel binds (review S5).</summary>
    public static string NormalizeIp(string value) =>
        IPAddress.TryParse(value, out var a)
            ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString()
            : throw new InvalidOperationException($"AFORO_TRUSTED_PROXIES: '{value}' is not an IP address");

    public static Settings FromEnv(Func<string, string?>? getenv = null)
    {
        var env = getenv ?? Environment.GetEnvironmentVariable;
        var testMode = (env("AFORO_TEST_MODE") ?? "").ToLowerInvariant() is "true" or "1";
        var port = int.TryParse(env("AFORO_PORT"), CultureInfo.InvariantCulture, out var p) ? p : 8080;
        var db = env("AFORO_DB_URL") ?? "";
        if (db.StartsWith("sqlserver://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("AFORO_DB_URL: SQL Server takes an ADO.NET connection string (Server=...;Database=...)");
        }
        if (!Infrastructure.Store.IsSqlServerUrl(db))
        {
            db = db.Replace("sqlite://", "", StringComparison.Ordinal);
        }
        if (db.Length == 0)
        {
            db = Path.Combine(Path.GetTempPath(), $"aforo-l02-{port}.db");
        }
        DateTime? clock = null;
        if (env("AFORO_CLOCK_FIXED") is { Length: > 0 } raw)
        {
            if (!testMode)
            {
                Trace.TraceWarning("AFORO_CLOCK_FIXED is ignored without AFORO_TEST_MODE (spec §3.8)");
            }
            else if (!Domain.Timestamps.TryParse(raw, out var t))
            {
                throw new InvalidOperationException("AFORO_CLOCK_FIXED is not an RFC 3339 timestamp");
            }
            else
            {
                clock = t;
            }
        }
        var s = new Settings
        {
            Addr = env("AFORO_ADDR") ?? "127.0.0.1",
            Port = port,
            DbPath = db,
            JwtKeyFile = env("AFORO_JWT_PRIVATE_KEY_FILE"),
            WebhookKey = EnvOrFile(env, "AFORO_WEBHOOK_SECRET_KEY"),
            TestMode = testMode,
            ClockFixed = clock,
            TrustedProxies = (env("AFORO_TRUSTED_PROXIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(NormalizeIp).ToHashSet(StringComparer.Ordinal),
            OtlpEndpoint = env("OTEL_EXPORTER_OTLP_ENDPOINT"),
            Warmup = (env("AFORO_WARMUP") ?? "").ToLowerInvariant() is not ("false" or "0"),
            WarmupPool = env("AFORO_WARMUP_POOL") is { Length: > 0 } wp
                ? int.TryParse(wp, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 100
                    ? n : throw new InvalidOperationException("AFORO_WARMUP_POOL must be an integer from 0 to 100")
                : DefaultWarmupPool,
        };
        if (s.TestMode)
        {
            // Test mode hands out owner tokens without a password: never off loopback (spec §3.9),
            // unless AFORO_TEST_BIND_ANY opts in for an isolated container network (docker phase D2).
            if (Loopback(s.Addr))
            {
                return s;
            }
            if ((env("AFORO_TEST_BIND_ANY") ?? "").ToLowerInvariant() is "true" or "1")
            {
                Trace.TraceWarning("AFORO_TEST_BIND_ANY: test mode listens on {0}; only for an isolated network", s.Addr);
                return s;
            }
            throw new InvalidOperationException("AFORO_TEST_MODE requires a loopback AFORO_ADDR (or AFORO_TEST_BIND_ANY=true on an isolated network)");
        }
        if ((s.WebhookKey?.Length ?? 0) < 32)
        {
            throw new InvalidOperationException("AFORO_WEBHOOK_SECRET_KEY (or _FILE) of at least 32 characters is required outside test mode");
        }
        if (string.IsNullOrEmpty(s.JwtKeyFile))
        {
            throw new InvalidOperationException("AFORO_JWT_PRIVATE_KEY_FILE is required outside test mode (aforo keygen writes one)");
        }
        return s;
    }
}

/// <summary>Outcome of one rate-limited request.</summary>
public sealed record RateDecision(bool Allowed, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Fixed windows (60 s; 600 s for `invite`, spec 2.0) that start at the first hit and use real
/// elapsed time (spec §3.5), one per (policy, subject). In process: L02 runs one instance in local-lite.
/// </summary>
public sealed class RateLimiter
{
    private readonly ConcurrentDictionary<string, (long Start, int Used, int Window)> windows = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private long lastSweep = Stopwatch.GetTimestamp();

    /// <summary>Drops windows that have expired, at most once a minute (review S1/C6: bounded memory).</summary>
    private void Sweep(long now)
    {
        if (Stopwatch.GetElapsedTime(lastSweep, now).TotalSeconds < 60)
        {
            return;
        }
        lastSweep = now;
        foreach (var (key, w) in windows)
        {
            if (Stopwatch.GetElapsedTime(w.Start, now).TotalSeconds >= w.Window) // each window keeps its own length
            {
                windows.TryRemove(key, out _);
            }
        }
    }

    public int Count => windows.Count;

    /// <summary>The rate-limit subject for an address: IPv6 clients by /64, the usual per-host allocation (review S1).</summary>
    public static string Subject(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a))
        {
            return ip;
        }
        if (a.IsIPv4MappedToIPv6)
        {
            return a.MapToIPv4().ToString();
        }
        if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return a.ToString();
        }
        var bytes = a.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public RateDecision Hit(string policy, string subject, int quota, int windowSeconds = 60)
    {
        var now = Stopwatch.GetTimestamp();
        var key = policy + ":" + subject;
        int used;
        long start;
        bool allowed;
        lock (gate)
        {
            Sweep(now);
            (start, used) = windows.TryGetValue(key, out var w) ? (w.Start, w.Used) : (now, 0);
            if (Stopwatch.GetElapsedTime(start, now).TotalSeconds >= windowSeconds)
            {
                (start, used) = (now, 0);
            }
            allowed = used < quota;
            if (allowed)
            {
                used++;
            }
            windows[key] = (start, used, windowSeconds);
        }
        var reset = Math.Max(1, (int)Math.Ceiling(windowSeconds - Stopwatch.GetElapsedTime(start, now).TotalSeconds));
        var remaining = Math.Max(0, quota - used);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RateLimit-Policy"] = string.Create(CultureInfo.InvariantCulture, $"\"{policy}\";q={quota};w={windowSeconds}"),
            ["RateLimit"] = string.Create(CultureInfo.InvariantCulture, $"\"{policy}\";r={remaining};t={reset}"),
        };
        if (!allowed)
        {
            headers["Retry-After"] = reset.ToString(CultureInfo.InvariantCulture);
        }
        return new RateDecision(allowed, headers);
    }

    public void Clear() => windows.Clear();

    /// <summary>Drops one subject's window: the warm-up's own requests must not eat a user's quota (ADR 0008).</summary>
    public void Forget(string policy, string subject) => windows.TryRemove(policy + ":" + subject, out _);

    /// <summary>Two policies on one request (`user` and `invite`): both listed in each header (spec §3.5).</summary>
    public static RateDecision Merge(RateDecision first, RateDecision second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var headers = new Dictionary<string, string>(first.Headers, StringComparer.Ordinal);
        foreach (var name in new[] { "RateLimit-Policy", "RateLimit" })
        {
            headers[name] = first.Headers[name] + ", " + second.Headers[name];
        }
        if (second.Headers.TryGetValue("Retry-After", out var retry))
        {
            headers["Retry-After"] = retry;
        }
        return new RateDecision(first.Allowed && second.Allowed, headers);
    }
}
