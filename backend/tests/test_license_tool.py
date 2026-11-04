"""Owner tool tests: only ephemeral keys and temporary files."""
import base64
import csv
import importlib.util
import os
from datetime import UTC, datetime, timedelta
from pathlib import Path

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

from app.domain import license as rules

ROOT = Path(__file__).resolve().parents[2]


def module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec is not None and spec.loader is not None
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


@pytest.fixture
def tool():
    return module("synthetic_license_tool", ROOT / "tools" / "license_tool.py")


def test_public_rewrite_is_strict_and_refuses_replacement(tool):
    source = "# Written only by the Owner's license tool (step 5); do not edit by hand.\nLICENSE_PUBLIC_KEY: str | None = None\n"
    public = os.urandom(32)
    updated = tool.rewrite_public(source, public)
    assert tool.read_public(updated) == public
    with pytest.raises(tool.ToolError):
        tool.rewrite_public(source + "extra\n", public)
    with pytest.raises(tool.ToolError):
        tool.rewrite_public(updated, os.urandom(32))
    replacement = os.urandom(32)
    assert tool.read_public(tool.rewrite_public(updated, replacement, replace=True)) == replacement


def test_existing_private_key_is_refused_before_initialization(tool, tmp_path):
    path = tmp_path / "license_private_key.pem"
    path.write_bytes(b"synthetic-existing-data")
    source = "# Written only by the Owner's license tool (step 5); do not edit by hand.\nLICENSE_PUBLIC_KEY: str | None = None\n"
    with pytest.raises(tool.ToolError, match="私钥文件已存在"):
        tool.validate_init_target(path, source)
    assert path.read_bytes() == b"synthetic-existing-data"


def test_generated_license_round_trips_and_contains_expected_fields(tool):
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    machine = bytes.fromhex("A1B2C3D4E5F60718")
    moment = datetime(2026, 11, 4, 23, 55, tzinfo=UTC)
    text, key_id = tool.issue_code(private, machine, 30, moment)
    parsed = rules.parse_key(text)
    assert rules.verify_key(parsed, public)
    assert parsed.machine == machine and parsed.duration_days == 30 and parsed.key_id == key_id
    assert parsed.issued_date == moment.date()
    assert parsed.issued_date + timedelta(days=14) == datetime(2026, 11, 18, tzinfo=UTC).date()


def test_machine_id_parsing_is_strict(tool):
    expected = bytes.fromhex("A1B2C3D4E5F60718")
    for value in ("A1B2-C3D4-E5F6-0718", "a1b2-c3d4-e5f6-0718", "a1b2c3d4e5f60718"):
        assert tool.parse_machine(value) == expected
    for value in ("A1B2-C3D4-E5F6-071Z", "123", "A1B2--C3D4-E5F6-0718", "A1B2 C3D4 E5F6 0718"):
        with pytest.raises(tool.ToolError):
            tool.parse_machine(value)


def test_issue_metadata_excludes_code_and_private_key(tool, tmp_path):
    private = Ed25519PrivateKey.generate()
    machine = os.urandom(8)
    now = datetime(2026, 11, 4, tzinfo=UTC)
    code, key_id = tool.issue_code(private, machine, 7, now)
    encrypted = private.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
        serialization.BestAvailableEncryption(os.urandom(32)))
    path = tmp_path / "issued.csv"
    tool.append_issued(path, now, machine, 7, key_id, "synthetic note")
    text = path.read_text(encoding="utf-8-sig")
    assert code not in text and encrypted.decode("ascii") not in text
    rows = list(csv.DictReader(text.splitlines()))
    assert len(rows) == 1 and rows[0]["key_id"] == key_id.hex()
    assert rows[0]["machine_id"] == rules.format_machine_id(machine)


def test_build_preflight_rejects_missing_configuration():
    build = module("synthetic_package_build", ROOT / "packaging" / "same_machine" / "build.py")
    public_none = "LICENSE_PUBLIC_KEY: str | None = None\n"
    super_none = "BUILTIN_SUPER_PASSWORD_HASH: str | None = None\n"
    public_set = "LICENSE_PUBLIC_KEY: str | None = 'synthetic'\n"
    super_set = "BUILTIN_SUPER_PASSWORD_HASH: str | None = 'synthetic'\n"
    assert "license_tool.py init" in build.configuration_problem(public_none, super_set)
    assert "make_super_hash.py" in build.configuration_problem(public_set, super_none)
    assert build.configuration_problem(public_set, super_set) is None
    assert build.configuration_problem(public_set + "broken = (", super_set) is not None


def test_private_directory_cannot_be_in_repository(tool, monkeypatch):
    monkeypatch.setenv("USERPROFILE", str(ROOT))
    with pytest.raises(tool.ToolError):
        tool.private_directory()


def test_change_passphrase_keeps_the_same_key(tool):
    from cryptography.hazmat.primitives import serialization as ser
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey as Key
    private = Key.generate()
    pem = private.private_bytes(ser.Encoding.PEM, ser.PrivateFormat.PKCS8, ser.BestAvailableEncryption(b"old-passphrase-1"))
    renewed = tool.reencrypt_private(pem, "old-passphrase-1", "new-passphrase-2")
    loaded = ser.load_pem_private_key(renewed, password=b"new-passphrase-2")
    assert tool.public_bytes(loaded) == tool.public_bytes(private)
    with pytest.raises(tool.ToolError):
        tool.reencrypt_private(pem, "wrong-passphrase", "new-passphrase-2")
    with pytest.raises(tool.ToolError):
        tool.reencrypt_private(pem, "old-passphrase-1", "short")
