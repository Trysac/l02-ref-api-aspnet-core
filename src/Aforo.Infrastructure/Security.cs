using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Aforo.Infrastructure;

/// <summary>
/// ES256 access tokens with one P-256 key (spec §3.2). Validation pins the algorithm, the kid and
/// the business clock, and rejects headers that let a token point at its own key.
/// </summary>
public sealed class TokenIssuer : IDisposable
{
    public static readonly TimeSpan AccessTtl = TimeSpan.FromMinutes(15);
    private static readonly string[] ForbiddenHeaders = ["jwk", "jku", "x5u", "x5c", "crit"];
    private readonly ECDsa key;
    private readonly ECDsaSecurityKey securityKey;
    private readonly JsonWebTokenHandler handler = new() { MapInboundClaims = false };

    public TokenIssuer(string? pemPath)
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (!string.IsNullOrEmpty(pemPath))
        {
            key.ImportFromPem(File.ReadAllText(pemPath));
            if (key.KeySize != 256)
            {
                throw new InvalidOperationException("AFORO_JWT_PRIVATE_KEY_FILE: the key must be P-256");
            }
        }
        var spki = key.ExportSubjectPublicKeyInfo();
        Kid = Convert.ToHexStringLower(SHA256.HashData(spki))[..16];
        securityKey = new ECDsaSecurityKey(key) { KeyId = Kid };
    }

    public string Kid { get; }

    public string Issue(string userId, DateTime now)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object>
            {
                ["sub"] = userId,
                ["jti"] = Guid.NewGuid().ToString(),
            },
            IssuedAt = now,
            NotBefore = null,
            Expires = now + AccessTtl,
            SigningCredentials = new SigningCredentials(securityKey, SecurityAlgorithms.EcdsaSha256),
        };
        handler.SetDefaultTimesOnTokenCreation = false;
        return handler.CreateToken(descriptor);
    }

    /// <summary>The sub of a valid token checked against now (business clock); null otherwise.</summary>
    public async Task<string?> VerifyAsync(string token, DateTime now)
    {
        JsonWebToken parsed;
        try
        {
            parsed = new JsonWebToken(token);
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (parsed.Alg != SecurityAlgorithms.EcdsaSha256 || parsed.Kid != Kid ||
            ForbiddenHeaders.Any(h => parsed.TryGetHeaderValue<object>(h, out _)))
        {
            return null;
        }
        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = securityKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (_, expires, _, _) => expires is not null && expires.Value.ToUniversalTime() > now,
        }).ConfigureAwait(false);
        if (!result.IsValid)
        {
            return null;
        }
        var sub = result.Claims.TryGetValue("sub", out var s) ? s as string : null;
        return result.Claims.ContainsKey("jti") && !string.IsNullOrEmpty(sub) ? sub : null;
    }

    public object Jwks()
    {
        var p = key.ExportParameters(false);
        return new
        {
            keys = new[]
            {
                new { kty = "EC", kid = Kid, alg = "ES256", use = "sig", crv = "P-256", x = Base64Url.EncodeToString(p.Q.X), y = Base64Url.EncodeToString(p.Q.Y) },
            },
        };
    }

    /// <summary>A new P-256 private key as PKCS#8 PEM (aforo keygen).</summary>
    public static string NewKeyPem()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return k.ExportPkcs8PrivateKeyPem();
    }

    public void Dispose() => key.Dispose();
}

/// <summary>argon2id m = 19 MiB, t = 2, p = 1 (spec §3.2), PHC strings, capped concurrency.</summary>
public static class PasswordHasher
{
    private const int Memory = 19 * 1024;
    private const int Iterations = 2;
    private const int Lanes = 1;
    private static readonly SemaphoreSlim Slots = new(4, 4);

    private static byte[] Compute(string password, byte[] salt, int memory, int iterations, int lanes, int length)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memory,
            Iterations = iterations,
            DegreeOfParallelism = lanes,
        };
        return argon.GetBytes(length);
    }

    /// <summary>Request paths wait for a slot asynchronously, so a login burst never parks pool threads (review S2/C5).</summary>
    private static async Task<byte[]> DeriveAsync(string password, byte[] salt, int memory, int iterations, int lanes, int length, CancellationToken ct)
    {
        await Slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Compute(password, salt, memory, iterations, lanes, length);
        }
        finally
        {
            Slots.Release();
        }
    }

    private static string Phc(byte[] salt, byte[] hash) => string.Create(CultureInfo.InvariantCulture,
        $"$argon2id$v=19$m={Memory},t={Iterations},p={Lanes}${Convert.ToBase64String(salt).TrimEnd('=')}${Convert.ToBase64String(hash).TrimEnd('=')}");

    /// <summary>Synchronous form for start-up (the seed hash).</summary>
    public static string Hash(string password) => HashAsync(password, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<string> HashAsync(string password, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return Phc(salt, await DeriveAsync(password, salt, Memory, Iterations, Lanes, 32, ct).ConfigureAwait(false));
    }

    public static bool Verify(string phc, string password) => VerifyAsync(phc, password, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<bool> VerifyAsync(string phc, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(phc);
        var parts = phc.Split('$');
        if (parts.Length != 6 || parts[1] != "argon2id")
        {
            return false;
        }
        var settings = parts[3].Split(',').Select(kv => kv.Split('=')).Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0], kv => int.TryParse(kv[1], CultureInfo.InvariantCulture, out var n) ? n : -1, StringComparer.Ordinal);
        if (!settings.TryGetValue("m", out var m) || !settings.TryGetValue("t", out var t) || !settings.TryGetValue("p", out var p) || m <= 0 || t <= 0 || p <= 0)
        {
            return false;
        }
        byte[] salt, want;
        try
        {
            salt = Convert.FromBase64String(Pad(parts[4]));
            want = Convert.FromBase64String(Pad(parts[5]));
        }
        catch (FormatException)
        {
            return false;
        }
        if (want.Length is 0 or > 64)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(await DeriveAsync(password, salt, m, t, p, want.Length, ct).ConfigureAwait(false), want);
    }

    private static string Pad(string b64) => b64 + new string('=', (4 - (b64.Length % 4)) % 4);
}

