using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Events: list, create, read, update, publish, cancel, availability.</summary>
public static class EventEndpoints
{
    private static readonly string[] Statuses = ["draft", "published", "cancelled", "finished"];

    private static Reply EventReply(AforoApp app, int status, Event e, params string[] headers) =>
        Reply.Ok(status, Views.Event(e, app.Now), ["ETag", Views.ETag(e.Id, e.Version), .. headers]);

    private static bool Editable(AforoApp app, Event e) => Views.WireStatus(e, app.Now) is EventStatus.Draft or EventStatus.Published;

    public static async Task<Reply> List(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var from = AforoApp.TimeParam(r, "from");
        var to = AforoApp.TimeParam(r, "to");
        var venueId = AforoApp.UuidParam(r, "venueId");
        var text = r.Query.GetValueOrDefault("q");
        if (text is not null && text.Length is < 1 or > 100)
        {
            throw ProblemException.Malformed("q", "length");
        }
        var status = AforoApp.EnumParam(r, "status", Statuses);
        var all = await db.Events.Where(e => e.OrgId == me.OrgId).ToListAsync(r.Ct).ConfigureAwait(false);
        var selected = all.Where(e =>
                !(e.Status == EventStatus.Draft && me.Role == "member") &&
                (from is null || e.Start >= from) && (to is null || e.Start < to) &&
                (venueId is null || e.VenueId == venueId) &&
                (text is null || e.Title.Contains(text, StringComparison.OrdinalIgnoreCase)) &&
                (status is null || Views.WireStatus(e, app.Now) == status))
            .OrderBy(e => e.Start).ThenBy(e => e.Seq).ToList();
        var scope = $"events:{me.OrgId}:{(me.Role == "member" ? "member" : "staff")}";
        return Reply.Ok(200, app.Page(r, scope, selected, xs => xs.Select(e => Views.Event(e, app.Now))));
    }

