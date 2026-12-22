using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Prometheus series (exported by OpenTelemetry at /metrics).</summary>
public sealed class AforoMetrics : IDisposable
{
    public const string MeterName = "Aforo";
    private readonly Meter meter = new(MeterName, "1.0.0");
    private readonly Counter<long> requests;
    private readonly Histogram<double> duration;
    private readonly Counter<long> bookings;
    private readonly Counter<long> retries;
    private readonly Counter<long> fallbacks;
    private readonly Counter<long> attempts;

    public AforoMetrics(Func<long> pendingDeliveries)
    {
        requests = meter.CreateCounter<long>("aforo_http_requests", description: "HTTP responses by method, route and status.");
        duration = meter.CreateHistogram<double>("aforo_http_request_duration", "s", "Request latency by route.");
        bookings = meter.CreateCounter<long>("aforo_bookings", description: "Booking outcomes (confirmed, waitlisted, full, promoted).");
        retries = meter.CreateCounter<long>("aforo_booking_conflict_retries", description: "Optimistic booking attempts that lost the race (sheet §3).");
        fallbacks = meter.CreateCounter<long>("aforo_booking_fallbacks", description: "Bookings decided by the conditional UPDATE after the optimistic retries ran out (ADR 0001).");
        attempts = meter.CreateCounter<long>("aforo_webhook_attempts", description: "Webhook attempts by resulting delivery status.");
        meter.CreateObservableGauge("aforo_outbox_pending", pendingDeliveries, description: "Pending webhook deliveries.");
    }

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" };

    public void Request(string method, string route, int status, TimeSpan elapsed)
    {
        var m = Methods.Contains(method) ? method : "other"; // bounded label values
        requests.Add(1, new("method", m), new("route", route), new("status", status));
        duration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("route", route));
    }

    public void Booking(string outcome) => bookings.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void ConflictRetry() => retries.Add(1);

    public void Fallback() => fallbacks.Add(1);

    public void Attempt(string outcome) => attempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Dispose() => meter.Dispose();
}

/// <summary>Collaborators and the helpers shared by every use case.</summary>
public sealed class AforoApp
{
    public required Settings Settings { get; init; }
    public required Store Store { get; init; }
    public required IClock Clock { get; init; }
    public required TokenIssuer Issuer { get; init; }
    public required Signer Signer { get; init; }
    public required SecretBox Box { get; init; }
    public required ProblemCatalog Catalog { get; init; }
    public required SeedFile Seed { get; init; }
    public required string SeedHash { get; init; }
    public required RateLimiter Limiter { get; init; }
    public required AforoMetrics Metrics { get; init; }
    public required ILogger Log { get; init; }
    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Crypto.SystemResolve;
    public Action Wake { get; set; } = () => { };
    public Func<bool> DispatcherAlive { get; set; } = () => true;
    public byte[] OpenApiJson { get; init; } = [];
    public InFlight InFlight { get; } = new();
    private volatile bool draining;

    public bool Draining => draining;

    public void Drain() => draining = true;

    private volatile bool warm;

    /// <summary>False until the start-up warm-up has run (ADR 0008): /readyz answers 503 meanwhile.</summary>
    public bool Warm => warm;

    public void MarkWarm() => warm = true;

    public DateTime Now => Clock.Now;

    public const string ApiBase = "/api/v1";
    public static readonly string[] StaffRoles = ["staff", "owner"];
    public static readonly string[] OwnerRole = ["owner"];

    public static string NewId() => Guid.CreateVersion7().ToString();

    // ------------------------------------------------------------ test mode

    public async Task ResetAsync(CancellationToken ct)
    {
        await Store.WriteAsync(async db =>
        {
            await SeedLoader.ResetAsync(db, Seed, SeedHash, Box.Seal, ct).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
        Limiter.Clear();
        InFlight.Clear();
    }

    // ------------------------------------------------------------ auth

    public async Task Authenticate(Req r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var h = r.Header("Authorization");
        if (h is null || !h.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            throw new ProblemException("unauthorized");
        }
        var sub = await Issuer.VerifyAsync(h["Bearer ".Length..].Trim(), Now).ConfigureAwait(false);
        if (sub is null)
        {
            throw new ProblemException("unauthorized");
        }
        await using var db = Store.NewContext();
        if (!await db.Users.AnyAsync(u => u.Id == sub, r.Ct).ConfigureAwait(false))
        {
            throw new ProblemException("unauthorized");
        }
        r.UserId = sub;
    }

    // ------------------------------------------------------------ tenancy (spec §3.1 steps 2-3)

    public static async Task<(Organization Org, Membership Me)> Member(AforoDb db, Req r, string orgId)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(r);
        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId, r.Ct).ConfigureAwait(false);
        var me = org is null ? null : await db.Memberships.FirstOrDefaultAsync(m => m.OrgId == orgId && m.UserId == r.UserId, r.Ct).ConfigureAwait(false);
        return org is null || me is null ? throw ProblemException.NotFound() : (org, me);
    }

