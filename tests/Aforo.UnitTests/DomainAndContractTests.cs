using System.Text.Json.Nodes;
using Aforo.Api;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Aforo.UnitTests;

public sealed class DomainAndContractTests
{
    private static readonly DateTime Now = new(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(10, false, 8, 0, 2, "confirmed")]
    [InlineData(10, false, 9, 0, 2, null)]
    [InlineData(10, true, 10, 0, 2, "waitlisted")]
    [InlineData(10, true, 10, 4, 2, null)]
    public void Decide_seats_waitlist_or_full(int cap, bool wl, int taken, int wlTaken, int seats, string? expected) =>
        Assert.Equal(expected, Rules.Decide(cap, wl, taken, wlTaken, seats));

    [Fact]
    public void Promotions_scan_fifo_and_skip_what_does_not_fit()
    {
        var queue = new[] { new Candidate("a", 2), new Candidate("b", 1) };
        Assert.Equal(["a", "b"], Rules.SelectPromotions(3, queue));
        Assert.Equal(["b"], Rules.SelectPromotions(1, queue)); // RN-06: a head that does not fit does not block
        Assert.Empty(Rules.SelectPromotions(0, queue));
        Assert.Equal(5, Rules.WaitlistCapacity(10, true));
        Assert.Equal(0, Rules.WaitlistCapacity(10, false));
    }

    [Fact]
    public void Windows_and_statuses()
    {
        Assert.Equal("finished", Rules.WireStatus(EventStatus.Published, Now.AddMinutes(-1), Now));
        Assert.Equal("published", Rules.WireStatus(EventStatus.Published, Now.AddMinutes(1), Now));
        Assert.True(Rules.Bookable(EventStatus.Published, Now.AddHours(1), Now));
        Assert.False(Rules.Bookable(EventStatus.Draft, Now.AddHours(1), Now));
        Assert.True(Rules.MemberCancellationOpen(Now, Now.AddHours(3), 120));
        Assert.False(Rules.MemberCancellationOpen(Now, Now.AddHours(1), 120));
        Assert.True(Rules.CheckInOpen(Now, Now.AddMinutes(20), Now.AddHours(2)));
        Assert.False(Rules.CheckInOpen(Now, Now.AddHours(2), Now.AddHours(3)));
        Assert.True(Rules.CancelledWithEvent(BookingStatus.Waitlisted));
        Assert.False(Rules.ActiveForUniqueness(BookingStatus.Cancelled));
    }

    [Fact]
    public void Timestamps_are_strict_rfc3339_utc()
    {
        Assert.Equal("2027-03-01T12:00:00Z", Timestamps.Format(Now));
        Assert.Equal("2027-03-01T12:00:00.250Z", Timestamps.Format(Now.AddMilliseconds(250)));
        Assert.True(Timestamps.TryParse("2027-03-01T07:00:00-05:00", out var t));
        Assert.Equal(Now, t);
        Assert.False(Timestamps.TryParse("2027-03-01 12:00", out _));
        Assert.False(Timestamps.TryParse(null, out _));
        Assert.Null(Timestamps.FormatNullable(null));
    }

    [Fact]
    public void Json_patch_diff_and_csv_escaping()
    {
        var before = JsonNode.Parse("""{"a":1,"b":{"c":2},"d":[1]}""");
        var after = JsonNode.Parse("""{"a":1,"b":{"c":3},"e":true,"d":[2]}""");
        var ops = JsonPatch.Diff(before, after).Select(o => o!["op"]!.GetValue<string>() + o["path"]!.GetValue<string>()).ToList();
        Assert.Contains("replace/b/c", ops);
        Assert.Contains("add/e", ops);
        Assert.Contains("replace/d", ops);
        Assert.Single(JsonPatch.Removal());
        Assert.Equal("'=SUM(A1)", Csv.EscapeCell("=SUM(A1)"));
        Assert.Equal("\"a,\"\"b\"\"\"", Csv.QuoteCell("a,\"b\""));
        Assert.StartsWith(Csv.Header, Csv.Render([["1", "x", "e", "1", "confirmed", "t", ""]]), StringComparison.Ordinal);
    }

