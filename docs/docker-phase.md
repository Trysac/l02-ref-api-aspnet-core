# Docker phase (odd/tasks/docker-phase.md)

Run on 2026-12-17 on a Windows 11 laptop (31.4 GB RAM, Docker Desktop 4.103.0, engine 29.10.2,
WSL2 backend). Every figure below was measured in this run; anything not run says so.

## Images (tag kept readable next to the digest)

| Use | Image |
|---|---|
| SQL Server 2022 Developer, base of `docker/mssql` (its Ubuntu packages upgraded, ADR 0009; CU27 `sha256:4402d880…a090` until 2026-12-22) | `mcr.microsoft.com/mssql/server:2022-CU28-GDR1-ubuntu-22.04@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff` |
| Build stage (same tag rebuilt by Microsoft; `sha256:1c547a33…a0fa` until 2026-12-22) | `mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e` |
| Runtime | `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8` |
| Jaeger (profile `full`, D7) | `jaegertracing/jaeger:2.11.0@sha256:b585df1b6299bbbd16bf7c679da30389349736e4b6bc8f4f500142a75bf26ca8` |
| Trivy (D3) | `aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36` |
| k6 (D6, cold start) | `grafana/k6:1.8.3@sha256:2cd9cd09e4119340a122aaf06f30cf3009c19db23b87954909fba0d3eda58e08` |
| OWASP ZAP (D4) | `zaproxy/zap-stable:2.17.1@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c` |

The plain `noble-chiseled` runtime (`sha256:b0d2fb52…c2fb`) was tried first and dropped (E019).

## D1 — SQL Server 2022 provider

- `SqlServerAforoDb` (same model): `datetimeoffset(3)` timestamps, binary collation
  `Latin1_General_100_BIN2` on every string column (SQLite compares bytes; SQL Server's default
  collation is case-insensitive), the application-bumped `bigint` concurrency token kept (ADR 0004).
- Own migrations set `src/Aforo.Infrastructure/Migrations/SqlServer` (`InitialSqlServer`); `ci`
  checks drift for both contexts and `make build` writes `bin/efbundle-sqlserver`.
