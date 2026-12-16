# Security notes (closure 2026-12-16)

Scans run on the closure checkout (fresh clone of `main`), from the main PC.

| Tool | Scope | Result |
|---|---|---|
| gitleaks 8.30.1 | full git history (`gitleaks git`) | no leaks found |
| semgrep 1.180.0 `p/default` | whole tree | 11 findings: 1 fixed, 10 accepted below |
| NuGet audit (`dotnet restore`, `NuGetAuditMode=all`) and `dotnet list package --vulnerable --include-transitive` | all 5 projects, direct and transitive | 1 advisory found, fixed; clean after the fix |
| osv-scanner 2.6.0 | not usable: central package management without a lockfile, it found 0 packages | replaced by the two NuGet checks above |
| Trivy (image, config) | not run | needs Docker and the Linux image; listed under Falta (Miguel) |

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

- Container image scan, ZAP, SQL Server runs and Linux CI: see `STATE.md`, "Falta (Miguel)".