    public static Task<Reply> Create(AforoApp app, Req r) => app.Tx(r, async (db, _) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        var data = r.Validated("EventCreate");
        var venueId = data["venueId"]!.GetValue<string>().ToLowerInvariant();
        var venue = await db.Venues.FirstOrDefaultAsync(v => v.Id == venueId, r.Ct).ConfigureAwait(false);
        if (venue is null || venue.OrgId != me.OrgId)
        {
            throw ProblemException.Invalid("/venueId", "venue_unknown"); // issue #4
        }
        var start = Timestamps.Parse(data["start"]!.GetValue<string>());
        var end = Timestamps.Parse(data["end"]!.GetValue<string>());
        var errors = new List<FieldError>();
        if (start <= app.Now)
        {
            errors.Add(new("/start", "start_future"));
        }
        if (start >= end)
        {
            errors.Add(new("/end", "start_before_end"));
        }
        if (errors.Count > 0)
        {
            throw new ProblemException("validation-failed", errors);
        }
        var e = new Event
        {
            Id = AforoApp.NewId(),
            OrgId = me.OrgId,
            VenueId = venue.Id,
            Title = data["title"]!.GetValue<string>(),
            Description = data["description"]?.GetValue<string>(),
            Start = start,
            End = end,
            Capacity = (int)data["capacity"]!.GetValue<double>(),
            WaitlistEnabled = data["waitlistEnabled"]?.GetValue<bool>() ?? false,
            CancellationWindowMinutes = (int)(data["cancellationWindowMinutes"]?.GetValue<double>() ?? 120),
            Status = EventStatus.Draft,
            CreatedAt = app.Now,
            UpdatedAt = app.Now,
        };
        db.Events.Add(e);
        app.Audit(db, r, me.OrgId, "event.create", "event", e.Id, JsonPatch.Creation(Views.Event(e, app.Now)));
        return EventReply(app, 201, e, "Location", $"{AforoApp.ApiBase}/orgs/{me.OrgId}/events/{e.Id}");
    });

    public static async Task<Reply> Get(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        return EventReply(app, 200, await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false));
    }

    public static Task<Reply> Update(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        r.JsonBody();
        var data = r.Validated("EventUpdate");
        var start = data.ContainsKey("start") ? Timestamps.Parse(data["start"]!.GetValue<string>()) : e.Start;
        var end = data.ContainsKey("end") ? Timestamps.Parse(data["end"]!.GetValue<string>()) : e.End;
        if (start >= end)
        {
            throw ProblemException.Invalid(data.ContainsKey("end") ? "/end" : "/start", "start_before_end");
        }
        AforoApp.IfMatch(r, Views.ETag(e.Id, e.Version));
        if (!Editable(app, e))
        {
            throw new ProblemException("event-not-editable");
        }
        var capacity = data.ContainsKey("capacity") ? (int)data["capacity"]!.GetValue<double>() : e.Capacity;
        if (capacity < e.SeatsTaken)
        {
            throw new ProblemException("capacity-below-taken");
        }
        var before = Views.Event(e, app.Now);
        if (data.ContainsKey("title"))
        {
            e.Title = data["title"]!.GetValue<string>();
        }
        if (data.ContainsKey("description"))
        {
            e.Description = data["description"]?.GetValue<string>();
        }
        e.Start = start;
        e.End = end;
        e.Capacity = capacity;
        if (data.ContainsKey("waitlistEnabled"))
        {
            e.WaitlistEnabled = data["waitlistEnabled"]!.GetValue<bool>();
        }
        if (data.ContainsKey("cancellationWindowMinutes"))
        {
            e.CancellationWindowMinutes = (int)data["cancellationWindowMinutes"]!.GetValue<double>();
        }
        if (JsonNode.DeepEquals(before, Views.Event(e, app.Now)))
        {
            return EventReply(app, 200, e); // spec 1.1.0 (#7, RN-09): a no-op keeps version and ETag, no audit, no webhook
        }
        e.Version++;
        e.UpdatedAt = app.Now;
        var after = Views.Event(e, app.Now);
        app.Audit(db, r, me.OrgId, "event.update", "event", e.Id, JsonPatch.Diff(before, after));
        await app.Emit(db, r, st, me.OrgId, "event.updated", e.Id, new JsonObject { ["event"] = after }).ConfigureAwait(false);
        await BookingMutations.Promote(app, db, r, st, e).ConfigureAwait(false); // RN-06: a capacity raise frees seats
        return EventReply(app, 200, e);
    });

    public static Task<Reply> Publish(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        if (e.Status != EventStatus.Draft || e.Start <= app.Now)
        {
            throw new ProblemException("invalid-transition");
        }
        return await SetStatus(app, db, r, st, e, EventStatus.Published, "event.publish", "event.updated").ConfigureAwait(false);
    });

    private static async Task<Reply> SetStatus(AforoApp app, AforoDb db, Req r, TxState st, Event e, string status, string action, string hook)
    {
        var before = Views.Event(e, app.Now);
        e.Status = status;
        e.Version++;
        e.UpdatedAt = app.Now;
        var after = Views.Event(e, app.Now);
        app.Audit(db, r, e.OrgId, action, "event", e.Id, JsonPatch.Diff(before, after));
        await app.Emit(db, r, st, e.OrgId, hook, e.Id, new JsonObject { ["event"] = after }).ConfigureAwait(false);
        return EventReply(app, 200, e);
    }

    /// <summary>RN-10: the event and every active booking in one transaction.</summary>
    public static Task<Reply> Cancel(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.OwnerRole);
        if (!Editable(app, e))
        {
            throw new ProblemException("invalid-transition");
        }
        var positions = await Views.Positions(db, e.Id, r.Ct).ConfigureAwait(false); // once, before any change
        var bookings = await db.Bookings.Where(b => b.EventId == e.Id).OrderBy(b => b.Seq).ToListAsync(r.Ct).ConfigureAwait(false);
        foreach (var b in bookings.Where(b => Rules.CancelledWithEvent(b.Status)))
        {
            await BookingMutations.CancelOne(app, db, r, st, e, b, positions).ConfigureAwait(false);
        }
        return await SetStatus(app, db, r, st, e, EventStatus.Cancelled, "event.cancel", "event.cancelled").ConfigureAwait(false);
    });

    public static async Task<Reply> Availability(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        var data = Views.Availability(e, app.Now);
        var tag = Views.AvailabilityETag(data);
        if (r.Header("If-None-Match") is { } presented)
        {
            if (presented.Length is < 1 or > 128)
            {
                throw ProblemException.Malformed("If-None-Match", "length");
            }
            var tags = presented.Split(',').Select(t => t.Trim()).Select(t => t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t);
            if (tags.Any(t => t == tag || t == "*"))
            {
                return Reply.Ok(304, null, "ETag", tag, "Cache-Control", "no-cache");
            }
        }
        return Reply.Ok(200, data, "ETag", tag, "Cache-Control", "no-cache");
    }
}

