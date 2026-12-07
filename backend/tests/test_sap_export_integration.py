"""Automatic export into the outgoing folder, the carton Batch and the scan-time SAP snapshot."""
import csv
import uuid
from datetime import UTC, datetime, timedelta
from decimal import Decimal

import pytest
from openpyxl import load_workbook
from sqlalchemy import func, select, text

from app.application import batches, custom_fields, export_templates, history, history_export, history_setting, sap_export, scan_events
from app.application import product_configuration as configuration
from app.domain.scan_event import ScanEvent
from app.infrastructure.models import AuditEvent, Factory, SapExportedScan, SapExportFile, SapExportSettings, SapMapping, ScanHistory
from tests.database_support import TEST_DATABASE_URL
from tests.test_scan_events_integration import CAPTURED

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")

T0 = datetime(2026, 11, 10, 8, 0, tzinfo=UTC)
COLUMNS = [{"source": "barcode", "header": "SIRIM"}, {"source": "sap_code", "header": "SAP"},
           {"source": "batch", "header": "Batch"}, {"source": "dn_number", "header": "DN"},
           {"source": "customer", "header": "Customer"}, {"source": "carton_extra", "header": "Carton extra"}]


@pytest.fixture
def line(clean_database, tmp_path):
    database = clean_database
    history_setting.set_history_setting(database, enabled=True)
    factory = configuration.create_factory(database, code="F01", name="Plant")
    product = configuration.create_product(database, factory_id=factory.id, code="113322", name="Motul 8100")
    configuration.create_barcode_profile_version(database, product_id=product.id, min_camera_score=Decimal("50"),
                                                 expected_camera_count=12, barcode_format={})
    with database.transaction() as session:
        session.add(SapMapping(factory_id=factory.id, sap_code="113322", dn_number="S26082000008",
                               customer="HIGH N LUBRICANT SDN BHD", source="IMPORT"))
    export_templates.save(database, factory_id=factory.id, name="Leschaco", utc_offset_minutes=480,
                          file_format="csv", columns=COLUMNS)
    outgoing = tmp_path / "outgoing"
    outgoing.mkdir()
    return database, factory, product, outgoing, tmp_path / "staging"


def _scan(database, product_id, batch_id, barcode, carton_extra="6892629"):
    return scan_events.process_scan_event(database, ScanEvent.create(
        source_event_id=uuid.uuid4(), product_id=product_id, batch_id=batch_id, barcode=barcode,
        camera_score=Decimal("90"), camera_count=12, captured_at=CAPTURED), carton_extra=carton_extra)


def _read(path):
    with open(path, encoding="utf-8-sig", newline="") as handle:
        return list(csv.reader(handle))


def test_carton_batch_snapshot_and_export_on_unlock(line):
    database, factory, product, outgoing, staging = line
    batch, created = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    assert created and batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")[1] is False
    other = configuration.create_product(database, factory_id=factory.id, code="112811", name="Other")
    with pytest.raises(batches.BatchProductMismatchError):
        batches.batch_for_carton(database, product_id=other.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")

    _scan(database, product.id, batch.id, "THA0000001")
    _scan(database, product.id, batch.id, "THA0000002")
    with database.session() as session:
        row = session.scalars(select(ScanHistory)).first()
        assert (row.sap_code, row.dn_number, row.customer, row.carton_extra) == (
            "113322", "S26082000008", "HIGH N LUBRICANT SDN BHD", "6892629")

    sap_export.run_once(database, T0)
    assert list(outgoing.iterdir()) == []  # nothing queued yet
    assert sap_export.request_batch(database, factory.id, batch.id) is True
    sap_export.run_once(database, T0)
    files = list(outgoing.iterdir())
    assert [f.name for f in files] == ["SmartTrack_F01_1113906_20261110-160000.csv"]
    assert _read(files[0]) == [["SIRIM", "SAP", "Batch", "DN", "Customer", "Carton extra"],
                               ["THA0000001", "113322", "1113906", "S26082000008", "HIGH N LUBRICANT SDN BHD", "6892629"],
                               ["THA0000002", "113322", "1113906", "S26082000008", "HIGH N LUBRICANT SDN BHD", "6892629"]]
    assert list(staging.iterdir()) == []

    # Unlocked again with one new scan: only that one is exported, under a new name.
    _scan(database, product.id, batch.id, "THA0000003")
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0 + timedelta(minutes=5))
    newest = sorted(outgoing.iterdir())[-1]
    assert [row[0] for row in _read(newest)[1:]] == ["THA0000003"]
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0 + timedelta(minutes=6))
    assert len(list(outgoing.iterdir())) == 2
    with database.session() as session:
        assert session.scalar(select(func.count()).select_from(SapExportedScan)) == 3
        assert session.get(SapExportSettings, factory.id).last_error is None


