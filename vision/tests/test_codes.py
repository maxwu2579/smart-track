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


# --- quality, decoder modes, checks (as the SICK Nova code tools) ----------------------------------------

from smarttrack_vision.codes import decode_all  # noqa: E402
from smarttrack_vision.reader import DigitReader, ReaderOptions, join_dots, parse_text_field  # noqa: E402


def _faint(text: str = "LOT-77-ABC", lo: int = 125, hi: int = 145, blur: float = 1.5) -> np.ndarray:
    """A low-contrast, blurred Data Matrix: graded low, and read only by the aggressive decoder."""
    code = lo + _code(text, F.DataMatrix, 4).astype(np.float32) / 255 * (hi - lo)
    code = cv2.GaussianBlur(code, (0, 0), blur) if blur else code
    scene = np.full((480, 640), 135, np.float32)
    h, w = code.shape
    scene[100:100 + h, 100:100 + w] = code
    return cv2.cvtColor(np.clip(scene, 0, 255).astype(np.uint8), cv2.COLOR_GRAY2BGR)


def _read(mode="qr", layout=None, **options):
    return LabelReader(mode, layout, options=ReaderOptions(**options))


def test_each_code_gets_a_grade_its_module_size_and_angle():
    fields = _fields(_read(code_type="code128").read(_scene((URL, F.QRCode), (DN, F.Code128))))
    assert fields["QR.Grade"] == "4" and fields["Code128.Grade"] == "4"
    assert fields["QR.Info"] == f"len {len(URL)}, 2.0 px/module, 0 deg"   # the QR code is drawn 2 px a module
    assert fields["Code128.Info"].startswith("len 12, 3.") and fields["Code128.Info"].endswith(" deg")


def test_a_faint_code_is_graded_low_and_the_minimum_grade_check_says_so():
    report = _read(decoder="aggressive", min_grade=2).read(_faint(lo=120, hi=150, blur=0), {})
    fields = _fields(report)
    assert report.result.extra["DataMatrix.Grade"] in ("0", "1")
    assert fields["Check"].startswith("FAIL: DataMatrix grade")


def test_the_aggressive_decoder_reads_what_the_balanced_one_cannot():
    wanted = bool
    assert decode_all(_faint(), "balanced", wanted) == []
    found = decode_all(_faint(), "aggressive", wanted)
    assert [c.text for c in found] == ["LOT-77-ABC"] and found[0].grade <= 2
    assert decode_all(_faint(), "aggressive", wanted, timeout_ms=1) == []  # the timeout stops after the first pass


def test_the_code_count_and_the_barcode_format_are_checked():
    scene = _scene((DN, F.Code128))
    ok = _fields(_read(code_type="code128", expect_codes=1, code_format="S###########").read(scene))
    assert ok["Check"] == "OK" and ok["OCR"] == DN
    bad = _fields(_read(code_type="code128", expect_codes=2, code_format="####################").read(scene))
    assert bad["Check"] == "FAIL: 1 of 2 codes, barcode format" and bad["OCR"] == DN  # recorded, not rejected


def test_a_failed_check_can_reject_the_bottle():
    report = _read(code_type="code128", expect_codes=2, on_fail="reject").read(_scene((DN, F.Code128)))
    assert report.result.is_no_read and report.reason == "check_failed"
    assert report.result.extra["Check"] == "FAIL: 1 of 2 codes" and report.result.extra["Barcode"] == DN


def test_no_check_set_sends_no_check_field():
    assert "Check" not in _fields(_read().read(_scene((URL, F.QRCode))))


def test_the_text_row_characters_and_format(taught):  # noqa: F811
    scene, layout, _ = taught
    assert _fields(_read("ocr", layout, ocr_format="##########").read(scene))["Check"] == "OK"
    assert _fields(_read("ocr", layout, ocr_format="THA#######").read(scene))["Check"] == "FAIL: text format"
    assert _read("ocr", layout, ocr_chars="letters").read(scene).reason == "bad_character"  # digits are not letters
    assert _read("ocr", layout, ocr_chars="custom", ocr_custom="0123456789").read(scene).result.text == DIGITS


def test_text_fields_are_found_in_the_printed_text_of_the_whole_picture():
    scene = _scene((URL, F.QRCode))
    cv2.putText(scene, "Batch Number 1113906", (20, 380), cv2.FONT_HERSHEY_SIMPLEX, 1.1, (0, 0, 0), 2, cv2.LINE_AA)
    cv2.putText(scene, "31.07.2026", (20, 440), cv2.FONT_HERSHEY_SIMPLEX, 1.1, (0, 0, 0), 2, cv2.LINE_AA)
    reader = _read(text_fields=("Batch=#######", "Date=##.##.####", "Lot=L#####"))
    fields = _fields(reader.read(scene))
    assert fields["Batch"] == "1113906" and fields["Date"] == "31.07.2026" and "Lot" not in fields
    assert fields["Check"] == "FAIL: Lot not found"


def test_dot_printed_digits_read_once_their_dots_are_joined():
    row = np.full((80, 420), 255, np.uint8)
    cv2.putText(row, "1113906", (10, 62), cv2.FONT_HERSHEY_SIMPLEX, 2.0, 0, 7)
    grid = np.zeros_like(row)
    grid[::6, ::6] = 1
    grid = cv2.dilate(grid, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (3, 3)))
    dotted = np.where((row < 128) & (grid > 0), 0, 255).astype(np.uint8)
    dotted = cv2.resize(dotted, None, fx=0.6, fy=0.6, interpolation=cv2.INTER_CUBIC)  # 48 px, as the row is read
    reader = DigitReader.__new__(DigitReader)
    from rapidocr_onnxruntime import RapidOCR
    reader._ocr = RapidOCR()
    assert reader.recognise(join_dots(dotted))[0] == "1113906"


@pytest.mark.parametrize("spec", ["Batch", "=###", "1x=###", "OCR=###", "Check=#", "Batch=#;#", "B" * 33 + "=#"])
def test_a_text_field_needs_a_good_name_and_mask(spec):
    with pytest.raises(ValueError):
        parse_text_field(spec)


def test_settings_that_do_not_fit_the_read_mode_are_refused(taught):  # noqa: F811
    _, layout, _ = taught
    for mode, options in (("ocr", {"expect_codes": 1}), ("both", {"code_format": "#"}), ("qr", {"ocr_format": "#"}),
                          ("qr", {"decoder": "max"}), ("qr", {"min_grade": 5}), ("qr", {"ocr_chars": "custom"}),
                          ("qr", {"text_fields": ("A=#", "a=#")}), ("qr", {"on_fail": "stop"})):
        with pytest.raises(ValueError):
            _read(mode, layout, **options)
