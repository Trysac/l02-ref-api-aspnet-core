using System.Text.Json.Nodes;
using Aforo.Api;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aforo.IntegrationTests;

/// <summary>End-to-end flows through the real pipeline, in memory (one collection: shared state).</summary>
[Collection(AppGroup.Name)]
public sealed class ApiFlowTests(AforoFactory factory)
{
    private readonly Api api = new(factory.CreateClient());

    [Fact]
    public async Task Operational_endpoints_and_pipeline_errors()
    {
        await api.Reset();
        Assert.Equal(200, (await api.Get("/healthz")).Status);
        Assert.Equal(200, (await api.Get("/readyz")).Status);
        var openapi = await api.Get("/openapi.json");
        Assert.StartsWith("3.1", openapi.Json["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotEmpty((await api.Get("/.well-known/jwks.json")).Json["keys"]!.AsArray());
        var metrics = await api.Get("/metrics");
        Assert.Equal(200, metrics.Status);
        Assert.Contains("aforo_", metrics.Text, StringComparison.Ordinal);
        var trace = await api.Send("TRACE", "/metrics");
        Assert.Equal(405, trace.Status);
        Assert.Equal("GET", trace.Header("Allow"));

        var rebound = await api.Get("/healthz", headers: new Dictionary<string, string> { ["Host"] = "attacker.example" });
        Assert.Equal(400, rebound.Status); // test mode answers loopback Host names only

        var unknown = await api.Get("/nope");
        Assert.Equal(404, unknown.Status);
        Assert.Equal("application/problem+json", unknown.Message.Content.Headers.ContentType!.MediaType);
        Assert.NotNull(unknown.Header("X-Request-Id"));
        Assert.Equal("nosniff", unknown.Header("X-Content-Type-Options"));
        Assert.Equal("same-origin", unknown.Header("Cross-Origin-Resource-Policy"));
        Assert.Equal("same-origin", metrics.Header("Cross-Origin-Resource-Policy")); // also on the exporter's route

        var wrongMethod = await api.Send("DELETE", "/api/v1/me");
        Assert.Equal(405, wrongMethod.Status);
        Assert.Equal("GET", wrongMethod.Header("Allow"));

        var big = await api.Send("POST", "/api/v1/auth/login", raw: new string('x', 70 * 1024));
        Assert.Equal(413, big.Status);

        var noAuth = await api.Get("/api/v1/me");
        Assert.Equal(401, noAuth.Status);
        Assert.Equal("Bearer", noAuth.Header("WWW-Authenticate"));
        Assert.Equal(401, (await api.Get("/api/v1/me", "not-a-jwt")).Status);

        var spanish = await api.Get("/nope", headers: new Dictionary<string, string> { ["Accept-Language"] = "es-PE;q=0.9, en;q=0.1" });
        Assert.Equal("es", spanish.Header("Content-Language"));

        var traced = await api.Get("/healthz", headers: new Dictionary<string, string>
        {
            ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ["X-Request-Id"] = "my-request",
        });
        Assert.Contains("0af7651916cd43dd8448eb211c80319c", traced.Header("traceparent"), StringComparison.Ordinal);
        Assert.Equal("my-request", traced.Header("X-Request-Id"));
    }

    [Fact]
    public async Task Auth_register_login_refresh_reuse_logout()
    {
        await api.Reset();
        var reg = await api.Post("/api/v1/auth/register", json: new { email = "New.Person@aforo.example", password = "a-long-password-1", displayName = "New Person", locale = "es" });
        Assert.Equal(201, reg.Status);
        Assert.Equal("no-store", reg.Header("Cache-Control"));
        Assert.Equal(409, (await api.Post("/api/v1/auth/register", json: new { email = "new.person@aforo.example", password = "a-long-password-1", displayName = "X" })).Status);

        var invalid = await api.Post("/api/v1/auth/register", json: new { email = "nope", password = "x" });
        Assert.Equal(422, invalid.Status);
        Assert.NotEmpty(invalid.Json["errors"]!.AsArray());
        Assert.Equal(400, (await api.Send("POST", "/api/v1/auth/login", raw: "{not json")).Status);

        var bad = await api.Post("/api/v1/auth/login", json: new { email = Seed.Ava, password = "wrong-password" });
        Assert.Equal(401, bad.Status);
        Assert.Equal(401, (await api.Post("/api/v1/auth/login", json: new { email = "ghost@aforo.example", password = "wrong-password" })).Status);

        var login = await api.Post("/api/v1/auth/login", json: new { email = Seed.Ava, password = Seed.Password });
        Assert.Equal(200, login.Status);
        Assert.NotNull(login.Header("RateLimit-Limit") ?? login.Header("X-RateLimit-Limit") ?? login.Header("RateLimit"));
        var access = login.Json["accessToken"]!.GetValue<string>();
        var refresh = login.Json["refreshToken"]!.GetValue<string>();

        var me = await api.Get("/api/v1/me", access);
        Assert.Equal(200, me.Status);
        Assert.NotEmpty(me.Json["memberships"]!.AsArray());

        var rotated = await api.Post("/api/v1/auth/refresh", json: new { refreshToken = refresh });
        Assert.Equal(200, rotated.Status);
        var reused = await api.Post("/api/v1/auth/refresh", json: new { refreshToken = refresh });
        Assert.Equal(401, reused.Status);
        Assert.Contains("refresh-reused", reused.Text, StringComparison.Ordinal);
        // The whole family is revoked, so the rotated token is dead too.
        Assert.Equal(401, (await api.Post("/api/v1/auth/refresh", json: new { refreshToken = rotated.Json["refreshToken"]!.GetValue<string>() })).Status);
        Assert.Equal(401, (await api.Post("/api/v1/auth/refresh", json: new { refreshToken = "unknown-refresh-token" })).Status);

        var second = await api.Post("/api/v1/auth/login", json: new { email = Seed.Ava, password = Seed.Password });
        var token2 = second.Json["accessToken"]!.GetValue<string>();
        Assert.Equal(204, (await api.Post("/api/v1/auth/logout", token2, new { refreshToken = second.Json["refreshToken"]!.GetValue<string>() })).Status);
        Assert.Equal(401, (await api.Post("/api/v1/auth/refresh", json: new { refreshToken = second.Json["refreshToken"]!.GetValue<string>() })).Status);
    }

    [Fact]
    public async Task Login_is_rate_limited_per_ip()
    {
        await api.Reset();
        var statuses = new List<int>();
        for (var i = 0; i < 12; i++)
        {
            statuses.Add((await api.Post("/api/v1/auth/login", json: new { email = "ghost@aforo.example", password = "wrong-password" })).Status);
        }
        Assert.Contains(429, statuses);
        await api.Reset();
    }

    [Fact]
    public async Task Organizations_members_and_venues()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var member = await api.Login(Seed.Emma);
        var outsider = await api.Login(Seed.Lucia);

        Assert.Equal(200, (await api.Get("/api/v1/orgs", owner)).Status);
        var org = await api.Post("/api/v1/orgs", owner, new { name = "Test Org", slug = "test-org" });
        Assert.Equal(201, org.Status);
        Assert.Equal(409, (await api.Post("/api/v1/orgs", owner, new { name = "Test Org", slug = "test-org" })).Status);
        Assert.Equal(200, (await api.Get(Seed.Org, owner)).Status);
        Assert.Equal(404, (await api.Get(Seed.Org, outsider)).Status);
        Assert.Equal(404, (await api.Get("/api/v1/orgs/not-a-uuid", owner)).Status);

        var members = await api.Get(Seed.Org + "/members?limit=2", owner);
        Assert.Equal(200, members.Status);
        var next = members.Json["nextCursor"]?.GetValue<string>();
        Assert.NotNull(next);
        Assert.Equal(200, (await api.Get(Seed.Org + "/members?limit=2&cursor=" + next, owner)).Status);
        Assert.Equal(400, (await api.Get(Seed.Org + "/members?cursor=garbage", owner)).Status);

        Assert.Equal(403, (await api.Post(Seed.Org + "/members", member, new { email = Seed.Lucia, role = "member" })).Status);
        var invited = await api.Post(Seed.Org + "/members", owner, new { email = Seed.Lucia, role = "member" });
        Assert.Equal(202, invited.Status); // spec 2.0 (RN-15): an invitation the invitee accepts
        var added = await api.Post($"/api/v1/me/invitations/{invited.Json["id"]!.GetValue<string>()}/accept", outsider);
        Assert.Equal(201, added.Status);
        var luciaId = added.Json["userId"]!.GetValue<string>();
        var got = await api.Get($"{Seed.Org}/members/{luciaId}", owner);
        Assert.Equal(200, got.Status);
        var etag = got.Header("ETag")!;
        Assert.Equal(428, (await api.Send("PATCH", $"{Seed.Org}/members/{luciaId}", owner, new { role = "staff" })).Status);
        Assert.Equal(412, (await api.Send("PATCH", $"{Seed.Org}/members/{luciaId}", owner, new { role = "staff" }, Api.IfMatch("\"stale\""))).Status);
        var promoted = await api.Send("PATCH", $"{Seed.Org}/members/{luciaId}", owner, new { role = "staff" }, Api.IfMatch(etag));
        Assert.Equal(200, promoted.Status);
        Assert.Equal(428, (await api.Send("DELETE", $"{Seed.Org}/members/{luciaId}", owner)).Status);
        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/members/{luciaId}", owner, headers: Api.IfMatch(promoted.Header("ETag")!))).Status);
        Assert.Equal(404, (await api.Get($"{Seed.Org}/members/{luciaId}", owner)).Status);

        Assert.Equal(200, (await api.Get(Seed.Org + "/venues", member)).Status);
        Assert.Equal(422, (await api.Post(Seed.Org + "/venues", owner, new { name = "Bad", timezone = "Mars/Olympus" })).Status);
        var venue = await api.Post(Seed.Org + "/venues", owner, new { name = "Annex", timezone = "Europe/Madrid", address = "1 Calle" });
        Assert.Equal(201, venue.Status);
        var venueId = venue.Json["id"]!.GetValue<string>();
        var v = await api.Get($"{Seed.Org}/venues/{venueId}", owner);
        Assert.Equal(200, (await api.Send("PATCH", $"{Seed.Org}/venues/{venueId}", owner, new { name = "Annex 2" }, Api.IfMatch(v.Header("ETag")!))).Status);
        Assert.Equal(403, (await api.Post(Seed.Org + "/venues", member, new { name = "X", timezone = "UTC" })).Status);
    }

    [Fact]
    public async Task Event_lifecycle_and_listing()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var member = await api.Login(Seed.Emma);

        var list = await api.Get(Seed.Org + "/events?limit=3&status=published&from=2027-03-01T00:00:00Z&to=2027-04-01T00:00:00Z", member);
        Assert.Equal(200, list.Status);
        Assert.Equal(400, (await api.Get(Seed.Org + "/events?status=bogus", member)).Status);

        var created = await api.Post(Seed.Org + "/events", owner, new
        {
            venueId = Seed.NwHall,
            title = "Workshop",
            start = "2027-03-20T14:00:00Z",
            end = "2027-03-20T16:00:00Z",
            capacity = 2,
            waitlistEnabled = true,
            cancellationWindowMinutes = 0,
            description = "d",
        });
        Assert.Equal(201, created.Status);
        var id = created.Json["id"]!.GetValue<string>();
        Assert.Equal(422, (await api.Post(Seed.Org + "/events", owner, new { venueId = Seed.NwHall, title = "Bad", start = "2027-03-20T16:00:00Z", end = "2027-03-20T14:00:00Z", capacity = 2 })).Status);
        Assert.Equal(403, (await api.Post(Seed.Org + "/events", member, new { venueId = Seed.NwHall, title = "X", start = "2027-03-20T14:00:00Z", end = "2027-03-20T16:00:00Z", capacity = 2 })).Status);
        Assert.Equal(404, (await api.Get($"{Seed.Org}/events/{id}", member)).Status); // drafts are hidden from members

        var draft = await api.Get($"{Seed.Org}/events/{id}", owner);
        var patched = await api.Send("PATCH", $"{Seed.Org}/events/{id}", owner, new { title = "Workshop II", capacity = 3 }, Api.IfMatch(draft.Header("ETag")!));
        Assert.Equal(200, patched.Status);
        Assert.Equal(200, (await api.Post($"{Seed.Org}/events/{id}/publish", owner)).Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{id}/publish", owner)).Status);

        var booking = await api.Post($"{Seed.Org}/events/{id}/bookings", member, new { seats = 1 }, Api.Key());
        Assert.Equal(201, booking.Status);
        var availability = await api.Get($"{Seed.Org}/events/{id}/availability", member);
        Assert.Equal(1, availability.Json["seatsTaken"]!.GetValue<int>());

        var cancelled = await api.Post($"{Seed.Org}/events/{id}/cancel", owner);
        Assert.Equal(200, cancelled.Status);
        Assert.Equal("cancelled", (await api.Get($"{Seed.Org}/bookings/{booking.Json["id"]!.GetValue<string>()}", member)).Json["status"]!.GetValue<string>());
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{id}/cancel", owner)).Status);
    }

    /// <summary>Spec 1.1.0 (#7, RN-09, RN-12): a PATCH that changes no field keeps the version and
    /// the ETag, writes no audit entry and emits no webhook; a real change still does all three.</summary>
    [Fact]
    public async Task Noop_patch_keeps_version_etag_audit_and_webhooks()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var eventPath = $"{Seed.Org}/events/{Seed.Open}";
        var ev = await api.Get(eventPath, owner);
        var title = ev.Json["title"]!.GetValue<string>();
        var version = ev.Json["version"]!.GetValue<int>();
        var audits = await Count($"{Seed.Org}/audit?limit=100", owner);
        var deliveries = await Count($"{Seed.Org}/webhooks/{Seed.NwWebhook}/deliveries?limit=100", owner);

        for (var i = 0; i < 2; i++) // the old ETag stays current, so repeating it is not a 412
        {
            var same = await api.Send("PATCH", eventPath, owner, new { title, capacity = ev.Json["capacity"]!.GetValue<int>() }, Api.IfMatch(ev.Header("ETag")!));
            Assert.Equal(200, same.Status);
            Assert.Equal(ev.Header("ETag"), same.Header("ETag"));
            Assert.Equal(version, same.Json["version"]!.GetValue<int>());
            Assert.Equal(title, same.Json["title"]!.GetValue<string>());
        }
        Assert.Equal(412, (await api.Send("PATCH", eventPath, owner, new { title }, Api.IfMatch("\"stale\""))).Status); // same checks first

        var venuePath = $"{Seed.Org}/venues/{Seed.NwHall}";
        var venue = await api.Get(venuePath, owner);
        var sameVenue = await api.Send("PATCH", venuePath, owner, new { name = venue.Json["name"]!.GetValue<string>() }, Api.IfMatch(venue.Header("ETag")!));
        Assert.Equal(200, sameVenue.Status);
        Assert.Equal(venue.Header("ETag"), sameVenue.Header("ETag"));
        Assert.Equal(venue.Json["version"]!.GetValue<int>(), sameVenue.Json["version"]!.GetValue<int>());

        var memberPath = $"{Seed.Org}/members/{Seed.EmmaId}";
        var member = await api.Get(memberPath, owner);
        var sameMember = await api.Send("PATCH", memberPath, owner, new { role = member.Json["role"]!.GetValue<string>() }, Api.IfMatch(member.Header("ETag")!));
        Assert.Equal(200, sameMember.Status);
        Assert.Equal(member.Header("ETag"), sameMember.Header("ETag"));

        Assert.Equal(audits, await Count($"{Seed.Org}/audit?limit=100", owner));
        Assert.Equal(deliveries, await Count($"{Seed.Org}/webhooks/{Seed.NwWebhook}/deliveries?limit=100", owner));

        var changed = await api.Send("PATCH", eventPath, owner, new { title = title + " (updated)" }, Api.IfMatch(ev.Header("ETag")!));
        Assert.Equal(200, changed.Status);
        Assert.NotEqual(ev.Header("ETag"), changed.Header("ETag"));
        Assert.Equal(version + 1, changed.Json["version"]!.GetValue<int>());
        Assert.Equal(audits + 1, await Count($"{Seed.Org}/audit?limit=100", owner));
        Assert.Equal(deliveries + 1, await Count($"{Seed.Org}/webhooks/{Seed.NwWebhook}/deliveries?limit=100", owner));
    }

