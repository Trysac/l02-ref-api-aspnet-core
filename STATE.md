# Aforo API C# ASP.NET Core — state

Last update: 2026-11-21 (v1.1.0 released on contract 2.0.0: uniform invitations, RN-15; full conformance 379/379 on 1274da4; repo private)
Phase: F6 — Released 1.1.0 (contract 2.0.0); publication and Docker phase wait on Miguel

## Waiting on Miguel
- Public preparation: choose licence (MIT kept or Apache-2.0), choose history rewrite or publish without history, then decision 4 to make the repo public (since 2026-12-01; ref odd/tasks/public-prep.md P4-P6)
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
| B1 | Full Aforo contract 2.0.0 in C# / ASP.NET Core, green on the conformance suite | done (379/379, v1.1.0) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | needs-miguel | `odd/tasks/docker-phase.md` |
