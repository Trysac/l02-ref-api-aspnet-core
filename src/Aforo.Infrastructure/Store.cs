using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Aforo.Infrastructure;

/// <summary>
/// Persistence. Local-lite (ADR 0002) is SQLite in WAL mode: reads open their own context and
/// every write runs in one transaction behind a single gate, because SQLite has one writer.
/// SQL Server 2022 (docker-phase D1, ADR 0004) has no gate: each write is a SNAPSHOT transaction
/// on a database with READ_COMMITTED_SNAPSHOT on, retried whole (with backoff) on an update conflict, a deadlock
/// or a unique-key race, so a retry sees the winner's commit and answers as the serialized run would.
/// Optimistic bookings read outside the write and are checked by the concurrency token (ADR 0001).
/// </summary>
public sealed class Store : IAsyncDisposable
{
    /// <summary>
    /// Attempts of one SQL Server write before the error reaches the caller: enough for the
    /// contract's widest fan-in on one row (10 simultaneous cancellations, RACE-05), E021.
    /// </summary>
    public const int MaxSqlServerAttempts = 12;

    // 3960 snapshot update conflict, 1205 deadlock victim, 2601/2627 unique index or key.
    private static readonly int[] RetryableSqlErrors = [3960, 1205, 2601, 2627];

    private readonly DbContextOptions options;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>A SQLite store on a file (local-lite).</summary>
    public Store(string path)
    {
        Path = path;
        Description = "sqlite:" + path;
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

    private Store(SqlConnectionStringBuilder cs)
    {
        IsSqlServer = true;
        Path = "";
        Description = $"sqlserver:{cs.DataSource}/{cs.InitialCatalog}"; // never the password
        MinPoolSize = cs.MinPoolSize;
        options = new DbContextOptionsBuilder<SqlServerAforoDb>()
            .UseSqlServer(cs.ConnectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
    }

    /// <summary>The SQLite file, or empty on SQL Server.</summary>
    public string Path { get; }

    /// <summary>Provider and location for logs, without credentials.</summary>
    public string Description { get; }

    public bool IsSqlServer { get; }

    /// <summary>An ADO.NET SQL Server connection string ("Server=...") or a SQLite file path.</summary>
    public static bool IsSqlServerUrl(string url) =>
        url is not null && url.TrimStart().StartsWith("Server=", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens the store. minPool (SQL Server only) becomes the pool's Min Pool Size unless the
    /// connection string sets one, so the connections the warm-up opens are kept (ADR 0008).
    /// </summary>
    public static Store Open(string url, int minPool = 0)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!IsSqlServerUrl(url))
        {
            return new Store(url);
        }
        var cs = new SqlConnectionStringBuilder(url);
        if (minPool > 0 && !cs.ShouldSerialize("Min Pool Size"))
        {
            cs.MinPoolSize = Math.Min(minPool, cs.MaxPoolSize);
        }
        return new Store(cs);
    }

    /// <summary>The pool's Min Pool Size on SQL Server; 0 on SQLite.</summary>
    public int MinPoolSize { get; private init; }

    /// <summary>
    /// Opens n SQL Server connections at once and returns them to the pool (ADR 0008), so the first
    /// burst of traffic does not wait on logins; each runs a trivial query. No-op on SQLite.
    /// </summary>
    public async Task<int> WarmPoolAsync(int n, CancellationToken ct = default)
    {
        if (!IsSqlServer || n <= 0)
        {
            return 0;
        }
        var contexts = Enumerable.Range(0, n).Select(_ => NewContext()).ToList();
        try
        {
            await Task.WhenAll(contexts.Select(async db =>
            {
                await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync("SELECT 1", ct).ConfigureAwait(false);
            })).ConfigureAwait(false);
            return n;
        }
        finally
        {
            foreach (var db in contexts)
            {
                await db.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Applies pending migrations; fresh = start from an empty database. SQLite turns WAL on;
    /// SQL Server turns snapshot isolation and READ_COMMITTED_SNAPSHOT on.
    /// </summary>
    public async Task InitializeAsync(bool fresh, CancellationToken ct = default)
    {
        if (IsSqlServer)
        {
            await using (var db = NewContext())
            {
                if (fresh)
                {
                    await db.Database.EnsureDeletedAsync(ct).ConfigureAwait(false);
                }
                await db.Database.MigrateAsync(ct).ConfigureAwait(false); // Migrations/SqlServer, also as a bundle
                await db.Database.ExecuteSqlRawAsync(
                    "IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) = 0 " +
                    "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON; " +
                    "IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()) = 0 " +
                    "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;", ct).ConfigureAwait(false);
            }
            SqlConnection.ClearAllPools(); // ROLLBACK IMMEDIATE may have closed pooled sessions
            return;
        }
        if (fresh)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(Path + suffix);
            }
        }
        await using var lite = NewContext();
        await lite.Database.MigrateAsync(ct).ConfigureAwait(false); // Migrations/ (dotnet ef), also as a bundle in CI
        await lite.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
    }

    /// <summary>A context for reads (no tracking by default).</summary>
    public AforoDb NewContext() => IsSqlServer ? new SqlServerAforoDb(options) : new AforoDb((DbContextOptions<AforoDb>)options);

    /// <summary>
    /// Runs fn inside one write transaction; any exception rolls back. On SQL Server fn may run
    /// again from the start (fresh context and snapshot), so it must keep its effects in the database.
    /// SQL Server isolation: SNAPSHOT by default; READ COMMITTED for a conditional UPDATE on a hot
    /// row (the booking fallback), which then waits on the row lock instead of failing with 3960.
    /// SQLite ignores the level: the gate serializes every write.
    /// </summary>
    public Task<T> WriteAsync<T>(Func<AforoDb, Task<T>> fn, CancellationToken ct = default) => WriteAsync(fn, null, ct);

    /// <inheritdoc cref="WriteAsync{T}(Func{AforoDb, Task{T}}, CancellationToken)"/>
    public async Task<T> WriteAsync<T>(Func<AforoDb, Task<T>> fn, IsolationLevel? isolation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fn);
        if (IsSqlServer)
        {
            return await WriteSqlServerAsync(fn, isolation ?? IsolationLevel.Snapshot, ct).ConfigureAwait(false);
        }
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunAsync(fn, IsolationLevel.Serializable, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<T> WriteSqlServerAsync<T>(Func<AforoDb, Task<T>> fn, IsolationLevel isolation, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RunAsync(fn, isolation, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < MaxSqlServerAttempts && IsRetryable(e))
            {
                // Exponential backoff with full jitter, capped at 200 ms.
                await Task.Delay(Random.Shared.Next(1, Math.Min(200, 5 << Math.Min(attempt, 6))), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<T> RunAsync<T>(Func<AforoDb, Task<T>> fn, IsolationLevel isolation, CancellationToken ct)
    {
        await using var db = NewContext();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        await using var tx = IsSqlServer
            ? await db.Database.BeginTransactionAsync(isolation, ct).ConfigureAwait(false)
            : await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await fn(db).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>A SQL Server error that a fresh run of the whole transaction can resolve.</summary>
    public static bool IsRetryable(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            if (x is SqlException sql && sql.Errors.Cast<SqlError>().Any(err => RetryableSqlErrors.Contains(err.Number)))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        await using var db = NewContext();
        return await db.Database.CanConnectAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        gate.Dispose();
        if (IsSqlServer)
        {
            SqlConnection.ClearAllPools();
        }
        else
        {
            SqliteConnection.ClearAllPools();
        }
        return ValueTask.CompletedTask;
    }
}
