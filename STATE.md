# Aforo API C# ASP.NET Core — state

Last update: 2026-12-22 (wave 3: vulnerability sweep, 0 Critical/High in the API image; ADR 0006 accepted by delegation; readiness warm-up gate ADR 0008 kept)
Phase: F6 — Released 1.1.1 (contract 2.0.0); closed in code, remaining items under Falta (Miguel)

## Estado: CERRADO EN CÓDIGO (2026-12-16)

Código completo y verificado en local (make ci verde: 339 pruebas registradas, mutación, conformidad rápida 273/273, auditoría NuGet limpia, gitleaks limpio). Lo que sigue solo lo puede hacer Miguel.

## Falta (Miguel)

- [ ] CI en Linux — ejecutar `make setup && make ci` en una máquina Linux — no hay WSL Ubuntu en el PC principal y no se usa Actions
- [x] Escaneo Trivy de la imagen y del repositorio — hecho 2026-12-17: 0 High/Critical en imagen y repo (docs/docker-phase.md)
- [ ] Fase Docker — autorizada 2026-12-17; D1, D3, D4 y D7 hechos; D2 con conformidad completa 379/379 sobre SQL Server (tras el límite de WSL); D6 con arranque y estampida de 300 medidos; D5 blocked (reintentado 2026-12-21, ADR 0006: el modelo compilado se genera, pero el precompilador de consultas de EF Core 10 falla en las 75 consultas porque el contexto llega como parámetro; se mantiene ReadyToRun).
- [ ] Revisión independiente pendiente — la lanza la sesión padre; este repo no incluye `docs/review/independent-review-*.md` — la revisión debe venir de un revisor distinto
- [ ] Preparación de publicación: licencia (MIT o Apache-2.0), reescribir historial o publicar sin historial — ver odd/tasks/public-prep.md P4-P6 — la visibilidad y la licencia son decisión de Miguel (el repo ya es PUBLIC; no se cambió)
- [ ] Revisar los ADR 0001-0005 marcados revisable-por-miguel — ver odd/tasks/l02-aforo-api.md T12 — criterio de autor
- [ ] Decidir si abrir el issue de la spec sobre capacidad de lista de espera — ver odd/tasks/l02-aforo-api.md L5 — el issue sale con el nombre de Miguel

## Blocked
- D5 Native AOT in the Linux image (retried 2026-12-21, ADR 0006): EF Core 10 query precompilation fails on all 75 query sites (context passed as a parameter); ReadyToRun stays. Retry when EF supports it (docs/docker-phase.md). Accepted (decision delegated by Miguel, 2026-12-22): rewriting the data layer around an experimental EF feature does not pay off.

## Next step
- Retry D5 when an EF Core release precompiles queries on a context passed as a parameter (ADR 0006, Validation).

## Proposals (bigger improvements, not started)
- Native AOT without waiting for EF: a second, AOT-only data layer (ADO.NET or Dapper.AOT) for SQL Server. Several sessions and two data layers to keep in sync; only worth it if cold start matters in a deployment (today 2,934 ms to ready in the image, most of it migrating and seeding the fresh test database).
- E024 (closed, not reproducible): one API crash (exit 139, fail-fast inside SqlClient `BuildParamList`) in 18 cold starts at 1,750-2,500/s, none in the 16 runs with full dumps on. `restart: unless-stopped` added (ADR 0007); if it happens again, keep `DOTNET_DbgEnableMiniDump=1` on to catch a dump.
- Warm-up / readiness gate (wave 3, ADR 0008): done and kept (`/readyz` 503 until the SQL pool is opened to 32 and the five hot read routes ran 20 times each): cold p99 median 719 ms -> 99 ms at 1,000/s; at 1,750/s both variants were capacity-bound on the busy laptop (inconclusive). Next step if a deployment needs more: re-run the 1,750/s set on a quiet machine.
- Proposal (SQL Server image residue, docs/security-notes.md): 6 High IDs remain in the newest official SQL Server 2022 image (glibc CVE-2026-136270 in Ubuntu 22.04, Go stdlib in Microsoft's `launchpad`/`setnetbr`). The glibc one could be removed with a thin derivative (`FROM` the pinned image, `apt-get install --only-upgrade libc6`), at the cost of building and pinning our own database image; the Go ones only Microsoft can fix. The image is a development dependency bound to 127.0.0.1. Not done: it breaks the "official images only" rule; revisit when Microsoft publishes the next CU/GDR.

## Blocks
| Block | Content | Status | Verify |
|---|---|---|---|
| B1 | Full Aforo contract 2.0.0 in C# / ASP.NET Core, green on the conformance suite | done (379/379, v1.1.0) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | in-progress (D1-D4, D6, D7 done; D5 blocked) | `odd/tasks/docker-phase.md` |
