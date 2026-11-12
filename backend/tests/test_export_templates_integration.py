"""Only the guarded disposable PostgreSQL fixture is used here."""
import csv
import io
import json
import uuid
from dataclasses import replace
from urllib.parse import unquote

import pytest
from alembic import command
from openpyxl import load_workbook
from sqlalchemy import text

from app.application import custom_fields, export_templates, template_export, history_export
from app.application.history import HistoryFilters
from app.application.custom_fields import StaleVersionError
from app.config import Settings
from app.main import create_app
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL
from tests.test_history_integration import World, _camera
from tests.test_migrations import alembic_config
from tests.test_stations_integration import Plant, _app, _business_auth
from tests.test_export_templates import body

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="Disposable PostgreSQL URL not set")


@pytest.fixture
def database(clean_database):
    return clean_database


def client():
    return loopback_client(create_app(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)))


def test_crud_stale_unique_sources_and_routes(database):
    world = World(database)
    custom_fields.create_custom_field(database, factory_id=world.f1, scope="FACTORY", target_id=world.f1, name="品牌", value="Acme")
    with client() as http:
        route = f"/api/v1/factories/{world.f1}/export-templates"
        created = http.post(route, json=body())
        assert created.status_code == 201, created.text
        item = created.json()
        assert http.post(route, json=body(name="sirim")).status_code == 409
        endpoint = f"/api/v1/export-templates/{item['id']}"
        assert http.get(endpoint).json()["version_number"] == 1
        changed = http.put(endpoint, json=body(name="Changed", expected_version=1))
        assert changed.status_code == 200, changed.text
        assert changed.json()["version_number"] == 2
        assert http.put(endpoint, json=body(expected_version=1)).status_code == 409
        assert http.delete(endpoint + "?expected_version=1").status_code == 409
        sources = http.get(f"/api/v1/factories/{world.f1}/export-template-sources").json()
        assert any(item["source"] == "fixed:品牌" for item in sources)
        assert http.delete(endpoint + "?expected_version=2").status_code == 204
        assert http.get(endpoint).status_code == 404
        assert http.get("/api/v1/history/scans", params={"template_id": item["id"]}).status_code == 422


def test_sirim_excel_csv_blank_notice_and_standard_unchanged(database):
    world = World(database)
    custom_fields.create_custom_field(database, factory_id=world.f1, scope="FACTORY", target_id=world.f1, name="brand", value='中文, "Acme"')
    world.scan("00114503")
    world.scan("SYN-MISSING", batch=None)
    world.scan("SYN-OTHER", product=world.px, batch=world.bx)
    headers = ["DATETIME", "SIRIM SERIAL NO. (Max 12 characters) (No space or dash)", "BATCH NO. (Max 200 characters)", "BRAND/TRADEMARK (Max 1024 characters) (as per licence)", "MODEL (Max 1500 characters) (as per licence)", "TYPE (Max 1500 characters) (as per licence)", "RATING (Max 600 characters) (as per licence)", "PACK SIZE (Max 1500 characters)", "OCR"]
    sources = ["captured_at", "barcode", "batch", "fixed:brand", "fixed:model", "fixed:type", "fixed:rating", "fixed:pack", "barcode"]
    columns = [dict(source=source, header=header) for source, header in zip(sources, headers, strict=True)]
    template = export_templates.save(database, factory_id=world.f1, **body(columns=columns))
    with client() as http:
        excel = http.get("/api/v1/history/scans/export.xlsx", params={"template_id": str(template.id)})
        assert excel.status_code == 200, excel.text
        workbook = load_workbook(io.BytesIO(excel.content))
        rows = list(workbook["History"].values)
        assert list(rows[0]) == headers
        assert len(rows) == 3  # Other Factory excluded even without explicit development filter.
        assert all(row[1] == row[8] for row in rows[1:])
        assert rows[1][0] == "2026-01-02 11:04:05"
        about = dict(workbook["Export"].values)
        assert about["Template"] == "SIRIM"
        assert about["Time zone"] == "UTC+08:00"
        assert about["Blank cells: " + headers[4]] == 2
        blanks = json.loads(unquote(excel.headers["X-SmartTrack-Export-Blanks"]))
        assert blanks["columns"][0]["blank"] == 2
        assert http.get("/api/v1/history/scans/export.csv", params={"template_id": str(template.id)}).status_code == 422
        assert http.get("/api/v1/history/scans/export.csv").status_code == 422
        template = export_templates.save(database, template_id=template.id, expected_version=1, **body(columns=columns, file_format="csv"))
        response = http.get("/api/v1/history/scans/export.csv", params={"template_id": str(template.id)})
        assert response.status_code == 200, response.text
        assert response.content.startswith(b"\xef\xbb\xbf")
        assert b'"DATETIME","' in response.content and b"\r\n" in response.content
        csv_rows = list(csv.reader(io.StringIO(response.content.decode("utf-8-sig"))))
        assert csv_rows == [["" if value is None else str(value) for value in row] for row in rows]
        assert http.get("/api/v1/history/scans/export.xlsx", params={"template_id": str(template.id)}).status_code == 422
        standard = http.get("/api/v1/history/scans/export.xlsx")
        assert "X-SmartTrack-Export-Blanks" not in standard.headers
        assert "Template" not in dict(load_workbook(io.BytesIO(standard.content))["Export"].values)


