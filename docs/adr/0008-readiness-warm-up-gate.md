# ADR-0008: Readiness gate: /readyz waits for a short warm-up (SQL pool + hot routes)

- Status: Accepted (decision delegated by Miguel, 2026-12-22), kept on the measurement below
- Date: 2026-12-22
- Deciders: principal engineer (agent), decision delegated by Miguel (wave 3)

## Context and problem statement

D6 (docs/docker-phase.md) measured that a fresh API hit straight at 1,750-2,500 req/s answers with
p99 1.5-2.3 s (p50 about 330 ms) for the whole 20 s run, against p99 168 ms at 1,750/s when the
rate is stepped up from 250/s. Before this ADR /readyz answered 200 as soon as the store pinged
and the outbox dispatcher was alive, so the compose healthcheck (and any load balancer) sent full
traffic to a process whose SQL Server pool was empty (SqlClient creates pooled connections one at
a time) and whose hot paths had never run (JIT tier-up, EF Core query cache, SQL Server plan cache).

## Decision drivers

- Cold p99 an order of magnitude above the warm p99 at the same rate.
- No change to the contract: /readyz is already allowed to answer 503 (draining does).
- Must never keep a healthy process out of rotation forever.
- Kept only if it measurably helps (wave 2/3 rule).

## Considered options

1. Do nothing in the app; ramp traffic at the load balancer (slow start). Not available in compose
   and depends on the deployment.
2. Readiness gate with an in-process warm-up (this ADR).
3. Pool only: `Min Pool Size` in the connection string, no JIT warm-up.

## Decision

Option 2 (with option 3 inside it). On start, once Kestrel listens, `WarmupService`:

1. opens `AFORO_WARMUP_POOL` (default 32, 0-100) SQL Server connections at once and returns them to
   the pool; the same number becomes the pool's `Min Pool Size` unless the connection string sets
   one, so the pool does not shrink back below it when idle;
2. sends the five routes of the read mix (events list, event, availability, `/me`, my bookings)
   20 times each, 20 in flight, through the real HTTP pipeline on loopback, as the first member of
   the first organization when one exists (otherwise a token for nobody: the 401 path still runs the
   pipeline, the signature check and the user lookup). 100 requests stay under the 120/min user
   quota and that member's rate-limit window is dropped afterwards;
3. marks the app warm. Until then /readyz answers 503 `{"checks":{"warmup":"pending"}}`.

Any failure is logged and the app becomes ready anyway; the whole warm-up is capped at 30 s.
`AFORO_WARMUP=false` turns it off (ready as before). The compose healthcheck already calls
/readyz (`./aforo healthcheck`), so `docker compose up --wait` and any `depends_on:
service_healthy` see a warm API; `start_interval: 1s` makes the first healthy probe come sooner.
The Dockerfile now carries the same HEALTHCHECK (exec form), which also closes Trivy DS-0026.

## Consequences

- Good: below saturation the cold p99 falls from 719 ms to 99 ms (medians, 1,000/s) and dropped
  iterations from 257 to 33; the warm-up itself took 626 ms (pool 90 ms) in the logged run.
- Bad: time to ready grows by the warm-up; 32 idle SQL Server sessions per API process.
- Bad: the warm-up reads with a real member's identity (in-process token, loopback only); GETs only,
  nothing is written, and the quota is restored.

## Validation

`python scripts/measure_cold_start.py --runs 3 --rate <1750|1000> --out ...`: stack down -v, up
--wait, then straight at the rate with bench/k6-mix.js, warm-up off and on alternating, same image
(docs/measurements/cold-start-1000.json and cold-start-1750.json), final image `aforo-l02:docker-phase`
(SqlClient 6.1.8, SQL Server 2022-CU28-GDR1), run on 2026-12-22 with other repos' stacks on the
same laptop. Three runs per variant, 20 s each:

| Rate | Variant | p99 per run (ms) | p99 median | p95 median | p50 median | dropped (median) |
|---|---|---|---|---|---|---|
| 1,000/s | off | 861.8, 719.4, 408.0 | 719.4 | 85.3 | 13.5 | 257 |
| 1,000/s | on | 196.7, 99.4, 67.4 | 99.4 | 50.8 | 14.0 | 33 |
| 1,750/s | off | 2,538.8, 2,717.5, 2,599.6 | 2,599.6 | 1,544.3 | 500.6 | 16,117 |
| 1,750/s | on | 1,573.5, 1,913.5, 2,783.4 | 1,913.5 | 1,197.3 | 505.0 | 14,217 |

0 failed checks, 0 5xx and 0 API restarts in all 12 runs (E024 not seen again). At 1,750/s the
laptop no longer reached the rate at all (about 1,000/s achieved, API near 700 % CPU, other stacks
running), so both variants were capacity-bound and the comparison there is inconclusive; the
1,000/s set is the one that isolates the cold-start effect, and there the gate removes most of
it (p99 -86 % on the medians). Every "on" run was below every "off" run at 1,000/s.
Time from `up` to healthy (dominated by SQL Server's start): 17.2 s off vs 15.6 s on (medians),
so the 626 ms warm-up is inside the noise. /readyz was seen answering
`503 {"checks":{"warmup":"pending"}}` and then 200 after a `docker restart` of the API.
Kept.
