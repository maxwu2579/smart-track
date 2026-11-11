"""History Excel export (Phase 1.1G-M3-3A) without a database: cells, escaping, headers, HTTP refusals.

The PostgreSQL behaviour (rows, order, limit, History ON/OFF, pinned columns, memory) is in
tests/test_history_export_integration.py.
"""

import io
import re
import uuid
import zipfile
from collections.abc import Callable
from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal
from types import SimpleNamespace
from typing import Any

import pytest
from fastapi import FastAPI
from openpyxl import Workbook, load_workbook

from app.application import history, history_export
from app.application.history import HistoryColumn, StoredHistoryShapeError
from app.application.history_export import (
    CORE_HEADERS,
    EXCEL_CELL_MAX,
    ExportTooLargeError,
    aggregate_text,
    excel_text,
    header_row,
    scan_row,
    text_cell,
    utc_text,
)
from tests.conftest import loopback_client
from tests.database_support import unreachable_database_url

SECRET = "SYNTHETIC_FILTER_VALUE_5c0e"
T0 = datetime(2026, 3, 4, 5, 6, 7, 123456, tzinfo=UTC)
PRODUCT = uuid.UUID("00000000-0000-4000-8001-000000000001")

# Text a spreadsheet could evaluate or treat as a formula when opened or edited (P-23).
INJECTIONS = [
    "=1+1",
    "=HYPERLINK(\"http://example.invalid\",\"x\")",
    "=cmd|' /C calc'!A0",
    "+1",
    "-1",
    "@SUM(A1:A2)",
    "\t=1",
    "\r=1",
    "\n=1",
]


def ooxml_unescape(value: str) -> str:
    """What Excel shows for a stored string: `_xHHHH_` is the character U+HHHH."""
    return re.sub(r"_x([0-9A-Fa-f]{4})_", lambda m: chr(int(m.group(1), 16)), value)


def _row(**changes: Any) -> SimpleNamespace:
    values: dict[str, Any] = {
        "operator_username": None, "sap_code": None, "dn_number": None, "customer": None, "carton_extra": None,
        "source_event_id": uuid.UUID("00000000-0000-4000-9000-000000000001"), "recorded_at": T0,
        "captured_at": T0 - timedelta(seconds=1), "factory_id": uuid.uuid4(), "factory_code": "F1",
        "product_id": PRODUCT, "product_code": "P-A", "product_name": "Synthetic A", "batch_id": uuid.uuid4(),
        "batch_code": "B1", "profile_product_id": PRODUCT, "profile_version_id": uuid.uuid4(),
        "profile_version_number": 3, "min_camera_score": Decimal("60.50"), "expected_camera_count": 12,
        "result": "RED", "is_duplicate": False, "is_low_score": True, "is_count_too_short": False,
        "barcode": "00114503", "camera_score": Decimal("85.50"), "camera_count": 12, "camera_fields": None,
        "camera_field_issues": None, "fixed_fields": None, "reject_state": "DISPATCHED",
    }
    values.update(changes)
    return SimpleNamespace(**values)


CAMERA = [{"position": 30, "name": "SAP", "value": "00114503"}, {"position": 43, "name": "Brand", "value": "FromCamera"}]
FIXED = [{"name": "Line", "value": "A", "scope": "BATCH", "custom_field_id": str(uuid.uuid4()), "version": 1}]


def _written(rows: list[list[Any]]) -> tuple[list[tuple[Any, ...]], str, list[list[Any]]]:
    """Writes rows with the export's cell functions; returns values, sheet XML and the cells."""
    workbook = Workbook(write_only=True)
    sheet = workbook.create_sheet("History")
    for row in rows:
        sheet.append([text_cell(sheet, v) if isinstance(v, str) else v for v in row])
    buffer = io.BytesIO()
    workbook.save(buffer)
    xml = zipfile.ZipFile(io.BytesIO(buffer.getvalue())).read("xl/worksheets/sheet1.xml").decode("utf-8")
    loaded = load_workbook(io.BytesIO(buffer.getvalue()))["History"]
    return [tuple(c.value for c in r) for r in loaded.iter_rows()], xml, [list(r) for r in loaded.iter_rows()]


