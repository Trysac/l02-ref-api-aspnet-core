using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Wire representations (OpenAPI component schemas), in contract field order.</summary>
public static class Views
{
    /// <summary>Strong ETag derived only from id and version (spec §3.4).</summary>
    public static string ETag(string id, int version) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{id}:{version}"))))[..16] + "\"";

    public static JsonObject User(User u) => new()
    {
        ["id"] = u.Id,
        ["email"] = u.Email,
        ["displayName"] = u.DisplayName,
        ["locale"] = u.Locale,
    };

    public static JsonObject Org(Organization o) => new()
    {
        ["id"] = o.Id,
        ["name"] = o.Name,
        ["slug"] = o.Slug,
        ["locale"] = o.Locale,
        ["createdAt"] = Timestamps.Format(o.CreatedAt),
    };

    public static JsonObject Member(Membership m, User u) => new()
    {
        ["orgId"] = m.OrgId,
        ["userId"] = m.UserId,
        ["role"] = m.Role,
        ["displayName"] = u.DisplayName,
        ["email"] = u.Email,
        ["version"] = m.Version,
        ["createdAt"] = Timestamps.Format(m.CreatedAt),
    };

    /// <summary>The `Invitation` schema (spec 2.0, RN-15): nothing in it depends on whether the email has an account.</summary>
    public static JsonObject Invitation(Invitation i, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(i);
        return new()
        {
            ["id"] = i.Id,
            ["orgId"] = i.OrgId,
            ["email"] = i.EmailLower,
            ["role"] = i.Role,
            ["status"] = i.WireStatus(now),
            ["createdAt"] = Timestamps.Format(i.CreatedAt),
            ["expiresAt"] = Timestamps.Format(i.ExpiresAt),
        };
    }

    /// <summary>`MyInvitation`: the invitation plus the organization name, its only extra field.</summary>
    public static JsonObject MyInvitation(Invitation i, string orgName, DateTime now)
    {
        var o = Invitation(i, now);
        o.Insert(2, "orgName", orgName);
        return o;
    }

    public static JsonObject Venue(Venue v) => new()
    {
        ["id"] = v.Id,
        ["orgId"] = v.OrgId,
        ["name"] = v.Name,
        ["address"] = v.Address,
        ["timezone"] = v.TimeZone,
        ["version"] = v.Version,
        ["createdAt"] = Timestamps.Format(v.CreatedAt),
        ["updatedAt"] = Timestamps.Format(v.UpdatedAt),
    };

    public static string WireStatus(Event e, DateTime now) => Rules.WireStatus(e.Status, e.End, now);

    public static JsonObject Event(Event e, DateTime now) => new()
    {
        ["id"] = e.Id,
        ["orgId"] = e.OrgId,
        ["venueId"] = e.VenueId,
        ["title"] = e.Title,
        ["description"] = e.Description,
        ["start"] = Timestamps.Format(e.Start),
        ["end"] = Timestamps.Format(e.End),
        ["capacity"] = e.Capacity,
        ["waitlistEnabled"] = e.WaitlistEnabled,
        ["cancellationWindowMinutes"] = e.CancellationWindowMinutes,
        ["status"] = WireStatus(e, now),
        ["seatsTaken"] = e.SeatsTaken,
        ["waitlistTaken"] = e.WaitlistTaken,
        ["version"] = e.Version,
        ["createdAt"] = Timestamps.Format(e.CreatedAt),
        ["updatedAt"] = Timestamps.Format(e.UpdatedAt),
    };

    public static JsonObject Availability(Event e, DateTime now) => new()
    {
        ["eventId"] = e.Id,
        ["status"] = WireStatus(e, now),
        ["capacity"] = e.Capacity,
        ["seatsTaken"] = e.SeatsTaken,
        ["seatsAvailable"] = Math.Max(0, e.Capacity - e.SeatsTaken),
        ["waitlistEnabled"] = e.WaitlistEnabled,
        ["waitlistCapacity"] = Rules.WaitlistCapacity(e.Capacity, e.WaitlistEnabled),
        ["waitlistTaken"] = e.WaitlistTaken,
        ["version"] = e.Version,
    };

