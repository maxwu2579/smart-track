"""Builds the same-machine delivery package (backend + client + launcher), source-free. Never overwrites output.

    <build-venv python> build.py <new-output-directory> <new-work-directory>

The build Python must have backend/requirements.txt and PyInstaller installed, and the
same minor version as the frozen backend (the migrations are shipped as .pyc only).

The USB camera reader (vision) is frozen with the Python named by SMARTTRACK_VISION_PYTHON (default: the
build Python), which must have vision/requirements.txt and PyInstaller installed.

The package holds no source, symbols, developer settings, instance file, DPAPI file,
password, station credential or data: every installation is set up on the customer's
computer with Setup-SmartTrack.ps1.
"""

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
VERSION = "0.13.4-nl"  # nl: the no-login edition; 0.12: USB camera reader, trigger mode, NO_READ rejected; 0.12.1: image archive; 0.12.2: Cognex camera, QR code; 0.12.3: CLEAR live results; 0.12.4: console layout (one warning bar, wider results), neutral disabled buttons, 300% fixes; 0.12.5: Reject warnings details; 0.12.6: Product editor and change history; 0.12.7: every code read, code type, label DN; 0.12.8: DN CHANGED notice; 0.12.9: code grade, decoder modes, checks, more OCR; 0.13.0: reading tools (boxes drawn on a picture); 0.13.1: camera reader settings shown by Read choice; 0.13.2: reader never stops for one picture, results always fit; 0.13.3: simpler screens (warning order, next step, latest result, request words, reading tools hints, plain labels); 0.13.4: console no longer jumps when the Product changes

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
    # OpenCV's own loader reads these at start (third-party files from opencv-python, not Smart Track source).
    opencv_loader = out / "vision" / "SmartTrack.Vision" / "_internal" / "cv2"
    forbidden_suffix = {".py", ".pyo", ".cs", ".csproj", ".sln", ".pdb", ".spec", ".env", ".dpapi", ".credential", ".mako"}
    forbidden_name = {".env", "instance.json", "appsettings.Development.json", "pgpass.conf", "alembic_version"}
    bad = []
    for path in out.rglob("*"):
        if not path.is_file():
            continue
        rel = path.relative_to(out)
        if path.suffix.lower() == ".py" and opencv_loader in path.parents:
            continue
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


def main() -> None:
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
    if not check["frozen"] or check["migration_heads"] != ["0021"] or check["internal_fake_routes"] or check["database_configured"] \
            or len(check["station_routes"]) != 2:
        raise SystemExit(f"Frozen backend self-check failed: {check}")

    # --- USB camera reader (vision, x64): started by the client when switched on in Settings > Camera ----------
    vision_python = os.environ.get("SMARTTRACK_VISION_PYTHON") or sys.executable
    run(vision_python, "-c", "import cv2, numpy, onnxruntime, rapidocr_onnxruntime, zxingcpp, PyInstaller")
    run(vision_python, "-m", "PyInstaller", "--noconfirm", "--onedir", "--console",
        "--name", "SmartTrack.Vision", "--distpath", out / "vision",
        "--workpath", work / "pyinstaller-vision", "--specpath", work,
        "--paths", REPO / "vision",
        # The OCR models and settings as data, its code compiled into the archive (no .py files shipped).
        "--collect-data", "rapidocr_onnxruntime", "--collect-submodules", "rapidocr_onnxruntime",
        "--collect-binaries", "onnxruntime",
        # The QR code decoder (Read: QR code), a compiled module imported only when the QR code is read.
        "--hidden-import", "zxingcpp", "--collect-binaries", "zxingcpp",
        "--exclude-module", "pytest", "--exclude-module", "tkinter",
        HERE / "vision_entry.py")
    result = subprocess.run([str(out / "vision/SmartTrack.Vision/SmartTrack.Vision.exe"), "selfcheck"],
                            capture_output=True, text=True, timeout=120)
    if result.returncode or "selfcheck ok" not in result.stdout:
        raise SystemExit("Frozen USB camera reader self-check failed: " + (result.stderr or result.stdout)[-2000:])

    # --- client (x86, self-contained, Release) ------------------------------------------
    env = dict(os.environ, DOTNET_ROOT=str(REPO / ".dotnet"))
    run(REPO / ".dotnet/dotnet.exe", "publish", REPO / "client/SmartTrack.Client/SmartTrack.Client.csproj",
        "-c", "Release", "-r", "win-x86", "--self-contained", "true", "-nologo",
        "-p:DebugType=None", "-p:DebugSymbols=false", f"-p:InformationalVersion={VERSION}",  # shown on the start screen
        "-o", out / "client", env=env)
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
    # The user manuals, opened from HELP in the client (Ui\Brand.cs, UserManual: same names) and from the Start menu.
    manual_out = out / "manual"
    manual_out.mkdir(exist_ok=True)
    shutil.copyfile(REPO / "docs/说明书/2_客户使用说明_中文.pdf", manual_out / "Smart Track V2 使用说明.pdf")
    shutil.copyfile(REPO / "docs/说明书/2_User_Manual_EN.pdf", manual_out / "Smart Track V2 User Manual.pdf")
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
        "edition": "no-login: no user accounts, sessions, permissions or license; every feature is open",
        "version": VERSION,
        "built_at": datetime.now(UTC).isoformat(timespec="seconds"),
        "source_commit": commit,
        "includes_uncommitted_worktree": dirty,
        "status": {
            "software_chain": "ACCEPTED with Fake devices (station API, production configuration)",
            "real_devices": "NOT ACCEPTED - SICK camera, Mitsubishi PLC / MX Component pending site acceptance",
            "release": "NOT A GO-LIVE RELEASE",
        },
        "client_rid": "win-x86", "backend_arch": "win-x64", "vision_arch": "win-x64",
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
        "migrations_head": "0020",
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
