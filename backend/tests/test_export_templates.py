"""Template validation and shared presentation functions; no database required."""
import json
from urllib.parse import unquote
from datetime import UTC, datetime

import pytest

from app.domain.export_templates import validate
from app.domain.product_configuration import InvalidConfigurationValueError
from app.application import history, template_export
from tests.test_history_export import _row


def body(**changes):
    result = dict(name="SIRIM", utc_offset_minutes=480, file_format="xlsx", columns=[dict(source="barcode", header="OCR")])
    return result | changes


@pytest.mark.parametrize("changes", [
    {"name": "standard"}, {"name": "Standard"}, {"name": ""}, {"name": " x"}, {"name": "x\n"}, {"name": "x" * 65},
    {"utc_offset_minutes": -721}, {"utc_offset_minutes": 841}, {"utc_offset_minutes": 1}, {"utc_offset_minutes": True},
    {"file_format": "pdf"}, {"columns": []}, {"columns": [dict(source="barcode", header=str(i)) for i in range(65)]},
    {"columns": [dict(source="unknown", header="a")]}, {"columns": [dict(source="camera:Mixed", header="a")]},
    {"columns": [dict(source="camera:中文", header="a")]}, {"columns": [dict(source="fixed: bad", header="a")]},
    {"columns": [dict(source="barcode", header="a"), dict(source="result", header="a")]},
    {"columns": [dict(source="barcode", header="")]}, {"columns": [dict(source="barcode", header="x" * 129)]},
])
def test_invalid_template(changes):
    with pytest.raises(InvalidConfigurationValueError):
        validate(**body(**changes))


def test_normalization_repeated_sources_and_chinese_headers():
    result = validate(**body(name="Cafe\u0301", columns=[dict(source="barcode", header="序号 / OCR"), dict(source="barcode", header="OCR"), dict(source="fixed:品牌", header="BRAND")] ))
    assert result["name"] == "Café"
    assert result["columns"][0]["source"] == result["columns"][1]["source"]


@pytest.mark.parametrize("value", ["=1+1", "+1", "-1", "@x", "\t1", "\r1", "\n1"])
def test_csv_formula_protection(value):
    assert template_export.csv_text(value) == "'" + value


def test_shared_values_offset_missing_fields_and_csv_not_ooxml():
    scan = history._scan(_row(captured_at=datetime(2026, 1, 1, 20, 0, tzinfo=UTC)), ())
    columns = [dict(source="captured_at", header="TIME"), dict(source="camera:missing", header="MISSING")]
    assert template_export.values(scan, columns, 480) == ["2026-01-02 04:00:00", ""]
    assert template_export.csv_text("中文,\"test\"\n_x0001_") == "中文,\"test\"\n_x0001_"
    with pytest.raises(history.StoredHistoryShapeError):
        template_export.csv_text("x" * 32768)


def test_blanks_encoding_sort_and_more():
    blanks = [dict(header=f"品牌 {n}", blank=n) for n in range(12)]
    encoded = template_export.blank_header(blanks)
    assert encoded.isascii()
    decoded = json.loads(unquote(encoded))
    assert decoded["more"] == 1
    assert decoded["columns"][0] == dict(header="品牌 11", blank=11)
    assert template_export.blank_header([dict(header="x", blank=0)]) is None
