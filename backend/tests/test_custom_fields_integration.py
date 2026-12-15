"""Operator fixed fields in PostgreSQL (Phase 1.1G-M2).

Skipped unless STV2_TEST_DATABASE_URL is set. Reached only through the guarded
fixtures of tests/conftest.py. Synthetic data only. Concurrency is made
deterministic by holding one transaction open while another is shown to wait
(or not to wait), not by timing alone.
"""

import threading
import uuid
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError

from app.application import batches, custom_fields, history_setting, scan_events
from app.application import product_configuration as configuration
from app.application.custom_fields import DuplicateFieldNameError, StaleVersionError, TargetFactoryMismatchError
from app.domain.product_configuration import InvalidConfigurationValueError
from app.domain.scan_event import RedReason, ScanEvent, ScanResult
from app.infrastructure.database import Database
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)
TURKISH = ("tr-TR-x-icu", "tr-x-icu", "tr-CY-x-icu")


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


class World:
    """Factory F1 with Products P-A, P-B (limits 50 / 12) and Batches B1, B2; and Factory F2."""

    def __init__(self, database: Database) -> None:
        self.database = database
        self.f1 = configuration.create_factory(database, code="F1", name="Synthetic factory 1").id
        self.f2 = configuration.create_factory(database, code="F2", name="Synthetic factory 2").id
        self.pa = self._product(self.f1, "P-A")
        self.pb = self._product(self.f1, "P-B")
        self.p2 = self._product(self.f2, "P-X")
        self.b1 = batches.create_batch(database, factory_id=self.f1, code="B1").id
        self.b2 = batches.create_batch(database, factory_id=self.f1, code="B2").id
        self.b2x = batches.create_batch(database, factory_id=self.f2, code="BX").id

    def _product(self, factory: uuid.UUID, code: str) -> uuid.UUID:
        product = configuration.create_product(self.database, factory_id=factory, code=code, name=f"Synthetic {code}").id
        configuration.create_barcode_profile_version(
            self.database, product_id=product, min_camera_score=Decimal("50"), expected_camera_count=12,
            barcode_format={},
        )
        return product

    def field(self, scope: str, target: uuid.UUID, name: str, value: str, factory: uuid.UUID | None = None):  # type: ignore[no-untyped-def]
        return custom_fields.create_custom_field(
            self.database, factory_id=factory or self.f1, scope=scope, target_id=target, name=name, value=value
        )

    def scan(  # type: ignore[no-untyped-def]
        self, barcode: str, *, product: uuid.UUID | None = None, batch: uuid.UUID | None | str = "b1",
        score: str = "90", count: int = 12, event: uuid.UUID | None = None, camera: list | None = None,
    ):
        return scan_events.process_scan_event(self.database, self.event(
            barcode, product=product, batch=batch, score=score, count=count, event=event, camera=camera
        ))

    def event(  # type: ignore[no-untyped-def]
        self, barcode: str, *, product: uuid.UUID | None = None, batch: uuid.UUID | None | str = "b1",
        score: str = "90", count: int = 12, event: uuid.UUID | None = None, camera: list | None = None,
    ) -> ScanEvent:
        return ScanEvent.create(
            source_event_id=event or uuid.uuid4(),
            product_id=product or self.pa,
            batch_id=self.b1 if batch == "b1" else batch,
            barcode=barcode,
            camera_score=Decimal(score),
            camera_count=count,
            captured_at=CAPTURED,
            camera_fields=camera,
        )


def _values(fixed: list[dict[str, object]] | None) -> dict[str, tuple[object, object]]:
    return {str(f["name"]): (f["value"], f["scope"]) for f in fixed or []}


def _one(database: Database, sql: str, **params: object) -> object:
    with database.session() as session:
        return session.execute(text(sql), params).scalar_one()


def _all(database: Database, sql: str, **params: object) -> list[tuple[object, ...]]:
    with database.session() as session:
        return [tuple(r) for r in session.execute(text(sql), params)]


