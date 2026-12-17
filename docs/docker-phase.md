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
  whole (up to 6 attempts, jittered) on 3960 update conflict, 1205 deadlock and 2601/2627 unique
  races, so a retry sees the winner and answers as the serialized run would.
- Outbox: the head-of-queue lease (conditional update of `LeaseUntilUnixMs`) is unchanged; one
  dispatcher per process chooses the heads in memory, so no `UPDLOCK, READPAST` hint was needed.
- `make test-sqlserver`: the whole integration suite on SQL Server through Testcontainers.MsSql.
  **16/16 passed in 37 s**, including the 300-concurrent-booking race (no 5xx, exact split).
  Peak: SQL Server container 869 MiB; system RAM 51.3 %.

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
  until a WSL memory limit is set (Miguel); see the tasks table for the fast-profile result.

## D3 — image

- Chiseled-extra ASP.NET Core runtime, `USER app`, no shell (`/bin/sh` cannot start), read-only root
  filesystem in compose. Size 456.4 MB (`docker image inspect`, includes the self-contained
  migrations bundle); build 1 min 19 s with a warm cache.
- Trivy 0.77.0 `image --severity HIGH,CRITICAL`: **0** (Ubuntu 24.04 packages and the three
  `deps.json`). Trivy `fs` on the repository (vuln, secret, misconfig): **0** High/Critical, Dockerfile
  misconfiguration 0. The single-file migrations bundle is not unpacked by Trivy (not scanned).

## Not run yet

D4 (ZAP), D5 (Native AOT), D6 (bench on SQL Server), D7 (Jaeger traces): see the tasks table.
