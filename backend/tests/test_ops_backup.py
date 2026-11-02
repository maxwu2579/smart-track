"""Recovery boundary tests; all databases and processes are fakes in this file."""

import json
from pathlib import Path
from unittest.mock import MagicMock

import pytest

from app.ops import backup, cli
from app.ops.instance import Instance, InstanceRefused


@pytest.fixture
def instance(tmp_path):
    return Instance(tmp_path / "instance", "acceptance", "stv2-" + "a" * 32, 55555, 123, 18888, "recoverytest")


def fake_database(monkeypatch):
    database = MagicMock()
    monkeypatch.setattr(Instance, "verify", lambda *_: None)
    monkeypatch.setattr(backup, "heads", lambda _: ["0009"])
    monkeypatch.setattr(backup, "_tables", lambda _: ["alembic_version", "sample"])
    monkeypatch.setattr(backup, "_quiet", lambda _: None)
    monkeypatch.setattr(backup, "tools_directory", lambda _: Path("/fake-bin"))
    monkeypatch.setattr(backup, "_private_directory", lambda _: None)
    return database


def fake_archive(monkeypatch, instance, destination, database):
    calls = []

    def run(inst, folder, tool, args, **kwargs):
        calls.append((tool, args))
        if tool == "pg_dump":
            Path(args[args.index("--file") + 1]).write_bytes(b"PGDMP-test-only")

    monkeypatch.setattr(backup, "_run", run)
    backup.create_backup(instance, database, destination)
    return calls


def test_new_backup_is_validated_and_does_not_include_secrets(instance, tmp_path, monkeypatch):
    database = fake_database(monkeypatch)
    destination = tmp_path / "new-backup"
    calls = fake_archive(monkeypatch, instance, destination, database)
    manifest, dump = backup.validate_backup(instance, destination)
    assert manifest["schema_heads"] == ["0009"] and dump.read_bytes().startswith(b"PGDMP")
    assert [c[0] for c in calls] == ["pg_dump", "pg_restore"]
    assert sorted(p.name for p in destination.iterdir()) == ["database.dump", "manifest.json"]
    with pytest.raises(InstanceRefused):
        backup.create_backup(instance, database, destination)


@pytest.mark.parametrize("damage", ["hash", "identity", "schema", "missing-manifest"])
def test_damaged_backup_or_mismatched_schema_never_runs_restore(instance, tmp_path, monkeypatch, damage):
    database = fake_database(monkeypatch)
    destination = tmp_path / "archive"
    calls = fake_archive(monkeypatch, instance, destination, database)
    if damage == "hash":
        (destination / "database.dump").write_bytes(b"changed")
    elif damage == "missing-manifest":
        (destination / "manifest.json").unlink()
    else:
        manifest = json.loads((destination / "manifest.json").read_text())
        manifest["installation_id" if damage == "identity" else "schema_heads"] = "other" if damage == "identity" else ["0008"]
        (destination / "manifest.json").write_text(json.dumps(manifest))
    calls.clear()
    with pytest.raises(InstanceRefused):
        backup.restore_backup(instance, database, destination, confirmation=instance.installation_id)
    assert calls == []


def test_restore_requires_confirmation_and_saves_current_data_before_atomic_restore(instance, tmp_path, monkeypatch):
    database = fake_database(monkeypatch)
    source = tmp_path / "archive"
    calls = fake_archive(monkeypatch, instance, source, database)
    with pytest.raises(InstanceRefused):
        backup.restore_backup(instance, database, source, confirmation="wrong")
    calls.clear()
    safety = backup.restore_backup(instance, database, source, confirmation=instance.installation_id)
    assert (safety / "manifest.json").exists()
    assert [c[0] for c in calls] == ["pg_restore", "pg_dump", "pg_restore", "pg_restore"]
    assert "--single-transaction" in calls[-1][1] and "--exit-on-error" in calls[-1][1]


