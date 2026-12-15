"""Builds SmartTrackV2-Setup.exe (Inno Setup) from a same-machine package folder and the official PostgreSQL runtime.

    python build_installer.py --package <same-machine package folder> --pg-zip <official EDB binaries zip>
                              --iscc <ISCC.exe> --isl <ChineseSimplified.isl> --out <new folder> --work <new folder>

The PostgreSQL zip must be the official EDB "windows-x64-binaries" archive with the SHA-256 recorded below
(downloaded over HTTPS from get.enterprisedb.com). EDB does not sign the files inside that archive, so its
recorded hash is the check. Only bin, lib, share and the license files are taken (no pgAdmin, StackBuilder,
headers or documentation). Nothing is ever overwritten.
"""

import argparse
import hashlib
import json
import shutil
import subprocess
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
PG_ZIP_NAME = "postgresql-18.6-1-windows-x64-binaries.zip"
PG_ZIP_URL = "https://get.enterprisedb.com/postgresql/" + PG_ZIP_NAME
PG_ZIP_SHA256 = "fbe23da234ee31547bf8a36d29dfd81e82b849df2d2b78d2eecb43d360252f8c"
PG_KEEP = ("pgsql/bin/", "pgsql/lib/", "pgsql/share/")
PG_LICENSES = ("pgsql/server_license.txt", "pgsql/commandlinetools_3rd_party_licenses.txt")
PG_DROP = {"pgsql/bin/stackbuilder.exe"}
BOM = b"\xef\xbb\xbf"


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def with_bom(source: Path, target: Path) -> None:
    data = source.read_bytes()
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(data if data.startswith(BOM) else BOM + data)


def scan(app: Path) -> None:
    """Refuses business source, developer settings, instance files and secrets (PostgreSQL's own files excepted)."""
    bad = []
    for path in app.rglob("*"):
        if not path.is_file():
            continue
        rel = path.relative_to(app)
        in_pg = rel.parts[0] == "pgsql"
        # OpenCV's own loader files in the USB camera reader (third-party, read by cv2 at start; not Smart Track source).
        opencv_loader = rel.parts[:4] == ("vision", "SmartTrack.Vision", "_internal", "cv2")
        if path.name in {"instance.json", "machine.json", "plc-settings.json", "plc-engineering.json", "station.credential",
                         ".env", "pgpass.conf", "appsettings.Development.json"} or path.suffix.lower() in {".dpapi", ".pdb", ".cs", ".csproj"}:
            bad.append(str(rel))
        elif not in_pg and not opencv_loader and path.suffix.lower() == ".py":
            bad.append(str(rel))
        elif not in_pg and path.suffix.lower() in {".json", ".txt", ".md", ".ps1", ".cmd", ".ini"}:
            text = path.read_text(encoding="utf-8", errors="replace")
            if "stv2s_" in text or "postgresql://" in text:
                bad.append(f"{rel} (credential-like content)")
    if bad:
        raise SystemExit("Installer content scan failed: " + ", ".join(sorted(bad)))


def main() -> None:
    parser = argparse.ArgumentParser()
    for name in ("package", "pg-zip", "iscc", "isl", "out", "work"):
        parser.add_argument(f"--{name}", required=True)
    args = parser.parse_args()
    package, pg_zip, iscc, isl = Path(args.package), Path(args.pg_zip), Path(args.iscc), Path(args.isl)
    out, work = Path(args.out).resolve(), Path(args.work).resolve()
    manifest = json.loads((package / "manifest.json").read_text(encoding="utf-8"))
    version = manifest["version"]
    if pg_zip.name != PG_ZIP_NAME or sha256(pg_zip) != PG_ZIP_SHA256:
        raise SystemExit("The PostgreSQL archive is not the recorded official one (name or SHA-256 differs).")
    out.mkdir(exist_ok=False)
    work.mkdir(exist_ok=False)

    app = work / "app"
    shutil.copytree(package, app)
    for helper in ("Setup-SmartTrack.cmd", "Setup-SmartTrack.ps1", "Start-Acceptance.cmd", "Stop-Acceptance.cmd"):
        (app / helper).unlink(missing_ok=True)  # the installer prepares the database: no manual setup, no acceptance entries
    with zipfile.ZipFile(pg_zip) as archive:
        for item in archive.infolist():
            if item.is_dir() or item.filename in PG_DROP:
                continue
            if item.filename.startswith(PG_KEEP):
                target = app / "pgsql" / item.filename[len("pgsql/"):]
            elif item.filename in PG_LICENSES:
                target = app / "licenses" / "PostgreSQL" / Path(item.filename).name
            else:
                continue
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(archive.read(item))
    with_bom(HERE / "使用说明.txt", app / "使用说明.txt")
    installer_manifest = dict(manifest, installer={
        "postgresql": {"version": "18.6", "source": PG_ZIP_URL, "archive_sha256": PG_ZIP_SHA256,
                       "verification": "official HTTPS source and recorded archive SHA-256; files inside are not signed by EDB",
                       "service": "SmartTrackV2-PostgreSQL (NetworkService, automatic, 127.0.0.1 only)"},
        "mx_component": "not installed or activated; prerequisite for site PLC communication",
    })
    (app / "manifest.json").write_text(json.dumps(installer_manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    scan(app)
    sums = [f"{sha256(p)}  {p.relative_to(app).as_posix()}" for p in sorted(app.rglob("*")) if p.is_file() and p.name != "SHA256SUMS.txt"]
    (app / "SHA256SUMS.txt").write_text("\n".join(sums) + "\n", encoding="utf-8")

    installer = work / "installer"
    with_bom(HERE / "SmartTrackV2.iss", installer / "SmartTrackV2.iss")
    with_bom(HERE / "安装前说明.txt", installer / "安装前说明.txt")
    shutil.copyfile(isl, installer / "ChineseSimplified.isl")
    shutil.copyfile(HERE.parents[1] / "client/SmartTrack.Client/Assets/app.ico", installer / "SmartTrackV2.ico")  # the AuraPlex triangle on Setup.exe
    subprocess.run([str(iscc), "/Qp", f"/DStaging={work}", f"/DAppVersion={version}", f"/O{out}",
                    str(installer / "SmartTrackV2.iss")], check=True)
    setup = out / "SmartTrackV2-Setup.exe"
    digest = sha256(setup)
    (out / "SmartTrackV2-Setup.exe.sha256").write_text(f"{digest}  SmartTrackV2-Setup.exe\n", encoding="ascii")
    print("INSTALLER:", setup)
    print("SHA256:", digest)


if __name__ == "__main__":
    main()
