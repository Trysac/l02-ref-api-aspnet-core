# ADR-0004: Local-lite on SQLite with one write gate; SQL Server 2022 is the docker phase

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews

## Context and problem statement

The sheet's database is SQL Server 2022 in a Developer container (≥ 2 GB of RAM) with
`Events.RowVersion rowversion`, a filtered unique index, `datetimeoffset(3)` timestamps, an outbox
claimed with `UPDLOCK, READPAST`, migrations applied at start and shipped as a
`dotnet ef migrations bundle`, and Testcontainers.MsSql in the tests. The build protocol forbids
Docker until Miguel authorizes it (protocol §3.0), so the whole contract must run, and be graded,
without a container.

## Decision drivers

- Full conformance locally, now, with no container.
- The same EF Core model and use cases when SQL Server arrives: no second code path to keep.
- Say plainly what local runs prove and what they do not.

## Considered options

1. Wait for Docker before writing the persistence layer.
2. EF Core in-memory provider: no transactions, no constraints; it would prove nothing.
3. EF Core on SQLite (WAL) with one write gate; the SQL Server mapping designed and listed for the
   docker phase.

## Decision

Option 3.

- `Store` opens SQLite in WAL mode; reads use their own no-tracking contexts; every mutation runs
  in one transaction behind a `SemaphoreSlim(1)`, because SQLite has a single writer. Bookings read
  their snapshot outside the gate, so the optimistic check (ADR 0001) is real.
- The model carries the production constraints on both providers: `CK_Events_Seats`
  (`SeatsTaken <= Capacity`), status and role checks, and the filtered unique index
  `IX_Bookings_Event_User_Active` (confirmed, waitlisted and checked-in count as active, as RN-02
  and the oracle say; the sheet's `Status IN (0,1)` predates the checked-in rule).
- Migrations: `src/Aforo.Infrastructure/Migrations` (dotnet-ef 10.0.15 as a repo-local tool),
  applied at start with `MigrateAsync`; `ci` fails on model drift
  (`migrations has-pending-model-changes`) and `run_ci.py build` produces `bin/efbundle`.
  Contract 2.0.0 added the second migration, `Invitations` (RN-15): invitations keyed by
  (`OrgId`, `EmailLower`) with no user column, status and role checks; `expired` is derived from
  `ExpiresAt` on the wire, never stored.
- Timestamps are UTC `DateTime` with a converter that pins `DateTimeKind.Utc` (SQLite has no
  `datetimeoffset`); on SQL Server they map to `datetimeoffset(3)`.
- The outbox dispatcher claims rows with a lease column (`LeaseUntilUnixMs`) in a conditional
  update, the portable form of `UPDLOCK, READPAST`.

Mapping to SQL Server 2022 (docker-phase task D1):

| Local-lite (SQLite) | SQL Server 2022 |
|---|---|
| `ConcurrencyStamp`: a `long` concurrency token the application bumps (`SaveChangesAsync`, and the fallback's `ExecuteUpdate`) | the same `bigint` token, so the use cases do not change; a database-generated `rowversion` (`byte[]`, cannot be set) would need the manual bumps removed and the fallback not to touch the stamp, so it is not used (review A1) |
| one write gate | concurrent transactions, `READ_COMMITTED_SNAPSHOT ON` |
| lease column on the head of each (subscription, resource) queue | the same head-of-queue lease; a plain `TOP (n) … WITH (UPDLOCK, READPAST)` would skip a locked head and send a later delivery of the same resource first, breaking spec §3.6 order (review A8), so `READPAST` only applies to choosing among heads |
| `DateTime` UTC + converter | `datetimeoffset(3)` |
| `Migrations/` for SQLite | a second migrations set for the SqlServer provider + bundle in CI |
| xUnit in-process tests | Testcontainers.MsSql integration tests |
| unique-index violation (only reachable with concurrent writers) | mapped to `409 booking-exists`, not a 500 (already in the code) |

## Consequences

- Good: 344/344 locally; the race invariants hold with real HTTP concurrency against a real
  transactional store with the production constraints.
- Bad: the local races prove the use cases stay exact under concurrent requests on a serialized
  writer, not EF Core's behaviour against concurrent SQL Server transactions. That proof, the
  SQL Server migrations set, the RAM measurement and the JIT vs AOT figures "with SQL Server
  included" are docker phase (`odd/tasks/docker-phase.md`).
- Bad: `AFORO_DB_URL` with a SQL Server connection string is refused at start with a pointer to
  D1, instead of half-working.

## Validation

`ci` runs migrations-drift, the integration tests (which migrate a fresh file) and the suite on a
fresh database per instance. Revisit at docker-phase D1.

Update 2026-12-17 (docker-phase D1 implemented): the mapping above is in the code as
`SqlServerAforoDb` with its own migrations set. "Concurrent transactions" became SNAPSHOT
transactions retried whole on update conflicts, deadlocks and unique-key races, so endpoints
without a concurrency token keep the serialized behaviour; strings carry a binary collation to
match SQLite. The integration suite passes on SQL Server 2022 through Testcontainers
(`make test-sqlserver`); evidence in `docs/docker-phase.md`.
