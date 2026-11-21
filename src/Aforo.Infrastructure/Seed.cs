using System.Text.Json;
using Aforo.Domain;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Infrastructure;

#pragma warning disable CA1002, CA2227 // seed DTOs are plain JSON shapes

/// <summary>contract/seed/seed-v1.json (schema aforo-seed.v1).</summary>
public sealed class SeedFile
{
    public required string Version { get; set; }
    public required string Clock { get; set; }
    public required SeedDefaults Defaults { get; set; }
    public List<SeedOrg> Organizations { get; set; } = [];
    public List<SeedUser> Users { get; set; } = [];
    public List<SeedMembership> Memberships { get; set; } = [];
    public List<SeedVenue> Venues { get; set; } = [];
    public List<SeedEvent> Events { get; set; } = [];
    public List<SeedBooking> Bookings { get; set; } = [];
    public List<SeedWebhook> WebhookSubscriptions { get; set; } = [];
    public SeedFixtures Fixtures { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static SeedFile Load(Stream s) => JsonSerializer.Deserialize<SeedFile>(s, Json)
        ?? throw new InvalidDataException("empty seed");
}

public sealed record SeedDefaults(string Password);
public sealed record SeedOrg(string Id, string Name, string Slug, string Locale, string CreatedAt);
public sealed record SeedUser(string Id, string Email, string DisplayName, string Locale);
public sealed record SeedMembership(string OrgId, string UserId, string Role, string CreatedAt);
public sealed record SeedVenue(string Id, string OrgId, string Name, string? Address, string Timezone, string CreatedAt, string UpdatedAt);
public sealed record SeedEvent(string Id, string OrgId, string VenueId, string Title, string? Description, string Start,
    string End, int Capacity, bool WaitlistEnabled, int CancellationWindowMinutes, string Status, string CreatedAt, string UpdatedAt);
public sealed record SeedBooking(string Id, string OrgId, string EventId, string UserId, int Seats, string Status,
    string CreatedAt, string UpdatedAt, string? CancelledAt, string? CheckedInAt);
public sealed record SeedWebhook(string Id, string OrgId, string Url, List<string> Events, string Secret, string? Description,
    bool Active, string CreatedAt);

/// <summary>Fixture identities the suite and the tests rely on.</summary>
public sealed class SeedFixtures
{
    public Dictionary<string, string> Orgs { get; set; } = [];
    public Dictionary<string, SeedFixtureUser> Users { get; set; } = [];
    public Dictionary<string, string> Venues { get; set; } = [];
    public Dictionary<string, string> Events { get; set; } = [];
    public Dictionary<string, string> Webhooks { get; set; } = [];
}

public sealed record SeedFixtureUser(string Id, string Email);

/// <summary>Loads the seed in file order, so Seq keeps the creation order (spec §3.3).</summary>
public static class SeedLoader
{
    private static readonly string[] Tables =
    [
        "WebhookDeliveries", "AuditEntries", "Invitations", "CalendarTokens", "IdempotencyRecords", "RefreshTokens",
        "RevokedFamilies", "Bookings", "Events", "Venues", "Memberships", "WebhookSubscriptions",
        "Organizations", "Users",
    ];

    public static async Task ResetAsync(AforoDb db, SeedFile seed, string passwordHash, Func<string, byte[]> seal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(seal);
        foreach (var table in Tables)
        {
#pragma warning disable EF1002 // fixed table names, no user input
            await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\"", ct).ConfigureAwait(false);
#pragma warning restore EF1002
        }
        var clock = Timestamps.Parse(seed.Clock);
        db.Users.AddRange(seed.Users.Select(u => new User
        {
            Id = u.Id,
            Email = u.Email,
            EmailLower = u.Email.ToLowerInvariant(),
            DisplayName = u.DisplayName,
            Locale = u.Locale,
            PasswordHash = passwordHash,
            CreatedAt = clock,
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Organizations.AddRange(seed.Organizations.Select(o => new Organization
        {
            Id = o.Id,
            Name = o.Name,
            Slug = o.Slug,
            Locale = o.Locale,
            CreatedAt = Timestamps.Parse(o.CreatedAt),
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Memberships.AddRange(seed.Memberships.Select(m => new Membership
        {
            OrgId = m.OrgId,
            UserId = m.UserId,
            Role = m.Role,
            CreatedAt = Timestamps.Parse(m.CreatedAt),
        }));
        db.Venues.AddRange(seed.Venues.Select(v => new Venue
        {
            Id = v.Id,
            OrgId = v.OrgId,
            Name = v.Name,
            Address = v.Address,
            TimeZone = v.Timezone,
            CreatedAt = Timestamps.Parse(v.CreatedAt),
            UpdatedAt = Timestamps.Parse(v.UpdatedAt),
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var seated = seed.Bookings.Where(b => Rules.Seated(b.Status)).GroupBy(b => b.EventId).ToDictionary(g => g.Key, g => g.Sum(b => b.Seats));
        var waiting = seed.Bookings.Where(b => b.Status == BookingStatus.Waitlisted).GroupBy(b => b.EventId).ToDictionary(g => g.Key, g => g.Sum(b => b.Seats));
        db.Events.AddRange(seed.Events.Select(e => new Event
        {
            Id = e.Id,
            OrgId = e.OrgId,
            VenueId = e.VenueId,
            Title = e.Title,
            Description = e.Description,
            Start = Timestamps.Parse(e.Start),
            End = Timestamps.Parse(e.End),
            Capacity = e.Capacity,
            WaitlistEnabled = e.WaitlistEnabled,
            CancellationWindowMinutes = e.CancellationWindowMinutes,
            Status = e.Status,
            SeatsTaken = seated.GetValueOrDefault(e.Id),
            WaitlistTaken = waiting.GetValueOrDefault(e.Id),
            CreatedAt = Timestamps.Parse(e.CreatedAt),
            UpdatedAt = Timestamps.Parse(e.UpdatedAt),
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Bookings.AddRange(seed.Bookings.Select(b => new Booking
        {
            Id = b.Id,
            OrgId = b.OrgId,
            EventId = b.EventId,
            UserId = b.UserId,
            Seats = b.Seats,
            Status = b.Status,
            CreatedAt = Timestamps.Parse(b.CreatedAt),
            UpdatedAt = Timestamps.Parse(b.UpdatedAt),
            CancelledAt = b.CancelledAt is null ? null : Timestamps.Parse(b.CancelledAt),
            CheckedInAt = b.CheckedInAt is null ? null : Timestamps.Parse(b.CheckedInAt),
        }));
        db.WebhookSubscriptions.AddRange(seed.WebhookSubscriptions.Select(w => new WebhookSubscription
        {
            Id = w.Id,
            OrgId = w.OrgId,
            Url = w.Url,
            EventsJson = JsonSerializer.Serialize(w.Events),
            Description = w.Description,
            SealedSecret = seal(w.Secret),
            Active = w.Active,
            CreatedAt = Timestamps.Parse(w.CreatedAt),
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