def test_interval_mode_one_file_per_batch(line):
    database, factory, product, outgoing, staging = line
    first, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1000001")
    second, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1000002")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco", every_minutes=30)
    _scan(database, product.id, first.id, "A1")
    _scan(database, product.id, second.id, "B1")
    sap_export.run_once(database, T0)
    assert sorted(f.name.split("_")[2] for f in outgoing.iterdir()) == ["1000001", "1000002"]
    _scan(database, product.id, first.id, "A2")
    sap_export.run_once(database, T0 + timedelta(minutes=10))  # not due yet
    assert len(list(outgoing.iterdir())) == 2
    sap_export.run_once(database, T0 + timedelta(minutes=31))
    assert len(list(outgoing.iterdir())) == 3


def test_a_missing_staged_file_is_treated_as_delivered_without_reexport(line, monkeypatch, caplog):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    _scan(database, product.id, batch.id, "THA1")
    sap_export.request_batch(database, factory.id, batch.id)

    def crash(*args, **kwargs):
        raise OSError("crashed before the move")

    monkeypatch.setattr(sap_export, "_deliver", crash)
    sap_export.run_once(database, T0)
    with database.session() as session:
        assert session.scalars(select(SapExportFile.state)).all() == ["STAGED"]
        assert session.get(SapExportSettings, factory.id).last_error == "write_failed"
        original_file_id = session.scalar(select(SapExportFile.id))
    monkeypatch.undo()
    for staged in staging.iterdir():
        staged.unlink()  # the staged file is lost
    sap_export.run_once(database, T0 + timedelta(minutes=1))
    sap_export.run_once(database, T0 + timedelta(minutes=2))
    assert list(outgoing.iterdir()) == [] and list(staging.iterdir()) == []
    with database.session() as session:
        assert session.scalars(select(SapExportFile.state)).all() == ["DELIVERED"]
        assert session.scalar(select(SapExportFile.id)) == original_file_id
        assert session.scalars(select(SapExportedScan.file_id)).all() == [original_file_id]
        actions = session.scalars(select(AuditEvent.action).where(AuditEvent.action.like("sap_export_%"))).all()
        assert sorted(actions) == ["sap_export_failed", "sap_export_written"]
    recovered = [record for record in caplog.records if record.message ==
                 "Staged SAP export file is no longer in staging; treated as delivered"]
    assert len(recovered) == 1
    assert recovered[0].fields == {"file": "SmartTrack_F01_1113906_20261110-160000.csv"}


