# Security policy

## Reporting a vulnerability

Please report vulnerabilities privately through GitHub's "Report a vulnerability" (Security tab of
https://github.com/Trysac/l02-ref-api-aspnet-core). Do not open a public issue. You should receive
an answer within 7 days.

## Supported versions

Only the latest release receives fixes.

## Controls in this repository

- Authentication: ES256 access tokens (15 min, `kid`, algorithm pinned, `jwk`/`jku`/`x5u`/`x5c`/
  `crit` headers rejected), refresh tokens stored as SHA-256 and rotated with family revocation on
  reuse, argon2id passwords (m = 19 MiB, t = 2, p = 1, at most four hashes at once).
- Tenancy: resources of another organization answer 404, never 403 (RN-11).
- SQL only through EF Core (parameterized); `CHECK` constraints and a filtered unique index back
  the booking rules.
- Webhooks: secrets sealed with AES-GCM at rest (`AFORO_WEBHOOK_SECRET_KEY`), HMAC-SHA256
  signatures, SSRF guard at creation and at connect time on every attempt (https only, every
  resolved address globally routable), no redirects, no proxy.
- Request limits: 64 KiB bodies, fixed-window rate limits per IP (login, register, refresh) and per
  user; `X-Forwarded-For` only from `AFORO_TRUSTED_PROXIES`.
- Test mode (`/__test__/*`, fixed clock, seed) is off by default, refuses a non-loopback address
  and answers 404 when off; the suite proves it with a non-test instance on every run. Outside test
  mode the process refuses to start without a 32+ character webhook key and a JWT key file
  (`aforo keygen > jwt.pem`).
- Every route's authentication is checked against the contract in CI (`aforo policies`, u709).
- Secrets never live in the repository; gitleaks runs in `ci` and in the pre-push hook (the
  embedded seed's synthetic secrets are allow-listed). `dotnet list package --vulnerable
  --include-transitive` and NuGetAudit run in `ci`; Trivy scans the image in the docker phase.
- Local servers bind to `127.0.0.1`; the production image is chiseled and non-root (docker phase).
