namespace Aforo.Infrastructure;

#pragma warning disable CA1819 // byte[] properties are columns (sealed secrets, recorded bodies)

// EF Core entities. `Seq` is the creation order that breaks ties (spec §3.3); `Id` is the public
// lower-case UUID. Timestamps are UTC DateTime.

public sealed class User
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string Email { get; set; }
    public required string EmailLower { get; set; }
    public required string DisplayName { get; set; }
    public required string Locale { get; set; }
    public required string PasswordHash { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class Organization
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public required string Locale { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class Membership
{
    public long Seq { get; set; }
    public required string OrgId { get; set; }
    public required string UserId { get; set; }
    public required string Role { get; set; }
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public User? User { get; set; }
}

public sealed class Venue
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public required string Name { get; set; }
    public string? Address { get; set; }
    public required string TimeZone { get; set; }
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class Event
{
    /// <summary>A detached copy: a retried SQL Server transaction must not see the failed attempt's changes (D2).</summary>
    public Event Copy() => (Event)MemberwiseClone();

    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public required string VenueId { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int Capacity { get; set; }
    public bool WaitlistEnabled { get; set; }
    public int CancellationWindowMinutes { get; set; } = 120;
    public required string Status { get; set; }
    public int SeatsTaken { get; set; }
    public int WaitlistTaken { get; set; }
    /// <summary>Public version: bumps on the event's own fields only (spec §3.4).</summary>
    public int Version { get; set; } = 1;
    /// <summary>
    /// Concurrency token (the sheet's rowversion, ADR 0001): bumps on every write to the row,
    /// counters included, so a stale optimistic booking fails with DbUpdateConcurrencyException.
    /// </summary>
    public long ConcurrencyStamp { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class Booking
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public required string EventId { get; set; }
    public required string UserId { get; set; }
    public int Seats { get; set; }
    public required string Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? CheckedInAt { get; set; }
}

public sealed class RefreshToken
{
    public required string TokenHash { get; set; }
    public required string UserId { get; set; }
    public required string FamilyId { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
}

public sealed class RevokedFamily
{
    public required string FamilyId { get; set; }
}

public sealed class IdempotencyRecord
{
    public required string UserId { get; set; }
    public required string Key { get; set; }
    public required string BodyHash { get; set; }
    public int Status { get; set; }
    public required byte[] ResponseBody { get; set; }
    public string? ContentLanguage { get; set; }
    public string? Location { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public sealed class WebhookSubscription
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public required string Url { get; set; }
    public required string EventsJson { get; set; }
    public string? Description { get; set; }
    public required byte[] SealedSecret { get; set; }
    public bool Active { get; set; } = true;
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
}

public sealed class WebhookDelivery
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string WebhookId { get; set; }
    public required string OrgId { get; set; }
    public required string EventType { get; set; }
    public required string PayloadId { get; set; }
    public required string ResourceId { get; set; }
    public required byte[] Body { get; set; }
    public required string TraceId { get; set; }
    public required string Status { get; set; }
    public int Attempts { get; set; }
    public int? ResponseStatus { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    /// <summary>Real-clock due time (back-off never follows the fixed clock, spec §3.8).</summary>
    public long DueUnixMs { get; set; }
    public long LeaseUntilUnixMs { get; set; }
    public bool RedeliverRequested { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class AuditEntry
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public DateTime At { get; set; }
    public string? ActorId { get; set; }
    public required string Action { get; set; }
    public required string ResourceType { get; set; }
    public required string ResourceId { get; set; }
    public required string PatchJson { get; set; }
    public required string TraceId { get; set; }
}

public sealed class CalendarToken
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>
/// An invitation to join an organization (spec 2.0, RN-15), keyed by (OrgId, EmailLower). It holds
/// no user id: the request that creates it never looks the account up. Status is the stored one
/// (pending, accepted, revoked); `expired` is derived on the wire from ExpiresAt.
/// </summary>
public sealed class Invitation
{
    public long Seq { get; set; }
    public required string Id { get; set; }
    public required string OrgId { get; set; }
    public required string EmailLower { get; set; }
    public required string Role { get; set; }
    public required string Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    public string WireStatus(DateTime now) => Status == "pending" && ExpiresAt <= now ? "expired" : Status;
}
