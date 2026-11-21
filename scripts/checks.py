"""Small CI checks that need a little logic: policy report, vulnerable packages, mutation run.

Usage:
  python scripts/checks.py policies   # bin/aforo policies must report 0 gaps and match docs/
  python scripts/checks.py vulns      # dotnet list package --vulnerable, JSON, any hit fails
  python scripts/checks.py mutation   # Stryker.NET on Aforo.Domain (break threshold 70 %)

Standard library only.
"""

from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from tools import env as tool_env, find  # noqa: E402

EXE = ".exe" if sys.platform == "win32" else ""


def policies() -> int:
    binary = ROOT / "bin" / "aforo" / f"aforo{EXE}"
    out = subprocess.run([str(binary), "policies"], cwd=ROOT, env=tool_env(), capture_output=True,
                         text=True, encoding="utf-8", check=False)
    committed = (ROOT / "docs" / "endpoint-policies.md").read_text(encoding="utf-8")
    if out.returncode != 0:
        print(out.stdout + out.stderr)
        print(f"policy report: {out.returncode} gap(s)", file=sys.stderr)
        return 1
    if out.stdout.replace("\r\n", "\n") != committed.replace("\r\n", "\n"):
        print("docs/endpoint-policies.md is stale: run bin/aforo/aforo policies > docs/endpoint-policies.md",
              file=sys.stderr)
        return 1
    print("policy report: 0 gaps, docs up to date")
    return 0


def vulns() -> int:
    dotnet = find("dotnet") or "dotnet"
    out = subprocess.run([dotnet, "list", "Aforo.slnx", "package", "--vulnerable", "--include-transitive",
                          "--format", "json"], cwd=ROOT, env=tool_env(), capture_output=True, text=True,
                         encoding="utf-8", check=False)
    if out.returncode != 0:
        print(out.stdout + out.stderr, file=sys.stderr)
        return 1
    report = json.loads(out.stdout)
    hits = [(p["path"], pkg["id"], pkg.get("resolvedVersion"))
            for p in report.get("projects", [])
            for fw in p.get("frameworks", [])
            for kind in ("topLevelPackages", "transitivePackages")
            for pkg in fw.get(kind, [])]
    for path, pkg, version in hits:
        print(f"VULNERABLE {pkg} {version} in {Path(path).name}")
    print(f"vulnerable packages: {len(hits)}")
    return 1 if hits else 0


def mutation() -> int:
    dotnet = find("dotnet")
    if dotnet is None:
        print("dotnet not found", file=sys.stderr)
        return 2
    sdk = sorted((Path(dotnet).parent / "sdk").glob("10.*/MSBuild.dll"))
    # Stryker's project analysis otherwise picks a Visual Studio MSBuild that cannot see this SDK.
    extra = ["--msbuild-path", str(sdk[-1])] if sdk else []
    subprocess.run([dotnet, "tool", "restore"], cwd=ROOT, env=tool_env(), check=True)
    return subprocess.run([dotnet, "tool", "run", "dotnet-stryker", "--config-file", str(ROOT / "stryker-config.json"),
                           "--output", str(ROOT / "reports" / "stryker"), *extra],
                          cwd=ROOT / "tests" / "Aforo.UnitTests", env=tool_env(), check=False).returncode


def main() -> int:
    checks = {"policies": policies, "vulns": vulns, "mutation": mutation}
    if len(sys.argv) != 2 or sys.argv[1] not in checks:
        print(__doc__, file=sys.stderr)
        return 2
    return checks[sys.argv[1]]()


if __name__ == "__main__":
    sys.exit(main())
