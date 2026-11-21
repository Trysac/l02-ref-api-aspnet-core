using System.Net;
using System.Text;
using Aforo.Infrastructure;
using Xunit;

namespace Aforo.UnitTests;

public sealed class SecurityTests
{
    private static readonly DateTime Now = new(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Tokens_round_trip_and_expire_on_business_time()
    {
        using var issuer = new TokenIssuer(null);
        var token = issuer.Issue("user-1", Now);
        Assert.Equal("user-1", await issuer.VerifyAsync(token, Now.AddMinutes(1)));
        Assert.Null(await issuer.VerifyAsync(token, Now.AddMinutes(16)));
        Assert.Null(await issuer.VerifyAsync(token[..^4] + "AAAA", Now));
        Assert.Null(await issuer.VerifyAsync("not.a.token", Now));
        using var other = new TokenIssuer(null);
        Assert.Null(await other.VerifyAsync(token, Now)); // another key
        Assert.NotNull(issuer.Jwks());
    }

    [Fact]
    public async Task Key_file_is_loaded_and_rejected_when_invalid()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, TokenIssuer.NewKeyPem(), TestContext.Current.CancellationToken);
            using var a = new TokenIssuer(path);
            using var b = new TokenIssuer(path);
            Assert.Equal(a.Kid, b.Kid);
            Assert.Equal("u", await b.VerifyAsync(a.Issue("u", Now), Now));
            await File.WriteAllTextAsync(path, "garbage", TestContext.Current.CancellationToken);
            Assert.ThrowsAny<Exception>(() => new TokenIssuer(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Passwords_hash_as_argon2id_phc()
    {
        var phc = PasswordHasher.Hash("correct horse battery");
        Assert.StartsWith("$argon2id$", phc, StringComparison.Ordinal);
        Assert.True(PasswordHasher.Verify(phc, "correct horse battery"));
        Assert.False(PasswordHasher.Verify(phc, "wrong"));
        Assert.False(PasswordHasher.Verify("$argon2id$garbage", "x"));
        Assert.False(PasswordHasher.Verify("plain", "x"));
    }

    [Fact]
    public void Signer_rejects_tampering_and_loose_base64()
    {
        var signer = new Signer(Encoding.UTF8.GetBytes(new string('k', 32)));
        var value = signer.Sign("payload"u8.ToArray());
        Assert.Equal("payload", Encoding.UTF8.GetString(signer.Verify(value)!));
        Assert.Null(signer.Verify(value + "x"));
        Assert.Null(signer.Verify(value.Replace('.', '!')));
        Assert.Null(signer.Verify(null));
        Assert.Null(signer.Verify("only-one-part"));
        Assert.Null(new Signer(Encoding.UTF8.GetBytes(new string('j', 32))).Verify(value));
        var random = new Signer(null); // a per-process random key
        Assert.NotNull(random.Verify(random.Sign([1, 2, 3])));
    }

    [Fact]
    public void Secret_box_seals_and_fails_closed_with_another_key()
    {
        var box = new SecretBox(new string('a', 40));
        var sealedSecret = box.Seal("whsec_abc");
        Assert.Equal("whsec_abc", box.Open(sealedSecret));
        Assert.Null(new SecretBox(new string('b', 40)).Open(sealedSecret));
        Assert.Null(box.Open([1, 2, 3]));
        var ephemeral = new SecretBox(null);
        Assert.Equal("x", ephemeral.Open(ephemeral.Seal("x")));
    }

    [Fact]
    public void Webhook_signature_is_hmac_of_timestamp_and_body()
    {
        var sig = Crypto.WebhookSignature("whsec_k", 1700000000, "{}"u8.ToArray());
        Assert.Matches("^t=1700000000,v1=[0-9a-f]{64}$", sig);
        Assert.NotEqual(sig, Crypto.WebhookSignature("whsec_other", 1700000000, "{}"u8.ToArray()));
        Assert.Equal(64, Crypto.Sha256Hex("x").Length);
        Assert.Equal(32, Crypto.RandomHex(16).Length);
        Assert.DoesNotContain('=', Crypto.RandomToken(32));
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("224.0.0.1", false)]
    public void Only_global_addresses_are_allowed(string ip, bool global) =>
        Assert.Equal(global, Crypto.GlobalIp(IPAddress.Parse(ip)));

    [Fact]
    public async Task Public_https_guard_resolves_and_checks_every_address()
    {
        var ct = TestContext.Current.CancellationToken;
        Task<IPAddress[]> Resolve(string host, CancellationToken _) => Task.FromResult(host switch
        {
            "public.example" => new[] { IPAddress.Parse("93.184.216.34") },
            "mixed.example" => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.1")],
            "none.example" => [],
            _ => throw new System.Net.Sockets.SocketException(11001),
        });
        Assert.True(await Crypto.PublicHttpsAsync("https://public.example/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("http://public.example/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("https://mixed.example/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("https://none.example/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("https://unknown.example/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("https://127.0.0.1/hook", Resolve, ct));
        Assert.True(await Crypto.PublicHttpsAsync("https://8.8.8.8/hook", Resolve, ct));
        Assert.False(await Crypto.PublicHttpsAsync("not a url", Resolve, ct));
    }
}
