"""History query in PostgreSQL (Phase 1.1G-M3-1).

Skipped unless STV2_TEST_DATABASE_URL is set. Reached only through the guarded
fixtures of tests/conftest.py. Synthetic data only; every scan goes through the
real scan transaction (`scan_events.process_scan_event`). Where a test needs a
situation that timing alone cannot produce reliably (equal recorded times, a
transaction that commits after a page was read), it sets the recorded time of its
own synthetic receipts directly, and says so.
"""

import threading
import uuid
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from decimal import Decimal
from typing import Any

import pytest
from fastapi.testclient import TestClient
from sqlalchemy import text

from app.application import batches, custom_fields, history, history_setting, scan_events
from app.application import product_configuration as configuration
from app.application.batches import BatchNotFoundError
from app.application.history import HistoryColumnsChangedError, HistoryFilters, InvalidHistoryQueryError
from app.application.product_configuration import ProductNotFoundError
from app.config import Settings
from app.domain.scan_event import RedReason, RejectState, ScanEvent, ScanResult
from app.infrastructure.database import Database
from app.main import create_app
from sqlalchemy.dialects import postgresql
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


class World:
    """F1 with P-A (threshold 50, count 12) and P-B (30.50, 10), Batches B1 and B2; F2 with P-X and BX."""

    def __init__(self, database: Database) -> None:
        self.database = database
        self.f1 = configuration.create_factory(database, code="F1", name="Synthetic factory 1").id
        self.f2 = configuration.create_factory(database, code="F2", name="Synthetic factory 2").id
        self.pa = self.product(self.f1, "P-A", "50", 12)
        self.pb = self.product(self.f1, "P-B", "30.50", 10)
        self.px = self.product(self.f2, "P-X", "50", 12)
        self.b1 = batches.create_batch(database, factory_id=self.f1, code="B1").id
        self.b2 = batches.create_batch(database, factory_id=self.f1, code="B2").id
        self.bx = batches.create_batch(database, factory_id=self.f2, code="BX").id

    def product(self, factory: uuid.UUID, code: str, threshold: str, count: int) -> uuid.UUID:
        product = configuration.create_product(self.database, factory_id=factory, code=code, name=f"Synthetic {code}").id
        self.limits(product, threshold, count)
        return product

    def limits(self, product: uuid.UUID, threshold: str, count: int) -> None:
        configuration.create_barcode_profile_version(
            self.database, product_id=product, min_camera_score=Decimal(threshold), expected_camera_count=count,
            barcode_format={},
        )

    def scan(  # type: ignore[no-untyped-def]
        self, barcode: str, *, product: uuid.UUID | None = None, batch: uuid.UUID | None | str = "b1",
        score: str = "90", count: int = 12, camera: list[dict[str, Any]] | None = None, event: uuid.UUID | None = None,
    ):
        return scan_events.process_scan_event(self.database, ScanEvent.create(
            source_event_id=event or uuid.uuid4(),
            product_id=product or self.pa,
            batch_id=self.b1 if batch == "b1" else batch,
            barcode=barcode,
            camera_score=Decimal(score),
            camera_count=count,
            captured_at=CAPTURED,
            camera_fields=camera,
        ))

    def set_recorded(self, event: uuid.UUID, moment: datetime) -> None:
        """Test set-up only: places a synthetic receipt at an exact recorded time."""
        with self.database.transaction() as session:
            session.execute(
                text("UPDATE event_receipts SET created_at = :t WHERE source_event_id = :e"), {"t": moment, "e": event}
            )


def page(database: Database, cursor: str | None = None, limit: int = 100, **filters: Any) -> history.HistoryPage:
    return history.list_history(database, HistoryFilters(**filters), limit=limit, cursor=cursor)


def everything(database: Database, limit: int, **filters: Any) -> tuple[list[history.HistoryPage], list[uuid.UUID]]:
    pages, cursor = [], None
    while True:
        current = page(database, cursor, limit, **filters)
        pages.append(current)
        cursor = current.next_cursor
        if cursor is None:
            return pages, [i.source_event_id for p in pages for i in p.items]