def test_file_collected_before_delivery_commit_is_not_exported_again(line, monkeypatch):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    _scan(database, product.id, batch.id, "COLLECTED-1")
    sap_export.request_batch(database, factory.id, batch.id)

    def move_then_crash(database, settings, file_id, name):
        (staging / name).rename(outgoing / name)
        raise OSError("synthetic interruption before the delivery commit")

    with monkeypatch.context() as patch:
        patch.setattr(sap_export, "_deliver", move_then_crash)
        sap_export.run_once(database, T0)
    with database.session() as session:
        assert session.scalars(select(SapExportFile.state)).all() == ["STAGED"]
        original_file_id = session.scalar(select(SapExportFile.id))
    files = list(outgoing.iterdir())
    assert len(files) == 1 and [row[0] for row in _read(files[0])[1:]] == ["COLLECTED-1"]
    files[0].unlink()  # Seeburger collected the delivered file before the backend could commit.

    sap_export.run_once(database, T0 + timedelta(minutes=1))
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0 + timedelta(minutes=2))
    assert list(outgoing.iterdir()) == [] and list(staging.iterdir()) == []
    with database.session() as session:
        record = session.get(SapExportFile, original_file_id)
        assert record.state == "DELIVERED" and record.delivered_at is not None
        assert session.scalars(select(SapExportedScan.file_id)).all() == [original_file_id]
        assert session.scalar(select(func.count()).select_from(SapExportFile)) == 1
    assert sap_export.status(database, factory.id)["pending_batches"] == 0


def test_missing_outgoing_folder_does_not_affect_scanning(line):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    outgoing.rmdir()
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0)
    assert _scan(database, product.id, batch.id, "THA9").history_recorded
    with database.session() as session:
        assert session.get(SapExportSettings, factory.id).last_error == "folder_unavailable"
    assert sap_export.status(database, factory.id)["pending_batches"] == 1


@pytest.mark.parametrize("moved", [False, True])
def test_staged_delivery_recovers_before_or_after_move_and_updates_status(line, monkeypatch, moved):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    _scan(database, product.id, batch.id, "RECOVER-1")
    sap_export.request_batch(database, factory.id, batch.id)

    def crash(database, settings, file_id, name):
        if moved:
            (staging / name).rename(outgoing / name)
        raise OSError("synthetic interruption")

    with monkeypatch.context() as patch:
        patch.setattr(sap_export, "_deliver", crash)
        sap_export.run_once(database, T0)
    sap_export.run_once(database, T0 + timedelta(minutes=1))
    sap_export.run_once(database, T0 + timedelta(minutes=2))

    files = list(outgoing.iterdir())
    assert len(files) == 1 and [row[0] for row in _read(files[0])[1:]] == ["RECOVER-1"]
    state = sap_export.status(database, factory.id)
    assert state["last_file"] == files[0].name and state["last_success_at"] == T0 + timedelta(minutes=1)
    assert state["last_error"] is None and state["pending_batches"] == 0
    with database.session() as session:
        assert session.scalars(select(SapExportFile.state)).all() == ["DELIVERED"]
        assert session.scalar(select(func.count()).select_from(SapExportedScan)) == 1


def test_oversized_batch_is_not_silently_truncated_or_dequeued(line, monkeypatch):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    _scan(database, product.id, batch.id, "LIMIT-1")
    _scan(database, product.id, batch.id, "LIMIT-2")
    sap_export.request_batch(database, factory.id, batch.id)
    monkeypatch.setattr(sap_export, "EXPORT_ROW_LIMIT", 1)
    sap_export.run_once(database, T0)
    assert list(outgoing.iterdir()) == [] and list(staging.iterdir()) == []
    state = sap_export.status(database, factory.id)
    assert state["last_error"] == "export_too_large" and state["pending_batches"] == 1
    with database.session() as session:
        assert session.scalar(select(func.count()).select_from(SapExportedScan)) == 0
    monkeypatch.setattr(sap_export, "EXPORT_ROW_LIMIT", 2)
    sap_export.run_once(database, T0 + timedelta(minutes=1))
    assert [row[0] for row in _read(next(outgoing.iterdir()))[1:]] == ["LIMIT-1", "LIMIT-2"]


