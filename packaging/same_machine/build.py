"""Builds the same-machine delivery package (backend + client + launcher), source-free. Never overwrites output.

    <build-venv python> build.py <new-output-directory> <new-work-directory>

The build Python must have backend/requirements.txt and PyInstaller installed, and the
same minor version as the frozen backend (the migrations are shipped as .pyc only).

The package holds no source, symbols, developer settings, instance file, DPAPI file,
password, station credential or data: every installation is set up on the customer's
computer with Setup-SmartTrack.ps1.
"""

import ast
import hashlib
import json
import os
import py_compile
import shutil
import subprocess
import sys
import zipfile
from datetime import UTC, datetime
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
LAUNCHER = REPO / "deploy" / "same-machine"
VERSION = "0.11.0-sm"

# Alembic reads compiled migrations only (no migration source in the package).
ALEMBIC_INI = """[alembic]
script_location = %(here)s/migrations
sourceless = true
path_separator = os
"""

CMD_WRAPPERS = {
    "Setup-SmartTrack.cmd": ("Setup-SmartTrack.ps1", ""),
    "Start-SmartTrack.cmd": ("Start-SmartTrack.ps1", ""),
    "Stop-SmartTrack.cmd": ("Stop-SmartTrack.ps1", ""),
    "Manage-SmartTrack.cmd": ("Manage-SmartTrack.ps1", ""),
    "Collect-SmartTrackDiagnostics.cmd": ("Collect-SmartTrackDiagnostics.ps1", ""),
    # The production launcher supplies its per-start approval; acceptance still requires explicit switches.
    "Start-Production.cmd": ("Start-SmartTrack.ps1", "-Kind production"),
    "Stop-Production.cmd": ("Stop-SmartTrack.ps1", "-Kind production"),
    "Start-Acceptance.cmd": ("Start-SmartTrack.ps1", "-Kind acceptance"),
    "Stop-Acceptance.cmd": ("Stop-SmartTrack.ps1", "-Kind acceptance"),
}


def run(*args: object, **kwargs: object) -> None:
    subprocess.run([str(a) for a in args], cwd=REPO, check=True, **kwargs)  # type: ignore[arg-type]


def compile_migrations(target: Path) -> None:
    source = REPO / "backend" / "migrations"
    for py in [source / "env.py", *sorted((source / "versions").glob("*.py"))]:
        out = target / py.relative_to(source).with_suffix(".pyc")
        out.parent.mkdir(parents=True, exist_ok=True)
        py_compile.compile(str(py), cfile=str(out), doraise=True, invalidation_mode=py_compile.PycInvalidationMode.UNCHECKED_HASH)


def scan(out: Path) -> None:
    """Refuses (never strips) anything that must not be delivered."""
    internal = out / "backend" / "SmartTrack.Backend" / "_internal"
    forbidden_suffix = {".py", ".pyo", ".cs", ".csproj", ".sln", ".pdb", ".spec", ".env", ".dpapi", ".credential", ".mako"}
    forbidden_name = {".env", "instance.json", "appsettings.Development.json", "pgpass.conf", "alembic_version"}
    bad = []
    for path in out.rglob("*"):
        if not path.is_file():
            continue
        rel = path.relative_to(out)
        if path.suffix.lower() in forbidden_suffix or path.name in forbidden_name or ".git" in path.parts:
            bad.append(str(rel))
        elif path.suffix.lower() == ".pyc" and internal / "migrations" not in path.parents:
            bad.append(str(rel))
        elif path.suffix.lower() in {".json", ".txt", ".md", ".ps1", ".cmd", ".ini"}:
            text = path.read_text(encoding="utf-8", errors="replace")
            if "stv2s_" in text.replace('"stv2s_"', "") or "postgresql://" in text:
                bad.append(f"{rel} (credential-like content)")
    if bad:
        raise SystemExit("Package scan failed: " + ", ".join(sorted(bad)))


