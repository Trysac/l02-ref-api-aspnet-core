# ADR-0003: AOT, what worked and what did not: ship ReadyToRun

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews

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

1. JIT, framework-dependent (the default publish).
2. ReadyToRun, framework-dependent (`-r win-x64 -p:PublishReadyToRun=true`).
3. ReadyToRun + trimming, self-contained (`-p:PublishTrimmed=true`).
4. Native AOT (`-p:PublishAot=true`).

## Measurements

`python scripts/measure_startup.py` (Windows 11, x64, this laptop; five starts each; "ready" is
the time from process start to the first `200` on `/readyz` in test mode, which includes applying
the migration to a fresh SQLite file, loading the seed and one argon2id hash; working set after a
50-request warm-up). Raw data: [`docs/measurements/startup.json`](../measurements/startup.json).

| Variant | Publish | Trim/AOT warnings | Size without symbols | Ready (median) | Working set | Login |
|---|---|---|---|---|---|---|
| JIT | ok | 0 | 120.4 MB (all runtime identifiers' native assets) | 2,626 ms | 144 MB | 200 |
| ReadyToRun | ok | 0 | 43.6 MB | **1,606 ms** | 125 MB | 200 |
| ReadyToRun + trimmed | ok (warnings allowed) | 24 (IL2026, IL2104) | 78.5 MB | crashes at start | - | - |
| Native AOT | ok (warnings allowed, MSVC linker via vswhere) | 51 (IL2026, IL3050, IL3002, IL3053, IL2104) | 48.6 MB | crashes at start | - | - |

Why the last two crash: EF Core builds its model by reflection at run time. Native AOT stops with
"Model building is not supported when publishing with NativeAOT. Use a compiled model."; the
trimmed build first lost the value converters' constructors (now kept with `DynamicDependency`)
and then a change-tracking comparer EF creates by reflection. Making either work needs
`dotnet ef dbcontext optimize` (compiled model) plus precompiled queries, still experimental in
EF Core 10, and replacing the reflection-based `JsonNode` serialization the warnings point at
(IL2026/IL3050 in `System.Text.Json.Nodes`).

## Decision

Ship **ReadyToRun** as the optimised build: 39 % faster to ready, 64 % smaller and 13 % less
memory than JIT, with zero warnings and no behaviour change. Keep JIT as the default `dotnet
publish` (simplest) and document both. Native AOT is a docker-phase experiment (D5) in the Linux
image, where the chiseled base makes its size advantage matter.

## Consequences

- Good: an honest table: two variants that work, two that build and do not run, and the reason.
- Bad: no AOT number for startup; the sheet's "JIT vs AOT" comparison stays open until D5.
- The JIT size is inflated by native assets for every runtime identifier (SQLite and the SQL
  Server client); a RID-specific publish removes them, which is most of ReadyToRun's size win.

## Validation

Rerun `python scripts/measure_startup.py` after any EF Core or SDK upgrade; D5 retries AOT with a
compiled model.
