"""Builds the Smart Track V2 INTERNAL FAKE DEMO package from one committed revision.

INTERNAL FAKE DEMO - NOT PRODUCTION READY.

    python -I -B packaging/fakedemo/build_package.py --repo . --commit <sha> --version 0.1.0 \
        --channel release --out C:\\Dev\\SmartTrackV2-FakeDemo-Releases

Everything comes from `git archive <commit>`: the application source AND this
packaging folder (templates, dependency lock). Uncommitted work can never enter
the package, and the package can be rebuilt from the commit alone. The
repository's working tree, index and refs are never modified.

- channel `release`: the working tree must be clean and HEAD must be the
  commit, so the package is exactly what was reviewed and committed.
- channel `candidate`: a pre-release build. `--packaging-from-worktree` takes
  the packaging folder from the working tree instead of the commit (only for
  rehearsing an uncommitted packaging change; recorded in the manifest).

Output: <out>\\<package name>\\ (the unpacked package), <package name>.zip and
<package name>.zip.sha256. Nothing that already exists is ever overwritten or
deleted: the build stops instead.

- Client: published self-contained for win-x64 with the repository's own .NET
  SDK; appsettings.Development.json (the developer backend URL) is removed, so
  the bare exe fails closed and only Start-DEMO configures it.
- Backend: app/, migrations/ (0001-0008), alembic.ini, requirements.txt. Tests,
  including the destructive tests/fake_backend_server.py fixture, are not copied.
- Wheels: downloaded for CPython 3.12 win_amd64 and checked against the
  committed hash lock (requirements-demo.lock.txt) before they are packaged.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
PACKAGING_REL = "packaging/fakedemo"
MARKER = "SMARTTRACK_V2_INTERNAL_FAKE_DEMO"
TEMPLATE_LABEL = "INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY"
TEMPLATE_LABEL_DOCS = "INTERNAL FAKE DEMO — CANDIDATE — NOT PRODUCTION READY"
BACKEND_ITEMS = ("app", "migrations", "alembic.ini", "requirements.txt")
TEXT_CRLF = {".ps1", ".cmd"}
TEXT_LF = {".py", ".json", ".md", ".txt", ".ini", ".mako"}


def run(command: list[str], **kwargs) -> str:
    result = subprocess.run(command, check=True, capture_output=True, text=True, encoding="utf-8", errors="replace", **kwargs)
    return result.stdout


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def stop(message: str) -> None:
    sys.exit(f"STOP: {message}")


def label_for(channel: str, version: str) -> tuple[str, str]:
    middle = "CANDIDATE" if channel == "candidate" else f"RELEASE {version}"
    return f"INTERNAL FAKE DEMO - {middle} - NOT PRODUCTION READY", f"INTERNAL FAKE DEMO — {middle} — NOT PRODUCTION READY"


def prepare_template(template: Path, root: Path, label: str, label_docs: str) -> None:
    """Copies the templates; the label is the only text that differs between channels."""
    shutil.copytree(template, root, dirs_exist_ok=True, ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
    for path in root.rglob("*"):
        if not path.is_file() or path.parts[len(root.parts)] in {"client", "wheels", "backend"}:
            continue
        if path.suffix in TEXT_CRLF or path.suffix in TEXT_LF:
            text = path.read_bytes().decode("utf-8").replace("\r\n", "\n")
            text = text.replace(TEMPLATE_LABEL, label).replace(TEMPLATE_LABEL_DOCS, label_docs)
            if path.suffix in TEXT_CRLF:
                text = text.replace("\n", "\r\n")
            path.write_bytes(text.encode("utf-8"))


def write_zip(root: Path, zip_path: Path) -> None:
    files = sorted(p for p in root.rglob("*") if p.is_file())
    with zipfile.ZipFile(zip_path, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        for path in files:
            info = zipfile.ZipInfo(f"{root.name}/{path.relative_to(root).as_posix()}", date_time=(2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            archive.writestr(info, path.read_bytes())


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--channel", required=True, choices=["candidate", "release"])
    parser.add_argument("--out", required=True, type=Path, help="parent folder; the package folder and ZIP are created inside it")
    parser.add_argument("--packaging-from-worktree", action="store_true")
    args = parser.parse_args()

    if not re.fullmatch(r"\d+\.\d+\.\d+", args.version):
        stop("--version must look like 0.1.0")
    if args.channel == "release" and args.packaging_from_worktree:
        stop("a release takes its packaging from the commit, never from the working tree")
    repo, out_parent = args.repo.resolve(), args.out.resolve()
    git = ["git", "-C", str(repo)]
    head = run(git + ["rev-parse", "HEAD"]).strip()
    commit = run(git + ["rev-parse", "--verify", args.commit + "^{commit}"]).strip()
    if head != commit:
        stop(f"repository HEAD {head} is not the requested commit {commit}")
    dirty = [line for line in run(git + ["status", "--porcelain"]).splitlines() if line.strip()]
    if args.channel == "release" and dirty:
        stop("a release needs a clean working tree (commit or stash first): " + "; ".join(dirty[:5]))
    if repo == out_parent or repo in out_parent.parents:
        stop("the output must be outside the repository")

    label, label_docs = label_for(args.channel, args.version)
    suffix = "" if args.channel == "release" else "-candidate"
    name = f"SmartTrackV2-FakeDemo-{args.version}{suffix}-{commit[:7]}"
    root = out_parent / name
    zip_path = out_parent / f"{name}.zip"
    for existing in (root, zip_path, Path(str(zip_path) + ".sha256")):
        if existing.exists():
            stop(f"{existing} already exists; nothing is overwritten (choose another version or folder)")

    dotnet = repo / ".dotnet" / "dotnet.exe"
    pip_python = repo / "backend" / ".venv" / "Scripts" / "python.exe"
    with tempfile.TemporaryDirectory(prefix="stv2-fakedemo-build-") as temporary:
        work = Path(temporary)
        archive = work / "src.tar"
        run(git + ["archive", "--format=tar", "-o", str(archive), commit])
        source = work / "src"
        with tarfile.open(archive) as tar:
            tar.extractall(source, filter="data")
        packaging = HERE if args.packaging_from_worktree else source / PACKAGING_REL
        if not (packaging / "template").is_dir() or not (packaging / "requirements-demo.lock.txt").is_file():
            stop(f"the commit has no {PACKAGING_REL} (use --channel candidate --packaging-from-worktree only to rehearse)")
        lock = packaging / "requirements-demo.lock.txt"

        out_parent.mkdir(parents=True, exist_ok=True)
        root.mkdir()
        # --- client -----------------------------------------------------------
        env = {**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"}
        run([str(dotnet), "publish", str(source / "client/SmartTrack.Client/SmartTrack.Client.csproj"),
             "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=false",
             "-p:DebugType=none", "-p:ContinuousIntegrationBuild=true", "-o", str(root / "client")], env=env)
        (root / "client" / "appsettings.Development.json").unlink()
        # --- backend ----------------------------------------------------------
        (root / "backend").mkdir()
        for item in BACKEND_ITEMS:
            src = source / "backend" / item
            if src.is_dir():
                shutil.copytree(src, root / "backend" / item, ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
            else:
                shutil.copy2(src, root / "backend" / item)
        # --- wheels, verified against the committed hash lock -----------------
        run([str(pip_python), "-m", "pip", "download", "-r", str(lock), "--require-hashes", "--no-deps",
             "-d", str(root / "wheels"), "--only-binary=:all:", "--platform", "win_amd64", "--python-version", "3.12",
             "--implementation", "cp", "--abi", "cp312", "--disable-pip-version-check", "-q"])
        expected = set(re.findall(r"--hash=sha256:([0-9a-f]{64})", lock.read_text(encoding="utf-8")))
        actual = {sha256(w) for w in (root / "wheels").glob("*.whl")}
        if actual != expected:
            stop("the downloaded wheels do not match the committed hash lock")
        shutil.copy2(lock, root / "backend" / "requirements-demo.lock.txt")
        # --- scripts, demo tools, docs ----------------------------------------
        prepare_template(packaging / "template", root, label, label_docs)
        packaging_tree = run(git + ["rev-parse", f"{commit}:{PACKAGING_REL}"]).strip() if not args.packaging_from_worktree else None

    # --- checksums and manifest -----------------------------------------------
    files = sorted(p for p in root.rglob("*") if p.is_file() and p.name not in {"SHA256SUMS.txt", "RELEASE_MANIFEST.json"})
    sums = [f"{sha256(p)}  {p.relative_to(root).as_posix()}" for p in files]
    # newline="\n": LF line endings, so the standard `sha256sum -c` can read the checksum files.
    (root / "SHA256SUMS.txt").write_text("\n".join(sums) + "\n", encoding="utf-8", newline="\n")
    manifest = {
        "marker": MARKER,
        "label": label,
        "package": name,
        "candidate_id": name,
        "version": args.version,
        "channel": args.channel,
        "status": ("RELEASE of the internal Fake DEMO - not production ready" if args.channel == "release"
                   else "CANDIDATE - not validated - Owner manual verification required before any release"),
        "built_at_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "source": {
            "repository": "SmartTrackV2 (local, no remote)",
            "commit": commit,
            "build_input": "git archive of the commit; uncommitted working-tree changes are excluded",
            "packaging": (f"{PACKAGING_REL} at the commit (tree {packaging_tree})" if packaging_tree
                          else f"{PACKAGING_REL} from the WORKING TREE (uncommitted) - rehearsal only"),
            "working_tree_changes_at_build_excluded": dirty,
        },
        "components": {
            "client": {"path": "client/", "framework": "net10.0-windows", "runtime": "win-x64", "self_contained": True,
                       "configuration": "Release", "sdk": run([str(dotnet), "--version"]).strip(),
                       "removed": ["appsettings.Development.json (developer backend URL; Demo settings come from Start-DEMO only)"]},
            "backend": {"path": "backend/", "items": list(BACKEND_ITEMS), "migrations": "0001-0008 (head 0008)",
                        "python": "CPython 3.12 x64", "lock": "backend/requirements-demo.lock.txt",
                        "excluded": ["backend/tests (including the destructive tests/fake_backend_server.py fixture)"]},
            "wheels": {"path": "wheels/", "count": len(list((root / "wheels").glob("*.whl")))},
            "demo_tools": {"path": "demo/", "seed": "demo/seed_data.json (approved synthetic data only)"},
            "scripts": ["Setup-DEMO.cmd", "Start-DEMO.cmd", "Stop-DEMO.cmd", "Reset-DEMO.cmd", "Verify-DEMO.cmd"],
        },
        "demo_identity": {"database": "smarttrack_fakedemo", "role": "smarttrack_fakedemo_user (non-superuser)",
                          "db_host": "127.0.0.1", "backend": "http://127.0.0.1:18080 (Fake-only)",
                          "state_folder": "%LOCALAPPDATA%\\SmartTrackV2-FakeDemo (outside the package)"},
        "hardware": "FakeCamera and FakePLC only. No real Camera/PLC adapter exists in the source; none is configured.",
        "unresolved_risks": [
            "SmartTrack.Client.exe 0xC0000005 (access violation) crash observed during earlier UI Automation; root cause UNKNOWN; NOT fixed.",
        ],
        "checksums": {"algorithm": "SHA-256", "file": "SHA256SUMS.txt", "files_listed": len(sums),
                      "sha256sums_txt_sha256": sha256(root / "SHA256SUMS.txt"),
                      "total_bytes": sum(p.stat().st_size for p in files)},
    }
    (root / "RELEASE_MANIFEST.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")

    write_zip(root, zip_path)
    zip_digest = sha256(zip_path)
    Path(str(zip_path) + ".sha256").write_text(f"{zip_digest}  {zip_path.name}\n", encoding="utf-8", newline="\n")
    print(f"OK {name}: {root} ({len(sums)} files); {zip_path.name} sha256 {zip_digest}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
