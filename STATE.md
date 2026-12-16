# Aforo API C# ASP.NET Core — state

Last update: 2026-12-16 (closure v1.1.1; full conformance 379/379 on 1274da4; make ci green on the closure checkout; repo is PUBLIC)
Phase: F6 — Released 1.1.1 (contract 2.0.0); closed in code, remaining items under Falta (Miguel)

## Estado: CERRADO EN CÓDIGO (2026-12-16)

Código completo y verificado en local (make ci verde: 339 pruebas registradas, mutación, conformidad rápida 273/273, auditoría NuGet limpia, gitleaks limpio). Lo que sigue solo lo puede hacer Miguel.

## Falta (Miguel)

- [ ] CI en Linux — ejecutar `make setup && make ci` en una máquina Linux — no hay WSL Ubuntu en el PC principal y no se usa Actions
- [ ] Escaneo Trivy de la imagen y del repositorio — `docker build -t aforo-l02 . && docker run --rm -v /var/run/docker.sock:/var/run/docker.sock aquasec/trivy:latest image aforo-l02` — requiere Docker y su autorización
- [ ] Fase Docker: SQL Server 2022, imagen, ZAP, AOT en Linux y bench con SQL Server — ver odd/tasks/docker-phase.md D1-D7 — autorización de ejecución de contenedores de larga duración
- [ ] Revisión independiente pendiente — la lanza la sesión padre; este repo no incluye `docs/review/independent-review-*.md` — la revisión debe venir de un revisor distinto
- [ ] Preparación de publicación: licencia (MIT o Apache-2.0), reescribir historial o publicar sin historial — ver odd/tasks/public-prep.md P4-P6 — la visibilidad y la licencia son decisión de Miguel (el repo ya es PUBLIC; no se cambió)
- [ ] Revisar los ADR 0001-0005 marcados revisable-por-miguel — ver odd/tasks/l02-aforo-api.md T12 — criterio de autor
- [ ] Decidir si abrir el issue de la spec sobre capacidad de lista de espera — ver odd/tasks/l02-aforo-api.md L5 — el issue sale con el nombre de Miguel

## Blocked
none

## Next step
- Next on the R1 line: L08 (Ruby on Rails). Docker phase D1-D7 when authorized.

## Blocks
| Block | Content | Status | Verify |
|---|---|---|---|
| B1 | Full Aforo contract 2.0.0 in C# / ASP.NET Core, green on the conformance suite | done (379/379, v1.1.0) | `python scripts/run_ci.py ci && python scripts/run_ci.py e2e` |
| DP | Docker phase (SQL Server 2022, image, Trivy, ZAP, AOT in Linux, bench) | needs-miguel | `odd/tasks/docker-phase.md` |
