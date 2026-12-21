# ADR-0003: AOT, what worked and what did not: ship ReadyToRun

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews
- Amended by: ADR 0006 (2026-12-21): the compiled model is not enough; EF Core 10 query precompilation fails on all 75 query sites, so AOT stays blocked and ReadyToRun stays

## Context and problem statement

The sheet asks for an extra measurement: Native AOT, knowing that EF Core's AOT support is
limited ("to verify in EF Core 10"), using precompiled queries if available and summarizing the
warnings (u710); if AOT is not viable, measure ReadyToRun plus trimming. The comparison metric is
"size and startup, JIT vs ReadyToRun/AOT".

## Decision drivers

- A variant only counts if it passes a real request (login), not just `/readyz`.
- Warnings are counted, never silenced into a "green" build.
- No change to the application's behaviour to please the trimmer.

## Considered options

1. JIT, framework-dependent (the default publish, portable: native assets for every runtime).
2. JIT, framework-dependent for one runtime (`-r win-x64`): the like-for-like baseline.
3. ReadyToRun, framework-dependent (`-r win-x64 -p:PublishReadyToRun=true`).
4. ReadyToRun + trimming, self-contained (`-p:PublishTrimmed=true`).
5. Native AOT (`-p:PublishAot=true`).

## Measurements

`python scripts/measure_startup.py` (Windows 11, x64, this laptop; five starts each; "ready" is
the time from process start to the first `200` on `/readyz` in test mode, which includes applying
the migration to a fresh SQLite file, loading the seed and one argon2id hash; working set after a
50-request warm-up). Raw data: [`docs/measurements/startup.json`](../measurements/startup.json).

| Variant | Publish | Trim/AOT warnings | Size without symbols | Ready (median) | Working set | Login |
|---|---|---|---|---|---|---|
| JIT, portable | ok | 0 | 120.4 MB (native assets for every runtime) | 2,159 ms | 144 MB | 200 |
| JIT, win-x64 | ok | 0 | **24.3 MB** | 2,143 ms | 147 MB | 200 |
| ReadyToRun, win-x64 | ok | 0 | 43.6 MB | **1,614 ms** | 124 MB | 200 |
| ReadyToRun + trimmed | ok (warnings allowed) | 24 (IL2026, IL2104) | 78.5 MB | crashes at start | - | - |
| Native AOT | ok (warnings allowed, MSVC linker via vswhere) | 51 (IL2026, IL3050, IL3002, IL3053, IL2104) | 48.7 MB | crashes at start | - | - |

Why the last two crash: EF Core builds its model by reflection at run time. Native AOT stops with
"Model building is not supported when publishing with NativeAOT. Use a compiled model."; the
trimmed build first lost the value converters' constructors (now kept with `DynamicDependency`)
and then a change-tracking comparer EF creates by reflection. Making either work needs
`dotnet ef dbcontext optimize` (compiled model) plus precompiled queries, still experimental in
EF Core 10, and replacing the reflection-based `JsonNode` serialization the warnings point at
(IL2026/IL3050 in `System.Text.Json.Nodes`).

## Decision

Use **ReadyToRun** for deployment (the `Dockerfile` publishes it): against the like-for-like JIT
build for the same runtime it is 25 % faster to ready (2,143 to 1,614 ms) and uses 15 % less
memory, at 1.8 times the size (24.3 to 43.6 MB, the precompiled code), with zero warnings and no
behaviour change. Most of the portable build's 120 MB is native assets for other runtimes, which
any RID-specific publish removes. CI tests the default JIT build, since behaviour is identical.
Native AOT is a docker-phase experiment (D5) in the Linux image.

## Consequences

- Good: an honest table: two variants that work, two that build and do not run, and the reason.
- Bad: no AOT number for startup; the sheet's "JIT vs AOT" comparison stays open until D5.
- "Ready" includes applying the migration to a fresh SQLite file, loading the seed and one argon2id
  hash (the same work in every variant), so the gap is the code-loading part of startup.

## Validation

Rerun `python scripts/measure_startup.py` after any EF Core or SDK upgrade; D5 retries AOT with a
compiled model.
