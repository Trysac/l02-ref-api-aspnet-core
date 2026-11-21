using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Infrastructure;

/// <summary>
/// Persistence for local-lite (ADR 0002): SQLite in WAL mode. Reads open their own context;
/// every write runs in one transaction behind a single gate, because SQLite has one writer.
/// Optimistic bookings read outside the gate and are checked by the concurrency token inside it
/// (ADR 0001), so the optimism is real even though writes are serialized.
/// </summary>
public sealed class Store : IAsyncDisposable
{
    private readonly DbContextOptions<AforoDb> options;
    private readonly SemaphoreSlim gate = new(1, 1);

    public Store(string path)
    {
        Path = path;
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = true,
            DefaultTimeout = 30,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
        options = new DbContextOptionsBuilder<AforoDb>()
            .UseSqlite(cs)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
    }

    public string Path { get; }

    /// <summary>Applies pending migrations and turns WAL on; fresh = start from an empty file.</summary>
    public async Task InitializeAsync(bool fresh, CancellationToken ct = default)
    {
        if (fresh)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(Path + suffix);
            }
        }
        await using var db = NewContext();
        await db.Database.MigrateAsync(ct).ConfigureAwait(false); // Migrations/ (dotnet ef), also as a bundle in CI
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
    }

    /// <summary>A context for reads (no tracking by default).</summary>
    public AforoDb NewContext() => new(options);

    /// <summary>Runs fn inside the single write transaction; any exception rolls back.</summary>
    public async Task<T> WriteAsync<T>(Func<AforoDb, Task<T>> fn, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fn);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = NewContext();
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await fn(db).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        await using var db = NewContext();
        return await db.Database.CanConnectAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        gate.Dispose();
        SqliteConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }
}
