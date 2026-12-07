"""History Excel export in PostgreSQL (Phase 1.1G-M3-3A).

Skipped unless STV2_TEST_DATABASE_URL is set. Reached only through the guarded fixtures of
tests/conftest.py. Synthetic data only: scans go through the real scan transaction, except the
volume test, which inserts its synthetic records directly (test set-up only) and says so.
"""

import io
import time
import tracemalloc
import uuid
from datetime import UTC, datetime, timedelta
from typing import Any

import pytest
from fastapi.testclient import TestClient
from openpyxl import load_workbook
from sqlalchemy import text

from app.application import custom_fields, history, history_export, history_setting
from app.application.batches import BatchNotFoundError
from app.application.history import HistoryFilters
from app.application.history_export import CORE_HEADERS, ExportTooLargeError, export_history
from app.application.product_configuration import ProductNotFoundError
from app.config import Settings
from app.domain.scan_event import ScanResult
from app.infrastructure.database import Database
from app.main import create_app
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL
from tests.test_history_integration import World, _camera, _counts, everything

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

EXPORT = "/api/v1/history/scans/export.xlsx"


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


@pytest.fixture
def http(database: Database) -> TestClient:
    app = create_app(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL))
    return loopback_client(app)


def sheet_rows(data: bytes | io.IOBase, name: str = "History") -> list[dict[str, Any]]:
    """The History sheet as dictionaries keyed by header (read back with openpyxl)."""
    content = data if isinstance(data, bytes) else data.read()
    rows = list(load_workbook(io.BytesIO(content), read_only=True)[name].iter_rows(values_only=True))
    headers = rows[0]
    return [dict(zip(headers, row, strict=True)) for row in rows[1:]]


def exported(database: Database, **filters: Any) -> tuple[history_export.HistoryExport, list[dict[str, Any]]]:
    result = export_history(database, HistoryFilters(**filters))
    content = result.file.read()
    result.file.close()
    return result, sheet_rows(content)


# --- the export is the History read -------------------------------------------------------------


def test_the_export_holds_exactly_the_history_rows_in_the_history_order(database: Database) -> None:
    w = World(database)
    for n in range(7):
        w.scan(f"SYN-EX-{n}")
    w.scan("SYN-EX-PB", product=w.pb, score="31")
    w.scan("SYN-EX-NB", batch=None)
    w.scan("", score="0", count=0)

    for filters in ({}, {"batch_id": w.b1}, {"product_id": w.pb}, {"result": ScanResult.NO_READ}):
        _, read = everything(database, 3, **filters)
        result, rows = exported(database, **filters)
        assert [uuid.UUID(r["Event ID"]) for r in rows] == read, filters
        assert result.rows == len(read)


def test_each_row_holds_the_scans_own_product_threshold_and_scale(database: Database) -> None:
    w = World(database)
    w.limits(w.pa, "60.50", 12)
    w.scan("00114503", score="85.50")
    w.scan("SYN-PB-1", product=w.pb, score="31.25", count=10)
    w.limits(w.pa, "70", 12)  # a later version: never shown for the earlier scan

    _, rows = exported(database)
    by_barcode = {r["Barcode"]: r for r in rows}

    first = by_barcode["00114503"]
    assert (first["Product"], first["Product Name"], first["Factory"]) == ("P-A", "Synthetic P-A", "F1")
    assert (first["Camera Score"], first["Score Threshold"], first["Profile Version"]) == ("85.50", "60.50", 2)
    assert first["Result"] == "PASS"
    other = by_barcode["SYN-PB-1"]
    assert (other["Product"], other["Score Threshold"], other["Expected Count"]) == ("P-B", "30.50", 10)
    assert other["Camera Score"] == "31.25"


