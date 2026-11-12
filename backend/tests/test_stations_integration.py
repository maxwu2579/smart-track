"""Stations, station credentials and the station API against the real PostgreSQL test database (revision 0009).

Skipped unless STV2_TEST_DATABASE_URL is set; the guarded fixtures in tests/conftest.py
refuse anything but the dedicated local test database. A production application
(environment=production) is built over it: the configuration and History routes are
scoped to the calling station, the internal Fake routes are absent. Synthetic data only.
"""

import logging
import uuid
from datetime import UTC, datetime
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text

from app.application import accounts, batches, permissions, reject_dispatch, scan_events, stations
from app.domain.permissions import FEATURES
from app.application import product_configuration as configuration
from app.config import Settings
from app.domain.scan_event import RejectState, ScanEvent
from app.infrastructure.database import Database
from app.main import create_app
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

CAPTURED = "2026-01-02T03:04:05.123456+00:00"


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


def _app(*, synthetic: bool = True) -> FastAPI:
    return create_app(
        Settings(
            _env_file=None,
            environment="production",
            installation_id="stv2-synthetic-station-tests",
            database_url=TEST_DATABASE_URL,
            synthetic_scans_allowed=synthetic,
        )
    )


class Plant:
    """One Factory with a Product (minimum Score 50, Expected Count 12), a Batch and two stations."""

    def __init__(self, database: Database, code: str) -> None:
        self.factory_id = configuration.create_factory(database, code=f"F{code}", name=f"Synthetic factory {code}").id
        self.product_id = configuration.create_product(
            database, factory_id=self.factory_id, code=f"P{code}", name=f"Synthetic product {code}"
        ).id
        configuration.create_barcode_profile_version(
            database, product_id=self.product_id, min_camera_score=Decimal("50"),
            expected_camera_count=12, barcode_format={},
        )
        self.batch_id = batches.create_batch(database, factory_id=self.factory_id, code=f"B{code}").id
        _, self.one = stations.add_station(database, factory_code=f"F{code}", code="ST-1", name="Station one")
        _, self.two = stations.add_station(database, factory_code=f"F{code}", code="ST-2", name="Station two")


def _auth(credential: str) -> dict[str, str]:
    return {"Authorization": f"Bearer {credential}"}


def _business_auth(database: Database, plant: Plant, client: TestClient) -> dict[str, str]:
    """Give the station's Factory administrator a session for business routes."""
    username = f"admin_{plant.factory_id.hex}"
    password = "synthetic-admin-password"
    accounts.create_user(database, None, plant.factory_id, username, "Administrator", "FACTORY_ADMIN", password)
    permissions.replace(database, None, plant.factory_id, "FACTORY_ADMIN", list(FEATURES), 1)
    headers = _auth(plant.one)
    result = client.post("/api/v1/auth/login", headers=headers, json={"username": username, "password": password})
    assert result.status_code == 200
    headers["X-SmartTrack-Session"] = result.json()["session_token"]
    return headers


def _scan(plant: Plant, barcode: str, *, score: str = "90", count: int = 12, event: uuid.UUID | None = None,
          source: str = "FAKE") -> dict[str, object]:
    return {
        "source_event_id": str(event or uuid.uuid4()),
        "product_id": str(plant.product_id),
        "batch_id": str(plant.batch_id),
        "barcode": barcode,
        "camera_score": score,
        "camera_count": count,
        "captured_at": CAPTURED,
        "scan_source": source,
    }


# --- credentials --------------------------------------------------------------------


def test_only_the_digest_is_stored_and_a_rekey_or_revoke_ends_the_old_credential(database: Database) -> None:
    plant = Plant(database, "1")
    with database.session() as session:
        stored = session.execute(text("SELECT secret_sha256 FROM station_credentials")).scalars().all()
    assert len(stored) == 2
    assert plant.one not in stored and stations.digest(plant.one) in stored
    assert stations.authenticate(database, plant.one).factory_id == plant.factory_id

    renewed = stations.issue_credential(database, factory_code="F1", code="ST-1")
    assert stations.authenticate(database, plant.one) is None
    assert stations.authenticate(database, renewed) is not None

    assert stations.revoke(database, factory_code="F1", code="ST-1", disable=False) == 1
    assert stations.authenticate(database, renewed) is None

    stations.revoke(database, factory_code="F1", code="ST-2", disable=True)
    assert stations.authenticate(database, plant.two) is None
    with pytest.raises(stations.StationDisabledError):
        stations.issue_credential(database, factory_code="F1", code="ST-2")