    [Fact]
    public void Calendar_escapes_folds_and_renders_utc()
    {
        Assert.Equal("a\\, b\\; c\\\\ d\\n", Calendar.EscapeText("a, b; c\\ d\n"));
        var folded = Calendar.Fold(new string('x', 200)).ToList();
        Assert.True(folded.Count > 2);
        var ics = Calendar.Render("Org", [
            new FeedEvent("e1", "Toronto talk", "desc", Now.AddDays(1), Now.AddDays(1).AddHours(2), "Hall", Now),
            new FeedEvent("e2", "Madrid taller", null, Now.AddDays(2), Now.AddDays(2).AddHours(2), "Sala", Now),
            new FeedEvent("e3", "Lima", null, Now.AddDays(3), Now.AddDays(3).AddHours(2), "Sala", Now),
        ], Now);
        Assert.DoesNotContain("TZID", ics, StringComparison.Ordinal); // spec 1.1.0 (#15): UTC only
        Assert.DoesNotContain("BEGIN:VTIMEZONE", ics, StringComparison.Ordinal);
        Assert.Contains("\r\nDTSTART:20270302T120000Z\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("\r\n", ics, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://example.com/a?b=c", true)]
    [InlineData("https://Ï", false)]
    [InlineData("https://ex ample.com", false)]
    [InlineData("https://example.com/%zz", false)]
    [InlineData("mailto:a@b.c", false)]
    public void Uri_format_is_rfc3986(string value, bool ok) => Assert.Equal(ok, Validator.IsUri(value));

    [Fact]
    public void Validator_maps_keywords_to_field_errors()
    {
        static List<string> Errors(string schema, string json) =>
            [.. Validator.Errors(schema, JsonNode.Parse(json)).Select(e => e.Field + ":" + e.Key)];
        Assert.Empty(Errors("BookingCreate", """{"seats":2}"""));
        Assert.Contains("/seats:range", Errors("BookingCreate", """{"seats":9}"""));
        Assert.Contains("/seats:type", Errors("BookingCreate", """{"seats":"2"}"""));
        Assert.Contains("/seats:type", Errors("BookingCreate", """{"seats":1.5}"""));
        Assert.Contains("/seats:required", Errors("BookingCreate", "{}"));
        Assert.Contains("/extra:unknown", Errors("BookingCreate", """{"seats":1,"extra":1}"""));
        Assert.Contains("/slug:pattern", Errors("OrganizationCreate", """{"name":"x","slug":"Bad Slug"}"""));
        Assert.Contains("/name:length", Errors("OrganizationCreate", """{"name":"","slug":"ok"}"""));
        Assert.Contains("/email:format", Errors("RegisterRequest", """{"email":"nope","password":"long-enough-pw","displayName":"x"}"""));
        Assert.Contains("/events:length", Errors("WebhookSubscriptionCreate", """{"url":"https://a.example","events":[]}"""));
        Assert.Contains("/events:unique", Errors("WebhookSubscriptionCreate", """{"url":"https://a.example","events":["event.updated","event.updated"]}"""));
        Assert.Contains("/events/0:enum", Errors("WebhookSubscriptionCreate", """{"url":"https://a.example","events":["nope"]}"""));
        Assert.Contains(":type", Errors("BookingCreate", "[]"));
        Assert.Contains(":empty", Errors("EventUpdate", "{}"));
        Assert.Contains("/start:format", Errors("EventUpdate", """{"start":"yesterday"}"""));
    }

