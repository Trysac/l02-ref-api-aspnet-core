using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aforo.Infrastructure;

/// <summary>
/// The EF Core model. Local-lite runs it on SQLite; SQL Server 2022 runs it through
/// <see cref="SqlServerAforoDb"/> (docker phase D1), which has its own migrations set.
/// Constraints mirror the R1 family: CHECK against overbooking and a filtered unique index for RN-02.
/// </summary>
public class AforoDb : DbContext
{
    public AforoDb(DbContextOptions<AforoDb> options)
        : base(options)
    {
    }

    /// <summary>For provider-specific subclasses (their own model and migrations).</summary>
    protected AforoDb(DbContextOptions options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Venue> Venues => Set<Venue>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<RevokedFamily> RevokedFamilies => Set<RevokedFamily>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<CalendarToken> CalendarTokens => Set<CalendarToken>();
    public DbSet<Invitation> Invitations => Set<Invitation>();

    // EF creates the converters by reflection: keep their constructors when trimming (ADR 0003).
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(UtcConverter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(UtcNullableConverter))]
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcNullableConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var b = modelBuilder;
        b.Entity<User>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.EmailLower).IsUnique();
        });
        b.Entity<Organization>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.Slug).IsUnique();
        });
        b.Entity<Membership>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => new { x.OrgId, x.UserId }).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(u => u.Id);
            e.ToTable(t => t.HasCheckConstraint("CK_Memberships_Role", "Role IN ('owner', 'staff', 'member')"));
        });
        b.Entity<Venue>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.OrgId);
        });
        b.Entity<Event>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.Start });
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
            e.ToTable(t =>
            {
                // The database refuses overbooking even if the code were wrong.
                t.HasCheckConstraint("CK_Events_Seats", "SeatsTaken >= 0 AND SeatsTaken <= Capacity");
                t.HasCheckConstraint("CK_Events_Waitlist", "WaitlistTaken >= 0");
                t.HasCheckConstraint("CK_Events_Status", "Status IN ('draft', 'published', 'cancelled')");
            });
        });
        b.Entity<Booking>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.EventId, x.Status });
            e.HasIndex(x => new { x.OrgId, x.UserId });
            // RN-02 in the database: one active booking per user and event (checked_in counts, #2).
            e.HasIndex(x => new { x.EventId, x.UserId }).IsUnique()
                .HasDatabaseName("IX_Bookings_Event_User_Active")
                .HasFilter("Status IN ('confirmed', 'waitlisted', 'checked_in')");
            e.ToTable(t => t.HasCheckConstraint("CK_Bookings_Seats", "Seats BETWEEN 1 AND 6"));
        });
        b.Entity<RefreshToken>(e =>
        {
            e.HasKey(x => x.TokenHash);
            e.HasIndex(x => x.ExpiresAt);
        });
        b.Entity<RevokedFamily>().HasKey(x => x.FamilyId);
        b.Entity<IdempotencyRecord>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Key });
            e.HasIndex(x => x.ExpiresAt);
        });
        b.Entity<WebhookSubscription>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.Active });
        });
        b.Entity<WebhookDelivery>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.Status, x.WebhookId, x.ResourceId });
            e.HasIndex(x => x.WebhookId);
        });
        b.Entity<AuditEntry>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.OrgId);
        });
        b.Entity<CalendarToken>(e =>
        {
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
        });
        b.Entity<Invitation>(e =>
        {
            // Spec 2.0 (RN-15): looked up by (org, normalized email) and by invitee email.
            e.HasKey(x => x.Seq);
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.EmailLower });
            e.HasIndex(x => x.EmailLower);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Invitations_Role", "Role IN ('owner', 'staff', 'member')");
                t.HasCheckConstraint("CK_Invitations_Status", "Status IN ('pending', 'accepted', 'revoked')");
            });
        });
    }

    /// <summary>Every write to an event bumps its concurrency token (optimistic booking, ADR 0001).</summary>
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<Event>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyStamp++;
            }
        }
        return base.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Stores UTC and reads it back with Kind = Utc.</summary>
public sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
    v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

/// <summary>Nullable variant of <see cref="UtcConverter"/>.</summary>
public sealed class UtcNullableConverter() : ValueConverter<DateTime?, DateTime?>(
    v => v.HasValue ? v.Value.ToUniversalTime() : v,
    v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
