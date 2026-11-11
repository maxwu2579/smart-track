"""History query (Phase 1.1G-M3-1) without a database: filters, cursor, row building, HTTP refusals.

The PostgreSQL behaviour (ordering, paging, pinning, History ON/OFF, plans) is in
tests/test_history_integration.py.
"""

import base64
import uuid
from collections.abc import Callable
from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal
from types import SimpleNamespace
from typing import Any

import pytest
from fastapi import FastAPI

from app.application import history
from app.application.history import (
    ColumnValue,
    HistoryColumn,
    HistoryFilters,
    InvalidHistoryQueryError,
    SourcedField,
    StoredHistoryShapeError,
    _Cursor,
)
from app.domain.scan_event import RedReason, RejectState, ScanResult
from tests.conftest import loopback_client
from tests.database_support import unreachable_database_url

SECRET = "SYNTHETIC_FILTER_VALUE_8e1d"
T0 = datetime(2026, 3, 4, 5, 6, 7, 123456, tzinfo=UTC)
EVENT = uuid.UUID("00000000-0000-4000-9000-000000000001")
BATCH = uuid.UUID("00000000-0000-4000-8003-000000000001")
PRODUCT = uuid.UUID("00000000-0000-4000-8001-000000000001")


# --- filters ----------------------------------------------------------------------------------


@pytest.mark.parametrize("field", ["recorded_from", "recorded_to"])
def test_a_time_bound_without_a_time_zone_is_refused(field: str) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        HistoryFilters(**{field: datetime(2026, 1, 1)}).validate()
    assert excinfo.value.field == field


@pytest.mark.parametrize("delta", [timedelta(0), timedelta(seconds=-1)])
def test_an_empty_or_reversed_time_range_is_refused(delta: timedelta) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        HistoryFilters(recorded_from=T0, recorded_to=T0 + delta).validate()
    assert excinfo.value.field == "recorded_to"


def test_time_bounds_in_any_zone_are_the_same_instant() -> None:
    plus8 = T0.astimezone(timezone(timedelta(hours=8)))
    assert HistoryFilters(recorded_from=T0).digest() == HistoryFilters(recorded_from=plus8).digest()
    HistoryFilters(recorded_from=plus8, recorded_to=T0 + timedelta(microseconds=1)).validate()


# Instants whose UTC time is outside year 1..9999: Python cannot hold them (OverflowError, HTTP 500 before the fix).
UTC_OUT_OF_RANGE = [
    ("recorded_from", "0001-01-01T00:00:00+01:00"),
    ("recorded_from", "0001-01-01T00:59:59.999999+01:00"),
    ("recorded_from", "0001-01-01T00:00:00+23:59"),
    ("recorded_to", "9999-12-31T23:59:59.999999-01:00"),
    ("recorded_to", "9999-12-31T23:00:00-01:00"),
    ("recorded_to", "9999-12-31T00:01:00-23:59"),
]

# Legitimate extremes: their UTC time is still within year 1..9999.
UTC_IN_RANGE = [
    "0001-01-01T00:00:00+00:00",
    "0001-01-01T00:00:00-01:00",
    "0001-01-01T01:00:00+01:00",
    "9999-12-31T23:59:59.999999+00:00",
    "9999-12-31T23:59:59.999999+01:00",
    "9999-12-31T22:59:59.999999-01:00",
    "9999-12-31T00:00:00-23:59",  # 9999-12-31T23:59:00Z
]


@pytest.mark.parametrize("field, value", UTC_OUT_OF_RANGE)
def test_a_bound_outside_the_utc_range_is_refused_as_invalid(field: str, value: str) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        HistoryFilters(**{field: datetime.fromisoformat(value)}).validate()
    assert excinfo.value.field == field
    assert value[:4] not in excinfo.value.message


@pytest.mark.parametrize("field, value", UTC_OUT_OF_RANGE)
def test_a_bound_outside_the_utc_range_is_refused_before_the_database_is_touched(field: str, value: str) -> None:
    other = {"recorded_to": datetime(2026, 1, 1, tzinfo=UTC)} if field == "recorded_from" else {
        "recorded_from": datetime(2026, 1, 1, tzinfo=UTC)
    }
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        history.list_history(None, HistoryFilters(**{field: datetime.fromisoformat(value)}, **other))  # type: ignore[arg-type]
    assert excinfo.value.field == field