def test_file_name_conflicts_preserve_existing_outgoing_and_staging_files(line):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    existing = outgoing / "SmartTrack_F01_1113906_20261110-160000.csv"
    existing.write_text("existing outgoing", encoding="utf-8")
    pending = staging / "SmartTrack_F01_1113906_20261110-160000-1.csv"
    pending.write_text("existing staging", encoding="utf-8")
    _scan(database, product.id, batch.id, "COLLISION-1")
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0)
    assert existing.read_text(encoding="utf-8") == "existing outgoing"
    assert pending.read_text(encoding="utf-8") == "existing staging"
    exported = outgoing / "SmartTrack_F01_1113906_20261110-160000-2.csv"
    assert [row[0] for row in _read(exported)[1:]] == ["COLLISION-1"]


def test_the_fake_scan_endpoint_records_the_carton_digits(line, make_app):
    """Fake acceptance runs through the internal endpoint: it takes the carton digits like the station API."""
    from tests.conftest import loopback_client

    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    client = loopback_client(make_app(internal_fake_scan_enabled=True, database_url=TEST_DATABASE_URL))
    body = {"source_event_id": str(uuid.uuid4()), "product_id": str(product.id), "batch_id": str(batch.id),
            "barcode": "THA0000777", "camera_score": "90", "camera_count": 12,
            "captured_at": CAPTURED.isoformat(), "carton_extra": "6892629"}
    with client:
        assert client.post("/api/v1/internal/fake/scan-events", json=body).status_code == 201
        refused = client.post("/api/v1/internal/fake/scan-events",
                              json={**body, "source_event_id": str(uuid.uuid4()), "carton_extra": "68926"})
        assert refused.status_code == 422
    with database.session() as session:
        row = session.scalars(select(ScanHistory).where(ScanHistory.barcode == "THA0000777")).one()
        assert (row.sap_code, row.dn_number, row.carton_extra) == ("113322", "S26082000008", "6892629")


@pytest.mark.parametrize("offset", [480, 0, -330, 840])
def test_history_format_matches_manual_export_with_local_times_and_sap_snapshot(line, offset):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    # History format is usable without any export template.
    template = export_templates.list_templates(database, factory.id)[0]
    export_templates.delete(database, template.id, template.version_number)
    settings = sap_export.configure(database, "F01", str(outgoing), str(staging), utc_offset_minutes=offset)
    assert settings.columns_from == "history" and settings.template_id is None
    assert settings.utc_offset_minutes == offset
    moment = T0.replace(microsecond=123456)
    event_id = uuid.uuid4()
    scan_events.process_scan_event(database, ScanEvent.create(
        source_event_id=event_id, product_id=product.id, batch_id=batch.id, barcode="00114503",
        camera_score=Decimal("90.50"), camera_count=12, captured_at=moment), carton_extra="6892629")
    with database.transaction() as session:
        session.execute(text("UPDATE event_receipts SET created_at = :t WHERE source_event_id = :e"),
                        {"t": moment, "e": event_id})
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0)
    local = T0 + timedelta(minutes=offset)
    path = outgoing / f"SmartTrack_F01_1113906_{local:%Y%m%d-%H%M%S}.csv"
    exported = _read(path)
    manual = history_export.export_history(database, history.HistoryFilters(factory_id=factory.id, batch_id=batch.id))
    try:
        workbook = load_workbook(manual.file, read_only=True)
        try:
            manual_headers, manual_row = list(workbook["History"].values)
        finally:
            workbook.close()
    finally:
        manual.file.close()
    sap_index = len(history_export.CORE_HEADERS)
    expected_headers = list(manual_headers)
    zone = "UTC" if offset == 0 else sap_export.zone_text(offset)
    expected_headers[:2] = [f"Recorded ({zone})", f"Captured ({zone})"]
    expected_headers[sap_index:sap_index] = ["SAP", "DN", "Customer", "Carton extra"]
    expected_row = ["" if value is None else str(value) for value in manual_row]
    expected_row[:2] = [(moment + timedelta(minutes=offset)).strftime(history_export.TIME_FORMAT)[:-3]] * 2
    expected_row[sap_index:sap_index] = ["113322", "S26082000008", "HIGH N LUBRICANT SDN BHD", "6892629"]
    assert exported == [expected_headers, expected_row]
    # The manual Excel export is in Singapore time (UTC+08:00): 08:00 UTC shows as 16:00.
    assert manual_headers[:2] == ("Recorded (UTC+08:00)", "Captured (UTC+08:00)")
    assert manual_row[:2] == ("2026-11-10 16:00:00.123",) * 2
    assert path.read_bytes().startswith(b"\xef\xbb\xbf")
    assert b"\r\n" in path.read_bytes()
    state = sap_export.status(database, factory.id)
    assert state["columns_from"] == "history" and state["utc_offset_minutes"] == offset
    assert state["template"] is None and state["last_error"] is None
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0 + timedelta(minutes=1))
    assert list(outgoing.iterdir()) == [path]


