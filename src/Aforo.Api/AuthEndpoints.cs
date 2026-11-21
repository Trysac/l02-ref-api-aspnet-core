using System.Globalization;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>register, login, refresh, logout, me and the test-mode endpoints (spec §3.2, §3.9).</summary>
public static class AuthEndpoints
{
    private static readonly TimeSpan RefreshTtl = TimeSpan.FromDays(14);
    private static readonly string[] NoStore = ["Cache-Control", "no-store"];

    private static JsonObject TokenPair(AforoApp app, AforoDb db, User u, string? family)
    {
        var refresh = Crypto.RandomToken(32);
        db.RefreshTokens.Add(new RefreshToken
        {
            TokenHash = Crypto.Sha256Hex(refresh),
            UserId = u.Id,
            FamilyId = family ?? AforoApp.NewId(),
            ExpiresAt = app.Now + RefreshTtl,
        });
        return new JsonObject
        {
            ["accessToken"] = app.Issuer.Issue(u.Id, app.Now),
            ["refreshToken"] = refresh,
            ["tokenType"] = "Bearer",
            ["expiresIn"] = 900,
            ["user"] = Views.User(u),
        };
    }

    public static async Task<Reply> Register(AforoApp app, Req r)
    {
        var data = r.Validated("RegisterRequest");
        var hash = await PasswordHasher.HashAsync(data["password"]!.GetValue<string>(), r.Ct).ConfigureAwait(false); // outside the write gate
        return await app.Tx(r, async (db, _) =>
        {
            var email = data["email"]!.GetValue<string>();
            var lower = email.ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.EmailLower == lower, r.Ct).ConfigureAwait(false))
            {
                throw new ProblemException("email-taken");
            }
            var u = new User
            {
                Id = AforoApp.NewId(),
                Email = email,
                EmailLower = email.ToLowerInvariant(),
                DisplayName = data["displayName"]!.GetValue<string>(),
                Locale = data["locale"]?.GetValue<string>() ?? "en",
                PasswordHash = hash,
                CreatedAt = app.Now,
            };
            db.Users.Add(u);
            return Reply.Ok(201, TokenPair(app, db, u, null), NoStore);
        }).ConfigureAwait(false);
    }

    public static async Task<Reply> Login(AforoApp app, Req r)
    {
        var data = r.Validated("LoginRequest");
        User? u;
        await using (var read = app.Store.NewContext())
        {
            var email = data["email"]!.GetValue<string>().ToLowerInvariant();
            u = await read.Users.FirstOrDefaultAsync(x => x.EmailLower == email, r.Ct).ConfigureAwait(false);
        }
        // Equal work for an unknown email; argon2 runs outside the write gate.
        var match = await PasswordHasher.VerifyAsync(u?.PasswordHash ?? app.SeedHash, data["password"]!.GetValue<string>(), r.Ct).ConfigureAwait(false);
        if (u is null || !match)
        {
            throw new ProblemException("invalid-credentials");
        }
        return await app.Tx(r, (db, _) => Task.FromResult(Reply.Ok(200, TokenPair(app, db, u, null), NoStore))).ConfigureAwait(false);
    }

    /// <summary>Rotation; reusing a rotated token revokes the whole family (committed) → refresh-reused.</summary>
    public static async Task<Reply> Refresh(AforoApp app, Req r)
    {
        var data = r.Validated("RefreshRequest");
        var hash = Crypto.Sha256Hex(data["refreshToken"]!.GetValue<string>());
        var reused = false;
        var reply = await app.Tx(r, async (db, _) =>
        {
            var rec = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, r.Ct).ConfigureAwait(false);
            if (rec is null)
            {
                throw new ProblemException("unauthorized");
            }
            var revoked = await db.RevokedFamilies.AnyAsync(f => f.FamilyId == rec.FamilyId, r.Ct).ConfigureAwait(false);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == rec.UserId, r.Ct).ConfigureAwait(false);
            if (revoked || u is null || rec.ExpiresAt <= app.Now)
            {
                throw new ProblemException("unauthorized");
            }
            if (rec.Used)
            {
                db.RevokedFamilies.Add(new RevokedFamily { FamilyId = rec.FamilyId });
                reused = true;
                return Reply.Ok(401, null); // the revocation commits; the problem is rendered below
            }
            rec.Used = true;
            return Reply.Ok(200, TokenPair(app, db, u, rec.FamilyId), NoStore);
        }).ConfigureAwait(false);
        return reused ? throw new ProblemException("refresh-reused") : reply;
    }

    public static async Task<Reply> Logout(AforoApp app, Req r)
    {
        var data = r.Validated("RefreshRequest");
        var hash = Crypto.Sha256Hex(data["refreshToken"]!.GetValue<string>());
        return await app.Tx(r, async (db, _) =>
        {
            var rec = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, r.Ct).ConfigureAwait(false);
            if (rec is not null && rec.UserId == r.UserId && !await db.RevokedFamilies.AnyAsync(f => f.FamilyId == rec.FamilyId, r.Ct).ConfigureAwait(false))
            {
                db.RevokedFamilies.Add(new RevokedFamily { FamilyId = rec.FamilyId });
            }
            return Reply.Ok(204, null);
        }).ConfigureAwait(false);
    }

    public static async Task<Reply> Me(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var u = await db.Users.FirstAsync(x => x.Id == r.UserId, r.Ct).ConfigureAwait(false);
        var ms = await (from m in db.Memberships
                        join o in db.Organizations on m.OrgId equals o.Id
                        where m.UserId == u.Id
                        orderby o.Seq
                        select new { m.OrgId, m.Role }).ToListAsync(r.Ct).ConfigureAwait(false);
        var body = Views.User(u);
        body["memberships"] = new JsonArray([.. ms.Select(m => (JsonNode)new JsonObject { ["orgId"] = m.OrgId, ["role"] = m.Role })]);
        return Reply.Ok(200, body, NoStore);
    }

    // ------------------------------------------------------------ test mode (spec §3.9)

    public static async Task<Reply> TestReset(AforoApp app, Req r)
    {
        await app.ResetAsync(r.Ct).ConfigureAwait(false);
        return Reply.Ok(204, null);
    }

    public static async Task<Reply> TestFingerprint(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var events = await db.Events.ToListAsync(r.Ct).ConfigureAwait(false);
        var bookings = await db.Bookings.Select(b => new { b.Status, b.Seats }).ToListAsync(r.Ct).ConfigureAwait(false);
        var byEvent = new JsonObject();
        foreach (var g in events.GroupBy(e => Views.WireStatus(e, app.Now)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            byEvent[g.Key] = g.Count();
        }
        var byBooking = new JsonObject();
        foreach (var g in bookings.GroupBy(b => b.Status).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            byBooking[g.Key] = g.Count();
        }
        // Recomputed from the bookings (the source of truth), so drift of the stored counters shows.
        return Reply.Ok(200, new JsonObject
        {
            ["seedVersion"] = app.Seed.Version,
            ["counts"] = new JsonObject
            {
                ["organizations"] = await db.Organizations.CountAsync(r.Ct).ConfigureAwait(false),
                ["users"] = await db.Users.CountAsync(r.Ct).ConfigureAwait(false),
                ["memberships"] = await db.Memberships.CountAsync(r.Ct).ConfigureAwait(false),
                ["venues"] = await db.Venues.CountAsync(r.Ct).ConfigureAwait(false),
                ["events"] = events.Count,
                ["bookings"] = bookings.Count,
                ["webhookSubscriptions"] = await db.WebhookSubscriptions.CountAsync(r.Ct).ConfigureAwait(false),
            },
            ["checksums"] = new JsonObject
            {
                ["seatsTaken"] = bookings.Where(b => Rules.Seated(b.Status)).Sum(b => b.Seats),
                ["waitlistTaken"] = bookings.Where(b => b.Status == BookingStatus.Waitlisted).Sum(b => b.Seats),
                ["eventsByStatus"] = byEvent,
                ["bookingsByStatus"] = byBooking,
            },
        });
    }

    public static async Task<Reply> TestUsers(AforoApp app, Req r)
    {
        var data = r.Validated("TestUsersRequest");
        return await app.Tx(r, async (db, _) =>
        {
            var orgId = data["orgId"]!.GetValue<string>().ToLowerInvariant();
            if (!await db.Organizations.AnyAsync(o => o.Id == orgId, r.Ct).ConfigureAwait(false))
            {
                throw ProblemException.NotFound();
            }
            var role = data["role"]?.GetValue<string>() ?? "member";
            var count = (int)data["count"]!.GetValue<double>();
            var prefix = data["emailPrefix"]!.GetValue<string>();
            var emails = Enumerable.Range(1, count).Select(n => string.Create(CultureInfo.InvariantCulture, $"{prefix}-{n:000}@aforo.example")).ToList();
            if (await db.Users.AnyAsync(u => emails.Contains(u.EmailLower), r.Ct).ConfigureAwait(false))
            {
                throw new ProblemException("email-taken");
            }
            var users = new JsonArray();
            foreach (var email in emails)
            {
                var u = new User
                {
                    Id = AforoApp.NewId(),
                    Email = email,
                    EmailLower = email,
                    DisplayName = email.Split('@')[0],
                    Locale = "en",
                    PasswordHash = app.SeedHash,
                    CreatedAt = app.Now,
                };
                db.Users.Add(u);
                db.Memberships.Add(new Membership { OrgId = orgId, UserId = u.Id, Role = role, CreatedAt = app.Now });
                users.Add(new JsonObject { ["id"] = u.Id, ["email"] = email, ["accessToken"] = app.Issuer.Issue(u.Id, app.Now) });
            }
            return Reply.Ok(201, new JsonObject { ["users"] = users });
        }).ConfigureAwait(false);
    }
}