def test_missing_malformed_unknown_and_revoked_credentials_are_one_401(database: Database) -> None:
    plant = Plant(database, "1")
    stations.revoke(database, factory_code="F1", code="ST-2", disable=False)
    with loopback_client(_app()) as client:
        for headers in (
            {},
            {"Authorization": "Basic abc"},
            {"Authorization": "Bearer short"},
            _auth("stv2s_" + "A" * 43),
            _auth(plant.two),
        ):
            response = client.get("/api/v1/history-setting", headers=headers)
            assert response.status_code == 401
            assert response.json()["error_code"] == "station_authentication_required"
            assert response.headers["WWW-Authenticate"] == "Bearer"
        assert client.get("/api/v1/history-setting", headers=_auth(plant.one)).status_code == 200


def test_the_credential_is_never_logged(database: Database, caplog: pytest.LogCaptureFixture) -> None:
    plant = Plant(database, "1")
    caplog.set_level(logging.DEBUG)
    with loopback_client(_app()) as client:
        client.post("/api/v1/scan-events", json=_scan(plant, "LOG-1"), headers=_auth(plant.one))
        client.get("/api/v1/history-setting", headers=_auth(plant.one[:-1] + "x"))
    secret = plant.one[len(stations.TOKEN_PREFIX):]
    assert all(secret not in record.getMessage() and secret not in str(record.__dict__) for record in caplog.records)


# --- events and replay --------------------------------------------------------------


def test_a_repeated_event_is_replayed_for_its_station_and_a_conflict_for_any_other(database: Database) -> None:
    plant = Plant(database, "1")
    body = _scan(plant, "DUP-ID-1")
    with loopback_client(_app()) as client:
        first = client.post("/api/v1/scan-events", json=body, headers=_auth(plant.one))
        again = client.post("/api/v1/scan-events", json=body, headers=_auth(plant.one))
        other = client.post("/api/v1/scan-events", json=body, headers=_auth(plant.two))
        read_other = client.get(f"/api/v1/scan-events/{body['source_event_id']}", headers=_auth(plant.two))
        read_own = client.get(f"/api/v1/scan-events/{body['source_event_id']}", headers=_auth(plant.one))
    assert first.status_code == 201 and first.json()["result"] == "PASS"
    assert again.status_code == 200 and again.json()["replayed"] is True
    assert other.status_code == 409
    assert "result" not in other.json()
    assert read_other.status_code == 404
    assert read_own.status_code == 200
    with database.session() as session:
        owners = session.execute(text("SELECT station_id FROM event_receipts")).scalars().all()
    assert owners == [stations.authenticate(database, plant.one).station_id]


def test_a_second_scan_of_the_same_barcode_is_red_duplicate(database: Database) -> None:
    plant = Plant(database, "1")
    with loopback_client(_app()) as client:
        first = client.post("/api/v1/scan-events", json=_scan(plant, "SAME-1"), headers=_auth(plant.one))
        second = client.post("/api/v1/scan-events", json=_scan(plant, "SAME-1"), headers=_auth(plant.two))
    assert first.json()["result"] == "PASS"
    assert second.status_code == 201
    assert second.json()["result"] == "RED" and second.json()["reasons"] == ["DUPLICATE"]


