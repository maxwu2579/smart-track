"""Focused, non-GUI packaging checks for the Smart Track V2 INTERNAL FAKE DEMO candidate.

    <demo venv python> -I -B check_package.py --candidate <dir> --repo <repo> --commit <sha>

Never launches the client, never connects to a real database (every database
port used here is a free loopback port nothing listens on), never writes into
the candidate. Prints one line per check and a summary; exit 1 on any failure.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import socket
import subprocess
import sys
import tempfile
import uuid
from pathlib import Path

sys.dont_write_bytecode = True

RESULTS: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    RESULTS.append((name, bool(ok), detail))
    print(f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" - {detail}" if detail else ""), flush=True)


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def listening(port: int) -> bool:
    with socket.socket() as s:
        s.settimeout(0.3)
        return s.connect_ex(("127.0.0.1", port)) == 0


# --- A. contents, manifest, checksums ------------------------------------------

REQUIRED = [
    "Setup-DEMO.cmd", "Start-DEMO.cmd", "Stop-DEMO.cmd", "Reset-DEMO.cmd", "Verify-DEMO.cmd",
    "README_ZH.md", "KNOWN_LIMITATIONS.md", "OWNER_VERIFICATION_ZH.md", "RELEASE_NOTES.md", "RELEASE_MANIFEST.json", "SHA256SUMS.txt",
    "client/SmartTrack.Client.exe", "client/SmartTrack.Client.dll", "client/SmartTrack.ClientCore.dll",
    "client/appsettings.json", "client/SmartTrack.Client.runtimeconfig.json",
    "backend/alembic.ini", "backend/requirements.txt", "backend/requirements-demo.lock.txt",
    "backend/app/main.py", "backend/app/config.py", "backend/migrations/env.py",
    "demo/demo_common.py", "demo/demo_backend.py", "demo/demo_check.py", "demo/demo_reset.py",
    "demo/demo_seed.py", "demo/demo_setup_db.py", "demo/seed_data.json",
    "scripts/DemoCommon.ps1", "scripts/Setup-Demo.ps1", "scripts/Start-Demo.ps1", "scripts/Stop-Demo.ps1",
    "scripts/Reset-Demo.ps1", "scripts/Verify-Package.ps1",
] + [f"backend/migrations/versions/{n}" for n in (
    "0001_baseline.py", "0002_factory_product_barcode_profile.py", "0003_batch.py",
    "0004_global_barcode_event_receipt.py", "0005_scan_decision_reject_history.py",
    "0006_camera_fields_batch_catalogue.py", "0007_custom_fixed_fields.py", "0008_history_query_indexes.py")]


def check_contents(root: Path, repo: Path, commit: str) -> None:
    missing = [r for r in REQUIRED if not (root / r).is_file()]
    check("A1 required files present", not missing, ", ".join(missing))
    versions = sorted(p.name for p in (root / "backend/migrations/versions").glob("*.py"))
    check("A2 migrations are exactly 0001-0008", [v[:4] for v in versions] == [f"{i:04d}" for i in range(1, 9)], ",".join(versions))

    manifest = json.loads((root / "RELEASE_MANIFEST.json").read_text(encoding="utf-8"))
    check("A3 manifest label, version, channel and source commit",
          re.fullmatch(r"INTERNAL FAKE DEMO - (CANDIDATE|RELEASE \d+\.\d+\.\d+) - NOT PRODUCTION READY", manifest["label"]) is not None
          and (manifest["channel"] == "candidate") == ("CANDIDATE" in manifest["label"])
          and manifest["source"]["commit"] == commit and "NOT fixed" in manifest["unresolved_risks"][0], manifest["label"])
    listed = {}
    for line in (root / "SHA256SUMS.txt").read_text(encoding="utf-8").splitlines():
        digest, rel = line.split("  ", 1)
        listed[rel] = digest
    actual = {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()} - {"SHA256SUMS.txt", "RELEASE_MANIFEST.json"}
    check("A4 SHA256SUMS lists exactly the package files", set(listed) == actual,
          f"unlisted={sorted(actual - set(listed))[:5]} missing={sorted(set(listed) - actual)[:5]}")
    bad = [rel for rel, digest in listed.items() if (root / rel).is_file() and sha256(root / rel) != digest]
    check("A5 every file matches its SHA-256", not bad, ", ".join(bad[:5]))
    check("A6 manifest holds the SHA256SUMS digest and count",
          manifest["checksums"]["sha256sums_txt_sha256"] == sha256(root / "SHA256SUMS.txt") and manifest["checksums"]["files_listed"] == len(listed))

    # Backend files byte-identical to the commit (git blobs, read-only).
    diffs = []
    backend_files = [p for p in (root / "backend").rglob("*") if p.is_file() and p.name != "requirements-demo.lock.txt"]
    for p in backend_files:
        rel = p.relative_to(root).as_posix()
        blob = subprocess.run(["git", "-C", str(repo), "show", f"{commit}:{rel}"], capture_output=True).stdout
        if blob.replace(b"\r\n", b"\n") != p.read_bytes().replace(b"\r\n", b"\n"):
            diffs.append(rel)
    check("A7 backend files identical to the source commit", not diffs and len(backend_files) > 40, f"{len(backend_files)} files; differing={diffs[:5]}")
    shipped_tests = [p for p in root.rglob("*") if "tests" in p.relative_to(root).parts or p.name == "fake_backend_server.py"]
    check("A8 no backend tests / fake_backend_server.py fixture shipped", not shipped_tests, str(shipped_tests[:3]))

    lock = (root / "backend/requirements-demo.lock.txt").read_text(encoding="utf-8").splitlines()
    pins = [l for l in lock if l and not l.startswith("#")]
    wheels = sorted((root / "wheels").glob("*.whl"))
    hashes_ok = all(re.fullmatch(r"[A-Za-z0-9_.\-]+==[0-9][^ ]* --hash=sha256:[0-9a-f]{64}", l) for l in pins)
    wheel_hashes = {sha256(w) for w in wheels}
    check("A9 hash-locked dependencies match bundled wheels", hashes_ok and len(pins) == len(wheels) == 26
          and {l.rsplit(':', 1)[1] for l in pins} == wheel_hashes, f"{len(pins)} pins, {len(wheels)} wheels")
    def norm(line: str) -> tuple[str, str]:
        name, version = line.split(" ")[0].split("==")
        return name.lower().replace("_", "-"), version

    locked = dict(norm(l) for l in pins)
    top = dict(norm(re.sub(r"\[.*?\]", "", l.strip())) for l in (root / "backend/requirements.txt").read_text().splitlines() if "==" in l)
    check("A10 every top-level requirement is locked at the same version", all(locked.get(n) == v for n, v in top.items()), str(top))


# --- B. Fake-only configuration, no hardware path -------------------------------

def check_fake_only(root: Path) -> None:
    sys.path.insert(0, str(root / "demo"))
    import demo_common as dc  # noqa: PLC0415

    appsettings = json.loads((root / "client/appsettings.json").read_text(encoding="utf-8-sig"))
    check("B1 client: no Development settings file shipped", not (root / "client/appsettings.Development.json").exists())
    check("B2 client: shipped appsettings has no API URL and no Fake switch (bare exe fails closed)",
          appsettings["SmartTrack"].get("ApiBaseUrl") == "" and "FakeScanEnabled" not in appsettings["SmartTrack"])
    start = (root / "scripts/Start-Demo.ps1").read_text(encoding="utf-8")
    check("B3 Start-DEMO sets the client to Fake mode on the loopback Demo backend only",
          "SmartTrack__FakeScanEnabled'] = 'true'" in start and "SmartTrack__ApiBaseUrl'] = $baseUrl" in start
          and '$baseUrl = "http://127.0.0.1:$port"' in start and "DOTNET_ENVIRONMENT'] = 'Development'" in start)

    instance = dc.DemoInstance(str(uuid.uuid4()), 424242, free_port(), 18080)
    pw = "A" * 43
    # A hostile environment must not redirect the Demo (settings come from explicit values).
    os.environ["SMARTTRACK_DATABASE_URL"] = "postgresql://smarttrack_test_user:x@127.0.0.1:5432/smarttrack_integration_test"
    try:
        dc.demo_settings(instance, pw)
        env_refused = False
    except Exception:  # unknown/foreign SMARTTRACK_* variables are rejected by the backend settings or overridden
        env_refused = True
    os.environ.pop("SMARTTRACK_DATABASE_URL")
    settings = dc.demo_settings(instance, pw)
    url = settings.database_url.get_secret_value()
    check("B4 Demo settings: development, fake scanner, internal Fake on, 127.0.0.1, no features",
          settings.environment == "development" and settings.scanner_mode == "fake" and settings.internal_fake_scan_enabled
          and settings.host == "127.0.0.1" and not (settings.feature_print_enabled or settings.feature_report_enabled or settings.feature_ai_enabled))
    check("B5 Demo database URL is the fixed Demo identity only",
          url == f"postgresql://smarttrack_fakedemo_user:{pw}@127.0.0.1:{instance.db_port}/smarttrack_fakedemo")
    settings_env = dc.demo_settings(instance, pw) if not env_refused else None
    check("B6 an inherited SMARTTRACK_DATABASE_URL cannot redirect the Demo",
          env_refused or settings_env.database_url.get_secret_value() == url,
          "overridden by explicit values" if not env_refused else "refused")
    os.environ["SMARTTRACK_X"] = "1"; os.environ["STV2_TEST_DATABASE_URL"] = "x"; os.environ["PGPASSWORD"] = "x"
    dc.scrub_environment()
    check("B7 scrub_environment removes SMARTTRACK_*, STV2_*, PG* variables",
          not any(k in os.environ for k in ("SMARTTRACK_X", "STV2_TEST_DATABASE_URL", "PGPASSWORD")))

    refusals = {}
    for label, change in {"host 0.0.0.0": {"host": "0.0.0.0"}, "fake endpoints off": {"internal_fake_scan_enabled": False},
                          "environment test": {"environment": "test"},
                          "other database": {"database_url": settings.database_url.__class__(url.replace("smarttrack_fakedemo", "smarttrack_dev"))}}.items():
        try:
            dc.check_fake_only_settings(settings.model_copy(update=change))
            refusals[label] = False
        except dc.DemoRefused:
            refusals[label] = True
    check("B8 check_fake_only_settings refuses non-Fake / non-loopback / other-database settings", all(refusals.values()), str(refusals))
    config_src = (root / "backend/app/config.py").read_text(encoding="utf-8")
    check("B9 backend supports only scanner_mode 'fake'", 'scanner_mode: Literal["fake"] = "fake"' in config_src)

    hardware = re.compile(rb"SerialPort|System\.IO\.Ports|Modbus|TcpClient|UdpClient|Snap7|OPCUA|Opc\.Ua")
    hits = [p.name for p in (root / "client").glob("SmartTrack*.dll") if hardware.search(p.read_bytes())]
    check("B10 no Camera/PLC hardware path in SmartTrack assemblies", not hits and not (root / "client/System.IO.Ports.dll").exists(), str(hits))
    core = (root / "client/SmartTrack.ClientCore.dll").read_bytes()
    check("B11 client registers FakeCamera and FakePlc", b"FakeCamera" in core and b"FakePlc" in core)
    py_hw = [p.name for p in (root / "backend/app").rglob("*.py") if re.search(r"\bimport serial\b|\bSerialPort\b|modbus|socket\.socket|pyserial|snap7|opcua", p.read_text(encoding="utf-8"), re.I)]
    check("B12 backend has no device communication code", not py_hw, str(py_hw))


# --- C. guard logic (fake connection, no database) ------------------------------

class FakeScalars:
    """Like SQLAlchemy ScalarResult: plain values, not rows."""
    def __init__(self, values): self.values = values
    def all(self): return list(self.values)
    def __iter__(self): return iter(self.values)


class FakeResult:
    """Like SQLAlchemy Result: rows are tuples."""
    def __init__(self, rows): self.rows = rows
    def one(self): assert len(self.rows) == 1; return self.rows[0]
    def all(self): return self.rows
    def scalar_one(self): return self.one()[0]
    def scalars(self): return FakeScalars([r[0] for r in self.rows])


class FakeConnection:
    def __init__(self, **state): self.s = state
    def execute(self, statement, params=None):
        sql = str(statement)
        s = self.s
        if "inet_server_addr" in sql:
            return FakeResult([(s["db"], s["user"], s["user"], s["addr"], *s["attrs"], s["members"])])
        if "pg_get_userbyid" in sql:
            return FakeResult([(s["oid"], s["owner"], s["comment"])])
        if "to_regclass" in sql:
            return FakeResult([(s["marker_table"],)])
        if "demo_identity" in sql:
            return FakeResult(s["marker_rows"])
        if "SELECT tablename" in sql:
            return FakeResult([(t,) for t in s["tables"]])
        if "alembic_version" in sql and "version_num" in sql:
            return FakeResult([(v,) for v in s["versions"]])
        if "tableowner" in sql:
            return FakeResult([(o,) for o in s["owners"]])
        raise AssertionError(sql)


def check_guard(root: Path) -> None:
    import demo_common as dc  # noqa: PLC0415

    iid = str(uuid.uuid4())
    instance = dc.DemoInstance(iid, 99001, 5432, 18080)
    good = dict(db="smarttrack_fakedemo", user="smarttrack_fakedemo_user", addr="127.0.0.1/32", attrs=(False,) * 5, members=0,
                oid=99001, owner="smarttrack_fakedemo_user", comment=f"SMARTTRACK_V2_INTERNAL_FAKE_DEMO:{iid}",
                marker_table=True, marker_rows=[("SMARTTRACK_V2_INTERNAL_FAKE_DEMO", iid)],
                tables=list(dc.APPLICATION_TABLES) + ["alembic_version"], versions=["0008"], owners=["smarttrack_fakedemo_user"])

    def passes(**change):
        conn = FakeConnection(**{**good, **change})
        try:
            dc.verify_identity(conn, instance)
            dc.verify_schema_ready(conn)
            return True
        except dc.DemoRefused:
            return False

    check("C1 the exact Demo identity and schema pass", passes())
    cases = {
        "integration-test database": dict(db="smarttrack_integration_test"),
        "development database": dict(db="smarttrack_dev"),
        "other role": dict(user="smarttrack_test_user"),
        "postgres role": dict(user="postgres"),
        "superuser": dict(attrs=(True, False, False, False, False)),
        "createdb": dict(attrs=(False, True, False, False, False)),
        "createrole": dict(attrs=(False, False, True, False, False)),
        "bypassrls": dict(attrs=(False, False, False, False, True)),
        "role memberships": dict(members=1),
        "non-loopback server": dict(addr="192.168.1.10/32"),
        "unknown server address": dict(addr=None),
        "recreated database (OID)": dict(oid=99002),
        "foreign owner": dict(owner="postgres"),
        "no marker comment": dict(comment=None),
        "other instance comment": dict(comment=f"SMARTTRACK_V2_INTERNAL_FAKE_DEMO:{uuid.uuid4()}"),
        "marker table missing": dict(marker_table=False),
        "other instance marker row": dict(marker_rows=[("SMARTTRACK_V2_INTERNAL_FAKE_DEMO", str(uuid.uuid4()))]),
        "missing table": dict(tables=list(dc.APPLICATION_TABLES[1:]) + ["alembic_version"]),
        "unknown table": dict(tables=list(dc.APPLICATION_TABLES) + ["alembic_version", "customer_orders"]),
        "older schema": dict(versions=["0007"]),
        "foreign table owner": dict(owners=["smarttrack_fakedemo_user", "postgres"]),
    }
    failed = [name for name, change in cases.items() if passes(**change)]
    check(f"C2 every identity/permission/schema deviation is refused ({len(cases)} cases)", not failed, f"accepted: {failed}")

    bad_instances = {
        "other database": {"database": "smarttrack_dev"}, "other role": {"role": "postgres"},
        "remote host": {"db_host": "10.0.0.5"}, "no marker": {"marker": "x"}, "bad id": {"instance_id": "nope"},
        "bad port": {"backend_port": 80}, "same ports": {"backend_port": 5432},
    }
    accepted = []
    for name, change in bad_instances.items():
        try:
            dc.DemoInstance.from_dict({**instance.to_dict(), **change})
            accepted.append(name)
        except dc.DemoRefused:
            pass
    check("C3 malformed or foreign instance files are refused", not accepted, str(accepted))
    shapes = []
    for pw in ("", "short", "x" * 23, "has space" * 4, "quote'" * 6, "a@b:c/d" * 5):
        try:
            dc.check_password_shape(pw); shapes.append(pw)
        except dc.DemoRefused:
            pass
    check("C4 only Setup-generated password shapes are accepted (no URL injection)", not shapes)
    check("C5 packaged Alembic head is 0008", dc.packaged_alembic_head() == "0008")


# --- D. refusal paths of the Demo tools (isolated state, no database) ----------

def run_tool(root: Path, lad: Path, script: str, args: list[str], stdin: str) -> tuple[int, str]:
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("SMARTTRACK", "STV2_", "PG"))}
    env["LOCALAPPDATA"] = str(lad)
    proc = subprocess.run([sys.executable, "-I", "-B", str(root / "demo" / script), *args], input=stdin,
                          capture_output=True, text=True, env=env, timeout=120)
    return proc.returncode, proc.stdout + proc.stderr


def check_refusals(root: Path) -> None:
    import demo_common as dc  # noqa: PLC0415

    with tempfile.TemporaryDirectory(prefix="stv2-demo-check-") as tmp:
        lad = Path(tmp)
        run_dir = lad / "SmartTrackV2-FakeDemo" / "run"
        pw = "B" * 43
        backend_port = free_port()

        code, out = run_tool(root, lad, "demo_check.py", [], pw + "\n")
        check("D1 check refuses before Setup (no instance)", code == 3 and "REFUSED" in out and "Setup-DEMO" in out)
        code, out = run_tool(root, lad, "demo_backend.py", ["--run-dir", str(run_dir)], pw + "\n")
        status = json.loads((run_dir / "backend-status.json").read_text())
        check("D2 backend launcher refuses before Setup (for that reason) and serves nothing",
              code == 3 and status["state"] == "refused" and "Setup-DEMO first" in status["reason"] and not listening(backend_port),
              status.get("reason", ""))
        code, out = run_tool(root, lad, "demo_backend.py", ["--run-dir", str(lad)], pw + "\n")
        check("D3 backend launcher refuses a foreign run directory", code == 3 and "REFUSED" in out)

        instance = dc.DemoInstance(str(uuid.uuid4()), 4242, free_port(), backend_port)  # nothing listens on db_port
        (lad / "SmartTrackV2-FakeDemo" / "instance.json").write_text(json.dumps(instance.to_dict()))
        code, out = run_tool(root, lad, "demo_backend.py", ["--run-dir", str(run_dir)], pw + "\n")
        status = json.loads((run_dir / "backend-status.json").read_text())
        check("D4 backend launcher refuses an unreachable Demo database; port never bound",
              code == 3 and status["state"] == "refused" and "cannot be reached" in status["reason"] and not listening(backend_port), status.get("reason", ""))
        code, out = run_tool(root, lad, "demo_backend.py", ["--run-dir", str(run_dir)], "\n")
        status = json.loads((run_dir / "backend-status.json").read_text())
        check("D5 backend launcher refuses without a password on stdin", code == 3 and "password" in status["reason"])
        code, out = run_tool(root, lad, "demo_check.py", [], pw + "\n")
        check("D6 check refuses an unreachable Demo database", code == 3 and "cannot be reached" in out)
        code, out = run_tool(root, lad, "demo_reset.py", ["--confirm-database", "smarttrack_dev", "--confirm-instance", instance.instance_id], pw + "\n")
        check("D7 reset refuses a confirmation naming another database", code == 3 and "confirmation" in out)
        code, out = run_tool(root, lad, "demo_reset.py", ["--confirm-database", "smarttrack_fakedemo", "--confirm-instance", str(uuid.uuid4())], pw + "\n")
        check("D8 reset refuses a confirmation naming another instance", code == 3 and "confirmation" in out)
        code, out = run_tool(root, lad, "demo_reset.py", ["--confirm-database", "smarttrack_fakedemo", "--confirm-instance", instance.instance_id], pw + "\n")
        check("D9 reset refuses when the Demo database cannot be verified", code == 3 and "cannot be reached" in out)
        code, out = run_tool(root, lad, "demo_setup_db.py", [], "not json\n")
        check("D10 setup refuses a malformed request", code == 3 and "malformed" in out)
        request = {"admin_user": "postgres; DROP", "admin_password": "x", "demo_password": pw, "db_port": instance.db_port, "backend_port": backend_port}
        code, out = run_tool(root, lad, "demo_setup_db.py", [], json.dumps(request) + "\n")
        check("D11 setup refuses a non-identifier administrator name", code == 3 and "identifier" in out)
        request["admin_user"] = "postgres"
        code, out = run_tool(root, lad, "demo_setup_db.py", [], json.dumps(request) + "\n")
        check("D12 setup refuses when PostgreSQL on 127.0.0.1 cannot be reached", code == 3 and "could not log in" in out)
        leaked = [p for p in lad.rglob("*") if p.is_file() and (pw.encode() in p.read_bytes() or b"postgresql://" in p.read_bytes())]
        check("D13 no password or database URL written to the state folder or logs", not leaked, str(leaked))


# --- E. static safety of scripts and tools --------------------------------------

def check_static(root: Path) -> None:
    ps = {p.name: p.read_text(encoding="utf-8") for p in (root / "scripts").glob("*.ps1")}
    py = {p.name: p.read_text(encoding="utf-8") for p in (root / "demo").glob("*.py")}
    allps = "\n".join(ps.values())
    sql_destructive = re.compile(r"\bDROP\s+(TABLE|DATABASE|SCHEMA|ROLE|OWNED)\b|\bDELETE\s+FROM\b|\bdropdb\b", re.I)
    check("E1 no DROP/DELETE statement in any script or tool", not sql_destructive.search(allps)
          and not any(sql_destructive.search(re.sub(r'""".*?"""', "", src, flags=re.S)) for src in py.values()))
    truncating = [n for n, src in py.items() if "TRUNCATE" in re.sub(r'""".*?"""', "", src, flags=re.S)]
    check("E2 TRUNCATE only in the guarded reset tool", truncating == ["demo_reset.py"], str(truncating))
    reset = py["demo_reset.py"]
    check("E3 reset empties only the fixed table list in schema public, after identity+schema+session checks, in one transaction",
          'f\'public."{table}"\' for table in APPLICATION_TABLES' in reset and "engine.begin()" in reset
          and reset.index("verify_identity(connection") < reset.index("TRUNCATE") and reset.index("pg_stat_activity") < reset.index("TRUNCATE"))
    launcher = re.sub(r'""".*?"""', "", py["demo_backend.py"], flags=re.S)
    check("E4 backend launcher never migrates, empties or drops", not re.search(r"TRUNCATE|DROP|DELETE|alembic|upgrade|create_all", launcher, re.I))
    check("E5 backend launcher does not use the test fixture", "fake_backend_server" not in launcher and "tests." not in launcher)
    stop = ps["Stop-Demo.ps1"]
    check("E6 Stop never contacts a database (no Python tool, no SQL)", "Invoke-DemoPython" not in stop and ".py" not in stop and "psql" not in allps)
    kill_lines = [(n, i) for n, src in ps.items() for i, line in enumerate(src.splitlines(), 1) if ".Kill()" in line]
    check("E7 forced termination only in Stop-OwnedBackend (after grace) and Stop -Force", len(kill_lines) == 2
          and {n for n, _ in kill_lines} == {"DemoCommon.ps1", "Stop-Demo.ps1"} and "Stop-Process" not in allps and "taskkill" not in allps.lower(), str(kill_lines))
    removes = re.findall(r"Remove-Item[^\r\n]*", allps)
    allowed = ("$pending", "$StatusFile, $StopFile", "$RunStateFile")
    check("E8 Remove-Item only on the Demo's own run/secret staging files; never recursive",
          all(any(a in r for a in allowed) for r in removes) and "-Recurse" not in allps, str(removes))
    check("E9 processes are matched by PID + start time + image path before any stop",
          "StartTime.ToUniversalTime().ToString('o') -ne $Record.start" in ps["DemoCommon.ps1"] and "$p.Path -ne $Record.path" in ps["DemoCommon.ps1"])
    check("E10 duplicate start prevented (lifecycle mutex + recorded processes + port check)",
          "Enter-LifecycleMutex" in ps["Start-Demo.ps1"] and "already running" in ps["Start-Demo.ps1"] and "Test-LoopbackPortOpen $port" in ps["Start-Demo.ps1"])
    check("E11 Start verifies database identity before starting the backend, then health, readiness and Fake endpoints",
          ps["Start-Demo.ps1"].index("demo_check.py") < ps["Start-Demo.ps1"].index("demo_backend.py")
          and all(u in ps["Start-Demo.ps1"] for u in ("/api/v1/health\"", "/api/v1/health/ready", "/api/v1/internal/fake/history-setting")))
    check("E12 Reset requires the exact typed phrase (case-sensitive) and refuses while running",
          "-cne $phrase" in ps["Reset-Demo.ps1"] and "The Demo is running" in ps["Reset-Demo.ps1"] and "Enter-LifecycleMutex" in ps["Reset-Demo.ps1"])
    check("E13 secrets: DPAPI CurrentUser, outside the package, passed on stdin only",
          "ConvertFrom-SecureString" in ps["DemoCommon.ps1"] and re.search(r"\$script:StateDir\s+= Join-Path \$env:LOCALAPPDATA", ps["DemoCommon.ps1"])
          and "StandardInput.WriteLine($password)" in ps["Start-Demo.ps1"] and "--password" not in allps)
    check("E14 child environments scrubbed of SMARTTRACK*/STV2_*/PG*/PYTHON*/DOTNET_* settings",
          all(t in ps["DemoCommon.ps1"] for t in ("StartsWith('SMARTTRACK')", "StartsWith('STV2_')", "StartsWith('PG')", "StartsWith('PYTHON')", "StartsWith('DOTNET_')")))
    check("E15 Settings never read a .env file (explicit _env_file=None)", "_env_file=None" in py["demo_common.py"])
    cmds = {p.name: p.read_text(encoding="utf-8") for p in root.glob("*.cmd")}
    check("E16 each .cmd only runs its own script", all(c.count("powershell.exe") == 1 and f'scripts\\{n.replace("-DEMO.cmd", "")}' in c.replace("Verify-Package", "Verify")
                                                         for n, c in cmds.items()), str(list(cmds)))
    label = json.loads((root / "RELEASE_MANIFEST.json").read_text(encoding="utf-8"))["label"]
    check("E17 every script and tool carries the package label (and no other channel's)",
          all(label in s for s in list(ps.values()) + list(cmds.values()) + list(py.values()))
          and not any("CANDIDATE" in s for s in list(ps.values()) + list(cmds.values()) + list(py.values()) if "CANDIDATE" not in label), label)
    docs = (root / "README_ZH.md").read_text(encoding="utf-8") + (root / "KNOWN_LIMITATIONS.md").read_text(encoding="utf-8")
    check("E18 docs carry the label and the unresolved 0xC0000005 note (not marked fixed)",
          label.replace(" - ", " — ") in docs and "0xC0000005" in docs and "NOT fixed" in docs and "未修复" in docs)


# --- F. no secrets, personal data or customer data ------------------------------

def personal_markers(repo: Path) -> list[bytes]:
    """Identifiers of the building machine and account, found at run time (never stored here)."""
    values = {os.environ.get("USERNAME", ""), Path(os.environ.get("USERPROFILE", "")).name, str(repo), repo.as_posix()}
    email = subprocess.run(["git", "-C", str(repo), "config", "user.email"], capture_output=True, text=True).stdout.strip()
    if email:
        values |= {email, email.split("@")[0]}
    markers = [v.encode() for v in values if len(v) >= 4]
    return markers + [b"SYNTHETIC_DB_PASSWORD", b"\\AppData\\Local\\Temp\\"]


def check_secrets(root: Path, repo: Path) -> None:
    sensitive_ext = {".env", ".pfx", ".p12", ".pem", ".key", ".db", ".sqlite", ".sqlite3", ".dump", ".bak", ".backup", ".pgpass", ".conf", ".log"}
    found = [p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file() and (p.suffix.lower() in sensitive_ext or p.name.startswith(".env"))]
    check("F1 no secret, database, dump or log files", not found, str(found))
    personal = personal_markers(repo)
    hits = [(p.relative_to(root).as_posix(), "<marker %d>" % i) for p in root.rglob("*") if p.is_file() for i, m in enumerate(personal) if m in p.read_bytes()]
    check("F2 no personal paths, user names, e-mail or test secrets in any file (binaries included)", not hits, str(hits[:5]))
    cred = re.compile(r"postgres(?:ql)?(?:\+psycopg)?://[^\s:/@{]+:(?!\{)[^\s@{]+@", re.I)
    text_hits = []
    for p in root.rglob("*"):
        if p.is_file() and p.suffix.lower() in {".py", ".ps1", ".cmd", ".md", ".json", ".txt", ".ini", ".mako"}:
            for m in cred.finditer(p.read_text(encoding="utf-8", errors="replace")):
                text_hits.append(f"{p.relative_to(root).as_posix()}: {m.group(0)[:40]}")
    check("F3 no database URL with an embedded password", not text_hits, str(text_hits[:5]))
    seed = json.loads((root / "demo/seed_data.json").read_text(encoding="utf-8"))
    codes = [seed["factory"]["code"]] + [p["code"] for p in seed["products"]] + [b["code"] for b in seed["batches"]]
    barcodes = [e["barcode"] for e in seed["scan_events"] if e["barcode"]]
    check("F4 seed data is explicitly synthetic (DEMO-/SEED- codes, 'synthetic' names)",
          all(c.startswith("DEMO-") for c in codes) and all(b.startswith("SEED-") for b in barcodes)
          and "synthetic" in seed["factory"]["name"] and all("synthetic" in p["name"] for p in seed["products"]))

    # The seed's expected decisions follow the documented evaluation rules.
    limits = {p["key"]: (float(p["min_camera_score"]), p["expected_camera_count"]) for p in seed["products"]}
    seen, wrong = set(), []
    for e in seed["scan_events"]:
        if e["barcode"] == "":
            expect, reasons = "NO_READ", []
        else:
            reasons = []
            if e["barcode"] in seen:
                reasons.append("DUPLICATE")
            if float(e["score"]) < limits[e["product"]][0]:
                reasons.append("LOW_SCORE")
            if e["count"] < limits[e["product"]][1]:
                reasons.append("COUNT_TOO_SHORT")
            seen.add(e["barcode"])
            expect = "RED" if reasons else "PASS"
        if expect != e["expect"] or sorted(reasons) != sorted(e["reasons"]):
            wrong.append(e["id"][-4:])
    check("F5 seed expectations match the documented Score/Count/Duplicate/NO_READ rules", not wrong, str(wrong))
    ids = [e["id"] for e in seed["scan_events"]]
    check("F6 seed event IDs are unique UUIDs", len(set(ids)) == len(ids) and all(uuid.UUID(i) for i in ids))


def check_offline_migration_sql(root: Path) -> None:
    sys.path.insert(0, str(root / "backend"))
    import contextlib  # noqa: PLC0415
    import io  # noqa: PLC0415

    from alembic import command  # noqa: PLC0415
    from alembic.config import Config  # noqa: PLC0415

    config = Config(str(root / "backend/alembic.ini"))
    buffer = io.StringIO()
    config.output_buffer = buffer
    with contextlib.redirect_stdout(buffer):
        command.upgrade(config, "head", sql=True)
    sql = buffer.getvalue()
    tables = re.findall(r"CREATE TABLE (\w+)", sql)
    import demo_common as dc  # noqa: PLC0415
    check("G1 migrations 0001-0008 load and render offline (no database) creating exactly the application tables",
          set(tables) == set(dc.APPLICATION_TABLES) | {"alembic_version"} and "'0008'" in sql, f"{len(tables)} tables")


def check_zip(root: Path, zip_path: Path) -> None:
    import zipfile  # noqa: PLC0415

    recorded = Path(str(zip_path) + ".sha256").read_text(encoding="utf-8").split()
    lf_only = all(b"\r" not in p.read_bytes() for p in (Path(str(zip_path) + ".sha256"), root / "SHA256SUMS.txt"))
    check("H1 ZIP digest matches its .sha256 file; checksum files use LF (sha256sum -c compatible)",
          recorded == [sha256(zip_path), zip_path.name] and lf_only)
    package = {p.relative_to(root).as_posix(): sha256(p) for p in root.rglob("*") if p.is_file()}
    with zipfile.ZipFile(zip_path) as archive:
        bad = archive.testzip()
        entries = {}
        for info in archive.infolist():
            prefix, _, rel = info.filename.partition("/")
            if prefix != root.name or info.is_dir():
                entries["<bad>" + info.filename] = ""
                continue
            entries[rel] = hashlib.sha256(archive.read(info)).hexdigest()
    check("H2 ZIP holds exactly the package files, byte for byte, under one top folder", bad is None and entries == package,
          f"{len(entries)} entries")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--repo", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--zip", type=Path)
    args = parser.parse_args()
    root = args.candidate.resolve()
    before = {p.relative_to(root).as_posix(): p.stat().st_mtime_ns for p in root.rglob("*") if p.is_file()}

    for section in (lambda: check_contents(root, args.repo, args.commit), lambda: check_fake_only(root),
                    lambda: check_guard(root), lambda: check_refusals(root), lambda: check_static(root),
                    lambda: check_secrets(root, args.repo.resolve()), lambda: check_offline_migration_sql(root),
                    *([lambda: check_zip(root, args.zip.resolve())] if args.zip else [])):
        try:
            section()
        except Exception as exc:  # a crashing section is a failure, not a pass
            check(f"section crashed: {type(exc).__name__}: {exc}", False)

    after = {p.relative_to(root).as_posix(): p.stat().st_mtime_ns for p in root.rglob("*") if p.is_file()}
    check("Z1 the checks did not modify or add any file in the candidate", before == after,
          f"added={sorted(set(after) - set(before))[:5]}")
    failed = [n for n, ok, _ in RESULTS if not ok]
    print(f"\nSUMMARY: {len(RESULTS) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
