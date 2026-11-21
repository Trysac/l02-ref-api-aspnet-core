# ADR-0002: Minimal APIs with an own contract pipeline instead of controllers and stock filters

- Status: accepted (revisable-por-miguel)
- Date: 2026-11-21
- Deciders: principal engineer (agent); Miguel reviews

## Context and problem statement

The sheet asks for Minimal APIs grouped with `MapGroup` and `TypedResults` (so a generated
OpenAPI can be diffed against the spec), `FluentValidation` in endpoint filters,
`IProblemDetailsService`/`IExceptionHandler`, idempotency as an `IEndpointFilter`, `JwtBearer`,
`Microsoft.AspNetCore.RateLimiting`, `IStringLocalizer` with `.resx`, and an output cache for
availability. The contract, though, fixes an exact **error precedence** (spec §3.1: 405 with
`Allow`, 413, test-only 404, per-IP 429, 401, per-user 429, then 404 → 403 → 400 → 422 → 428/412 →
409 inside each use case), exact field-error keys and problem documents from `problems.yaml`, and
behaviours that the reference oracle settles where the text is open.

## Decision drivers

- 344/344 on the conformance suite, including Schemathesis' undeclared-method and negative checks.
- One place that states the precedence, readable next to the spec.
- No second source of truth for the API surface: the contract's OpenAPI is the API.

## Considered options

1. Controllers with attribute routing and the stock filters.
2. Minimal APIs with `MapGroup`, `TypedResults` and the stock middleware/filters as listed.
3. Minimal APIs mapped from one route table, with an own pipeline (`HttpPipeline.Run`) that
   applies the precedence in order and hands each use case a request context.

## Decision

Option 3. Each contract template is mapped once with `web.Map`; the pipeline dispatches by method
(so undeclared methods get `405` with `Allow`), reads the body with the 64 KiB cap, applies the
test-only gate, the per-IP limit, authentication and the per-user limit, then calls the use case.

Where it differs from the sheet, and why:

| Sheet | Here | Reason |
|---|---|---|
| `TypedResults` + generated OpenAPI diffed with u057 | `/openapi.json` serves the contract's own document (embedded, drift-tested) | the contract is the API; a generated copy could only drift |
| FluentValidation filters | `Validator`: a JSON Schema subset interpreter over the embedded OpenAPI | the field-error keys and pointers must match the oracle, and the schema already states every rule |
| `IProblemDetailsService`, `IExceptionHandler`, `.resx` | `ProblemCatalog` renders `problems.yaml` (en/es, q-ranked `Accept-Language`, issue #18) | the catalog is part of the contract |
| `JwtBearer` | `TokenIssuer` on `Microsoft.IdentityModel.JsonWebTokens`, ES256 pinned, `kid`, forbidden headers, lifetime checked on business time | the fixed test clock must drive expiry; 401 must come after 413 and the per-IP limit |
| `Microsoft.AspNetCore.RateLimiting` | `RateLimiter`: fixed windows with the contract's headers | the headers and the per-IP-then-per-user order are contract |
| Output cache on availability (u509) | not used | cheap read, one replica, invalidation on the hottest write path; see ADR 0005 |
| Idempotency as an `IEndpointFilter` | inside the booking use case (in-flight claim, record in the same transaction) | the record must be written in the booking's own transaction and replays must precede the optimistic loop |
| ETag filter reading `RowVersion` | `Views.ETag(id, version)` from the public `version` column | the ETag follows the representation: it must not change when seats move, nor on a no-op PATCH (spec 1.1.0, issue #7, Miguel's integrity criterion; 1.0.x bumped it as the oracle then did) |
| u608 retry encapsulation, u609 decompression guard | the retry loop in `BookingEndpoints.Decide`; no request decompression is enabled, and the 64 KiB cap applies to the raw body | nothing to decompress, so no bomb to guard |
| `IAuthorizationHandler` per tenant returning 404 | `AforoApp.Member` + `RequireRole` in each use case (404 for non-members, then 403) | precedence 404 → 403 is per use case |

The sheet's policy report (u709) exists: `aforo policies` prints every route with its
authentication and rate limit, checks it against the contract's `security`, and `ci` fails on a gap
or a stale `docs/endpoint-policies.md`.

## Consequences

- Good: the precedence is one readable method; 344/344 including Schemathesis' coverage phase.
- Good: no reflection-heavy filters in the hot path.
- Bad: less "stock ASP.NET Core" than the sheet pictures; a reader who knows the framework has to
  learn `HttpPipeline` and the route table (both short).
- Bad: no generated OpenAPI to diff; the embedded copy is checked against the pinned spec instead.

## Validation

`Embedded_contract_matches_the_pinned_spec`, `Every_route_matches_the_contract_security`, and the
conformance suite on every `ci` run.