def test_both_sols_bounds_together_are_refused_on_the_first_one() -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        HistoryFilters(
            recorded_from=datetime.fromisoformat("0001-01-01T00:00:00+01:00"),
            recorded_to=datetime.fromisoformat("9999-12-31T23:59:59.999999-01:00"),
        ).validate()
    assert excinfo.value.field == "recorded_from"


@pytest.mark.parametrize("value", UTC_IN_RANGE)
def test_a_legitimate_extreme_bound_is_kept_to_the_microsecond(value: str) -> None:
    moment = datetime.fromisoformat(value)
    for filters in (HistoryFilters(recorded_from=moment), HistoryFilters(recorded_to=moment)):
        filters.validate()
        filters.digest()
    # The same instant written in UTC binds the same sequence; one microsecond later does not.
    utc = moment.astimezone(UTC)
    assert HistoryFilters(recorded_from=moment).digest() == HistoryFilters(recorded_from=utc).digest()
    if utc < datetime.max.replace(tzinfo=UTC):
        later = HistoryFilters(recorded_from=utc + timedelta(microseconds=1)).digest()
        assert later != HistoryFilters(recorded_from=moment).digest()


def test_the_widest_legitimate_range_is_accepted() -> None:
    HistoryFilters(
        recorded_from=datetime.fromisoformat("0001-01-01T00:00:00+00:00"),
        recorded_to=datetime.fromisoformat("9999-12-31T23:59:59.999999+00:00"),
    ).validate()


@pytest.mark.parametrize("barcode", ["", "x" * 257, "A\x00B"])
def test_an_empty_overlong_or_nul_barcode_is_refused(barcode: str) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        HistoryFilters(barcode=barcode).validate()
    assert excinfo.value.field == "barcode"
    assert barcode not in str(excinfo.value) or barcode == ""


def test_the_barcode_filter_is_exact_case_and_whitespace_included() -> None:
    digests = {HistoryFilters(barcode=b).digest() for b in ("SYN-001", "syn-001", " SYN-001", "SYN-001 ", "0SYN-001")}
    assert len(digests) == 5
    for barcode in ("SYN-001", "00114503", "ÅÅ"):
        HistoryFilters(barcode=barcode).validate()


def test_the_digest_binds_every_filter_and_never_contains_a_value() -> None:
    base = HistoryFilters()
    variants = [
        HistoryFilters(batch_id=BATCH),
        HistoryFilters(product_id=PRODUCT),
        HistoryFilters(recorded_from=T0),
        HistoryFilters(recorded_to=T0),
        HistoryFilters(barcode=SECRET),
        HistoryFilters(result=ScanResult.RED),
        HistoryFilters(reason=RedReason.LOW_SCORE),
    ]
    digests = {base.digest(), *(v.digest() for v in variants)}
    assert len(digests) == len(variants) + 1
    assert all(len(d) == 32 and SECRET not in d for d in digests)
    # A separator inside the Barcode cannot imitate another filter.
    assert HistoryFilters(barcode="a\nresult=RED").digest() != HistoryFilters(barcode="a", result=ScanResult.RED).digest()


# --- cursor -----------------------------------------------------------------------------------


def _cursor(**changes: Any) -> _Cursor:
    values: dict[str, Any] = {
        "recorded": T0, "source_event_id": EVENT, "filters_digest": HistoryFilters().digest(), "pin": None, "pin_count": 0,
    }
    values.update(changes)
    return _Cursor(**values)


@pytest.mark.parametrize("pin, count", [(None, 0), (17, 3)])
def test_a_cursor_round_trips_with_full_microseconds(pin: int | None, count: int) -> None:
    cursor = _cursor(pin=pin, pin_count=count)
    decoded = _Cursor.decode(cursor.encode())
    assert decoded == cursor
    assert decoded.recorded.microsecond == 123456


def test_a_cursor_keeps_the_instant_whatever_the_zone_it_was_made_from() -> None:
    plus8 = _cursor(recorded=T0.astimezone(timezone(timedelta(hours=8))))
    assert plus8.encode() == _cursor().encode()