def test_the_barcode_filter_is_exact_and_values_keep_leading_zeros_and_case(database: Database) -> None:
    w = World(database)
    w.scan("00114503")
    w.scan("114503")
    w.scan("AbC-01")

    assert [r["Barcode"] for r in exported(database, barcode="00114503")[1]] == ["00114503"]
    assert [r["Barcode"] for r in exported(database, barcode="abc-01")[1]] == []
    assert [r["Barcode"] for r in exported(database, barcode="AbC-01")[1]] == ["AbC-01"]


def test_history_off_scans_are_never_exported(database: Database) -> None:
    w = World(database)
    w.scan("SYN-ON-1")
    history_setting.set_history_setting(database, enabled=False)
    w.scan("SYN-OFF-1", score="1")
    history_setting.set_history_setting(database, enabled=True)

    result, rows = exported(database)

    assert [r["Barcode"] for r in rows] == ["SYN-ON-1"] and result.rows == 1
    assert exported(database, barcode="SYN-OFF-1")[1] == []


def test_a_batch_export_pins_camera_then_fixed_columns_and_keeps_snapshots(database: Database) -> None:
    w = World(database)
    field = custom_fields.create_custom_field(database, factory_id=w.f1, scope="BATCH", target_id=w.b1, name="Brand", value="Special")
    w.scan("SYN-COL-1", camera=_camera(("Brand", "FromCamera"), ("SAP", "00114503")))
    w.scan("SYN-COL-2", camera=_camera(("sap", "7")))
    # The operator edits the field after the scans: the export keeps what each scan recorded.
    custom_fields.update_custom_field(database, field_id=field.id, expected_version=1, name="Brand", value="Changed", enabled=True)

    result, rows = exported(database, batch_id=w.b1)

    assert [f"{c.source}: {c.display_name}" for c in result.columns] == ["CAMERA: Brand", "CAMERA: SAP", "FIXED: Brand"]
    headers = list(rows[0])
    assert headers[: len(CORE_HEADERS)] == list(CORE_HEADERS)
    assert headers[len(CORE_HEADERS):] == ["CAMERA: Brand", "CAMERA: SAP", "FIXED: Brand", "Other fields (CAMERA / FIXED)", "Event ID"]
    by_barcode = {r["Barcode"]: r for r in rows}
    assert (by_barcode["SYN-COL-1"]["CAMERA: Brand"], by_barcode["SYN-COL-1"]["CAMERA: SAP"]) == ("FromCamera", "00114503")
    assert by_barcode["SYN-COL-1"]["FIXED: Brand"] == "Special"
    assert (by_barcode["SYN-COL-2"]["CAMERA: Brand"], by_barcode["SYN-COL-2"]["CAMERA: SAP"]) == ("—", "7")
    assert by_barcode["SYN-COL-2"]["FIXED: Brand"] == "Special"
    assert result.column_set_version == max(c.ordinal for c in result.columns)


def test_without_a_batch_filter_values_are_in_fields_labelled_by_source(database: Database) -> None:
    w = World(database)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="FACTORY", target_id=w.f1, name="Country", value="Malaysia")
    w.scan("SYN-ALL-1", camera=_camera(("Brand", "FromCamera")))

    result, rows = exported(database)

    assert result.columns == () and "Fields (CAMERA / FIXED)" in rows[0]
    assert rows[0]["Fields (CAMERA / FIXED)"] == "CAMERA: Brand=FromCamera | FIXED: Country=Malaysia"


def test_recorded_formula_like_values_are_text_with_a_quote_prefix(database: Database) -> None:
    w = World(database)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="BATCH", target_id=w.b1, name="Note", value="+SUM(1,2)")
    w.scan("=1+1", camera=_camera(("Link", "=HYPERLINK(\"http://example.invalid\")"), ("At", "@x")))

    result = export_history(database, HistoryFilters(batch_id=w.b1))
    sheet = load_workbook(io.BytesIO(result.file.read()))["History"]
    rows = list(sheet.iter_rows())
    headers = [c.value for c in rows[0]]
    cells = dict(zip(headers, rows[1], strict=True))

    for header, value in (("Barcode", "=1+1"), ("CAMERA: Link", "=HYPERLINK(\"http://example.invalid\")"),
                          ("CAMERA: At", "@x"), ("FIXED: Note", "+SUM(1,2)")):
        assert cells[header].value == value
        assert cells[header].data_type == "s" and cells[header].quotePrefix is True, header
    assert all(c.data_type != "f" for row in rows for c in row)


