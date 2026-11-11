"""The picklist folder import and the mapping routes, against the guarded test database."""
from datetime import UTC, datetime, timedelta

import pytest
from sqlalchemy import select

from app.application import product_configuration, sap_import
from app.infrastructure.models import AuditEvent, SapImportSettings, SapMapping
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")

HEADER = "SAP,DN NUMBER,CUSTOMER\n"
T0 = datetime(2026, 11, 10, 8, 0, tzinfo=UTC)


@pytest.fixture
def folders(tmp_path):
    paths = {name: tmp_path / name for name in ("incoming", "processed", "failed")}
    for path in paths.values():
        path.mkdir()
    return paths


@pytest.fixture
def configured(clean_database, folders):
    factory = product_configuration.create_factory(clean_database, code="F01", name="Plant")
    other = product_configuration.create_factory(clean_database, code="F02", name="Other")
    sap_import.configure(clean_database, "F01", str(folders["incoming"]))
    return clean_database, factory, other


def _rounds(database, state, count, start=T0):
    for index in range(count):
        sap_import.scan_once(database, state, start + timedelta(minutes=index))


def _mappings(database, factory_id):
    with database.session() as session:
        return {row.sap_code: (row.dn_number, row.customer, row.source_file)
                for row in session.scalars(select(SapMapping).where(SapMapping.factory_id == factory_id))}


def _audit(database, action):
    with database.session() as session:
        return [event.details for event in session.scalars(select(AuditEvent).where(AuditEvent.action == action))]


def test_a_file_is_read_only_when_unchanged_over_two_rounds_then_moved(configured, folders):
    database, factory, _ = configured
    (folders["incoming"] / "Picklist_259269112.csv").write_text(HEADER + "113301,S26082000008,HIGH N LUBRICANT\n",
                                                               encoding="utf-8")
    (folders["incoming"] / "notes.txt").write_text("not a picklist", encoding="utf-8")
    state = sap_import.ImportState()
    _rounds(database, state, 1)
    assert _mappings(database, factory.id) == {}
    assert (folders["incoming"] / "Picklist_259269112.csv").exists()

    _rounds(database, state, 1, T0 + timedelta(minutes=1))
    assert _mappings(database, factory.id) == {"113301": ("S26082000008", "HIGH N LUBRICANT", "Picklist_259269112.csv")}
    assert [p.name for p in folders["processed"].iterdir()] == ["Picklist_259269112.csv"]
    assert [p.name for p in folders["incoming"].iterdir()] == ["notes.txt"]
    signature = sap_import._signature(str(folders["processed"] / "Picklist_259269112.csv"))
    assert _audit(database, "sap_mappings_imported") == [{"file": "Picklist_259269112.csv", "rows": 1,
                                                       "file_size": signature[0], "file_mtime_ns": signature[1]}]
    with database.session() as session:
        settings = session.get(SapImportSettings, factory.id)
        assert settings.last_success_at is not None and settings.last_error is None
        assert settings.last_file == "Picklist_259269112.csv"


def test_a_later_file_overwrites_the_same_sap_code_and_names_are_not_overwritten(configured, folders):
    database, factory, _ = configured
    state = sap_import.ImportState()
    for index, dn in enumerate(("D-OLD", "D-NEW")):
        (folders["incoming"] / "Picklist_1.csv").write_text(HEADER + f"113301,{dn},C\n113302,X,Y\n", encoding="utf-8")
        _rounds(database, state, 2, T0 + timedelta(hours=index))
    assert _mappings(database, factory.id)["113301"][0] == "D-NEW"
    assert sorted(p.name for p in folders["processed"].iterdir()) == ["Picklist_1-20261110T090100Z.csv", "Picklist_1.csv"]


def test_a_bad_file_goes_to_failed_with_a_note_and_changes_nothing(configured, folders):
    database, factory, _ = configured
    state = sap_import.ImportState()
    (folders["incoming"] / "good.csv").write_text(HEADER + "113301,D1,C1\n", encoding="utf-8")
    _rounds(database, state, 2)
    (folders["incoming"] / "bad.CSV").write_text(HEADER + "113301,D9,C1\n113301,D8,C1\n", encoding="utf-8")
    _rounds(database, state, 2, T0 + timedelta(hours=1))
    assert _mappings(database, factory.id)["113301"][0] == "D1"
    assert sorted(p.name for p in folders["failed"].iterdir()) == ["bad.CSV", "bad.CSV.error.txt"]
    note = (folders["failed"] / "bad.CSV.error.txt").read_text(encoding="utf-8")
    assert note == "error: conflicting_sap_code\nline: 3\n" and "D9" not in note
    signature = sap_import._signature(str(folders["failed"] / "bad.CSV"))
    assert _audit(database, "sap_mappings_rejected") == [{"file": "bad.CSV", "error": "conflicting_sap_code", "line": 3,
                                                       "file_size": signature[0], "file_mtime_ns": signature[1]}]
    with database.session() as session:
        assert session.get(SapImportSettings, factory.id).last_error == "rejected:conflicting_sap_code"


