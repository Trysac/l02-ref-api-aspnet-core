using System.Text.Json.Nodes;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Aforo.IntegrationTests;

/// <summary>Spec 2.0.0 (RN-15, issue #3): addMember is a uniform invitation the invitee accepts.</summary>
[Collection(AppGroup.Name)]
public sealed class Spec20Tests(AforoFactory factory)
{
    private static readonly string[] InvitationKeys = ["createdAt", "email", "expiresAt", "id", "orgId", "role", "status"];
    private readonly Api api = new(factory.CreateClient());

    private Task<Resp> Invite(string token, string email, string role = "member", string org = Seed.Org) =>
        api.Post(org + "/members", token, new { email, role });

    private async Task<JsonArray> Audit(string owner, string type) =>
        (await api.Get($"{Seed.Org}/audit?limit=100&resourceType={type}", owner)).Json["data"]!.AsArray();

    [Fact]
    public async Task AddMember_answers_the_same_202_invitation_for_known_unknown_and_member_emails()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var replies = new[] { await Invite(owner, "Lucia@Aforo.Example"), await Invite(owner, "ghost@aforo.example"), await Invite(owner, Seed.Emma) };
        foreach (var r in replies)
        {
            Assert.Equal(202, r.Status);
            Assert.Null(r.Header("ETag"));
            var body = r.Json.AsObject();
            Assert.Equal(InvitationKeys, body.Select(p => p.Key).Order(StringComparer.Ordinal));
            var id = body["id"]!.GetValue<string>();
            Assert.Equal($"/api/v1/orgs/{Seed.Northwind}/invitations/{id}", r.Header("Location"));
            Assert.Equal("pending", body["status"]!.GetValue<string>());
            Assert.Equal("2027-03-01T12:00:00Z", body["createdAt"]!.GetValue<string>());
            Assert.Equal("2027-03-08T12:00:00Z", body["expiresAt"]!.GetValue<string>());
            Assert.Equal(Seed.Northwind, body["orgId"]!.GetValue<string>());
        }
        Assert.Equal("lucia@aforo.example", replies[0].Json["email"]!.GetValue<string>());
        Assert.Equal(replies[0].Header("RateLimit-Policy"), replies[1].Header("RateLimit-Policy"));

        // A repeat while pending: same id, role unchanged, not audited again.
        var repeat = await Invite(owner, "lucia@aforo.example", "staff");
        Assert.Equal(202, repeat.Status);
        Assert.Equal(replies[0].Json["id"]!.GetValue<string>(), repeat.Json["id"]!.GetValue<string>());
        Assert.Equal("member", repeat.Json["role"]!.GetValue<string>());
        var audits = await Audit(owner, "invitation");
        Assert.Equal(3, audits.Count);
        Assert.All(audits, a => Assert.Equal("invitation.create", a!["action"]!.GetValue<string>()));
        Assert.DoesNotContain(await Audit(owner, "membership"), a => a!["action"]!.GetValue<string>() == "membership.create");