def test_unknown_batch_or_product_is_refused(database: Database) -> None:
    World(database)
    with pytest.raises(BatchNotFoundError):
        export_history(database, HistoryFilters(batch_id=uuid.uuid4()))
    with pytest.raises(ProductNotFoundError):
        export_history(database, HistoryFilters(product_id=uuid.uuid4()))


def test_an_export_with_no_matching_rows_has_only_headers(database: Database) -> None:
    World(database).scan("SYN-ONE")
    result, rows = exported(database, barcode="NOT-THERE")
    assert result.rows == 0 and rows == []


# --- limit, transaction, no writes ------------------------------------------------------------


def test_over_the_limit_the_export_is_refused_before_anything_is_written(database: Database, monkeypatch: pytest.MonkeyPatch) -> None:
    w = World(database)
    for n in range(4):
        w.scan(f"SYN-LIM-{n}")
    appended: list[int] = []
    original = history_export.scan_row
    monkeypatch.setattr(history_export, "scan_row", lambda sheet, scan, include_operator: appended.append(1) or original(sheet, scan, include_operator))

    assert export_history(database, HistoryFilters(), limit=4).rows == 4
    appended.clear()
    with pytest.raises(ExportTooLargeError) as refused:
        export_history(database, HistoryFilters(), limit=3)

    assert (refused.value.count, refused.value.limit) == (4, 3)
    assert appended == []
    # Filters narrow the count.
    assert export_history(database, HistoryFilters(barcode="SYN-LIM-1"), limit=1).rows == 1