def _one(database: Database, sql: str, **params: object) -> Any:
    with database.session() as session:
        return session.execute(text(sql), params).scalar_one()


def _counts(database: Database) -> dict[str, int]:
    tables = ("event_receipts", "scan_decisions", "reject_requests", "scan_history", "batch_field_catalog", "global_barcodes")
    return {t: int(_one(database, f"SELECT count(*) FROM {t}")) for t in tables}


def _expected_order(database: Database, **where: Any) -> list[uuid.UUID]:
    with database.session() as session:
        return list(session.execute(text(
            "SELECT r.source_event_id FROM event_receipts r JOIN scan_history h USING (source_event_id)"
            " ORDER BY r.created_at DESC, r.source_event_id DESC"
        )).scalars())


# --- ordering and paging ----------------------------------------------------------------------


def test_pages_follow_the_recorded_order_and_return_every_scan_exactly_once(database: Database) -> None:
    w = World(database)
    for n in range(7):
        w.scan(f"SYN-H-{n}")

    pages, seen = everything(database, limit=3)

    assert [len(p.items) for p in pages] == [3, 3, 1]
    assert [p.has_more for p in pages] == [True, True, False]
    assert seen == _expected_order(database)
    assert len(set(seen)) == 7


def test_equal_recorded_times_are_ordered_by_event_id_and_never_repeated_or_skipped(database: Database) -> None:
    w = World(database)
    events = [w.scan(f"SYN-TIE-{n}").source_event_id for n in range(5)]
    tie = datetime(2026, 5, 5, 5, 5, 5, 500000, tzinfo=UTC)
    for event in events:
        w.set_recorded(event, tie)

    _, seen = everything(database, limit=2)

    assert seen == sorted(events, key=lambda e: str(e), reverse=True)


def test_the_cursor_keeps_microseconds_not_the_displayed_milliseconds(database: Database) -> None:
    w = World(database)
    first, second, third = (w.scan(f"SYN-US-{n}").source_event_id for n in range(3))
    base = datetime(2026, 6, 6, 6, 6, 6, 123000, tzinfo=UTC)
    # Same millisecond, one microsecond apart.
    w.set_recorded(first, base)
    w.set_recorded(second, base + timedelta(microseconds=1))
    w.set_recorded(third, base + timedelta(microseconds=2))

    _, seen = everything(database, limit=1)

    assert seen == [third, second, first]
    assert page(database, limit=1).items[0].recorded_at == base + timedelta(microseconds=2)


def test_recorded_time_range_is_inclusive_below_and_exclusive_above_in_utc(database: Database) -> None:
    w = World(database)
    a, b, c = (w.scan(f"SYN-R-{n}").source_event_id for n in range(3))
    start = datetime(2026, 7, 1, 0, 0, tzinfo=UTC)
    w.set_recorded(a, start - timedelta(microseconds=1))
    w.set_recorded(b, start)
    w.set_recorded(c, start + timedelta(days=1))
    plus8 = start.astimezone(__import__("datetime").timezone(timedelta(hours=8)))

    inside = page(database, recorded_from=plus8, recorded_to=start + timedelta(days=1))

    assert [i.source_event_id for i in inside.items] == [b]


def test_the_widest_legitimate_utc_range_reaches_postgresql_and_keeps_microseconds(database: Database) -> None:
    w = World(database)
    events = [w.scan(f"SYN-UTC-{n}").source_event_id for n in range(3)]
    tie = datetime(2026, 8, 8, 8, 8, 8, 999999, tzinfo=UTC)
    w.set_recorded(events[0], tie)
    zone = __import__("datetime").timezone

    widest = page(
        database,
        recorded_from=datetime.fromisoformat("0001-01-01T00:00:00-01:00"),  # 01:00 UTC on year 1
        recorded_to=datetime.fromisoformat("9999-12-31T23:59:59.999999+01:00"),  # 22:59:59.999999 UTC
    )
    exact = page(database, recorded_from=tie.astimezone(zone(timedelta(hours=-5))), recorded_to=tie + timedelta(microseconds=1))

    assert {i.source_event_id for i in widest.items} == set(events)
    assert [i.source_event_id for i in exact.items] == [events[0]]