    public static void RequireRole(Membership me, string[] roles)
    {
        ArgumentNullException.ThrowIfNull(me);
        if (!roles.Contains(me.Role, StringComparer.Ordinal))
        {
            throw ProblemException.Forbidden();
        }
    }

    public static async Task<Event> VisibleEvent(AforoDb db, Membership me, string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(me);
        var e = await db.Events.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return e is null || e.OrgId != me.OrgId || (e.Status == EventStatus.Draft && me.Role == "member") ? throw ProblemException.NotFound() : e;
    }

    public static async Task<Booking> VisibleBooking(AforoDb db, Req r, Membership me, string id)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(me);
        var b = await db.Bookings.FirstOrDefaultAsync(x => x.Id == id, r.Ct).ConfigureAwait(false);
        return b is null || b.OrgId != me.OrgId || (me.Role == "member" && b.UserId != r.UserId) ? throw ProblemException.NotFound() : b;
    }

    /// <summary>RN-09 / spec §3.4: missing → 428, stale → 412 (after the body is valid).</summary>
    public static void IfMatch(Req r, string current)
    {
        ArgumentNullException.ThrowIfNull(r);
        var h = r.Header("If-Match");
        if (h is not null && (h.Length < 1 || h.Length > 128))
        {
            throw ProblemException.Malformed("If-Match", "length");
        }
        if (string.IsNullOrWhiteSpace(h))
        {
            throw new ProblemException("precondition-required");
        }
        var tags = h.Split(',').Select(t => t.Trim()).Select(t => t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t);
        if (!tags.Any(t => t == "*" || t == current))
        {
            throw new ProblemException("precondition-failed");
        }
    }

    /// <summary>Appends an AuditEntry (RN-12); system = true records a null actor (promotions).</summary>
    public void Audit(AforoDb db, Req r, string orgId, string action, string type, string id, JsonArray patch, bool system = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(patch);
        db.AuditEntries.Add(new AuditEntry
        {
            Id = NewId(),
            OrgId = orgId,
            At = Now,
            ActorId = system ? null : r.UserId,
            Action = action,
            ResourceType = type,
            ResourceId = id,
            PatchJson = patch.ToJsonString(Json.Options),
            TraceId = r.TraceId,
        });
    }

    /// <summary>
    /// Transactional outbox (spec §3.6): one delivery per active subscription of the organization that
    /// listens to the event type, written with the change. Subscriptions are read once per transaction.
    /// </summary>
    public async Task Emit(AforoDb db, Req r, TxState st, string orgId, string eventType, string resourceId, JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(st);
        if (!st.Subs.TryGetValue(orgId, out var subs))
        {
            subs = await db.WebhookSubscriptions.AsNoTracking().Where(w => w.OrgId == orgId && w.Active).OrderBy(w => w.Seq).ToListAsync(r.Ct).ConfigureAwait(false);
            st.Subs[orgId] = subs;
        }
        var payloadId = NewId();
        byte[]? body = null;
        foreach (var w in subs.Where(w => JsonSerializer.Deserialize<string[]>(w.EventsJson)!.Contains(eventType, StringComparer.Ordinal)))
        {
            body ??= JsonSerializer.SerializeToUtf8Bytes(new JsonObject
            {
                ["id"] = payloadId,
                ["type"] = eventType,
                ["occurredAt"] = Timestamps.Format(Now),
                ["orgId"] = orgId,
                ["data"] = data.DeepClone(),
            }, Json.Options);
            db.WebhookDeliveries.Add(new WebhookDelivery
            {
                Id = NewId(),
                WebhookId = w.Id,
                OrgId = orgId,
                EventType = eventType,
                PayloadId = payloadId,
                ResourceId = resourceId,
                Body = body,
                TraceId = r.TraceId,
                Status = "pending",
                NextAttemptAt = Now,
                DueUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CreatedAt = Now,
            });
            st.Emitted = true;
        }
    }

    /// <summary>Runs a mutation in the write transaction and wakes the dispatcher after a commit with deliveries.</summary>
    public async Task<Reply> Tx(Req r, Func<AforoDb, TxState, Task<Reply>> fn, System.Data.IsolationLevel? isolation = null)
    {
        ArgumentNullException.ThrowIfNull(r);
        var st = new TxState();
        var reply = await Store.WriteAsync(db =>
        {
            st.Reset(); // SQL Server may run the transaction again from the start
            return fn(db, st);
        }, isolation, r.Ct).ConfigureAwait(false);
        if (st.Emitted)
        {
            Wake();
        }
        return reply;
    }

    // ------------------------------------------------------------ pagination (spec §3.3)

    // K tags the purpose: one HMAC key signs cursors and calendar tokens (review S8).
    private sealed record CursorPayload(string S, int O, string K = "page");

    /// <summary>The validated page window: limit 1..100 (default 20) and the offset of a cursor bound to scope and filters.</summary>
    private (string Bound, int Offset, int Limit) Window(Req r, string scope)
    {
        ArgumentNullException.ThrowIfNull(r);
        var limit = 20;
        if (r.Query.TryGetValue("limit", out var raw))
        {
            if (raw.Length == 0 || !raw.All(char.IsAsciiDigit) || !int.TryParse(raw, out limit) || limit is < 1 or > 100)
            {
                throw ProblemException.Malformed("limit", "range");
            }
        }
        var filters = new StringBuilder();
        foreach (var (k, v) in r.Query.Where(q => q.Key is not "limit" and not "cursor").OrderBy(q => q.Key, StringComparer.Ordinal))
        {
            filters.Append(k).Append('=').Append(v).Append('&');
        }
        var bound = scope + "?" + filters;
        var offset = 0;
        if (r.Query.TryGetValue("cursor", out var cursor))
        {
            var payload = Signer.Verify(cursor);
            CursorPayload? c = null;
            try
            {
                c = payload is null ? null : JsonSerializer.Deserialize<CursorPayload>(payload);
            }
            catch (JsonException)
            {
            }
            if (c is null || c.K != "page" || c.S != bound || c.O < 0)
            {
                throw new ProblemException("invalid-cursor");
            }
            offset = c.O;
        }
        return (bound, offset, limit);
    }

    private string? NextCursor(string bound, int offset) =>
        Signer.Sign(JsonSerializer.SerializeToUtf8Bytes(new CursorPayload(bound, offset)));

    /// <summary>Pages an in-memory list (small, bounded collections: orgs, members, venues, webhooks, events).</summary>
    public JsonObject Page<T>(Req r, string scope, IReadOnlyList<T> items, Func<IEnumerable<T>, IEnumerable<JsonNode>> render)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(render);
        var (bound, offset, limit) = Window(r, scope);
        var data = new JsonArray([.. render(items.Skip(offset).Take(limit))]);
        return new JsonObject { ["data"] = data, ["nextCursor"] = offset + limit < items.Count ? NextCursor(bound, offset + limit) : null };
    }

    /// <summary>Pages in SQL: only limit + 1 rows of an ordered query are read and rendered (growing tables, review C4/S3).</summary>
    public async Task<JsonObject> PageAsync<T>(Req r, string scope, IQueryable<T> ordered, Func<List<T>, Task<IEnumerable<JsonNode>>> render)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(render);
        var (bound, offset, limit) = Window(r, scope);
        var rows = await ordered.Skip(offset).Take(limit + 1).ToListAsync(r.Ct).ConfigureAwait(false);
        var more = rows.Count > limit;
        var data = new JsonArray([.. await render(rows.Take(limit).ToList()).ConfigureAwait(false)]);
        return new JsonObject { ["data"] = data, ["nextCursor"] = more ? NextCursor(bound, offset + limit) : null };
    }

    public static string? EnumParam(Req r, string name, params string[] allowed)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.Query.TryGetValue(name, out var v) && !allowed.Contains(v, StringComparer.Ordinal))
        {
            throw ProblemException.Malformed(name, "enum");
        }
        return r.Query.GetValueOrDefault(name);
    }

    public static string? UuidParam(Req r, string name)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.Query.TryGetValue(name, out var v) && !Validator.Uuid().IsMatch(v))
        {
            throw ProblemException.Malformed(name, "format");
        }
        return r.Query.GetValueOrDefault(name)?.ToLowerInvariant();
    }

    public static DateTime? TimeParam(Req r, string name)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!r.Query.TryGetValue(name, out var v))
        {
            return null;
        }
        return Timestamps.TryParse(v, out var t) ? t : throw ProblemException.Malformed(name, "format");
    }
}

/// <summary>What a write transaction did that matters after the commit.</summary>
public sealed class TxState
{
    public bool Emitted { get; set; }
    public Dictionary<string, List<WebhookSubscription>> Subs { get; } = new(StringComparer.Ordinal);

    /// <summary>Forgets what a rolled-back attempt did.</summary>
    public void Reset()
    {
        Emitted = false;
        Subs.Clear();
    }
}

/// <summary>"In progress" markers of idempotency keys (RN-05), in process for local-lite.</summary>
public sealed class InFlight
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> keys = new(StringComparer.Ordinal);

    public bool TryClaim(string user, string key) => keys.TryAdd(user + ":" + key, 0);

    public void Release(string user, string key) => keys.TryRemove(user + ":" + key, out _);

    public void Clear() => keys.Clear();
}
