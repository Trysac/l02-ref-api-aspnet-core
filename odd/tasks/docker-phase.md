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
| D1 | SQL Server 2022 provider wiring: `rowversion` token, `datetimeoffset(3)`, migrations set for SqlServer + bundle, outbox claim with `UPDLOCK, READPAST`, `READ_COMMITTED_SNAPSHOT`; Testcontainers.MsSql integration tests (ADR 0004) | S1, S2 | inline | needs-miguel (authorize Docker; estimated RAM: 2.5 GB) | |
| D2 | `compose.yaml` stack (API + SQL Server with `mem_limit: 2g` + webhook receiver); full conformance against it | S1, S2 | inline | needs-miguel (authorize Docker; estimated RAM: 3 GB) | |
| D3 | Chiseled image (`Dockerfile`), size, non-root, read-only filesystem, Trivy scan (0 High/Critical) | S1, S2 | inline | needs-miguel (authorize Docker; estimated RAM: 1 GB) | |
| D4 | OWASP ZAP API scan against the compose stack (0 High) | S1 | inline | needs-miguel (authorize Docker; estimated RAM: 2 GB) | |
| D5 | Native AOT inside the Linux image: EF Core compiled model + precompiled queries (experimental in EF Core 10), warnings summary (u710) | S1, S2 | inline | needs-miguel (authorize Docker; estimated RAM: 2 GB) | |
| D6 | Bench on SQL Server: the 300-client stampede (retries, fallbacks, p99), max RPS with p99 < 250 ms, memory with SQL Server included, JIT vs ReadyToRun startup in the image | S1, S2 | inline | needs-miguel (authorize Docker; estimated RAM: 3.5 GB) | |
| D7 | Jaeger in compose; OTLP traces end to end | S1 | inline | needs-miguel (authorize Docker; estimated RAM: 1 GB) | |