def test_a_utc_overflowing_bound_is_422_over_http_with_a_real_database(database: Database, http: TestClient) -> None:
    World(database).scan("SYN-UTC-HTTP")
    before = _counts(database)

    for query in (
        "recorded_from=0001-01-01T00:00:00%2B01:00",
        "recorded_to=9999-12-31T23:59:59.999999-01:00",
        "recorded_from=0001-01-01T00:00:00%2B01:00&recorded_to=9999-12-31T23:59:59.999999-01:00",
    ):
        response = http.get(f"/api/v1/history/scans?{query}")
        assert response.status_code == 422, (query, response.status_code)
        assert response.json()["error_code"] == "validation_error"
        assert "0001-01-01" not in response.text and "9999-12-31" not in response.text
    assert http.get("/api/v1/history/scans?recorded_from=0001-01-01T00:00:00Z").status_code == 200
    assert _counts(database) == before


def test_a_new_scan_during_paging_is_not_mixed_into_later_pages_and_nothing_is_repeated(database: Database) -> None:
    w = World(database)
    for n in range(6):
        w.scan(f"SYN-C-{n}")
    first = page(database, limit=2)

    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(lambda n: w.scan(f"SYN-C-NEW-{n}"), range(4)))
    rest, cursor = [], first.next_cursor
    while cursor is not None:
        current = page(database, cursor, 2)
        rest.extend(i.source_event_id for i in current.items)
        cursor = current.next_cursor

    old = [i.source_event_id for i in first.items] + rest
    assert len(old) == 6 and len(set(old)) == 6
    # The newer scans are seen by reading the first page again.
    assert len(everything(database, 100)[1]) == 10


def test_a_late_committing_older_scan_is_listed_after_the_cursor_with_its_values(database: Database) -> None:
    """A transaction that started before the first page and committed after it (simulated by
    its recorded time) lands behind the cursor: it is on a later page, not lost."""
    w = World(database)
    for n in range(4):
        w.scan(f"SYN-L-{n}")
    first = page(database, limit=2)
    late = w.scan("SYN-L-LATE").source_event_id
    w.set_recorded(late, first.items[-1].recorded_at - timedelta(microseconds=1))

    rest, cursor = [], first.next_cursor
    while cursor is not None:
        current = page(database, cursor, 2)
        rest.extend(i.source_event_id for i in current.items)
        cursor = current.next_cursor

    assert rest[0] == late


# --- filters ----------------------------------------------------------------------------------


def test_batch_and_product_filters_isolate_records_and_combine_with_and(database: Database) -> None:
    w = World(database)
    ids = {
        "A-B1": w.scan("SYN-F-1", product=w.pa, batch=w.b1).source_event_id,
        "B-B1": w.scan("SYN-F-2", product=w.pb, batch=w.b1).source_event_id,
        "A-B2": w.scan("SYN-F-3", product=w.pa, batch=w.b2).source_event_id,
        "A-none": w.scan("SYN-F-4", product=w.pa, batch=None).source_event_id,
        "X-BX": w.scan("SYN-F-5", product=w.px, batch=w.bx).source_event_id,
    }

    def listed(**filters: Any) -> set[str]:
        found = {i.source_event_id for i in page(database, **filters).items}
        return {name for name, event in ids.items() if event in found}

    assert listed() == set(ids)
    assert listed(batch_id=w.b1) == {"A-B1", "B-B1"}
    assert listed(product_id=w.pa) == {"A-B1", "A-B2", "A-none"}
    assert listed(batch_id=w.b1, product_id=w.pb) == {"B-B1"}
    assert listed(batch_id=w.bx, product_id=w.pa) == set()
    assert listed(product_id=w.px) == {"X-BX"}