    private async Task<int> Count(string path, string token)
    {
        var page = await api.Get(path, token);
        Assert.Equal(200, page.Status);
        return page.Json["data"]!.AsArray().Count;
    }

    [Fact]
    public async Task Bookings_idempotency_waitlist_promotion_check_in_and_exports()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var staff = await api.Login(Seed.Noah);
        var member = await api.Login(Seed.Emma);

        Assert.Equal(400, (await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 1 })).Status);
        var key = Api.Key();
        var first = await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 2 }, key);
        Assert.Equal(201, first.Status);
        var replay = await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 2 }, key);
        Assert.Equal(201, replay.Status);
        Assert.Equal("true", replay.Header("Idempotency-Replayed"));
        Assert.Equal(first.Text, replay.Text);
        Assert.Equal(422, (await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 3 }, key)).Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 1 }, Api.Key())).Status); // one active booking per user
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{Seed.Full}/bookings", member, new { seats = 1 }, Api.Key())).Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{Seed.Finished}/bookings", member, new { seats = 1 }, Api.Key())).Status);
        Assert.Equal(422, (await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 9 }, Api.Key())).Status);

        var bookingId = first.Json["id"]!.GetValue<string>();
        Assert.Equal(200, (await api.Get($"{Seed.Org}/bookings/{bookingId}", member)).Status);
        Assert.Equal(200, (await api.Get($"{Seed.Org}/me/bookings?status=confirmed", member)).Status);
        var page1 = await api.Get($"{Seed.Org}/events/{Seed.Open}/bookings?limit=2", staff);
        Assert.Equal(2, page1.Json["data"]!.AsArray().Count);
        var page2 = await api.Get($"{Seed.Org}/events/{Seed.Open}/bookings?limit=2&cursor=" + page1.Json["nextCursor"]!.GetValue<string>(), staff);
        Assert.Equal(200, page2.Status);
        Assert.NotEqual(page1.Json["data"]![0]!["id"]!.GetValue<string>(), page2.Json["data"]![0]!["id"]!.GetValue<string>());
        // A cursor is bound to its scope and filters, and to its purpose.
        Assert.Equal(400, (await api.Get($"{Seed.Org}/events/{Seed.Open}/bookings?limit=2&status=confirmed&cursor=" + page1.Json["nextCursor"]!.GetValue<string>(), staff)).Status);
        Assert.Equal(200, (await api.Get($"{Seed.Org}/me/bookings?limit=1", member)).Status);
        Assert.Equal(403, (await api.Get($"{Seed.Org}/events/{Seed.Open}/bookings", member)).Status);
        var csv = await api.Get($"{Seed.Org}/events/{Seed.Open}/bookings.csv", staff);
        Assert.Equal(200, csv.Status);
        Assert.StartsWith("text/csv", csv.Message.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
        Assert.Contains(bookingId, csv.Text, StringComparison.Ordinal);

        var cancel = await api.Post($"{Seed.Org}/bookings/{bookingId}/cancel", member);
        Assert.Equal(200, cancel.Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/bookings/{bookingId}/cancel", member)).Status);

        // Freeing two seats on the full waitlisted event promotes the head of the queue (two seats).
        var before = (await api.Get($"{Seed.Org}/events/{Seed.Waitlist}/availability", member)).Json;
        Assert.Equal(200, (await api.Post($"{Seed.Org}/bookings/{Seed.EveTwoSeatsOnWaitlistEvent}/cancel", owner)).Status);
        var after = (await api.Get($"{Seed.Org}/events/{Seed.Waitlist}/availability", member)).Json;
        Assert.True(after["waitlistTaken"]!.GetValue<int>() < before["waitlistTaken"]!.GetValue<int>());
        Assert.Equal(409, (await api.Post($"{Seed.Org}/events/{Seed.Waitlist}/bookings", member, new { seats = 1 }, Api.Key())).Status);
        var fresh = (await api.Post("/__test__/users", json: new { orgId = Seed.Northwind, count = 1, emailPrefix = "queue" })).Json["users"]![0]!["accessToken"]!.GetValue<string>();
        var waitlisted = await api.Post($"{Seed.Org}/events/{Seed.Waitlist}/bookings", fresh, new { seats = 1 }, Api.Key());
        Assert.Equal("waitlisted", waitlisted.Json["status"]!.GetValue<string>());
        Assert.Equal(200, (await api.Post($"{Seed.Org}/bookings/{waitlisted.Json["id"]!.GetValue<string>()}/cancel", fresh)).Status);

        // Check-in opens shortly before the start: an event that starts in 30 minutes.
        var ev = await api.Post(Seed.Org + "/events", owner, new { venueId = Seed.NwHall, title = "Soon", start = "2027-03-01T12:30:00Z", end = "2027-03-01T14:00:00Z", capacity = 5 });
        var evId = ev.Json["id"]!.GetValue<string>();
        await api.Post($"{Seed.Org}/events/{evId}/publish", owner);
        var soon = await api.Post($"{Seed.Org}/events/{evId}/bookings", member, new { seats = 1 }, Api.Key());
        var soonId = soon.Json["id"]!.GetValue<string>();
        Assert.Equal(403, (await api.Post($"{Seed.Org}/bookings/{soonId}/check-in", member)).Status);
        Assert.Equal(200, (await api.Post($"{Seed.Org}/bookings/{soonId}/check-in", staff)).Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/bookings/{soonId}/check-in", staff)).Status);
        Assert.Equal(409, (await api.Post($"{Seed.Org}/bookings/{soonId}/cancel", member)).Status);
    }

    [Fact]
    public async Task Calendar_feed_tokens()
    {
        await api.Reset();
        var member = await api.Login(Seed.Ava); // owners manage feed tokens
        Assert.Equal(403, (await api.Post(Seed.Org + "/calendar-tokens", await api.Login(Seed.Noah))).Status);
        var created = await api.Post(Seed.Org + "/calendar-tokens", member);
        Assert.Equal(201, created.Status);
        var feed = await api.Get(created.Json["url"]!.GetValue<string>());
        Assert.Equal(200, feed.Status);
        Assert.Contains("BEGIN:VCALENDAR", feed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN:VTIMEZONE", feed.Text, StringComparison.Ordinal); // spec 1.1.0 (#15)
        Assert.DoesNotContain("TZID", feed.Text, StringComparison.Ordinal);
        Assert.Matches(@"\r\nDTSTART:\d{8}T\d{6}Z\r\n", feed.Text);
        var id = created.Json["id"]!.GetValue<string>();
        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/calendar-tokens/{id}", member)).Status);
        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/calendar-tokens/{id}", member)).Status); // issue #16
        Assert.Equal(404, (await api.Get(created.Json["url"]!.GetValue<string>())).Status);
        Assert.Equal(404, (await api.Get(Seed.Org + "/calendar.ics?token=" + new string('a', 32))).Status);
    }

    [Fact]
    public async Task Warmup_sends_the_hot_routes_as_a_member_and_leaves_its_quota_untouched()
    {
        await api.Reset();
        var app = factory.Services.GetRequiredService<AforoApp>();
        Assert.True(app.Warm); // AFORO_WARMUP=false in the factory: ready at once
        using var client = factory.CreateClient();
        Assert.Equal(5 * Warmup.RoundsPerRoute, await Warmup.RunAsync(app, client, 4, TestContext.Current.CancellationToken));
        Assert.True(app.Warm);
        string userId;
        await using (var db = app.Store.NewContext())
        {
            userId = db.Memberships.OrderBy(m => m.Seq).First().UserId;
        }
        var me = await api.Get("/api/v1/me", app.Issuer.Issue(userId, app.Now));
        Assert.Equal(200, me.Status);
        Assert.Contains("r=119", me.Header("RateLimit"), StringComparison.Ordinal); // the warm-up's 100 requests were forgotten
    }

    [Fact]
    public async Task Webhooks_outbox_dispatch_retry_and_redeliver()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var member = await api.Login(Seed.Emma);
        var dispatcher = factory.Services.GetRequiredService<Dispatcher>();
        await using var ok = new Receiver(204);
        await using var failing = new Receiver(500);

        Assert.Equal(403, (await api.Get(Seed.Org + "/webhooks", member)).Status);
        Assert.Equal(422, (await api.Post(Seed.Org + "/webhooks", owner, new { url = "not a url", events = new[] { "booking.confirmed" } })).Status);
        var good = await api.Post(Seed.Org + "/webhooks", owner, new { url = ok.Url, events = new[] { "booking.confirmed", "booking.cancelled" }, description = "ok" });
        Assert.Equal(201, good.Status);
        Assert.StartsWith("whsec_", good.Json["secret"]!.GetValue<string>(), StringComparison.Ordinal);
        var bad = await api.Post(Seed.Org + "/webhooks", owner, new { url = failing.Url, events = new[] { "booking.confirmed" } });
        var goodId = good.Json["id"]!.GetValue<string>();
        var badId = bad.Json["id"]!.GetValue<string>();
        Assert.Equal(200, (await api.Get(Seed.Org + "/webhooks", owner)).Status);
        Assert.Equal(200, (await api.Get($"{Seed.Org}/webhooks/{goodId}", owner)).Status);
        // The seed subscription points at a receiver that is not running here: remove it.
        Assert.Equal(204, await Delete($"{Seed.Org}/webhooks/{Seed.NwWebhook}", owner));

        Assert.Equal(201, (await api.Post($"{Seed.Org}/events/{Seed.Open}/bookings", member, new { seats = 1 }, Api.Key())).Status);
        for (var i = 0; i < 20 && ok.Requests.Count == 0; i++)
        {
            await dispatcher.Dispatch(TestContext.Current.CancellationToken);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Contains(ok.Requests, r => r.Contains("Aforo-Signature: t=", StringComparison.OrdinalIgnoreCase));

        JsonArray deliveries = [];
        for (var i = 0; i < 20; i++)
        {
            deliveries = (await api.Get($"{Seed.Org}/webhooks/{badId}/deliveries", owner)).Json["data"]!.AsArray();
            if (deliveries.Count > 0 && deliveries[0]!["attempts"]!.GetValue<int>() > 0)
            {
                break;
            }
            await dispatcher.Dispatch(TestContext.Current.CancellationToken);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        var failed = deliveries[0]!;
        Assert.Equal("pending", failed["status"]!.GetValue<string>());
        Assert.Equal(500, failed["responseStatus"]!.GetValue<int>());
        var redeliver = await api.Post($"{Seed.Org}/webhooks/{badId}/deliveries/{failed["id"]!.GetValue<string>()}/redeliver", owner);
        Assert.Equal(202, redeliver.Status);
        Assert.Equal(200, (await api.Get($"{Seed.Org}/webhooks/{goodId}/deliveries?status=succeeded", owner)).Status);
        Assert.Equal(204, await Delete($"{Seed.Org}/webhooks/{badId}", owner));
        Assert.Equal(404, (await api.Get($"{Seed.Org}/webhooks/{badId}", owner)).Status);

        var audit = await api.Get(Seed.Org + "/audit?limit=2", owner);
        Assert.Equal(200, audit.Status);
        Assert.Equal(2, audit.Json["data"]!.AsArray().Count);
        Assert.Equal(200, (await api.Get(Seed.Org + "/audit?limit=2&cursor=" + audit.Json["nextCursor"]!.GetValue<string>(), owner)).Status);
        Assert.Equal(403, (await api.Get(Seed.Org + "/audit", member)).Status);
    }

    private async Task<int> Delete(string path, string token)
    {
        var etag = (await api.Get(path, token)).Header("ETag")!;
        return (await api.Send("DELETE", path, token, headers: Api.IfMatch(etag))).Status;
    }

    [Fact]
    public async Task Test_endpoints_fingerprint_and_users()
    {
        await api.Reset();
        var fp = await api.Get("/__test__/fingerprint");
        Assert.Equal(200, fp.Status);
        Assert.Equal(60, fp.Json["counts"]!["events"]!.GetValue<int>());
        var users = await api.Post("/__test__/users", json: new { orgId = Seed.Northwind, count = 3, emailPrefix = "probe", role = "member" });
        Assert.Equal(201, users.Status);
        Assert.Equal(3, users.Json["users"]!.AsArray().Count);
        Assert.Equal(409, (await api.Post("/__test__/users", json: new { orgId = Seed.Northwind, count = 1, emailPrefix = "probe" })).Status);
        Assert.Equal(404, (await api.Post("/__test__/users", json: new { orgId = Guid.NewGuid().ToString(), count = 1, emailPrefix = "x" })).Status);
    }
}
