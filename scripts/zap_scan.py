"""Authenticated OWASP ZAP API scan of the production-like compose stack (docker phase D4).

Needs the stack up without test mode (`docker compose up -d --wait`). Registers a fresh user
through the API, logs in, creates one organization, then runs `zap-api-scan.py` from the compose
network against /openapi.json with the Bearer header added by ZAP's replacer. The token goes to a
config file in a temporary folder (never printed, never in the repo). Writes the alert counts to
docs/measurements/zap-<date>.json. Standard library only.

    python scripts/zap_scan.py
"""

from __future__ import annotations

import datetime as dt
import json
import secrets
import subprocess
import sys
import tempfile
import urllib.request
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ZAP = "zaproxy/zap-stable:2.17.1@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c"
BASE = "http://127.0.0.1:20280"
RISK = {"3": "high", "2": "medium", "1": "low", "0": "informational"}


def call(method: str, path: str, body: dict[str, object], token: str | None = None) -> dict[str, object]:
    req = urllib.request.Request(BASE + path, method=method, data=json.dumps(body).encode(),  # noqa: S310 - loopback
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    with urllib.request.urlopen(req, timeout=30) as res:  # noqa: S310 - loopback
        return json.loads(res.read() or b"{}")


def main() -> int:
    email = f"zap-{secrets.token_hex(4)}@example.test"
    password = "Zap-" + secrets.token_urlsafe(18)
    call("POST", "/api/v1/auth/register", {"email": email, "password": password, "displayName": "ZAP scan"})
    token = str(call("POST", "/api/v1/auth/login", {"email": email, "password": password})["accessToken"])
    call("POST", "/api/v1/orgs", {"name": "ZAP org", "slug": f"zap-{secrets.token_hex(4)}"}, token)
    with tempfile.TemporaryDirectory(prefix="l02-zap-") as tmp:
        wrk = Path(tmp)
        (wrk / "auth.prop").write_text(
            "replacer.full_list(0).description=auth\nreplacer.full_list(0).enabled=true\n"
            "replacer.full_list(0).matchtype=REQ_HEADER\nreplacer.full_list(0).matchstr=Authorization\n"
            f"replacer.full_list(0).regex=false\nreplacer.full_list(0).replacement=Bearer {token}\n", encoding="utf-8")
        res = subprocess.run(["docker", "run", "--rm", "--memory", "2g", "--network", "aforo-l02_default", "-u", "root",
                              "-v", f"{wrk.resolve().as_posix()}:/zap/wrk:rw", ZAP, "zap-api-scan.py",
                              "-t", "http://api:8080/openapi.json", "-f", "openapi", "-O", "http://api:8080",
                              "-J", "zap.json", "-z", "-configfile /zap/wrk/auth.prop"],
                             capture_output=True, text=True, check=False)
        summary = [ln for ln in res.stdout.splitlines() if ln.startswith(("FAIL-NEW", "WARN-NEW", "Total of"))]
        report = json.loads((wrk / "zap.json").read_text(encoding="utf-8"))
    counts: Counter[str] = Counter()
    alerts = []
    for site in report.get("site", []):
        for a in site.get("alerts", []):
            counts[RISK[a["riskcode"]]] += 1
            alerts.append({"pluginId": a["pluginid"], "name": a["name"], "risk": RISK[a["riskcode"]], "instances": int(a["count"])})
    out = {"schema": "aforo-measure.v1", "what": "ZAP 2.17.1 API scan, authenticated, production-like compose stack",
           "date": dt.date.today().isoformat(), "exit": res.returncode, "summary": summary,
           "alerts": {k: counts.get(k, 0) for k in ("high", "medium", "low", "informational")},
           "list": sorted(alerts, key=lambda a: (a["risk"], a["pluginId"]))}
    path = ROOT / "docs" / "measurements" / f"zap-{out['date']}.json"
    path.write_text(json.dumps(out, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(json.dumps({"alerts": out["alerts"], "summary": summary}))
    return 0


if __name__ == "__main__":
    sys.exit(main())