/// <summary>Booking mutations shared by several use cases (cancel, RN-06 promotion).</summary>
public static class BookingMutations
{
    /// <summary>Cancels one booking, frees its counters, audits and emits booking.cancelled.</summary>
    public static async Task CancelOne(AforoApp app, AforoDb db, Req r, TxState st, Event e, Booking b, IReadOnlyDictionary<string, int> positions)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(b);
        var before = Views.Booking(b, positions);
        if (Rules.Seated(b.Status))
        {
            e.SeatsTaken -= b.Seats;
        }
        else if (b.Status == BookingStatus.Waitlisted)
        {
            e.WaitlistTaken -= b.Seats;
        }
        b.Status = BookingStatus.Cancelled;
        b.CancelledAt = app.Now;
        b.UpdatedAt = app.Now;
        var after = Views.Booking(b, null);
        app.Audit(db, r, b.OrgId, "booking.cancel", "booking", b.Id, JsonPatch.Diff(before, after));
        await app.Emit(db, r, st, b.OrgId, "booking.cancelled", b.Id, new JsonObject { ["booking"] = after }).ConfigureAwait(false);
    }

    /// <summary>
    /// RN-06: confirm every waitlisted booking that fits, FIFO, audited with a null actor. Each
    /// promotion shifts the ones behind it by one, so audit positions stay exact.
    /// </summary>
    public static async Task Promote(AforoApp app, AforoDb db, Req r, TxState st, Event e)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(e);
        if (Views.WireStatus(e, app.Now) != EventStatus.Published)
        {
            return;
        }
        var waitlist = (await db.Bookings.Where(b => b.EventId == e.Id && b.Status == BookingStatus.Waitlisted).ToListAsync(r.Ct).ConfigureAwait(false))
            .OrderBy(b => b.CreatedAt).ThenBy(b => b.Seq).ToList();
        var fifo = waitlist.Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i + 1, StringComparer.Ordinal);
        var byId = waitlist.ToDictionary(b => b.Id, StringComparer.Ordinal);
        var promoted = 0;
        foreach (var id in Rules.SelectPromotions(e.Capacity - e.SeatsTaken, waitlist.Select(b => new Candidate(b.Id, b.Seats))))
        {
            var b = byId[id];
            var before = Views.Booking(b, new Dictionary<string, int>(StringComparer.Ordinal) { [b.Id] = fifo[b.Id] - promoted });
            b.Status = BookingStatus.Confirmed;
            b.UpdatedAt = app.Now;
            e.SeatsTaken += b.Seats;
            e.WaitlistTaken -= b.Seats;
            var after = Views.Booking(b, null);
            app.Audit(db, r, b.OrgId, "booking.promote", "booking", b.Id, JsonPatch.Diff(before, after), system: true);
            await app.Emit(db, r, st, b.OrgId, "booking.promoted", b.Id, new JsonObject { ["booking"] = after }).ConfigureAwait(false);
            app.Metrics.Booking("promoted");
            promoted++;
        }
    }
}