def _raw(text: str) -> str:
    return base64.urlsafe_b64encode(text.encode("ascii")).decode("ascii")


@pytest.mark.parametrize(
    "text",
    [
        "",
        "not base64 !",
        _raw("h1|1|2|3"),
        _raw(f"h2|1772600767123456|{EVENT}|{'a' * 32}|-|0"),
        _raw(f"h1|-5|{EVENT}|{'a' * 32}|-|0"),
        _raw(f"h1|1772600767123456|not-a-uuid|{'a' * 32}|-|0"),
        _raw(f"h1|1772600767123456|{EVENT}|{'A' * 32}|-|0"),
        _raw(f"h1|1772600767123456|{EVENT}|{'a' * 31}|-|0"),
        _raw(f"h1|1772600767123456|{EVENT}|{'a' * 32}|-|2"),
        _raw(f"h1|1772600767123456|{EVENT}|{'a' * 32}|5|0"),
        _raw(f"h1|01772600767123456|{EVENT}|{'a' * 32}|-|0"),
        _raw(f"h1|1772600767123456|ABCDEF00-0000-4000-9000-000000000001|{'a' * 32}|-|0"),
        "x" * (history.CURSOR_MAX_LENGTH + 1),
    ],
)
def test_a_malformed_or_non_canonical_cursor_is_refused_without_quoting_it(text: str) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        _Cursor.decode(text)
    assert excinfo.value.field == "cursor"
    assert excinfo.value.message == "is not a valid cursor"


def test_a_padding_variant_of_a_valid_cursor_is_refused() -> None:
    valid = _cursor().encode()
    with pytest.raises(InvalidHistoryQueryError):
        _Cursor.decode(valid.rstrip("=") if valid.endswith("=") else valid + "==")


# Integer microseconds since the epoch of the last representable instant, 9999-12-31 23:59:59.999999 UTC.
MAX_MICROS = 253_402_300_799_999_999


def _micros_cursor(micros: str) -> str:
    """A cursor in every other respect canonical, holding the given microseconds text."""
    return _raw(f"h1|{micros}|{EVENT}|{HistoryFilters().digest()}|-|0")


@pytest.mark.parametrize(
    "micros",
    [
        # Beyond what the platform's timestamp conversion accepts (OSError on Windows before the M3-1 fix).
        "100000000000000000000",
        "999999999999999999999999999999",
        str(MAX_MICROS + 1),  # 10000-01-01T00:00:00Z: not a datetime at all
        # Below the epoch: never issued.
        "-1",
        "-100000000000000000000",
        "-999999999999999999999999999999",
    ],
)
def test_an_out_of_range_cursor_time_is_refused_as_an_invalid_cursor(micros: str) -> None:
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        _Cursor.decode(_micros_cursor(micros))
    assert (excinfo.value.field, excinfo.value.message) == ("cursor", "is not a valid cursor")


# Year 3001 is a real instant that Windows' C runtime could not convert (OSError before the fix).
@pytest.mark.parametrize("micros", [0, 1, 32_536_850_400 * 1_000_000, MAX_MICROS])
def test_cursor_times_at_the_edges_of_the_range_round_trip(micros: int) -> None:
    decoded = _Cursor.decode(_micros_cursor(str(micros)))
    assert history._micros(decoded.recorded) == micros
    assert decoded.encode() == _micros_cursor(str(micros))


def test_an_out_of_range_cursor_time_is_refused_before_the_database_is_touched() -> None:
    # database=None: any use of it would fail differently. The refusal comes first.
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        history.list_history(None, HistoryFilters(), cursor=_micros_cursor("100000000000000000000"))  # type: ignore[arg-type]
    assert excinfo.value.field == "cursor"


# --- numbers as text --------------------------------------------------------------------------


@pytest.mark.parametrize(
    "value, text",
    [("85.50", "85.50"), ("30", "30"), ("0.0001", "0.0001"), ("99999999.9999", "99999999.9999"),
     ("-0.5", "-0.5"), ("1E+2", "100"), ("0.000", "0.000")],
)
def test_a_stored_numeric_is_fixed_point_text_with_its_scale(value: str, text: str) -> None:
    assert history.decimal_text(Decimal(value)) == text