def test_a_mixed_product_batch_shows_each_scans_own_product_and_scan_time_limits(database: Database) -> None:
    w = World(database)
    a = w.scan("SYN-M-1", product=w.pa, score="85.50").source_event_id
    b = w.scan("SYN-M-2", product=w.pb, score="30.50", count=10).source_event_id
    # The Product's configuration changes later: older scans keep the limits they were judged by.
    w.limits(w.pa, "60", 12)
    a2 = w.scan("SYN-M-3", product=w.pa, score="55").source_event_id

    items = {i.source_event_id: i for i in page(database, batch_id=w.b1).items}

    assert (items[a].product_code, items[a].score_threshold, items[a].profile_version_number) == ("P-A", "50", 1)
    assert (items[a].camera_score, items[a].result) == ("85.50", ScanResult.PASS)
    assert (items[b].product_code, items[b].score_threshold, items[b].expected_camera_count) == ("P-B", "30.50", 10)
    assert items[b].camera_score == "30.50" and items[b].result is ScanResult.PASS
    assert (items[a2].score_threshold, items[a2].profile_version_number, items[a2].result) == ("60", 2, ScanResult.RED)
    assert items[a2].reasons == (RedReason.LOW_SCORE,)
    assert all(i.factory_code == "F1" for i in items.values())


def test_the_barcode_filter_is_exact_and_case_sensitive_and_keeps_leading_zeros(database: Database) -> None:
    w = World(database)
    upper = w.scan("SYN-ABC").source_event_id
    lower = w.scan("syn-abc").source_event_id
    zeros = w.scan("00114503").source_event_id
    duplicate = w.scan("00114503").source_event_id

    def barcodes(value: str) -> set[uuid.UUID]:
        return {i.source_event_id for i in page(database, barcode=value).items}

    assert barcodes("SYN-ABC") == {upper}
    assert barcodes("syn-abc") == {lower}
    assert barcodes("114503") == set()
    assert barcodes("00114503") == {zeros, duplicate}
    assert {i.barcode for i in page(database, barcode="00114503").items} == {"00114503"}


def test_result_and_reason_filters_show_red_and_no_read_as_recorded(database: Database) -> None:
    w = World(database)
    passed = w.scan("SYN-P-1").source_event_id
    low = w.scan("SYN-P-2", score="1").source_event_id
    dup = w.scan("SYN-P-1").source_event_id
    no_read = w.scan("", score="0", count=0).source_event_id

    items = {i.source_event_id: i for i in page(database).items}

    assert items[passed].result is ScanResult.PASS and items[passed].reject_request_state is None
    assert items[low].reasons == (RedReason.LOW_SCORE,)
    assert items[low].reject_request_state is RejectState.PENDING
    assert items[dup].reasons == (RedReason.DUPLICATE,)
    assert items[no_read].result is ScanResult.NO_READ
    assert items[no_read].barcode == "" and items[no_read].reasons == ()
    assert items[no_read].reject_request_state is RejectState.PENDING  # a NO_READ is rejected
    assert {i.source_event_id for i in page(database, result=ScanResult.RED).items} == {low, dup}
    assert {i.source_event_id for i in page(database, result=ScanResult.NO_READ).items} == {no_read}
    assert {i.source_event_id for i in page(database, reason=RedReason.DUPLICATE).items} == {dup}
    assert page(database, result=ScanResult.PASS, reason=RedReason.LOW_SCORE).items == ()


def test_unknown_batch_or_product_is_404(database: Database) -> None:
    World(database)
    with pytest.raises(BatchNotFoundError):
        page(database, batch_id=uuid.uuid4())
    with pytest.raises(ProductNotFoundError):
        page(database, product_id=uuid.uuid4())


# --- History ON / OFF ------------------------------------------------------------------------