def test_numeric_cells_incomplete_and_formula_safety(database):
    world = World(database)
    world.scan("=1+1")
    columns = [dict(source="barcode", header="=HEADER"), dict(source="camera_count", header="Count"), dict(source="expected_count", header="Expected"), dict(source="profile_version", header="Version"), dict(source="reasons", header="Reasons")]
    template = export_templates.save(database, factory_id=world.f1, **body(columns=columns))
    result = template_export.export_template(database, HistoryFilters(), template.id, "xlsx")
    try:
        book = load_workbook(result.file)
        assert book["History"]["A1"].quotePrefix and book["History"]["A2"].quotePrefix
        assert [book["History"].cell(2, n).data_type for n in (2, 3, 4)] == ["n", "n", "n"]
        assert dict(book["Export"].values)["Scans with incomplete traceability"] == 0
        assert result.blanks == ()
    finally:
        result.file.close()
    with pytest.raises(history_export.ExportTooLargeError):
        template_export.export_template(database, HistoryFilters(), template.id, "xlsx", limit=0)


def test_production_factory_isolation_for_every_template_route(database):
    one = Plant(database, "A")
    other = Plant(database, "B")
    template = export_templates.save(database, factory_id=other.factory_id, **body())
    with loopback_client(_app()) as http:
        auth = _business_auth(database, one, http)
        endpoint = f"/api/v1/export-templates/{template.id}"
        assert http.get(endpoint, headers=auth).status_code == 404
        assert http.put(endpoint, headers=auth, json=body(expected_version=1)).status_code == 404
        assert http.delete(endpoint + "?expected_version=1", headers=auth).status_code == 404
        for extension in ("xlsx", "csv"):
            assert http.get(f"/api/v1/history/scans/export.{extension}", params={"template_id": str(template.id)}, headers=auth).status_code == 404
        assert http.get(f"/api/v1/factories/{other.factory_id}/export-templates", headers=auth).status_code == 404
        assert http.get(f"/api/v1/factories/{other.factory_id}/export-template-sources", headers=auth).status_code == 404
        assert http.get("/api/v1/history/scans/export.xlsx", params={"template_id": str(uuid.uuid4())}, headers=auth).status_code == 404


def test_migration_0011_roundtrip(database):
    config = alembic_config(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL))
    command.downgrade(config, "0010")
    with database.session() as session:
        assert session.scalar(text("SELECT to_regclass('export_templates')")) is None
    command.upgrade(config, "head")
    with database.session() as session:
        assert session.scalar(text("SELECT version_num FROM alembic_version")) == "0019"


