namespace Aforo.Domain;

/// <summary>Booking statuses (contract enum).</summary>
public static class BookingStatus
{
    public const string Confirmed = "confirmed";
    public const string Waitlisted = "waitlisted";
    public const string Cancelled = "cancelled";
    public const string CheckedIn = "checked_in";
}

/// <summary>Stored event statuses; <c>finished</c> is derived on the wire.</summary>
public static class EventStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Cancelled = "cancelled";
    public const string Finished = "finished";
}

/// <summary>A waitlisted booking in FIFO order (RN-06).</summary>
public readonly record struct Candidate(string Id, int Seats);

/// <summary>
/// Pure business rules of Aforo (docs/spec.md §2): no I/O, no clock. The use cases and the
/// property tests call the same functions.
/// </summary>
public static class Rules
{
    public static readonly TimeSpan CheckInOpensBefore = TimeSpan.FromMinutes(30);

    /// <summary>ceil(capacity × 0.5) seats when the waitlist is enabled, else 0 (RN-03).</summary>
    public static int WaitlistCapacity(int capacity, bool enabled) => enabled ? (capacity + 1) / 2 : 0;

    /// <summary><c>finished</c> is derived: a published event whose end is not after now.</summary>
    public static string WireStatus(string stored, DateTime end, DateTime now) =>
        stored == EventStatus.Published && end <= now ? EventStatus.Finished : stored;

    /// <summary>RN-01: only published events that have not started accept bookings.</summary>
    public static bool Bookable(string stored, DateTime start, DateTime now) =>
        stored == EventStatus.Published && start > now;

    public static bool Seated(string status) => status is BookingStatus.Confirmed or BookingStatus.CheckedIn;

    /// <summary>RN-02: statuses that block a second booking (checked_in counts, issue #2).</summary>
    public static bool ActiveForUniqueness(string status) => Seated(status) || status == BookingStatus.Waitlisted;

    /// <summary>RN-10: statuses cancelled together with their event.</summary>
    public static bool CancelledWithEvent(string status) => status is BookingStatus.Confirmed or BookingStatus.Waitlisted;

    /// <summary>RN-03: confirmed if it fits, waitlisted if the waitlist has room, else null.</summary>
    public static string? Decide(int capacity, bool waitlistEnabled, int seatsTaken, int waitlistTaken, int seats)
    {
        if (seatsTaken + seats <= capacity)
        {
            return BookingStatus.Confirmed;
        }
        if (waitlistEnabled && waitlistTaken + seats <= WaitlistCapacity(capacity, true))
        {
            return BookingStatus.Waitlisted;
        }
        return null;
    }

    /// <summary>
    /// RN-06: scan the FIFO waitlist and promote every booking that fits the free seats; one that
    /// does not fit is skipped and does not block smaller ones behind it.
    /// </summary>
    public static IReadOnlyList<string> SelectPromotions(int free, IEnumerable<Candidate> waitlist)
    {
        ArgumentNullException.ThrowIfNull(waitlist);
        var promoted = new List<string>();
        foreach (var c in waitlist)
        {
            if (free <= 0)
            {
                break;
            }
            if (c.Seats <= free)
            {
                promoted.Add(c.Id);
                free -= c.Seats;
            }
        }
        return promoted;
    }

    /// <summary>RN-07: a member may cancel while now &lt; start − window.</summary>
    public static bool MemberCancellationOpen(DateTime now, DateTime start, int windowMinutes) =>
        now < start.AddMinutes(-windowMinutes);

    /// <summary>RN-08: start − 30 min ≤ now ≤ end.</summary>
    public static bool CheckInOpen(DateTime now, DateTime start, DateTime end) =>
        now >= start - CheckInOpensBefore && now <= end;
}