def test_scans_recorded_while_history_is_off_are_never_listed_and_their_audit_stays(database: Database) -> None:
    w = World(database)
    on = w.scan("SYN-ON-1").source_event_id
    history_setting.set_history_setting(database, enabled=False)
    off_red = w.scan("SYN-OFF-1", score="1").source_event_id
    off_no_read = w.scan("", score="0", count=0).source_event_id
    history_setting.set_history_setting(database, enabled=True)
    on2 = w.scan("SYN-ON-2").source_event_id

    listed = [i.source_event_id for i in page(database).items]

    assert listed == [on2, on]
    assert off_red not in listed and off_no_read not in listed
    # The mandatory records of the OFF scans are kept (requirements 8.2).
    assert _one(database, "SELECT count(*) FROM scan_decisions WHERE source_event_id IN (:a, :b)", a=off_red, b=off_no_read) == 2
    assert _one(database, "SELECT state FROM reject_requests WHERE source_event_id = :e", e=off_red) == "PENDING"
    assert page(database, barcode="SYN-OFF-1").items == ()


# --- CAMERA / FIXED and pinned columns --------------------------------------------------------


def _camera(*pairs: tuple[str, str]) -> list[dict[str, Any]]:
    return [{"position": 20 + 10 * n, "name": name, "value": value} for n, (name, value) in enumerate(pairs)]


def test_a_batch_view_pins_camera_then_fixed_columns_and_keeps_namespaces_apart(database: Database) -> None:
    w = World(database)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="BATCH", target_id=w.b1, name="Brand", value="Special")
    first = w.scan("SYN-COL-1", camera=_camera(("Brand", "FromCamera"), ("SAP", "00114503"))).source_event_id
    second = w.scan("SYN-COL-2", camera=_camera(("sap", "7"))).source_event_id
    no_batch = w.scan("SYN-COL-3", batch=None, camera=_camera(("Brand", "X"))).source_event_id

    view = page(database, batch_id=w.b1)

    assert view.view == "BATCH"
    assert [(c.source, c.display_name) for c in view.columns] == [("CAMERA", "Brand"), ("CAMERA", "SAP"), ("FIXED", "Brand")]
    assert view.column_set_version == max(c.ordinal for c in view.columns)
    items = {i.source_event_id: i for i in view.items}
    assert no_batch not in items
    assert [(v.present, v.value) for v in items[first].column_values] == [(True, "FromCamera"), (True, "00114503"), (True, "Special")]
    # A different spelling of SAP fills the SAP column; this scan had no Camera Brand: missing, not guessed.
    assert [(v.present, v.value) for v in items[second].column_values] == [(False, None), (True, "7"), (True, "Special")]
    assert items[first].other_fields == ()
    assert items[first].camera_fields[0] == {"position": 20, "name": "Brand", "value": "FromCamera"}
    assert items[first].fixed_fields[0]["value"] == "Special" and items[first].fixed_fields[0]["scope"] == "BATCH"


def test_without_a_batch_filter_there_are_no_field_columns_and_every_value_is_labelled(database: Database) -> None:
    w = World(database)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="FACTORY", target_id=w.f1, name="Country", value="Malaysia")
    in_batch = w.scan("SYN-ALL-1", camera=_camera(("Brand", "FromCamera"))).source_event_id
    no_batch = w.scan("SYN-ALL-2", batch=None, camera=_camera(("Model", "100 Plus"))).source_event_id

    view = page(database)

    assert view.view == "ALL" and view.columns == () and view.column_set_version is None
    items = {i.source_event_id: i for i in view.items}
    assert [(f.source, f.name, f.value) for f in items[in_batch].other_fields] == [
        ("CAMERA", "Brand", "FromCamera"), ("FIXED", "Country", "Malaysia")
    ]
    assert [(f.source, f.name, f.value) for f in items[no_batch].other_fields] == [
        ("CAMERA", "Model", "100 Plus"), ("FIXED", "Country", "Malaysia")
    ]
    assert items[no_batch].batch_id is None and items[no_batch].batch_code is None


