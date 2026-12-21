"""Reading tools: boxes drawn on a picture, each a code or a text read there (Read: Reading tools)."""

import json

import cv2
import numpy as np
import pytest
import zxingcpp

from smarttrack_vision import cli
from smarttrack_vision.reader import LabelReader, ReaderOptions
from smarttrack_vision.result_line import format_line
from smarttrack_vision.tools import parse_tools

CARTON = "11332211139066892629"
CARTON_BOX = [20, 20, 470, 150]
BATCH_BOX = [20, 220, 260, 70]
DATE_BOX = [320, 220, 300, 70]


def _label() -> np.ndarray:
    """A white 640x480 label: the carton barcode, a batch number and a date, always in the same place."""
    scene = np.full((480, 640), 255, np.uint8)
    code = np.array(zxingcpp.create_barcode(CARTON, zxingcpp.BarcodeFormat.Code128).to_image(scale=2, add_quiet_zones=True))
    h, w = code.shape[:2]
    scene[40:40 + h, 40:40 + w] = code if code.ndim == 2 else cv2.cvtColor(code, cv2.COLOR_BGR2GRAY)
    cv2.putText(scene, "1113906", (35, 270), cv2.FONT_HERSHEY_SIMPLEX, 1.2, 0, 2, cv2.LINE_AA)
    cv2.putText(scene, "31.07.2026", (335, 270), cv2.FONT_HERSHEY_SIMPLEX, 1.2, 0, 2, cv2.LINE_AA)
    return cv2.cvtColor(scene, cv2.COLOR_GRAY2BGR)


def _tools(**changes) -> dict:
    tools = [
        {"name": "Carton", "kind": "code", "box": CARTON_BOX, "code_type": "code128", "pattern": "####################",
         "required": True, "barcode": True},
        {"name": "Batch", "kind": "text", "box": BATCH_BOX, "chars": "digits", "pattern": "#######", "required": True},
        {"name": "Date", "kind": "text", "box": DATE_BOX, "pattern": "##.##.####", "required": False},
    ]
    for name, change in changes.items():
        next(t for t in tools if t["name"] == name).update(change)
    return {"version": 1, "picture": {"width": 640, "height": 480}, "tools": tools}


def _reader(tmp_path, data=None, **options) -> LabelReader:
    path = tmp_path / "reading-tools.json"
    path.write_text(json.dumps(data or _tools()), encoding="utf-8")
    return LabelReader("tools", options=ReaderOptions(tools_file=str(path), **options))


def _fields(report) -> dict[str, str]:
    return dict(f.split("=", 1) for f in format_line(report.result).decode().strip().split(";"))


def test_each_tool_reads_its_box_and_the_barcode_tool_is_the_barcode(tmp_path):
    report = _reader(tmp_path).read(_label(), {"Img": "4"})
    fields = _fields(report)
    assert report.reason == "ok" and fields["OCR"] == CARTON and fields["Score"] == "100"
    assert fields["Carton"] == CARTON and fields["Batch"] == "1113906" and fields["Date"] == "31.07.2026"
    assert fields["Carton.Grade"] == "4" and fields["Carton.Info"].startswith("len 20, ")
    assert fields["Check"] == "OK" and fields["Img"] == "4"


def test_a_tool_not_read_or_of_another_form_fails_the_check(tmp_path):
    blank_date = _label()
    blank_date[220:290, 320:620] = 255
    fields = _fields(_reader(tmp_path, _tools(Batch={"pattern": "########"}, Date={"required": True})).read(blank_date))
    assert fields["Check"] == "FAIL: Batch format, Date not read" and fields["OCR"] == CARTON  # recorded only


def test_a_failed_check_can_reject_and_keeps_the_barcode(tmp_path):
    report = _reader(tmp_path, _tools(Carton={"pattern": "S###########"}), on_fail="reject").read(_label())
    assert report.result.is_no_read and report.reason == "check_failed"
    assert report.result.extra["Barcode"] == CARTON and report.result.extra["Check"] == "FAIL: Carton format"


