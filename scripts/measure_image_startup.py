"""JIT vs ReadyToRun startup inside the Linux image, on SQL Server (docker phase D6).

Needs the compose stack's SQL Server running (`docker compose up -d --wait sqlserver`) and both
images built (`aforo-l02:docker-phase`, and `aforo-l02:jit` with `--build-arg READY_TO_RUN=false`).
Each variant starts five times in test mode, which drops and re-creates the database, applies the
migrations and loads the seed (the same work for both). "Ready" is the time from `docker run` to
the first 200 on /readyz; memory is `docker stats` after 50 /readyz requests. Writes
docs/measurements/image-startup.json. Standard library only.
"""

from __future__ import annotations

import json
import statistics
import subprocess
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PORT = 20292
NAME = "aforo-l02-startup"
VARIANTS = {"jit": "aforo-l02:jit", "ready-to-run": "aforo-l02:docker-phase"}


def docker(*args: str, check: bool = True) -> str:
    return subprocess.run(["docker", *args], check=check, capture_output=True, text=True).stdout.strip()


def ready(url: str, timeout: float = 120.0) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(url, timeout=2) as r:  # noqa: S310 - local measurement
                if r.status == 200:
                    return True
        except OSError:
            time.sleep(0.05)
    return False


def mib(text: str) -> float:
    value = text.split("/")[0].strip()
    for unit, factor in (("GiB", 1024.0), ("MiB", 1.0), ("KiB", 1 / 1024)):
        if value.endswith(unit):
            return round(float(value[: -len(unit)]) * factor, 1)
    return 0.0


def one(image: str) -> dict[str, float]:
    docker("rm", "-f", NAME, check=False)
    start = time.monotonic()
    docker("run", "-d", "--name", NAME, "--network", "aforo-l02_default", "-p", f"127.0.0.1:{PORT}:8080",
           "--env-file", str(ROOT / "deploy" / "secrets" / "api.env"),
           "-e", "AFORO_TEST_MODE=true", "-e", "AFORO_TEST_BIND_ANY=true",
           "-e", "AFORO_CLOCK_FIXED=2027-03-01T12:00:00Z", "--read-only", "--tmpfs", "/tmp", image)
    url = f"http://127.0.0.1:{PORT}"
    if not ready(url + "/readyz"):
        docker("rm", "-f", NAME, check=False)
        raise RuntimeError(f"{image} not ready")
    ready_ms = (time.monotonic() - start) * 1000
    for _ in range(50):
        try:
            urllib.request.urlopen(url + "/readyz", timeout=5).close()  # noqa: S310
        except OSError:
            pass
    memory = mib(docker("stats", "--no-stream", "--format", "{{.MemUsage}}", NAME))
    docker("rm", "-f", NAME, check=False)
    return {"readyMs": round(ready_ms, 1), "memoryMiB": memory}


def main() -> int:
    result: dict[str, object] = {"store": "SQL Server 2022 CU28-GDR1 (compose)", "runs": 5, "variants": {}}
    for variant, image in VARIANTS.items():
        runs = [one(image) for _ in range(5)]
        size = int(docker("image", "inspect", image, "--format", "{{.Size}}"))
        result["variants"][variant] = {  # type: ignore[index]
            "image": image, "imageBytes": size, "runs": runs,
            "readyMsMedian": statistics.median(r["readyMs"] for r in runs),
            "memoryMiBMedian": statistics.median(r["memoryMiB"] for r in runs),
        }
    out = ROOT / "docs" / "measurements" / "image-startup.json"
    out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