@pytest.mark.parametrize("value", ["NaN", "Infinity", "-Infinity"])
def test_a_non_finite_numeric_is_never_shown(value: str) -> None:
    with pytest.raises(StoredHistoryShapeError):
        history.decimal_text(Decimal(value))


# --- rows -------------------------------------------------------------------------------------


def _row(**changes: Any) -> SimpleNamespace:
    values: dict[str, Any] = {
        "operator_username": None, "sap_code": None, "dn_number": None, "customer": None, "carton_extra": None,
        "source_event_id": EVENT, "recorded_at": T0, "captured_at": T0 - timedelta(seconds=1),
        "factory_id": uuid.uuid4(), "factory_code": "F1", "product_id": PRODUCT, "product_code": "P-A",
        "product_name": "Synthetic A", "batch_id": BATCH, "batch_code": "B1", "profile_product_id": PRODUCT,
        "profile_version_id": uuid.uuid4(), "profile_version_number": 2, "min_camera_score": Decimal("30.50"),
        "expected_camera_count": 12, "result": "RED", "is_duplicate": True, "is_low_score": True,
        "is_count_too_short": False, "barcode": "00114503", "camera_score": Decimal("85.50"), "camera_count": 12,
        "camera_fields": None, "camera_field_issues": None, "fixed_fields": None, "reject_state": "PENDING",
    }
    values.update(changes)
    return SimpleNamespace(**values)


CAMERA = [{"position": 30, "name": "SAP", "value": "00114503"}, {"position": 43, "name": "Brand", "value": "FromCamera"}]
FIXED = [
    {"name": "Brand", "value": "Special", "scope": "BATCH", "custom_field_id": str(uuid.uuid4()), "version": 2},
    {"name": "Line", "value": "", "scope": "FACTORY", "custom_field_id": str(uuid.uuid4()), "version": 1},
]


def test_a_row_keeps_every_recorded_value_as_text_and_its_reasons_in_order() -> None:
    scan = history._scan(_row(), ())

    assert scan.barcode == "00114503"
    assert scan.camera_score == "85.50"
    assert scan.score_threshold == "30.50"
    assert scan.expected_camera_count == 12
    assert scan.result is ScanResult.RED
    assert scan.reasons == (RedReason.DUPLICATE, RedReason.LOW_SCORE)
    assert scan.reject_request_state is RejectState.PENDING
    assert scan.recorded_at == T0 and scan.recorded_at.tzinfo is not None
    assert scan.camera_fields == scan.camera_field_issues == scan.fixed_fields == ()


def test_times_are_returned_in_utc_with_their_microseconds() -> None:
    plus8 = T0.astimezone(timezone(timedelta(hours=8)))
    scan = history._scan(_row(recorded_at=plus8, captured_at=plus8), ())
    assert scan.recorded_at.utcoffset() == timedelta(0)
    assert scan.recorded_at == T0 and scan.recorded_at.microsecond == 123456


def test_without_columns_every_value_is_in_other_fields_labelled_by_source() -> None:
    scan = history._scan(_row(camera_fields=CAMERA, fixed_fields=FIXED), ())

    assert scan.column_values == ()
    assert scan.other_fields == (
        SourcedField("CAMERA", "SAP", "00114503"),
        SourcedField("CAMERA", "Brand", "FromCamera"),
        SourcedField("FIXED", "Brand", "Special"),
        SourcedField("FIXED", "Line", ""),
    )


def test_pinned_columns_take_their_own_source_only_and_missing_values_are_explicit() -> None:
    columns = (
        HistoryColumn("CAMERA", "brand", "Brand", 3),
        HistoryColumn("CAMERA", "model", "Model", 4),
        HistoryColumn("FIXED", "brand", "Brand", 5),
        HistoryColumn("FIXED", "line", "LINE", 6),
    )
    scan = history._scan(_row(camera_fields=CAMERA, fixed_fields=FIXED), columns)

    assert scan.column_values == (
        ColumnValue(True, "FromCamera"),
        ColumnValue(False, None),  # no Model recorded with this scan: missing, not guessed
        ColumnValue(True, "Special"),
        ColumnValue(True, ""),  # recorded and empty: present
    )
    # SAP is not a pinned column (for example catalogued after the first page): kept, labelled.
    assert scan.other_fields == (SourcedField("CAMERA", "SAP", "00114503"),)