    [Fact]
    public void Embedded_contract_matches_the_pinned_spec()
    {
        Assert.Equal("2.0.0", Contract.OpenApi["info"]!["version"]!.GetValue<string>());
        Assert.NotEmpty(Contract.Problems);
        Assert.NotEmpty(Contract.LoadSeed().Events);
        var spec = Path.Combine(Root(), ".aforo-spec", "contract", "openapi.yaml");
        if (File.Exists(spec)) // the spec checkout is a CI prerequisite; the copy must not drift
        {
            Assert.Equal(File.ReadAllText(spec).ReplaceLineEndings(), Contract.ReadText("openapi.yaml").ReplaceLineEndings());
        }
        Assert.Equal(1L, Contract.YamlToJson("a: 1")!["a"]!.GetValue<long>());
        Assert.Equal(1.5, Contract.YamlToJson("a: 1.5")!["a"]!.GetValue<double>());
        Assert.True(Contract.YamlToJson("a: true")!["a"]!.GetValue<bool>());
        Assert.Null(Contract.YamlToJson("a: ~")!["a"]);
        Assert.Equal("1", Contract.YamlToJson("a: '1'")!["a"]!.GetValue<string>());
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Aforo.slnx")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        return dir;
    }

    [Fact]
    public void Settings_hardening_outside_test_mode()
    {
        static Settings From(params (string K, string V)[] env) =>
            Settings.FromEnv(k => env.FirstOrDefault(e => e.K == k).V);
        Assert.Throws<InvalidOperationException>(() => From());
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_WEBHOOK_SECRET_KEY", "short")));
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_WEBHOOK_SECRET_KEY", new string('k', 32))));
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_TEST_MODE", "true"), ("AFORO_ADDR", "0.0.0.0")));
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_TEST_MODE", "true"), ("AFORO_DB_URL", "sqlserver://x")));
        Assert.Equal("Server=db;Database=aforo", From(("AFORO_TEST_MODE", "true"), ("AFORO_DB_URL", "Server=db;Database=aforo")).DbPath);
        Assert.Equal("0.0.0.0", From(("AFORO_TEST_MODE", "true"), ("AFORO_ADDR", "0.0.0.0"), ("AFORO_TEST_BIND_ANY", "true")).Addr);
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_ADDR", "0.0.0.0"), ("AFORO_TEST_BIND_ANY", "true")));
        Assert.Throws<InvalidOperationException>(() => From(("AFORO_TEST_MODE", "true"), ("AFORO_CLOCK_FIXED", "soon")));
        var prod = From(("AFORO_WEBHOOK_SECRET_KEY", new string('k', 32)), ("AFORO_JWT_PRIVATE_KEY_FILE", "jwt.pem"),
            ("AFORO_CLOCK_FIXED", "2027-03-01T12:00:00Z"), ("AFORO_TRUSTED_PROXIES", "10.0.0.1, 10.0.0.2"));
        Assert.Null(prod.ClockFixed); // ignored without test mode
        Assert.IsType<SystemClock>(prod.Clock());
        Assert.Equal(2, prod.TrustedProxies.Count);
        Assert.NotNull(prod.SigningKey());
        var test = From(("AFORO_TEST_MODE", "1"), ("AFORO_CLOCK_FIXED", "2027-03-01T12:00:00Z"), ("AFORO_DB_URL", "sqlite://x.db"));
        Assert.Equal(Now, test.Clock().Now);
        Assert.Equal("x.db", test.DbPath);
        Assert.Null(test.SigningKey());
    }

    [Fact]
    public void Rate_limiter_counts_fixed_windows_per_subject()
    {
        var limiter = new RateLimiter();
        Assert.True(limiter.Hit("login", "ip", 2).Allowed);
        Assert.True(limiter.Hit("login", "ip", 2).Allowed);
        var third = limiter.Hit("login", "ip", 2);
        Assert.False(third.Allowed);
        Assert.NotEmpty(third.Headers);
        Assert.True(limiter.Hit("login", "other-ip", 2).Allowed);
        limiter.Clear();
        Assert.True(limiter.Hit("login", "ip", 2).Allowed);
    }