# --- cells ------------------------------------------------------------------------------------


@pytest.mark.parametrize("payload", INJECTIONS)
def test_formula_like_text_is_a_quote_prefixed_text_cell_never_a_formula(payload: str) -> None:
    values, xml, cells = _written([[payload]])

    assert "<f>" not in xml and "<f " not in xml
    assert 't="inlineStr"' in xml and 't="str"' not in xml
    assert cells[0][0].data_type == "s"
    assert cells[0][0].quotePrefix is True
    assert ooxml_unescape(values[0][0]) == payload


@pytest.mark.parametrize("value", ["00114503", "0000", "1E5", "85.50", "2026-01-02", "TRUE", "1/2", "abc", "Mixed Case "])
def test_text_that_looks_like_a_number_date_or_boolean_stays_exact_text(value: str) -> None:
    values, xml, cells = _written([[value]])

    assert values[0][0] == value
    assert cells[0][0].data_type == "s"
    assert cells[0][0].quotePrefix is False
    assert "<v>" not in xml


@pytest.mark.parametrize(
    "value",
    ["a\x01b", "\x00", "x\x0bz\x0c", "\x1f", "a\rb", "a\r\nb", "tab\tand\nnewline", "  spaced  ", "lit _x0041_ text", "_x005F_", "Ünïcödé 中文"],
)
def test_every_character_survives_as_excel_reads_it(value: str) -> None:
    values, xml, _ = _written([[value]])

    assert ooxml_unescape(values[0][0]) == value
    # Nothing XML 1.0 forbids. (The writer may store a line feed as CRLF; XML readers read LF.)
    assert not re.search(r"[\x00-\x08\x0b\x0c\x0e-\x1f]", xml)
    # A CR of the data is stored escaped: as raw text an XML reader would turn it into LF.
    assert xml.count("_x000D_") == value.count("\r")


def test_a_literal_escape_sequence_in_the_data_is_escaped_itself() -> None:
    assert excel_text("_x0041_") == "_x005F_x0041_"
    assert ooxml_unescape(excel_text("_x0041_")) == "_x0041_"
    assert excel_text("_x00G1_") == "_x00G1_"


def test_a_value_longer_than_an_excel_cell_is_refused_never_truncated() -> None:
    assert len(excel_text("a" * EXCEL_CELL_MAX)) == EXCEL_CELL_MAX
    with pytest.raises(StoredHistoryShapeError):
        excel_text("a" * (EXCEL_CELL_MAX + 1))
    # Escaping counts: 8 000 control characters become 56 000 characters.
    with pytest.raises(StoredHistoryShapeError):
        excel_text("\x01" * 8000)


@pytest.mark.parametrize(
    "moment, text",
    [
        (T0, "2026-03-04 05:06:07.123"),
        (T0.astimezone(timezone(timedelta(hours=8))), "2026-03-04 05:06:07.123"),
        (datetime(2026, 1, 1, 0, 0, 0, 999999, tzinfo=UTC), "2026-01-01 00:00:00.999"),
        (datetime(2026, 1, 1, tzinfo=UTC), "2026-01-01 00:00:00.000"),
    ],
)
def test_times_are_utc_text_to_the_millisecond_never_rounded_up(moment: datetime, text: str) -> None:
    assert utc_text(moment) == text


# --- rows -------------------------------------------------------------------------------------


def _row_values(scan: history.HistoryScan) -> tuple[list[Any], list[Any]]:
    workbook = Workbook(write_only=True)
    sheet = workbook.create_sheet("History")
    sheet.append(scan_row(sheet, scan))
    buffer = io.BytesIO()
    workbook.save(buffer)
    loaded = load_workbook(io.BytesIO(buffer.getvalue()))["History"]
    cells = list(next(loaded.iter_rows()))
    return [c.value for c in cells], cells


