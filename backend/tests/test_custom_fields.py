"""Operator fixed fields: validation rules and HTTP refusals without a database (Phase 1.1G-M2).

The PostgreSQL behaviour (configuration, resolution, snapshots, replay,
concurrency, collation) is in test_custom_fields_integration.py.
"""

import uuid
from collections.abc import Callable, Iterator

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.domain.custom_fields import (
    RESERVED_FIXED_KEYS,
    SCOPE_PRECEDENCE,
    FieldScope,
    validate_fixed_name,
    validate_fixed_value,
    validate_scope,
)
from app.domain.product_configuration import InvalidConfigurationValueError
from tests.conftest import loopback_client
from tests.database_support import unreachable_database_url


@pytest.mark.parametrize("name", ["Brand", "brand", "Customer", "Line", "Country", "SAP", "Model.No-2_x", "a" * 32, "客户", "订单号_1", "客户.名称", "A", "㐀"])
def test_valid_names_are_kept_exactly(name: str) -> None:
    assert validate_fixed_name(name) == name


@pytest.mark.parametrize(
    "name",
    ["", " Brand", "Brand ", "1Brand", "_Brand", "Br and", "Br=and", "Ä", "İndex", "a" * 33, "1客户", "_x", "客 户", "客户\u3000", "Ｃustomer", "客户，名", "😀", "a\u0001", None, 7],
)
def test_invalid_names_are_refused_without_quoting_them(name: object) -> None:
    with pytest.raises(InvalidConfigurationValueError) as excinfo:
        validate_fixed_name(name)

    assert excinfo.value.field == "name"


@pytest.mark.parametrize(
    "name", ["Batch", "BATCH", "batch", "Product", "Factory", "Barcode", "OCR", "Score", "count", "Timestamp", "Captured", "Result", "Reasons"]
)
def test_reserved_names_are_refused_in_any_ascii_case(name: str) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="reserved"):
        validate_fixed_name(name)


def test_fixed_name_is_normalized_before_validation_and_keying() -> None:
    # U+212A has a canonical NFC mapping to ASCII K.
    from app.domain.camera_fields import name_key
    normalized = validate_fixed_name("\u212Austomer")
    assert normalized == "Kustomer"
    assert name_key(normalized) == name_key(validate_fixed_name("kustomer"))


def test_camera_name_rule_remains_ascii() -> None:
    from app.domain.camera_fields import is_valid_name
    assert not is_valid_name("客户")
    assert is_valid_name("A" * 64)


def test_the_reserved_list_is_the_design_list() -> None:
    assert RESERVED_FIXED_KEYS == {
        "timestamp", "captured", "factory", "product", "batch", "barcode", "ocr", "score", "count", "result", "reasons",
    }


@pytest.mark.parametrize("value", ["MOTUL", "ABC Company", "A", "Malaysia", "00114503", "=1+1", " padded ", "中文", "x" * 256])
def test_valid_values_are_kept_exactly(value: str) -> None:
    assert validate_fixed_value(value) == value


@pytest.mark.parametrize("value", ["", "x" * 257, "a\u0007b", "tab\there", "cr\rhere", "c1\u0085", None, 3])
def test_invalid_values_are_refused(value: object) -> None:
    with pytest.raises(InvalidConfigurationValueError) as excinfo:
        validate_fixed_value(value)

    assert excinfo.value.field == "value"
    assert "\u0007" not in excinfo.value.message


def test_scopes_and_precedence() -> None:
    assert [validate_scope(s) for s in ("FACTORY", "PRODUCT", "BATCH")] == list(FieldScope)
    for bad in ("factory", "LINE", "", None):
        with pytest.raises(InvalidConfigurationValueError):
            validate_scope(bad)
    # D7: Batch > Product > Factory.
    assert SCOPE_PRECEDENCE[FieldScope.BATCH] > SCOPE_PRECEDENCE[FieldScope.PRODUCT] > SCOPE_PRECEDENCE[FieldScope.FACTORY]


# --- HTTP: refused before any database access -------------------------------------


@pytest.fixture
def api(make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    app = make_app(database_url=unreachable_database_url())
    with loopback_client(app) as client:
        yield client


FACTORY = str(uuid.uuid4())


@pytest.mark.parametrize(
    "body",
    [
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Batch", "value": "SECRET-VALUE"},
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Br and", "value": "SECRET-VALUE"},
        {"scope": "LINE", "target_id": FACTORY, "name": "Brand", "value": "SECRET-VALUE"},
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Brand", "value": ""},
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Brand", "value": "SECRET\u0007VALUE"},
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Brand", "value": 5},
        {"scope": "FACTORY", "target_id": "not-a-uuid", "name": "Brand", "value": "SECRET-VALUE"},
        {"scope": "FACTORY", "target_id": FACTORY, "name": "Brand", "value": "SECRET-VALUE", "extra": 1},
    ],
)
def test_an_invalid_create_is_422_without_echo(api: TestClient, body: dict[str, object]) -> None:
    response = api.post(f"/api/v1/factories/{FACTORY}/custom-fields", json=body)

    assert response.status_code == 422
    assert "SECRET" not in response.text


@pytest.mark.parametrize(
    "body",
    [
        {"expected_version": 0, "name": "Brand", "value": "SECRET-VALUE", "enabled": True},
        {"expected_version": True, "name": "Brand", "value": "SECRET-VALUE", "enabled": True},
        {"expected_version": 1, "name": "Brand", "value": "SECRET-VALUE", "enabled": "yes"},
        {"expected_version": 1, "name": "score", "value": "SECRET-VALUE", "enabled": True},
        {"name": "Brand", "value": "SECRET-VALUE", "enabled": True},
    ],
)
def test_an_invalid_change_is_422_without_echo(api: TestClient, body: dict[str, object]) -> None:
    response = api.post(f"/api/v1/custom-fields/{uuid.uuid4()}/versions", json=body)

    assert response.status_code == 422
    assert "SECRET" not in response.text
