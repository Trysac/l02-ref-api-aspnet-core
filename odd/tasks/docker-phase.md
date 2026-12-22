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
| D2 | `compose.yaml` stack (API + SQL Server with `mem_limit: 2g` + webhook receiver u855 + healthchecks); full conformance against it. Test mode refuses non-loopback addresses by design, so the container needs an explicit opt-in for an isolated network (for example `AFORO_TEST_BIND_ANY=true`, honoured only together with test mode) before the suite can reach it | S1, S2 | inline | done (fast 273/273 and full 379/379 against compose on SQL Server, 300-client layer included) |  |
| D3 | Chiseled image (`Dockerfile`), size, non-root, read-only filesystem, Trivy scan (0 High/Critical) | S1, S2 | inline | done (456.4 MB chiseled-extra, non-root, no shell; Trivy image and fs 0 High/Critical) |  |
| D4 | OWASP ZAP API scan against the compose stack (0 High) | S1 | inline | done (ZAP 2.17.1 API scan, authenticated: 0 High, 0 Medium, 1 Low CORP header) |  |
| D5 | Native AOT inside the Linux image: EF Core compiled model + precompiled queries (experimental in EF Core 10), warnings summary (u710) | S1, S2 | inline | blocked (2026-12-21, ADR 0006: the compiled model generates, but EF Core 10.0.15 needs every query precompiled under AOT and its precompiler fails on all 75 query sites because the context is passed as a parameter (retried-closure transactions); ReadyToRun kept; docs/docker-phase.md) |  |
| D6 | Bench on SQL Server: the 300-client stampede (retries, fallbacks, p99), max RPS with p99 < 250 ms, memory with SQL Server included, JIT vs ReadyToRun startup in the image | S1, S2 | inline | done for startup and the 300-client stampede on SQL Server (p99 median 5,697 ms one event, 3,373 ms over 10 events, 0 5xx, invariants hold); max RPS with p99 < 250 ms on a read mix: 1,750/s in both warm runs (bench/k6-mix.js); one API crash in SqlClient at a cold 1,750/s start, not reproducible in 16 more cold starts with dumps on (E024 closed; restart policy, ADR 0007); full conformance 379/379 on the restore-layer image |  |
| D7 | Jaeger in compose; OTLP traces end to end | S1 | inline | done (Jaeger 2.11.0: 42 traces of aforo-l02; HTTP spans only, SqlClient not instrumented) |  |
| W3a | Wave 3 vulnerability sweep, all severities (NuGet, Trivy fs, Trivy image on the API and SQL Server images); fix all with a fix; residue by ID in docs/security-notes.md | S1 | inline | done (NuGet 0; SqlClient pinned 6.1.8 for a managed-SNI certificate fix; fs 1 Low DS-0026 fixed with a Dockerfile HEALTHCHECK; SQL Server CU27 94 High to CU28-GDR1 19 High, residue listed; API runtime base 0 High/Critical, 13 Medium IDs without a fix; API image 0 Critical, 0 High, 26 Medium [13 IDs, same as the base, no fix]) |  |
| W3b | ADR 0006 (AOT blocked) accepted: decision delegated by Miguel, 2026-12-22 | S1 | inline | done (ADR 0006 "Acceptance") |  |
| W3c | Readiness gate: /readyz 503 until a warm-up (SQL pool to a minimum, hot routes JIT-warmed); compose healthcheck uses it; cold-start p99 before/after with the same k6 script; keep only if it helps (ADR 0008) | S1, S2 | inline | done (ADR 0008 accepted and kept: cold p99 median 719 -> 99 ms at 1,000/s; inconclusive at 1,750/s, where the busy laptop could not reach the rate with or without it; 0 restarts in 12 runs) |  |
| W3d | Follow-ups from the main session: SQL Server 2025 compared on its newest official tag; full conformance on the final image with the warm-up on; authenticated ZAP scan compared with D4 | S1 | inline | done (2025-CU11-GDR1-ubuntu-24.04 21 High [7] vs 19 [6]: not adopted, ADR 0009; conformance 379/379 in 530 s; ZAP 0 High, 0 Medium, 1 Low, the same as D4, then 0/0/0 after the CORP header, E028) |  |
| W3e | SQL Server dev image: the pinned official 2022-CU28-GDR1 with its own Ubuntu packages upgraded (main session clarification); adopt only if the High goes and the tests pass | S1 | inline | done (glibc High fixed: 15 High [5 IDs, all Go stdlib in Microsoft's binaries] vs 19 [6]; Medium 209 -> 75; test-sqlserver 17/17, compose smoke OK; ADR 0009 amendment; full conformance 379/379 in 474 s on it) |  |
