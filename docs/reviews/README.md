# Independent reviews and their resolution

Three read-only reviewers (separate agent contexts, no access to the builder's reasoning) reviewed
commit `439609a` on 2026-11-21 (protocol §5 and §9.5): code, security, and architecture against the
sheet and the spec. Each finding below is fixed (with a test where it is testable), moved to the
docker phase, or justified. None of the three found a correctness bug in the booking core
(snapshot + concurrency stamp + fallback, idempotency claim and record, write-gate rollback).
After the fixes the full conformance profile was run again; the evidence carries the commit.

## Code (0 high, 6 medium, 7 low)

| ID | Sev. | Finding | Resolution |
|---|---|---|---|
| C1 | medium | Running webhook attempts were cancelled by shutdown (burning an attempt) and not awaited | **Fixed.** Attempts are tracked and `StopAsync` waits for them; a send is no longer cancelled by shutdown (the 10 s HTTP timeout bounds it). |
| C2 | medium | An unexpected exception skipped `RecordAsync`, so a delivery was re-sent every lease forever | **Fixed.** `RunAttempt` turns any send failure into a failed attempt and logs a failure to record. |
| C3 | medium | Every 250 ms poll loaded all pending deliveries with their bodies | **Fixed.** The poll projects the queue columns only; the body is read after the lease. |
| C4 | medium | Booking, my-bookings, deliveries and audit lists were paged in memory over the whole result | **Fixed.** `PageAsync` pages in SQL (`Skip`/`Take(limit + 1)`) and renders only the page; same signed cursor. Test: two-page walks of bookings and audit. |
| C5 | low-med | argon2 slots taken with a blocking `Wait()` | **Fixed.** `HashAsync`/`VerifyAsync` await the slot. |
| C6 | low-med | Rate-limit windows were never evicted | **Fixed.** Expired windows are swept at most once a minute. |
| C7 | low | Synchronous `ExecuteDelete` inside the booking transaction | **Fixed.** Async. |
| C8 | low | `DbUpdateException` catch around the lease was dead code | **Fixed.** Catches `DbException`. |
| C9 | low | Booking outcome metrics double-counted fallbacks and missed optimistic `full` | **Fixed** with A11: one count per committed outcome, outside the transaction. |
| C10 | low | Fallback waitlist cap inlined instead of `Rules.WaitlistCapacity` | **Justified.** EF must translate it; the line now names the rule, and both paths are pinned by the race tests. |
| C11 | low | Deliveries of a missing or inactive subscription were re-leased forever | **Fixed.** They fail inside the lease transaction. |
| C12 | low | The janitor never purged revoked families | **Fixed.** Families with no token left are purged. Deliveries and audit stay: the API lists them as history. |
| C13 | low | The OpenAPI `JsonNode` tree is shared across requests | **Justified.** It is built once and never mutated; reads of a finished `JsonNode` tree are safe in practice. Precompiling the schemas is noted for later. |

## Security (0 high, 3 medium, 11 low)

| ID | Sev. | Finding | Resolution |
|---|---|---|---|
| S1 | medium | Unbounded rate-limit state; IPv6 rotation inside a /64 escaped per-IP limits | **Fixed.** Sweep (C6) and IPv6 subjects grouped by /64. Test: `Rate_limit_subjects_group_ipv6_by_64_and_unmap_ipv4`. A per-account login limit is not in the contract. |
| S2 | medium | Blocking argon2 cap could starve the thread pool | **Fixed** (C5). |
| S3 | medium | Lists read whole tables per page | **Fixed** (C4). The CSV export stays unpaged by contract; it is staff-only and bounded by one event. |
| S4 | low-med | Dispatcher poll read every pending row | **Fixed** (C3). Per-organization caps are not in the contract. |
| S5 | low-med | `X-Forwarded-For` trust compared raw strings (IPv4-mapped peers never matched) | **Fixed.** Peers, hops and `AFORO_TRUSTED_PROXIES` are normalized; an invalid entry refuses start. |
| S6 | low | `calendar.ics` has no rate limit; tokens never expire | **Justified.** The contract's rate-limit policies cover login, register, refresh and per-user traffic only; feed tokens are revocable by design (RN-13). A per-IP feed limit is listed for the edge proxy. |
| S7 | low | Idempotency hash covers only the body | **Justified.** Spec RN-05: keys are scoped per user and the hash is of the canonical body. |
| S8 | low | One HMAC key signs cursors and calendar tokens without a purpose tag | **Fixed.** Each payload carries a purpose (`page`, `calendar`) that is checked. |
| S9 | low | Keys derived by a bare SHA-256; no AAD; no rotation | **Justified for 1.0.** The key must be ≥ 32 characters and domain-separated; HKDF, AAD and key versions are a 1.1 item. |
| S10 | low | No `iss`/`aud` checks; single key | **Justified for 1.0.** `kid`-pinned ES256 with a per-deployment key; issuer/audience and two-key rotation are a 1.1 item. |
| S11 | low | Refresh families have no absolute lifetime | **Justified.** The spec defines 14-day sliding refresh with family revocation; an absolute cap needs a contract change. |
| S12 | low | Any port allowed; 192.88.99.0/24 and `::ffff:0:0:0/96` missing | **Fixed** for the ranges. Ports stay open: the contract allows any https URL. |
| S13 | low | Full webhook URL in logs | **Fixed.** Scheme, host and path only. |
| S14 | low | No Host allow-list (DNS rebinding against test mode) | **Fixed** for test mode: only loopback Host names. In production `/metrics` and `/readyz` are public like the contract's health endpoints; TLS and host filtering are the proxy's (documented). |

## Architecture and spec (3 high, 6 medium, 4 low)

| ID | Sev. | Finding | Resolution |
|---|---|---|---|
| A1 | high | ADR 0004 claimed `rowversion` without code changes; unique-index violations became 500s | **Fixed.** ADR 0004 keeps the app-managed `bigint` token on SQL Server and says why; a unique-index violation is `409 booking-exists`. |
| A2 | high | Test mode's loopback rule blocks conformance against the container | **Moved** to D2 with the needed opt-in flag, healthchecks and receiver. |
| A3 | high | The stampede numbers mostly measure queueing on the SQLite gate, not optimism | **Fixed.** README, ADR 0001 and `portfolio.yaml` present the spread run as the gate baseline and the stampede's extra cost as retries; the strategy verdict on SQL Server is D6. |
| A4 | medium | Broken links, no committed reviews, evidence from a dirty tree | **Fixed.** Reviews and the development report committed; the full profile rerun on a clean tree. |
| A5 | medium | `aforo.impl.yaml` said SQL Server, graded on SQLite | **Fixed.** `sqlite`, with SQL Server noted as D1; port 8080 explained. |
| A6 | medium | "64 % smaller" compared a portable JIT build with a RID-specific R2R build | **Fixed.** A RID-specific JIT variant is measured; ADR 0003 compares like with like and says what "ready" includes. |
| A7 | medium | Sheet items without a status | **Fixed.** [`docs/sheet-coverage.md`](../sheet-coverage.md). |
| A8 | medium | A plain `READPAST` claim on SQL Server would break per-resource order | **Fixed** in ADR 0004 and D1: head-of-queue lease kept. |
| A9 | medium | Weak output-cache reasoning | **Fixed.** ADR 0005 states the real reasons. |
| A10 | low | Lowering capacity or disabling the waitlist can leave `waitlistTaken` above its capacity | **Follows the oracle** (it checks only `capacity-below-taken`). Proposed spec issue for Miguel: define RN-04 for edits that shrink the waitlist. |
| A11 | low | Booking metrics counted before commit | **Fixed** (C9). |
| A12 | low | Mutation badge had no scope | **Fixed.** "mutation (domain)". |
| A13 | low | No `make conformance`; ADR said "ship R2R" but CI publishes JIT | **Fixed.** `conformance` aliases `e2e`; ADR 0003 says R2R is the deployment build (Dockerfile) and CI tests the default build. |
