"""SUPER clearing a Factory's production data, against the guarded test database."""
import uuid
from decimal import Decimal

import pytest
from sqlalchemy import func, select, text

from app.api import production_data as production_data_api
from app.application import accounts, batches, export_templates, history_setting, reject_dispatch, sap_export, scan_events
from app.application import product_configuration as configuration
from app.domain.scan_event import RejectState, ScanEvent, ScanResult
from app.infrastructure.models import AuditEvent, Batch, Product, SapExportedScan, SapExportFile, SapMapping
from tests.database_support import TEST_DATABASE_URL
from tests.test_accounts_integration import PASSWORD, _login_headers, _production_client
from tests.test_scan_events_integration import CAPTURED

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")

SCAN_TABLES = ("global_barcodes", "event_receipts", "scan_decisions", "reject_requests", "scan_history",
               "batch_field_catalog")


@pytest.fixture
def setup(clean_database):
    database = clean_database
    factory = configuration.create_factory(database, code="A", name="A")
    other = configuration.create_factory(database, code="B", name="B")
    accounts.management_super_set(database, "superuser", PASSWORD)
    _, supervisor = accounts.login(database, "superuser", PASSWORD)
    accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    history_setting.set_history_setting(database, enabled=True)
    return database, factory, other, supervisor, None


def _line(database, factory_id, code):
    product = configuration.create_product(database, factory_id=factory_id, code=code, name=code)
    configuration.create_barcode_profile_version(database, product_id=product.id, min_camera_score=Decimal("50"),
                                                 expected_camera_count=12, barcode_format={})
    batch = batches.create_batch(database, factory_id=factory_id, code="B-" + code)
    return product.id, batch.id


def _scan(database, product_id, batch_id, barcode, score="90"):
    return scan_events.process_scan_event(database, ScanEvent.create(
        source_event_id=uuid.uuid4(), product_id=product_id, batch_id=batch_id, barcode=barcode,
        camera_score=Decimal(score), camera_count=12, captured_at=CAPTURED))


def _finish_rejects(database, scans):
    for scan in scans:
        if scan.reject_request is not None:
            attempt = uuid.uuid4()
            reject_dispatch.start_dispatch(database, source_event_id=scan.source_event_id, attempt_id=attempt)
            reject_dispatch.record_dispatch_result(database, source_event_id=scan.source_event_id, attempt_id=attempt,
                                                   outcome=RejectState.DISPATCHED)


def _counts(database):
    with database.session() as session:
        return {table: session.scalar(text(f"SELECT count(*) FROM {table}")) for table in
                (*SCAN_TABLES, "batches", "products", "audit_events", "sap_mappings")}


def _factory_scans(database, factory_id):
    with database.session() as session:
        return session.scalar(text("SELECT count(*) FROM event_receipts e JOIN products p ON p.id = e.product_id"
                                   " WHERE p.factory_id = :f"), {"f": factory_id})


def _client(setup, make_app, backup):
    client, station = _production_client(setup, make_app)
    client.app.dependency_overrides[production_data_api.get_backup_function] = lambda: backup
    return client, station


def _clear(client, headers, factory, **body):
    return client.post(f"/api/v1/factories/{factory.id}/production-data/clear", headers=headers,
                       json={"confirm_factory_code": factory.code, **body})


def _populate(database, factory, other):
    a_product, a_batch = _line(database, factory.id, "PA")
    scans = [_scan(database, a_product, a_batch, "A-1"), _scan(database, a_product, a_batch, "A-1"),
             _scan(database, a_product, a_batch, "A-LOW", score="10")]
    b_product, b_batch = _line(database, other.id, "PB")
    _scan(database, b_product, b_batch, "B-1")
    with database.transaction() as session:
        session.add(SapMapping(factory_id=factory.id, sap_code="113301", dn_number="D", customer="C", source="IMPORT"))
    return scans, (a_product, a_batch)


def test_admin_and_wrong_confirmation_are_refused_without_deleting(setup, make_app):
    database, factory, other, *_ = setup
    scans, _ = _populate(database, factory, other)
    _finish_rejects(database, scans)
    before = _counts(database)
    client, station = _client(setup, make_app, lambda: "unused")
    with client:
        admin = _login_headers(client, station, "admin")
        assert _clear(client, admin, factory).status_code == 403
        supervisor = _login_headers(client, station, "superuser")
        refused = _clear(client, supervisor, factory, confirm_factory_code="a")
        assert refused.status_code == 422 and refused.json()["error_code"] == "confirmation_mismatch"
        assert client.post(f"/api/v1/factories/{factory.id}/production-data/clear", headers=station,
                           json={"confirm_factory_code": "A"}).status_code == 401
    after = _counts(database)
    # Nothing deleted; the logins themselves add audit events.
    assert {k: v for k, v in after.items() if k != "audit_events"} == {k: v for k, v in before.items() if k != "audit_events"}
    assert after["audit_events"] >= before["audit_events"]


