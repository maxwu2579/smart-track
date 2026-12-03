"""serve --migrate (the launcher's start): the packaged migrations run first, in the same backend process."""

import contextlib
import io
import json
import sys
from pathlib import Path
from types import SimpleNamespace

import pytest
from sqlalchemy.exc import OperationalError

from app.ops import cli
from app.ops.instance import Instance, InstanceRefused


def _serve(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, migrate, *argv: str) -> tuple[int, list[object], dict]:
    instance = SimpleNamespace(run_dir=tmp_path / "run", log_dir=tmp_path / "logs")
    calls: list[object] = []
    monkeypatch.setattr(sys, "stderr", sys.stderr)  # serve sends stderr to its log; restored afterwards
    monkeypatch.setattr(Instance, "check_root", staticmethod(lambda root: Path(root)))
    monkeypatch.setattr(Instance, "load", staticmethod(lambda root: instance))

    def status() -> str:
        return json.loads((instance.run_dir / cli.STATUS_FILE).read_text(encoding="utf-8"))["state"]

    def fake_migrate(target, *, pg_bin=None):
        calls.append(("migrate", status(), pg_bin))
        return migrate()

    def fake_open(target, *, require_head):
        calls.append(("open", status(), require_head))
        raise InstanceRefused("stop before serving")

    monkeypatch.setattr(cli, "_migrate", fake_migrate)
    monkeypatch.setattr(cli, "_open", fake_open)
    with contextlib.redirect_stdout(io.StringIO()):
        try:
            code = cli.main(["--instance-root", str(tmp_path), "serve", *argv])
        except SystemExit as exc:
            code = int(exc.code)
    return code, calls, json.loads((instance.run_dir / cli.STATUS_FILE).read_text(encoding="utf-8"))


def test_serve_with_migrate_migrates_before_the_head_check(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    code, calls, final = _serve(tmp_path, monkeypatch, lambda: "head", "--migrate")
    assert calls == [("migrate", "migrating", None), ("open", "checking", True)]
    assert (code, final["state"], final["reason"]) == (3, "refused", "stop before serving")


def test_serve_without_migrate_only_checks_the_head(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    code, calls, _ = _serve(tmp_path, monkeypatch, lambda: "head")
    assert calls == [("open", "checking", True)]
    assert code == 3


def test_a_refused_migration_stops_the_start_with_its_reason(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def refuse() -> str:
        raise InstanceRefused("migration failed: example")

    code, calls, final = _serve(tmp_path, monkeypatch, refuse, "--migrate")
    assert [c[0] for c in calls] == ["migrate"]
    assert (code, final["state"], final["reason"]) == (3, "refused", "migration failed: example")


def test_an_unexpected_migration_error_does_not_leave_the_state_migrating(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def fail() -> str:
        raise OperationalError("statement", {}, Exception("hidden"))

    code, _, final = _serve(tmp_path, monkeypatch, fail, "--migrate")
    assert code == 3
    assert final["state"] == "refused"
    assert "hidden" not in final["reason"]
