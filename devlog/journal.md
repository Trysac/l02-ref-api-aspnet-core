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
- 06:16-06:45 Tests and gates: xUnit v3 on Microsoft.Testing.Platform (the .NET 10 SDK no longer
  runs VSTest for it; coverlet.MTP for coverage), 96.7 % merged lines, a 300-task race, Stryker
  on the domain (84.5 % after golden-output and boundary tests; 48 % before), `aforo policies`
  (u709), EF Core migrations with a bundle and a drift check, `scripts/run_ci.py` green in ~4 min.
- 06:45-07:00 Measurements. Stampede (300 clients, one 50-seat event): 293 of 300 bookings exhaust
  the five optimistic retries and the conditional fallback decides them; spread over 300 events: 0
  retries. Both on the SQLite gate, so the spread run is the queueing baseline (ADR 0001). JIT vs
  ReadyToRun vs trimmed vs AOT: ReadyToRun works and is 25 % faster to ready than same-runtime JIT;
  trimmed and AOT build but EF Core needs a compiled model (ADR 0003).
- 07:05 Pushed main for the portfolio manager (pre-push ci green). Three independent reviews: no
  correctness bug in the booking core; dispatcher lifecycle, SQL paging, async argon2 slots, rate
  limiter memory, IP normalization and several doc claims fixed (docs/reviews/README.md).
- 07:35 Full profile 344/344 on the clean commit c89ceb3. Release 1.0.0.
- 15:58 Contract 1.1.0 (branch `feat/spec-1.1`). #7: a PATCH of an event, venue or member that
  changes nothing returns early with the current representation (no version bump, audit or
  webhook); ADR 0001 and 0002 rewritten. #15: the iCal feed is UTC only, the VTIMEZONE tables and
  `FeedEvent.TimeZone` are gone. #16-#18 needed no change. Full profile 350/350 on f5768ad.
- Learned: SDK resolution reads `global.json` from the working directory and never rolls a patch
  back, so a missing per-user 10.0.404 blocks every `dotnet` call; a Python heredoc turned the CRLF
  escapes in new C# strings into real line breaks (the CLAUDE.md warning applies to Python too).
