using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aforo.Infrastructure;
using Microsoft.Extensions.Primitives;

namespace Aforo.Api;

/// <summary>One response of a use case.</summary>
public sealed record Reply(int Status, JsonNode? Body = null, byte[]? Raw = null, string? Media = null,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    public static Reply Ok(int status, JsonNode? body, params string[] headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < headers.Length; i += 2)
        {
            h[headers[i]] = headers[i + 1];
        }
        return new Reply(status, body, Headers: h);
    }
}

/// <summary>Per-request facts the use cases need.</summary>
public sealed partial class Req(HttpContext http, string traceId, string lang, string ip)
{
    public HttpContext Http { get; } = http;
    public string TraceId { get; } = traceId;
    public string Lang { get; } = lang;
    public string Ip { get; } = ip;
    public string? UserId { get; set; }
    public string Path => Http.Request.Path.Value ?? "";
    public CancellationToken Ct => Http.RequestAborted;
    public byte[] Body { get; set; } = [];
    public Dictionary<string, string> Query { get; } = http.Request.Query.ToDictionary(
        q => q.Key, q => q.Value.LastOrDefault() ?? "", StringComparer.Ordinal);

    private JsonNode? parsed;
    private bool parsedDone;

    public string Param(string name) => Http.GetRouteValue(name) as string ?? "";

    public string? Header(string name) =>
        Http.Request.Headers.TryGetValue(name, out var v) && v.Count > 0 ? string.Join(", ", v.ToArray()) : null;

    /// <summary>The parsed body, or 400 malformed-request (spec §3.1 step 4).</summary>
    public JsonNode? JsonBody()
    {
        if (!parsedDone)
        {
            try
            {
                parsed = JsonNode.Parse(Body, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false });
            }
            catch (JsonException)
            {
                throw new ProblemException("malformed-request", detail: "Body is not valid JSON");
            }
            parsedDone = true;
        }
        return parsed;
    }

    /// <summary>The body validated against a component schema (422 validation-failed).</summary>
    public JsonObject Validated(string schema)
    {
        var node = JsonBody();
        var errors = Validator.Errors(schema, node);
        if (errors.Count > 0)
        {
            throw new ProblemException("validation-failed", errors);
        }
        return node!.AsObject();
    }
}

/// <summary>A contract operation.</summary>
public sealed record ContractRoute(string Method, string Template, Func<AforoApp, Req, Task<Reply>> Handler,
    bool Auth = true, string? IpLimit = null, bool TestOnly = false, string? UserLimit = null);

/// <summary>Routing, precedence and response writing (spec §3.1, §3.5, §3.7).</summary>
public static partial class HttpPipeline
{
    public const int MaxBody = 64 * 1024;
    private static readonly Dictionary<string, int> IpQuota = new(StringComparer.Ordinal) { ["login"] = 10, ["register"] = 10, ["refresh"] = 30 };

    /// <summary>Extra per-user policies (quota, window in seconds): `invite` on addMember (spec 2.0, §3.5).</summary>
    public static readonly Dictionary<string, (int Quota, int Window)> UserQuota = new(StringComparer.Ordinal) { ["invite"] = (20, 600) };

    [GeneratedRegex("^[0-9a-f]{2}-([0-9a-f]{32})-([0-9a-f]{16})-[0-9a-f]{2}$")]
    private static partial Regex TraceParent();

    public static string TraceIdOf(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (Activity.Current is { } a && a.TraceId != default && a.Source.Name != "")
        {
            return a.TraceId.ToHexString();
        }
        var m = TraceParent().Match(http.Request.Headers["traceparent"].ToString().Trim().ToLowerInvariant());
        return m.Success && m.Groups[1].Value != new string('0', 32) ? m.Groups[1].Value : Crypto.RandomHex(16);
    }

