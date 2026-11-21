# Aforo API C# ASP.NET Core — state

Last update: 2026-11-21 (conformance 344/344; reviews running; repo private)
Phase: F5 — Reviews and release 1.0.0; publication and Docker phase wait on Miguel

## Waiting on Miguel
- Review ADRs 0001-0005 tagged revisable-por-miguel (since 2026-11-21; ref odd/tasks/l02-aforo-api.md T12)
- Decide when to make the repository public (since 2026-11-21; ref odd/tasks/l02-aforo-api.md T13)
- Authorize Docker for SQL Server 2022, the image, Trivy, ZAP, AOT in Linux and the SQL Server bench (since 2026-11-21; ref odd/tasks/docker-phase.md D1-D7)

## Blocked
none

## Next step
- Resolve the independent reviews, rerun the full profile, release 1.0.0 (T11).

## Blocks
| Block | Content | Status | Verify |
|---|---|---|---|
| B1 | Full Aforo contract 1.0.0 in C# / ASP.NET Core, green on the conformance suite | in-progress (344/344, release pending) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | needs-miguel | `odd/tasks/docker-phase.md` |
