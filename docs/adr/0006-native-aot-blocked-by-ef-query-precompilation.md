# ADR-0006: Native AOT stays blocked: EF Core 10 cannot precompile this repo's queries; keep ReadyToRun

- Status: Accepted (decision delegated by Miguel, 2026-12-22)
- Date: 2026-12-21
- Deciders: principal engineer (agent); Miguel reviews
- Amends: ADR 0003 (its "D5 retries AOT with a compiled model" validation step is now done)

## Context and problem statement

Backlog item 7 (green light from Miguel on 2026-12-21, "only if it really adds value"): make the
Linux image Native AOT with an EF Core compiled model, fix or justify the trim/AOT warnings, then
measure it against the ReadyToRun image (size, time to the first `/readyz` 200, RSS, throughput,
full conformance on SQL Server and SQLite). Docker phase D5 had stopped at
`Model building is not supported when publishing with NativeAOT. Use a compiled model.`

## What was found (EF Core 10.0.15, SDK 10.0.405 in the pinned Linux SDK image)

1. EF Core refuses two more things under NativeAOT, by its own messages (read from the
   `Microsoft.EntityFrameworkCore` 10.0.15 assembly): a query that was not precompiled
   ("Query wasn't precompiled and dynamic code isn't supported with NativeAOT") and the runtime
   migrator ("Migrations operations require building the design-time model which is not supported
   with NativeAOT. Use a migration bundle ..."). A compiled model alone is therefore not enough:
   every query must be precompiled, and `Migrate`/`EnsureDeleted` must be replaced.
2. The compiled model itself generates fine for both contexts (`dotnet ef dbcontext optimize`).
3. Query precompilation (`--precompile-queries --nativeaot`) fails on **every one of the 75 query
   sites** of the API:

   | Context | Sites | "Dynamic LINQ queries are not supported" | unknown identifier | `UnreachableException` (parameter symbol) | query syntax | other |
   |---|---|---|---|---|---|---|
   | `AforoDb` (SQLite) | 75 | 52 | 8 | 11 | 4 | 0 |
   | `SqlServerAforoDb` | 76 | 52 | 19 | 0 | 4 | 1 (NRE) |

   On Windows the step does not even start (Roslyn's MSBuild build host times out on its named
   pipe, twice), so it was run in the pinned Linux SDK container.
4. A minimal probe project (one context, one entity, SQLite) isolates the cause. Precompiled:
   a query whose context is a **local** created in the same method. Refused: the same query
   when the context is a **method parameter**, even with a constant predicate ("Dynamic LINQ");
   a predicate capturing a **method parameter** (`UnreachableException: IdentifierName of type
   ParameterSymbol`); a captured deconstructed local (NRE); query comprehension syntax.
5. This repo's design passes the context in on purpose: every write runs as
   `Store.WriteAsync(db => ...)`, a closure that SQL Server may run again from the start on
   3960/1205/2601/2627 (ADR 0004, E021, E022), and shared checks (`Member`, `VisibleEvent`,
   `VisibleBooking`, ...) take `AforoDb db`. On SQL Server the static type of `db` is the base
   `AforoDb`, so the SQL Server precompiler does not even recognise the root (19 "unknown
   identifier 'db'"); one interceptor per call site also means one provider per binary.

## Considered options

1. Rewrite the data access for the precompiler: every query in a method that creates its own
   context, no captured parameters, method syntax only, SQL Server as the only provider in the AOT
   build. This breaks the retried-closure transaction design (the transaction owns the context)
   and duplicates or drops the SQLite path; it bets the API's correctness core on a feature EF
   itself labels experimental. Several sessions, and the result could still hit the NRE/
   UnreachableException class of precompiler bugs.
2. Replace EF Core with hand-written ADO.NET/Dapper-AOT in the AOT build: a second data layer.
3. Keep ReadyToRun (ADR 0003) and record the evidence; retry when EF Core supports
   parameter-passed contexts in precompiled queries.

## Decision

Option 3. Native AOT is **blocked** with evidence, not for lack of a compiled model but because
EF Core 10's query precompiler cannot handle a context passed as a parameter, which is how every
transaction in this API is written. The image keeps ReadyToRun (2,934 ms to ready vs 3,906 ms JIT,
456.4 MB, docs/docker-phase.md D6). The experiment's code (EF Design reference in the API project,
design-time factories, generated model) was reverted: nothing that does not pay off is kept.

No AOT figure was measured (no AOT image could serve a query), so there is no size, startup, RSS,
throughput or conformance number for AOT; the ReadyToRun figures stay the reference.

## Consequences

- Good: the D5 blocker is now precise and reproducible (`dotnet ef dbcontext optimize
  --precompile-queries --nativeaot` in the SDK image), with the exact EF limitation.
- Good: the JSON part is known to be small: the AOT analyzers flag 21 own-code sites (typed
  `JsonSerializer` calls, `JsonArray.Add<T>`, the seed loader) that a `JsonSerializerContext`
  would fix in about an hour; it was not done because it buys nothing while EF blocks AOT.
- Bad: the sheet's "JIT vs AOT" startup comparison stays open.

## Validation

Retry when an EF Core release notes precompiled-query support for contexts passed as parameters
(or EF Core 11 on an LTS runtime): run the optimize step above; if it reports 0 errors, build the
AOT target and measure it against ReadyToRun with `scripts/measure_image_startup.py`.

## Acceptance (2026-12-22, wave 3)

Accepted (decision delegated by Miguel, 2026-12-22). Technical reason: EF Core 10 cannot
precompile a query whose context arrives as a parameter (the probe in "What was found", point 4),
and every transaction here receives its context on purpose so SQL Server can rerun it whole
(ADR 0004, E021, E022). Rewriting the data layer around query precompilation, which EF Core 10
itself labels experimental, would put the API's correctness core on an unstable feature for a
start-up gain that ReadyToRun already partly delivers (2,934 ms vs 3,906 ms JIT). The
"Validation" trigger above stays the only reason to reopen it; `dotnet list package --outdated`
on 2026-12-22 already offers EF Core 11.0.1, which needs .NET 11 (STS), so it is not taken here.