def test_a_column_matches_a_name_by_its_ascii_folded_key() -> None:
    columns = (HistoryColumn("CAMERA", "sap", "SAP", 1),)
    scan = history._scan(_row(camera_fields=[{"position": 1, "name": "sap", "value": "1"}]), columns)
    assert scan.column_values == (ColumnValue(True, "1"),)
    assert scan.other_fields == ()


@pytest.mark.parametrize(
    "changes",
    [
        {"camera_fields": {"position": 1}},
        {"camera_fields": [None]},
        {"camera_fields": [{"position": "1", "name": "A", "value": "x"}]},
        {"camera_fields": [{"position": 1, "name": "A", "value": 5}]},
        {"camera_fields": [{"position": 1, "name": "A", "value": "x", "extra": 1}]},
        {"camera_field_issues": [{"position": 1, "name": None}]},
        {"fixed_fields": [{"name": "A", "value": "x", "scope": "GLOBAL", "custom_field_id": str(uuid.uuid4()), "version": 1}]},
        {"fixed_fields": [{"name": "A", "value": "x", "scope": "BATCH", "custom_field_id": "nope", "version": 1}]},
        {"fixed_fields": [{"name": "A", "value": "x", "scope": "BATCH", "custom_field_id": str(uuid.uuid4()), "version": True}]},
        {"profile_product_id": uuid.uuid4()},
        {"camera_score": Decimal("NaN")},
    ],
)
def test_a_stored_row_of_an_unexpected_shape_is_refused_not_guessed(changes: dict[str, Any]) -> None:
    with pytest.raises(StoredHistoryShapeError):
        history._scan(_row(**changes), ())


def test_list_history_checks_the_limit_before_anything_else() -> None:
    for limit in (0, -1, history.PAGE_SIZE_MAX + 1, True, 2.5):
        with pytest.raises(InvalidHistoryQueryError) as excinfo:
            history.list_history(None, HistoryFilters(), limit=limit)  # type: ignore[arg-type]
        assert excinfo.value.field == "limit"


def test_a_cursor_of_other_filters_is_refused_before_a_connection_is_taken() -> None:
    cursor = _cursor(filters_digest=HistoryFilters(result=ScanResult.RED).digest()).encode()
    with pytest.raises(InvalidHistoryQueryError) as excinfo:
        history.list_history(None, HistoryFilters(), cursor=cursor)  # type: ignore[arg-type]
    assert excinfo.value.field == "cursor"


# --- HTTP -------------------------------------------------------------------------------------


@pytest.fixture
def unreachable_app(make_app: Callable[..., FastAPI]) -> FastAPI:
    # A configured but unreachable database: anything refused with 422 was refused before a connection.
    return make_app(database_url=unreachable_database_url())


@pytest.mark.parametrize(
    "query, field",
    [
        (f"batchid={SECRET}", "query.query"),
        ("limit=5&limit=6", "query.limit"),
        (f"barcode={SECRET}&barcode={SECRET}", "query.barcode"),
        (f"result={SECRET}", "query.result"),
        (f"reason={SECRET}", "query.reason"),
        ("result=red", "query.result"),
        (f"batch_id={SECRET}", "query.batch_id"),
        ("recorded_from=2026-01-01T00:00:00", "query.recorded_from"),
        ("recorded_from=2026-01-02T00:00:00Z&recorded_to=2026-01-01T00:00:00Z", "query.recorded_to"),
        ("limit=0", "query.limit"),
        ("limit=501", "query.limit"),
        (f"cursor={SECRET}", "query.cursor"),
        ("barcode=A%00B", "query.barcode"),
    ],
)
def test_invalid_queries_are_refused_with_422_and_never_echoed(unreachable_app: FastAPI, query: str, field: str) -> None:
    response = loopback_client(unreachable_app).get(f"/api/v1/history/scans?{query}")

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert any(detail["field"] == field for detail in body["details"]), body
    assert SECRET not in response.text
    assert "A\\u0000B" not in response.text


