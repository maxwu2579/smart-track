"""Owner PC only: never write the password to a file or chat; input is not echoed."""
import argparse
import getpass
import json
import re
import sys
from pathlib import Path

_REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(_REPO / "backend"))
from app.domain import accounts  # noqa: E402

_TARGET = _REPO / "backend" / "app" / "domain" / "builtin_super.py"
_FORMAT = re.compile(
    r"\A(# Generated only by tools/make_super_hash\.py on the Owner's PC; do not edit by hand\.\n"
    r"# Only the PBKDF2 hash is stored, never the password\.\n)"
    r"BUILTIN_SUPER_USERNAME = \"[A-Za-z][A-Za-z0-9_.-]{0,63}\"\n"
    r"BUILTIN_SUPER_PASSWORD_HASH: str \| None = (?:None|\"pbkdf2_sha256\$[0-9]+\$[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]+\")\n\Z"
)


def rewrite_contents(source: str, username: str, password_hash: str) -> str:
    """Return the replacement content only for the exact expected target format."""
    match = _FORMAT.fullmatch(source)
    if match is None or not accounts.valid_username(username):
        raise ValueError("Built-in SUPER target has an unexpected format or username.")
    candidate = (match.group(1) + f"BUILTIN_SUPER_USERNAME = {json.dumps(username)}\n"
                 + f"BUILTIN_SUPER_PASSWORD_HASH: str | None = {json.dumps(password_hash)}\n")
    if _FORMAT.fullmatch(candidate) is None:
        raise ValueError("Built-in SUPER hash has an unexpected format.")
    return candidate


def main() -> int:
    parser = argparse.ArgumentParser(description="Configure the built-in SUPER hash on the Owner's PC.")
    parser.add_argument("--username", default="super")
    args = parser.parse_args()
    if not accounts.valid_username(args.username):
        print("Invalid username.", file=sys.stderr)
        return 2
    first = getpass.getpass("Password: ")
    second = getpass.getpass("Repeat password: ")
    if first != second:
        print("The entries do not match.", file=sys.stderr)
        return 2
    if len(first) < 16 or not accounts.valid_password(first):
        print("Use a longer random password (16–128 characters).", file=sys.stderr)
        return 2
    source = _TARGET.read_text(encoding="utf-8")
    try:
        replacement = rewrite_contents(source, args.username, accounts.hash_password(first))
    except ValueError:
        print("Built-in SUPER target has an unexpected format.", file=sys.stderr)
        return 2
    _TARGET.write_text(replacement, encoding="utf-8", newline="\n")
    print("Built-in SUPER updated. Rebuild the package to use it. Sites that already have a SUPER keep their current password.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
