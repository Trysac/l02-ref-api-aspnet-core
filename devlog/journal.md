# Journal

## 2026-11-21

- Session S001 starts at 05:34 -05:00, right after L04 closed, in the same conversation (line
  L51 → L04 → L02 → L08 confirmed by Miguel; the portfolio manager relayed the go-ahead).
- Created `Trysac/l02-ref-api-aspnet-core` (private) with the repo-local noreply identity; spec
  pinned in `.aforo-spec` at v1.0.0 (`4e54c02`); suite installed with the per-user uv and Python 3.13.
- Versions: .NET SDK 10.0.404 (LTS, per user in `~/.toolchains`), EF Core 10.0.15 (EF Core 11
  exists but targets .NET 11, not LTS), xUnit v3 4.0.3.
- Plan: the sheet's optimistic concurrency (a concurrency token on the event, up to 5 retries with
  jitter), measured under the suite's 300-client race; the sheet's own fallback (a conditional
  UPDATE) applies if it does not converge. Local-lite: EF Core on SQLite; SQL Server 2022 is the
  docker phase.
- 06:13 First implementation complete: conformance **344/344** (full profile). Fixes on the way:
  YAML schema numbers are `long` (a `GetValue<double>` threw a 500 on bookings);
  `InvariantGlobalization` disabled IANA zones (venues 422); `/metrics` answered TRACE (ST204);
  the webhook dispatcher shared one `SocketsHttpHandler` pool, which reused close-delimited
  HTTP/1.0 connections under concurrency and lost ~40% of attempts to a 1-minute back-off (a
  standalone repro against the suite receiver: 4 concurrent clients 115/200 vs one client per
  attempt 200/200). Now one client per attempt, so the connect guard also runs every time.