def test_a_row_holds_the_recorded_values_with_their_scale_and_types() -> None:
    scan = history._scan(_row(), ())
    values, cells = _row_values(scan)
    by_header = dict(zip(header_row((), False), values, strict=True))
    types = dict(zip(header_row((), False), [c.data_type for c in cells], strict=True))

    assert by_header["Recorded (UTC)"] == "2026-03-04 05:06:07.123"
    assert by_header["Captured (UTC)"] == "2026-03-04 05:06:06.123"
    assert by_header["Product"] == "P-A" and by_header["Product Name"] == "Synthetic A"
    assert by_header["Barcode"] == "00114503" and types["Barcode"] == "s"
    assert by_header["Camera Score"] == "85.50" and types["Camera Score"] == "s"
    assert by_header["Score Threshold"] == "60.50" and types["Score Threshold"] == "s"
    assert by_header["Camera Count"] == 12 and types["Camera Count"] == "n"
    assert by_header["Expected Count"] == 12 and by_header["Profile Version"] == 3
    assert by_header["Result"] == "RED" and by_header["Reasons"] == "LOW_SCORE"
    assert by_header["Reject Request Status"] == "DISPATCHED (adapter acknowledged; not a confirmed physical rejection)"
    assert by_header["Event ID"] == "00000000-0000-4000-9000-000000000001"
    assert by_header["Batch"] == "B1"


@pytest.mark.parametrize("score, threshold", [("85.50", "60.50"), ("90", "50"), ("49.9999", "50.0"), ("0.0001", "0")])
def test_decimal_scale_is_kept_exactly_as_stored(score: str, threshold: str) -> None:
    values, _ = _row_values(history._scan(_row(camera_score=Decimal(score), min_camera_score=Decimal(threshold)), ()))
    by_header = dict(zip(header_row((), False), values, strict=True))
    assert (by_header["Camera Score"], by_header["Score Threshold"]) == (score, threshold)


def test_a_no_read_without_batch_or_reject_has_empty_text_cells_not_guesses() -> None:
    scan = history._scan(
        _row(result="NO_READ", barcode="", batch_id=None, batch_code=None, reject_state=None, is_low_score=False), ()
    )
    values, _ = _row_values(scan)
    by_header = dict(zip(header_row((), False), values, strict=True))
    # openpyxl reads an empty inline string back as None; what matters is that nothing was invented.
    assert by_header["Barcode"] in ("", None) and by_header["Batch"] in ("", None)
    assert by_header["Reject Request Status"] in ("", None) and by_header["Reasons"] in ("", None)
    assert by_header["Result"] == "NO_READ"


def test_pinned_columns_hold_their_own_source_and_missing_values_are_marked() -> None:
    columns = (
        HistoryColumn("CAMERA", "brand", "Brand", 1),
        HistoryColumn("CAMERA", "model", "Model", 2),
        HistoryColumn("FIXED", "line", "Line", 3),
    )
    scan = history._scan(_row(camera_fields=CAMERA, fixed_fields=FIXED), columns)
    headers = header_row(columns, True)
    values, _ = _row_values(scan)
    by_header = dict(zip(headers, values, strict=True))

    assert headers[len(CORE_HEADERS):] == ["CAMERA: Brand", "CAMERA: Model", "FIXED: Line", "Other fields (CAMERA / FIXED)", "Event ID"]
    assert by_header["CAMERA: Brand"] == "FromCamera"
    assert by_header["CAMERA: Model"] == "—"
    assert by_header["FIXED: Line"] == "A"
    assert by_header["Other fields (CAMERA / FIXED)"] == "CAMERA: SAP=00114503"