    public static string AvailabilityETag(JsonObject a)
    {
        var key = $"{a["eventId"]}:{a["version"]}:{a["seatsTaken"]}:{a["waitlistTaken"]}:{a["status"]}";
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16] + "\"";
    }

    /// <summary>1-based FIFO positions of an event's waitlisted bookings.</summary>
    public static async Task<Dictionary<string, int>> Positions(AforoDb db, string eventId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var waiting = await db.Bookings.AsNoTracking().Where(b => b.EventId == eventId && b.Status == BookingStatus.Waitlisted)
            .Select(b => new { b.Id, b.CreatedAt, b.Seq }).ToListAsync(ct).ConfigureAwait(false);
        return waiting.OrderBy(b => b.CreatedAt).ThenBy(b => b.Seq).Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i + 1, StringComparer.Ordinal);
    }

    public static JsonObject Booking(Booking b, IReadOnlyDictionary<string, int>? positions) => new()
    {
        ["id"] = b.Id,
        ["orgId"] = b.OrgId,
        ["eventId"] = b.EventId,
        ["userId"] = b.UserId,
        ["seats"] = b.Seats,
        ["status"] = b.Status,
        ["waitlistPosition"] = b.Status == BookingStatus.Waitlisted && positions is not null && positions.TryGetValue(b.Id, out var p) ? p : null,
        ["createdAt"] = Timestamps.Format(b.CreatedAt),
        ["updatedAt"] = Timestamps.Format(b.UpdatedAt),
        ["cancelledAt"] = Timestamps.FormatNullable(b.CancelledAt),
        ["checkedInAt"] = Timestamps.FormatNullable(b.CheckedInAt),
    };

    public static async Task<JsonObject> BookingAsync(AforoDb db, Booking b, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(b);
        return Booking(b, b.Status == BookingStatus.Waitlisted ? await Positions(db, b.EventId, ct).ConfigureAwait(false) : null);
    }

    /// <summary>Several bookings, computing each event's waitlist once.</summary>
    public static async Task<List<JsonNode>> BookingsAsync(AforoDb db, IEnumerable<Booking> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        var cache = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var outList = new List<JsonNode>();
        foreach (var b in items)
        {
            if (!cache.TryGetValue(b.EventId, out var pos))
            {
                pos = await Positions(db, b.EventId, ct).ConfigureAwait(false);
                cache[b.EventId] = pos;
            }
            outList.Add(Booking(b, pos));
        }
        return outList;
    }

    public static JsonObject Webhook(WebhookSubscription w) => new()
    {
        ["id"] = w.Id,
        ["orgId"] = w.OrgId,
        ["url"] = w.Url,
        ["events"] = new JsonArray([.. JsonSerializer.Deserialize<string[]>(w.EventsJson)!.Select(x => (JsonNode)x)]),
        ["description"] = w.Description,
        ["active"] = w.Active,
        ["version"] = w.Version,
        ["createdAt"] = Timestamps.Format(w.CreatedAt),
    };

    public static JsonObject Delivery(WebhookDelivery d) => new()
    {
        ["id"] = d.Id,
        ["webhookId"] = d.WebhookId,
        ["eventType"] = d.EventType,
        ["payloadId"] = d.PayloadId,
        ["status"] = d.Status,
        ["attempts"] = d.Attempts,
        ["responseStatus"] = d.ResponseStatus,
        ["lastAttemptAt"] = Timestamps.FormatNullable(d.LastAttemptAt),
        ["nextAttemptAt"] = Timestamps.FormatNullable(d.NextAttemptAt),
        ["createdAt"] = Timestamps.Format(d.CreatedAt),
    };

    public static JsonObject Audit(AuditEntry a) => new()
    {
        ["id"] = a.Id,
        ["at"] = Timestamps.Format(a.At),
        ["actorId"] = a.ActorId,
        ["action"] = a.Action,
        ["resourceType"] = a.ResourceType,
        ["resourceId"] = a.ResourceId,
        ["patch"] = JsonNode.Parse(a.PatchJson),
        ["traceId"] = a.TraceId,
    };
}
