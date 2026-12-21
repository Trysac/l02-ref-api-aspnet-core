# Aforo API · C# / ASP.NET Core (l02-ref-api-aspnet-core)

The Aforo booking API (contract r1-aforo-spec v2.0.0, pinned in `.aforo-spec`) in C# on .NET 10.
Optimistic concurrency with bounded retries and the sheet's conditional fallback (ADR 0001). This
file is context for coding agents, not a security boundary.

Tracking: follow seguimiento-v2 (private tracking standard).
Keep mirador.yaml, STATE.md and odd/tasks/*.md in that exact shape; update them in the same
commit that changes the state. Anything that needs Miguel is `needs-miguel`, never a note
inside `done`. No secrets or client data in these files.

## Hard rules

- The contract wins: never edit `.aforo-spec`; ambiguities become issues on Trysac/r1-aforo-spec.
  Where the spec is open, follow its reference oracle. `src/Aforo.Api/Contract/` holds copies of
  the contract files (a test fails if they drift; `make spec-sync` refreshes them).
- The error precedence of spec §3.1 lives in `HttpPipeline.Run` and in each use case; keep it.
- Local-lite is SQLite with one write gate and needs no Docker; the SQL Server 2022 stack, image and
  scans (docker phase, `odd/tasks/docker-phase.md`, `docs/docker-phase.md`) run under compose.
- Toolchain: .NET SDK 10.0.403 or a later patch (`global.json`, `rollForward: latestPatch`); local tools in
  `dotnet-tools.json` (dotnet-ef, Stryker). Never install anything globally.
- Validation is local: `python scripts/run_ci.py ci` (the pre-push hook runs it); `e2e` before a
  release. Coverage ≥ 85 % lines, Stryker ≥ 70 %, `dotnet format` clean, 0 policy gaps.
- Model changes need a migration: `dotnet tool run dotnet-ef migrations add <Name> --project
  src/Aforo.Infrastructure --startup-project src/Aforo.Infrastructure`.
- Shell heredocs mangle C# escapes (`\n`, `\\`): write such files with the editor.
- Commits: repo-local identity (Miguel, GitHub noreply address); no co-author trailers.
- Every session, error and validation goes to `devlog/` (schema `devlog.v1`).
- Ports: 20280 test mode, 20281 non-test probe, 20290-20296 measurements (block 20200-20299).