    [Fact]
    public void Rate_limit_subjects_group_ipv6_by_64_and_unmap_ipv4()
    {
        Assert.Equal("2001:db8:1:2::/64", RateLimiter.Subject("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
        Assert.Equal(RateLimiter.Subject("2001:db8:1:2::1"), RateLimiter.Subject("2001:db8:1:2::ffff"));
        Assert.Equal("10.0.0.5", RateLimiter.Subject("::ffff:10.0.0.5"));
        Assert.Equal("10.0.0.5", RateLimiter.Subject("10.0.0.5"));
        Assert.Equal("unknown", RateLimiter.Subject("unknown"));
        Assert.Equal("10.0.0.5", Settings.NormalizeIp("::ffff:10.0.0.5"));
        Assert.Throws<InvalidOperationException>(() => Settings.NormalizeIp("not-an-ip"));
        var trusted = Settings.FromEnv(k => k switch
        {
            "AFORO_TEST_MODE" => "true",
            "AFORO_TRUSTED_PROXIES" => "::ffff:10.0.0.1",
            _ => null,
        }).TrustedProxies;
        Assert.Contains("10.0.0.1", trusted);
    }

    [Fact]
    public void Dispatcher_is_fair_across_organizations()
    {
        static WebhookDelivery D(string org, long seq) => new() { Id = $"{org}{seq}", OrgId = org, Seq = seq, WebhookId = "w", EventType = "x", PayloadId = "p", ResourceId = $"r{seq}", Body = [], TraceId = "t", Status = "pending" };
        var due = new[] { D("a", 1), D("a", 2), D("a", 3), D("b", 4), D("c", 5) };
        Assert.Equal(["a1", "b4", "c5", "a2"], Dispatcher.Fair(due, 4).Select(d => d.Id));
        Assert.Equal(2, Dispatcher.Fair(due, 2).Count);
    }

    [Fact]
    public void Problem_language_negotiation_ranks_by_q()
    {
        Assert.Equal("es", ProblemCatalog.Negotiate("en;q=0.2, es-PE;q=0.9"));
        Assert.Equal("en", ProblemCatalog.Negotiate("fr, de"));
        Assert.Equal("en", ProblemCatalog.Negotiate(""));
        Assert.Equal("en", ProblemCatalog.Negotiate("es;q=0, en;q=0.1"));
    }

    [Fact]
    public void Request_ids_and_client_ips()
    {
        Assert.Equal("abc", HttpPipeline.RequestId("abc"));
        Assert.NotEqual("bad\u0001", HttpPipeline.RequestId("bad\u0001"));
        Assert.NotEqual(new string('a', 200), HttpPipeline.RequestId(new string('a', 200)));
    }
}

public sealed class PolicyReportTests
{
    [Fact]
    public void Every_route_matches_the_contract_security()
    {
        var (report, gaps) = Policies.Report(Routes.All);
        Assert.Equal(0, gaps);
        Assert.Contains("| POST | `/api/v1/orgs/{orgId}/events/{eventId}/bookings` | Bearer (ES256) |", report, StringComparison.Ordinal);
        var broken = Routes.All.Select(r => r.Template == "/api/v1/me" ? r with { Auth = false } : r).Append(new ContractRoute("GET", "/not-in-contract", (_, _) => Task.FromResult(Reply.Ok(200, null))));
        Assert.Equal(2, Policies.Report([.. broken]).Gaps);
    }

    [Fact]
    public async Task Store_picks_the_provider_from_the_url_and_hides_credentials()
    {
        Assert.True(Store.IsSqlServerUrl(" Server=db,1433;Database=aforo"));
        Assert.False(Store.IsSqlServerUrl("aforo.db"));
        await using var sql = Store.Open("Server=db,1433;Database=aforo;User Id=sa;Password=not-a-real-one;TrustServerCertificate=True");
        Assert.True(sql.IsSqlServer);
        Assert.Equal("sqlserver:db,1433/aforo", sql.Description);
        using (var db = sql.NewContext())
        {
            Assert.IsType<SqlServerAforoDb>(db);
            Assert.Equal("datetimeoffset(3)", db.Model.FindEntityType(typeof(Booking))!.FindProperty("CreatedAt")!.GetColumnType());
        }
        await using var lite = Store.Open("x.db");
        Assert.False(lite.IsSqlServer);
        Assert.Equal("sqlite:x.db", lite.Description);
        Assert.False(Store.IsRetryable(new InvalidOperationException("x", new TimeoutException())));
    }

    [Fact]
    public async Task Warmup_settings_pool_and_self_url()
    {
        var on = Settings.FromEnv(k => k == "AFORO_TEST_MODE" ? "true" : null);
        Assert.True(on.Warmup);
        Assert.Equal(Settings.DefaultWarmupPool, on.WarmupPool);
        var off = Settings.FromEnv(k => k switch { "AFORO_TEST_MODE" => "true", "AFORO_WARMUP" => "FALSE", "AFORO_WARMUP_POOL" => "0", _ => null });
        Assert.False(off.Warmup);
        Assert.Equal(0, off.WarmupPool);
        Assert.Throws<InvalidOperationException>(() => Settings.FromEnv(k => k switch { "AFORO_TEST_MODE" => "true", "AFORO_WARMUP_POOL" => "101", _ => null }));
        Assert.Throws<InvalidOperationException>(() => Settings.FromEnv(k => k switch { "AFORO_TEST_MODE" => "true", "AFORO_WARMUP_POOL" => "many", _ => null }));

        Assert.Equal("http://127.0.0.1:8080/", Warmup.SelfUrl("0.0.0.0", 8080).ToString());
        Assert.Equal("http://127.0.0.1:20280/", Warmup.SelfUrl("127.0.0.1", 20280).ToString());
        Assert.Equal("http://[::1]:8080/", Warmup.SelfUrl("::1", 8080).ToString());
        var routes = Warmup.HotRoutes("o", null);
        Assert.Equal(5, routes.Count);
        Assert.Contains("/api/v1/orgs/o/events/00000000-0000-0000-0000-000000000000/availability", routes);
        Assert.True(routes.Count * Warmup.RoundsPerRoute < 120); // stays under the per-user quota

        const string Cs = "Server=db,1433;Database=aforo;User Id=sa;Password=not-a-real-one;TrustServerCertificate=True";
        await using (var pooled = Store.Open(Cs, minPool: 16))
        {
            Assert.Equal(16, pooled.MinPoolSize);
        }
        await using (var explicitMin = Store.Open(Cs + ";Min Pool Size=3", minPool: 16))
        {
            Assert.Equal(3, explicitMin.MinPoolSize); // the operator's value wins
        }
        await using (var lite = Store.Open("x.db", minPool: 16))
        {
            Assert.Equal(0, lite.MinPoolSize);
            Assert.Equal(0, await lite.WarmPoolAsync(16, TestContext.Current.CancellationToken)); // SQLite: nothing to warm
        }

        var limiter = new RateLimiter();
        limiter.Hit("user", "u1", 120);
        limiter.Hit("user", "u2", 120);
        limiter.Forget("user", "u1");
        Assert.Equal(1, limiter.Count);
    }

    [Fact]
    public async Task Healthcheck_reads_readyz_and_fails_closed()
    {
        Assert.Equal("http://127.0.0.1:9000/readyz", Healthcheck.Target(null, k => k == "AFORO_PORT" ? "9000" : null).ToString());
        Assert.Equal("http://api:8080/readyz", Healthcheck.Target("http://api:8080/").ToString());
        using var ok = new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        Assert.Equal(0, await Healthcheck.RunAsync("http://api:8080", ok));
        using var down = new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        Assert.Equal(1, await Healthcheck.RunAsync("http://api:8080", down));
        using var refused = new StubHandler(_ => throw new HttpRequestException("refused"));
        Assert.Equal(1, await Healthcheck.RunAsync("http://api:8080", refused));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