def test_pinned_columns_do_not_change_while_paging_when_new_fields_are_discovered(database: Database) -> None:
    w = World(database)
    for n in range(3):
        w.scan(f"SYN-PIN-{n}", camera=_camera(("Brand", f"b{n}")))
    first = page(database, limit=1, batch_id=w.b1)
    # A newer scan brings a new Camera name (catalogued now), and a late-committing older
    # scan (recorded time set behind the cursor) brings another new name.
    w.scan("SYN-PIN-NEW", camera=_camera(("Model", "M")))
    late = w.scan("SYN-PIN-LATE", camera=_camera(("Line", "L"), ("Brand", "late"))).source_event_id
    w.set_recorded(late, first.items[0].recorded_at - timedelta(microseconds=1))

    second = page(database, first.next_cursor, 1, batch_id=w.b1)

    assert [c.display_name for c in second.columns] == [c.display_name for c in first.columns] == ["Brand"]
    assert second.column_set_version == first.column_set_version
    assert second.items[0].source_event_id == late
    assert [(v.present, v.value) for v in second.items[0].column_values] == [(True, "late")]
    assert [(f.source, f.name) for f in second.items[0].other_fields] == [("CAMERA", "Line")]
    # A new sequence pins the current catalogue.
    assert [c.display_name for c in page(database, batch_id=w.b1).columns] == ["Brand", "Model", "Line"]


def test_a_cursor_whose_pinned_columns_cannot_be_reproduced_is_refused(database: Database) -> None:
    w = World(database)
    for n in range(2):
        w.scan(f"SYN-X-{n}", camera=_camera(("Brand", "b")))
    first = page(database, limit=1, batch_id=w.b1)
    # Test set-up only: violate the catalogue's never-deleted invariant to prove it is detected.
    with database.transaction() as session:
        session.execute(text("DELETE FROM batch_field_catalog WHERE batch_id = :b"), {"b": w.b1})

    with pytest.raises(HistoryColumnsChangedError):
        page(database, first.next_cursor, 1, batch_id=w.b1)


def test_snapshots_are_listed_as_recorded_after_edit_rename_and_disable(database: Database) -> None:
    w = World(database)
    field = custom_fields.create_custom_field(database, factory_id=w.f1, scope="PRODUCT", target_id=w.pa, name="Brand", value="MOTUL")
    before = w.scan("SYN-SNAP-1").source_event_id
    changed, _ = custom_fields.update_custom_field(
        database, field_id=field.id, expected_version=1, name="Marque", value="CASTROL", enabled=True
    )
    after = w.scan("SYN-SNAP-2").source_event_id
    custom_fields.update_custom_field(
        database, field_id=field.id, expected_version=changed.version_number, name="Marque", value="CASTROL", enabled=False
    )
    disabled = w.scan("SYN-SNAP-3").source_event_id

    items = {i.source_event_id: i for i in page(database, batch_id=w.b1).items}

    assert [(f["name"], f["value"], f["version"]) for f in items[before].fixed_fields] == [("Brand", "MOTUL", 1)]
    assert [(f["name"], f["value"], f["version"]) for f in items[after].fixed_fields] == [("Marque", "CASTROL", 2)]
    assert items[disabled].fixed_fields == ()
    view = page(database, batch_id=w.b1)
    assert [c.display_name for c in view.columns if c.source == "FIXED"] == ["Brand", "Marque"]


# --- cursor misuse ----------------------------------------------------------------------------


def test_a_cursor_must_be_used_with_its_own_filters_and_name_a_recorded_scan(database: Database) -> None:
    w = World(database)
    for n in range(3):
        w.scan(f"SYN-K-{n}")
    first = page(database, limit=1)
    assert first.next_cursor is not None

    with pytest.raises(InvalidHistoryQueryError):
        page(database, first.next_cursor, 1, result=ScanResult.RED)
    with pytest.raises(InvalidHistoryQueryError):
        page(database, first.next_cursor, 1, batch_id=w.b1)
    forged = history._Cursor(
        recorded=first.items[0].recorded_at, source_event_id=uuid.uuid4(),
        filters_digest=HistoryFilters().digest(), pin=None, pin_count=0,
    ).encode()
    with pytest.raises(InvalidHistoryQueryError):
        page(database, forged, 1)
    moved = history._Cursor(
        recorded=first.items[0].recorded_at + timedelta(microseconds=1), source_event_id=first.items[0].source_event_id,
        filters_digest=HistoryFilters().digest(), pin=None, pin_count=0,
    ).encode()
    with pytest.raises(InvalidHistoryQueryError):
        page(database, moved, 1)