def test_an_event_recorded_without_a_station_is_never_handed_to_a_station(database: Database) -> None:
    plant = Plant(database, "1")
    legacy = ScanEvent.create(
        source_event_id=uuid.uuid4(), product_id=plant.product_id, batch_id=plant.batch_id, barcode="LEGACY-1",
        camera_score=Decimal("10"), camera_count=12, captured_at=datetime(2026, 1, 1, tzinfo=UTC),
    )
    scan_events.process_scan_event(database, legacy)
    event_id = legacy.observation.source_event_id
    with loopback_client(_app()) as client:
        start = client.post(f"/api/v1/reject-requests/{event_id}/dispatch-start",
                            json={"attempt_id": str(uuid.uuid4())}, headers=_auth(plant.one))
        read = client.get(f"/api/v1/scan-events/{event_id}", headers=_auth(plant.one))
        warnings = client.get("/api/v1/reject-requests/warnings", headers=_auth(plant.one)).json()
    assert start.status_code == 404 and read.status_code == 404
    assert warnings["total_count"] == 0
    assert reject_dispatch.get_reject_request(database, event_id).state == RejectState.PENDING


# --- Reject dispatch: station + event + attempt -------------------------------------


def test_dispatch_is_bound_to_the_station_the_event_and_the_attempt(database: Database) -> None:
    plant = Plant(database, "1")
    with loopback_client(_app()) as client:
        red = client.post("/api/v1/scan-events", json=_scan(plant, "RED-1", score="10"), headers=_auth(plant.one)).json()
        assert red["result"] == "RED" and red["reasons"] == ["LOW_SCORE"]
        event_id = red["source_event_id"]
        attempt, other_attempt = str(uuid.uuid4()), str(uuid.uuid4())
        start = f"/api/v1/reject-requests/{event_id}/dispatch-start"
        result = f"/api/v1/reject-requests/{event_id}/dispatch-result"

        # Another station can neither start nor see it.
        assert client.post(start, json={"attempt_id": attempt}, headers=_auth(plant.two)).status_code == 404
        assert client.get(f"/api/v1/reject-requests/{event_id}", headers=_auth(plant.two)).status_code == 404
        assert client.get("/api/v1/reject-requests/warnings", headers=_auth(plant.two)).json()["total_count"] == 0

        granted = client.post(start, json={"attempt_id": attempt}, headers=_auth(plant.one)).json()
        assert granted["authorised"] is True
        # The same attempt again (unknown outcome retry): still authorised. Another attempt: not.
        assert client.post(start, json={"attempt_id": attempt}, headers=_auth(plant.one)).json()["authorised"] is True
        assert client.post(start, json={"attempt_id": other_attempt}, headers=_auth(plant.one)).json()["authorised"] is False

        # Another station cannot report, even with the right attempt; a wrong attempt is a conflict.
        assert client.post(result, json={"attempt_id": attempt, "outcome": "DISPATCHED"},
                           headers=_auth(plant.two)).status_code == 404
        mismatch = client.post(result, json={"attempt_id": other_attempt, "outcome": "DISPATCHED"}, headers=_auth(plant.one))
        assert mismatch.status_code == 409 and mismatch.json()["error_code"] == "dispatch_attempt_mismatch"

        done = client.post(result, json={"attempt_id": attempt, "outcome": "DISPATCHED"}, headers=_auth(plant.one))
        retry = client.post(result, json={"attempt_id": attempt, "outcome": "DISPATCHED"}, headers=_auth(plant.one))
        changed = client.post(result, json={"attempt_id": attempt, "outcome": "DISPATCH_FAILED"}, headers=_auth(plant.one))
    assert done.status_code == 200 and done.json()["state"] == "DISPATCHED"
    assert retry.status_code == 200 and retry.json()["state"] == "DISPATCHED"
    assert changed.status_code == 409
    view = reject_dispatch.get_reject_request(database, uuid.UUID(event_id))
    assert view.state == RejectState.DISPATCHED and str(view.dispatch_attempt_id) == attempt


# --- Factory scope and management permission ----------------------------------------


