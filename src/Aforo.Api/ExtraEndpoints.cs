using System.Text.Json;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Calendar feed and tokens, webhooks and deliveries, audit log.</summary>
public static class ExtraEndpoints
{
    private sealed record CalendarClaims(string O, string T, string K = "calendar"); // K: purpose tag (review S8)

    private static readonly string[] AuditTypes = ["organization", "membership", "invitation", "venue", "event", "booking", "webhook", "calendar_token"];

    public static Task<Reply> CreateCalendarToken(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var t = new CalendarToken { Id = AforoApp.NewId(), OrgId = me.OrgId, CreatedAt = app.Now };
        db.CalendarTokens.Add(t);
        var token = app.Signer.Sign(JsonSerializer.SerializeToUtf8Bytes(new CalendarClaims(me.OrgId, t.Id)));
        var rep = new JsonObject { ["id"] = t.Id, ["orgId"] = me.OrgId, ["createdAt"] = Timestamps.Format(t.CreatedAt) };
        app.Audit(db, r, me.OrgId, "calendar_token.create", "calendar_token", t.Id, JsonPatch.Creation(rep));
        return Reply.Ok(201, new JsonObject
        {
            ["id"] = t.Id,
            ["token"] = token,
            ["url"] = $"{AforoApp.ApiBase}/orgs/{me.OrgId}/calendar.ics?token={token}",
            ["createdAt"] = Timestamps.Format(t.CreatedAt),
        }, "Cache-Control", "no-store");
    });

    public static Task<Reply> RevokeCalendarToken(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var id = r.Param("tokenId");
        var t = await db.CalendarTokens.FirstOrDefaultAsync(x => x.Id == id, r.Ct).ConfigureAwait(false);
        if (t is null || t.OrgId != me.OrgId)
        {
            throw ProblemException.NotFound(); // looked up before the role check
        }
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        if (!t.Revoked) // revoking twice is 204 (issue #16, the oracle's answer)
        {
            t.Revoked = true;
            app.Audit(db, r, me.OrgId, "calendar_token.revoke", "calendar_token", t.Id,
                [new JsonObject { ["op"] = "add", ["path"] = "/revoked", ["value"] = true }]);
        }
        return Reply.Ok(204, null);
    });

    /// <summary>Public: any invalid, tampered, foreign or revoked token is 404.</summary>
    public static async Task<Reply> CalendarFeed(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var orgId = r.Param("orgId");
        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId, r.Ct).ConfigureAwait(false) ?? throw ProblemException.NotFound();
        CalendarClaims? claims = null;
        if (app.Signer.Verify(r.Query.GetValueOrDefault("token")) is { } payload)
        {
            try
            {
                claims = JsonSerializer.Deserialize<CalendarClaims>(payload);
            }
            catch (JsonException)
            {
            }
        }
        if (claims is null || claims.K != "calendar" || claims.O != orgId)
        {
            throw ProblemException.NotFound();
        }
        var t = await db.CalendarTokens.FirstOrDefaultAsync(x => x.Id == claims.T, r.Ct).ConfigureAwait(false);
        if (t is null || t.Revoked || t.OrgId != orgId)
        {
            throw ProblemException.NotFound();
        }
        var events = await (from e in db.Events
                            join v in db.Venues on e.VenueId equals v.Id
                            where e.OrgId == orgId && e.Status == EventStatus.Published
                            select new { e, v.Name }).ToListAsync(r.Ct).ConfigureAwait(false);
        var feed = events.OrderBy(x => x.e.Start).ThenBy(x => x.e.Seq)
            .Select(x => new FeedEvent(x.e.Id, x.e.Title, x.e.Description, x.e.Start, x.e.End, x.Name, x.e.UpdatedAt)).ToList();
        return new Reply(200, Raw: System.Text.Encoding.UTF8.GetBytes(Calendar.Render(org.Name, feed, app.Now)),
            Media: "text/calendar; charset=utf-8", Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cache-Control"] = "no-store" });
    }

    // ------------------------------------------------------------ webhooks (spec §3.6)

    private static async Task<WebhookSubscription> FindWebhook(AforoDb db, Req r, string orgId, string id)
    {
        var w = await db.WebhookSubscriptions.FirstOrDefaultAsync(x => x.Id == id, r.Ct).ConfigureAwait(false);
        return w is null || w.OrgId != orgId ? throw ProblemException.NotFound() : w;
    }

    /// <summary>SSRF guard: test mode allows loopback; otherwise https and every address global.</summary>
    public static async Task<bool> UrlAllowed(AforoApp app, string url, CancellationToken ct) =>
        app.Settings.TestMode || await Crypto.PublicHttpsAsync(url, app.Resolve, ct).ConfigureAwait(false);

    public static async Task<Reply> ListWebhooks(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var ws = (await db.WebhookSubscriptions.Where(w => w.OrgId == me.OrgId).ToListAsync(r.Ct).ConfigureAwait(false)).OrderBy(w => w.CreatedAt).ThenBy(w => w.Seq).ToList();
        return Reply.Ok(200, app.Page(r, "webhooks:" + me.OrgId, ws, xs => xs.Select(Views.Webhook)));
    }

    public static async Task<Reply> CreateWebhook(AforoApp app, Req r)
    {
        // 404 → 403 → 422 and the DNS lookup of the SSRF guard run before the write gate.
        JsonObject data;
        await using (var read = app.Store.NewContext())
        {
            var (_, me0) = await AforoApp.Member(read, r, r.Param("orgId")).ConfigureAwait(false);
            AforoApp.RequireRole(me0, AforoApp.OwnerRole);
            data = r.Validated("WebhookSubscriptionCreate");
        }
        if (!await UrlAllowed(app, data["url"]!.GetValue<string>(), r.Ct).ConfigureAwait(false))
        {
            throw ProblemException.Invalid("/url", "url_private");
        }
        return await app.Tx(r, async (db, _) =>
        {
            var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
            AforoApp.RequireRole(me, AforoApp.OwnerRole);
            var secret = "whsec_" + Crypto.RandomHex(32);
            var w = new WebhookSubscription
            {
                Id = AforoApp.NewId(),
                OrgId = me.OrgId,
                Url = data["url"]!.GetValue<string>(),
                EventsJson = JsonSerializer.Serialize(data["events"]!.AsArray().Select(x => x!.GetValue<string>())),
                Description = data["description"]?.GetValue<string>(),
                SealedSecret = app.Box.Seal(secret),
                CreatedAt = app.Now,
            };
            db.WebhookSubscriptions.Add(w);
            var wire = Views.Webhook(w);
            app.Audit(db, r, me.OrgId, "webhook.create", "webhook", w.Id, JsonPatch.Creation(wire));
            var body = (JsonObject)wire.DeepClone();
            body["secret"] = secret;
            return Reply.Ok(201, body, "ETag", Views.ETag(w.Id, w.Version), "Location", $"{AforoApp.ApiBase}/orgs/{me.OrgId}/webhooks/{w.Id}", "Cache-Control", "no-store");
        }).ConfigureAwait(false);
    }

    public static async Task<Reply> GetWebhook(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var w = await FindWebhook(db, r, me.OrgId, r.Param("webhookId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        return Reply.Ok(200, Views.Webhook(w), "ETag", Views.ETag(w.Id, w.Version));
    }

    public static Task<Reply> DeleteWebhook(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var w = await FindWebhook(db, r, me.OrgId, r.Param("webhookId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        AforoApp.IfMatch(r, Views.ETag(w.Id, w.Version));
        await db.WebhookDeliveries.Where(d => d.WebhookId == w.Id).ExecuteDeleteAsync(r.Ct).ConfigureAwait(false);
        db.WebhookSubscriptions.Remove(w);
        app.Audit(db, r, me.OrgId, "webhook.delete", "webhook", w.Id, JsonPatch.Removal());
        return Reply.Ok(204, null);
    });

    public static async Task<Reply> ListDeliveries(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var w = await FindWebhook(db, r, me.OrgId, r.Param("webhookId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var ds = db.WebhookDeliveries.Where(d => d.WebhookId == w.Id).OrderByDescending(d => d.Seq);
        return Reply.Ok(200, await app.PageAsync(r, "deliveries:" + w.Id, ds, xs => Task.FromResult(xs.Select(Views.Delivery).Cast<JsonNode>())).ConfigureAwait(false));
    }

    /// <summary>One immediate attempt of the same delivery (spec §3.6): 202.</summary>
    public static Task<Reply> Redeliver(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var w = await FindWebhook(db, r, me.OrgId, r.Param("webhookId")).ConfigureAwait(false);
        var id = r.Param("deliveryId");
        var d = await db.WebhookDeliveries.FirstOrDefaultAsync(x => x.Id == id, r.Ct).ConfigureAwait(false);
        if (d is null || d.WebhookId != w.Id)
        {
            throw ProblemException.NotFound();
        }
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (d.LeaseUntilUnixMs > nowMs)
        {
            d.RedeliverRequested = true; // an attempt is running: one more right after it
        }
        else
        {
            d.Status = "pending";
            d.NextAttemptAt = app.Now;
            d.DueUnixMs = nowMs;
        }
        st.Emitted = true;
        return Reply.Ok(202, Views.Delivery(d));
    });

    public static async Task<Reply> ListAudit(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var type = AforoApp.EnumParam(r, "resourceType", AuditTypes);
        var id = AforoApp.UuidParam(r, "resourceId");
        var items = db.AuditEntries.Where(a => a.OrgId == me.OrgId && (type == null || a.ResourceType == type) && (id == null || a.ResourceId == id))
            .OrderByDescending(a => a.Seq);
        return Reply.Ok(200, await app.PageAsync(r, "audit:" + me.OrgId, items, xs => Task.FromResult(xs.Select(Views.Audit).Cast<JsonNode>())).ConfigureAwait(false));
    }

    // ------------------------------------------------------------ operational

    public static Task<Reply> Healthz(AforoApp app, Req r) => Task.FromResult(Reply.Ok(200, new JsonObject { ["status"] = "ok" }));

    public static async Task<Reply> Readyz(AforoApp app, Req r)
    {
        if (app.Draining)
        {
            return Reply.Ok(503, new JsonObject { ["status"] = "down", ["checks"] = new JsonObject { ["shutdown"] = "draining" } });
        }
        if (!app.Warm)
        {
            return Reply.Ok(503, new JsonObject { ["status"] = "down", ["checks"] = new JsonObject { ["warmup"] = "pending" } });
        }
        var store = await app.Store.PingAsync(r.Ct).ConfigureAwait(false);
        var outbox = app.DispatcherAlive();
        var ok = store && outbox;
        return Reply.Ok(ok ? 200 : 503, new JsonObject
        {
            ["status"] = ok ? "ok" : "down",
            ["checks"] = new JsonObject
            {
                ["store"] = store ? "ok" : "down",
                ["outbox"] = outbox ? "ok" : "down",
                ["version"] = typeof(AforoApp).Assembly.GetName().Version?.ToString() ?? "dev",
            },
        });
    }

    public static Task<Reply> OpenApi(AforoApp app, Req r) => Task.FromResult(new Reply(200, Raw: app.OpenApiJson, Media: "application/json"));

    public static Task<Reply> Jwks(AforoApp app, Req r) => Task.FromResult(new Reply(200, Raw: JsonSerializer.SerializeToUtf8Bytes(app.Issuer.Jwks()), Media: "application/json"));
}
