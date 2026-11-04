import base64
import hashlib
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace

import pytest
from app.domain import accounts


def user(role, factory="one", id="one", export=False):
    return SimpleNamespace(role=role, factory_id=factory, id=id, can_export_history=export)


def test_password_hash_and_verify():
    encoded = accounts.hash_password("ordinary password")
    assert encoded.startswith("pbkdf2_sha256$600000$")
    assert accounts.verify_password("ordinary password", encoded)
    assert not accounts.verify_password("different", encoded)
    assert not accounts.verify_password("anything", "malformed")


def test_previous_iteration_count_is_supported():
    salt = b"a" * 16
    digest = hashlib.pbkdf2_hmac("sha256", b"old password", salt, 1000)
    encoded = f"pbkdf2_sha256$1000${base64.b64encode(salt).decode()}${base64.b64encode(digest).decode()}"
    assert accounts.verify_password("old password", encoded)


@pytest.mark.parametrize("value,expected", [("abcdefgh", True), (" " * 8, False), ("1234567", False), ("x" * 129, False)])
def test_password_rules(value, expected):
    assert accounts.valid_password(value) is expected


def test_username_rules():
    assert accounts.valid_username("Alice_1.name-2")
    for invalid in ("", "1name", "a b", "汉字", "a" * 65):
        assert not accounts.valid_username(invalid)


def test_management_and_export_permissions():
    admin = user("FACTORY_ADMIN")
    assert accounts.can_manage(admin, user("OPERATOR", id="two"))
    assert not accounts.can_manage(admin, user("OPERATOR", factory="other"))
    assert not accounts.can_manage(admin, user("FACTORY_ADMIN"))
    assert not accounts.can_manage(user("SUPER"), user("SUPER"))
    assert not accounts.can_manage(user("SUPER"), user("OPERATOR"), disabling=True)
    assert accounts.can_export(admin) and not accounts.can_export(user("OPERATOR"))


def test_lock_calculation():
    now = datetime.now(UTC)
    assert accounts.lock_after_failure(3, now) == (4, None)
    assert accounts.lock_after_failure(4, now) == (5, now + timedelta(minutes=5))


def test_builtin_super_rewrite_accepts_exact_template_only():
    import importlib.util
    import secrets
    from pathlib import Path

    root = Path(__file__).resolve().parents[2]
    spec = importlib.util.spec_from_file_location("owner_hash_tool", root / "tools" / "make_super_hash.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    source = (root / "backend" / "app" / "domain" / "builtin_super.py").read_text(encoding="utf-8")
    ephemeral = secrets.token_urlsafe(32)
    digest = accounts.hash_password(ephemeral)
    output = module.rewrite_contents(source, "NewSuper", digest)
    assert 'BUILTIN_SUPER_USERNAME = "NewSuper"' in output
    assert digest in output
    does_not_contain_secret = ephemeral not in output
    assert does_not_contain_secret
    assert module.rewrite_contents(output, "OtherSuper", digest).count("BUILTIN_SUPER_USERNAME") == 1
    with pytest.raises(ValueError):
        module.rewrite_contents(source + "unexpected\n", "NewSuper", digest)
