# Aforo API · C# / ASP.NET Core

[Español](README.es.md)

> **The contract is not public yet.** It lives with its conformance suite in `r1-aforo-spec`, a private
> repository for now: links to it return 404, and the commands that download it (`make setup`, the conformance
> profiles) only work for its owner. The results below come from local runs, with their evidence in this repository.

![conformance](https://img.shields.io/badge/aforo%20conformance-379%2F379-brightgreen)
![coverage](https://img.shields.io/badge/coverage-97%25-brightgreen)
![mutation](https://img.shields.io/badge/mutation%20(domain)-97.7%25-brightgreen)
![dotnet](https://img.shields.io/badge/.NET-10%20LTS-blue)
![license](https://img.shields.io/badge/license-MIT-blue)

A booking API for events with limited seats (talks, workshops, rooms) that never sells a seat it
does not have. It implements the shared [Aforo contract 2.0.0](https://github.com/Trysac/r1-aforo-spec)
(OpenAPI 3.1, 45 operations) on .NET 10 and is graded by the family's black-box conformance suite.
This is the R1 twin of **optimistic concurrency**: every booking reads, decides and saves against
a concurrency token, retries up to five times when it loses, and falls back to a conditional
`UPDATE` when optimism stops paying. The cost of that choice is measured, not assumed.

Since contract 2.0.0 (release 1.1.0), adding a member is a uniform invitation (RN-15): `addMember`
answers the same `202` for any email and never looks the account up, and the invitee accepts it
from `/api/v1/me/invitations`, so no owner can probe which emails have an account.

## Results

| Check | Result | Evidence |
|---|---|---|
| Conformance, full profile (acceptance, security, webhooks, race, Schemathesis with 500 examples per operation, Newman) | **379 / 379** | [`evidence/`](evidence/) |
| Conformance, fast profile (every `ci` run) | 273 / 273 | `devlog/ci.jsonl` |
| Own tests: 50 unit + 16 integration, including a 300-task race with `Parallel.ForEachAsync` | 66 / 66 | `make test` |
| Line coverage (coverlet, unit + integration merged) | 97.4 % (gate 85 %) | `reports/dotnet/coverage.json` |
| Mutation score (Stryker.NET on the domain) | 97.7 % (break 70 %) | `make mutation` |
| Endpoint policy report (u709): routes whose authentication disagrees with the contract | 0 of 52 | [`docs/endpoint-policies.md`](docs/endpoint-policies.md) |

### The 300-user stampede

`make bench` releases 300 clients at once (one seat each, own idempotency keys) against the
published build, five rounds ([ADR 0001](docs/adr/0001-optimistic-concurrency-with-fallback.md)):

| Scenario | Optimistic retries per round | Fallbacks per round | p99 booking | Invariants |
|---|---|---|---|---|
| 300 clients, one 50-seat event | 1,474 | 293 of 300 | ≈ 3.0 s | exact: 50 confirmed, 25 waitlisted, 225 full |
| the same 300 clients on 300 events | 0 | 0 | ≈ 1.1 s | exact |

Read the two rows together. Both run on SQLite's single writer (local-lite), so the spread run is
the baseline: 300 writes queued on one gate, no conflicts, p99 about 1.1 s. What the stampede adds
is the cost of optimism on one hot row: snapshots go stale while waiting for the gate, five rounds
of retries are lost, and the sheet's fallback (a conditional `UPDATE`) decides 98 % of the
bookings. Whether optimism fares better on SQL Server, with concurrent writers instead of a gate,
is the docker phase's bench (D6).

### JIT, ReadyToRun and AOT

| Variant | Size | Ready (median) | Works |
|---|---|---|---|
| JIT, portable | 120.4 MB | 2,159 ms | yes |
| JIT, win-x64 | 24.3 MB | 2,143 ms | yes |
| ReadyToRun, win-x64 | 43.6 MB | 1,614 ms | yes: 25 % faster to ready, the deployment build |
| ReadyToRun + trimmed | 78.5 MB | - | no: EF Core needs reflection |
| Native AOT (51 warnings) | 48.7 MB | - | no: EF Core needs a compiled model |

Details and the reasons in [ADR 0003](docs/adr/0003-aot-what-worked-and-what-did-not.md).

## Start in 3 commands

.NET SDK 10.0.403 or a later patch (`global.json`), Python 3 and `uv` for the suite. No Docker needed for
local-lite.

```bash
make setup           # pin r1-aforo-spec v2.0.0 in .aforo-spec, install the suite, restore local tools
make up              # API in test mode on 127.0.0.1:20280 (SQLite)
make e2e             # full conformance profile against two fresh instances
```

Without `make`: `python scripts/run_ci.py ci | e2e | eval | load | build`.

| Port (127.0.0.1) | Use |
|---|---|
| 20280 | API in test mode (`make up`, conformance target) |
| 20281 | non-test probe instance (`--non-test-target`) |
| 20290-20296 | measurement runs (`make bench`, `make measure`) |

## Architecture

```mermaid
flowchart LR
  c[client] --> p[HttpPipeline: 405, 413, test-only 404, IP 429, 401, user 429]
  p --> u[use cases: 404, 403, 400, 422, 428/412, 409]
  u -->|snapshot reads| r[(SQLite readers, WAL)]
  u -->|one transaction per mutation, concurrency token checked| w[(SQLite single writer)]
  w -->|outbox rows| d[Dispatcher BackgroundService]
  d -->|HMAC-signed POST, SSRF guard per attempt| hook[webhook receivers]
```

- `src/Aforo.Domain`: pure rules (RN-01 to RN-08), timestamps, JSON Patch, CSV, iCalendar.
- `src/Aforo.Infrastructure`: EF Core 10 model and migrations, the store and its write gate, seed
  loader, security (ES256 tokens, argon2id, signer, AES-GCM secret box, SSRF guard).
- `src/Aforo.Api`: Minimal APIs mapped from one route table, the precedence pipeline, the
  contract's JSON Schema validator and problem catalog, use cases, dispatcher, OpenTelemetry.
- `tests/`: xUnit v3 on Microsoft.Testing.Platform; `WebApplicationFactory` for the integration
  tests.
- Production design: SQL Server 2022, `rowversion`, `UPDLOCK, READPAST`, a chiseled image
  (`compose.yaml`, `Dockerfile`, docker phase).

## Decisions

| ADR | Decision |
|---|---|
| [0001](docs/adr/0001-optimistic-concurrency-with-fallback.md) | Optimistic concurrency token, 5 retries with jitter, conditional `UPDATE` fallback |
| [0002](docs/adr/0002-minimal-apis-with-an-own-pipeline.md) | Minimal APIs with an own contract pipeline instead of controllers and stock filters |
| [0003](docs/adr/0003-aot-what-worked-and-what-did-not.md) | AOT: what worked and what did not; ship ReadyToRun |
| [0004](docs/adr/0004-local-lite-sqlite-and-the-sql-server-design.md) | Local-lite on SQLite with one write gate; SQL Server 2022 in the docker phase |
| [0005](docs/adr/0005-toolchain-tests-and-operations.md) | Toolchain, test stack (MTP, coverlet.MTP, Stryker) and operations defaults |
| [0006](docs/adr/0006-native-aot-blocked-by-ef-query-precompilation.md) | Native AOT stays blocked: EF Core 10 cannot precompile queries on a context passed as a parameter; keep ReadyToRun |
| [0007](docs/adr/0007-restart-policy-in-compose.md) | `restart: unless-stopped` in the production-like compose: resilience, not a fix for E024 |

## How it was built

All code and docs were written by an AI coding agent (Claude) in one session (100 % generated),
from the R1 sheets, the contract and the spec's reference oracle. Every step is logged in
[`devlog/`](devlog/) (tokens, time, errors): see [`docs/development-report.md`](docs/development-report.md).
Independent agent reviews and their resolution are in [`docs/reviews/`](docs/reviews/); every
sheet requirement and its status is in [`docs/sheet-coverage.md`](docs/sheet-coverage.md). The owner reviews the ADRs
marked `revisable-por-miguel`.

## Limitations

- Local-lite runs on SQLite with one writer, so the races prove the use cases stay exact under
  concurrent HTTP traffic, not EF Core against concurrent SQL Server transactions. SQL Server,
  Testcontainers, the image, Trivy, ZAP and the SQL Server bench are the docker phase
  ([`odd/tasks/docker-phase.md`](odd/tasks/docker-phase.md)).
- Rate limits and in-flight idempotency markers live in process memory: one replica.
- No public deployment: the API is a local demo (R1 sheet).

## Work with me

Need a .NET backend that holds up under concurrency, or a second opinion on one? See the
[portfolio hub](https://github.com/Trysac).

## How to verify

Prerequisites: .NET SDK 10 (see `global.json`), Python 3.12, uv, Node 24 and `make` (on Windows, Git Bash).

```bash
make setup        # clone r1-aforo-spec at the pinned tag into .aforo-spec, install its tools, restore dotnet tools
dotnet restore Aforo.slnx
make ci           # format, build, migrations drift, unit + coverage gate, mutation, publish, fast conformance, NuGet audit, secrets
```

Expected: `make ci` ends with `conclusion: success`; the fast conformance profile reports 273 passed, 0 failed. Windows note: the Hurl layer passes about 65 file paths to `hurl`; on a long checkout path `hurl.cmd` hits the 8191-character `cmd.exe` limit. Put `hurl.exe` (from `.aforo-spec/node_modules/@orangeopensource/hurl/dist`) on `PATH` and move the `.cmd` shims aside.
