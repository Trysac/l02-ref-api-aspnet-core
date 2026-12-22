# Security notes (closure 2026-12-16)

Scans run on the closure checkout (fresh clone of `main`), from the main PC.

| Tool | Scope | Result |
|---|---|---|
| gitleaks 8.30.1 | full git history (`gitleaks git`) | no leaks found |
| semgrep 1.180.0 `p/default` | whole tree | 11 findings: 1 fixed, 10 accepted below |
| NuGet audit (`dotnet restore`, `NuGetAuditMode=all`) and `dotnet list package --vulnerable --include-transitive` | all 5 projects, direct and transitive | 1 advisory found, fixed; clean after the fix |
| osv-scanner 2.6.0 | not usable: central package management without a lockfile, it found 0 packages | replaced by the two NuGet checks above |
| OWASP ZAP 2.17.1 API scan, authenticated (`scripts/zap_scan.py`) | production-like compose stack, 2026-12-22 (docs/measurements/zap-2026-12-22.json) | before: 0 High, 0 Medium, 1 Low (CORP header, 90004), as on 2026-12-17; after `Cross-Origin-Resource-Policy: same-origin` (E028): **0 High, 0 Medium, 0 Low**, PASS 120 (zap-2026-12-22-corp.json) |
| Trivy (image, config) | not run at closure | run in the docker phase (docs/docker-phase.md D3) and in the wave 3 sweep below |

## Fixed

- `Microsoft.Bcl.Cryptography` 10.0.2 (transitive) had GHSA-jhxf-6qff-p2jg (patched in 10.0.16 per
  the advisory data). The restore failed with NU1903 because the repo treats audit warnings as
  errors. Fixed with `CentralPackageTransitivePinningEnabled` and a pin to 10.0.16 in
  `Directory.Packages.props`. `make ci` then passed, including its `vulns` step.
- `renovate.json`: semgrep `renovate-missing-minimum-release-age`; added `minimumReleaseAge: 7 days`.

## Accepted findings

- `dynamic-urllib-use-detected` (`scripts/conformance.py`, `scripts/measure_race.py`,
  `scripts/measure_startup.py`) and `insecure-request-object` / `insecure-urlopen`
  (`scripts/measure_startup.py`): the URLs are `http://127.0.0.1:<port>` of the app the script
  starts itself in test mode; plain HTTP on loopback, no user input. Dev tooling, not shipped.
- `use-defused-xml-parse` (`scripts/dotnet_test.py`, `scripts/run_ci.py`): `ET.parse` of the
  TRX/JUnit/coverage reports the local test run has just written; not external input. Dev tooling.

## Not covered

- Linux CI: see `STATE.md`, "Falta (Miguel)". The image scan, ZAP and SQL Server runs were done in the docker phase (docs/docker-phase.md) and the wave 3 sweep below.

## Wave 3 sweep (2026-12-22): every severity, counts before and after

Tools: `dotnet list package --vulnerable --include-transitive` (all five projects, production and
test), Trivy 0.77.0 `fs --scanners vuln,secret,misconfig` on the tracked files (`git archive HEAD`),
Trivy `image --scanners vuln,secret` on the API image and on the SQL Server image of compose.
Counts are findings (package x ID); unique IDs in brackets.