def test_history_format_uses_pinned_camera_and_fixed_columns_and_optional_operator(line):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    field = custom_fields.create_custom_field(database, factory_id=factory.id, scope="BATCH", target_id=batch.id,
                                             name="Line", value="=1+1")
    with database.transaction() as session:
        session.get(Factory, factory.id).record_operator = True
    for index, camera in enumerate((
        [{"position": 20, "name": "Brand", "value": "00123"}],
        [{"position": 30, "name": "SAP", "value": "FromCamera"}],
    )):
        scan_events.process_scan_event(database, ScanEvent.create(
            source_event_id=uuid.uuid4(), product_id=product.id, batch_id=batch.id, barcode=f"FIELDS-{index}",
            camera_score=Decimal("90"), camera_count=12, captured_at=T0, camera_fields=camera), carton_extra="6892629")
    custom_fields.update_custom_field(database, field_id=field.id, expected_version=1, name="Line", value="Changed", enabled=True)
    sap_export.configure(database, "F01", str(outgoing), str(staging), utc_offset_minutes=0)
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0)
    exported = _read(next(outgoing.iterdir()))
    manual = history_export.export_history(database, history.HistoryFilters(factory_id=factory.id, batch_id=batch.id))
    try:
        workbook = load_workbook(manual.file, read_only=True)
        try:
            manual_rows = list(workbook["History"].values)
        finally:
            workbook.close()
    finally:
        manual.file.close()
    sap_index = len(history_export.CORE_HEADERS) + 1
    expected_headers = list(manual_rows[0])
    expected_headers[sap_index:sap_index] = ["SAP", "DN", "Customer", "Carton extra"]
    assert exported[0] == expected_headers
    assert expected_headers[sap_index - 1] == "Operator"
    assert expected_headers[sap_index + 4:] == ["CAMERA: Brand", "CAMERA: SAP", "FIXED: Line",
                                               "Other fields (CAMERA / FIXED)", "Event ID"]
    by_event = {row[-1]: row for row in manual_rows[1:]}
    for row in exported[1:]:
        expected = ["" if value is None else sap_export.csv_text(value) for value in by_event[row[-1]]]
        assert row[:sap_index] + row[sap_index + 4:] == expected
        assert row[expected_headers.index("FIXED: Line")] == "'=1+1"


def test_reconfigure_template_to_history_and_back_uses_each_formats_offset(line):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    for minute, template in enumerate(("Leschaco", None, "Leschaco")):
        # The History offset never overrides a selected template's UTC+8 setting.
        sap_export.configure(database, "F01", str(outgoing), str(staging), template, utc_offset_minutes=0)
        _scan(database, product.id, batch.id, f"MODE-{minute}")
        sap_export.request_batch(database, factory.id, batch.id)
        now = T0 + timedelta(minutes=minute)
        sap_export.run_once(database, now)
        local = now + timedelta(minutes=480 if template else 0)
        path = outgoing / f"SmartTrack_F01_1113906_{local:%Y%m%d-%H%M%S}.csv"
        rows = _read(path)
        if template:
            assert rows[0] == [column["header"] for column in COLUMNS]
            assert rows[1][0] == f"MODE-{minute}"
        else:
            assert rows[0][:2] == ["Recorded (UTC)", "Captured (UTC)"]
            assert rows[1][rows[0].index("Barcode")] == "MODE-1"
        state = sap_export.management_status(database)[0]
        assert state["columns_from"] == ("template" if template else "history")
        assert state["utc_offset_minutes"] == (480 if template else 0)
    assert len(list(outgoing.iterdir())) == 3