def test_the_export_reads_in_one_read_only_repeatable_read_transaction_and_writes_nothing(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    w = World(database)
    w.scan("SYN-TX-1", camera=_camera(("Brand", "b")))
    seen: list[tuple[str, str]] = []
    original = history._columns

    def spy(session, batch_id, pin):  # type: ignore[no-untyped-def]
        seen.append((
            session.execute(text("SHOW transaction_isolation")).scalar_one(),
            session.execute(text("SHOW transaction_read_only")).scalar_one(),
        ))
        return original(session, batch_id, pin)

    monkeypatch.setattr(history, "_columns", spy)
    before = _counts(database)
    export_history(database, HistoryFilters(batch_id=w.b1))

    assert seen == [("repeatable read", "on")]
    assert _counts(database) == before


# --- HTTP -------------------------------------------------------------------------------------


def test_the_http_export_is_an_xlsx_attachment_with_the_rows(database: Database, http: TestClient) -> None:
    w = World(database)
    w.limits(w.pa, "60.50", 12)
    w.scan("00114503", score="85.50", camera=_camera(("SAP", "00114503")))

    response = http.get(f"{EXPORT}?batch_id={w.b1}&barcode=00114503")

    assert response.status_code == 200
    assert response.headers["content-type"] == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
    assert response.headers["content-disposition"].startswith('attachment; filename="smarttrack-history-')
    assert response.headers["x-smarttrack-export-rows"] == "1"
    assert response.headers["cache-control"] == "no-store"
    assert int(response.headers["content-length"]) == len(response.content)
    rows = sheet_rows(response.content)
    assert [(r["Barcode"], r["Camera Score"], r["Score Threshold"], r["CAMERA: SAP"]) for r in rows] == [
        ("00114503", "85.50", "60.50", "00114503")
    ]
    # The Excel shows Singapore time (UTC+08:00): captured 03:04:05.123 UTC is 11:04:05.123 there.
    recorded = rows[0]["Recorded (UTC+08:00)"]
    assert recorded[:4] == str(datetime.now(history_export.EXCEL_ZONE).year) and len(recorded) == 23
    assert rows[0]["Captured (UTC+08:00)"] == "2026-01-02 11:04:05.123"
    about = {r[0]: r[1] for r in load_workbook(io.BytesIO(response.content), read_only=True)["Export"].iter_rows(values_only=True)}
    assert about["Rows"] == 1 and about["Row limit"] == 100_000 and about["Barcode (exact)"] == "00114503"


def test_over_the_limit_the_http_export_is_422_export_too_large(database: Database, http: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    w = World(database)
    for n in range(3):
        w.scan(f"SYN-HL-{n}")
    monkeypatch.setattr(history_export, "EXPORT_ROW_LIMIT", 2)

    response = http.get(EXPORT)

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "export_too_large"
    assert "3" in body["message"] and "2" in body["message"]
    assert response.headers["content-type"].startswith("application/json")


def test_unknown_batch_is_404_over_http(database: Database, http: TestClient) -> None:
    World(database)
    assert http.get(f"{EXPORT}?batch_id={uuid.uuid4()}").status_code == 404


# --- volume ------------------------------------------------------------------------------------

_VOLUME = """
INSERT INTO factories (id, code, name) VALUES ('00000000-0000-4000-8000-000000000001', 'VF', 'Volume factory');
INSERT INTO products (id, factory_id, code, name)
  VALUES ('00000000-0000-4000-8001-000000000001', '00000000-0000-4000-8000-000000000001', 'VP-1', 'Volume product');
INSERT INTO barcode_profile_versions (id, product_id, version_number, min_camera_score, expected_camera_count, barcode_format)
  VALUES ('00000000-0000-4000-8002-000000000001', '00000000-0000-4000-8001-000000000001', 1, 60.50, 12, '{}');
INSERT INTO batches (id, factory_id, code)
  VALUES ('00000000-0000-4000-8003-000000000001', '00000000-0000-4000-8000-000000000001', 'VB-1');
INSERT INTO event_receipts (source_event_id, fingerprint_version, fingerprint, product_id, profile_version_id, batch_id, barcode_claim, created_at)
  SELECT ('00000000-0000-4000-9000-' || lpad(g::text, 12, '0'))::uuid, 2, repeat('a', 64),
         '00000000-0000-4000-8001-000000000001', '00000000-0000-4000-8002-000000000001',
         '00000000-0000-4000-8003-000000000001', 'FIRST_OCCURRENCE',
         timestamptz '2026-01-01 00:00:00+00' + g * interval '1 second'
  FROM generate_series(1, {n}) g;
INSERT INTO scan_decisions (source_event_id, result, is_duplicate, is_low_score, is_count_too_short, history_recorded)
  SELECT source_event_id, 'PASS', false, false, false, true FROM event_receipts;
INSERT INTO scan_history (source_event_id, barcode, camera_score, camera_count, captured_at, camera_fields, camera_field_issues, fixed_fields)
  SELECT source_event_id, '00' || right(source_event_id::text, 8), 85.50, 12, created_at,
         jsonb_build_array(
           jsonb_build_object('position', 30, 'name', 'SAP', 'value', '00114503'),
           jsonb_build_object('position', 43, 'name', 'Brand', 'value', 'Brand ' || right(source_event_id::text, 4))),
         '[]'::jsonb,
         jsonb_build_array(jsonb_build_object('name', 'Line', 'value', 'A', 'scope', 'BATCH',
           'custom_field_id', '00000000-0000-4000-8004-000000000001', 'version', 1))
  FROM event_receipts;
INSERT INTO batch_field_catalog (batch_id, source, name_key, display_name, first_source_event_id)
  VALUES ('00000000-0000-4000-8003-000000000001', 'CAMERA', 'sap', 'SAP', '00000000-0000-4000-9000-000000000001'),
         ('00000000-0000-4000-8003-000000000001', 'CAMERA', 'brand', 'Brand', '00000000-0000-4000-9000-000000000001'),
         ('00000000-0000-4000-8003-000000000001', 'FIXED', 'line', 'Line', '00000000-0000-4000-9000-000000000001');
ANALYZE event_receipts; ANALYZE scan_history; ANALYZE scan_decisions;
"""

VOLUME_BATCH = uuid.UUID("00000000-0000-4000-8003-000000000001")


def test_volume_100_000_rows_export_with_bounded_memory_and_the_next_row_is_refused(
    database: Database, http: TestClient
) -> None:
    """100 000 synthetic recorded scans (inserted directly, test set-up only), each with two Camera
    fields and one fixed field, exported as a Batch view: every row present, in order, values exact,
    Python memory bounded; one more row and the export is refused with 422 before any row is written."""
    rows = history_export.EXPORT_ROW_LIMIT
    with database.transaction() as session:
        session.execute(text(_VOLUME.replace("{n}", str(int(rows)))))

    started = time.perf_counter()
    result = export_history(database, HistoryFilters(batch_id=VOLUME_BATCH))
    elapsed = time.perf_counter() - started
    size = result.file.seek(0, 2)
    result.file.seek(0)
    content = result.file.read()
    result.file.close()

    # Memory, traced on 10 000 and 30 000 rows of the same data (tracing all 100 000 takes minutes):
    # write-only streaming means the peak does not grow with the row count.
    peaks = {}
    for subset in (10_000, 30_000):
        bound = datetime(2026, 1, 1, tzinfo=UTC) + timedelta(seconds=subset + 1)
        tracemalloc.start()
        traced = export_history(database, HistoryFilters(batch_id=VOLUME_BATCH, recorded_to=bound))
        _, peaks[subset] = tracemalloc.get_traced_memory()
        tracemalloc.stop()
        assert traced.rows == subset
        traced.file.close()

    started_read = time.perf_counter()
    sheet = load_workbook(io.BytesIO(content), read_only=True)["History"]
    seen = 0
    first = last = None
    for row in sheet.iter_rows(min_row=2, values_only=True):
        if seen == 0:
            first = row
        last = row
        seen += 1
    read_back = time.perf_counter() - started_read
    headers = next(sheet.iter_rows(max_row=1, values_only=True))
    index = {h: i for i, h in enumerate(headers)}

    print(
        f"\nVOLUME rows={result.rows} export={elapsed:.1f}s file={size / 1_048_576:.1f}MiB"
        f" python-peak 10k={peaks[10_000] / 1_048_576:.1f}MiB 30k={peaks[30_000] / 1_048_576:.1f}MiB read-back={read_back:.1f}s"
    )
    assert result.rows == seen == rows
    assert first is not None and last is not None
    assert first[index["Event ID"]] == f"00000000-0000-4000-9000-{rows:012d}"
    assert last[index["Event ID"]] == "00000000-0000-4000-9000-000000000001"
    assert first[index["Camera Score"]] == "85.50" and first[index["Score Threshold"]] == "60.50"
    assert first[index["CAMERA: SAP"]] == "00114503" and first[index["FIXED: Line"]] == "A"
    assert last[index["Barcode"]] == "0000000001"
    assert last[index["Recorded (UTC+08:00)"]] == "2026-01-01 08:00:01.000"
    # Three times the rows, not three times the memory (the spooled file moves to disk above 8 MiB).
    assert peaks[30_000] < 1.5 * peaks[10_000] + 2 * 1_048_576, peaks
    assert peaks[30_000] < 64 * 1_048_576, peaks

    with database.transaction() as session:
        session.execute(text(
            "INSERT INTO event_receipts (source_event_id, fingerprint_version, fingerprint, product_id, profile_version_id,"
            " batch_id, barcode_claim, created_at) VALUES ('00000000-0000-4000-9001-000000000001', 2, repeat('a', 64),"
            " '00000000-0000-4000-8001-000000000001', '00000000-0000-4000-8002-000000000001',"
            " '00000000-0000-4000-8003-000000000001', 'FIRST_OCCURRENCE', now());"
            "INSERT INTO scan_decisions (source_event_id, result, is_duplicate, is_low_score, is_count_too_short, history_recorded)"
            " VALUES ('00000000-0000-4000-9001-000000000001', 'PASS', false, false, false, true);"
            "INSERT INTO scan_history (source_event_id, barcode, camera_score, camera_count, captured_at)"
            " VALUES ('00000000-0000-4000-9001-000000000001', 'VOL-EXTRA', 85.50, 12, now());"
        ))
    started = time.perf_counter()
    response = http.get(f"{EXPORT}?batch_id={VOLUME_BATCH}")
    refused_in = time.perf_counter() - started
    print(f"VOLUME refusal at {rows + 1} rows: HTTP {response.status_code} in {refused_in:.2f}s")
    assert response.status_code == 422 and response.json()["error_code"] == "export_too_large"
    assert str(rows + 1) in response.json()["message"]
    # Narrowing the filters brings it back under the limit.
    narrowed = http.get(f"{EXPORT}?batch_id={VOLUME_BATCH}&barcode=VOL-EXTRA")
    assert narrowed.status_code == 200 and narrowed.headers["x-smarttrack-export-rows"] == "1"


def test_the_time_range_filter_bounds_the_export_in_utc(database: Database) -> None:
    w = World(database)
    a = w.scan("SYN-T-A").source_event_id
    b = w.scan("SYN-T-B").source_event_id
    w.set_recorded(a, datetime(2026, 5, 1, 23, 59, 59, 999999, tzinfo=UTC))
    w.set_recorded(b, datetime(2026, 5, 2, 0, 0, 0, tzinfo=UTC))

    _, rows = exported(database, recorded_from=datetime(2026, 5, 2, tzinfo=UTC), recorded_to=datetime(2026, 5, 3, tzinfo=UTC))

    assert [r["Barcode"] for r in rows] == ["SYN-T-B"]
    assert rows[0]["Recorded (UTC+08:00)"] == "2026-05-02 08:00:00.000"
    _, earlier = exported(database, recorded_to=datetime(2026, 5, 2, 8, tzinfo=UTC) - timedelta(hours=8))
    assert [r["Barcode"] for r in earlier] == ["SYN-T-A"]
    assert earlier[0]["Recorded (UTC+08:00)"] == "2026-05-02 07:59:59.999"



def test_fixed_cjk_columns_and_excel_are_text(database: Database) -> None:
    from tests.test_history_integration import page
    w = World(database)
    simple, traditional = "\u5ba2\u6237", "\u5ba2\u6236"
    for name, value in ((simple, "one"), (traditional, "two"), ("Customer", "factory")):
        custom_fields.create_custom_field(database, factory_id=w.f1, scope="FACTORY", target_id=w.f1, name=name, value=value)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="BATCH", target_id=w.b1, name="customer", value="batch")
    w.scan("SYN-CJK-1")
    view = page(database, batch_id=w.b1)
    columns = {(c.source, c.display_name): i for i, c in enumerate(view.columns)}
    assert ("FIXED", simple) in columns and ("FIXED", traditional) in columns
    assert len([c for c in view.columns if c.display_name.lower() == "customer"]) == 1
    values = view.items[0].column_values
    assert values[columns[("FIXED", simple)]].value == "one"
    assert values[columns[("FIXED", traditional)]].value == "two"
    customer = next(i for (source, name), i in columns.items() if source == "FIXED" and name.lower() == "customer")
    assert values[customer].value == "batch"
    result = export_history(database, HistoryFilters(batch_id=w.b1))
    sheet = load_workbook(io.BytesIO(result.file.read()))["History"]
    rows = list(sheet.iter_rows())
    header = next(c for c in rows[0] if c.value == f"FIXED: {simple}")
    assert header.data_type == "s"
    assert rows[1][header.column - 1].value == "one"
    assert rows[1][header.column - 1].data_type == "s"
    result.file.close()