| Target | Before | After | Change |
|---|---|---|---|
| NuGet, direct and transitive | 0 | 0 | none needed (YamlDotNet fixed in wave 2, E025) |
| Microsoft.Data.SqlClient (no advisory) | 6.1.7 via EF Core 10.0.15 | 6.1.8, transitive pin | 6.1.8 fixes the managed SNI path (Linux) ignoring `HostNameInCertificate` during certificate validation (dotnet/SqlClient #4905); not exploitable with this repo's `TrustServerCertificate=True` dev string, but it is the driver a real deployment would use |
| Trivy fs, tracked files | 1 Low (DS-0026 no HEALTHCHECK) | 0 | Dockerfile HEALTHCHECK in exec form (ADR 0008) |
| SQL Server image | 2022-CU27: 94 High [32], 521 Medium [251], 77 Low [37] | 2022-CU28-GDR1: 19 High [6], 209 Medium [110], 36 Low [16] | newest official patch tag (compose and Testcontainers) |
| SQL Server dev image, Ubuntu packages upgraded (`docker/mssql`, ADR 0009 amendment) | 2022-CU28-GDR1: 19 High [6], 209 Medium [110], 36 Low [16] | **15 High [5], 75 Medium [43], 24 Low [11]**; glibc CVE-2026-136270 fixed; only Microsoft's Go binaries keep Highs | adopted in compose and Testcontainers |
| SQL Server 2025 (evaluated, not adopted) | - | 2025-CU11-GDR1-ubuntu-24.04: 21 High [7], 286 Medium [128], 17 Low [10] | not cleaner: the same six High IDs plus CVE-2026-150246 (ADR 0009) |
| API runtime base `aspnet:10.0.16-noble-chiseled-extra` | 26 Medium [13], 0 High/Critical | API image `aforo-l02:docker-phase` (456.5 MB): 26 Medium [13], 0 High/Critical, no NuGet finding in the three deps.json | already the newest patch tag and digest; SDK build stage moved to the rebuilt `10.0.405-noble` digest |

### Accepted residue

API image (Ubuntu 24.04 chiseled packages: openssl, libc6, libgcc/libstdc++, libicu74). None has
a fixed version in Ubuntu yet, and a chiseled image has no package manager, so only a new
Microsoft base can remove them; there is no smaller official .NET base with ICU (SqlClient
refuses invariant globalization, E019) on a newer distro:
- Medium (13 IDs): CVE-2026-114690, CVE-2026-114691, CVE-2026-115455, CVE-2026-115456, CVE-2026-120666, CVE-2026-121481, CVE-2026-121757, CVE-2026-125709, CVE-2026-137326, CVE-2026-145112, CVE-2026-146837, CVE-2026-146838, CVE-2026-95690

SQL Server image `2022-CU28-GDR1-ubuntu-22.04`, the newest official tag for SQL Server 2022 on
2026-12-22. It is a development dependency (Developer edition, published on 127.0.0.1 only, not
part of the API image). Its findings are in Microsoft's image: the Go standard library compiled
into `launchpad`, `launchpadd` and `setnetbr` (only Microsoft can rebuild them) and Ubuntu 22.04
packages. Several have a fix upstream (glibc 2.35-0ubuntu3.19 for CVE-2026-136270; Go 1.27.5),
but taking it means building our own derivative of the SQL Server image, which this repo does not
do (official images only, pinned by digest). SQL Server 2025 on its newest Ubuntu 24.04 tag was
scanned as the other official option and is not cleaner (ADR 0009), so these stay as Microsoft's
residue, outside this repo's control:
- High (6 IDs): CVE-2026-136270, CVE-2026-97044, CVE-2026-97048, CVE-2026-97049, CVE-2026-97050, CVE-2026-97053
- Medium (110 IDs): CVE-2021-31879, CVE-2025-66382, CVE-2026-100290, CVE-2026-102010, CVE-2026-102473, CVE-2026-102474, CVE-2026-104029, CVE-2026-104031, CVE-2026-104032, CVE-2026-104033, CVE-2026-104035, CVE-2026-104036, CVE-2026-104037, CVE-2026-104039, CVE-2026-104041, CVE-2026-104042, CVE-2026-104043, CVE-2026-104045, CVE-2026-104048, CVE-2026-104357, CVE-2026-111951, CVE-2026-112060, CVE-2026-112061, CVE-2026-114583, CVE-2026-115557, CVE-2026-115819, CVE-2026-11940, CVE-2026-11972, CVE-2026-120666, CVE-2026-121481, CVE-2026-121757, CVE-2026-121758, CVE-2026-124024, CVE-2026-125700, CVE-2026-126765, CVE-2026-127039, CVE-2026-127099, CVE-2026-127101, CVE-2026-131917, CVE-2026-131918, CVE-2026-137067, CVE-2026-137068, CVE-2026-137069, CVE-2026-137072, CVE-2026-137073, CVE-2026-137074, CVE-2026-137075, CVE-2026-137082, CVE-2026-13732, CVE-2026-137326, CVE-2026-137717, CVE-2026-138338, CVE-2026-139841, CVE-2026-139842, CVE-2026-139843, CVE-2026-139844, CVE-2026-139845, CVE-2026-139881, CVE-2026-140063, CVE-2026-140124, CVE-2026-141595, CVE-2026-141596, CVE-2026-141999, CVE-2026-144713, CVE-2026-144714, CVE-2026-144716, CVE-2026-14474, CVE-2026-14476, CVE-2026-145112, CVE-2026-145576, CVE-2026-145577, CVE-2026-146566, CVE-2026-146837, CVE-2026-146838, CVE-2026-148636, CVE-2026-149757, CVE-2026-149758, CVE-2026-151128, CVE-2026-151129, CVE-2026-17591, CVE-2026-18477, CVE-2026-18508, CVE-2026-19445, CVE-2026-19553, CVE-2026-40558, CVE-2026-41080, CVE-2026-67693, CVE-2026-68742, CVE-2026-68744, CVE-2026-7210, CVE-2026-80048, CVE-2026-82049, CVE-2026-85231, CVE-2026-85977, CVE-2026-86469, CVE-2026-88252, CVE-2026-88647, CVE-2026-88648, CVE-2026-90462, CVE-2026-90463, CVE-2026-90994, CVE-2026-90995, CVE-2026-90996, CVE-2026-91094, CVE-2026-92821, CVE-2026-95184, CVE-2026-95210, CVE-2026-95619, CVE-2026-95690, CVE-2026-97047
- Low (16 IDs): CVE-2022-27943, CVE-2022-41409, CVE-2022-4899, CVE-2023-29383, CVE-2023-29935, CVE-2023-29942, CVE-2023-3326, CVE-2023-50495, CVE-2024-10524, CVE-2024-56433, CVE-2024-7883, CVE-2026-105712, CVE-2026-16599, CVE-2026-39824, CVE-2026-40228, CVE-2026-8926

### SQL Server residue after the package upgrade (adopted image, 2026-12-22)

The image actually used now is `aforo-l02-mssql:2022-cu28-gdr1-patched` (docker/mssql). Its
remaining findings, all without a fix we can apply: the Highs are the Go standard library compiled
into Microsoft's `launchpad`, `launchpadd` and `setnetbr`; the rest are Ubuntu 22.04 packages with
no fixed version in the archive yet, or in Microsoft's binaries. The longer list above is the
untouched official image, kept for the record.
- High (5 IDs): CVE-2026-97044, CVE-2026-97048, CVE-2026-97049, CVE-2026-97050, CVE-2026-97053
- Medium (43 IDs): CVE-2025-66382, CVE-2026-102473, CVE-2026-102474, CVE-2026-104357, CVE-2026-112060, CVE-2026-112061, CVE-2026-114583, CVE-2026-120666, CVE-2026-121481, CVE-2026-121757, CVE-2026-127039, CVE-2026-127099, CVE-2026-127101, CVE-2026-131917, CVE-2026-137067, CVE-2026-137068, CVE-2026-137069, CVE-2026-137072, CVE-2026-137073, CVE-2026-137074, CVE-2026-137075, CVE-2026-137082, CVE-2026-13732, CVE-2026-137326, CVE-2026-139844, CVE-2026-140063, CVE-2026-140124, CVE-2026-141999, CVE-2026-145112, CVE-2026-145576, CVE-2026-145577, CVE-2026-146837, CVE-2026-146838, CVE-2026-67693, CVE-2026-85231, CVE-2026-85977, CVE-2026-86469, CVE-2026-88647, CVE-2026-88648, CVE-2026-95184, CVE-2026-95210, CVE-2026-95690, CVE-2026-97047
- Low (11 IDs): CVE-2022-27943, CVE-2022-41409, CVE-2022-4899, CVE-2023-29935, CVE-2023-29942, CVE-2023-3326, CVE-2024-56433, CVE-2024-7883, CVE-2026-105712, CVE-2026-39824, CVE-2026-40228
