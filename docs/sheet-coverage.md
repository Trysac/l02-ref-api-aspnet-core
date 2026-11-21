# Sheet coverage (L02 and R1 common)

Every requirement of the L02 sheet, and where it stands. "Docker phase" items are listed with RAM
estimates in [`odd/tasks/docker-phase.md`](../odd/tasks/docker-phase.md) and wait on Miguel.

| Sheet § | Requirement | Status | Where |
|---|---|---|---|
| 1, 3 | Optimistic concurrency, 5 retries with jitter, `aforo_booking_conflict_retries_total` | done | ADR 0001, `BookingEndpoints.Decide` |
| 13 | Fallback to a conditional `UPDATE` if retries run out, documented | done, measured | ADR 0001, `aforo_booking_fallbacks_total`, `docs/measurements/race*.json` |
| 2 | Outbox `BackgroundService` with `UPDLOCK, READPAST` | done with a portable head-of-queue lease; SQL Server form in D1 | `Dispatcher.cs`, ADR 0004 |
| 2 | Output cache for availability with tag invalidation (u509) | not used, with reasons | ADR 0005 |
| 2 | OpenTelemetry traces, metrics, logs (OTLP), `/metrics` via the Prometheus exporter | metrics and traces done; OTLP log export not wired (console logs) | `Program.cs`, ADR 0005 |
| 3 | `MapGroup` + `TypedResults`, generated OpenAPI diffed with u057 | deviated: one route table, the contract's own OpenAPI served | ADR 0002 |
| 3 | Retry encapsulated (u608), decompression and body guards (u609) | retry loop in one method; no decompression enabled; 64 KiB cap | ADR 0002 |
| 3 | Native AOT measurement, u710 warnings summary, else ReadyToRun + trimming | done: two variants run, two build and crash (reasons) | ADR 0003, `docs/measurements/startup.json` |
| 4 | SQL Server 2022 Developer, `rowversion`, `datetimeoffset(3)`, `nvarchar(max)` + `ISJSON` outbox | docker phase; local-lite on SQLite; outbox body stored as bytes | ADR 0004, D1 |
| 4 | Migrations applied at start; `dotnet ef migrations bundle` in CI | at start: done; drift check in `ci`; bundle in `run_ci.py build` | ADR 0004 |
| 4 | Filtered unique index `IX_Bookings_Event_User_Active` | done (includes `checked_in`, per RN-02 and the oracle) | `AforoDb.cs`, migration |
| 4 | Seed loaded with u1008 (idempotency per environment) | the seed loader resets to the same state every time (fingerprint checked by the suite); u1008 itself is not used | `Seed.cs` |
| 5 | FluentValidation filters, `IProblemDetailsService`/`IExceptionHandler`, idempotency `IEndpointFilter`, ETag filter on `RowVersion`, `.resx` | deviated, each with a reason | ADR 0002 |
| 6 | Solution layout `src/Aforo.{Api,Domain,Infrastructure}`, `tests/*`, central packages, `.editorconfig` with analyzers as errors | done (`Aforo.slnx`, the .NET 10 solution format, instead of `Aforo.sln`) | repo root |
| 7 | xUnit v3 + `WebApplicationFactory` | done | `tests/Aforo.IntegrationTests` |
| 7 | Testcontainers.MsSql | docker phase | D1 |
| 7 | Own race with `Parallel.ForEachAsync` (300 tasks) | done | `RaceTests.cs` |
| 7 | Stryker.NET ≥ 70 % | done on `Aforo.Domain` (84.5 %); the Api's retry logic is covered by tests but not mutated | ADR 0005 |
| 7 | coverlet ≥ 85 %, `dotnet format --verify-no-changes`, suite with `make conformance` | done | `scripts/run_ci.py`, `Makefile` |
| 8 | ES256 with strict validation, argon2id with Konscious | done (own validator on `JsonWebTokens`, not `JwtBearer`) | ADR 0002, `Security.cs` |
| 8 | Role policies + tenant handler returning 404 | done in each use case | ADR 0002 |
| 8 | u709 report of endpoints without a policy, failing CI | done (`aforo policies`) | `docs/endpoint-policies.md` |
| 8 | `dotnet list package --vulnerable`, Trivy | first done in `ci`; Trivy is D3 | `scripts/checks.py` |
| 9 | Server GC, TieredPGO default, connection pool of 50 | server GC and defaults done; the pool size applies to SQL Server (D1), SQLite pools per file | ADR 0005 |
| 9 | `aspnet:10.0-noble-chiseled` image, `compose.yaml` with `mem_limit`, devcontainer | Dockerfile and compose written, not run (D2, D3); no devcontainer (needs Docker) | `Dockerfile`, `compose.yaml` |
| 10 | ADR-0001, ADR-0002, ADR-0003 | done (plus 0004, 0005) | `docs/adr/` |
| 10 | `vhs` recording, retries-per-second chart, post | not done: the recording needs vhs (a new tool, not approved) and the post is the owner's; the retry totals per round are measured instead | `docs/measurements/race.json` |
| 11 | Retries and p99 in the race; JIT vs ReadyToRun/AOT size and startup; memory with SQL Server | first two done; memory with SQL Server is D6 | ADR 0001, ADR 0003 |
| 13 | `azure-sql-edge` note for Apple Silicon | Azure SQL Edge was retired by Microsoft; SQL Server 2022 under Rosetta emulation is the documented route for D2 | this table |
| R1 §4 | `aforo.impl.yaml`, `make conformance`, port 8080 | done | `aforo.impl.yaml`, `Makefile` |