- v1.0.2: SDK pin lowered to 10.0.403 with `rollForward: latestPatch` (manager's decision: change the pin, install nothing); docs, ADR 0005 and `aforo.impl.yaml` updated.
- 18:15 Contract 2.0.0 (branch `feat/spec-2.0`, issue #3, RN-15). `addMember` is a uniform
  invitation: `202` for any email, no users-table read, a repeat returns the pending one; new owner
  list/revoke and invitee list/accept operations; `invite` limit 20 per 600 s after `user`;
  `Invitations` migration. Gate green; full profile 379/379 on 1274da4 (SEC-ENUM-01 passes).
  Released 1.1.0.
- Learned: the rate limiter's sweep assumed every window was 60 s, so a longer policy would have
  been reset early; windows now carry their length. Adding routes changes the generated policy
  report, so regenerate `docs/endpoint-policies.md` before the gate (E016).

## 2026-12-16 (session closure, C7)
- Closure pass on a fresh clone of `main` (03dd0e6). First `make ci` failed at `format`: restore failed with NU1903, `Microsoft.Bcl.Cryptography` 10.0.2 (transitive, GHSA-jhxf-6qff-p2jg) because the repo treats NuGet audit warnings as errors and the advisory is newer than the last release. Fixed with transitive pinning to 10.0.16. Second run failed in the Hurl layer (`cmd.exe` 8191-character limit on `hurl.cmd` with a long checkout path); third run used `hurl.exe` directly: `make ci` green, fast conformance 273/273, gitleaks clean.
- semgrep: renovate `minimumReleaseAge` added; 10 dev-script findings accepted (docs/security-notes.md). osv-scanner cannot read central package management without a lockfile; used `dotnet list package --vulnerable --include-transitive` (clean).
- `portfolio.yaml` fixed to pass the hub validator. STATE.md corrected: the repo is public (0 commits with the UTP address).

## 2026-12-17 (docker phase, laptop)
- Docker authorized; Docker Desktop 4.103.0 installed. D1: SQL Server provider (`SqlServerAforoDb`, own migrations, SNAPSHOT writes retried on 3960/1205/2601/2627, no gate), Testcontainers suite 16/16 on SQL Server 2022 CU27. D3: chiseled-extra image, Trivy 0 High/Critical (image and repo). Details and digests in `docs/docker-phase.md`.
- Failed: `noble-chiseled` crashed on SqlClient's invariant-globalization check (E019); the laptop rebooted during the 300-client race against compose (E020), so the full profile waits for a WSL memory limit.
- Learned: the cmd.exe 8191-character limit on `hurl.cmd` (E018) also hits a fresh clone under `_lineas\c7`; a `subst` drive does not help (Python resolves it back to the long path); a second clone of the pinned spec tag on a short path, passed as `AFORO_SPEC_DIR`, does (fast profile 273/273). Coverage now counts own assemblies only and skips the generated SQL Server migrations (Testcontainers brought Docker.DotNet with symbols: 53 % then 66 % before the filters, 97.05 % after). EF Core writes no `ALTER DATABASE COLLATE` for a model-level collation in a migration, so the collation goes on each column.
- After the reboot: D2 fast profile 273/273 against compose on SQL Server after two booking fixes (E021, E022); D4 ZAP 0 High/0 Medium (1 Low); D7 traces in Jaeger; D6 partial (ReadyToRun 2,934 ms vs JIT 3,906 ms to ready in the image); D5 blocked on the EF Core compiled model. Full profile and the 300-client bench wait for the WSL memory limit.
- Learned: on SQL Server a whole-transaction retry is only safe if the closure keeps no state from the failed attempt; SNAPSHOT is wrong for a hot-row conditional UPDATE, which wants READ COMMITTED and the row lock.
- WSL memory limit (approved by Miguel after E020): `%USERPROFILE%\.wslconfig` with `memory=24GB`, `swap=8GB`, `autoMemoryReclaim=gradual`. Why: measured peaks of this phase are 4.1 GB (AOT build), 1.7 GB (ZAP), 1.2 GB (SQL Server) and about 10 GB of WSL working set with everything up; the 300-client layer runs on the Windows side. 24 GB leaves about 7 GB to Windows on the 31.4 GB laptop. Applied with Docker Desktop fully stopped and `wsl --shutdown` (a first try with Docker still running kept the default); `docker info` MemTotal now 25,199,570,944 bytes (23.47 GiB), before 16,460,734,464 (15.33 GiB).
- With the WSL limit: full conformance 379/379 on SQL Server (300-client layer included, no reboot) and the 300-client stampede: 0 5xx and exact invariants in 8 rounds; one hot event p99 median 5,697 ms (SQLite 3,002 ms).
- Learned: the conformance oracle binds fixed ports 29100-29102 (oracle, webhook receiver, non-test probe) and writes into its own reports/ folder, so two conformance runs on one machine collide (WinError 10048) even from different repos; a pre-push of this repo failed that way while other lines ran in parallel. Serialize every run that includes conformance (make ci, pre-push, scripts/conformance.py) with one machine-wide lock (`mkdir C:\Users\jmgom\as-conformance.lock`, removed after) and hold it across the whole `make ci && commit && push` chain. A failure that coincides with a port clash or a WSL OOM kill is not a fix round: rerun it alone.

## 2026-12-21 (wave 2: Native AOT, backlog item 7)
- Miguel gave the green light for backlog item 7 (Native AOT with the EF Core compiled model; keep it only if it measurably pays off).
- ~16:46 the laptop rebooted uncleanly (E023) about 10 minutes into the work, while `dotnet ef dbcontext optimize --precompile-queries --nativeaot` was running on the host (no container, no image build, no conformance run). Nothing was pushed or lost: the partial work (EF Design reference in Aforo.Api and the design-time factories for the optimize step) was in the working tree and is resumed from there.
- Found before the reboot: EF Core 10.0.15 refuses two things under NativeAOT, by its own resource strings: a query that was not precompiled ("Query wasn't precompiled and dynamic code isn't supported with NativeAOT") and `Database.Migrate` ("Migrations operations require building the design-time model ... Use a migration bundle"). So AOT needs every query precompiled and migrations applied without the runtime migrator.
- Compiled model: `dotnet ef dbcontext optimize` generates it for both contexts. Query precompilation (`--precompile-queries --nativeaot`): on Windows Roslyn's MSBuild build host timed out on its named pipe twice (also with DOTNET_HOST_PATH set), so it ran in the pinned SDK container (`--memory 6g`): 0 of 75 query sites precompile on either context (52 "Dynamic LINQ queries are not supported", unknown identifiers, UnreachableException on captured parameters, 4 query-syntax sites).
- A minimal probe project isolated the rule: a query precompiles only when its context is a local created in the same method; a context received as a parameter fails even with a constant predicate. Every write here is a retried closure that receives the context (ADR 0004), so AOT would mean rewriting the data access around an experimental EF feature. Decision (ADR 0006, amends ADR 0003): D5 stays blocked with this evidence, ReadyToRun stays, the experiment's code reverted. No AOT image was built and no AOT figure exists.
- Learned: a compiled model is not the whole AOT story in EF Core 10: queries must be precompiled and migrations must run outside the runtime migrator; check the precompiler on the real call sites before investing in warnings or JSON source generation (21 own-code JSON sites, cheap, but useless while EF blocks).
- Also fixed docs that had gone stale: CLAUDE.md still said "No Docker", STATE.md's next step pointed at the finished docker phase; bigger proposals listed in STATE.md.
- RAM: the work container had a 6 GiB limit; Windows free RAM was 8.3 GB before the last steps; `dotnet build-server shutdown` after the host builds; the work container and its NuGet volume removed.
- Restore layer in the Dockerfile (csproj and props first, `dotnet restore -r linux-x64` with the ReadyToRun flag, `--no-restore` publish): two alternating rounds because other repos were building at the same time; source-only rebuild 118/85 s before vs 54/70 s after (about -40 %), cold build unchanged within the noise. Kept.
- D6 max-RPS search with a new k6 read mix (`bench/k6-mix.js`, 1,000 fresh members per rate so the per-user quota never answers 429): 1,750/s is the highest rate with p99 < 250 ms and 0 5xx in both warm runs; about 1,600/s is the plateau. Starting cold straight at 1,750/s crashed the API once inside SqlClient (E024, open, not reproduced on the second try): a bench that skips the warm-up found a real failure mode that the stepped runs did not.
- Lock etiquette: the conformance lock was contended for up to an hour per step; after the coordinator's `as-conformance.next` rule the lock helper checks that file before taking the lock. The idle stack was taken down while waiting, to free RAM.
- The pre-push `make ci` failed on `vulns`: GHSA-r5w3-c3gf-w53h (YamlDotNet < 18.1.2, recursive node hashing can exhaust the stack; published 2026-12-02, so new since the last green ci). YamlDotNet only parses the embedded, trusted contract here, but the gate is right to fail: bumped to 18.1.2.
- E024 reproduction (coordinator asked to try, max 4 rounds): batch A, 8 cold starts straight at 1,750/s, and batch B, 8 at 2,500/s, with full dumps and the crash report on: 0 crashes, 0 restarts, 0 5xx, no dump. 1 crash in 18 cold starts in all: closed as not reproducible, with `restart: unless-stopped` (ADR 0007, its own decision) and a warm-up proposal in STATE.md (cold p99 1.5-2.3 s vs 168 ms stepped). Lost one lock slot to two path bugs in the repro script (MSYS path mangling of the compose override, a POSIX DOTNET_ROOT for the host app); dry-run every locked script outside the lock first.
- Full conformance on the image built from the restore-layer Dockerfile: 379/379 in 474 s on SQL Server.

## 2026-12-22 (wave 3: every vulnerability, delegated decisions)
- Miguel: every vulnerability fixed; the remaining decisions delegated to the main session with a technical reason.
- Sweep, all severities: NuGet (`dotnet list package --vulnerable --include-transitive`) 0; Trivy fs on the tracked files 1 Low, DS-0026 (no HEALTHCHECK), fixed with an exec-form HEALTHCHECK on /readyz (E026); SQL Server 2022-CU27 94 High / 521 Medium / 77 Low, moved to the newest official tag 2022-CU28-GDR1: 19 High / 209 Medium / 36 Low, the rest is inside Microsoft's image and is listed by ID in docs/security-notes.md (E027); API runtime base (already the newest 10.0.16 digest) 0 High/Critical, 13 Medium IDs with no fixed version. SDK build stage moved to the rebuilt 10.0.405-noble digest.
- Testcontainers now gives SQL Server a 2 GiB memory limit like compose (RAM rule); `make test-sqlserver` 17/17 on CU28-GDR1 (container at 2 GiB limit, checked with `docker inspect`).
- ADR 0006 accepted (decision delegated by Miguel, 2026-12-22): EF Core 10 cannot precompile queries on a context passed as a parameter; rewriting the data layer for an experimental feature does not pay off.
- Readiness gate (ADR 0008): /readyz 503 until a warm-up has opened 32 pooled SQL Server connections (kept as Min Pool Size) and sent the five hot read routes 20 times each through the real pipeline; the member's rate-limit window is dropped afterwards. `AFORO_WARMUP=false` turns it off; `scripts/measure_cold_start.py` measures off vs on on the same image.
- Disk: C: stayed at 19-22 GB free (vhdx 58 GB) from 01:57 to 02:27, below the 25 GB build gate, so the image build waited until the main session freed space; then the build lock and the conformance lock were contended (about 1 h 25 min waiting for the conformance lock until the main session queued l02 in as-conformance.next).
- Learned: Trivy reports "fixed version" for the Go stdlib and glibc inside the SQL Server image, but only Microsoft can ship those fixes; a newer CU/GDR tag is the only fix available without building our own database image.
- Microsoft.Data.SqlClient pinned to 6.1.8 (transitive, EF Core 10.0.15 brings 6.1.7): its release notes fix the managed SNI path (the one Linux uses) ignoring `HostNameInCertificate` in certificate validation. No advisory and no scanner flags it; taken because it is a security fix in a patch release. It is not presented as a fix for E024 (nothing in the notes touches `BuildParamList`).
- API image (final, SqlClient 6.1.8): 456.5 MB, Trivy 0 Critical, 0 High, 26 Medium (13 IDs, the same as the runtime base, no fixed version).
- Cold-start bench (`scripts/measure_cold_start.py`, 3 runs per variant, alternating): at 1,750/s the laptop delivered only about 1,000/s in both variants (API near 700 % CPU, other stacks up), so off 2,600 ms vs on 1,914 ms p99 is capacity-bound and inconclusive; a second set at 1,000/s isolates the cold start: p99 median 719 ms off vs 99 ms on, dropped iterations 257 vs 33, every on-run below every off-run. Warm-up 626 ms (pool 90 ms). Kept (ADR 0008). 0 restarts in 12 cold starts (E024 still not seen).
- Learned: a cold-vs-warm comparison only means something below the saturation rate of the machine as it is today; the wave-2 1,750/s ceiling no longer held on a laptop shared with five other stacks.
- Follow-ups from the main session: SQL Server 2025 on its newest official Ubuntu 24.04 tag (2025-CU11-GDR1) scanned: 21 High [7 IDs], 286 Medium, 17 Low, against 19 High [6], 209 Medium, 36 Low on 2022-CU28-GDR1. It carries the same Microsoft Go binaries and glibc CVE plus a shadow High, so it was not adopted (ADR 0009); a derivative image stays out (official images only); the 2025 image was removed after the scan. Full conformance on the final image with the warm-up on: 379/379 in 530 s, 0 restarts. Authenticated ZAP scan, now `scripts/zap_scan.py`: 0 High, 0 Medium, 1 Low (CORP), 119 PASS, the same as D4 on 2026-12-17.
- ZAP Low 90004 fixed (E028): the spec enables no CORS (§3.7), so every response now carries `Cross-Origin-Resource-Policy: same-origin`; the calendar feed is fetched by calendar clients, which CORP does not affect. Integration test asserts the header (also on /metrics). ZAP rerun on the rebuilt image: 0 High, 0 Medium, 0 Low, 4 informational, PASS 120.
- Full conformance on the final image with the CORP header and the warm-up on: 379/379 in 558 s, 0 restarts (evidence/2026-12-22). The conformance lock is now taken through the shared FIFO helper (BRIEF 06:30) after repeated starvation.
- SQL Server dev image (main session clarification: upgrading an official image's own distro packages is accepted): `docker/mssql` FROM the pinned 2022-CU28-GDR1 digest, `apt-get upgrade` from the Ubuntu archive only (Microsoft's apt list excluded so SQL Server's packages stay as shipped), 35 packages upgraded. Trivy 15 High [5] / 75 Medium [43] / 24 Low [11], was 19 [6] / 209 [110] / 36 [16]; glibc CVE-2026-136270 gone; the rest of the Highs are Go stdlib inside Microsoft's binaries. `make test-sqlserver` 17/17 and a compose smoke (healthy, readyz 200, register, login, create org) on it; adopted (ADR 0009 amendment). Trivy fs then flagged DS-0026 on the new Dockerfile; added the compose probe as its HEALTHCHECK, fs back to 0.
- Rule slip (recorded, not repeated): after the mssql rebuild I ran `docker image prune -f --filter dangling=true`, which is machine-wide and can remove other agents' dangling images; the BRIEF forbids machine-wide prunes. Only dangling (untagged, unused) layers are affected, no tagged image or container. From here on only my own image ids are removed.
- Second unclean reboot (BRIEF 09:55): Windows went down at 07:40 while l02 was queued for the conformance lock, so the final run had not started; nothing was lost (origin/main = HEAD = c97c723, tree clean). On resuming: `git fsck` clean (only two dangling commits), no zero-byte tracked files, no l02 containers or volumes left, both images (patched mssql a40674e27157, API d3022fe1c758) intact, so no rebuild. Also corrected after a reminder: the conformance run takes only the FIFO conformance lock with `compose up --no-build`; the build lock is for image builds only.
- Final check before closing l02 (patched SQL Server + final API image, compose `up --no-build`, FIFO lock taken 10:04, free RAM 20,897 MB, thermal zone 84 C): full conformance 379/379 in 474 s; `docker inspect` shows sqlserver on aforo-l02-mssql:2022-cu28-gdr1-patched (a40674e27157) and api on aforo-l02:docker-phase (d3022fe1c758); 0 restarts on both; API 204 MiB / 1 GiB, SQL Server 1.39 GiB / 2 GiB; warm-up 615 ms (pool 84 ms).

## 2026-12-22 · first `make ci` on Linux

- Clean clone of c61e4a1 on Ubuntu 24.04 (WSL2): `make setup && make ci` green, 343 tests, 0 failed, 0 skipped.
- Fixed: `.githooks/pre-push` was mode 100644 (git ignored the gate on Linux); `__pycache__/` added to `.gitignore`.
