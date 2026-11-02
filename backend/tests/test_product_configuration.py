"""Factory, Product and Barcode Profile configuration, checked without PostgreSQL.

Value rules, request validation and route availability. Storage, constraints and
versioning against a real server are in test_product_configuration_integration.py.
"""

import uuid
from collections.abc import Callable, Iterator
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.application import product_configuration as use_cases
from app.domain.product_configuration import (
    CODE_MAX_LENGTH,
    NAME_MAX_LENGTH,
    InvalidConfigurationValueError,
    validate_barcode_format,
    validate_code,
    validate_expected_camera_count,
    validate_min_camera_score,
    validate_name,
)
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError
from tests.conftest import loopback_client
from tests.database_support import DB_PASSWORD, unreachable_database_url

SYNTHETIC_INPUT = "SYNTHETIC_REJECTED_INPUT_6b1d"
PRODUCT_ID = "00000000-0000-4000-8000-000000000001"
PROFILE_VERSIONS = f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions"
VALID_PROFILE = {"min_camera_score": 30, "expected_camera_count": 12, "barcode_format": {}}


# --- codes and names -------------------------------------------------------


@pytest.mark.parametrize(
    "code", ["F1", "LINE 1", "0012", "abc", "ABC", "产品-A", "x" * CODE_MAX_LENGTH]
)
def test_code_is_accepted_and_returned_unchanged(code: str) -> None:
    assert validate_code(code) == code


@pytest.mark.parametrize(
    "code",
    ["", "   ", " F1", "F1 ", "\tF1", "F1\n", "F\x001", "F​1", "x" * (CODE_MAX_LENGTH + 1)],
    ids=["empty", "blank", "leading", "trailing", "tab", "newline", "nul", "zero-width", "long"],
)
def test_code_is_rejected_not_corrected(code: str) -> None:
    with pytest.raises(InvalidConfigurationValueError) as excinfo:
        validate_code(code)
    assert excinfo.value.field == "code"


@pytest.mark.parametrize("code", [None, 12, 1.5, True, b"F1", ["F1"]])
def test_code_must_be_text(code: object) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="must be text"):
        validate_code(code)


def test_name_follows_the_same_rules_with_its_own_length() -> None:
    assert validate_name("x" * NAME_MAX_LENGTH) == "x" * NAME_MAX_LENGTH
    for name in ("", "  ", " padded", "x" * (NAME_MAX_LENGTH + 1), "line\nbreak"):
        with pytest.raises(InvalidConfigurationValueError) as excinfo:
            validate_name(name)
        assert excinfo.value.field == "name"


def test_rejection_message_never_quotes_the_value() -> None:
    with pytest.raises(InvalidConfigurationValueError) as excinfo:
        validate_code(f" {SYNTHETIC_INPUT}")
    assert SYNTHETIC_INPUT not in str(excinfo.value)


# --- minimum Camera Score threshold ----------------------------------------


@pytest.mark.parametrize(
    "score", ["30", "30.50", "0", "0.0001", "-5", "50", "99999999.9999", "1E+3"]
)
def test_threshold_is_accepted_exactly_as_written(score: str) -> None:
    value = Decimal(score)

    result = validate_min_camera_score(value)

    # Same digits and same scale: nothing is rounded or normalised.
    assert result.as_tuple() == value.as_tuple()


def test_threshold_has_no_built_in_value() -> None:
    # 30 is a proposed initial value for people creating a profile. It is not a
    # default of the rules: a threshold other than 30 is just as valid, and no
    # function here returns 30 unless it was given 30.
    assert validate_min_camera_score(Decimal("42")) == Decimal("42")
    for missing in (None, "", "30"):
        with pytest.raises(InvalidConfigurationValueError):
            validate_min_camera_score(missing)


@pytest.mark.parametrize(
    "score",
    [Decimal("NaN"), Decimal("sNaN"), Decimal("Infinity"), Decimal("-Infinity")],
)
def test_threshold_must_be_finite(score: Decimal) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="finite"):
        validate_min_camera_score(score)


@pytest.mark.parametrize("score", [Decimal("30.00001"), Decimal("123456789"), Decimal("1E+9")])
def test_threshold_precision_is_limited(score: Decimal) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="at most"):
        validate_min_camera_score(score)


@pytest.mark.parametrize("score", [None, 30, 30.0, "30", True])
def test_threshold_must_be_a_decimal(score: object) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="decimal number"):
        validate_min_camera_score(score)


# --- Expected Camera Count -------------------------------------------------


@pytest.mark.parametrize("count", [1, 12, 2_147_483_647])
def test_expected_count_is_accepted(count: int) -> None:
    assert validate_expected_camera_count(count) == count


