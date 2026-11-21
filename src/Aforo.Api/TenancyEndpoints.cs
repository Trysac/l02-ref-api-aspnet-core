using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Organizations, members and venues; checks in the order of spec §3.1 and the oracle.</summary>
public static class TenancyEndpoints
{
    private static string MemberTag(Membership m) => Views.ETag(m.OrgId + ":" + m.UserId, m.Version);

    private static async Task<(Membership M, User U)> Target(AforoDb db, Req r, string orgId, string userId)
    {
        var m = await db.Memberships.Include(x => x.User).FirstOrDefaultAsync(x => x.OrgId == orgId && x.UserId == userId, r.Ct).ConfigureAwait(false);
        return m?.User is null ? throw ProblemException.NotFound() : (m, m.User);
    }

    private static Reply MemberReply(int status, Membership m, User u, params string[] headers) =>
        Reply.Ok(status, Views.Member(m, u), ["ETag", MemberTag(m), .. headers]);

    public static async Task<Reply> ListOrgs(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var orgs = await (from o in db.Organizations
                          join m in db.Memberships on o.Id equals m.OrgId
                          where m.UserId == r.UserId
                          select o).ToListAsync(r.Ct).ConfigureAwait(false);
        var sorted = orgs.OrderBy(o => o.CreatedAt).ThenBy(o => o.Seq).ToList();
        return Reply.Ok(200, app.Page(r, "orgs", sorted, xs => xs.Select(Views.Org)));
    }

    public static async Task<Reply> CreateOrg(AforoApp app, Req r)
    {
        var data = r.Validated("OrganizationCreate");
        return await app.Tx(r, async (db, _) =>
        {
            var slug = data["slug"]!.GetValue<string>();
            if (await db.Organizations.AnyAsync(o => o.Slug == slug, r.Ct).ConfigureAwait(false))
            {
                throw new ProblemException("slug-taken");
            }
            var o = new Organization { Id = AforoApp.NewId(), Name = data["name"]!.GetValue<string>(), Slug = slug, Locale = data["locale"]?.GetValue<string>() ?? "en", CreatedAt = app.Now };
            var m = new Membership { OrgId = o.Id, UserId = r.UserId!, Role = "owner", CreatedAt = app.Now };
            db.Organizations.Add(o);
            db.Memberships.Add(m);
            var u = await db.Users.FirstAsync(x => x.Id == r.UserId, r.Ct).ConfigureAwait(false);
            var wire = Views.Org(o);
            app.Audit(db, r, o.Id, "organization.create", "organization", o.Id, JsonPatch.Creation(wire));
            app.Audit(db, r, o.Id, "membership.create", "membership", r.UserId!, JsonPatch.Creation(Views.Member(m, u)));
            return Reply.Ok(201, wire, "Location", $"{AforoApp.ApiBase}/orgs/{o.Id}");
        }).ConfigureAwait(false);
    }

    public static async Task<Reply> GetOrg(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (org, _) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        return Reply.Ok(200, Views.Org(org));
    }

