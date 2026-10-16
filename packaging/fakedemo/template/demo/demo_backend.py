"""Runs the Smart Track V2 backend for the INTERNAL FAKE DEMO. Started by scripts/Start-Demo.ps1.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

This is NOT backend/tests/fake_backend_server.py (the integration-test fixture,
which migrates and then drops its tables). This launcher never creates, drops,
migrates or empties anything. It:

1. reads the Demo database password from stdin (one line), never from the
   command line, the environment or a `.env` file;
2. builds Fake-only settings (development, 127.0.0.1, internal Fake endpoints
   on, scanner mode fake, no unimplemented features) and refuses otherwise;
3. verifies the exact Demo database identity and its schema (Alembic head
   0008, exactly the application tables) before serving anything;
4. serves on 127.0.0.1:<backend_port> until the stop file appears in the run
   directory (graceful: the server finishes requests and closes its pool).

Progress is written to <run dir>\\backend-status.json; logs to <run dir>\\logs.
"""

from __future__ import annotations

import argparse
import json
import os
import socket
import sys
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))

from demo_common import (  # noqa: E402
    DemoInstance,
    DemoRefused,
    LABEL,
    check_fake_only_settings,
    demo_settings,
    open_verified_database,
    read_password_from_stdin,
    scrub_environment,
    state_dir,
)

STOP_FILE = "backend.stop"
STATUS_FILE = "backend-status.json"
_STARTUP_SECONDS = 30
_GRACEFUL_SECONDS = 15


def _write_status(run_dir: Path, state: str, **extra: object) -> None:
    payload = {"state": state, "pid": os.getpid(), "label": LABEL,
               "at": datetime.now(timezone.utc).isoformat(), **extra}
    temporary = run_dir / (STATUS_FILE + ".tmp")
    temporary.write_text(json.dumps(payload), encoding="utf-8")
    temporary.replace(run_dir / STATUS_FILE)


def _run_dir(argument: str) -> Path:
    run_dir = Path(argument).resolve()
    expected = (state_dir() / "run").resolve()
    if run_dir != expected:
        raise DemoRefused("the run directory is not the Demo run directory")
    return run_dir


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--run-dir", required=True)
    args = parser.parse_args()

    scrub_environment()
    try:
        run_dir = _run_dir(args.run_dir)
    except DemoRefused as exc:
        print(f"REFUSED {exc}", flush=True)
        return 3
    (run_dir / "logs").mkdir(parents=True, exist_ok=True)
    stop_file = run_dir / STOP_FILE
    if stop_file.exists():
        stop_file.unlink()  # a stale request from an earlier run must not stop this one

    # The backend logs JSON lines to sys.stderr; keep them in a file of this run.
    log_path = run_dir / "logs" / f"backend-{datetime.now():%Y%m%d-%H%M%S}.log"
    sys.stderr = open(log_path, "a", encoding="utf-8", buffering=1)  # noqa: SIM115
    _write_status(run_dir, "checking")

    try:
        password = read_password_from_stdin()
        instance = DemoInstance.load()
        settings = demo_settings(instance, password)
        database = open_verified_database(instance, password, require_schema=True)
        del password
        database.dispose()  # the application builds its own pool from the same fixed URL
        check_fake_only_settings(settings)

        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):  # Windows: no sharing with a wildcard listener
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        try:
            listener.bind(("127.0.0.1", settings.port))
        except OSError:
            listener.close()
            raise DemoRefused(f"port {settings.port} on 127.0.0.1 is already in use") from None
    except DemoRefused as exc:
        _write_status(run_dir, "refused", reason=str(exc))
        print(f"REFUSED {exc}", file=sys.stderr, flush=True)
        return 3

    import uvicorn  # noqa: PLC0415

    from app.main import create_app  # noqa: PLC0415

    server = uvicorn.Server(uvicorn.Config(
        create_app(settings), log_config=None, access_log=False, proxy_headers=False))
    thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
    thread.start()
    deadline = time.monotonic() + _STARTUP_SECONDS
    while not server.started:
        if not thread.is_alive() or time.monotonic() > deadline:
            server.should_exit = True
            _write_status(run_dir, "refused", reason="the backend did not start")
            listener.close()
            return 4
        time.sleep(0.05)
    _write_status(run_dir, "serving", port=settings.port)

    try:
        while thread.is_alive():
            if stop_file.exists():
                _write_status(run_dir, "stopping")
                server.should_exit = True
                thread.join(timeout=_GRACEFUL_SECONDS)
                break
            time.sleep(0.5)
    except KeyboardInterrupt:
        server.should_exit = True
        thread.join(timeout=_GRACEFUL_SECONDS)
    finally:
        listener.close()
        try:
            stop_file.unlink()
        except FileNotFoundError:
            pass
    _write_status(run_dir, "stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