/// <summary>
/// HMAC-SHA256 signed opaque strings (cursors, calendar tokens): base64url(payload).base64url(mac).
/// Decoding must re-encode to the input, so a prefix or a trailing character invalidates it.
/// </summary>
public sealed class Signer(byte[]? key)
{
    private readonly byte[] key = key ?? RandomNumberGenerator.GetBytes(32);

    public string Sign(byte[] payload) =>
        Base64Url.EncodeToString(payload) + "." + Base64Url.EncodeToString(HMACSHA256.HashData(key, payload));

    public byte[]? Verify(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        var dot = value.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return null;
        }
        var body = value[..dot];
        var sig = value[(dot + 1)..];
        try
        {
            var payload = Base64Url.DecodeFromChars(body);
            var mac = Base64Url.DecodeFromChars(sig);
            if (Base64Url.EncodeToString(payload) != body || Base64Url.EncodeToString(mac) != sig)
            {
                return null;
            }
            return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, payload), mac) ? payload : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>AES-256-GCM sealing of webhook secrets at rest (nonce || tag || ciphertext).</summary>
public sealed class SecretBox(string? material)
{
    private readonly byte[] key = string.IsNullOrEmpty(material)
        ? RandomNumberGenerator.GetBytes(32)
        : SHA256.HashData(Encoding.UTF8.GetBytes(material));

    public byte[] Seal(string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public string? Open(byte[] sealedSecret)
    {
        ArgumentNullException.ThrowIfNull(sealedSecret);
        if (sealedSecret.Length < 28)
        {
            return null;
        }
        var plain = new byte[sealedSecret.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(sealedSecret.AsSpan(0, 12), sealedSecret.AsSpan(28), sealedSecret.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}

/// <summary>Webhook signature, SSRF guard and small helpers (spec §3.6).</summary>
public static class Crypto
{
    public static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string RandomToken(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    public static string RandomHex(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>t=&lt;unix&gt;,v1=&lt;hex HMAC-SHA256(secret, "&lt;t&gt;.&lt;body&gt;")&gt;; the key is the whole secret.</summary>
    public static string WebhookSignature(string secret, long unix, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var message = Encoding.ASCII.GetBytes(unix.ToString(CultureInfo.InvariantCulture) + ".").Concat(body).ToArray();
        return string.Create(CultureInfo.InvariantCulture,
            $"t={unix},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message))}");
    }

    private static readonly (IPAddress Net, int Bits)[] NonGlobal =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
            "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "::/96", "::1/128", "::ffff:0:0/96", "::ffff:0:0:0/96", "64:ff9b::/96",
            "64:ff9b:1::/48", "100::/64", "2001::/32", "2001:db8::/32", "2002::/16", "fc00::/7", "fe80::/10",
            "fec0::/10", "ff00::/8",
        }.Select(c =>
        {
            var parts = c.Split('/');
            return (IPAddress.Parse(parts[0]), int.Parse(parts[1], CultureInfo.InvariantCulture));
        }),
    ];

    private static bool InNetwork(IPAddress ip, IPAddress net, int bits)
    {
        if (ip.AddressFamily != net.AddressFamily)
        {
            return false;
        }
        var a = ip.GetAddressBytes();
        var b = net.GetAddressBytes();
        for (var i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if ((a[i] & mask) != (b[i] & mask))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Globally routable unicast (IPv4-mapped addresses are judged as IPv4).</summary>
    public static bool GlobalIp(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }
        return !NonGlobal.Any(n => InNetwork(ip, n.Net, n.Bits));
    }

    /// <summary>An https URL whose every resolved address is global.</summary>
    public static async Task<bool> PublicHttpsAsync(string url, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(u.Host))
        {
            return false;
        }
        IPAddress[] addresses;
        if (IPAddress.TryParse(u.Host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                addresses = await resolve(u.DnsSafeHost, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
            {
                return false;
            }
        }
        return addresses.Length > 0 && addresses.All(GlobalIp);
    }

    public static Task<IPAddress[]> SystemResolve(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}