# --- read only, rollback, plans ---------------------------------------------------------------


def test_reading_history_writes_nothing_and_a_failed_scan_leaves_nothing_listed(database: Database) -> None:
    w = World(database)
    w.scan("SYN-RO-1")
    before = _counts(database)

    everything(database, 1)
    page(database, batch_id=w.b1)
    with pytest.raises(Exception):
        # A scan for a Product of another Factory's Batch is refused: its transaction rolls back.
        w.scan("SYN-RO-BAD", product=w.px, batch=w.b1)

    assert _counts(database) == before
    assert page(database, barcode="SYN-RO-BAD").items == ()


def test_each_page_is_read_in_a_read_only_repeatable_read_transaction(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    World(database).scan("SYN-TX-1")
    seen: list[tuple[str, str]] = []
    original = history._columns

    def spy(session, batch_id, pin):  # type: ignore[no-untyped-def]
        seen.append((
            session.execute(text("SHOW transaction_isolation")).scalar_one(),
            session.execute(text("SHOW transaction_read_only")).scalar_one(),
        ))
        return original(session, batch_id, pin)

    monkeypatch.setattr(history, "_columns", spy)
    w_batch = _one(database, "SELECT id FROM batches WHERE code = 'B1'")
    page(database, batch_id=w_batch)

    assert seen == [("repeatable read", "on")]


_VOLUME = """
INSERT INTO factories (id, code, name) VALUES ('00000000-0000-4000-8000-000000000001', 'VF', 'Volume factory');
INSERT INTO products (id, factory_id, code, name)
  SELECT ('00000000-0000-4000-8001-' || lpad(g::text, 12, '0'))::uuid, '00000000-0000-4000-8000-000000000001', 'VP-' || g, 'Volume ' || g
  FROM generate_series(1, 21) g;
INSERT INTO barcode_profile_versions (id, product_id, version_number, min_camera_score, expected_camera_count, barcode_format)
  SELECT ('00000000-0000-4000-8002-' || lpad(g::text, 12, '0'))::uuid, ('00000000-0000-4000-8001-' || lpad(g::text, 12, '0'))::uuid, 1, 50, 12, '{}'
  FROM generate_series(1, 21) g;
INSERT INTO batches (id, factory_id, code)
  SELECT ('00000000-0000-4000-8003-' || lpad(g::text, 12, '0'))::uuid, '00000000-0000-4000-8000-000000000001', 'VB-' || g
  FROM generate_series(1, 21) g;
-- 30 000 receipts over 20 Products and 20 Batches; Product 21 and Batch 21 only in the oldest 300.
INSERT INTO event_receipts (source_event_id, fingerprint_version, fingerprint, product_id, profile_version_id, batch_id, barcode_claim, created_at)
  SELECT ('00000000-0000-4000-9000-' || lpad(g::text, 12, '0'))::uuid, 2, repeat('a', 64),
         ('00000000-0000-4000-8001-' || lpad((CASE WHEN g <= 300 THEN 21 ELSE g % 20 + 1 END)::text, 12, '0'))::uuid,
         ('00000000-0000-4000-8002-' || lpad((CASE WHEN g <= 300 THEN 21 ELSE g % 20 + 1 END)::text, 12, '0'))::uuid,
         ('00000000-0000-4000-8003-' || lpad((CASE WHEN g <= 300 THEN 21 ELSE g % 20 + 1 END)::text, 12, '0'))::uuid,
         'FIRST_OCCURRENCE', timestamptz '2026-01-01 00:00:00+00' + g * interval '1 second'
  FROM generate_series(1, 30000) g;
INSERT INTO scan_decisions (source_event_id, result, is_duplicate, is_low_score, is_count_too_short, history_recorded)
  SELECT source_event_id, 'PASS', false, false, false, true FROM event_receipts;
INSERT INTO scan_history (source_event_id, barcode, camera_score, camera_count, captured_at)
  SELECT source_event_id, 'VOL-' || source_event_id, 85.50, 12, created_at FROM event_receipts;
ANALYZE event_receipts; ANALYZE scan_history; ANALYZE scan_decisions;
"""


def test_each_filter_shape_uses_its_0008_index_on_a_realistic_volume(database: Database) -> None:
    """30 000 synthetic receipts (test set-up only, inserted directly): the planner, with its
    normal settings, chooses the 0008 index for each History filter shape. The 200 000-row
    timings are in the contract, section 11.3."""
    with database.transaction() as session:
        session.execute(text(_VOLUME))
    old_batch = uuid.UUID("00000000-0000-4000-8003-000000000021")
    rare_product = uuid.UUID("00000000-0000-4000-8001-000000000021")
    shapes = {
        "ix_event_receipts_created_at": HistoryFilters(),
        "ix_event_receipts_batch_id_created_at": HistoryFilters(batch_id=old_batch),
        "ix_event_receipts_product_id_created_at": HistoryFilters(product_id=rare_product),
        "ix_scan_history_barcode": HistoryFilters(barcode="VOL-00000000-0000-4000-9000-000000012345"),
    }
    for index, filters in shapes.items():
        sql = str(history._query(filters).limit(101).compile(dialect=postgresql.dialect(), compile_kwargs={"literal_binds": True}))
        with database.session() as session:
            plan = "\n".join(session.execute(text("EXPLAIN " + sql)).scalars())
        assert index in plan, (index, plan)
        assert "Seq Scan on event_receipts" not in plan and "Seq Scan on scan_history" not in plan, plan
    assert len(page(database, batch_id=old_batch, limit=500).items) == 300
    assert len(page(database, barcode="VOL-00000000-0000-4000-9000-000000012345").items) == 1


# --- HTTP -------------------------------------------------------------------------------------


@pytest.fixture
def http(database: Database) -> TestClient:
    app = create_app(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL))
    return loopback_client(app)


