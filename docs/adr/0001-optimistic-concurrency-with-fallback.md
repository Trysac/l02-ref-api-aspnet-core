# ADR-0001: Optimistic concurrency with a concurrency token, bounded retries and a conditional fallback

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews

## Context and problem statement

The R1 family implements the same booking contract with a different concurrency strategy per
twin. The L02 sheet assigns the **optimistic** one: each event carries a version (`rowversion` on
SQL Server); a booking reads the event, decides, increments `SeatsTaken` and saves; if another
writer got there first EF Core throws `DbUpdateConcurrencyException` and the booking retries up to
5 times with jitter. The sheet also names the risk and the way out: "if the race fails by running
out of retries, switch to a conditional `UPDATE … WHERE SeatsTaken + @n <= Capacity` and document
why (a valuable result, not a failure)".

The suite's race layer and our own measurement fire 300 simultaneous clients at one event.

## Decision drivers

- The race invariants are absolute: never oversell, exact waitlist, unique positions, no 5xx.
- The sheet wants the optimistic path to be real and measured, retries included.
- Local-lite runs on SQLite (one writer, ADR 0004); SQL Server is the docker phase.

## Considered options

1. Optimistic only (5 attempts, then `409`): fails the invariants under a stampede.
2. Conditional `UPDATE` only (L04's strategy): exact, but not this twin's demonstration.
3. Optimistic first, the sheet's conditional `UPDATE` after the retries run out.

## Decision

Option 3.

- `Event.ConcurrencyStamp` is an EF Core concurrency token (a `rowversion` column on SQL Server);
  `SaveChangesAsync` bumps it on every modified event. The public `version` (ETag) is a separate
  column, because a no-op PATCH must bump the ETag (oracle issue #7) and seat counters must not.
- A booking reads its snapshot **outside** the write gate, decides with the pure rules
  (`Rules.Decide`), then attaches the snapshot inside the write transaction. EF checks the token in
  the `UPDATE … WHERE ConcurrencyStamp = @old`; a stale snapshot throws, the attempt counts in
  `aforo_booking_conflict_retries_total` and waits 1 to 5×attempt ms of jitter.
- After 5 lost attempts the booking runs the fallback inside the gate: a conditional
  `ExecuteUpdateAsync` (`SeatsTaken + n <= Capacity`, then the waitlist variant), counted in
  `aforo_booking_fallbacks_total`.
- `CHECK (SeatsTaken <= Capacity)` and the filtered unique index `IX_Bookings_Event_User_Active`
  (one active booking per user) are the safety net under both paths.

## Consequences

Measured with `scripts/measure_race.py` (5 rounds, published build, SQLite local-lite):

| Scenario | Retries per round | Fallbacks per round | p99 booking | Invariants |
|---|---|---|---|---|
| Stampede: 300 clients on one 50-seat event (`race.json`) | 1,476 | 294 of 300 | ≈ 3.0 s | exact in every round |
| Spread: the same 300 clients on 300 events (`race-spread.json`) | 0 | 0 | ≈ 1.1 s | exact in every round |

- Good: the invariants hold in both scenarios and in the suite's race layer (5/5), and the cost of
  optimism is visible instead of hidden: under a stampede on one row the optimistic path almost
  never wins, so 98 % of bookings are decided by the fallback after 5 wasted attempts. When writers
  touch different rows (the common case: many events, mostly reads) it commits first time, with
  zero retries and no lock held while deciding.
- Bad: under extreme contention optimism costs about 3× the latency of the spread case (5 rounds
  of stale reads and jitter before the fallback). That is the sheet's predicted outcome.
- On SQLite every write is serialized by the gate, so "lost the race" means "another write
  committed between my read and my turn". On SQL Server, with row versioning and concurrent
  writers, retries should be fewer and the fallback rarer; that comparison is docker-phase D6.

## Validation

- `tests/Aforo.IntegrationTests/RaceTests.cs`: 300 tasks with `Parallel.ForEachAsync`, exact
  confirmed/waitlisted/full split, `seatsTaken` read back, retry metric present.
- Conformance race layer (5/5) on every `ci` run; `docs/measurements/race*.json` regenerated with
  `python scripts/measure_race.py`.
- Revisit when the SQL Server numbers exist (docker phase D6).