        // Shape validation is unchanged; the role matrix still holds.
        Assert.Equal(422, (await Invite(owner, "not-an-email")).Status);
        Assert.Equal(422, (await Invite(owner, "x@aforo.example", "boss")).Status);
        Assert.Equal(400, (await api.Send("POST", Seed.Org + "/members", owner, raw: "{bad")).Status);
        Assert.Equal(403, (await Invite(await api.Login(Seed.Emma), "x@aforo.example")).Status);
        Assert.Equal(404, (await Invite(await api.Login(Seed.Lucia), "x@aforo.example")).Status);
    }

    [Fact]
    public async Task Invite_limit_allows_twenty_requests_per_user_then_429_and_reset_clears_it()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        for (var i = 0; i < 19; i++)
        {
            Assert.Equal(202, (await Invite(owner, $"p{i}@aforo.example")).Status);
        }
        var twentieth = await Invite(owner, "bad email"); // a 422 counts too
        Assert.Equal(422, twentieth.Status);
        Assert.Equal("\"user\";q=120;w=60, \"invite\";q=20;w=600", twentieth.Header("RateLimit-Policy"));
        Assert.StartsWith("\"user\";r=", twentieth.Header("RateLimit"), StringComparison.Ordinal);
        Assert.Contains("\"invite\";r=0;t=", twentieth.Header("RateLimit"), StringComparison.Ordinal);
        var limited = await Invite(owner, "p99@aforo.example");
        Assert.Equal(429, limited.Status);
        Assert.NotNull(limited.Header("Retry-After"));
        Assert.Equal(200, (await api.Get(Seed.Org + "/members", owner)).Status); // only addMember is limited

        await api.Reset();
        owner = await api.Login(Seed.Ava);
        Assert.Equal(202, (await Invite(owner, "p99@aforo.example")).Status);
    }

    [Fact]
    public async Task Invitee_lists_and_accepts_and_everyone_else_gets_404()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var lucia = await api.Login(Seed.Lucia);
        var emma = await api.Login(Seed.Emma);
        var luciaId = (await api.Get("/api/v1/me", lucia)).Json["id"]!.GetValue<string>();
        var id = (await Invite(owner, "LUCIA@aforo.example", "staff")).Json["id"]!.GetValue<string>();

        var mine = await api.Get("/api/v1/me/invitations", lucia);
        Assert.Equal(200, mine.Status);
        var item = mine.Json["data"]!.AsArray().Single()!;
        Assert.Equal(id, item["id"]!.GetValue<string>());
        Assert.Equal("Northwind Learning", item["orgName"]!.GetValue<string>());
        Assert.Empty((await api.Get("/api/v1/me/invitations", emma)).Json["data"]!.AsArray());
        Assert.Equal(404, (await api.Post($"/api/v1/me/invitations/{id}/accept", emma)).Status);
        Assert.Equal(404, (await api.Post($"/api/v1/me/invitations/{Guid.NewGuid()}/accept", lucia)).Status);
        Assert.Equal(401, (await api.Post($"/api/v1/me/invitations/{id}/accept")).Status);

        var accepted = await api.Post($"/api/v1/me/invitations/{id}/accept", lucia);
        Assert.Equal(201, accepted.Status);
        Assert.NotNull(accepted.Header("ETag"));
        Assert.Equal($"/api/v1/orgs/{Seed.Northwind}/members/{luciaId}", accepted.Header("Location"));
        Assert.Equal("staff", accepted.Json["role"]!.GetValue<string>());
        Assert.Equal(luciaId, accepted.Json["userId"]!.GetValue<string>());
        Assert.Equal(404, (await api.Post($"/api/v1/me/invitations/{id}/accept", lucia)).Status);
        Assert.Empty((await api.Get("/api/v1/me/invitations", lucia)).Json["data"]!.AsArray());
        Assert.Equal(200, (await api.Get($"{Seed.Org}/members/{luciaId}", owner)).Status);

        var invitationAudit = (await Audit(owner, "invitation")).First()!;
        Assert.Equal("invitation.accept", invitationAudit["action"]!.GetValue<string>());
        Assert.Equal(luciaId, invitationAudit["actorId"]!.GetValue<string>());
        var membershipAudit = (await Audit(owner, "membership")).First()!;
        Assert.Equal("membership.create", membershipAudit["action"]!.GetValue<string>());
        Assert.Equal(luciaId, membershipAudit["actorId"]!.GetValue<string>());
        Assert.Equal("accepted", (await api.Get(Seed.Org + "/invitations?status=accepted", owner)).Json["data"]![0]!["status"]!.GetValue<string>());

        // A member accepting an invitation to an org they already belong to: 409 member-exists.
        var again = (await Invite(owner, Seed.Emma)).Json["id"]!.GetValue<string>();
        var exists = await api.Post($"/api/v1/me/invitations/{again}/accept", emma);
        Assert.Equal(409, exists.Status);
        Assert.Equal("member-exists", exists.Json["code"]!.GetValue<string>());

        // A user who registers after the invitation can accept it.
        var late = (await Invite(owner, "late@aforo.example")).Json["id"]!.GetValue<string>();
        Assert.Equal(201, (await api.Post("/api/v1/auth/register", json: new { email = "Late@aforo.example", password = "a-long-password-1", displayName = "Late" })).Status);
        var lateToken = (await api.Post("/api/v1/auth/login", json: new { email = "late@aforo.example", password = "a-long-password-1" })).Json["accessToken"]!.GetValue<string>();
        Assert.Equal(201, (await api.Post($"/api/v1/me/invitations/{late}/accept", lateToken)).Status);
    }

    [Fact]
    public async Task Owner_lists_and_revokes_idempotently()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var noah = await api.Login(Seed.Noah);
        var lucia = await api.Login(Seed.Lucia);
        var first = (await Invite(owner, "one@aforo.example")).Json["id"]!.GetValue<string>();
        var second = (await Invite(owner, Seed.Lucia)).Json["id"]!.GetValue<string>();

        var list = await api.Get(Seed.Org + "/invitations", owner);
        Assert.Equal(200, list.Status);
        Assert.Equal([second, first], list.Json["data"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()));
        var paged = await api.Get(Seed.Org + "/invitations?limit=1", owner);
        Assert.Single(paged.Json["data"]!.AsArray());
        Assert.NotNull(paged.Json["nextCursor"]?.GetValue<string>());
        Assert.Equal(400, (await api.Get(Seed.Org + "/invitations?status=bogus", owner)).Status);
        Assert.Equal(403, (await api.Get(Seed.Org + "/invitations", noah)).Status);
        Assert.Equal(403, (await api.Send("DELETE", $"{Seed.Org}/invitations/{first}", noah)).Status);
        Assert.Equal(404, (await api.Get(Seed.Org + "/invitations", lucia)).Status);

        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/invitations/{first}", owner)).Status);
        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/invitations/{first}", owner)).Status);
        Assert.Single(await Audit(owner, "invitation"), a => a!["action"]!.GetValue<string>() == "invitation.revoke");
        Assert.Equal(first, (await api.Get(Seed.Org + "/invitations?status=revoked", owner)).Json["data"]!.AsArray().Single()!["id"]!.GetValue<string>());
        Assert.Equal(404, (await api.Send("DELETE", $"{Seed.Org}/invitations/{Guid.NewGuid()}", owner)).Status);
        var other = $"/api/v1/orgs/{Seed.Ateneo}/invitations/{first}";
        Assert.Equal(404, (await api.Send("DELETE", other, owner)).Status);

        // A new invitation after a revoke gets a new id.
        var fresh = (await Invite(owner, "one@aforo.example")).Json["id"]!.GetValue<string>();
        Assert.NotEqual(first, fresh);

        Assert.Equal(201, (await api.Post($"/api/v1/me/invitations/{second}/accept", lucia)).Status);
        var conflict = await api.Send("DELETE", $"{Seed.Org}/invitations/{second}", owner);
        Assert.Equal(409, conflict.Status);
        Assert.Equal("invalid-transition", conflict.Json["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Expired_invitations_show_expired_revoke_quietly_and_cannot_be_accepted()
    {
        await api.Reset();
        var owner = await api.Login(Seed.Ava);
        var lucia = await api.Login(Seed.Lucia);
        var id = (await Invite(owner, Seed.Lucia)).Json["id"]!.GetValue<string>();
        await using var store = Store.Open(AforoFactory.DbPath);
        await using (var db = store.NewContext())
        {
            await db.Invitations.Where(i => i.Id == id).ExecuteUpdateAsync(
                s => s.SetProperty(i => i.ExpiresAt, new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc)), TestContext.Current.CancellationToken);
        }
        Assert.Equal("expired", (await api.Get(Seed.Org + "/invitations?status=expired", owner)).Json["data"]!.AsArray().Single()!["status"]!.GetValue<string>());
        Assert.Empty((await api.Get("/api/v1/me/invitations", lucia)).Json["data"]!.AsArray());
        Assert.Equal(404, (await api.Post($"/api/v1/me/invitations/{id}/accept", lucia)).Status);
        var audits = (await Audit(owner, "invitation")).Count;
        Assert.Equal(204, (await api.Send("DELETE", $"{Seed.Org}/invitations/{id}", owner)).Status);
        Assert.Equal(audits, (await Audit(owner, "invitation")).Count);
        var renewed = await Invite(owner, Seed.Lucia);
        Assert.NotEqual(id, renewed.Json["id"]!.GetValue<string>());

        await api.Reset(); // the reset clears invitations
        owner = await api.Login(Seed.Ava);
        Assert.Empty((await api.Get(Seed.Org + "/invitations", owner)).Json["data"]!.AsArray());
    }
}