def test_failed_dump_never_publishes_a_manifest(instance, tmp_path, monkeypatch):
    database = fake_database(monkeypatch)
    monkeypatch.setattr(backup, "_run", lambda *_args, **_kwargs: (_ for _ in ()).throw(InstanceRefused("simulated dump failure")))
    destination = tmp_path / "incomplete"
    with pytest.raises(InstanceRefused):
        backup.create_backup(instance, database, destination)
    assert not (destination / "manifest.json").exists()


def test_database_operation_lock_prevents_concurrent_backend_or_restore(tmp_path):
    with backup.operation_lock(tmp_path):
        with pytest.raises(InstanceRefused):
            with backup.operation_lock(tmp_path):
                pytest.fail("lock admitted another owner")
    with backup.operation_lock(tmp_path):
        pass


def test_failed_preupgrade_backup_prevents_alembic_upgrade(instance, monkeypatch):
    from alembic import command

    database = fake_database(monkeypatch)
    monkeypatch.setattr(cli, "_open", lambda *a, **k: (None, database))
    monkeypatch.setattr(cli, "_expected_head", lambda: "0010")
    monkeypatch.setattr(backup, "create_backup", lambda *a, **k: (_ for _ in ()).throw(InstanceRefused("backup failed")))
    upgrade = MagicMock()
    monkeypatch.setattr(command, "upgrade", upgrade)
    with pytest.raises(InstanceRefused, match="backup failed"):
        cli._migrate(instance)
    upgrade.assert_not_called()
    database.dispose.assert_called_once()


def test_tool_failure_does_not_disclose_tool_output_or_password(instance, monkeypatch):
    import subprocess

    secret = "synthetic-password-never-log"
    monkeypatch.setattr(backup.dpapi, "read_protected", lambda *a: secret)
    captured = []
    def run(argv, **kwargs):
        captured.append((argv, kwargs["env"].copy()))
        return subprocess.CompletedProcess(argv, 1)
    monkeypatch.setattr(subprocess, "run", run)
    with pytest.raises(InstanceRefused) as failure:
        backup._run(instance, Path("/bin"), "pg_dump", ["--format=custom"])
    assert secret not in str(failure.value) and secret not in str(captured[0][0])
    assert captured[0][1]["PGPASSWORD"] == secret


def test_no_change_in_head_does_not_require_backup_tools(instance, monkeypatch):
    from alembic import command

    database = fake_database(monkeypatch)
    monkeypatch.setattr(cli, "_open", lambda *a, **k: (None, database))
    monkeypatch.setattr(cli, "_expected_head", lambda: "0009")
    monkeypatch.setattr(backup, "create_backup", lambda *a, **k: pytest.fail("unnecessary backup"))
    monkeypatch.setattr(command, "upgrade", lambda *_: None)
    assert cli._migrate(instance) == "0009"


def test_preupgrade_backup_completes_before_upgrade(instance, monkeypatch):
    from alembic import command

    database = fake_database(monkeypatch)
    sequence = []
    monkeypatch.setattr(cli, "_open", lambda *a, **k: (None, database))
    monkeypatch.setattr(cli, "_expected_head", lambda: "0010")
    monkeypatch.setattr(backup, "create_backup", lambda *a, **k: sequence.append("backup"))
    monkeypatch.setattr(command, "upgrade", lambda *_: sequence.append("upgrade"))
    assert cli._migrate(instance) == "0010"
    assert sequence == ["backup", "upgrade"]


def test_failed_safety_backup_blocks_destructive_restore(instance, tmp_path, monkeypatch):
    database = fake_database(monkeypatch)
    source = tmp_path / "archive"
    calls = fake_archive(monkeypatch, instance, source, database)
    monkeypatch.setattr(backup, "create_backup", lambda *a, **k: (_ for _ in ()).throw(InstanceRefused("safety backup failed")))
    calls.clear()
    with pytest.raises(InstanceRefused, match="safety backup failed"):
        backup.restore_backup(instance, database, source, confirmation=instance.installation_id)
    assert all("--clean" not in args for _, args in calls)
