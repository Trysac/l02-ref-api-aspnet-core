# ADR-0005: Toolchain, test stack and operations defaults

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews

## Context and problem statement

The sheet fixes ".NET 10 LTS · ASP.NET Core Minimal APIs · EF Core 10 · SQL Server 2022 · xUnit
v3" plus coverlet ≥ 85 %, Stryker.NET ≥ 70 %, `dotnet format`, `dotnet list package --vulnerable`
and Trivy. Several of these changed shape on .NET 10, and the protocol requires per-user
toolchains, no global installs and a local CI that every push runs.

## Decision

- **SDK**: .NET 10.0.403 (LTS) or a later patch, pinned in `global.json` with `rollForward: latestPatch` (lowered from 10.0.404 on 2026-11-21: the per-user 10.0.404 was gone and roll-forward never goes down a patch)
  (`rollForward: latestPatch`). `scripts/tools.py` finds it and sets `DOTNET_ROOT`.
- **EF Core 10.0.15**, not 11: EF Core 11 targets .NET 11 (not LTS).
- **Tests**: xUnit v3 4.0.3 on Microsoft.Testing.Platform. On the .NET 10 SDK `dotnet test` no
  longer runs VSTest for MTP projects, so `global.json` opts into the MTP runner, and coverage
  uses **coverlet.MTP** (the VSTest `coverlet.collector` does not run there). `scripts/dotnet_test.py`
  runs both projects, merges the two Cobertura files line by line and gates at 85 %.
- **Mutation**: Stryker.NET 5.1.0 as a repo-local tool (`dotnet-tools.json`) with its `mtp` test
  runner, on `Aforo.Domain` with the unit tests, break threshold 70 %. Its project analysis has to
  be pointed at the SDK's own `MSBuild.dll`; otherwise it picks Visual Studio's .NET Framework
  MSBuild, which cannot resolve a per-user SDK.
- **Formatting and analyzers**: `.editorconfig`, `AnalysisLevel latest-recommended`,
  `TreatWarningsAsErrors`, `dotnet format --verify-no-changes` in `ci`. Generated migrations are
  marked `generated_code`.
- **Packages**: central package management, `NuGetAudit`, and `ci` fails on any hit of
  `dotnet list package --vulnerable --include-transitive` (JSON output, locale independent).
  Trivy scans the image: docker phase.
- **Passwords**: Konscious.Security.Cryptography.Argon2 1.3.1 (argon2id, m = 19 MiB, t = 2, p = 1,
  at most 4 hashes at once).
- **Rate limits**: in-memory fixed windows (ADR 0002). Shared limits across replicas need a store
  (docker phase).
- **Output cache**: not used. Tag invalidation on booking would keep it fresh, so freshness is not
  the reason: availability is already cheap (one row by primary key, ETag-able), local-lite has
  one replica and no read traffic worth caching, and the invalidation would have to run inside the
  booking's write transaction on the hottest path. Revisit with replicas and the bench (D6).
- **Observability**: OpenTelemetry 1.21 metrics with the Prometheus exporter at `/metrics`
  (public, like the contract's health endpoints); tracing to OTLP only when
  `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Custom meters: requests, latency, booking outcomes,
  `aforo_booking_conflict_retries`, `aforo_booking_fallbacks`, webhook attempts, outbox depth.
- **Server**: Kestrel, server GC, no `Server` header, 15 s shutdown drain. Webhook attempts use a
  new `HttpClient` each: a shared pool reused close-delimited HTTP/1.0 connections under
  concurrency and lost about 40 % of attempts to the one-minute back-off (repro in the devlog),
  and a fresh connection also re-runs the SSRF connect guard every time.
- **Ports**: 20280 (test mode), 20281 (non-test probe), 20290 to 20296 (measurements); block
  20200 to 20299.

## Consequences

- Good: `python scripts/run_ci.py ci` reproduces every gate in about 4 minutes on this laptop
  and the pre-push hook runs it.
- Bad: three tool quirks (MTP opt-in, coverlet.MTP, Stryker's MSBuild path) are encoded in
  scripts; a reader who runs the tools by hand has to know them (documented in the README).

## Validation

`devlog/ci.jsonl` records every run; revisit on the next SDK feature band.
