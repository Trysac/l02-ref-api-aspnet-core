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
  column, because the ETag follows the representation: seat counters must not bump it, and since
  contract 1.1.0 (issue #7) a PATCH that changes no field keeps `version` and the ETag, writes no
  audit entry and emits no webhook. Until 1.0.x this ADR followed the oracle and bumped the ETag on
  a no-op PATCH; spec 1.1.0 reversed that under Miguel's integrity criterion (no spurious
  `event.updated`, no false `412` for concurrent clients, no audit of a mutation that never
  happened). The use cases compare the representation before and after the merge and return early.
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
| Spread, the baseline: the same 300 clients on 300 events (`race-spread.json`) | 0 | 0 | ≈ 1.1 s | exact in every round |
| Stampede: 300 clients on one 50-seat event (`race.json`) | 1,474 | 293 of 300 | ≈ 3.0 s | exact in every round |

How to read it (review A3): both runs queue every write on SQLite's single gate, so the spread run's
1.1 s p99 is queueing, not concurrency control. The stampede's extra cost is what optimism adds on
one hot row: each snapshot goes stale while it waits for the gate (even an `event-full` refusal
needs a fresh stamp), five attempts are lost, and the fallback decides.

- Good: the invariants hold in both scenarios and in the suite's race layer (5/5), and the cost is
  visible instead of hidden: on one hot row 98 % of bookings are decided by the fallback after 5
  lost attempts. When writers touch different rows (many events, mostly reads) the optimistic path
  commits first time, with zero retries and no lock held while deciding.
- Bad: on the hot row the latency is about 2.7× the queueing baseline. That is the sheet's
  predicted outcome, amplified by the gate.
- On SQLite "lost the race" means "another write committed between my read and my turn". On SQL
  Server, with concurrent writers instead of a gate, the retry and fallback counts can differ in
  either direction; the strategy verdict waits for docker-phase D6, and the local numbers are not
  presented as one.

## Validation

- `tests/Aforo.IntegrationTests/RaceTests.cs`: 300 tasks with `Parallel.ForEachAsync`, exact
  confirmed/waitlisted/full split, `seatsTaken` read back, retry metric present.
- Conformance race layer (5/5) on every `ci` run; `docs/measurements/race*.json` regenerated with
  `python scripts/measure_race.py`.
- Revisit when the SQL Server numbers exist (docker phase D6).
