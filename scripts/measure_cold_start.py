"""Cold-start latency with and without the readiness warm-up (ADR 0008).

Each run takes the test-mode compose stack down (volumes too), brings it up with
`AFORO_WARMUP=<on|off>` and `up -d --wait` (the healthcheck reads /readyz), then hits it straight
at RATE with the same k6 read mix as the max-RPS search (bench/k6-mix.js, 20 s, k6 in a container
on the compose network with 512 MiB). Variants alternate (off, on, off, on, ...) so drift on a
shared laptop hits both. Also records the time from `up` to healthy and the API's RestartCount
(E024). Writes docs/measurements/cold-start.json. Needs the image built and the secrets
(scripts/compose_secrets.py). Standard library only.

    python scripts/measure_cold_start.py --runs 3 --rate 1750
    python scripts/measure_cold_start.py --dry-run     # print the commands only
"""

from __future__ import annotations

import argparse
import json
import os
import statistics
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
K6 = "grafana/k6:1.8.3@sha256:2cd9cd09e4119340a122aaf06f30cf3009c19db23b87954909fba0d3eda58e08"
COMPOSE = ["docker", "compose", "-f", "compose.yaml", "-f", "compose.test.yaml"]
NETWORK = "aforo-l02_default"


def run(cmd: list[str], dry: bool, env: dict[str, str] | None = None, stdin: Path | None = None) -> str:
    if dry:
        print(("AFORO_WARMUP=" + env["AFORO_WARMUP"] + " " if env and "AFORO_WARMUP" in env else "") + " ".join(cmd)
              + (f" < {stdin.name}" if stdin else ""))
        return ""
    with open(stdin, "rb") if stdin else open(os.devnull, "rb") as fin:
        res = subprocess.run(cmd, cwd=ROOT, env={**os.environ, **(env or {})}, stdin=fin, capture_output=True, check=False)
    if res.returncode != 0 and cmd[:2] != ["docker", "inspect"]:
        # k6 exits non-zero when a threshold fails; there are none, so any failure is real.
        raise RuntimeError(f"{' '.join(cmd[:4])}... exit {res.returncode}: {res.stderr.decode(errors='replace')[-800:]}")
    return res.stdout.decode(errors="replace").strip()


def one(warmup: bool, rate: int, prefix: str, out_dir: Path, dry: bool) -> dict[str, object]:
    env = {"AFORO_WARMUP": "true" if warmup else "false", "MSYS_NO_PATHCONV": "1"}
    run([*COMPOSE, "down", "-v"], dry, env)
    start = time.monotonic()
    run([*COMPOSE, "up", "-d", "--wait"], dry, env)
    healthy_s = round(time.monotonic() - start, 1)
    summary = out_dir / f"{prefix}.json"
    run(["docker", "run", "--rm", "-i", "--memory", "512m", "--network", NETWORK,
         "-v", f"{out_dir.resolve().as_posix()}:/out", "-e", f"RATE={rate}", "-e", f"PREFIX={prefix}",
         K6, "run", "--quiet", "--summary-export", f"/out/{prefix}.json", "-"], dry, env, stdin=ROOT / "bench" / "k6-mix.js")
    restarts = run(["docker", "inspect", "-f", "{{.RestartCount}}", "aforo-l02-api-1"], dry)
    if dry:
        return {}
    m = json.loads(summary.read_text(encoding="utf-8"))["metrics"]
    d = m["http_req_duration"]
    checks = m["checks"]
    return {
        "warmup": warmup, "rate": rate, "upToHealthyS": healthy_s,
        "p50Ms": round(d["med"], 1), "p95Ms": round(d["p(95)"], 1), "p99Ms": round(d["p(99)"], 1), "maxMs": round(d["max"], 1),
        "iterations": int(m["iterations"]["count"]),
        "droppedIterations": int(m.get("dropped_iterations", {}).get("count", 0)),
        "failedChecks": int(checks.get("fails", 0)), "apiRestarts": int(restarts or 0),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--runs", type=int, default=3, help="runs per variant")
    ap.add_argument("--rate", type=int, default=1750)
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--out", default=str(ROOT / "docs" / "measurements" / "cold-start.json"))
    a = ap.parse_args()
    results: list[dict[str, object]] = []
    with tempfile.TemporaryDirectory(prefix="l02-cold-") as tmp:
        for i in range(a.runs):
            for warmup in (False, True):
                r = one(warmup, a.rate, f"cold{i}{'w' if warmup else 'c'}{int(time.time())}", Path(tmp), a.dry_run)
                if r:
                    print(json.dumps(r), flush=True)
                    results.append(r)
    if a.dry_run:
        return 0
    def med(on: bool, key: str) -> float:
        return statistics.median(float(r[key]) for r in results if r["warmup"] is on)
    doc = {
        "schema": "aforo-measure.v1",
        "what": "cold-start latency: stack down -v, up --wait, then straight at RATE (bench/k6-mix.js, 20 s)",
        "adr": "0008",
        "runs": results,
        "median": {v: {k: med(on, k) for k in ("upToHealthyS", "p50Ms", "p95Ms", "p99Ms", "droppedIterations")}
                   for v, on in (("off", False), ("on", True))},
    }
    Path(a.out).write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(doc["median"]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
