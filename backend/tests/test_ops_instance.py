"""Same-machine installation identity (app.ops.instance): fixed names per kind and optional instance name."""

import json
from pathlib import Path

import pytest

from app.ops.instance import KINDS, MARKER, Instance, InstanceRefused, names


def test_each_kind_has_its_own_fixed_database_and_role() -> None:
    assert names("production", None) == ("smarttrack_v2", "smarttrack_v2_app")
    assert names("acceptance", None) == ("smarttrack_v2_acceptance", "smarttrack_v2_acceptance_app")
    assert names("acceptance", "pkg") == ("smarttrack_v2_acceptance_pkg", "smarttrack_v2_acceptance_pkg_app")
    assert names("production", "pkg") == ("smarttrack_v2_pkg", "smarttrack_v2_pkg_app")


@pytest.mark.parametrize("name", ["", "PKG", "a-b", "a" * 17, "x;drop"])
def test_an_instance_name_is_lowercase_letters_and_digits_only(name: str) -> None:
    with pytest.raises(InstanceRefused):
        names("acceptance", name)


def _write(root: Path, **changes: object) -> None:
    raw: dict[str, object] = {
        "marker": MARKER, "kind": "acceptance", "name": "pkg", "installation_id": "stv2-" + "0" * 32,
        "database": "smarttrack_v2_acceptance_pkg", "role": "smarttrack_v2_acceptance_pkg_app", "db_host": "127.0.0.1",
        "db_port": 5432, "database_oid": 1, "backend_port": 18093,
    }
    raw.update(changes)
    root.mkdir(parents=True, exist_ok=True)
    Instance.file(root).write_text(json.dumps(raw), encoding="utf-8")


def test_an_instance_file_must_name_exactly_its_kind_and_name(tmp_path: Path) -> None:
    _write(tmp_path)
    instance = Instance.load(tmp_path)
    assert (instance.database, instance.role, instance.name) == ("smarttrack_v2_acceptance_pkg", "smarttrack_v2_acceptance_pkg_app", "pkg")

    # A file that would point an acceptance (synthetic-allowed) installation at another database is refused.
    for changes in ({"database": KINDS["production"][0]}, {"name": None}, {"kind": "production"}, {"name": "Other"}):
        _write(tmp_path, **changes)
        with pytest.raises(InstanceRefused):
            Instance.load(tmp_path)


def test_an_unnamed_instance_file_without_the_name_key_still_loads(tmp_path: Path) -> None:
    _write(tmp_path, name=None, database="smarttrack_v2_acceptance", role="smarttrack_v2_acceptance_app")
    assert Instance.load(tmp_path).name is None


def test_only_acceptance_settings_allow_synthetic_scans(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    for kind in KINDS:
        instance = Instance(tmp_path, kind, "stv2-" + "0" * 32, 5432, 1, 18093)  # type: ignore[arg-type]
        monkeypatch.setattr(Instance, "database_url", lambda self: "postgresql://u:p@127.0.0.1:5432/d")
        settings = instance.settings()
        assert settings.is_production and settings.host == "127.0.0.1" and not settings.internal_fake_scan_enabled
        assert settings.synthetic_scans_allowed is (kind == "acceptance")


def _engineering(tmp_path: Path, *argv: str) -> tuple[int, str]:
    import contextlib
    import io

    from app.ops import cli

    _write(tmp_path)
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        try:
            code = cli.main(["--instance-root", str(tmp_path), "plc-engineering", *argv])
        except SystemExit as exc:
            code = int(exc.code)
    return code, out.getvalue()


def test_the_engineering_record_has_exactly_the_shape_the_client_reads(tmp_path: Path) -> None:
    code, out = _engineering(tmp_path, "--field-interface-confirmed", "yes", "--reject-window-ms", "1500", "--engineer", "PLC engineer (synthetic)")
    assert code == 0 and "No approval was given" in out
    record = json.loads((tmp_path / "client-state" / "plc-engineering.json").read_text(encoding="utf-8"))
    assert set(record) == {"Format", "FieldInterfaceConfirmed", "RejectTimeWindowMilliseconds", "ConfirmedBy", "SetAtUtc"}
    assert (record["Format"], record["FieldInterfaceConfirmed"], record["RejectTimeWindowMilliseconds"]) == (1, True, 1500)


@pytest.mark.parametrize("argv", [
    ("--field-interface-confirmed", "yes", "--engineer", "x"),                       # no window given at all
    ("--field-interface-confirmed", "yes", "--reject-window-ms", "1500"),            # no engineer
    ("--field-interface-confirmed", "yes", "--reject-window-ms", "0", "--engineer", "x"),
    ("--field-interface-confirmed", "yes", "--reject-window-ms", "600001", "--engineer", "x"),
])
def test_missing_or_invalid_engineering_values_are_refused_and_nothing_is_written(tmp_path: Path, argv: tuple[str, ...]) -> None:
    code, out = _engineering(tmp_path, *argv)
    assert code == 3 and out.startswith("REFUSED")
    assert not (tmp_path / "client-state" / "plc-engineering.json").exists()


def test_an_unset_window_is_recorded_as_not_set(tmp_path: Path) -> None:
    code, out = _engineering(tmp_path, "--field-interface-confirmed", "no", "--reject-window-ms", "unset", "--engineer", "x")
    assert code == 0 and "Reject time window NOT SET" in out


def test_the_scram_verifier_has_the_postgresql_format_and_never_contains_the_password() -> None:
    import re

    from app.ops.machine import scram_verifier

    password = "synthetic-password-for-tests-0123456789"
    verifier = scram_verifier(password)
    assert re.fullmatch(r"SCRAM-SHA-256\$4096:[A-Za-z0-9+/=]{24}\$[A-Za-z0-9+/=]{44}:[A-Za-z0-9+/=]{44}", verifier)
    assert password not in verifier and "'" not in verifier
    assert scram_verifier(password) != verifier  # a new salt each time


def test_the_machine_files_need_an_absolute_folder_and_a_valid_configuration(tmp_path: Path) -> None:
    from app.ops.machine import MachineFiles

    with pytest.raises(InstanceRefused):
        MachineFiles("relative\folder")
    files = MachineFiles(str(tmp_path))
    with pytest.raises(InstanceRefused, match="not installed"):
        files.load()
    files.config.write_text('{"marker": "other", "port": 1}', encoding="utf-8")
    with pytest.raises(InstanceRefused, match="not valid"):
        files.load()


def test_ops_output_on_a_pipe_is_utf8(tmp_path: Path) -> None:
    import subprocess
    import sys

    _write(tmp_path)
    result = subprocess.run([sys.executable, "-B", "-m", "app.ops", "--instance-root", str(tmp_path), "plc-engineering",
                             "--field-interface-confirmed", "no", "--reject-window-ms", "unset", "--engineer", "工程师甲"],
                            capture_output=True, cwd=Path(__file__).resolve().parents[1])
    assert result.returncode == 0
    assert "工程师甲" in result.stdout.decode("utf-8")