    public static async Task<Reply> ListMembers(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.StaffRoles);
        var rows = await db.Memberships.Include(m => m.User).Where(m => m.OrgId == me.OrgId).ToListAsync(r.Ct).ConfigureAwait(false);
        var sorted = rows.OrderBy(m => m.CreatedAt).ThenBy(m => m.Seq).ToList();
        return Reply.Ok(200, app.Page(r, "members:" + me.OrgId, sorted, xs => xs.Select(m => Views.Member(m, m.User!))));
    }

    public static Task<Reply> AddMember(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var data = r.Validated("MembershipCreate");
        var email = data["email"]!.GetValue<string>().ToLowerInvariant();
        var u = await db.Users.FirstOrDefaultAsync(x => x.EmailLower == email, r.Ct).ConfigureAwait(false)
            ?? throw ProblemException.Invalid("/email", "user_unknown"); // issue #3: the oracle answers 422
        if (await db.Memberships.AnyAsync(m => m.OrgId == me.OrgId && m.UserId == u.Id, r.Ct).ConfigureAwait(false))
        {
            throw new ProblemException("member-exists");
        }
        var m = new Membership { OrgId = me.OrgId, UserId = u.Id, Role = data["role"]!.GetValue<string>(), CreatedAt = app.Now };
        db.Memberships.Add(m);
        app.Audit(db, r, me.OrgId, "membership.create", "membership", u.Id, JsonPatch.Creation(Views.Member(m, u)));
        return MemberReply(201, m, u, "Location", $"{AforoApp.ApiBase}/orgs/{me.OrgId}/members/{u.Id}");
    });

    public static async Task<Reply> GetMember(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var (m, u) = await Target(db, r, me.OrgId, r.Param("userId")).ConfigureAwait(false);
        if (me.Role == "member" && m.UserId != me.UserId)
        {
            throw ProblemException.Forbidden();
        }
        return MemberReply(200, m, u);
    }

    public static Task<Reply> UpdateMember(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var (m, u) = await Target(db, r, me.OrgId, r.Param("userId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        r.JsonBody();
        var data = r.Validated("MembershipUpdate");
        AforoApp.IfMatch(r, MemberTag(m));
        var role = data["role"]!.GetValue<string>();
        if (m.Role == "owner" && role != "owner" && await db.Memberships.CountAsync(x => x.OrgId == me.OrgId && x.Role == "owner", r.Ct).ConfigureAwait(false) <= 1)
        {
            throw new ProblemException("last-owner");
        }
        if (m.Role == role)
        {
            return MemberReply(200, m, u); // spec 1.1.0 (#7, RN-09): a no-op keeps version and ETag, no audit
        }
        var before = Views.Member(m, u);
        m.Role = role;
        m.Version++;
        app.Audit(db, r, me.OrgId, "membership.update", "membership", m.UserId, JsonPatch.Diff(before, Views.Member(m, u)));
        return MemberReply(200, m, u);
    });

    public static Task<Reply> RemoveMember(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var (m, _) = await Target(db, r, me.OrgId, r.Param("userId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        AforoApp.IfMatch(r, MemberTag(m));
        if (m.Role == "owner" && await db.Memberships.CountAsync(x => x.OrgId == me.OrgId && x.Role == "owner", r.Ct).ConfigureAwait(false) <= 1)
        {
            throw new ProblemException("last-owner");
        }
        db.Memberships.Remove(m);
        app.Audit(db, r, me.OrgId, "membership.delete", "membership", m.UserId, JsonPatch.Removal());
        return Reply.Ok(204, null);
    });

    // ------------------------------------------------------------ venues

    public static bool ValidTimeZone(string tz)
    {
        if (tz == "UTC")
        {
            return true;
        }
        try
        {
            return tz.Contains('/', StringComparison.Ordinal) && TimeZoneInfo.FindSystemTimeZoneById(tz) is not null;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static Reply VenueReply(int status, Venue v, params string[] headers) =>
        Reply.Ok(status, Views.Venue(v), ["ETag", Views.ETag(v.Id, v.Version), .. headers]);

    private static async Task<Venue> FindVenue(AforoDb db, Req r, string orgId, string id)
    {
        var v = await db.Venues.FirstOrDefaultAsync(x => x.Id == id, r.Ct).ConfigureAwait(false);
        return v is null || v.OrgId != orgId ? throw ProblemException.NotFound() : v;
    }

    public static async Task<Reply> ListVenues(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var vs = (await db.Venues.Where(v => v.OrgId == me.OrgId).ToListAsync(r.Ct).ConfigureAwait(false)).OrderBy(v => v.CreatedAt).ThenBy(v => v.Seq).ToList();
        return Reply.Ok(200, app.Page(r, "venues:" + me.OrgId, vs, xs => xs.Select(Views.Venue)));
    }

    public static Task<Reply> CreateVenue(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var data = r.Validated("VenueCreate");
        var tz = data["timezone"]!.GetValue<string>();
        if (!ValidTimeZone(tz))
        {
            throw ProblemException.Invalid("/timezone", "timezone");
        }
        var v = new Venue
        {
            Id = AforoApp.NewId(),
            OrgId = me.OrgId,
            Name = data["name"]!.GetValue<string>(),
            Address = data["address"]?.GetValue<string>(),
            TimeZone = tz,
            CreatedAt = app.Now,
            UpdatedAt = app.Now,
        };
        db.Venues.Add(v);
        app.Audit(db, r, me.OrgId, "venue.create", "venue", v.Id, JsonPatch.Creation(Views.Venue(v)));
        return VenueReply(201, v, "Location", $"{AforoApp.ApiBase}/orgs/{me.OrgId}/venues/{v.Id}");
    });

    public static async Task<Reply> GetVenue(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        return VenueReply(200, await FindVenue(db, r, me.OrgId, r.Param("venueId")).ConfigureAwait(false));
    }

    public static Task<Reply> UpdateVenue(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var v = await FindVenue(db, r, me.OrgId, r.Param("venueId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        r.JsonBody();
        var data = r.Validated("VenueUpdate");
        if (data["timezone"]?.GetValue<string>() is { } tz && !ValidTimeZone(tz))
        {
            throw ProblemException.Invalid("/timezone", "timezone");
        }
        AforoApp.IfMatch(r, Views.ETag(v.Id, v.Version));
        var before = Views.Venue(v);
        if (data.ContainsKey("name"))
        {
            v.Name = data["name"]!.GetValue<string>();
        }
        if (data.ContainsKey("address"))
        {
            v.Address = data["address"]?.GetValue<string>();
        }
        if (data.ContainsKey("timezone"))
        {
            v.TimeZone = data["timezone"]!.GetValue<string>();
        }
        if (JsonNode.DeepEquals(before, Views.Venue(v)))
        {
            return VenueReply(200, v); // spec 1.1.0 (#7, RN-09): a no-op keeps version and ETag, no audit
        }
        v.Version++;
        v.UpdatedAt = app.Now;
        app.Audit(db, r, me.OrgId, "venue.update", "venue", v.Id, JsonPatch.Diff(before, Views.Venue(v)));
        return VenueReply(200, v);
    });
}