@pytest.mark.parametrize("count", [0, -1, 2_147_483_648])
def test_expected_count_out_of_range_is_rejected(count: int) -> None:
    # Zero would switch the Count check off without anyone deciding that.
    with pytest.raises(InvalidConfigurationValueError, match="between"):
        validate_expected_camera_count(count)


@pytest.mark.parametrize("count", [None, 12.0, "12", True, Decimal("12")])
def test_expected_count_must_be_a_whole_number(count: object) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="whole number"):
        validate_expected_camera_count(count)


# --- Barcode format --------------------------------------------------------


def test_empty_barcode_format_is_accepted() -> None:
    assert validate_barcode_format({}) == {}


@pytest.mark.parametrize(
    "barcode_format",
    [{"length": 12}, {"pattern": "^[0-9]+$"}, {"unknown": None}],
)
def test_undefined_barcode_format_options_are_rejected(barcode_format: dict[str, object]) -> None:
    # The options are not specified yet (P-11); none is guessed.
    with pytest.raises(InvalidConfigurationValueError, match="not defined yet"):
        validate_barcode_format(barcode_format)


@pytest.mark.parametrize("barcode_format", [None, [], "", "{}", 0])
def test_barcode_format_must_be_an_object(barcode_format: object) -> None:
    with pytest.raises(InvalidConfigurationValueError, match="must be an object"):
        validate_barcode_format(barcode_format)


# --- use cases validate before touching the database -----------------------


@pytest.fixture
def unreachable() -> Iterator[Database]:
    database = Database(unreachable_database_url())
    yield database
    database.dispose()


def test_invalid_values_are_rejected_before_any_connection(unreachable: Database) -> None:
    product_id = uuid.uuid4()
    valid = {
        "product_id": product_id,
        "min_camera_score": Decimal("30"),
        "expected_camera_count": 12,
        "barcode_format": {},
    }

    # Each raises the value error, not DatabaseUnavailableError: nothing was opened.
    with pytest.raises(InvalidConfigurationValueError):
        use_cases.create_factory(unreachable, code=" F1", name="Factory")
    with pytest.raises(InvalidConfigurationValueError):
        use_cases.create_product(unreachable, factory_id=uuid.uuid4(), code="P1", name="")
    for field, bad in (
        ("min_camera_score", None),
        ("expected_camera_count", None),
        ("expected_camera_count", 0),
        ("barcode_format", None),
        ("barcode_format", {"length": 12}),
    ):
        with pytest.raises(InvalidConfigurationValueError) as excinfo:
            use_cases.create_barcode_profile_version(unreachable, **{**valid, field: bad})
        assert excinfo.value.field == field
    assert unreachable.engine.pool.checkedout() == 0


# --- HTTP: request validation ----------------------------------------------


