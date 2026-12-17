# Docker phase

Objective: Run every check that needs containers once Miguel authorizes Docker for this repo.
Branch: `main`
Delivery: direct merge to main after local `make ci`
Runner: `docker compose up -d --wait && make conformance`

## Specs
- S1 Protocol §3.0.5: every task that needs Docker is listed here as `needs-miguel` with the RAM estimate.
- S2 Sheet L02 §4, §7, §9, §11: SQL Server 2022 Developer (≥ 2 GB RAM, `mem_limit` in compose), Testcontainers.MsSql, `aspnet:10.0-noble-chiseled` image, Trivy, memory "with SQL Server included".

## Tasks
| ID | Task | Specs | Route | Status | Commit |
|---|---|---|---|---|---|
| D1 | SQL Server 2022 provider wiring: the `bigint` concurrency token kept (ADR 0004; a real `rowversion` means rewriting the bumps), `datetimeoffset(3)`, head-of-queue outbox lease (not a plain `READPAST` claim), migrations set for SqlServer + bundle, `UPDLOCK, READPAST` only when choosing among queue heads, `READ_COMMITTED_SNAPSHOT`; Testcontainers.MsSql integration tests (ADR 0004) | S1, S2 | inline | done (Testcontainers 16/16 on SQL Server 2022 CU27; booking retry fixes E021/E022; docs/docker-phase.md) |  |
| D2 | `compose.yaml` stack (API + SQL Server with `mem_limit: 2g` + webhook receiver u855 + healthchecks); full conformance against it. Test mode refuses non-loopback addresses by design, so the container needs an explicit opt-in for an isolated network (for example `AFORO_TEST_BIND_ANY=true`, honoured only together with test mode) before the suite can reach it | S1, S2 | inline | done for the fast profile (273/273 against compose on SQL Server; race layer 4/4 runs green); full profile needs-miguel: WSL memory limit after E020 |  |
| D3 | Chiseled image (`Dockerfile`), size, non-root, read-only filesystem, Trivy scan (0 High/Critical) | S1, S2 | inline | done (456.4 MB chiseled-extra, non-root, no shell; Trivy image and fs 0 High/Critical) |  |
| D4 | OWASP ZAP API scan against the compose stack (0 High) | S1 | inline | done (ZAP 2.17.1 API scan, authenticated: 0 High, 0 Medium, 1 Low CORP header) |  |
| D5 | Native AOT inside the Linux image: EF Core compiled model + precompiled queries (experimental in EF Core 10), warnings summary (u710) | S1, S2 | inline | blocked (AOT publishes with 154 warnings, crashes: EF Core needs a compiled model; compiled model + precompiled queries + JsonNode rewrite is a scope decision for Miguel; docs/docker-phase.md) |  |
| D6 | Bench on SQL Server: the 300-client stampede (retries, fallbacks, p99), max RPS with p99 < 250 ms, memory with SQL Server included, JIT vs ReadyToRun startup in the image | S1, S2 | inline | in-progress (JIT vs ReadyToRun in the image: 3,906 vs 2,934 ms; memory with SQL Server 1,198 + 228 MiB; stampede, spread and max RPS need-miguel: WSL memory limit) |  |
| D7 | Jaeger in compose; OTLP traces end to end | S1 | inline | done (Jaeger 2.11.0: 42 traces of aforo-l02; HTTP spans only, SqlClient not instrumented) |  |
