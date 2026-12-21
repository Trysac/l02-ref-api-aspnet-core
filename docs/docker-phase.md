# Docker phase (odd/tasks/docker-phase.md)

Run on 2026-12-17 on a Windows 11 laptop (31.4 GB RAM, Docker Desktop 4.103.0, engine 29.10.2,
WSL2 backend). Every figure below was measured in this run; anything not run says so.

## Images (tag kept readable next to the digest)

| Use | Image |
|---|---|
| SQL Server 2022 Developer (compose, Testcontainers) | `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04@sha256:4402d880dd4c34bfa7d8705e56a86cd6c88da80a1f6bbbe741f999e76264a090` |
| Build stage | `mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa` |
| Runtime | `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8` |
| Jaeger (profile `full`, D7) | `jaegertracing/jaeger:2.11.0@sha256:b585df1b6299bbbd16bf7c679da30389349736e4b6bc8f4f500142a75bf26ca8` |
| Trivy (D3) | `aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36` |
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
- Not run: the max-RPS search (p99 < 250 ms) on the normal mix.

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
