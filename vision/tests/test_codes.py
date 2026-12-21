"""Every code of the picture (Read: code, or digits + codes), the code used as the barcode, and the label's DN number."""

import cv2
import numpy as np
import pytest
import zxingcpp

from smarttrack_vision.codes import Code, field_name, field_names, find_dn, mask_pattern, valid_mask
from smarttrack_vision.reader import LabelReader
from smarttrack_vision.result_line import format_line

from test_reading import DIGITS, taught  # noqa: F401  (the drawn label and its reader)

URL = "http://member-tremella.com?tremellaglobal&t=c02553b046c3c5b0"
DN = "S26082000008"
F = zxingcpp.BarcodeFormat


def _code(text: str, code_format, scale: int = 4) -> np.ndarray:
    picture = np.array(zxingcpp.create_barcode(text, code_format).to_image(scale=scale, add_quiet_zones=True))
    return picture if picture.ndim == 2 else cv2.cvtColor(picture, cv2.COLOR_BGR2GRAY)


def _scene(*codes: tuple[str, object]) -> np.ndarray:
    """A white label with these codes side by side, then one under the other if they do not fit."""
    scene = np.full((480, 640), 255, np.uint8)
    x, y, row = 10, 10, 0
    for text, code_format in codes:
        picture = _code(text, code_format, 2 if code_format == F.QRCode else 3)
        h, w = picture.shape
        if x + w > 630:
            x, y, row = 10, y + row + 10, 0
        scene[y:y + h, x:x + w] = picture
        x, row = x + w + 10, max(row, h)
    return cv2.cvtColor(scene, cv2.COLOR_GRAY2BGR)


def _fields(report) -> dict[str, str]:
    return dict(f.split("=", 1) for f in format_line(report.result).decode().strip().split(";"))


def test_code_types_have_valid_field_names():
    assert [field_name(n) for n in ("QR Code", "Data Matrix", "Code 128", "EAN-13", "rMQR Code")] == \
        ["QR", "DataMatrix", "Code128", "EAN13", "rMQR"]
    assert [n for n, _ in field_names([Code("QR", "a"), Code("Code128", "b"), Code("QR", "c")])] == \
        ["QR", "Code128", "QR_2"]


@pytest.mark.parametrize("mask, texts, found", [
    ("S###########", ["DN: S26082000008"], DN),
    ("S###########", ["s 2608 2000 008"], "s26082000008"),       # spaces in a printed line are ignored
    ("S###########", ["XS260820000081"], None),                  # never a part of a longer code
    ("S###########", ["417017", URL], None),
    ("@##-*", ["lot A12-x ok"], "A12-x"),
])
def test_the_dn_mask(mask, texts, found):
    assert valid_mask(mask)
    assert find_dn(mask_pattern(mask), texts) == found


def test_a_dn_mask_is_short_and_plain():
    assert valid_mask("") and not valid_mask("S#;#") and not valid_mask("#" * 65) and not valid_mask("a b")


def test_every_code_is_sent_and_the_chosen_type_is_the_barcode():
    scene = _scene((URL, F.QRCode), (DN, F.Code128), ("ABC123", F.DataMatrix))
    report = LabelReader("qr", code_type="code128").read(scene, {"Img": "3"})
    fields = _fields(report)
    assert fields["OCR"] == DN and fields["Score"] == "100" and fields["Img"] == "3"
    assert fields["QR"] == URL and fields["DataMatrix"] == "ABC123" and "Code128" not in fields


def test_the_qr_code_stays_the_default_barcode_and_other_codes_are_fields():
    scene = _scene((URL, F.QRCode), (DN, F.Code128))
    fields = _fields(LabelReader("qr", qr_key="t").read(scene))
    assert fields["OCR"] == "c02553b046c3c5b0" and fields["QR"] == URL and fields["Code128"] == DN


def test_no_code_of_the_chosen_type_is_a_no_read_that_still_shows_the_others():
    report = LabelReader("qr", code_type="datamatrix").read(_scene((DN, F.Code128)))
    assert report.result.is_no_read and report.reason == "code_not_found"
    assert report.result.extra["Code128"] == DN


def test_any_takes_the_first_code_found():
    report = LabelReader("qr", code_type="any").read(_scene((DN, F.Code128)))
    assert report.result.text == DN


def test_the_dn_is_found_in_a_code_and_recorded_with_where_it_came_from():
    scene = _scene((URL, F.QRCode), (DN, F.Code128))
    fields = _fields(LabelReader("qr", dn_mask="S###########").read(scene))
    assert fields["LabelDN"] == DN and fields["LabelDNFrom"] == "Code128"


def test_no_dn_on_the_label_changes_nothing():
    fields = _fields(LabelReader("qr", dn_mask="S###########").read(_scene((URL, F.QRCode))))
    assert "LabelDN" not in fields and fields["OCR"] == URL


def test_digits_and_codes_read_the_digits_and_record_the_dn(taught):  # noqa: F811
    scene, layout, _ = taught
    report = LabelReader("both", layout, dn_mask="##########@@@@@@").read(scene)
    assert report.result.text == DIGITS
    assert report.result.extra["QR"].startswith("http://example.test/t=")
    assert report.result.extra["LabelDN"] == "0123456789abcdef" and report.result.extra["LabelDNFrom"] == "QR"


def test_bad_settings_are_refused():
    with pytest.raises(ValueError):
        LabelReader("qr", code_type="nope")
    with pytest.raises(ValueError):
        LabelReader("qr", dn_mask="S#;#")
    with pytest.raises(ValueError):
        LabelReader("qr", dn_text=True)
