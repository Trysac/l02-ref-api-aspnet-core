# L02 Aforo API in C# / ASP.NET Core

Objective: Implement the full Aforo contract (1.0.0, then 1.1.0, then 2.0.0) on .NET 10 with optimistic concurrency and measured retries, green on the shared conformance suite.
Branch: `main`
Delivery: direct merge to main after local `make ci` (protocol §2.1, no pull requests)
Runner: `python scripts/run_ci.py ci`

## Specs
Sources: `00a/01-planificacion/27b-portafolio-fichas/L02-ref-api-aspnet-core.md` (piece), `R1-comun.md` (family), contract `r1-aforo-spec` tag `v1.0.0` (`contract/openapi.yaml`, `docs/spec.md`), reference oracle `src/aforo_oracle`. Quoted verbatim where marked.
- S1 Repo per protocol §2 and wave 2 §2.3: `l02-ref-api-aspnet-core`, MIT, private until §9 (kept private by Miguel's instruction); ports `20200–20299`.
- S2 Stack (verbatim): ".NET 10 LTS · ASP.NET Core Minimal APIs · EF Core 10 · SQL Server 2022 (contenedor Developer) · xUnit v3" (ADR 0005).
- S3 Concurrency (verbatim): "cada evento tiene `rowversion`; la reserva lee, valida, incrementa `SeatsTaken` y guarda; si otro escribió antes, EF Core lanza `DbUpdateConcurrencyException` y se reintenta hasta 5 veces con jitter" (ADR 0001); risk and fallback in sheet §13.
- S4 Outbox as `BackgroundService` with `UPDLOCK, READPAST`; OpenTelemetry with OTLP; `/metrics` with `OpenTelemetry.Exporter.Prometheus.AspNetCore`; output cache for availability (ADR 0002, 0004, 0005).
- S5 API surface: Minimal APIs, `TypedResults`, FluentValidation, `IProblemDetailsService`, idempotency `IEndpointFilter`, `.resx` localization (deviations in ADR 0002).
- S6 Data: SQL Server 2022, migrations at start and as a bundle, `rowversion`, filtered unique index `IX_Bookings_Event_User_Active`, `datetimeoffset(3)` (ADR 0004).
- S7 Tests (verbatim): "xUnit v3 + `WebApplicationFactory`; Testcontainers.MsSql; prueba de carrera propia con `Parallel.ForEachAsync` (300 tareas); Stryker.NET (umbral 70 %); `coverlet` ≥ 85 %; `dotnet format --verify-no-changes`".
- S8 Security: ES256 with strict validation, argon2id with Konscious, per-tenant 404, "u709 genera el informe de endpoints sin política y falla CI si aparece uno", `dotnet list package --vulnerable` and Trivy.
- S9 Measurements: AOT/ReadyToRun (u710 warnings), retries and p99 in the race, JIT vs ReadyToRun/AOT size and startup, memory with SQL Server (ADR 0003).
- S10 Docs: ADR-0001 "Optimista con rowversion y reintento", ADR-0002 "Minimal APIs frente a controladores", ADR-0003 "AOT: qué se pudo y qué no"; README EN/ES; `aforo.impl.yaml`.
- S11 Protocol obligations: devlog v1, seguimiento-v2, `portfolio.yaml`, local gates, §9.
- S12 Contract 1.1.0 (r1-aforo-spec `v1.1.0`, `docs/spec.md` RN-09, RN-12, RN-13, RN-14, §3.8): "A `PATCH` (event, venue or member) that changes no field is a no-op: after the same checks it answers `200` with the current representation, keeps `version` and the ETag, writes no audit entry and emits no webhook." and "`DTSTART` and `DTEND` in UTC, `YYYYMMDDTHHMMSSZ`, with no `TZID` and no `VTIMEZONE`".
- S13 Contract 2.0.0 (r1-aforo-spec `v2.0.0`, `docs/spec.md` RN-15, RN-12, §3.1, §3.5, §3.9; `docs/migration-2.0.md`), RN-15.1 verbatim: "`addMember` (`POST /api/v1/orgs/{orgId}/members`, body `{email, role}`, `owner` only) MUST always answer `202 Accepted` with an `Invitation`, whether or not the email has an account and whether or not it is already a member"; plus the `invite` limit "20 per 600 s", the owner list/revoke and the invitee list/accept operations, and the 2.0.0 erratum to RN-13 (any owner may revoke any calendar token of the organization).

## Tasks
| ID | Task | Specs | Route | Status | Commit |
|---|---|---|---|---|---|
| T1 | Bootstrap repo, tracking, devlog, pinned spec, suite installed | S1, S11 | inline | done | 27a09da |
| T2 | Solution, EF Core model on SQLite, store with one write gate, seed loader | S2, S6 | inline | done | 27a09da |
| T3 | Auth (ES256, argon2id, refresh rotation), rate limits, precedence pipeline | S5, S8 | inline | done | 27a09da |
| T4 | Orgs, members, venues, events with ETag and roles | S5 | inline | done | 27a09da |
| T5 | Optimistic bookings with retries and the conditional fallback, idempotency, waitlist, promotion | S3 | inline | done | 27a09da |
| T6 | Outbox dispatcher, webhooks, audit, CSV, iCal, metrics, OTel | S4 | inline | done | 27a09da |
| T7 | Conformance green (fast and full) | S7 | inline | done (fast 246/246, full 344/344) | 27a09da |
| T8 | Unit and integration tests, own 300-task race, coverage, Stryker, format, policy report, vulnerable packages, CI runner | S7, S8 | inline | done (97.0 % lines, 84.5 % mutation, 0 policy gaps) | 1fca3d4, c89ceb3 |
| T9 | EF Core migrations at start, bundle and drift check | S6 | inline | done | 183e4ec |
| T10 | Measurements: stampede (retries, fallbacks, p99) and JIT/ReadyToRun/trimmed/AOT | S9 | inline | done (ADR 0001, ADR 0003) | 439609a, c89ceb3 |
| T11 | README EN/ES, ADRs, manifests, reviews, release | S10, S11 | inline | done (reviews resolved, full 344/344 on c89ceb3, tag v1.0.0) | 439609a, c89ceb3 |
| T12 | Review ADRs tagged revisable-por-miguel (0001-0005) | S10 | user | needs-miguel (accept or change each ADR) | |
| T13 | Make the repository public when decided | S1 | user | needs-miguel (kept private by Miguel's instruction) | |
| T14 | Follow contract 1.1.0: no-op PATCH (#7), iCal in UTC (#15); confirm #16-#18 with the suite | S12 | inline | done (RED then GREEN in the own suite, full 350/350 on f5768ad, tag v1.0.1) | f5768ad |
| T15 | Follow contract 2.0.0: uniform invitations (RN-15), `invite` limit, owner and invitee invitation operations, `Invitations` migration | S13 | inline | done (RED 6 failing integration tests, then GREEN; full 379/379 on 1274da4, tag v1.1.0) | 1274da4 |

## Log
- L1 (2026-11-21) Request (Miguel, AskUserQuestion), verbatim: "Yes, L51 → L04 → L02 → L08".
- L2 (2026-11-21) Toolchains approved by Miguel: Go, .NET, Ruby per project ("Yes, all three"); then sqlc, uv + Python 3.13 and the spec's npm packages ("Yes, all of them").
- L3 (2026-11-21) Git identity decided by Miguel (AskUserQuestion), verbatim: "Keep the noreply" (repo-local `Miguel <id+Trysac@users.noreply.github.com>`).
- L5 (2026-11-21) Open spec question for Miguel (review A10): RN-04 does not say what happens to `waitlistTaken` when an edit lowers capacity or disables the waitlist; L02 follows the oracle (only `capacity-below-taken`). Proposed issue on r1-aforo-spec, not opened by the agent.
- L4 (2026-11-21) Sheet §13 risk confirmed by measurement: under a 300-client stampede on one event the optimistic path exhausts its retries for 294 of 300 bookings and the conditional fallback decides them; documented in ADR 0001 as a result.
- L6 (2026-11-21) Spec 1.1.0 brief from the portfolio manager: #7 and #15 change in L02, #16-#18 expected compliant. RED observed (golden iCal, calendar assertions, new `Noop_patch_keeps_version_etag_audit_and_webhooks`), then GREEN; full conformance 350/350 (acceptance 59, security 135, webhooks 6, race 5, contract 47, newman 98) on f5768ad.
- L7 (2026-11-21) The per-user SDK 10.0.404 in `~/.toolchains` was gone and the machine has only 10.0.403; validation ran with a local, uncommitted `global.json` pointing at 10.0.403 (rollForward cannot go down a patch), which was restored before the push. Committed identity kept as the noreply address per L3, although the brief named another address.
- L8 (2026-11-21) Decision relayed by the portfolio manager: change the pin, install nothing. `global.json` now says 10.0.403 with `rollForward: latestPatch`; released as v1.0.2.
- L9 (2026-11-21) Spec 2.0.0 brief from the portfolio manager (issue #3, RN-15). RED: new `Spec20Tests` (5 tests) and the rewritten member flow failed (6 failures); GREEN after `InvitationEndpoints`, the `invite` limiter and the `Invitations` migration. Found while implementing: the rate limiter's sweep dropped every window older than 60 s, which would have reset a 600 s `invite` window early; each window now keeps its length. Calendar token revoke was already org-scoped (#16 erratum). Gate `run_ci.py ci` green (97.4 % lines, mutation 97.7 %, 0 policy gaps of 52 routes, fast 273/273); full profile 379/379 (acceptance 63, security 148 incl. SEC-ENUM-01, webhooks 6, race 5, contract 51, newman 106) on 1274da4.