def test_clearing_one_factory_leaves_the_other_and_the_audit_log(setup, make_app):
    database, factory, other, *_ = setup
    scans, _ = _populate(database, factory, other)
    _finish_rejects(database, scans)
    before = _counts(database)
    b_scans = _factory_scans(database, other.id)
    taken = []
    client, station = _client(setup, make_app, lambda: taken.append(1) or "20261110T080000000000Z-before-clear")
    with client:
        headers = _login_headers(client, station, "superuser")
        summary = client.get(f"/api/v1/factories/{factory.id}/production-data/summary", headers=headers).json()
        assert summary["scans"] == 3 and summary["pending_rejects"] == 0
        result = _clear(client, headers, factory)
    assert result.status_code == 200 and taken == [1]
    body = result.json()
    assert body["backup"] == "20261110T080000000000Z-before-clear"
    assert body["deleted"]["event_receipts"] == 3 and body["deleted"]["scan_history"] == 3
    assert "batches" not in body["deleted"] and "sap_mappings" not in body["deleted"]
    assert _factory_scans(database, factory.id) == 0
    assert _factory_scans(database, other.id) == b_scans == 1
    after = _counts(database)
    assert after["global_barcodes"] == 1  # B-1 only
    assert after["products"] == before["products"] and after["batches"] == before["batches"]
    assert after["sap_mappings"] == 1
    # Every earlier audit event is kept, plus the one for this clear (and the login).
    with database.session() as session:
        cleared = session.scalars(select(AuditEvent).where(AuditEvent.action == "production_data_cleared")).one()
        assert cleared.actor_username == "superuser" and cleared.factory_id == factory.id
        assert cleared.details["event_receipts"] == 3 and cleared.details["include_batches"] is False
        assert cleared.details["backup"] == "20261110T080000000000Z-before-clear"
    assert after["audit_events"] >= before["audit_events"] + 1


def test_a_cleared_barcode_is_not_duplicate_again(setup, make_app):
    database, factory, other, *_ = setup
    scans, (product_id, batch_id) = _populate(database, factory, other)
    _finish_rejects(database, scans)
    client, station = _client(setup, make_app, lambda: "backup")
    with client:
        assert _clear(client, _login_headers(client, station, "superuser"), factory).status_code == 200
    assert _scan(database, product_id, batch_id, "A-1").result == ScanResult.PASS


def test_pending_reject_refuses(setup, make_app):
    database, factory, other, *_ = setup
    _populate(database, factory, other)  # the duplicate and the low score leave PENDING Reject Requests
    before = _counts(database)
    taken = []
    client, station = _client(setup, make_app, lambda: taken.append(1) or "backup")
    with client:
        refused = _clear(client, _login_headers(client, station, "superuser"), factory)
    assert refused.status_code == 409 and refused.json()["error_code"] == "reject_in_progress"
    assert taken == []
    assert {k: v for k, v in _counts(database).items() if k != "audit_events"} == \
        {k: v for k, v in before.items() if k != "audit_events"}


def test_backup_failure_and_no_backup_refuse(setup, make_app):
    database, factory, other, *_ = setup
    scans, _ = _populate(database, factory, other)
    _finish_rejects(database, scans)

    def failing():
        raise RuntimeError("disk full")

    client, station = _client(setup, make_app, None)
    for backup, code in ((failing, "backup_failed"), (None, "backup_unavailable")):
        client.app.dependency_overrides[production_data_api.get_backup_function] = lambda backup=backup: backup
        with client:
            refused = _clear(client, _login_headers(client, station, "superuser"), factory)
        assert refused.status_code == 503 and refused.json()["error_code"] == code
        assert _factory_scans(database, factory.id) == 3


def test_include_batches_and_mappings(setup, make_app):
    database, factory, other, *_ = setup
    scans, (product_id, _) = _populate(database, factory, other)
    _finish_rejects(database, scans)
    client, station = _client(setup, make_app, lambda: "backup")
    with client:
        result = _clear(client, _login_headers(client, station, "superuser"), factory,
                        include_batches=True, include_sap_mappings=True)
    assert result.status_code == 200
    assert result.json()["deleted"]["batches"] == 1 and result.json()["deleted"]["sap_mappings"] == 1
    with database.session() as session:
        assert session.scalar(select(func.count()).select_from(Batch).where(Batch.factory_id == factory.id)) == 0
        assert session.scalar(select(func.count()).select_from(Batch).where(Batch.factory_id == other.id)) == 1
        assert session.get(Product, product_id) is not None


def test_clear_removes_export_references_and_keeps_other_factory_exports(setup, make_app, tmp_path):
    database, factory, other, *_ = setup
    scans, _ = _populate(database, factory, other)
    _finish_rejects(database, scans)
    for plant in (factory, other):
        outgoing = tmp_path / plant.code
        outgoing.mkdir()
        export_templates.save(database, factory_id=plant.id, name="CSV", utc_offset_minutes=0,
                              file_format="csv", columns=[{"source": "barcode", "header": "Barcode"}])
        sap_export.configure(database, plant.code, str(outgoing), str(tmp_path / (plant.code + "-staging")), "CSV")
    with database.session() as session:
        batch_ids = {row.factory_id: row.id for row in session.scalars(select(Batch))}
    for plant in (factory, other):
        sap_export.request_batch(database, plant.id, batch_ids[plant.id])
    sap_export.run_once(database)
    for plant in (factory, other):
        sap_export.request_batch(database, plant.id, batch_ids[plant.id])

    client, station = _client(setup, make_app, lambda: "backup")
    with client:
        result = _clear(client, _login_headers(client, station, "superuser"), factory, include_batches=True)
    assert result.status_code == 200
    assert result.json()["deleted"]["sap_exported_scans"] == 3
    assert result.json()["deleted"]["sap_export_requests"] == 1
    assert _factory_scans(database, other.id) == 1
    with database.session() as session:
        assert session.scalar(select(func.count()).select_from(SapExportedScan)) == 1
        assert session.scalars(select(SapExportFile.factory_id)).all() == [other.id]
    assert sap_export.status(database, factory.id)["configured"] is True
    assert sap_export.status(database, other.id)["pending_batches"] == 1
    assert len(list((tmp_path / "A").iterdir())) == 1  # delivered files stay on disk
