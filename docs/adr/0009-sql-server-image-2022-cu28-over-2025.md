# ADR-0009: SQL Server image: stay on 2022-CU28-GDR1; 2025 is not cleaner; no derivative image

- Status: Accepted (decision delegated by Miguel, 2026-12-22)
- Date: 2026-12-22
- Deciders: principal engineer (agent), main session (wave 3)
- Amends: ADR 0004 (which SQL Server image the compose stack and Testcontainers use)

## Context and problem statement

Wave 3 asks for every vulnerability fixed. The SQL Server image is the only image of this repo
with High findings left: after moving from 2022-CU27 to the newest 2022 tag, 2022-CU28-GDR1, Trivy
still reports 19 High findings (6 IDs). They are in Microsoft's image, not in ours: glibc in the
Ubuntu base and the Go standard library compiled into Microsoft's `launchpad`, `launchpadd` and
`setnetbr`. SQL Server is a development dependency here (Developer edition, published on
127.0.0.1 only, not part of the API image).

## Considered options

1. Stay on 2022-CU28-GDR1 (newest SQL Server 2022 tag).
2. SQL Server 2025 on its newest concrete stable tag on Ubuntu 24.04,
   `2025-CU11-GDR1-ubuntu-24.04` (`sha256:8b39805405ae65bd6342cc9e848ee8fe33f7af819b85899654610c368ebfb901`).
3. Our own derivative (`FROM` the pinned image plus `apt-get` upgrades): breaks the
   official-images-only rule, and still cannot touch Microsoft's Go binaries.

## Measurements (Trivy 0.77.0, vuln scanner, all severities, 2026-12-22)

| Image | High | Medium | Low | High IDs |
|---|---|---|---|---|
| 2022-CU27-ubuntu-22.04 (before) | 94 [32] | 521 [251] | 77 [37] | - |
| 2022-CU28-GDR1-ubuntu-22.04 | 19 [6] | 209 [110] | 36 [16] | CVE-2026-136270 (glibc), CVE-2026-97044, -97048, -97049, -97050, -97053 (Go stdlib in launchpad/launchpadd/setnetbr) |
| 2025-CU11-GDR1-ubuntu-24.04 | 21 [7] | 286 [128] | 17 [10] | the same six plus CVE-2026-150246 (shadow `login`/`passwd`) |

Counts are findings (package x ID); unique IDs in brackets.

## Decision

Option 1. SQL Server 2025 is not cleaner: it carries the same Go stdlib Highs (Microsoft ships
the same `launchpad`/`setnetbr` builds, Go 1.27.4), the same glibc CVE on its 24.04 base, one more
High and about 40 % more Medium findings; it would also change the database major version the
sheet asks for (SQL Server 2022) with no gain. Option 3 stays out (official images only). The
remaining 6 High IDs, and the Medium/Low residue, are Microsoft's binaries and base, outside this
repo's control, and are listed by ID in docs/security-notes.md. Since 2025 was not adopted,
`make test-sqlserver` and a compose smoke on it were not run.

## Consequences

- Good: no derivative image to maintain; the image stays pinned by digest from Microsoft.
- Bad: 6 High IDs remain in a development dependency until Microsoft publishes a CU/GDR with
  glibc 2.35-0ubuntu3.19+ and Go 1.27.5+.

## Validation

On each new SQL Server 2022 CU/GDR tag, rescan (`trivy image`), and move the pin if the count drops.

## Amendment (2026-12-22, later): upgrade the official image's own Ubuntu packages

Amended by the main session's clarification: rebuilding an official image only to upgrade its own
distro packages keeps the base official and pinned and adds nothing from third parties, so it is
accepted (l04 does the same for PostgreSQL). Option 3 is therefore taken in that narrow form.

- `docker/mssql/Dockerfile`: `FROM` the pinned 2022-CU28-GDR1 digest, `apt-get upgrade` from the
  Ubuntu archive only (Microsoft's `packages.microsoft.com` list is left out, so `mssql-server` and
  `mssql-tools18` stay exactly as Microsoft shipped them), back to `USER mssql`, plus the same
  HEALTHCHECK as compose (Trivy DS-0026). 35 packages upgraded, glibc to 2.35-0ubuntu3.19 (published
  to jammy-security/jammy-updates on 2026-12-08).
- Trivy: **15 High [5 IDs], 75 Medium [43], 24 Low [11]**, against 19 [6] / 209 [110] / 36 [16]
  before. CVE-2026-136270 (glibc) is gone; the 5 High IDs left are the Go standard library inside
  Microsoft's `launchpad`, `launchpadd` and `setnetbr` (CVE-2026-97044, -97048, -97049, -97050,
  -97053), which only Microsoft can rebuild.
- Checks on the patched image: `make test-sqlserver` 17/17 (the Makefile builds the image first;
  the Testcontainers container keeps its 2 GiB limit); compose smoke on the production-like stack:
  SQL Server healthy through the new HEALTHCHECK and the compose probe, `/readyz` 200, register 201,
  login 200, create organization 201.
- Compose (`build: docker/mssql`) and Testcontainers now use `aforo-l02-mssql:2022-cu28-gdr1-patched`.
- Full conformance on the compose stack with this image and the final API image: 379/379 in
  474 s, 0 restarts (evidence/2026-12-22/conformance-L02.json).
- Cost: one local image build (about 2.4 GB, mostly the official layers) and a rebuild when the
  pinned digest moves.

