"""Create the local secrets of the compose stack under deploy/secrets/ (docker phase D2).

Every value is random and generated here; existing files are kept. Nothing is printed and the
folder is git-ignored. Standard library plus the published binary (for the JWT key).
"""

from __future__ import annotations

import secrets
import string
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "deploy" / "secrets"
EXE = ".exe" if sys.platform == "win32" else ""


def _password() -> str:
    # SQL Server policy: 8+ characters from at least three classes.
    alphabet = string.ascii_letters + string.digits
    core = "".join(secrets.choice(alphabet) for _ in range(28))
    return f"Aa1-{core}"


def _write(name: str, text: str) -> None:
    path = OUT / name
    if path.exists():
        return
    path.write_text(text, encoding="utf-8", newline="\n")


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    mssql = OUT / "mssql.env"
    if not mssql.exists():
        password = _password()
        _write("mssql.env", f"MSSQL_SA_PASSWORD={password}\n")
        _write("api.env", "AFORO_DB_URL=Server=sqlserver,1433;Database=aforo;User Id=sa;"
                          f"Password={password};TrustServerCertificate=True;Encrypt=True\n")
    _write("webhook_key", secrets.token_hex(32))
    if not (OUT / "jwt.pem").exists():
        binary = ROOT / "bin" / "aforo" / f"aforo{EXE}"
        if not binary.exists():
            print("no build: run make build first (aforo keygen makes the JWT key)", file=sys.stderr)
            return 2
        pem = subprocess.run([str(binary), "keygen"], check=True, capture_output=True).stdout
        (OUT / "jwt.pem").write_bytes(pem)
    print(f"secrets ready in {OUT.relative_to(ROOT)} (values not shown)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
