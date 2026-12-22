# Miguel checklist — 

## Estado: CERRADO EN CÓDIGO (2026-12-16)

Código completo y verificado en local (make ci verde: 339 pruebas registradas, mutación, conformidad rápida 273/273, auditoría NuGet limpia, gitleaks limpio). Lo que sigue solo lo puede hacer Miguel.

## Falta (Miguel)

- [x] CI en Linux — `make setup && make ci` en verde el 2026-12-22 sobre c61e4a1 (clon limpio, Ubuntu 24.04 en WSL2, .NET SDK 10.0.403): 343 pruebas (70 .NET + 273 de conformidad), 0 fallos, 0 omitidas; la suite de SQL Server (`make test-sqlserver`, Docker) no se ejecutó
- [ ] Escaneo Trivy de la imagen y del repositorio — `docker build -t aforo-l02 . && docker run --rm -v /var/run/docker.sock:/var/run/docker.sock aquasec/trivy:latest image aforo-l02` — requiere Docker y su autorización
- [ ] Fase Docker: SQL Server 2022, imagen, ZAP, AOT en Linux y bench con SQL Server — ver odd/tasks/docker-phase.md D1-D7 — autorización de ejecución de contenedores de larga duración
- [ ] Revisión independiente pendiente — la lanza la sesión padre; este repo no incluye `docs/review/independent-review-*.md` — la revisión debe venir de un revisor distinto
- [ ] Preparación de publicación: licencia (MIT o Apache-2.0), reescribir historial o publicar sin historial — ver odd/tasks/public-prep.md P4-P6 — la visibilidad y la licencia son decisión de Miguel (el repo ya es PUBLIC; no se cambió)
- [ ] Revisar los ADR 0001-0005 marcados revisable-por-miguel — ver odd/tasks/l02-aforo-api.md T12 — criterio de autor
- [ ] Decidir si abrir el issue de la spec sobre capacidad de lista de espera — ver odd/tasks/l02-aforo-api.md L5 — el issue sale con el nombre de Miguel
