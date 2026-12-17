using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aforo.Domain;
using Aforo.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Api;

/// <summary>Bookings: RN-01..RN-08 with optimistic concurrency (ADR 0001).</summary>
public static class BookingEndpoints
{
    public const int MaxOptimisticAttempts = 5;
    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromHours(24);
    private static readonly string[] Statuses = ["confirmed", "waitlisted", "cancelled", "checked_in"];

    public static async Task<Reply> ListForEvent(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.StaffRoles);
        var status = AforoApp.EnumParam(r, "status", Statuses);
        var items = db.Bookings.Where(b => b.EventId == e.Id && (status == null || b.Status == status)).OrderBy(b => b.CreatedAt).ThenBy(b => b.Seq);
        return Reply.Ok(200, await app.PageAsync(r, "bookings:" + e.Id, items, async xs => (IEnumerable<JsonNode>)await Views.BookingsAsync(db, xs, r.Ct).ConfigureAwait(false)).ConfigureAwait(false));
    }

    private static Reply Replay(IdempotencyRecord rec)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Idempotency-Replayed"] = "true" };
        if (rec.Location is not null)
        {
            h["Location"] = rec.Location;
        }
        if (rec.ContentLanguage is not null)
        {
            h["Content-Language"] = rec.ContentLanguage;
        }
        return new Reply(rec.Status, Raw: rec.ResponseBody, Media: rec.Status >= 400 ? "application/problem+json" : "application/json", Headers: h);
    }

    /// <summary>A replay of an unexpired record of (user, key), or a mismatch; null when there is none.</summary>
    private static async Task<Reply?> Recorded(AforoApp app, AforoDb db, string user, string key, string hash, CancellationToken ct)
    {
        var rec = await db.IdempotencyRecords.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user && x.Key == key, ct).ConfigureAwait(false);
        if (rec is null || rec.ExpiresAt <= app.Now)
        {
            return null;
        }
        return rec.BodyHash != hash ? throw new ProblemException("idempotency-mismatch") : Replay(rec);
    }

    /// <summary>
    /// RN-01..RN-05. Precedence: 404 → 400 key → 400 body → 422 body → 422 mismatch → 409.
    /// Up to five optimistic attempts (read outside the write gate, concurrency token checked by
    /// EF Core inside it), then the sheet's fallback: one conditional UPDATE under the gate.
    /// </summary>
    public static async Task<Reply> Create(AforoApp app, Req r)
    {
        string userId;
        string eventId;
        await using (var db = app.Store.NewContext())
        {
            var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
            eventId = (await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false)).Id;
            userId = me.UserId;
        }
        var key = (r.Header("Idempotency-Key") ?? "").Trim().ToLowerInvariant();
        if (!Validator.Uuid().IsMatch(key))
        {
            throw new ProblemException("idempotency-key-required");
        }
        r.JsonBody();
        var data = r.Validated("BookingCreate");
        var seats = (int)data["seats"]!.GetValue<double>();
        var hash = Crypto.Sha256Hex(Canonical(data));
        await using (var db = app.Store.NewContext())
        {
            if (await Recorded(app, db, userId, key, hash, r.Ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }
        }
        if (!app.InFlight.TryClaim(userId, key))
        {
            await using var db = app.Store.NewContext();
            return await Recorded(app, db, userId, key, hash, r.Ct).ConfigureAwait(false) ?? throw new ProblemException("idempotency-in-progress");
        }
        try
        {
            return Count(app, await Decide(app, r, userId, eventId, key, hash, seats).ConfigureAwait(false));
        }
        catch (DbUpdateException e) when (e is not DbUpdateConcurrencyException && e.GetBaseException().Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
        {
            // The filtered unique index (RN-02) caught what the snapshot could not: on concurrent
            // SQL Server transactions this is the last line, and it is a 409, not a 500 (review A1).
            throw new ProblemException("booking-exists");
        }
        finally
        {
            app.InFlight.Release(userId, key);
        }
    }

    /// <summary>Counts each booking outcome once, after its transaction committed (review C9/A11).</summary>
    private static Reply Count(AforoApp app, Reply reply)
    {
        if (reply.Headers?.ContainsKey("Idempotency-Replayed") == true)
        {
            return reply;
        }
        var outcome = reply.Status == 201 && reply.Raw is { } raw
            ? JsonNode.Parse(raw)?["status"]?.GetValue<string>() ?? "created"
            : reply.Status == 409 && reply.Raw is { } p ? JsonNode.Parse(p)?["code"]?.GetValue<string>() switch
            {
                "event-full" => "full",
                { } code => code,
                null => "conflict",
            } : "other";
        app.Metrics.Booking(outcome);
        return reply;
    }

    private static async Task<Reply> Decide(AforoApp app, Req r, string userId, string eventId, string key, string hash, int seats)
    {
        {
            for (var attempt = 1; attempt <= MaxOptimisticAttempts; attempt++)
            {
                try
                {
                    return await Optimistic(app, r, userId, eventId, key, hash, seats).ConfigureAwait(false);
                }
                catch (DbUpdateConcurrencyException)
                {
                    app.Metrics.ConflictRetry();
                    await Task.Delay(Random.Shared.Next(1, 5 * attempt), r.Ct).ConfigureAwait(false); // jitter
                }
            }
            app.Metrics.Fallback(); // the sheet's fallback: retries exhausted, conditional UPDATE (ADR 0001)
            return await Fallback(app, r, userId, eventId, key, hash, seats).ConfigureAwait(false);
        }
    }

    private static string Canonical(JsonObject data) =>
        JsonSerializer.Serialize(new SortedDictionary<string, double>(
            data.ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<double>()), StringComparer.Ordinal));

    /// <summary>One optimistic attempt: decide on a snapshot read outside the gate.</summary>
    private static async Task<Reply> Optimistic(AforoApp app, Req r, string userId, string eventId, string key, string hash, int seats)
    {
        Event snapshot;
        bool active;
        await using (var read = app.Store.NewContext())
        {
            snapshot = await read.Events.AsNoTracking().FirstAsync(e => e.Id == eventId, r.Ct).ConfigureAwait(false);
            active = await read.Bookings.AnyAsync(b => b.EventId == eventId && b.UserId == userId &&
                (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Waitlisted || b.Status == BookingStatus.CheckedIn), r.Ct).ConfigureAwait(false);
        }
        var outcome = !Rules.Bookable(snapshot.Status, snapshot.Start, app.Now) ? "event-not-bookable"
            : active ? "booking-exists"
            : Rules.Decide(snapshot.Capacity, snapshot.WaitlistEnabled, snapshot.SeatsTaken, snapshot.WaitlistTaken, seats) ?? "event-full";
        return await app.Tx(r, async (db, st) =>
        {
            if (await Recorded(app, db, userId, key, hash, r.Ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }
            if (outcome is not (BookingStatus.Confirmed or BookingStatus.Waitlisted))
            {
                // A refusal must also come from current data: a stale snapshot is a conflict.
                var stamp = await db.Events.Where(e => e.Id == eventId).Select(e => e.ConcurrencyStamp).FirstAsync(r.Ct).ConfigureAwait(false);
                if (stamp != snapshot.ConcurrencyStamp)
                {
                    throw new DbUpdateConcurrencyException("stale snapshot");
                }
                return await Record(app, db, r, userId, key, hash, new ProblemException(outcome)).ConfigureAwait(false);
            }
            // A fresh copy per attempt: SQL Server may run this transaction again (Store.WriteAsync),
            // and the failed attempt already bumped the counters and the stamp of what it attached.
            var ev = snapshot.Copy();
            db.Events.Attach(ev); // EF Core checks ConcurrencyStamp = original in the UPDATE
            if (outcome == BookingStatus.Confirmed)
            {
                ev.SeatsTaken += seats;
            }
            else
            {
                ev.WaitlistTaken += seats;
            }
            return await Insert(app, db, r, st, ev, userId, key, hash, seats, outcome).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>The sheet's fallback (§13): decide under the gate with conditional UPDATEs.</summary>
    private static Task<Reply> Fallback(AforoApp app, Req r, string userId, string eventId, string key, string hash, int seats) =>
        app.Tx(r, async (db, st) =>
        {
            if (await Recorded(app, db, userId, key, hash, r.Ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }
            var e = await db.Events.AsNoTracking().FirstAsync(x => x.Id == eventId, r.Ct).ConfigureAwait(false);
            if (!Rules.Bookable(e.Status, e.Start, app.Now))
            {
                return await Record(app, db, r, userId, key, hash, new ProblemException("event-not-bookable")).ConfigureAwait(false);
            }
            if (await db.Bookings.AnyAsync(b => b.EventId == eventId && b.UserId == userId &&
                (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Waitlisted || b.Status == BookingStatus.CheckedIn), r.Ct).ConfigureAwait(false))
            {
                return await Record(app, db, r, userId, key, hash, new ProblemException("booking-exists")).ConfigureAwait(false);
            }
            var status = BookingStatus.Confirmed;
            var rows = await db.Events.Where(x => x.Id == eventId && x.Status == EventStatus.Published && x.SeatsTaken + seats <= x.Capacity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SeatsTaken, x => x.SeatsTaken + seats).SetProperty(x => x.ConcurrencyStamp, x => x.ConcurrencyStamp + 1), r.Ct).ConfigureAwait(false);
            if (rows == 0)
            {
                status = BookingStatus.Waitlisted;
                rows = await db.Events.Where(x => x.Id == eventId && x.Status == EventStatus.Published && x.WaitlistEnabled && x.WaitlistTaken + seats <= (x.Capacity + 1) / 2) // = Rules.WaitlistCapacity (RN-03), inlined so EF translates it
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.WaitlistTaken, x => x.WaitlistTaken + seats).SetProperty(x => x.ConcurrencyStamp, x => x.ConcurrencyStamp + 1), r.Ct).ConfigureAwait(false);
                if (rows == 0)
                {
                    return await Record(app, db, r, userId, key, hash, new ProblemException("event-full")).ConfigureAwait(false);
                }
            }
            return await Insert(app, db, r, st, e, userId, key, hash, seats, status).ConfigureAwait(false);
        }, System.Data.IsolationLevel.ReadCommitted); // SQL Server: the conditional UPDATE locks the row (D2, E021)

    private static async Task<Reply> Insert(AforoApp app, AforoDb db, Req r, TxState st, Event e, string userId, string key, string hash, int seats, string status)
    {
        var b = new Booking
        {
            Id = AforoApp.NewId(),
            OrgId = e.OrgId,
            EventId = e.Id,
            UserId = userId,
            Seats = seats,
            Status = status,
            CreatedAt = app.Now,
            UpdatedAt = app.Now,
        };
        db.Bookings.Add(b);
        var positions = status == BookingStatus.Waitlisted ? await Views.Positions(db, e.Id, r.Ct).ConfigureAwait(false) : new Dictionary<string, int>(StringComparer.Ordinal);
        if (status == BookingStatus.Waitlisted)
        {
            positions[b.Id] = positions.Count + 1; // the new booking is last in FIFO order
        }
        var wire = Views.Booking(b, positions);
        app.Audit(db, r, e.OrgId, "booking.create", "booking", b.Id, JsonPatch.Creation(wire));
        await app.Emit(db, r, st, e.OrgId, "booking." + status, b.Id, new JsonObject { ["booking"] = wire }).ConfigureAwait(false);
        var body = JsonSerializer.SerializeToUtf8Bytes(wire, Json.Options);
        var location = $"{AforoApp.ApiBase}/orgs/{e.OrgId}/bookings/{b.Id}";
        await SaveRecord(app, db, userId, key, hash, 201, body, null, location, r.Ct).ConfigureAwait(false);
        return new Reply(201, Raw: body, Media: "application/json",
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Location"] = location });
    }

    /// <summary>Business rejections are 409 and recorded, so replays answer them too (RN-05).</summary>
    private static async Task<Reply> Record(AforoApp app, AforoDb db, Req r, string userId, string key, string hash, ProblemException p)
    {
        var reply = HttpPipeline.ProblemReply(app, p, r);
        await SaveRecord(app, db, userId, key, hash, reply.Status, reply.Raw!, r.Lang, null, r.Ct).ConfigureAwait(false);
        return reply;
    }

    private static async Task SaveRecord(AforoApp app, AforoDb db, string userId, string key, string hash, int status, byte[] body, string? lang, string? location, CancellationToken ct)
    {
        await db.IdempotencyRecords.Where(x => x.UserId == userId && x.Key == key).ExecuteDeleteAsync(ct).ConfigureAwait(false); // an expired one, if any
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            UserId = userId,
            Key = key,
            BodyHash = hash,
            Status = status,
            ResponseBody = body,
            ContentLanguage = lang,
            Location = location,
            ExpiresAt = app.Now + IdempotencyTtl,
        });
    }

    public static async Task<Reply> ExportCsv(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var e = await AforoApp.VisibleEvent(db, me, r.Param("eventId"), r.Ct).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.StaffRoles);
        var rows = await (from b in db.Bookings
                          join u in db.Users on b.UserId equals u.Id
                          where b.EventId == e.Id && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                          select new { b, u.DisplayName, u.Email }).ToListAsync(r.Ct).ConfigureAwait(false);
        var csv = Csv.Render(rows.OrderBy(x => x.b.CreatedAt).ThenBy(x => x.b.Seq).Select(x => (IReadOnlyList<string>)
        [
            x.b.Id, x.DisplayName, x.Email, x.b.Seats.ToString(CultureInfo.InvariantCulture), x.b.Status,
            Timestamps.Format(x.b.CreatedAt), x.b.CheckedInAt is { } c ? Timestamps.Format(c) : "",
        ]));
        return new Reply(200, Raw: System.Text.Encoding.UTF8.GetBytes(csv), Media: "text/csv; charset=utf-8",
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Disposition"] = $"attachment; filename=\"attendees-{e.Id}.csv\"",
                ["Cache-Control"] = "no-store",
            });
    }

    public static async Task<Reply> Get(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var b = await AforoApp.VisibleBooking(db, r, me, r.Param("bookingId")).ConfigureAwait(false);
        return Reply.Ok(200, await Views.BookingAsync(db, b, r.Ct).ConfigureAwait(false));
    }

    public static Task<Reply> Cancel(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var b = await AforoApp.VisibleBooking(db, r, me, r.Param("bookingId")).ConfigureAwait(false);
        var e = await db.Events.FirstAsync(x => x.Id == b.EventId, r.Ct).ConfigureAwait(false);
        if (b.Status is BookingStatus.Cancelled or BookingStatus.CheckedIn)
        {
            throw new ProblemException("invalid-transition");
        }
        if (me.Role == "member" && !Rules.MemberCancellationOpen(app.Now, e.Start, e.CancellationWindowMinutes))
        {
            throw new ProblemException("cancellation-window-closed");
        }
        var freed = b.Status == BookingStatus.Confirmed;
        var positions = await Views.Positions(db, e.Id, r.Ct).ConfigureAwait(false);
        await BookingMutations.CancelOne(app, db, r, st, e, b, positions).ConfigureAwait(false);
        if (freed)
        {
            await BookingMutations.Promote(app, db, r, st, e).ConfigureAwait(false);
        }
        return Reply.Ok(200, Views.Booking(b, null));
    });

    public static Task<Reply> CheckIn(AforoApp app, Req r) => app.Tx(r, async (db, st) =>
    {
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var b = await AforoApp.VisibleBooking(db, r, me, r.Param("bookingId")).ConfigureAwait(false);
        AforoApp.RequireRole(me, AforoApp.StaffRoles);
        var e = await db.Events.AsNoTracking().FirstAsync(x => x.Id == b.EventId, r.Ct).ConfigureAwait(false);
        if (b.Status != BookingStatus.Confirmed)
        {
            throw new ProblemException("invalid-transition");
        }
        if (!Rules.CheckInOpen(app.Now, e.Start, e.End))
        {
            throw new ProblemException("check-in-window-closed");
        }
        var before = Views.Booking(b, null);
        b.Status = BookingStatus.CheckedIn;
        b.CheckedInAt = app.Now;
        b.UpdatedAt = app.Now;
        var after = Views.Booking(b, null);
        app.Audit(db, r, me.OrgId, "booking.check_in", "booking", b.Id, JsonPatch.Diff(before, after));
        await app.Emit(db, r, st, me.OrgId, "booking.checked_in", b.Id, new JsonObject { ["booking"] = after }).ConfigureAwait(false);
        return Reply.Ok(200, after);
    });

    public static async Task<Reply> ListMine(AforoApp app, Req r)
    {
        await using var db = app.Store.NewContext();
        var (_, me) = await AforoApp.Member(db, r, r.Param("orgId")).ConfigureAwait(false);
        var status = AforoApp.EnumParam(r, "status", Statuses);
        var items = db.Bookings.Where(b => b.OrgId == me.OrgId && b.UserId == r.UserId && (status == null || b.Status == status))
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Seq);
        return Reply.Ok(200, await app.PageAsync(r, $"mybookings:{me.OrgId}:{r.UserId}", items, async xs => (IEnumerable<JsonNode>)await Views.BookingsAsync(db, xs, r.Ct).ConfigureAwait(false)).ConfigureAwait(false));
    }
}