def configuration_problem(public_source: str, super_source: str) -> str | None:
    """Check required embedded values without executing either configuration file."""
    def configured(source: str, name: str) -> bool:
        try:
            tree = ast.parse(source)
            values = []
            for node in tree.body:
                if isinstance(node, ast.Assign):
                    targets, value = node.targets, node.value
                elif isinstance(node, ast.AnnAssign):
                    targets, value = [node.target], node.value
                else:
                    continue
                if any(isinstance(target, ast.Name) and target.id == name for target in targets):
                    values.append(ast.literal_eval(value))
            return len(values) == 1 and isinstance(values[0], str) and bool(values[0])
        except (SyntaxError, ValueError, TypeError):
            return False

    missing = []
    if not configured(public_source, "LICENSE_PUBLIC_KEY"):
        missing.append("run tools/license_tool.py init")
    if not configured(super_source, "BUILTIN_SUPER_PASSWORD_HASH"):
        missing.append("run tools/make_super_hash.py")
    return "Package configuration missing: " + "; ".join(missing) if missing else None


def main() -> None:
    public_path = REPO / "backend" / "app" / "domain" / "license_public_key.py"
    super_path = REPO / "backend" / "app" / "domain" / "builtin_super.py"
    try:
        problem = configuration_problem(public_path.read_text(encoding="utf-8"), super_path.read_text(encoding="utf-8"))
    except (OSError, UnicodeError):
        raise SystemExit("Package configuration cannot be read; check tools/license_tool.py init and tools/make_super_hash.py.") from None
    if problem:
        raise SystemExit(problem)
    if len(sys.argv) != 3:
        raise SystemExit("Usage: build.py <new-output-directory> <new-work-directory>")
    out, work = (Path(arg).resolve() for arg in sys.argv[1:])
    out.mkdir(parents=False, exist_ok=False)
    work.mkdir(parents=False, exist_ok=False)
    commit = subprocess.check_output(["git", "rev-parse", "--short", "HEAD"], cwd=REPO, text=True).strip()
    dirty = bool(subprocess.check_output(["git", "status", "--porcelain"], cwd=REPO, text=True).strip())

    # --- backend ----------------------------------------------------------------------
    (work / "alembic.ini").write_text(ALEMBIC_INI, encoding="utf-8")
    compile_migrations(work / "migrations")
    run(sys.executable, "-m", "PyInstaller", "--noconfirm", "--onedir", "--console",
        "--name", "SmartTrack.Backend", "--distpath", out / "backend",
        "--workpath", work / "pyinstaller", "--specpath", work,
        "--paths", REPO / "backend",
        "--collect-submodules", "uvicorn", "--collect-submodules", "sqlalchemy.dialects.postgresql",
        "--collect-submodules", "alembic", "--collect-submodules", "app",
        "--hidden-import", "psycopg_binary",
        "--add-data", f"{work / 'alembic.ini'}{os.pathsep}.",
        "--add-data", f"{work / 'migrations'}{os.pathsep}migrations",
        HERE / "backend_entry.py")
    clean_env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("SMARTTRACK", "PYTHON", "STV2_", "PG"))}
    result = subprocess.run([str(out / "backend/SmartTrack.Backend/SmartTrack.Backend.exe"), "--self-check"],
                            env=clean_env, capture_output=True, text=True, timeout=60)
    if result.returncode:
        raise SystemExit("Frozen backend self-check failed: " + result.stderr[-2000:])
    check = json.loads(result.stdout)
    if not check["frozen"] or check["migration_heads"] != ["0019"] or check["internal_fake_routes"] or check["database_configured"] \
            or len(check["station_routes"]) != 2:
        raise SystemExit(f"Frozen backend self-check failed: {check}")

    # --- client (x86, self-contained, Release) ------------------------------------------
    env = dict(os.environ, DOTNET_ROOT=str(REPO / ".dotnet"))
    run(REPO / ".dotnet/dotnet.exe", "publish", REPO / "client/SmartTrack.Client/SmartTrack.Client.csproj",
        "-c", "Release", "-r", "win-x86", "--self-contained", "true", "-nologo",
        "-p:DebugType=None", "-p:DebugSymbols=false", "-o", out / "client", env=env)
    for path in (out / "client").glob("appsettings.*.json"):
        path.unlink()  # Development settings never ship; the launcher sets the station API per installation.

    # --- launcher and documents ----------------------------------------------------------
    for name in ("SmartTrack.Common.ps1", "SmartTrack.Wizard.ps1", "Setup-SmartTrack.ps1", "Start-SmartTrack.ps1", "Stop-SmartTrack.ps1", "Manage-SmartTrack.ps1", "Collect-SmartTrackDiagnostics.ps1"):
        shutil.copyfile(LAUNCHER / name, out / name)
    for cmd, (script, fixed) in CMD_WRAPPERS.items():
        arguments = f"{fixed} %*" if fixed else "%*"
        (out / cmd).write_text(
            f'@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0{script}" {arguments}\r\n'
            "if errorlevel 1 pause\r\n", encoding="ascii")
    shutil.copyfile(HERE / "README_ZH.md", out / "README_ZH.md")
    shutil.copyfile(REPO / "docs/operations/现场出问题时如何发送诊断包.md", out / "现场出问题时如何发送诊断包.md")
    camera_ftp_out = out / "camera-ftp"
    camera_ftp_out.mkdir(exist_ok=True)
    for name in ("Setup-CameraFtp.cmd", "Setup-CameraFtp.ps1", "README_ZH.txt"):
        shutil.copyfile(REPO / "deploy/camera-ftp" / name, camera_ftp_out / name)
    sap_sftp_out = out / "sap-sftp"  # the SAP folder check (guide §3); run by hand, never by the installer
    sap_sftp_out.mkdir(exist_ok=True)
    for name in ("Setup-SapFolders.cmd", "Setup-SapFolders.ps1"):
        shutil.copyfile(REPO / "deploy/sftp" / name, sap_sftp_out / name)

    manifest = {
        "product": "Smart Track V2 - same-machine installation",
        "version": VERSION,
        "built_at": datetime.now(UTC).isoformat(timespec="seconds"),
        "source_commit": commit,
        "includes_uncommitted_worktree": dirty,
        "status": {
            "software_chain": "ACCEPTED with Fake devices (station API, production configuration)",
            "real_devices": "NOT ACCEPTED - SICK camera, Mitsubishi PLC / MX Component pending site acceptance",
            "release": "NOT A GO-LIVE RELEASE",
        },
        "client_rid": "win-x86", "backend_arch": "win-x64",
        "defaults": {
            "camera": "Fake", "plc": "Fake",
            "real_device_writes": "production startup supplies approval; saved mode and every other write gate still control device use",
        },
        "plc_site_parameters": {
            "logical_station": 1, "reject_device": "M420",
            "signal": "OnOnly or Pulse; decide by controlled site test",
            "interface_agreement": "PENDING controlled site confirmation: choose OnOnly or Pulse and confirm PLC action, reset/retention, and consecutive-request behavior",
            "engineer_readiness": "Plc:FieldInterfaceConfirmed, set per installation with Manage-SmartTrack plc-engineering (default: not given)",
            "reject_time_window": "factory value via Manage-SmartTrack plc-engineering; no default (writes blocked until set)",
            "real_device_acceptance": "NOT PASSED - decided by the Owner after the controlled site test",
            "mx_without_approval": "acceptance without approval stays MX Component and writes nothing; production receives startup approval; never FakePLC",
            "entry": "Settings > PLC page, saved per installation, applies at the next start",
            "write_approval": "production launcher supplies per-start approval; acceptance requires the explicit switch; other write gates unchanged",
        },
        "camera_approval": "production launcher supplies per-start approval; acceptance requires the explicit switch",
        "migrations_head": "0019",
        "database_bundled": False, "postgresql_bundled": False,
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    scan(out)
    sums = [hashlib.sha256(p.read_bytes()).hexdigest() + "  " + p.relative_to(out).as_posix()
            for p in sorted(out.rglob("*")) if p.is_file()]
    (out / "SHA256SUMS.txt").write_text("\n".join(sums) + "\n", encoding="utf-8")
    archive = out.parent / (out.name + ".zip")  # the version has dots: never with_suffix
    with zipfile.ZipFile(archive, "x", zipfile.ZIP_DEFLATED) as z:
        for p in sorted(out.rglob("*")):
            if p.is_file():
                z.write(p, out.name + "/" + p.relative_to(out).as_posix())
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    archive.with_name(archive.name + ".sha256").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
    print("PACKAGED:", archive)
    print("SHA256:", digest)


if __name__ == "__main__":
    main()