def test_the_http_page_is_typed_text_safe_and_utc(database: Database, http: TestClient) -> None:
    w = World(database)
    custom_fields.create_custom_field(database, factory_id=w.f1, scope="BATCH", target_id=w.b1, name="Line", value="A")
    w.scan("00114503", score="85.50", camera=_camera(("SAP", "00114503")))
    w.scan("SYN-HTTP-2", score="85.50", camera=_camera(("SAP", "1")))

    response = http.get(f"/api/v1/history/scans?batch_id={w.b1}&limit=1")
    body = response.json()

    assert response.status_code == 200
    assert body["view"] == "BATCH" and body["has_more"] is True and body["next_cursor"]
    assert [(c["source"], c["display_name"]) for c in body["columns"]] == [("CAMERA", "SAP"), ("FIXED", "Line")]
    item = body["items"][0]
    assert item["camera_score"] == "85.50" and item["score_threshold"] == "50"
    assert item["recorded_at"].endswith("Z") and item["captured_at"] == "2026-01-02T03:04:05.123456Z"
    assert item["column_values"] == [{"present": True, "value": "1"}, {"present": True, "value": "A"}]
    nxt = http.get(f"/api/v1/history/scans?batch_id={w.b1}&limit=1&cursor={body['next_cursor']}").json()
    assert nxt["items"][0]["barcode"] == "00114503" and nxt["items"][0]["camera_fields"][0]["value"] == "00114503"
    assert nxt["columns"] == body["columns"] and nxt["has_more"] is False and nxt["next_cursor"] is None
    other = http.get(f"/api/v1/history/scans?limit=1&cursor={body['next_cursor']}")
    assert other.status_code == 422 and body["next_cursor"] not in other.text
    assert http.get(f"/api/v1/history/scans?batch_id={uuid.uuid4()}").status_code == 404