def test_a_missing_folder_only_records_the_error(configured, folders):
    database, factory, _ = configured
    folders["incoming"].rmdir()
    sap_import.scan_once(database, sap_import.ImportState(), T0)
    with database.session() as session:
        settings = session.get(SapImportSettings, factory.id)
        assert settings.last_error == "incoming_unavailable" and settings.last_poll_at == T0
    folders["incoming"].mkdir()
    sap_import.scan_once(database, sap_import.ImportState(), T0 + timedelta(minutes=1))
    with database.session() as session:
        assert session.get(SapImportSettings, factory.id).last_error is None


def test_a_failed_move_is_retried_without_importing_again(configured, folders, monkeypatch):
    database, factory, _ = configured
    state = sap_import.ImportState()
    (folders["incoming"] / "held.csv").write_text(HEADER + "113301,D1,C1\n", encoding="utf-8")
    real_move = sap_import._move

    def locked(*args, **kwargs):
        raise PermissionError("held open by another program")

    monkeypatch.setattr(sap_import, "_move", locked)
    _rounds(database, state, 3)
    assert (folders["incoming"] / "held.csv").exists()
    with database.session() as session:
        assert session.get(SapImportSettings, factory.id).last_error == "move_failed"
    monkeypatch.setattr(sap_import, "_move", real_move)
    _rounds(database, state, 1, T0 + timedelta(minutes=5))
    assert [p.name for p in folders["processed"].iterdir()] == ["held.csv"]
    assert len(_audit(database, "sap_mappings_imported")) == 1


def test_query_route_and_factory_isolation(configured, make_app):
    database, factory, other = configured
    with database.transaction() as session:
        for code, dn, customer in (("113301", "S-1", "High N Lubricant"), ("113322", "S-2", "Motul"),
                                   ("212345", "X-113", "Other")):
            session.add(SapMapping(factory_id=factory.id, sap_code=code, dn_number=dn, customer=customer,
                                   source="IMPORT", source_file="f.csv", updated_at=T0))
    client = loopback_client(make_app(database_url=TEST_DATABASE_URL))
    with client:
        def query(factory_id, **params):
            result = client.get(f"/api/v1/factories/{factory_id}/sap-mappings", params=params)
            assert result.status_code == 200
            return result.json()

        assert query(factory.id)["total"] == 3
        assert [item["sap_code"] for item in query(factory.id, q="1133")["items"]] == ["113301", "113322"]
        assert [item["sap_code"] for item in query(factory.id, q="lubri")["items"]] == ["113301"]
        assert [item["sap_code"] for item in query(factory.id, q="x-113")["items"]] == ["212345"]
        assert query(factory.id, q="%")["total"] == 0
        assert query(factory.id, limit=1, offset=1)["items"][0]["sap_code"] == "113322"
        assert query(other.id) == {"items": [], "total": 0}
        status = client.get(f"/api/v1/factories/{factory.id}/sap-import-status").json()
        assert status["enabled"] is True and status["mappings"] == 3
        assert not any("folder" in key for key in status)
        assert client.get(f"/api/v1/factories/{other.id}/sap-import-status").json()["configured"] is False


@pytest.mark.parametrize("valid", [True, False])
def test_failed_move_is_not_imported_or_audited_again_after_restart(configured, folders, monkeypatch, valid):
    database, factory, _ = configured
    content = HEADER + ("113301,D-OLD,C\n" if valid else "113301,D-OLD,C\n113301,D-CONFLICT,C\n")
    (folders["incoming"] / "held.csv").write_text(content, encoding="utf-8")
    real_move = sap_import._move

    def locked(*args, **kwargs):
        raise PermissionError("synthetic held file")

    monkeypatch.setattr(sap_import, "_move", locked)
    _rounds(database, sap_import.ImportState(), 2)
    sap_import.save_manual(database, factory.id, "113301", "D-NEW", "New customer")
    monkeypatch.setattr(sap_import, "_move", real_move)
    _rounds(database, sap_import.ImportState(), 2, T0 + timedelta(hours=1))

    action = "sap_mappings_imported" if valid else "sap_mappings_rejected"
    assert len(_audit(database, action)) == 1
    assert _mappings(database, factory.id)["113301"][:2] == ("D-NEW", "New customer")
    destination = folders["processed" if valid else "failed"]
    assert (destination / "held.csv").exists()
    assert not (folders["incoming"] / "held.csv").exists()


def test_import_logs_contain_no_csv_contents(configured, folders, caplog):
    database, _, _ = configured
    (folders["incoming"] / "picklist.csv").write_text(HEADER + "113301,PRIVATE-DN,PRIVATE-CUSTOMER\n", encoding="utf-8")
    with caplog.at_level("INFO", logger="smarttrack.sap_import"):
        _rounds(database, sap_import.ImportState(), 2)
    assert any(record.message == "SAP picklist imported" for record in caplog.records)
    assert "PRIVATE-DN" not in caplog.text and "PRIVATE-CUSTOMER" not in caplog.text