@pytest.fixture
def api(make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    # A database is configured but nothing listens there. Requests that are
    # rejected by validation never reach it; the others answer 503.
    with loopback_client(make_app(database_url=unreachable_database_url())) as client:
        yield client


@pytest.mark.parametrize("missing", ["min_camera_score", "expected_camera_count", "barcode_format"])
def test_profile_setting_left_out_is_an_error_not_a_default(api: TestClient, missing: str) -> None:
    body = {key: value for key, value in VALID_PROFILE.items() if key != missing}

    response = api.post(PROFILE_VERSIONS, json=body)

    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"
    assert response.json()["details"] == [{"field": f"body.{missing}", "message": "Field required"}]


@pytest.mark.parametrize(
    ("field", "value"),
    [
        ("min_camera_score", None),
        ("min_camera_score", "thirty"),
        ("min_camera_score", True),
        ("min_camera_score", "NaN"),
        ("min_camera_score", "30.00001"),
        ("expected_camera_count", None),
        ("expected_camera_count", 0),
        ("expected_camera_count", -3),
        ("expected_camera_count", 12.5),
        ("expected_camera_count", "12"),
        ("expected_camera_count", True),
        ("barcode_format", None),
        ("barcode_format", []),
        ("barcode_format", {"length": 12}),
    ],
)
def test_invalid_profile_setting_is_rejected(api: TestClient, field: str, value: object) -> None:
    response = api.post(PROFILE_VERSIONS, json={**VALID_PROFILE, field: value})

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert [detail["field"] for detail in body["details"]] == [f"body.{field}"]


def test_unknown_profile_field_is_rejected(api: TestClient) -> None:
    response = api.post(PROFILE_VERSIONS, json={**VALID_PROFILE, "default_score": 30})

    assert response.status_code == 422
    assert response.json()["details"][0]["field"] == "body.default_score"


@pytest.mark.parametrize(
    "body",
    [
        {"name": "Factory"},
        {"code": "F1"},
        {"code": "", "name": "Factory"},
        {"code": " F1", "name": "Factory"},
        {"code": "F1", "name": "   "},
        {"code": 12, "name": "Factory"},
        {"code": "F1", "name": "Factory", "id": "00000000-0000-4000-8000-000000000009"},
        {"code": "x" * (CODE_MAX_LENGTH + 1), "name": "Factory"},
    ],
)
def test_invalid_factory_is_rejected(api: TestClient, body: dict[str, object]) -> None:
    response = api.post("/api/v1/factories", json=body)

    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"


def test_validation_error_does_not_echo_the_rejected_value(api: TestClient) -> None:
    for body in (
        {"code": f" {SYNTHETIC_INPUT}", "name": "Factory"},
        {"code": "F1", "name": SYNTHETIC_INPUT, SYNTHETIC_INPUT: 1},
    ):
        response = api.post("/api/v1/factories", json=body)
        assert response.status_code == 422
        assert SYNTHETIC_INPUT not in response.json()["message"]
        assert all(SYNTHETIC_INPUT not in d["message"] for d in response.json()["details"])

    response = api.post(
        PROFILE_VERSIONS, json={**VALID_PROFILE, "min_camera_score": SYNTHETIC_INPUT}
    )
    assert response.status_code == 422
    assert SYNTHETIC_INPUT not in response.text


def test_identifier_in_the_path_must_be_a_uuid(api: TestClient) -> None:
    for path in (
        "/api/v1/factories/not-a-uuid",
        "/api/v1/products/not-a-uuid",
        "/api/v1/products/not-a-uuid/barcode-profile",
        f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions/latest",
    ):
        assert api.get(path).status_code == 422


def test_there_is_no_update_or_delete(api: TestClient) -> None:
    for method in ("put", "patch", "delete"):
        for path in (
            f"/api/v1/factories/{PRODUCT_ID}",
            f"/api/v1/products/{PRODUCT_ID}",
            f"/api/v1/products/{PRODUCT_ID}/barcode-profile",
            f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions/1",
        ):
            assert getattr(api, method)(path).status_code == 405


# --- HTTP: database not usable ---------------------------------------------


def test_unreachable_database_is_503_without_details(api: TestClient) -> None:
    for response in (
        api.get("/api/v1/factories"),
        api.post("/api/v1/factories", json={"code": "F1", "name": "Factory"}),
        api.get(f"/api/v1/products/{PRODUCT_ID}/barcode-profile"),
        api.post(PROFILE_VERSIONS, json=VALID_PROFILE),
    ):
        assert response.status_code == 503
        assert response.json()["message"] == "The database is not available."
        for forbidden in (DB_PASSWORD, "synthetic_user", "127.0.0.1"):
            assert forbidden not in response.text


def test_database_not_configured_is_503(app: FastAPI) -> None:
    with loopback_client(app) as client:
        response = client.get("/api/v1/factories")

    assert response.status_code == 503
    assert response.json()["error_code"] == "service_unavailable"


def test_unknown_commit_outcome_is_not_reported_as_a_failure_to_save(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    def unknown(*args: object, **kwargs: object) -> None:
        raise DatabaseCommitOutcomeUnknownError()

    monkeypatch.setattr(use_cases, "create_factory", unknown)

    response = api.post("/api/v1/factories", json={"code": "F1", "name": "Factory"})

    assert response.status_code == 500
    body = response.json()
    assert body["error_code"] == "commit_outcome_unknown"
    assert "not known whether" in body["message"]
    assert "Check the current data before retrying" in body["message"]


# --- HTTP: no unauthenticated configuration in production ------------------


def test_configuration_endpoints_require_a_station_credential_in_production(
    make_app: Callable[..., FastAPI],
) -> None:
    app = make_app(
        environment="production",
        installation_id="synthetic-installation",
        database_url=unreachable_database_url(),
    )

    # A local connection without a station credential (revision 0009): refused before
    # anything is read.
    with loopback_client(app) as client:
        responses = [
            client.get("/api/v1/factories"),
            client.post("/api/v1/factories", json={"code": "F1", "name": "Factory"}),
            client.get(f"/api/v1/factories/{PRODUCT_ID}/products"),
            client.get(f"/api/v1/products/{PRODUCT_ID}"),
            client.get(f"/api/v1/products/{PRODUCT_ID}/barcode-profile"),
            client.post(PROFILE_VERSIONS, json=VALID_PROFILE),
            client.get(PROFILE_VERSIONS),
        ]
        health = client.get("/api/v1/health")

    assert [response.status_code for response in responses] == [401] * len(responses)
    assert health.status_code == 200