- `Store.Open(url)`: a `Server=...` connection string selects SQL Server. No write gate there:
  every write is a SNAPSHOT transaction on a database with `READ_COMMITTED_SNAPSHOT ON`, retried
  whole (up to 12 attempts, exponential backoff with jitter, cap 200 ms) on 3960 update
  conflict, 1205 deadlock and 2601/2627 unique races, so a retry sees the winner and answers as
  the serialized run would. The booking fallback (the sheet's conditional UPDATE) runs in READ
  COMMITTED instead: the UPDATE waits on the row lock rather than failing with 3960 (E021).
- Outbox: the head-of-queue lease (conditional update of `LeaseUntilUnixMs`) is unchanged; one
  dispatcher per process chooses the heads in memory, so no `UPDLOCK, READPAST` hint was needed.
- `make test-sqlserver`: the whole integration suite on SQL Server through Testcontainers.MsSql.
  **16/16 passed** (37 s first run, 30 s after the fixes), including the 300-concurrent-booking
  race (no 5xx, exact split; the waitlist cap is now asserted too). Peak: SQL Server container
  869 MiB; system RAM 51.3 %.

## D2 — compose stack

`compose.yaml` (SQL Server with `mem_limit: 2g` and a `sqlcmd` healthcheck; API read-only with
`/tmp` tmpfs, healthcheck `./aforo healthcheck`, since the image has no shell or curl) and
`compose.test.yaml` (test mode plus `AFORO_TEST_BIND_ANY=true`, only honoured with test mode; the
port stays published on 127.0.0.1). Secrets: `python scripts/compose_secrets.py` (random, git-ignored).
Conformance runs on the host: `AFORO_CONFORMANCE_TARGET=http://127.0.0.1:20280` and
`AFORO_CONFORMANCE_RECEIVER_URL=http://host.docker.internal:29101` (a container reaches the host's
loopback receiver through Docker Desktop, checked; no firewall rule needed).

- Stack up and healthy in 16 s (`up -d --wait`).
- Full profile, first attempt: security 148/148 and webhooks 6/6 against SQL Server, then the
  laptop rebooted uncleanly during the 300-client race layer (E020). The full profile stays pending
  until a WSL memory limit is set (Miguel); it is not counted as a failure.
- Full profile after the WSL limit (24 GB, journal): **379/379** against compose on SQL Server
  (acceptance 63, security 148, webhooks 6, race 5 including the 300-client layer, contract 51,
  newman 106), 8 min 8 s, no reboot; evidence/2026-12-17/conformance-L02.json. Peaks: SQL Server
  1,677 MiB, API 383 MiB, system 70.4 % (three other repos' agents were running at the same time).
- Full profile on the image built from the restore-layer Dockerfile (2026-12-21, wave 2):
  **379/379** (acceptance 63, security 148, webhooks 6, race 5, contract 51 with 23,879 generated
  cases, newman 106), 474 s, API 210 MiB after the run, no restart;
  evidence/2026-12-21/conformance-L02.json.
- Restart policy (ADR 0007): `restart: unless-stopped` on `api` and `sqlserver` in `compose.yaml`,
  so a crashed process comes back; resilience only, E024 keeps its own record.
- Fast profile (`python scripts/conformance.py --fast` with the two variables above):
  - run 1: 270/273, RACE-01/02/05 failed: a retried SNAPSHOT transaction reused the event object
    the failed attempt had already changed, so the waitlist reached 11 of 10 (E021);
  - run 2: 272/273, RACE-01 failed with 21 HTTP 500: 60 fallbacks on one row exhausted the
    retries with 3960 (E021, fallback moved to READ COMMITTED);
  - run 3: 272/273, RACE-05 failed with one 500: 10 simultaneous cancellations on one event
    exhausted 6 attempts (E022, budget 12 with backoff);
  - run 4: **273/273** (acceptance 63, security 148, webhooks 6, race 5, contract 51), no
    unhandled error in the API log; the race layer then passed 3 more times in a row.
- Memory with SQL Server included (`docker stats`, peak during the fast profile): SQL Server
  1,198 MiB, API 228 MiB; system RAM peak 59 % in that run.

## D3 — image

- Chiseled-extra ASP.NET Core runtime, `USER app`, no shell (`/bin/sh` cannot start), read-only root
  filesystem in compose. Size 456.4 MB (`docker image inspect`, includes the self-contained
  migrations bundle); build 1 min 19 s with a warm cache.
- Trivy 0.77.0 `image --severity HIGH,CRITICAL`: **0** (Ubuntu 24.04 packages and the three
  `deps.json`). Trivy `fs` on the repository (vuln, secret, misconfig): **0** High/Critical, Dockerfile
  misconfiguration 0. The single-file migrations bundle is not unpacked by Trivy (not scanned).
- Restore layer (2026-12-21, wave 2): the build stage copies `global.json`, the `Directory.*.props`,
  `dotnet-tools.json` and the three `*.csproj` first, runs `dotnet restore -r linux-x64` (with the
  ReadyToRun flag, so the crossgen pack is in the layer) and `dotnet tool restore`, then copies the
  sources and publishes with `--no-restore`. Timed with BuildKit, base images local, two rounds
  alternating old and new Dockerfile (other repos were building and benching on the same laptop, so
  single runs swing by up to 2x); a "source-only" rebuild appends a comment to one `.cs` file:

  | Build | Before (two runs) | After (two runs) |
  |---|---|---|
  | Cold (`--no-cache`) | 171.4 s, 85.0 s | 97.5 s, 83.7 s |
  | Source-only change | 118.4 s, 84.5 s | 54.4 s, 69.6 s |
  | Source-only: the publish step | 102.4 s, 71.2 s | 38.9 s, 56.9 s |

  Before, a source-only change re-ran the whole restore (the old `COPY . .` sat above it) and cost
  as much as a cold build; after, it reuses the package layer: about 40 % less on the mean
  (101 s to 62 s). A cold build is unchanged within the noise (one more layer). Kept.

## D4 — OWASP ZAP API scan

`zap-api-scan.py` on the production-like stack (`docker compose up -d --wait`, no test mode) from
the compose network, OpenAPI from `/openapi.json`, `-O http://api:8080`, authenticated as a user
registered through the API that owns one organization (Bearer header via the replacer).
61 imported URLs, 156 URLs visited, 40 s.

- **0 High, 0 Medium.** FAIL 0, WARN 1, PASS 119.
- Low: `Cross-Origin-Resource-Policy Header Missing or Invalid` (90004) on 5 responses.
- Informational: client-error responses (expected 4xx), one authentication request, a token-like
  value in a URL (the calendar feed token, by design of the contract), non-storable content.
- Limit: the access token is short-lived; requests after its expiry were scanned unauthenticated.

## D5 — Native AOT in the Linux image: blocked

In the pinned SDK image with clang and zlib (Ubuntu packages, throwaway container):
- With the repo's warnings-as-errors the publish stops on `JsonArray.Add<T>` (IL2026/IL3050).
- With warnings allowed (as in ADR 0003): publish succeeds, 154 trim/AOT warnings (IL2026 ×82,
  IL3050 ×56, IL2104 ×6, IL3053 ×5, IL3002 ×4, IL3000 ×1) at 133 sites; binary 53.3 MB.
- Start: `Model building is not supported when publishing with NativeAOT. Use a compiled model.`

Peak of the AOT build container: 4,079 MiB.

Retried on 2026-12-21 (backlog item 7, ADR 0006), still **blocked**, now for a precise reason:
- The compiled model generates fine for both contexts, but EF Core 10.0.15 also refuses, under
  NativeAOT, any query that was not precompiled and the runtime migrator (its own messages).
- `dotnet ef dbcontext optimize --precompile-queries --nativeaot` in the pinned SDK container
  (on Windows Roslyn's build host times out) fails on all 75 query sites: 52 "Dynamic LINQ
  queries are not supported", plus unknown identifiers, `UnreachableException` on captured
  parameters and 4 query-syntax sites; on `SqlServerAforoDb` the root `db` (typed as the base
  `AforoDb`) is not even recognised (19 sites).
- A minimal probe shows the rule: only a query on a context created as a local in the same
  method precompiles; a context received as a parameter does not, even with a constant predicate.
  Every write here runs as a retried closure that receives the context (ADR 0004, E021, E022).
- No AOT image could serve a query, so no AOT size, startup, RSS, throughput or conformance figure
  exists; ReadyToRun stays (D6 figures). The experiment's code was reverted.

## D6 — bench on SQL Server

- JIT vs ReadyToRun in the image (`python scripts/measure_image_startup.py`, five starts each in
  test mode on SQL Server, which re-creates the database, migrates and loads the seed;
  `docs/measurements/image-startup.json`): ready median **2,934 ms ReadyToRun vs 3,906 ms JIT**
  (−25 %); memory after 50 requests 101.1 vs 112.9 MiB; image 456.4 vs 427.7 MB.
- The sheet's stampede against the compose stack (`python scripts/measure_race.py --target
  http://127.0.0.1:20280 --store "SQL Server 2022 CU27 (compose)" --clients 300 --capacity 50`):

| Run | Rounds | p50 (median) | p99 (median) | 5xx | Invariants | Retries / fallbacks per round |
|---|---|---|---|---|---|---|
| 300 clients, one event (`race-sqlserver.json`) | 5 | 5,279 ms | 5,697 ms | 0 | hold every round | 1,447 / 277 |
| 300 clients over 10 events (`race-sqlserver-spread.json`) | 3 | 2,944 ms | 3,373 ms | 0 | hold every round | 1,138 / 200 |
| SQLite local-lite, one event (`race.json`, earlier run) | 5 | 2,759 ms | 3,002 ms | 0 | hold | 1,474 / 293 |

  On one hot row SQL Server is slower than the SQLite write gate: every SNAPSHOT conflict (3960)
  costs a rollback and a retry with backoff (E021, E022), and the 300 clients run from the same
  laptop. Correctness holds; latency on a single hot event is the known cost of the optimistic path.
- Max-RPS search (2026-12-21, wave 2; `bench/k6-mix.js`, `docs/measurements/max-rps-sqlserver.json`):
  the ReadyToRun image in test mode against SQL Server in compose (api `mem_limit` 1g, SQL Server 2g),
  k6 1.8.3 in a container on the compose network (512 MiB), constant arrival rate, 20 s per rate.
  The mix is the read side of a normal day: 35 % events list, 25 % availability, 20 % event, 10 %
  `/me`, 10 % my bookings, spread over 1,000 fresh members per rate so the 120/min per-user quota is
  never hit (any non-200 counts as a failure). Writes are covered by the stampede above. Other repos
  were running stacks on the same laptop, so the figures are a floor, not a capacity plan.

  | Rate | Run 1: p50 / p99 | Run 1: dropped | Run 4: p50 / p99 | Run 4: dropped |
  |---|---|---|---|---|
  | 250/s | 5.8 / 10.2 ms | 0 | 6.5 / 27.9 ms | 0 |
  | 1,000/s | 6.3 / 17.9 ms | 0 | 7.3 / 15.2 ms | 0 |
  | 1,500/s | 7.9 / 27.3 ms | 0 | 10.3 / 91.6 ms | 41 |
  | 1,750/s | - | - | 19.8 / 168.2 ms | 412 |
  | 2,000/s | 13.9 / 138.0 ms | 242 | 237.7 / 881.4 ms | 7,240 |
  | 2,500-3,000/s | 256.9 / 776.1 ms (3,000) | 23,295 | 291.2 / 863.1 ms (2,500) | 17,213 |

  0 non-200 and 0 5xx in every passing row. **Highest rate with p99 < 250 ms and 0 5xx: 1,750/s
  in both warm runs** (2,000/s passed once, in run 1); past that the API serves about 1,600/s and the
  rest queues (k6 drops iterations once 600 VUs are busy). API memory under load 140-360 MiB, SQL
  Server about 850 MiB.
- **Crash found (E024, closed as not reproducible):** in run 2 the stack was started straight at 1,750/s without the
  warm-up steps and the API process died 26 s after start (exit 139, not OOM-killed):
  `Process terminated. UnhandledException` with a single managed frame,
  `Microsoft.Data.SqlClient.SqlCommand.BuildParamList` (SqlClient 6.1.7), via the runtime's
  fallback fail-fast (the exception could not even be described;
  `docs/measurements/api-crash-2026-12-21.log`). Run 3 repeated the same cold start at 1,750/s and
  did not crash; no other run crashed. Reproduction with full dumps on (`DOTNET_DbgEnableMiniDump=1`,
  `DOTNET_DbgMiniDumpType=4`, crash report, dump folder bind-mounted): batch A, 8 cold starts
  straight at 1,750/s, and batch B, 8 cold starts at 2,500/s: **0 crashes, 0 restarts, 0 5xx, no
  dump**. In all, 1 crash in 18 cold starts and 0 in 13 warm stepped rates: not reproducible, cause
  not established (no dump of the one crash exists). Closed with two measures that do not claim a
  fix: `restart: unless-stopped` (ADR 0007), and the cold-start note below.
- Cold start: hit straight at 1,750-2,500/s, every run had p99 1.5-2.3 s (p50 about 330 ms) for
  the whole 20 s, against 168 ms at 1,750/s when stepped up from 250/s. A deployment should warm up
  before taking full traffic (a readiness gate or a ramp at the load balancer; STATE.md).

## Wave 3 (2026-12-22): vulnerabilities and the readiness gate

- Sweep, all severities (docs/security-notes.md has the counts and the residue by ID): NuGet 0;
  Trivy fs 1 Low (DS-0026) fixed with a Dockerfile HEALTHCHECK; SQL Server 2022-CU27 -> CU28-GDR1
  (94 -> 19 High); API image 0 Critical, 0 High, 26 Medium (13 IDs, all in the chiseled base, no
  fix); `Microsoft.Data.SqlClient` pinned to 6.1.8. `make test-sqlserver` 17/17 on CU28-GDR1 with
  the Testcontainers SQL Server now limited to 2 GiB.
- Readiness gate (ADR 0008): cold p99 median 719 ms -> 99 ms at 1,000/s (k6 read mix, 3 runs per
  variant, `scripts/measure_cold_start.py`, docs/measurements/cold-start-1000.json); at 1,750/s
  both variants were capacity-bound on the shared laptop (2,600 vs 1,914 ms, inconclusive,
  cold-start-1750.json). This also supersedes the cold-start note in D6 above: the gate is the
  warm-up that note recommended.
- SQL Server 2025 (`2025-CU11-GDR1-ubuntu-24.04`) scanned as the other official option: 21 High
  [7 IDs] vs 19 [6] on 2022-CU28-GDR1, the same Go stdlib and glibc IDs plus one more; not adopted
  (ADR 0009), image removed after the scan.
- ZAP 2.17.1 API scan, authenticated, on the production-like stack with the final image
  (`python scripts/zap_scan.py`, docs/measurements/zap-2026-12-22.json): 156 URLs, **0 High,
  0 Medium, 1 Low** (Cross-Origin-Resource-Policy, 90004: 5 instances in the JSON report, "x 6" in the WARN line),
  4 informational; FAIL 0, WARN 1, PASS 119. Same counts as D4 on 2026-12-17 (0/0/1, PASS 119).
  The scan is now a script (it was run by hand in D4). Then every response got
  `Cross-Origin-Resource-Policy: same-origin` (E028; the spec enables no CORS, §3.7, and the calendar
  feed is read by calendar clients, not embedded cross-origin by browsers): rerun **0 High,
  0 Medium, 0 Low**, 4 informational, FAIL 0, WARN 0, PASS 120 (zap-2026-12-22-corp.json).
- Full conformance on the final wave 3 image (SqlClient 6.1.8, warm-up on, SQL Server
  2022-CU28-GDR1, compose test stack): **379/379** (acceptance 63, security 148, webhooks 6,
  race 5, contract 51 with 23,879 generated cases, newman 106) in 530 s; API 222 MiB after the
  run, 0 restarts; warm-up 595 ms (pool 87 ms).
- Full conformance again on the final image with the CORP header (E028), warm-up on: **379/379**
  (acceptance 63, security 148, webhooks 6, race 5, contract 51 with 23,879 generated cases,
  newman 106) in 558 s; API 206 MiB after the run, 0 restarts; warm-up 869 ms (pool 102 ms);
  evidence/2026-12-22/conformance-L02.json (this run replaced the earlier one of the same day).
- SQL Server dev image with its Ubuntu packages upgraded (`docker/mssql`, ADR 0009 amendment): 35
  packages, glibc 2.35-0ubuntu3.19; Trivy 15 High [5] / 75 Medium [43] / 24 Low [11] (was 19 [6] /
  209 [110] / 36 [16]); `make test-sqlserver` 17/17 and a compose smoke pass on it. The 5 High IDs
  left are Go stdlib inside Microsoft's binaries. Full conformance on it with the final API image (compose stack, `--no-build`): 379/379 in 474 s, 0 restarts, API 204 MiB / 1 GiB, SQL Server 1.39 GiB / 2 GiB, warm-up 615 ms.

## D7 — Jaeger

`AFORO_OTLP_ENDPOINT=http://jaeger:4317 docker compose --profile full up -d --wait`: after 40
requests Jaeger listed the service `aforo-l02` with 42 traces (`GET /readyz`, `GET /api/v1/orgs`).
The spans are ASP.NET Core server spans; SQL Server calls are not instrumented (no SqlClient
instrumentation package), so the database does not appear in the traces.

## Running several repos at once

The conformance oracle binds fixed ports 29100-29102 and shares one `reports/` folder, so only one
conformance run (including the one inside `make ci` and the pre-push hook) can run per machine;
they are serialized with a machine-wide lock directory (journal, 2026-12-17).

## Teardown

`docker compose --profile full -f compose.yaml -f compose.test.yaml down -v`, the Trivy cache
volume, ZAP's anonymous volume and the locally built images removed; `docker ps -a` and
`docker volume ls` empty afterwards. Base images stay.