def test_no_barcode_read_is_a_no_read(tmp_path):
    report = _reader(tmp_path, _tools(Carton={"box": [20, 300, 100, 100]})).read(_label())
    assert report.result.is_no_read and report.reason == "barcode_tool_not_read"
    assert report.result.extra["Check"].startswith("FAIL: Carton not read")


def test_a_picture_of_another_size_uses_the_boxes_scaled(tmp_path):
    big = cv2.resize(_label(), (1280, 960), interpolation=cv2.INTER_CUBIC)
    fields = _fields(_reader(tmp_path).read(big))
    assert fields["OCR"] == CARTON and fields["Batch"] == "1113906"


@pytest.mark.parametrize("change, problem", [
    ({"version": 2}, "version 1"),
    ({"tools": []}, "1 to 8 tools"),
    ({"tools": [{"name": "OCR", "kind": "code", "box": [0, 0, 10, 10], "barcode": True}]}, "name"),
    ({"tools": [{"name": "A", "kind": "shape", "box": [0, 0, 10, 10], "barcode": True}]}, "kind"),
    ({"tools": [{"name": "A", "kind": "code", "box": [600, 0, 100, 10], "barcode": True}]}, "inside the picture"),
    ({"tools": [{"name": "A", "kind": "code", "box": [0, 0, 10, 10]}]}, "exactly one"),
    ({"tools": [{"name": "A", "kind": "code", "box": [0, 0, 10, 10], "barcode": True},
                {"name": "a", "kind": "text", "box": [0, 0, 10, 10]}]}, "own name"),
    ({"tools": [{"name": "A", "kind": "text", "box": [0, 0, 10, 10], "barcode": True, "chars": "custom"}]}, "custom"),
    ({"tools": [{"name": "A", "kind": "text", "box": [0, 0, 10, 10], "barcode": True, "pattern": "a;b"}]}, "pattern"),
])
def test_a_bad_tools_file_says_what_is_wrong(change, problem):
    data = {**_tools(), **change}
    with pytest.raises(ValueError, match=problem):
        parse_tools(data)


def test_the_tools_mode_takes_only_the_options_that_apply(tmp_path):
    with pytest.raises(ValueError):
        LabelReader("tools", options=ReaderOptions())
    with pytest.raises(ValueError):
        _reader(tmp_path, expect_codes=1)


def test_try_prints_each_tools_result_as_json(tmp_path, capsys):
    picture = tmp_path / "label.png"
    cv2.imwrite(str(picture), _label())
    tools = tmp_path / "tools.json"
    tools.write_text(json.dumps(_tools(Batch={"pattern": "########"})), encoding="utf-8")
    assert cli.main(["try", str(picture), "--tools", str(tools)]) == 0
    answer = json.loads(capsys.readouterr().out)
    assert answer["ok"] and answer["check"] == "FAIL: Batch format" and answer["picture"] == {"width": 640, "height": 480}
    carton = answer["tools"][0]
    assert (carton["name"], carton["value"], carton["passed"], carton["barcode"], carton["grade"]) == ("Carton", CARTON, True, True, 4)
    assert answer["tools"][1]["passed"] is False and answer["tools"][1]["problem"] == "format"

    assert cli.main(["try", str(tmp_path / "none.png"), "--tools", str(tools)]) == 2
    assert json.loads(capsys.readouterr().out)["ok"] is False


def test_a_box_with_several_lines_still_finds_the_text_of_its_pattern(tmp_path):
    label = _label()
    cv2.putText(label, "BATCH NO.", (35, 210), cv2.FONT_HERSHEY_SIMPLEX, 0.9, (0, 0, 0), 2, cv2.LINE_AA)
    tools = _tools(Batch={"box": [20, 175, 260, 115]})
    fields = _fields(_reader(tmp_path, tools).read(label))
    assert fields["Batch"] == "1113906" and fields["Check"] == "OK"