def test_without_a_batch_every_value_is_in_fields_labelled_by_source() -> None:
    scan = history._scan(
        _row(camera_fields=CAMERA, fixed_fields=FIXED,
             camera_field_issues=[{"position": 50, "name": None, "code": "SEGMENT_EMPTY"}]),
        (),
    )
    assert header_row((), False)[len(CORE_HEADERS):] == ["Fields (CAMERA / FIXED)", "Event ID"]
    assert aggregate_text(scan) == (
        "CAMERA: SAP=00114503; Brand=FromCamera | FIXED: Line=A Incomplete traceability: 1 issue(s)"
    )


def test_a_recorded_value_that_is_formula_like_is_neutralised_in_the_row() -> None:
    scan = history._scan(_row(barcode="=1+1", camera_fields=[{"position": 30, "name": "SAP", "value": "@x"}]), ())
    _, cells = _row_values(scan)
    by_header = dict(zip(header_row((), False), cells, strict=True))
    assert by_header["Barcode"].value == "=1+1" and by_header["Barcode"].quotePrefix is True
    assert by_header["Barcode"].data_type == "s"


def test_every_reject_state_has_a_label_and_none_claims_a_physical_rejection() -> None:
    from app.domain.scan_event import RejectState

    assert set(history_export._REJECT_TEXT) == set(RejectState)
    assert not any("rejected" in text.lower() and "not" not in text.lower() for text in history_export._REJECT_TEXT.values())


def test_the_too_large_error_names_the_count_and_the_limit() -> None:
    error = ExportTooLargeError(100_001, 100_000)
    assert "100001" in str(error) and "100000" in str(error)


# --- HTTP refusals (no connection taken) -----------------------------------------------------

EXPORT = "/api/v1/history/scans/export.xlsx"


@pytest.fixture
def unreachable_app(make_app: Callable[..., FastAPI]) -> FastAPI:
    return make_app(database_url=unreachable_database_url())


@pytest.mark.parametrize(
    "query, field",
    [
        (f"batchid={SECRET}", "query.query"),
        ("limit=100", "query.query"),
        (f"cursor={SECRET}", "query.query"),
        (f"barcode={SECRET}&barcode={SECRET}", "query.barcode"),
        (f"result={SECRET}", "query.result"),
        ("reason=low_score", "query.reason"),
        (f"product_id={SECRET}", "query.product_id"),
        ("recorded_from=2026-01-01T00:00:00", "query.recorded_from"),
        ("recorded_from=2026-01-02T00:00:00Z&recorded_to=2026-01-01T00:00:00Z", "query.recorded_to"),
        ("recorded_from=0001-01-01T00:00:00%2B01:00", "query.recorded_from"),
        ("barcode=A%00B", "query.barcode"),
    ],
)
def test_invalid_export_queries_are_422_never_echoed_and_take_no_connection(
    unreachable_app: FastAPI, query: str, field: str
) -> None:
    response = loopback_client(unreachable_app).get(f"{EXPORT}?{query}")

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert any(detail["field"] == field for detail in body["details"]), body
    assert SECRET not in response.text


def test_a_valid_export_query_reaches_the_database(unreachable_app: FastAPI) -> None:
    response = loopback_client(unreachable_app).get(
        f"{EXPORT}?result=RED&reason=LOW_SCORE&barcode=00114503&recorded_from=2026-01-01T00:00:00%2B08:00"
    )
    assert response.status_code == 503


def test_the_export_refuses_a_connection_that_is_not_loopback(unreachable_app: FastAPI) -> None:
    from fastapi.testclient import TestClient

    assert TestClient(unreachable_app).get(EXPORT).status_code == 403


def test_the_export_requires_a_station_credential_in_production(make_app: Callable[..., FastAPI]) -> None:
    app = make_app(environment="production", installation_id="synthetic-install-01", database_url=unreachable_database_url())
    assert loopback_client(app).get(EXPORT).status_code == 401


def test_the_export_is_read_with_get_only(unreachable_app: FastAPI) -> None:
    assert loopback_client(unreachable_app).post(EXPORT).status_code == 405
