# Aforo API · C# / ASP.NET Core

[English](README.md)

> **El contrato aún no es público.** Vive con su suite de conformidad en `r1-aforo-spec`, por ahora un repositorio
> privado: sus enlaces dan 404, y los comandos que lo descargan (`make setup`, los perfiles de conformidad) solo
> le funcionan al dueño. Los resultados de abajo salen de corridas locales, con su evidencia en este repositorio.

![conformance](https://img.shields.io/badge/aforo%20conformance-379%2F379-brightgreen)
![coverage](https://img.shields.io/badge/coverage-97%25-brightgreen)
![mutation](https://img.shields.io/badge/mutation%20(domain)-97.7%25-brightgreen)
![dotnet](https://img.shields.io/badge/.NET-10%20LTS-blue)
![license](https://img.shields.io/badge/license-MIT-blue)

Una API de reservas para eventos con aforo limitado (charlas, talleres, salas) que nunca vende un
asiento que no tiene. Implementa el [contrato Aforo 2.0.0](https://github.com/Trysac/r1-aforo-spec)
(OpenAPI 3.1, 45 operaciones) sobre .NET 10 y la califica la suite de conformidad de caja negra de
la familia. Es el gemelo de R1 de la **concurrencia optimista**: cada reserva lee, decide y guarda
contra un token de concurrencia, reintenta hasta cinco veces cuando pierde y recurre a un `UPDATE`
condicional cuando el optimismo deja de rendir. El costo de esa elección se mide, no se supone.

Desde el contrato 2.0.0 (versión 1.1.0), agregar un miembro es una invitación uniforme (RN-15):
`addMember` responde el mismo `202` para cualquier email y nunca busca la cuenta, y el invitado la
acepta desde `/api/v1/me/invitations`, así que ningún owner puede sondear qué emails tienen cuenta.

## Resultados

| Verificación | Resultado | Evidencia |
|---|---|---|
| Conformidad, perfil completo (aceptación, seguridad, webhooks, carrera, Schemathesis con 500 ejemplos por operación, Newman) | **379 / 379** | [`evidence/`](evidence/) |
| Conformidad, perfil rápido (cada `ci`) | 273 / 273 | `devlog/ci.jsonl` |
| Pruebas propias: 50 unitarias + 16 de integración, con una carrera de 300 tareas con `Parallel.ForEachAsync` | 66 / 66 | `make test` |
| Cobertura de líneas (coverlet, unitarias + integración combinadas) | 97,4 % (umbral 85 %) | `reports/dotnet/coverage.json` |
| Puntaje de mutación (Stryker.NET sobre el dominio) | 97,7 % (corte 70 %) | `make mutation` |
| Informe de políticas por endpoint (u709): rutas cuya autenticación no coincide con el contrato | 0 de 52 | [`docs/endpoint-policies.md`](docs/endpoint-policies.md) |

### La estampida de 300 usuarios

`make bench` suelta 300 clientes a la vez (un asiento cada uno, claves de idempotencia propias)
contra el build publicado, cinco rondas ([ADR 0001](docs/adr/0001-optimistic-concurrency-with-fallback.md)):

| Escenario | Reintentos optimistas por ronda | Fallbacks por ronda | p99 de reserva | Invariantes |
|---|---|---|---|---|
| 300 clientes, un evento de 50 asientos | 1.474 | 293 de 300 | ≈ 3,0 s | exactas: 50 confirmadas, 25 en espera, 225 llenas |
| los mismos 300 clientes en 300 eventos | 0 | 0 | ≈ 1,1 s | exactas |

Hay que leer las dos filas juntas. Ambas corren sobre el único escritor de SQLite (local-lite), así
que la corrida repartida es la línea base: 300 escrituras en cola en una compuerta, sin conflictos,
p99 de unos 1,1 s. Lo que añade la estampida es el costo del optimismo sobre una fila caliente: los
snapshots envejecen mientras esperan la compuerta, se pierden cinco rondas de reintentos y el
fallback de la ficha (un `UPDATE` condicional) decide el 98 % de las reservas. Si al optimismo le va
mejor en SQL Server, con escritores concurrentes en vez de una compuerta, lo dirá el bench de la
fase Docker (D6).

### JIT, ReadyToRun y AOT

| Variante | Tamaño | Listo (mediana) | Funciona |
|---|---|---|---|
| JIT, portable | 120,4 MB | 2.159 ms | sí |
| JIT, win-x64 | 24,3 MB | 2.143 ms | sí |
| ReadyToRun, win-x64 | 43,6 MB | 1.614 ms | sí: 25 % más rápido en estar listo, el build de despliegue |
| ReadyToRun + recorte | 78,5 MB | - | no: EF Core necesita reflexión |
| Native AOT (51 advertencias) | 48,7 MB | - | no: EF Core necesita un modelo compilado |

Detalles y motivos en el [ADR 0003](docs/adr/0003-aot-what-worked-and-what-did-not.md).

## Arranque en 3 comandos

SDK de .NET 10.0.403 o un parche posterior (`global.json`), Python 3 y `uv` para la suite. Local-lite no
necesita Docker.

```bash
make setup           # fija r1-aforo-spec v2.0.0 en .aforo-spec, instala la suite y las herramientas locales
make up              # API en modo test en 127.0.0.1:20280 (SQLite)
make e2e             # perfil completo de conformidad contra dos instancias nuevas
```

Sin `make`: `python scripts/run_ci.py ci | e2e | eval | load | build`.

| Puerto (127.0.0.1) | Uso |
|---|---|
| 20280 | API en modo test (`make up`, objetivo de conformidad) |
| 20281 | instancia de sondeo sin modo test (`--non-test-target`) |
| 20290-20296 | mediciones (`make bench`, `make measure`) |

## Arquitectura

```mermaid
flowchart LR
  c[cliente] --> p[HttpPipeline: 405, 413, 404 test, 429 IP, 401, 429 usuario]
  p --> u[casos de uso: 404, 403, 400, 422, 428/412, 409]
  u -->|lecturas de snapshot| r[(lectores SQLite, WAL)]
  u -->|una transacción por mutación, token verificado| w[(escritor único SQLite)]
  w -->|filas de outbox| d[Dispatcher BackgroundService]
  d -->|POST firmado HMAC, guarda SSRF por intento| hook[receptores de webhooks]
```

- `src/Aforo.Domain`: reglas puras (RN-01 a RN-08), marcas de tiempo, JSON Patch, CSV, iCalendar.
- `src/Aforo.Infrastructure`: modelo y migraciones de EF Core 10, el almacén y su compuerta de
  escritura, carga de la semilla, seguridad (tokens ES256, argon2id, firmador, caja AES-GCM, guarda
  SSRF).
- `src/Aforo.Api`: Minimal APIs mapeadas desde una tabla de rutas, la canalización de precedencia,
  el validador JSON Schema y el catálogo de problemas del contrato, casos de uso, despachador,
  OpenTelemetry.
- `tests/`: xUnit v3 sobre Microsoft.Testing.Platform; `WebApplicationFactory` para integración.
- Diseño de producción: SQL Server 2022, `rowversion`, `UPDLOCK, READPAST`, imagen chiseled
  (`compose.yaml`, `Dockerfile`, fase Docker).

## Decisiones

| ADR | Decisión |
|---|---|
| [0001](docs/adr/0001-optimistic-concurrency-with-fallback.md) | Token de concurrencia optimista, 5 reintentos con jitter, fallback con `UPDATE` condicional |
| [0002](docs/adr/0002-minimal-apis-with-an-own-pipeline.md) | Minimal APIs con una canalización propia del contrato en vez de controladores y filtros estándar |
| [0003](docs/adr/0003-aot-what-worked-and-what-did-not.md) | AOT: qué funcionó y qué no; se entrega ReadyToRun |
| [0004](docs/adr/0004-local-lite-sqlite-and-the-sql-server-design.md) | Local-lite en SQLite con una compuerta de escritura; SQL Server 2022 en la fase Docker |
| [0005](docs/adr/0005-toolchain-tests-and-operations.md) | Toolchain, pila de pruebas (MTP, coverlet.MTP, Stryker) y valores de operación |
| [0006](docs/adr/0006-native-aot-blocked-by-ef-query-precompilation.md) | Native AOT sigue bloqueado: EF Core 10 no precompila consultas sobre un contexto recibido como parámetro; se mantiene ReadyToRun |
| [0007](docs/adr/0007-restart-policy-in-compose.md) | `restart: unless-stopped` en el compose tipo producción: resiliencia, no arreglo de E024 |

## Cómo se construyó

Todo el código y la documentación los escribió un agente de IA (Claude) en una sesión (100 %
generado), a partir de las fichas R1, el contrato y el oráculo de referencia de la spec. Cada paso
queda en [`devlog/`](devlog/) (tokens, tiempo, errores): ver
[`docs/development-report.md`](docs/development-report.md). Las revisiones independientes y su resolución están en
[`docs/reviews/`](docs/reviews/); cada requisito de la ficha y su estado, en
[`docs/sheet-coverage.md`](docs/sheet-coverage.md). El dueño revisa los ADR marcados `revisable-por-miguel`.

## Limitaciones

- Local-lite corre en SQLite con un escritor, así que las carreras prueban que los casos de uso
  siguen exactos bajo tráfico HTTP concurrente, no EF Core contra transacciones concurrentes de SQL
  Server. SQL Server, Testcontainers, la imagen, Trivy, ZAP y el bench sobre SQL Server son la fase
  Docker ([`odd/tasks/docker-phase.md`](odd/tasks/docker-phase.md)).
- Los límites de tasa y las marcas de idempotencia en curso viven en memoria del proceso: una réplica.
- Sin despliegue público: la API es una demo local (ficha R1).

## Trabaja conmigo

¿Necesitas un backend .NET que aguante la concurrencia, o una segunda opinión sobre uno? Mira el
[hub del portafolio](https://github.com/Trysac).

## Cómo verificar

Requisitos: .NET SDK 10 (ver `global.json`), Python 3.12, uv, Node 24 y `make` (en Windows, Git Bash).

```bash
make setup        # clona r1-aforo-spec en la etiqueta fijada dentro de .aforo-spec, instala sus herramientas y restaura las dotnet tools
dotnet restore Aforo.slnx
make ci           # formato, compilación, deriva de migraciones, pruebas + umbral de cobertura, mutación, publicación, conformidad rápida, auditoría NuGet, secretos
```

Esperado: `make ci` termina con `conclusion: success`; el perfil rápido de conformidad da 273 aprobadas, 0 fallidas. Nota para Windows: la capa Hurl pasa unas 65 rutas a `hurl`; con una ruta de clon larga `hurl.cmd` supera el límite de 8191 caracteres de `cmd.exe`. Pon `hurl.exe` (de `.aforo-spec/node_modules/@orangeopensource/hurl/dist`) en el `PATH` y aparta los shims `.cmd`.
