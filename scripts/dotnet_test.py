"""Unit and integration tests with coverlet (sheet §7: line coverage >= 85 %).

Runs both test projects under Microsoft.Testing.Platform with coverlet.MTP, writes JUnit
reports to reports/dotnet/, merges the two Cobertura files line by line (a line counts as
covered when any project hits it) and fails below the threshold. Standard library only.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET  # parses coverlet's own Cobertura output only
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from tools import env as tool_env, find  # noqa: E402

PROJECTS = ["Aforo.UnitTests", "Aforo.IntegrationTests"]
OUT = ROOT / "reports" / "dotnet"


def run_project(dotnet: str, name: str) -> int:
    results = OUT / name
    shutil.rmtree(results, ignore_errors=True)
    cmd = [dotnet, "test", "--project", f"tests/{name}", "-c", "Release",
           "--results-directory", str(results),
           "--coverlet", "--coverlet-output-format", "cobertura",
           # Own assemblies only: Testcontainers (D1) ships Docker.DotNet with symbols.
           "--coverlet-include", "[aforo]*", "--coverlet-include", "[Aforo.*]*",
           "--coverlet-exclude-by-file", "**/obj/**",
           # Generated SQL Server migrations: only `make test-sqlserver` (Docker) runs them (D1).
           "--coverlet-exclude-by-file", "**/Migrations/SqlServer/**",
           "--report-xunit-junit", "--report-xunit-junit-filename", f"{name}.junit.xml"]
    print("$", " ".join(cmd), flush=True)
    return subprocess.run(cmd, cwd=ROOT, env=tool_env(), check=False).returncode


def merged_coverage() -> tuple[float, dict[str, tuple[int, int]]]:
    lines: dict[tuple[str, int], bool] = {}
    for report in OUT.glob("*/**/*.cobertura*.xml"):
        root = ET.parse(report).getroot()
        for cls in root.iter("class"):
            name = cls.get("filename", "").replace("\\", "/")
            for line in cls.iter("line"):
                key = (name, int(line.get("number", 0)))
                lines[key] = lines.get(key, False) or int(line.get("hits", 0)) > 0
    per_file: dict[str, tuple[int, int]] = {}
    for (name, _), hit in lines.items():
        covered, total = per_file.get(name, (0, 0))
        per_file[name] = (covered + int(hit), total + 1)
    covered = sum(c for c, _ in per_file.values())
    total = sum(t for _, t in per_file.values())
    return (100.0 * covered / total if total else 0.0), per_file


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--threshold", type=float, default=85.0)
    args = parser.parse_args()
    dotnet = find("dotnet")
    if dotnet is None:
        print("dotnet not found", file=sys.stderr)
        return 2
    OUT.mkdir(parents=True, exist_ok=True)
    codes = [run_project(dotnet, name) for name in PROJECTS]
    for junit in OUT.glob("*/**/*.junit.xml"):
        shutil.copy2(junit, OUT / junit.name)
    percent, per_file = merged_coverage()
    worst = sorted(per_file.items(), key=lambda kv: kv[1][0] / kv[1][1])[:5]
    summary = {"lineCoverage": round(percent, 2), "threshold": args.threshold,
               "lowest": {k: f"{c}/{t}" for k, (c, t) in worst}}
    (OUT / "coverage.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, indent=2))
    if any(codes):
        return 1
    if percent < args.threshold:
        print(f"line coverage {percent:.2f} % is below {args.threshold} %", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
