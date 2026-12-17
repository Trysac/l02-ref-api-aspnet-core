"""The sheet's stampede, measured (sections 1, 10 and 11): N clients book one event at once.

Starts the published app (bin/aforo) in test mode on a fresh database, creates an event with
CAPACITY seats and a waitlist, creates N members through /__test__/users, then releases N threads
at a barrier, each booking one seat with its own Idempotency-Key. Records the outcome split, p50/
p95/p99 booking latency, the optimistic retries and fallbacks from /metrics, and checks the
invariants (confirmed == capacity, waitlist exact, no 5xx). Writes docs/measurements/race.json.
Several rounds give a spread. Standard library only.
"""

from __future__ import annotations

import argparse
import json
import re
import statistics
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from tools import env as tool_env  # noqa: E402

PORT = 20291
BASE = f"http://127.0.0.1:{PORT}"
ORG = "a35371ea-7ea7-5fdc-8683-300fcba5912f"
HALL = "5c5980fc-f034-5033-8192-55b686085fc5"
EXE = ".exe" if sys.platform == "win32" else ""


def call(method: str, path: str, token: str | None = None, body: object | None = None,
         headers: dict[str, str] | None = None) -> tuple[int, dict | str]:
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(BASE + path, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:  # noqa: S310
            raw = r.read().decode()
            return r.status, json.loads(raw) if raw.startswith(("{", "[")) else raw
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        return e.code, json.loads(raw) if raw.startswith("{") else raw


def counter(text: str, name: str) -> float:
    return sum(float(m) for m in re.findall(rf"^{name}(?:_total)?(?:{{[^}}]*}})? ([0-9.e+]+)$", text, re.M))


def one_round(clients: int, capacity: int, events: int) -> dict[str, object]:
    assert call("POST", "/__test__/reset")[0] == 204
    owner = call("POST", "/api/v1/auth/login", body={"email": "ava@aforo.example", "password": "Aforo-Demo-2027!"})[1]["accessToken"]
    # Setup traffic is spread over test owners so the per-user rate limit (120/min) never bites.
    owners = [owner] + [u["accessToken"] for u in call("POST", "/__test__/users", body={
        "orgId": ORG, "count": 10, "emailPrefix": f"o{uuid.uuid4().hex[:6]}", "role": "owner"})[1]["users"]]
    ids = []
    for i in range(events):
        admin = owners[i % len(owners)]
        status, ev = call("POST", f"/api/v1/orgs/{ORG}/events", admin, {
            "venueId": HALL, "title": "Stampede", "start": "2027-03-25T14:00:00Z", "end": "2027-03-25T16:00:00Z",
            "capacity": capacity, "waitlistEnabled": True})
        assert status == 201, ev
        ids.append(ev["id"])
        assert call("POST", f"/api/v1/orgs/{ORG}/events/{ev['id']}/publish", admin)[0] == 200
    users = call("POST", "/__test__/users", body={"orgId": ORG, "count": clients, "emailPrefix": f"r{uuid.uuid4().hex[:6]}"})[1]["users"]
    before = call("GET", "/metrics")[1]
    barrier = threading.Barrier(clients)
    results: list[tuple[int, str | None, float]] = []
    lock = threading.Lock()

    def book(token: str, event: str) -> None:
        barrier.wait()
        t0 = time.perf_counter()
        code, body = call("POST", f"/api/v1/orgs/{ORG}/events/{event}/bookings", token, {"seats": 1},
                          {"Idempotency-Key": str(uuid.uuid4())})
        elapsed = time.perf_counter() - t0
        with lock:
            results.append((code, body.get("status") if isinstance(body, dict) and code == 201 else None, elapsed))

    threads = [threading.Thread(target=book, args=(u["accessToken"], ids[i % events])) for i, u in enumerate(users)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    after = call("GET", "/metrics")[1]
    seats = sum(call("GET", f"/api/v1/orgs/{ORG}/events/{e}/availability", owners[i % len(owners)])[1]["seatsTaken"]
                for i, e in enumerate(ids))
    lat = sorted(r[2] * 1000 for r in results)
    q = statistics.quantiles(lat, n=100)
    confirmed = sum(1 for r in results if r[1] == "confirmed")
    waitlisted = sum(1 for r in results if r[1] == "waitlisted")
    full = sum(1 for r in results if r[0] == 409)
    errors = sum(1 for r in results if r[0] >= 500)
    per_event = clients // events
    expect_confirmed = events * min(capacity, per_event)
    expect_waitlisted = events * min((capacity + 1) // 2, max(0, per_event - capacity))
    return {
        "confirmed": confirmed, "waitlisted": waitlisted, "full": full, "serverErrors": errors,
        "invariantsHold": confirmed == expect_confirmed and waitlisted == expect_waitlisted
                          and errors == 0 and seats == expect_confirmed,
        "p50ms": round(q[49], 1), "p95ms": round(q[94], 1), "p99ms": round(q[98], 1), "maxms": round(lat[-1], 1),
        "optimisticRetries": counter(after, "aforo_booking_conflict_retries") - counter(before, "aforo_booking_conflict_retries"),
        "fallbacks": counter(after, "aforo_booking_fallbacks") - counter(before, "aforo_booking_fallbacks"),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clients", type=int, default=300)
    parser.add_argument("--capacity", type=int, default=50)
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument("--events", type=int, default=1, help="spread the clients over this many events")
    parser.add_argument("--out", default="race.json")
    parser.add_argument("--target", help="an already running test-mode API (e.g. the compose stack, D6)")
    parser.add_argument("--store", default="SQLite local-lite (single write gate); SQL Server numbers are docker-phase D6")
    args = parser.parse_args()
    if args.target:
        global BASE  # noqa: PLW0603 - one module-level base URL for call()
        BASE = args.target.rstrip("/")
        rounds = [one_round(args.clients, args.capacity, args.events) for _ in range(args.rounds)]
        return report(args, rounds)
    db = ROOT / "reports" / "race.db"
    for suffix in ("", "-wal", "-shm"):
        Path(f"{db}{suffix}").unlink(missing_ok=True)
    env = {**tool_env(), "AFORO_TEST_MODE": "true", "AFORO_ADDR": "127.0.0.1", "AFORO_PORT": str(PORT),
           "AFORO_DB_URL": str(db), "AFORO_CLOCK_FIXED": "2027-03-01T12:00:00Z"}
    proc = subprocess.Popen([str(ROOT / "bin" / "aforo" / f"aforo{EXE}")], cwd=ROOT, env=env,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        for _ in range(300):
            try:
                if call("GET", "/readyz")[0] == 200:
                    break
            except OSError:
                time.sleep(0.1)
        rounds = [one_round(args.clients, args.capacity, args.events) for _ in range(args.rounds)]
    finally:
        proc.terminate()
        proc.wait(timeout=20)
    return report(args, rounds)


def report(args: argparse.Namespace, rounds: list[dict[str, object]]) -> int:
    summary = {
        "clients": args.clients, "capacity": args.capacity, "events": args.events, "rounds": rounds,
        "allInvariantsHold": all(r["invariantsHold"] for r in rounds),
        "p99msMedian": statistics.median(r["p99ms"] for r in rounds),
        "retriesPerRoundMedian": statistics.median(r["optimisticRetries"] for r in rounds),
        "fallbacksPerRoundMedian": statistics.median(r["fallbacks"] for r in rounds),
        "store": args.store,
    }
    target = ROOT / "docs" / "measurements" / args.out
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, indent=2))
    return 0 if summary["allInvariantsHold"] else 1


if __name__ == "__main__":
    sys.exit(main())
