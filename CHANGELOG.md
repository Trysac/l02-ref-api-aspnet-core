# Changelog

## [1.1.0] — 2026-11-21

### Changed (contract r1-aforo-spec 2.0.0, issue #3, RN-15) — breaking for API clients

- `POST /api/v1/orgs/{orgId}/members` (`addMember`) answers `202 Accepted` with an `Invitation`
  (`Location: .../invitations/{id}`, no `ETag`) for every email: known, unknown or already a
  member. It never reads the users table, so no owner can probe which emails have an account. A
  repeat while an invitation is pending returns the same invitation (same `id`, role unchanged,
  no audit). The 1.x answers `201 Membership`, `422 user_unknown` and `409 member-exists` are
  gone, and so is the `membership.create` audit at add time (`invitation.create` instead).
- New per-user rate limit `invite`: 20 `addMember` requests per 600 s, counted for every request
  right after the `user` limit; both policies are listed in the `RateLimit-Policy` and
  `RateLimit` headers, the 21st request answers `429` with `Retry-After`.

### Added

- `GET /api/v1/orgs/{orgId}/invitations` (owner, newest first, `?status=` with the derived
  `expired`) and `DELETE /api/v1/orgs/{orgId}/invitations/{invitationId}` (idempotent revoke;
  `accepted` → `409 invalid-transition`; unknown or foreign → `404`).
- `GET /api/v1/me/invitations` (the caller's pending invitations, with `orgName`) and
  `POST /api/v1/me/invitations/{invitationId}/accept` (`201 Membership`; anything else `404`; an
  existing member `409 member-exists`), audited `invitation.accept` and `membership.create` with
  the invitee as actor.
- `Invitations` table (EF migration `Invitations`), cleared by `POST /__test__/reset`.

### Fixed

- The rate limiter's sweep dropped every window older than 60 s; each window now keeps its own
  length, so a 600 s `invite` window is not reset early.

### Unchanged

- Calendar token revoke was already organization-scoped (spec 2.0.0 erratum to 1.1.0, #16).
- Spec pinned at `v2.0.0` (`SPEC_TAG`), embedded contract copies synced, `conformsTo: 2.x`.

## [1.0.2] — 2026-11-21

### Changed

- `global.json` pins the .NET SDK to 10.0.403 with `rollForward: latestPatch` (was 10.0.404), so
  the machine's 10.0.403 and any later patch build the repository. No code change.

## [1.0.1] — 2026-11-21

### Changed (contract r1-aforo-spec 1.1.0)

- #7 (RN-09, RN-12): a `PATCH` of an event, venue or member that changes no field is a no-op. After
  the same checks (auth, validation, `If-Match`, editability) it answers `200` with the current
  representation, keeps `version` and the ETag, writes no audit entry and emits no webhook. 1.0.0
  bumped the version, as the oracle then did; ADR 0001 and 0002 now state the 1.1.0 rule.
- #15 (RN-13): the iCal feed writes `DTSTART`/`DTEND` in UTC (`YYYYMMDDTHHMMSSZ`) with no `TZID` and
  no `VTIMEZONE` (the fixed-offset `VTIMEZONE` of non-seed zones was wrong across DST).
- #16, #17, #18 were already met (revoke twice is `204` with one audit entry; delivery timestamps on
  the business clock; replays keep the recorded `Content-Language` and `Accept-Language` is q-ranked).
- Spec pinned at `v1.1.0` (`SPEC_TAG`), embedded contract copies refreshed.
- Conformance: full profile 350/350 on `f5768ad`.

## [1.0.0] — 2026-11-21

### Added

- Full Aforo contract 1.0.0 on .NET 10 / ASP.NET Core Minimal APIs: 41 `/api/v1` operations plus
  health, readiness, metrics, OpenAPI, JWKS and the test-mode endpoints, mapped from one route
  table through a pipeline that applies the spec's error precedence (ADR 0002).
- Optimistic bookings: an EF Core concurrency token on events, up to 5 attempts with jitter, then
  the sheet's conditional `UPDATE` fallback; both counted as metrics (ADR 0001). RN-02 is also
  enforced by a filtered unique index, overbooking by a `CHECK`.
- EF Core 10 on SQLite (local-lite, one write gate), migrations applied at start, a migrations
  bundle and a drift check in CI; the SQL Server 2022 mapping for the docker phase (ADR 0004).
- Durable idempotency records with byte-identical replays; in-flight claims; transactional outbox
  with a fair, leased `BackgroundService` dispatcher, HMAC signatures, SSRF guard per attempt,
  retries 1–32 min; audit log with JSON Patch; CSV export with injection escaping; iCal feed.
- OpenTelemetry metrics with the Prometheus exporter, OTLP tracing when configured.
- Tests: 50 unit, 10 integration (`WebApplicationFactory`) including a 300-task race; 97.0 % merged
  line coverage (coverlet.MTP), 84.5 % mutation score (Stryker.NET), `dotnet format`, endpoint
  policy report (u709), vulnerable-package audit, gitleaks; `scripts/run_ci.py` and the pre-push gate.
- Measurements: the 300-client stampede against its spread baseline (`make bench`), JIT vs
  ReadyToRun vs trimmed vs Native AOT (`make measure`, ADR 0003).
- Conformance: full profile 344/344, fast profile 246/246.

### Changed after the independent reviews

- Webhook dispatcher: running attempts are awaited on shutdown and never cancelled by it; any
  failure is a counted attempt; the poll reads queue columns only; missing or inactive
  subscriptions fail their deliveries; URLs are logged without query strings.
- Lists that grow (bookings, my bookings, deliveries, audit) are paged in SQL.
- argon2id waits for a slot asynchronously; rate-limit windows are swept; IPv6 clients are limited
  per /64; IPv4-mapped peers and trusted proxies are normalized.
- Signed cursors and calendar tokens carry a purpose tag; two more non-global ranges blocked; test
  mode answers loopback Host names only.
- Booking metrics count each committed outcome once; a unique-index violation is `409`.
- Docs: the stampede is read against its queueing baseline, ReadyToRun against a same-runtime JIT
  build, the SQL Server mapping keeps a `bigint` token and head-of-queue leases, and every sheet
  requirement has a status (`docs/sheet-coverage.md`).