def _stored_snapshot(database: Database, event: uuid.UUID) -> object:
    return _one(database, "SELECT fixed_fields FROM scan_history WHERE source_event_id = :e", e=event)


def _counts(database: Database) -> dict[str, int]:
    tables = ("event_receipts", "scan_decisions", "reject_requests", "scan_history", "batch_field_catalog",
              "custom_fields", "custom_field_versions")
    return {t: int(_one(database, f"SELECT count(*) FROM {t}")) for t in tables}  # type: ignore[call-overload]


# --- A. scope precedence (D7) -------------------------------------------------------------


def test_the_owners_example_resolves_batch_over_product_over_factory(database: Database) -> None:
    w = World(database)
    w.field("FACTORY", w.f1, "Country", "Malaysia")
    w.field("FACTORY", w.f1, "Brand", "Company A")
    w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    w.field("BATCH", w.b1, "Brand", "Special")
    w.field("BATCH", w.b1, "Line", "A")

    processed = w.scan("SYN-M2-OWNER")

    assert processed.fixed_fields == [
        {"name": "Brand", "value": "Special", "scope": "BATCH", "custom_field_id": processed.fixed_fields[0]["custom_field_id"], "version": 1},  # type: ignore[index]
        {"name": "Country", "value": "Malaysia", "scope": "FACTORY", "custom_field_id": processed.fixed_fields[1]["custom_field_id"], "version": 1},  # type: ignore[index]
        {"name": "Line", "value": "A", "scope": "BATCH", "custom_field_id": processed.fixed_fields[2]["custom_field_id"], "version": 1},  # type: ignore[index]
    ]
    assert len([f for f in processed.fixed_fields or [] if str(f["name"]).lower() == "brand"]) == 1