def test_csv_special_characters_formula_headers_incomplete_and_no_blank_header(database):
    world = World(database)
    world.scan('=中文,"quoted"\nnext', camera=_camera(("Brand", "Camera brand")))
    with database.transaction() as session:
        session.execute(
            text("UPDATE scan_history SET camera_field_issues = CAST(:issues AS jsonb)"),
            {"issues": json.dumps([dict(position=9, name=None, code="invalid_name")])},
        )
    columns = [dict(source="barcode", header="=OCR"), dict(source="camera:brand", header="品牌"),
               dict(source="reasons", header="Reason")]
    template = export_templates.save(database, factory_id=world.f1, **body(columns=columns))
    with client() as http:
        params = {"template_id": str(template.id)}
        excel = http.get("/api/v1/history/scans/export.xlsx", params=params)
        assert excel.status_code == 200
        book = load_workbook(io.BytesIO(excel.content))
        assert dict(book["Export"].values)["Scans with incomplete traceability"] == 1
        assert dict(book["Export"].values)["Blank cells: 品牌"] == 0
        assert "X-SmartTrack-Export-Blanks" not in excel.headers
        export_templates.save(database, template_id=template.id, expected_version=1,
                              **body(columns=columns, file_format="csv"))
        response = http.get("/api/v1/history/scans/export.csv", params=params)
        assert response.status_code == 200
        rows = list(csv.reader(io.StringIO(response.content.decode("utf-8-sig"))))
        assert rows == [["'=OCR", "品牌", "Reason"], ["'=中文,\"quoted\"\nnext", "Camera brand", ""]]
        assert b'_x000' not in response.content
        assert "X-SmartTrack-Export-Blanks" not in response.headers
        assert response.headers["Content-Type"] == "text/csv; charset=utf-8"
        assert int(response.headers["Content-Length"]) == len(response.content)


def test_sources_include_disabled_and_catalog_but_not_other_factory(database):
    world = World(database)
    custom_fields.create_custom_field(database, factory_id=world.f1, scope="FACTORY", target_id=world.f1,
                                      name="品牌", value="Acme")
    world.scan("OWN", camera=_camera(("OwnCamera", "yes")))
    world.scan("OTHER", product=world.px, batch=world.bx, camera=_camera(("OtherCamera", "no")))
    with database.transaction() as session:
        session.execute(text("UPDATE custom_fields SET enabled = false WHERE factory_id = :f"), {"f": world.f1})
    sources = export_templates.sources(database, world.f1)
    keys = [item["source"] for item in sources]
    assert "fixed:品牌" in keys
    assert "camera:owncamera" in keys
    assert "camera:othercamera" not in keys
    assert len(keys) == len(set(keys))


def test_history_operator_standard_and_template_exports(database):
    world = World(database)
    world.scan("SYN-OP")
    world.scan("SYN-NONE")
    with database.transaction() as session:
        session.execute(text("UPDATE scan_history SET operator_username = :name WHERE barcode = :barcode"),
                        {"name": "=Alice", "barcode": "SYN-OP"})
    with client() as http:
        items = http.get("/api/v1/history/scans").json()["items"]
        assert {item["barcode"]: item["operator"] for item in items} == {"SYN-OP": "=Alice", "SYN-NONE": None}
        response = http.get("/api/v1/history/scans/export.xlsx")
        headers = list(next(load_workbook(io.BytesIO(response.content), read_only=True)["History"].values))
        assert headers == [*history_export.CORE_HEADERS, *history_export.TRAILING_HEADERS_ALL]
        sources = http.get(f"/api/v1/factories/{world.f1}/export-template-sources").json()
        assert any(item["source"] == "operator" and item["display_name"] == "operator" for item in sources)
        columns = [dict(source="barcode", header="Barcode"), dict(source="operator", header="Operator")]
        template = export_templates.save(database, factory_id=world.f1, **body(columns=columns, file_format="csv"))
        result = http.get("/api/v1/history/scans/export.csv", params={"template_id": str(template.id)})
        rows = list(csv.reader(io.StringIO(result.content.decode("utf-8-sig"))))
        assert {row[0]: row[1] for row in rows[1:]} == {"SYN-OP": "'=Alice", "SYN-NONE": ""}
        with database.transaction() as session:
            session.execute(text("UPDATE factories SET record_operator = true WHERE id = :id"), {"id": world.f1})
        response = http.get("/api/v1/history/scans/export.xlsx")
        rows = list(load_workbook(io.BytesIO(response.content), read_only=True)["History"].values)
        index = rows[0].index("Operator")
        assert rows[0][index - 1] == "Reject Request Status"
        assert rows[0][index + 1] == "Fields (CAMERA / FIXED)"
        assert {row[rows[0].index("Barcode")]: row[index] for row in rows[1:]} == {"SYN-OP": "=Alice", "SYN-NONE": "—"}
        scoped = history_export.export_history(database, HistoryFilters(factory_id=world.f2))
        try:
            assert "Operator" not in next(load_workbook(scoped.file, read_only=True)["History"].values)
        finally:
            scoped.file.close()
