"""Publish variants and measure them (sheet section 11 and ADR 0003: JIT vs ReadyToRun vs AOT).

For each variant: publish into artifacts/<variant>/, then start it five times in test mode on a
fresh database and record the time until /readyz answers 200, the working set after a short
warm-up request burst, and the size of the published folder. Writes docs/measurements/startup.json.
Native AOT is attempted; its publish warnings are counted (u710) and a failure is recorded, not
hidden. Standard library only.
"""

from __future__ import annotations

import json
import os
import shutil
import statistics
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from tools import env as tool_env, find  # noqa: E402

EXE = ".exe" if os.name == "nt" else ""
RID = "win-x64" if os.name == "nt" else "linux-x64"
PORT = 20290
VARIANTS = {
    "jit": [],
    "jit-rid": ["-r", RID, "--self-contained", "false"],  # same RID as ReadyToRun: isolates the precompilation
    "readytorun": ["-r", RID, "--self-contained", "false", "-p:PublishReadyToRun=true"],
    # Trimming and AOT surface IL2026/IL3050 warnings; they are counted, not hidden (u710).
    "readytorun-trimmed": ["-r", RID, "--self-contained", "true", "-p:PublishReadyToRun=true",
                           "-p:PublishTrimmed=true", "-p:TreatWarningsAsErrors=false"],
    "aot": ["-r", RID, "-p:PublishAot=true", "-p:TreatWarningsAsErrors=false"],
}
VSWHERE = Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Microsoft Visual Studio" / "Installer"


def folder_mb(path: Path) -> float:
    return round(sum(f.stat().st_size for f in path.rglob("*") if f.is_file()) / 1e6, 1)


def working_set_mb(pid: int) -> float | None:
    if os.name != "nt":
        status = Path(f"/proc/{pid}/status")
        for line in status.read_text().splitlines() if status.exists() else []:
            if line.startswith("VmRSS:"):
                return round(int(line.split()[1]) / 1024, 1)
        return None
    out = subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-Process -Id {pid}).WorkingSet64"],
                         capture_output=True, text=True, check=False).stdout.strip()
    return round(int(out) / 1e6, 1) if out.isdigit() else None


def login_status() -> int:
    body = json.dumps({"email": "ava@aforo.example", "password": "Aforo-Demo-2027!"}).encode()
    req = urllib.request.Request(f"http://127.0.0.1:{PORT}/api/v1/auth/login", data=body,
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:  # noqa: S310
            return r.status
    except urllib.error.HTTPError as e:
        return e.code


def start_once(binary: Path) -> tuple[float, float | None, int]:
    db = ROOT / "reports" / "measure.db"
    for suffix in ("", "-wal", "-shm"):
        Path(f"{db}{suffix}").unlink(missing_ok=True)
    env = {**tool_env(), "AFORO_TEST_MODE": "true", "AFORO_ADDR": "127.0.0.1", "AFORO_PORT": str(PORT),
           "AFORO_DB_URL": str(db), "AFORO_CLOCK_FIXED": "2027-03-01T12:00:00Z"}
    t0 = time.perf_counter()
    proc = subprocess.Popen([str(binary)], cwd=binary.parent, env=env, stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL)
    try:
        while True:
            if proc.poll() is not None:
                raise RuntimeError(f"{binary} exited with {proc.returncode}")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/readyz", timeout=1) as r:  # noqa: S310
                    if r.status == 200:
                        break
            except OSError:
                time.sleep(0.02)
        ready = time.perf_counter() - t0
        for _ in range(50):  # a small warm-up so the working set includes the request path
            try:
                urllib.request.urlopen(f"http://127.0.0.1:{PORT}/openapi.json", timeout=5).read()  # noqa: S310
            except OSError:
                pass
        return ready, working_set_mb(proc.pid), login_status()
    finally:
        proc.terminate()
        proc.wait(timeout=20)


def main() -> int:
    dotnet = find("dotnet")
    if dotnet is None:
        print("dotnet not found", file=sys.stderr)
        return 2
    results: dict[str, object] = {"rid": RID, "runs": 5}
    for name, extra in VARIANTS.items():
        out = ROOT / "artifacts" / name
        shutil.rmtree(out, ignore_errors=True)
        cmd = [dotnet, "publish", "src/Aforo.Api", "-c", "Release", "-o", str(out), *extra]
        print("$", " ".join(cmd), flush=True)
        env = tool_env()
        if VSWHERE.exists():  # the AOT linker locates MSVC through vswhere
            env["PATH"] = str(VSWHERE) + os.pathsep + env["PATH"]
        pub = subprocess.run(cmd, cwd=ROOT, env=env, capture_output=True, text=True,
                             encoding="utf-8", errors="replace", check=False)
        warnings = sorted({line.split(": warning ")[1].split(":")[0] for line in pub.stdout.splitlines()
                           if ": warning " in line})
        distinct = {line.split(" [")[0] for line in pub.stdout.splitlines() if ": warning " in line}
        entry: dict[str, object] = {"publishOk": pub.returncode == 0, "warningCodes": warnings,
                                    "warnings": len(distinct)}
        binary = out / f"aforo{EXE}"
        if pub.returncode == 0 and binary.exists():
            entry["sizeMB"] = folder_mb(out)
            entry["sizeWithoutSymbolsMB"] = round(sum(f.stat().st_size for f in out.rglob("*")
                                                      if f.is_file() and f.suffix != ".pdb") / 1e6, 1)
            try:
                samples = [start_once(binary) for _ in range(5)]
                entry["readyMsMedian"] = round(statistics.median(s[0] for s in samples) * 1000)
                entry["readyMsAll"] = [round(s[0] * 1000) for s in samples]
                sets = [s[1] for s in samples if s[1] is not None]
                entry["workingSetMBMedian"] = statistics.median(sets) if sets else None
                entry["loginStatus"] = sorted({s[2] for s in samples})
            except (RuntimeError, OSError) as exc:
                entry["runError"] = str(exc)
        else:
            entry["publishTail"] = [l for l in pub.stdout.splitlines() if " error " in l][:5]
        results[name] = entry
        print(name, json.dumps(entry), flush=True)
    target = ROOT / "docs" / "measurements" / "startup.json"
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