def test_factory_only_product_over_factory_and_unrelated_targets_do_not_leak(database: Database) -> None:
    w = World(database)
    w.field("FACTORY", w.f1, "Brand", "Company A")
    w.field("PRODUCT", w.pb, "Brand", "Other product")
    w.field("BATCH", w.b2, "Line", "Other batch")
    w.field("FACTORY", w.f2, "Country", "Other factory", factory=w.f2)

    factory_only = w.scan("SYN-M2-A1")
    w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    product_over = w.scan("SYN-M2-A2")

    assert _values(factory_only.fixed_fields) == {"Brand": ("Company A", "FACTORY")}
    assert _values(product_over.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT")}


def test_names_resolve_by_their_ascii_key_and_keep_the_applied_spelling(database: Database) -> None:
    w = World(database)
    w.field("FACTORY", w.f1, "BRAND", "Company A")
    w.field("BATCH", w.b1, "brand", "Special")

    processed = w.scan("SYN-M2-CASE")

    assert _values(processed.fixed_fields) == {"brand": ("Special", "BATCH")}


def test_two_products_in_one_batch_each_get_their_own_product_fields_and_the_shared_batch_fields(
    database: Database,
) -> None:
    w = World(database)
    w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    w.field("PRODUCT", w.pb, "Brand", "CASTROL")
    w.field("BATCH", w.b1, "Line", "A")

    a = w.scan("SYN-M2-MULTI-A", product=w.pa)
    b = w.scan("SYN-M2-MULTI-B", product=w.pb)

    assert _values(a.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT"), "Line": ("A", "BATCH")}
    assert _values(b.fixed_fields) == {"Brand": ("CASTROL", "PRODUCT"), "Line": ("A", "BATCH")}


def test_a_scan_without_a_batch_gets_factory_and_product_fields_only(database: Database) -> None:
    w = World(database)
    w.field("FACTORY", w.f1, "Country", "Malaysia")
    w.field("BATCH", w.b1, "Line", "A")

    processed = w.scan("SYN-M2-NOBATCH", batch=None)

    assert _values(processed.fixed_fields) == {"Country": ("Malaysia", "FACTORY")}
    assert _one(database, "SELECT count(*) FROM batch_field_catalog") == 0


def test_the_effective_preview_uses_the_same_resolution(database: Database) -> None:
    w = World(database)
    w.field("FACTORY", w.f1, "Brand", "Company A")
    w.field("BATCH", w.b1, "Brand", "Special")

    preview = custom_fields.effective_fields(database, product_id=w.pa, batch_id=w.b1)
    scanned = w.scan("SYN-M2-PREVIEW")

    assert [f.stored() for f in preview] == scanned.fixed_fields
    with pytest.raises(TargetFactoryMismatchError):
        custom_fields.effective_fields(database, product_id=w.pa, batch_id=w.b2x)


# --- B. Camera / Fixed separation (D8) -------------------------------------------------


def test_a_camera_brand_and_a_fixed_brand_are_kept_apart_and_catalogued_separately(database: Database) -> None:
    w = World(database)
    w.field("PRODUCT", w.pa, "Brand", "MOTUL")

    processed = w.scan("SYN-M2-SEP", camera=[{"position": 4, "name": "Brand", "value": "FromCamera"}])

    assert processed.camera_fields == [{"position": 4, "name": "Brand", "value": "FromCamera"}]
    assert _values(processed.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT")}
    assert _all(database, "SELECT source, name_key, display_name FROM batch_field_catalog ORDER BY ordinal") == [
        ("CAMERA", "brand", "Brand"),
        ("FIXED", "brand", "Brand"),
    ]
    history = _all(database, "SELECT camera_fields, fixed_fields FROM scan_history")[0]
    assert history[0] == [{"position": 4, "name": "Brand", "value": "FromCamera"}]
    assert history[1][0]["value"] == "MOTUL"  # type: ignore[index]


# --- C. historical immutability (D10) ------------------------------------------------------


def test_editing_renaming_and_disabling_never_change_a_recorded_snapshot(database: Database) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    first = w.scan("SYN-M2-HIST-1")
    before = _stored_snapshot(database, first.source_event_id)

    changed, _ = custom_fields.update_custom_field(
        database, field_id=brand.id, expected_version=1, name="Brand", value="CASTROL", enabled=True
    )
    second = w.scan("SYN-M2-HIST-2")
    renamed, _ = custom_fields.update_custom_field(
        database, field_id=brand.id, expected_version=2, name="Marque", value="CASTROL", enabled=True
    )
    third = w.scan("SYN-M2-HIST-3")
    custom_fields.update_custom_field(
        database, field_id=brand.id, expected_version=3, name="Marque", value="CASTROL", enabled=False
    )
    fourth = w.scan("SYN-M2-HIST-4")

    # Byte-for-byte the same JSON as before every change.
    assert _stored_snapshot(database, first.source_event_id) == before
    assert _values(first.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT")}
    assert _values(second.fixed_fields) == {"Brand": ("CASTROL", "PRODUCT")}
    assert _values(third.fixed_fields) == {"Marque": ("CASTROL", "PRODUCT")}
    assert fourth.fixed_fields is None
    assert (changed.version_number, renamed.version_number) == (2, 3)
    # Every state is kept as a version; the snapshots name the version they took.
    versions = custom_fields.list_versions(database, brand.id)
    assert [(v.version_number, v.name, v.value, v.enabled) for v in versions] == [
        (1, "Brand", "MOTUL", True), (2, "Brand", "CASTROL", True), (3, "Marque", "CASTROL", True),
        (4, "Marque", "CASTROL", False),
    ]
    assert [f["version"] for f in (first.fixed_fields or []) + (second.fixed_fields or []) + (third.fixed_fields or [])] == [1, 2, 3]
    # The old spelling stays a FIXED column next to the new one.
    assert [r[0] for r in _all(database, "SELECT display_name FROM batch_field_catalog WHERE source = 'FIXED' ORDER BY ordinal")] == ["Brand", "Marque"]


# --- D. History ON / OFF and NO_READ (D16) --------------------------------------------------


@pytest.mark.parametrize(
    ("barcode", "score", "count", "result"),
    [("SYN-M2-PASS", "90", 12, ScanResult.PASS), ("SYN-M2-RED", "1", 12, ScanResult.RED), ("", "0", 0, ScanResult.NO_READ)],
)
def test_history_on_snapshots_pass_red_and_no_read(
    database: Database, barcode: str, score: str, count: int, result: ScanResult
) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")

    processed = w.scan(barcode, score=score, count=count)

    assert processed.result is result
    assert _values(processed.fixed_fields) == {"Line": ("A", "BATCH")}
    assert _values(_stored_snapshot(database, processed.source_event_id)) == {"Line": ("A", "BATCH")}  # type: ignore[arg-type]
    # RED and NO_READ are rejected (NO_READ since 2026-12-15).
    assert _counts(database)["reject_requests"] == (0 if result is ScanResult.PASS else 1)


def test_history_off_keeps_no_snapshot_and_no_fixed_catalogue_but_every_mandatory_record(database: Database) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")
    history_setting.set_history_setting(database, enabled=False)

    red = w.scan("SYN-M2-OFF", score="1")
    no_read = w.scan("", score="0", count=0)

    assert (red.fixed_fields, no_read.fixed_fields) == (None, None)
    counts = _counts(database)
    assert (counts["event_receipts"], counts["scan_decisions"], counts["reject_requests"]) == (2, 2, 2)
    assert (counts["scan_history"], counts["batch_field_catalog"]) == (0, 0)
    # The configuration itself is kept: it is operation data, not scan history.
    assert (counts["custom_fields"], counts["custom_field_versions"]) == (1, 1)


def test_fixed_fields_never_change_the_decision_or_the_reject(database: Database) -> None:
    w = World(database)
    plain = w.scan("SYN-M2-DEC-1", score="1")
    w.field("FACTORY", w.f1, "Brand", "Company A")
    w.field("BATCH", w.b1, "Line", "A")
    with_fields = w.scan("SYN-M2-DEC-2", score="1")

    assert (plain.result, plain.reasons) == (with_fields.result, with_fields.reasons) == (ScanResult.RED, (RedReason.LOW_SCORE,))
    assert _counts(database)["reject_requests"] == 2


# --- E. replay and concurrency -----------------------------------------------------------


def test_a_replay_after_a_configuration_change_returns_the_original_snapshot(database: Database) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    event = w.event("SYN-M2-REPLAY", score="1")
    first = scan_events.process_scan_event(database, event)
    custom_fields.update_custom_field(database, field_id=brand.id, expected_version=1, name="Brand", value="CASTROL", enabled=True)
    w.field("BATCH", w.b1, "Line", "A")
    before = _counts(database)

    again = scan_events.process_scan_event(database, event)

    assert again.replayed is True
    assert again.fixed_fields == first.fixed_fields
    assert _values(again.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT")}
    assert _counts(database) == before


def test_a_no_read_replay_is_idempotent(database: Database) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")
    event = w.event("", score="0", count=0)

    first = scan_events.process_scan_event(database, event)
    before = _counts(database)
    again = scan_events.process_scan_event(database, event)

    assert (again.replayed, again.result, again.fixed_fields) == (True, ScanResult.NO_READ, first.fixed_fields)
    assert _counts(database) == before


def test_a_scan_does_not_wait_for_an_open_configuration_change_and_sees_one_committed_state(
    database: Database,
) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    line = w.field("BATCH", w.b1, "Line", "A")
    reached, release = threading.Event(), threading.Event()

    def change_both_in_one_transaction() -> None:
        with database.transaction() as session:
            session.execute(text("UPDATE custom_fields SET value = 'CASTROL', version_number = 2 WHERE id = :i"), {"i": brand.id})
            session.execute(text("UPDATE custom_fields SET value = 'B', version_number = 2 WHERE id = :i"), {"i": line.id})
            reached.set()
            assert release.wait(timeout=20)

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(change_both_in_one_transaction)
        assert reached.wait(timeout=20)
        during = pool.submit(w.scan, "SYN-M2-CONC-1").result(timeout=10)  # does not block
        release.set()
        holder.result(timeout=20)
    after = w.scan("SYN-M2-CONC-2")

    # Never a mixture: all of the old state, then all of the new one.
    assert _values(during.fixed_fields) == {"Brand": ("MOTUL", "PRODUCT"), "Line": ("A", "BATCH")}
    assert _values(after.fixed_fields) == {"Brand": ("CASTROL", "PRODUCT"), "Line": ("B", "BATCH")}


def test_concurrent_scans_with_the_same_configuration_add_each_fixed_column_once(database: Database) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")
    w.field("FACTORY", w.f1, "Brand", "Company A")
    events = [w.event(f"SYN-M2-PAR-{i}", score="1") for i in range(6)]
    barrier = threading.Barrier(len(events))

    def attempt(event: ScanEvent):  # type: ignore[no-untyped-def]
        barrier.wait(timeout=10)
        return scan_events.process_scan_event(database, event)

    with ThreadPoolExecutor(max_workers=len(events)) as pool:
        processed = list(pool.map(attempt, events))

    assert all(_values(p.fixed_fields) == {"Brand": ("Company A", "FACTORY"), "Line": ("A", "BATCH")} for p in processed)
    assert _all(database, "SELECT source, name_key FROM batch_field_catalog ORDER BY ordinal") == [("FIXED", "brand"), ("FIXED", "line")]
    assert _counts(database)["reject_requests"] == 6


def test_concurrent_edits_from_the_same_version_apply_once_and_the_other_is_stale(database: Database) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    barrier = threading.Barrier(2)

    def edit(value: str) -> object:
        barrier.wait(timeout=10)
        try:
            return custom_fields.update_custom_field(
                database, field_id=brand.id, expected_version=1, name="Brand", value=value, enabled=True
            )
        except StaleVersionError as exc:
            return exc

    with ThreadPoolExecutor(max_workers=2) as pool:
        outcomes = list(pool.map(edit, ["ONE", "TWO"]))

    assert sum(isinstance(o, StaleVersionError) for o in outcomes) == 1
    assert [v.version_number for v in custom_fields.list_versions(database, brand.id)] == [1, 2]


def test_concurrent_creation_of_sap_and_sap_for_one_target_keeps_one(database: Database) -> None:
    w = World(database)
    barrier = threading.Barrier(2)

    def create(name: str) -> object:
        barrier.wait(timeout=10)
        try:
            return w.field("BATCH", w.b1, name, "1")
        except DuplicateFieldNameError as exc:
            return exc

    with ThreadPoolExecutor(max_workers=2) as pool:
        outcomes = list(pool.map(create, ["SAP", "sap"]))

    assert sum(isinstance(o, DuplicateFieldNameError) for o in outcomes) == 1
    assert _counts(database)["custom_fields"] == 1


def test_a_failed_scan_transaction_leaves_no_snapshot_catalogue_or_audit_row(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")
    original = scan_events._discover_fields

    def fail_on_fixed(session, batch_id, source_event_id, names, source):  # type: ignore[no-untyped-def]
        original(session, batch_id, source_event_id, names, source)
        if source == "FIXED":
            raise RuntimeError("synthetic failure after the snapshot and the FIXED catalogue writes")

    monkeypatch.setattr(scan_events, "_discover_fields", fail_on_fixed)
    with pytest.raises(RuntimeError):
        w.scan("SYN-M2-ROLLBACK", score="1")

    counts = _counts(database)
    assert {k: counts[k] for k in ("event_receipts", "scan_decisions", "reject_requests", "scan_history", "batch_field_catalog")} == {
        "event_receipts": 0, "scan_decisions": 0, "reject_requests": 0, "scan_history": 0, "batch_field_catalog": 0,
    }
    assert _one(database, "SELECT count(*) FROM global_barcodes") == 0


# --- F. validation, conflicts, collation, persistence --------------------------------------


def test_scope_target_rules_and_cross_factory_references_are_refused(database: Database) -> None:
    w = World(database)

    with pytest.raises(InvalidConfigurationValueError):
        w.field("FACTORY", w.pa, "Brand", "x")  # FACTORY scope names its Factory
    with pytest.raises(TargetFactoryMismatchError):
        w.field("PRODUCT", w.p2, "Brand", "x")  # a Product of F2 under F1
    with pytest.raises(TargetFactoryMismatchError):
        w.field("BATCH", w.b2x, "Brand", "x")
    with pytest.raises(configuration.ProductNotFoundError):
        w.field("PRODUCT", uuid.uuid4(), "Brand", "x")
    with pytest.raises(batches.BatchNotFoundError):
        w.field("BATCH", uuid.uuid4(), "Brand", "x")
    with pytest.raises(configuration.FactoryNotFoundError):
        w.field("FACTORY", uuid.uuid4(), "Brand", "x", factory=uuid.uuid4())
    assert _counts(database)["custom_fields"] == 0


def test_same_name_conflicts_and_disabled_fields(database: Database) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    other = w.field("PRODUCT", w.pa, "Line", "A")

    with pytest.raises(DuplicateFieldNameError):
        w.field("PRODUCT", w.pa, "BRAND", "again")
    with pytest.raises(DuplicateFieldNameError):
        custom_fields.update_custom_field(database, field_id=other.id, expected_version=1, name="brand", value="A", enabled=True)
    # The same name at another target or scope is not a conflict (D7 resolves it).
    w.field("PRODUCT", w.pb, "Brand", "CASTROL")
    w.field("FACTORY", w.f1, "Brand", "Company A")
    # A disabled field frees its name; enabling it again conflicts while the new one is enabled.
    custom_fields.update_custom_field(database, field_id=brand.id, expected_version=1, name="Brand", value="MOTUL", enabled=False)
    w.field("PRODUCT", w.pa, "brand", "NEW")
    with pytest.raises(DuplicateFieldNameError):
        custom_fields.update_custom_field(database, field_id=brand.id, expected_version=2, name="Brand", value="MOTUL", enabled=True)
    # Nothing partial was written by the refused change.
    assert [v.version_number for v in custom_fields.list_versions(database, brand.id)] == [1, 2]
    assert [v.version_number for v in custom_fields.list_versions(database, other.id)] == [1]


def test_a_stale_or_repeated_edit_is_refused_and_an_identical_edit_writes_nothing(database: Database) -> None:
    w = World(database)
    brand = w.field("PRODUCT", w.pa, "Brand", "MOTUL")
    custom_fields.update_custom_field(database, field_id=brand.id, expected_version=1, name="Brand", value="CASTROL", enabled=True)

    with pytest.raises(StaleVersionError):
        custom_fields.update_custom_field(database, field_id=brand.id, expected_version=1, name="Brand", value="CASTROL", enabled=True)
    same, written = custom_fields.update_custom_field(database, field_id=brand.id, expected_version=2, name="Brand", value="CASTROL", enabled=True)

    assert (same.version_number, written) == (2, False)
    assert len(custom_fields.list_versions(database, brand.id)) == 2


@pytest.fixture
def turkish(database: Database) -> str:
    found = _all(database, "SELECT collname FROM pg_collation WHERE collname = ANY(:n)", n=list(TURKISH))
    if not found:
        pytest.fail("No Turkish ICU collation is installed; the L-08 property cannot be demonstrated.", pytrace=False)
    return '"' + str(found[0][0]) + '"'


def test_l08_fixed_field_identity_is_the_c_fold_even_for_turkish_collated_input(database: Database, turkish: str) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Index", "1")

    insert = (
        "INSERT INTO custom_fields (id, factory_id, scope, batch_id, target_id, name, name_key, value, enabled, version_number)"
        f" VALUES (:id, :f, 'BATCH', :b, :b, CAST(:n AS text) COLLATE {turkish}, lower((CAST(:n AS text) COLLATE {turkish}) COLLATE \"C\"), 'x', true, 1)"
    )
    for spelling in ("INDEX", "index"):
        with pytest.raises(IntegrityError), database.transaction() as session:
            session.execute(text(insert), {"id": uuid.uuid4(), "f": w.f1, "b": w.b1, "n": spelling})
    # A key that is not the "C" fold of the name is refused by the CHECK.
    with pytest.raises(IntegrityError), database.transaction() as session:
        session.execute(
            text(
                "INSERT INTO custom_fields (id, factory_id, scope, batch_id, target_id, name, name_key, value, enabled, version_number)"
                " VALUES (:id, :f, 'BATCH', :b, :b, 'Index', 'ındex', 'x', true, 1)"
            ),
            {"id": uuid.uuid4(), "f": w.f1, "b": w.b1},
        )
    assert _one(database, f"SELECT lower('I' COLLATE {turkish})") == "ı"


def test_l08_identity_columns_and_unique_index_are_under_the_c_collation(database: Database) -> None:
    c = _one(database, "SELECT oid FROM pg_collation WHERE collname = 'C' AND collnamespace = 'pg_catalog'::regnamespace")
    for table in ("custom_fields", "custom_field_versions"):
        columns = dict(_all(database, f"SELECT attname, attcollation FROM pg_attribute WHERE attrelid = '{table}'::regclass AND attname IN ('name', 'name_key')"))  # type: ignore[arg-type]
        assert columns == {"name": c, "name_key": c}
    assert _one(database, "SELECT array_to_string(indcollation::oid[], ',') FROM pg_index WHERE indexrelid = 'uq_custom_fields_enabled_name'::regclass") == f"{c},0,{c}"
    assert "WHERE enabled" in str(_one(database, "SELECT pg_get_indexdef('uq_custom_fields_enabled_name'::regclass)"))


@pytest.mark.parametrize(
    ("column", "value"),
    [("name", "Batch"), ("name", "1Brand"), ("value", ""), ("value", "a\u0007b"), ("value", "x" * 257), ("scope", "LINE")],
)
def test_the_schema_refuses_what_the_application_refuses(database: Database, column: str, value: str) -> None:
    w = World(database)
    row = {"id": uuid.uuid4(), "f": w.f1, "scope": "FACTORY", "name": "Brand", "value": "x"}
    row[column] = value
    with pytest.raises(IntegrityError), database.transaction() as session:
        session.execute(
            text(
                "INSERT INTO custom_fields (id, factory_id, scope, target_id, name, name_key, value, enabled, version_number)"
                " VALUES (:id, :f, :scope, :f, CAST(:name AS text), lower(CAST(:name AS text) COLLATE \"C\"), :value, true, 1)"
            ),
            row,
        )


def test_the_schema_refuses_a_target_of_another_factory_or_the_wrong_scope_shape(database: Database) -> None:
    w = World(database)
    statement = (
        "INSERT INTO custom_fields (id, factory_id, scope, product_id, batch_id, target_id, name, name_key, value, enabled, version_number)"
        " VALUES (:id, :f, :scope, :p, :b, :t, 'Brand', 'brand', 'x', true, 1)"
    )
    for row in (
        {"scope": "PRODUCT", "p": w.p2, "b": None, "t": w.p2},  # Product of F2 under F1: composite FK
        {"scope": "PRODUCT", "p": None, "b": w.b1, "t": w.b1},  # wrong shape
        {"scope": "BATCH", "p": None, "b": w.b1, "t": w.f1},  # target_id mismatch
    ):
        with pytest.raises(IntegrityError), database.transaction() as session:
            session.execute(text(statement), {"id": uuid.uuid4(), "f": w.f1, **row})


def test_configuration_survives_a_new_connection(database: Database) -> None:
    w = World(database)
    w.field("BATCH", w.b1, "Line", "A")

    restarted = Database(TEST_DATABASE_URL)
    try:
        listed = custom_fields.list_custom_fields(restarted, w.f1)
    finally:
        restarted.dispose()

    assert [(f.scope, f.name, f.value, f.version_number) for f in listed] == [("BATCH", "Line", "A", 1)]


# --- HTTP round trip ------------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    app = make_app(database_url=TEST_DATABASE_URL, internal_fake_scan_enabled=True)
    with loopback_client(app) as client:
        yield client


def test_http_create_change_list_versions_effective_and_scan(database: Database, api: TestClient) -> None:
    w = World(database)
    base = "/api/v1"

    created = api.post(f"{base}/factories/{w.f1}/custom-fields", json={"scope": "BATCH", "target_id": str(w.b1), "name": "Brand", "value": "Special"})
    duplicate = api.post(f"{base}/factories/{w.f1}/custom-fields", json={"scope": "BATCH", "target_id": str(w.b1), "name": "BRAND", "value": "SECRET"})
    mismatch = api.post(f"{base}/factories/{w.f1}/custom-fields", json={"scope": "PRODUCT", "target_id": str(w.p2), "name": "Brand", "value": "SECRET"})
    field = created.json()
    changed = api.post(f"{base}/custom-fields/{field['id']}/versions", json={"expected_version": 1, "name": "Brand", "value": "Changed", "enabled": True})
    stale = api.post(f"{base}/custom-fields/{field['id']}/versions", json={"expected_version": 1, "name": "Brand", "value": "SECRET", "enabled": True})
    same = api.post(f"{base}/custom-fields/{field['id']}/versions", json={"expected_version": 2, "name": "Brand", "value": "Changed", "enabled": True})
    missing = api.post(f"{base}/custom-fields/{uuid.uuid4()}/versions", json={"expected_version": 1, "name": "Brand", "value": "x", "enabled": True})
    listed = api.get(f"{base}/factories/{w.f1}/custom-fields", params={"scope": "BATCH", "target_id": str(w.b1)})
    versions = api.get(f"{base}/custom-fields/{field['id']}/versions")
    effective = api.get(f"{base}/products/{w.pa}/effective-fields", params={"batch_id": str(w.b1)})
    scan = api.post(f"{base}/internal/fake/scan-events", json={
        "source_event_id": str(uuid.uuid4()), "product_id": str(w.pa), "batch_id": str(w.b1), "barcode": "SYN-M2-HTTP",
        "camera_score": 90, "camera_count": 12, "captured_at": "2026-01-02T03:04:05.123456+00:00",
        "camera_fields": [{"position": 4, "name": "Brand", "value": "FromCamera"}],
    })

    assert (created.status_code, duplicate.status_code, mismatch.status_code) == (201, 409, 409)
    assert (duplicate.json()["error_code"], mismatch.json()["error_code"]) == ("duplicate_field_name", "target_factory_mismatch")
    assert (changed.status_code, stale.status_code, same.status_code, missing.status_code) == (201, 409, 200, 404)
    assert stale.json()["error_code"] == "stale_version"
    assert all("SECRET" not in r.text for r in (duplicate, mismatch, stale))
    assert [(f["name"], f["value"], f["version_number"]) for f in listed.json()] == [("Brand", "Changed", 2)]
    assert [v["value"] for v in versions.json()] == ["Special", "Changed"]
    assert effective.json()[0]["value"] == "Changed"
    body = scan.json()
    assert scan.status_code == 201
    assert body["camera_fields"] == [{"position": 4, "name": "Brand", "value": "FromCamera"}]
    assert [(f["name"], f["value"], f["scope"], f["version"]) for f in body["fixed_fields"]] == [("Brand", "Changed", "BATCH", 2)]
    assert body["uncatalogued_fixed_field_names"] == []
