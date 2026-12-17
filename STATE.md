# Aforo API C# ASP.NET Core — state

Last update: 2026-12-17 (docker phase: D1, D3, D4, D7 done; D2 fast 273/273 on SQL Server; D5 blocked; D6 partial; see docs/docker-phase.md)
Phase: F6 — Released 1.1.1 (contract 2.0.0); closed in code, remaining items under Falta (Miguel)

## Estado: CERRADO EN CÓDIGO (2026-12-16)

Código completo y verificado en local (make ci verde: 339 pruebas registradas, mutación, conformidad rápida 273/273, auditoría NuGet limpia, gitleaks limpio). Lo que sigue solo lo puede hacer Miguel.

## Falta (Miguel)

- [ ] CI en Linux — ejecutar `make setup && make ci` en una máquina Linux — no hay WSL Ubuntu en el PC principal y no se usa Actions
- [x] Escaneo Trivy de la imagen y del repositorio — hecho 2026-12-17: 0 High/Critical en imagen y repo (docs/docker-phase.md)
- [ ] Fase Docker — autorizada 2026-12-17; D1, D3, D4 y D7 hechos; D2 con conformidad rápida 273/273 sobre SQL Server; D6 parcial; D5 blocked (EF Core necesita modelo compilado: invertir en modelo compilado + consultas precompiladas + reescritura de JsonNode es decisión de alcance). La conformidad completa y el bench de 300 clientes esperan un límite de memoria para WSL (`.wslconfig`): el portátil se reinició durante esa capa (E020) — decisión de Miguel
- [ ] Revisión independiente pendiente — la lanza la sesión padre; este repo no incluye `docs/review/independent-review-*.md` — la revisión debe venir de un revisor distinto
- [ ] Preparación de publicación: licencia (MIT o Apache-2.0), reescribir historial o publicar sin historial — ver odd/tasks/public-prep.md P4-P6 — la visibilidad y la licencia son decisión de Miguel (el repo ya es PUBLIC; no se cambió)
- [ ] Revisar los ADR 0001-0005 marcados revisable-por-miguel — ver odd/tasks/l02-aforo-api.md T12 — criterio de autor
- [ ] Decidir si abrir el issue de la spec sobre capacidad de lista de espera — ver odd/tasks/l02-aforo-api.md L5 — el issue sale con el nombre de Miguel

## Blocked
- D5 Native AOT in the Linux image: crashes at start without an EF Core compiled model (docs/docker-phase.md, odd/tasks/docker-phase.md)

## Next step
- Next on the R1 line: L08 (Ruby on Rails). Docker phase D1-D7 when authorized.

## Blocks
| Block | Content | Status | Verify |
|---|---|---|---|
| B1 | Full Aforo contract 2.0.0 in C# / ASP.NET Core, green on the conformance suite | done (379/379, v1.1.0) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | in-progress (D1, D3, D4, D7 done; D2 fast; D5 blocked; D6 partial) | `odd/tasks/docker-phase.md` |
