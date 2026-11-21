using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>
/// Spec 2.0 (RN-15, issue #3): membership is by invitation, and the invitation never reveals
/// whether an email has an account. addMember never reads the users table; the invitee accepts.
/// </summary>
public static class InvitationEndpoints
{
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(7); // expiresAt = createdAt + 7 days, business clock
    private static readonly string[] WireStatuses = ["pending", "accepted", "revoked", "expired"];

    private static Reply InvitationReply(Invitation i, DateTime now) =>
        Reply.Ok(202, Views.Invitation(i, now), "Location", $"{AforoApp.ApiBase}/orgs/{i.OrgId}/invitations/{i.Id}");

    private static JsonArray StatusPatch(string status) =>
        [new JsonObject { ["op"] = "replace", ["path"] = "/status", ["value"] = status }];

    /// <summary>
    /// `202` for every email: the pending invitation of (org, email) if there is one (same id,
    /// role unchanged, no audit), otherwise a new one audited `invitation.create`. No user lookup.
    /// </summary>
    public static Task<Reply> AddMember(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var data = r.Validated("MembershipCreate");
        var email = data["email"]!.GetValue<string>().ToLowerInvariant();
        var now = app.Now;
        var current = await db.Invitations
            .Where(i => i.OrgId == me.OrgId && i.EmailLower == email && i.Status == "pending" && i.ExpiresAt > now)
            .OrderByDescending(i => i.Seq).FirstOrDefaultAsync(r.Ct).ConfigureAwait(false);
        if (current is not null)
        {
            return InvitationReply(current, now); // a repeat: same id, role unchanged, not audited
        }
        var invitation = new Invitation
        {
            Id = AforoApp.NewId(),
            OrgId = me.OrgId,
            EmailLower = email,
            Role = data["role"]!.GetValue<string>(),
            Status = "pending",
            CreatedAt = now,
            ExpiresAt = now + Ttl,
        };
        db.Invitations.Add(invitation);
        app.Audit(db, r, me.OrgId, "invitation.create", "invitation", invitation.Id, JsonPatch.Creation(Views.Invitation(invitation, now)));
        return InvitationReply(invitation, now);
    });

    /// <summary>Owner only, newest first, `?status=` on the wire status (`expired` is derived).</summary>
    public static async Task<Reply> List(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var status = AforoApp.EnumParam(r, "status", WireStatuses);
        var now = app.Now;
        var items = db.Invitations.Where(i => i.OrgId == me.OrgId);
        items = status switch
        {
            null => items,
            "pending" => items.Where(i => i.Status == "pending" && i.ExpiresAt > now),
            "expired" => items.Where(i => i.Status == "pending" && i.ExpiresAt <= now),
            _ => items.Where(i => i.Status == status),
        };
        var ordered = items.OrderByDescending(i => i.CreatedAt).ThenByDescending(i => i.Seq);
        return Reply.Ok(200, await app.PageAsync(r, "invitations:" + me.OrgId, ordered,
            xs => Task.FromResult(xs.Select(i => (JsonNode)Views.Invitation(i, now)))).ConfigureAwait(false));
    }

    /// <summary>pending → 204 audited; revoked or expired → 204, no audit; accepted → 409; unknown or foreign → 404.</summary>
    public static Task<Reply> Revoke(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var id = r.Param("invitationId");
        var invitation = await db.Invitations.FirstOrDefaultAsync(i => i.Id == id, r.Ct).ConfigureAwait(false);
        if (invitation is null || invitation.OrgId != me.OrgId)
        {
            throw ProblemException.NotFound();
        }
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var wire = invitation.WireStatus(app.Now);
        if (wire == "accepted")
        {
            throw new ProblemException("invalid-transition");
        }
        if (wire == "pending")
        {
            invitation.Status = "revoked";
            app.Audit(db, r, me.OrgId, "invitation.revoke", "invitation", invitation.Id, StatusPatch("revoked"));
        }
        return Reply.Ok(204, null);
    });

    private static async Task<string> CallerEmail(AforoDb db, Req r) =>
        (await db.Users.FirstAsync(u => u.Id == r.UserId, r.Ct).ConfigureAwait(false)).EmailLower;

    /// <summary>The caller's pending, unexpired invitations (email match, case-insensitive), with orgName.</summary>
    public static async Task<Reply> ListMine(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var email = await CallerEmail(db, r).ConfigureAwait(false);
        var now = app.Now;
        var ordered = from i in db.Invitations
                      join o in db.Organizations on i.OrgId equals o.Id
                      where i.EmailLower == email && i.Status == "pending" && i.ExpiresAt > now
                      orderby i.CreatedAt descending, i.Seq descending
                      select new { Invitation = i, o.Name };
        return Reply.Ok(200, await app.PageAsync(r, "myinvitations:" + r.UserId, ordered,
            xs => Task.FromResult(xs.Select(x => (JsonNode)Views.MyInvitation(x.Invitation, x.Name, now)))).ConfigureAwait(false));
    }

    /// <summary>
    /// 201 Membership with the invited role; the invitation becomes accepted (audited
    /// invitation.accept and membership.create, actor the invitee). Anything that is not a
    /// pending, unexpired invitation addressed to the caller is 404; an existing member is 409.
    /// </summary>
    public static Task<Reply> Accept(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var user = await db.Users.FirstAsync(u => u.Id == r.UserId, r.Ct).ConfigureAwait(false);
        var id = r.Param("invitationId");
        var now = app.Now;
        var invitation = await db.Invitations
            .FirstOrDefaultAsync(i => i.Id == id && i.EmailLower == user.EmailLower && i.Status == "pending" && i.ExpiresAt > now, r.Ct)
            .ConfigureAwait(false) ?? throw ProblemException.NotFound();
        if (await db.Memberships.AnyAsync(m => m.OrgId == invitation.OrgId && m.UserId == user.Id, r.Ct).ConfigureAwait(false))
        {
            throw new ProblemException("member-exists");
        }
        invitation.Status = "accepted";
        var m = new Membership { OrgId = invitation.OrgId, UserId = user.Id, Role = invitation.Role, CreatedAt = now };
        db.Memberships.Add(m);
        app.Audit(db, r, invitation.OrgId, "invitation.accept", "invitation", invitation.Id, StatusPatch("accepted"));
        app.Audit(db, r, invitation.OrgId, "membership.create", "membership", user.Id, JsonPatch.Creation(Views.Member(m, user)));
        return TenancyEndpoints.MemberReply(201, m, user, "Location", $"{AforoApp.ApiBase}/orgs/{invitation.OrgId}/members/{user.Id}");
    });
}