def test_a_station_sees_and_changes_its_own_factory_only(database: Database) -> None:
    mine, theirs = Plant(database, "1"), Plant(database, "2")
    with loopback_client(_app()) as client:
        business = _business_auth(database, mine, client)
        factories = client.get("/api/v1/factories", headers=business).json()
        assert [f["code"] for f in factories] == ["F1"]
        for path in (
            f"/api/v1/factories/{theirs.factory_id}/products",
            f"/api/v1/products/{theirs.product_id}",
            f"/api/v1/batches/{theirs.batch_id}/products",
            f"/api/v1/history/scans?product_id={theirs.product_id}",
            f"/api/v1/products/{mine.product_id}/effective-fields?batch_id={theirs.batch_id}",
        ):
            assert client.get(path, headers=business).status_code == 404, path
        assert client.post(f"/api/v1/products/{theirs.product_id}/barcode-profile-versions", headers=business,
                           json={"min_camera_score": "1", "expected_camera_count": 1, "barcode_format": {}}).status_code == 404
        foreign = client.post("/api/v1/scan-events", json={**_scan(mine, "X-1"), "product_id": str(theirs.product_id),
                                                           "batch_id": None}, headers=_auth(mine.one))
        assert foreign.status_code == 404

        # The station's own configuration stays editable (Profiles, Batches, Fixed Fields).
        assert client.post(f"/api/v1/products/{mine.product_id}/barcode-profile-versions", headers=business,
                           json={"min_camera_score": "60", "expected_camera_count": 10, "barcode_format": {}}).status_code == 201
        assert client.post(f"/api/v1/factories/{mine.factory_id}/batches", json={"code": "B-NEW"},
                           headers=business).status_code == 201
        assert client.post(f"/api/v1/factories/{mine.factory_id}/custom-fields", headers=business,
                           json={"scope": "FACTORY", "target_id": str(mine.factory_id), "name": "LINE", "value": "L1"}
                           ).status_code == 201

        # Installation management is not a station permission.
        created = client.post("/api/v1/factories", json={"code": "F9", "name": "No"}, headers=business)
        assert created.status_code == 403 and created.json()["error_code"] == "management_permission_required"
        assert client.put("/api/v1/history-setting", json={"enabled": False}, headers=_auth(mine.one)).status_code == 405


def test_history_and_its_export_list_the_station_factory_only(database: Database) -> None:
    mine, theirs = Plant(database, "1"), Plant(database, "2")
    with loopback_client(_app()) as client:
        business = _business_auth(database, mine, client)
        client.post("/api/v1/scan-events", json=_scan(mine, "H-MINE"), headers=_auth(mine.one))
        client.post("/api/v1/scan-events", json=_scan(theirs, "H-THEIRS"), headers=_auth(theirs.one))
        page = client.get("/api/v1/history/scans", headers=business).json()
        export = client.get("/api/v1/history/scans/export.xlsx", headers=business)
    assert [row["barcode"] for row in page["items"]] == ["H-MINE"]
    assert export.status_code == 200 and int(export.headers["X-SmartTrack-Export-Rows"]) == 1


# --- synthetic scans ----------------------------------------------------------------


def test_a_production_database_never_receives_a_synthetic_scan(database: Database) -> None:
    plant = Plant(database, "1")
    with loopback_client(_app(synthetic=False)) as client:
        fake = client.post("/api/v1/scan-events", json=_scan(plant, "SYN-1"), headers=_auth(plant.one))
        missing = client.post("/api/v1/scan-events", json={k: v for k, v in _scan(plant, "SYN-2").items() if k != "scan_source"},
                              headers=_auth(plant.one))
        camera = client.post("/api/v1/scan-events", json=_scan(plant, "CAM-1", source="CAMERA"), headers=_auth(plant.one))
    assert fake.status_code == 403 and fake.json()["error_code"] == "synthetic_scan_refused"
    assert missing.status_code == 422
    assert camera.status_code == 201
    with database.session() as session:
        assert session.execute(text("SELECT count(*) FROM event_receipts")).scalar_one() == 1
        assert session.execute(text("SELECT count(*) FROM global_barcodes WHERE barcode = 'SYN-1'")).scalar_one() == 0


def test_the_internal_fake_routes_are_absent_in_production(database: Database) -> None:
    plant = Plant(database, "1")
    with loopback_client(_app()) as client:
        body = {k: v for k, v in _scan(plant, "INT-1").items() if k != "scan_source"}
        assert client.post("/api/v1/internal/fake/scan-events", json=body, headers=_auth(plant.one)).status_code == 404