def test_a_valid_query_reaches_the_database(unreachable_app: FastAPI) -> None:
    response = loopback_client(unreachable_app).get(
        "/api/v1/history/scans?result=NO_READ&reason=LOW_SCORE&limit=500&recorded_from=2026-01-01T00:00:00%2B08:00"
    )
    assert response.status_code == 503


@pytest.mark.parametrize(
    "cursor, query",
    [
        (_micros_cursor("100000000000000000000"), ""),
        (_micros_cursor("999999999999999999999999999999"), ""),
        (_micros_cursor(str(MAX_MICROS + 1)), ""),
        (_micros_cursor("-100000000000000000000"), ""),
        (_micros_cursor("-1"), ""),
        ("bm90LWEtY3Vyc29y", ""),  # malformed
        (_micros_cursor("1772600767123456"), "&result=RED"),  # valid, but made for other filters
    ],
)
def test_a_bad_cursor_is_422_never_500_never_echoed_and_takes_no_connection(
    unreachable_app: FastAPI, cursor: str, query: str
) -> None:
    # The database is configured but unreachable: a 503 would mean a connection was tried.
    response = loopback_client(unreachable_app).get(f"/api/v1/history/scans?cursor={cursor}{query}")

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert [detail["field"] for detail in body["details"]] == ["query.cursor"]
    assert cursor not in response.text
    parts = base64.urlsafe_b64decode(cursor).decode("ascii", "replace").split("|")
    # Nor the time it carried. Only a text long enough to mean something is searched for: a
    # short one such as "-1" can occur by chance in the random correlation ID.
    if len(parts) > 1 and len(parts[1]) >= 8:
        assert parts[1] not in response.text


def test_a_valid_canonical_cursor_passes_validation_and_reaches_the_database(unreachable_app: FastAPI) -> None:
    response = loopback_client(unreachable_app).get(f"/api/v1/history/scans?cursor={_micros_cursor(str(MAX_MICROS))}")
    assert response.status_code == 503


@pytest.mark.parametrize(
    "query, field",
    [
        # Sol High's reproductions, as sent over HTTP ("+" encoded).
        ("recorded_from=0001-01-01T00:00:00%2B01:00", "query.recorded_from"),
        ("recorded_to=9999-12-31T23:59:59.999999-01:00", "query.recorded_to"),
        ("recorded_from=0001-01-01T00:00:00%2B01:00&recorded_to=9999-12-31T23:59:59.999999-01:00", "query.recorded_from"),
    ],
)
def test_a_bound_outside_the_utc_range_is_422_never_500_and_takes_no_connection(
    unreachable_app: FastAPI, query: str, field: str
) -> None:
    response = loopback_client(unreachable_app).get(f"/api/v1/history/scans?{query}")

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert [detail["field"] for detail in body["details"]] == [field]
    for echoed in ("0001-01-01", "9999-12-31", "+01:00", "-01:00"):
        assert echoed not in response.text


@pytest.mark.parametrize(
    "query",
    [
        "recorded_from=0001-01-01T00:00:00Z&recorded_to=9999-12-31T23:59:59.999999Z",
        "recorded_from=0001-01-01T00:00:00-01:00&recorded_to=9999-12-31T23:59:59.999999%2B01:00",
    ],
)
def test_legitimate_extreme_bounds_pass_validation_and_reach_the_database(unreachable_app: FastAPI, query: str) -> None:
    assert loopback_client(unreachable_app).get(f"/api/v1/history/scans?{query}").status_code == 503


def test_history_refuses_a_connection_that_is_not_loopback(unreachable_app: FastAPI) -> None:
    from fastapi.testclient import TestClient

    response = TestClient(unreachable_app).get("/api/v1/history/scans")
    assert response.status_code == 403


def test_history_requires_a_station_credential_in_production(make_app: Callable[..., FastAPI]) -> None:
    app = make_app(
        environment="production", installation_id="synthetic-install-01", database_url=unreachable_database_url()
    )
    response = loopback_client(app).get("/api/v1/history/scans")
    assert response.status_code == 401