@pytest.mark.parametrize("removed", [True, False])
def test_missing_or_non_csv_template_never_falls_back_to_history(line, removed):
    database, factory, product, outgoing, staging = line
    batch, _ = batches.batch_for_carton(database, product_id=product.id, batch_code="1113906")
    sap_export.configure(database, "F01", str(outgoing), str(staging), "Leschaco")
    template = export_templates.list_templates(database, factory.id)[0]
    if removed:
        export_templates.delete(database, template.id, template.version_number)
    else:
        export_templates.save(database, template_id=template.id, expected_version=template.version_number,
                              name=template.name, utc_offset_minutes=480, file_format="xlsx", columns=COLUMNS)
    _scan(database, product.id, batch.id, "NO-FALLBACK")
    sap_export.request_batch(database, factory.id, batch.id)
    sap_export.run_once(database, T0)
    state = sap_export.status(database, factory.id)
    assert state["last_error"] == ("template_missing" if removed else "template_not_csv")
    assert state["columns_from"] == "template" and state["pending_batches"] == 1
    assert list(outgoing.iterdir()) == [] and list(staging.iterdir()) == []
    with database.session() as session:
        assert session.scalar(select(func.count()).select_from(SapExportedScan)) == 0


@pytest.mark.parametrize("offset", [-721, 841, 1, True])
def test_history_format_rejects_invalid_offset(line, offset):
    database, factory, product, outgoing, staging = line
    with pytest.raises(sap_export.SapExportError, match="--utc-offset-minutes"):
        sap_export.configure(database, "F01", str(outgoing), str(staging), utc_offset_minutes=offset)
    assert sap_export.status(database, factory.id)["configured"] is False


@pytest.mark.parametrize("options,columns_from,offset,description", [
    ([], "history", 480, "columns history UTC+08:00"),
    (["--utc-offset-minutes", "0"], "history", 0, "columns history UTC+00:00"),
    (["--template", "Leschaco", "--utc-offset-minutes", "0"], "template", 480, "template Leschaco"),
])
def test_management_command_accepts_optional_template_and_reports_format(line, monkeypatch, capsys,
                                                                        options, columns_from, offset, description):
    from types import SimpleNamespace
    from app.ops import cli

    database, factory, product, outgoing, staging = line
    monkeypatch.setattr(cli, "_with_database", lambda args, action: action(SimpleNamespace(root=outgoing.parent), database))
    assert cli.main(["sap-export", "--factory-code", "F01", "--folder", str(outgoing), *options]) == 0
    assert cli.main(["sap-export-status"]) == 0
    assert description in capsys.readouterr().out
    state = sap_export.status(database, factory.id)
    assert state["columns_from"] == columns_from and state["utc_offset_minutes"] == offset


def test_history_interval_without_batch_keeps_fields_in_aggregate(line):
    database, factory, product, outgoing, staging = line
    scan_events.process_scan_event(database, ScanEvent.create(
        source_event_id=uuid.uuid4(), product_id=product.id, batch_id=None, barcode="NO-BATCH",
        camera_score=Decimal("90"), camera_count=12, captured_at=T0,
        camera_fields=[{"position": 20, "name": "Brand", "value": "Synthetic"}]))
    sap_export.configure(database, "F01", str(outgoing), str(staging), every_minutes=1)
    sap_export.run_once(database, T0)
    path = outgoing / "SmartTrack_F01_NOBATCH_20261110-160000.csv"
    headers, row = _read(path)
    assert headers[-2:] == ["Fields (CAMERA / FIXED)", "Event ID"]
    assert row[headers.index("Batch")] == ""
    assert row[-2] == "CAMERA: Brand=Synthetic"
