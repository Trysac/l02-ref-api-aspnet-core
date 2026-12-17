using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aforo.Infrastructure;

/// <summary>
/// The same model on SQL Server 2022 (docker-phase D1, ADR 0004): timestamps as
/// <c>datetimeoffset(3)</c> and a binary collation, so string equality and ordering match SQLite's
/// BINARY collation (the default SQL Server collation is case-insensitive). Its migrations live in
/// <c>Migrations/SqlServer</c>; the concurrency token stays the application-bumped <c>bigint</c>.
/// </summary>
public sealed class SqlServerAforoDb(DbContextOptions options) : AforoDb(options)
{
    public const string Collation = "Latin1_General_100_BIN2";

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(UtcOffsetConverter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(UtcOffsetNullableConverter))]
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcOffsetConverter>().HaveColumnType("datetimeoffset(3)");
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcOffsetNullableConverter>().HaveColumnType("datetimeoffset(3)");
        configurationBuilder.Properties<string>().UseCollation(Collation); // per column: EF emits no ALTER DATABASE COLLATE
    }
}

/// <summary>UTC <see cref="DateTime"/> stored as <c>datetimeoffset</c> with offset zero.</summary>
public sealed class UtcOffsetConverter() : ValueConverter<DateTime, DateTimeOffset>(
    v => new DateTimeOffset(v.ToUniversalTime(), TimeSpan.Zero), v => v.UtcDateTime);

/// <summary>Nullable variant of <see cref="UtcOffsetConverter"/>.</summary>
public sealed class UtcOffsetNullableConverter() : ValueConverter<DateTime?, DateTimeOffset?>(
    v => v.HasValue ? new DateTimeOffset(v.Value.ToUniversalTime(), TimeSpan.Zero) : null,
    v => v.HasValue ? v.Value.UtcDateTime : null);
