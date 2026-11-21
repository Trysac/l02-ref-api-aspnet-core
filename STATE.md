# Aforo API C# ASP.NET Core — state

Last update: 2026-11-21 (v1.0.2: SDK pin 10.0.403 with latestPatch; v1.0.1 released on contract 1.1.0; full conformance 350/350 on f5768ad; repo private)
Phase: F6 — Released 1.0.1 (contract 1.1.0); publication and Docker phase wait on Miguel

## Waiting on Miguel
- Review ADRs 0001-0005 tagged revisable-por-miguel (since 2026-11-21; ref odd/tasks/l02-aforo-api.md T12)
- Decide when to make the repository public (since 2026-11-21; ref odd/tasks/l02-aforo-api.md T13)
- Authorize Docker for SQL Server 2022, the image, Trivy, ZAP, AOT in Linux and the SQL Server bench (since 2026-11-21; ref odd/tasks/docker-phase.md D1-D7)
- Decide whether to open the spec issue on waitlist capacity after edits (since 2026-11-21; ref odd/tasks/l02-aforo-api.md L5)

## Blocked
none

## Next step
- Next on the R1 line: L08 (Ruby on Rails). Docker phase D1-D7 when authorized.

## Blocks
| Block | Content | Status | Verify |
|---|---|---|---|
| B1 | Full Aforo contract 1.1.0 in C# / ASP.NET Core, green on the conformance suite | done (350/350, v1.0.1) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | needs-miguel | `odd/tasks/docker-phase.md` |