    public static string ClientIp(HttpContext http, IReadOnlySet<string> trusted)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(trusted);
        var remote = http.Connection.RemoteIpAddress;
        var peer = remote is null ? "unknown" : (remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).ToString();
        var xff = http.Request.Headers["X-Forwarded-For"].ToString();
        if (!trusted.Contains(peer) || xff.Length == 0)
        {
            return peer;
        }
        foreach (var hop in xff.Split(',').Select(h => h.Trim()).Reverse())
        {
            if (!IPAddress.TryParse(hop, out var parsed))
            {
                return peer;
            }
            var canonical = (parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed).ToString();
            if (!trusted.Contains(canonical))
            {
                return canonical;
            }
        }
        return peer;
    }

    public static string RequestId(string? h) =>
        h is { Length: >= 1 and <= 128 } && h.All(c => c is >= ' ' and <= '~') ? h : Guid.NewGuid().ToString();

    public static Req NewReq(AforoApp app, HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(http);
        return new Req(http, TraceIdOf(http), ProblemCatalog.Negotiate(http.Request.Headers.AcceptLanguage), ClientIp(http, app.Settings.TrustedProxies));
    }

    public static Reply ProblemReply(AforoApp app, ProblemException p, Req r)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(r);
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Language"] = r.Lang };
        foreach (var (k, v) in p.Headers)
        {
            h[k] = v;
        }
        var status = app.Catalog.Status(p.Code);
        if (status == 401)
        {
            h["WWW-Authenticate"] = "Bearer";
        }
        return new Reply(status, Raw: app.Catalog.Render(p, r.Lang, r.Path, r.TraceId), Media: "application/problem+json", Headers: h);
    }

    /// <summary>The order of the oracle: 413, test-only 404, per-IP 429, 401, per-user 429 (`user`, then `invite`), use case.</summary>
    public static async Task Run(AforoApp app, ContractRoute route, HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(http);
        var started = Stopwatch.GetTimestamp();
        var r = NewReq(app, http);
        IReadOnlyDictionary<string, string> rate = new Dictionary<string, string>();
        Reply reply;
        try
        {
            if (http.Request.ContentLength > MaxBody)
            {
                throw new ProblemException("payload-too-large");
            }
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await http.Request.Body.ReadAsync(buffer, r.Ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buffer, 0, n);
                if (ms.Length > MaxBody)
                {
                    throw new ProblemException("payload-too-large");
                }
            }
            r.Body = ms.ToArray();
            if (route.TestOnly && !app.Settings.TestMode)
            {
                throw ProblemException.NotFound();
            }
            if (route.IpLimit is { } policy)
            {
                var d = app.Limiter.Hit(policy, RateLimiter.Subject(r.Ip), IpQuota[policy]);
                rate = d.Headers;
                if (!d.Allowed)
                {
                    throw new ProblemException("rate-limited");
                }
            }
            if (route.Auth)
            {
                await app.Authenticate(r).ConfigureAwait(false);
                var d = app.Limiter.Hit("user", r.UserId!, 120);
                rate = d.Headers;
                if (!d.Allowed)
                {
                    throw new ProblemException("rate-limited");
                }
                if (route.UserLimit is { } extra)
                {
                    // Spec 2.0 §3.1/§3.5: right after `user`, counted for every request whatever its outcome.
                    var (quota, window) = UserQuota[extra];
                    var both = RateLimiter.Merge(d, app.Limiter.Hit(extra, r.UserId!, quota, window));
                    rate = both.Headers;
                    if (!both.Allowed)
                    {
                        throw new ProblemException("rate-limited");
                    }
                }
            }
            reply = await route.Handler(app, r).ConfigureAwait(false);
        }
        catch (ProblemException p)
        {
            reply = ProblemReply(app, p, r);
        }
        catch (Exception e) when (e is not OperationCanceledException || !r.Ct.IsCancellationRequested)
        {
            app.Log.LogError(e, "unhandled error on {Method} {Path}", http.Request.Method, r.Path);
            reply = ProblemReply(app, new ProblemException("internal-error"), r);
        }
        var headers = new Dictionary<string, string>(reply.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in rate)
        {
            headers.TryAdd(k, v);
        }
        await Write(app, http, r, reply with { Headers = headers }, route.Template, started).ConfigureAwait(false);
    }

    public static async Task Write(AforoApp app, HttpContext http, Req r, Reply reply, string route, long started)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(reply);
        var res = http.Response;
        res.StatusCode = reply.Status;
        res.Headers["traceparent"] = $"00-{r.TraceId}-{Crypto.RandomHex(8)}-01";
        foreach (var (k, v) in reply.Headers ?? new Dictionary<string, string>())
        {
            res.Headers[k] = new StringValues(v);
        }
        app.Metrics.Request(http.Request.Method, route, reply.Status, Stopwatch.GetElapsedTime(started));
        if (reply.Status is 204 or 304)
        {
            return;
        }
        var body = reply.Raw ?? JsonSerializer.SerializeToUtf8Bytes(reply.Body, Json.Options);
        res.ContentType = reply.Media ?? "application/json";
        res.ContentLength = body.Length;
        if (!HttpMethods.IsHead(http.Request.Method))
        {
            await res.Body.WriteAsync(body, r.Ct).ConfigureAwait(false);
        }
    }

    /// <summary>Maps every template once; the method is dispatched here so undeclared methods get 405 with Allow.</summary>
    public static void MapContract(WebApplication web, AforoApp app, IReadOnlyList<ContractRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(web);
        ArgumentNullException.ThrowIfNull(routes);
        foreach (var group in routes.GroupBy(r => r.Template, StringComparer.Ordinal))
        {
            var byMethod = group.ToDictionary(r => r.Method, StringComparer.OrdinalIgnoreCase);
            if (byMethod.TryGetValue("GET", out var get))
            {
                byMethod.TryAdd("HEAD", get);
            }
            var allow = string.Join(", ", group.Select(r => r.Method).Order(StringComparer.Ordinal));
            web.Map(group.Key, (HttpContext http) => byMethod.TryGetValue(http.Request.Method, out var route)
                ? Run(app, route, http)
                : MethodNotAllowed(app, http, allow));
        }
    }

    public static Task MethodNotAllowed(AforoApp app, HttpContext http, string allow)
    {
        var r = NewReq(app, http);
        var reply = ProblemReply(app, new ProblemException("method-not-allowed",
            headers: new Dictionary<string, string>(StringComparer.Ordinal) { ["Allow"] = allow }), r);
        return Write(app, http, r, reply, "unmatched", Stopwatch.GetTimestamp());
    }

    public static Task NotFound(AforoApp app, HttpContext http)
    {
        var r = NewReq(app, http);
        return Write(app, http, r, ProblemReply(app, ProblemException.NotFound(), r), "unmatched", Stopwatch.GetTimestamp());
    }
}
