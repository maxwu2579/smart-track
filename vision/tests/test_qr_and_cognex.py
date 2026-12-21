"""Reading the QR code (Read: QR or OCR + QR) and taking pictures from a Cognex camera."""

import threading

import cv2
import numpy as np
import pytest

from smarttrack_vision.cognex import CognexGrabber, cognex_frames
from smarttrack_vision.qr import decode_qr, line_value, qr_key, valid_key_name
from smarttrack_vision.reader import LabelReader
from smarttrack_vision.result_line import format_line

from test_reading import DIGITS, taught  # noqa: F401  (the drawn label and its reader)

URL = "http://member-tremella.com?tremellaglobal&t=c02553b046c3c5b0"


def _qr_scene(text: str = URL, size: int = 240) -> np.ndarray:
    qr = cv2.QRCodeEncoder.create().encode(text)
    qr = cv2.resize(qr, (size, size), interpolation=cv2.INTER_NEAREST)
    scene = np.full((480, 640), 40, np.uint8)
    scene[100:100 + size, 200:200 + size] = qr
    return cv2.cvtColor(scene, cv2.COLOR_GRAY2BGR)


def _fields(line: bytes) -> dict[str, str]:
    return dict(f.split("=", 1) for f in line.decode().strip().split(";"))


# --- the QR code --------------------------------------------------------------

def test_a_qr_code_is_decoded_and_none_is_none():
    assert decode_qr(_qr_scene()) == URL
    assert decode_qr(np.full((480, 640, 3), 40, np.uint8)) is None


@pytest.mark.parametrize("content, name, key", [
    (URL, "", URL),
    (URL, "t", "c02553b046c3c5b0"),
    (URL, "x", ""),
    ("plain text 417017", "t", ""),
    ("a=1&t=AB%2FC", "t", "AB/C"),
])
def test_the_barcode_is_the_whole_content_or_one_parameter(content, name, key):
    assert qr_key(content, name) == key


def test_a_value_always_fits_in_a_result_line():
    assert line_value("a;b\r\nc\x00") == "a%3Bbc"
    assert len(line_value("9" * 999)) == 256
    assert valid_key_name("t") and valid_key_name("") and not valid_key_name("t;x") and not valid_key_name("x" * 33)


def test_qr_mode_sends_the_qr_code_as_the_barcode_without_a_layout():
    reader = LabelReader("qr")
    report = reader.read(_qr_scene(), {"Img": "7"})
    fields = _fields(format_line(report.result))
    assert fields == {"OCR": URL, "Score": "100", "Count": str(len(URL)), "Img": "7",
                      "QR.Grade": "4", "QR.Info": f"len {len(URL)}, 6.5 px/module, 0 deg"}  # the code's quality


def test_qr_mode_with_a_parameter_also_sends_the_whole_content():
    report = LabelReader("qr", qr_key="t").read(_qr_scene())
    fields = _fields(format_line(report.result))
    assert fields["OCR"] == "c02553b046c3c5b0" and fields["QR"] == URL and fields["Count"] == "16"


def test_qr_mode_without_a_qr_code_or_its_parameter_is_a_no_read():
    blank = LabelReader("qr").read(np.full((480, 640, 3), 40, np.uint8))
    assert blank.result.is_no_read and blank.reason == "qr_not_found"
    missing = LabelReader("qr", qr_key="nope").read(_qr_scene())
    assert missing.result.is_no_read and missing.reason == "qr_key_missing"
    assert missing.result.extra["QR"] == URL  # what was scanned is still shown


def test_both_reads_the_digits_as_the_barcode_and_the_qr_code_as_a_field(taught):  # noqa: F811
    scene, layout, _ = taught
    report = LabelReader("both", layout).read(scene)
    assert report.result.text == DIGITS
    assert report.result.extra["QR"] == "http://example.test/t=0123456789abcdef"
    plain = LabelReader("ocr", layout).read(scene)
    assert plain.result.text == DIGITS and "QR" not in plain.result.extra


def test_reading_digits_needs_a_layout_and_the_mode_must_be_known():
    with pytest.raises(ValueError):
        LabelReader("ocr")
    with pytest.raises(ValueError):
        LabelReader("barcode")
    with pytest.raises(ValueError):
        LabelReader("qr", qr_key="t;x")


# --- the Cognex camera ---------------------------------------------------------

def _bmp(value: int) -> bytes:
    return cv2.imencode(".bmp", np.full((48, 64, 3), value, np.uint8))[1].tobytes()


class _Camera:
    """A pretend In-Sight: fetch() returns the planned pictures (or raises); trigger() takes the next one."""

    host = "test"

    def __init__(self, pictures):
        self.pictures = list(pictures)
        self.triggers = 0

    def fetch(self) -> bytes:
        item = self.pictures[0] if len(self.pictures) == 1 else self.pictures.pop(0)
        if isinstance(item, Exception):
            raise item
        return item

    def trigger(self) -> None:
        self.triggers += 1

    def close(self) -> None:
        pass


def test_each_new_picture_is_sent_once_and_the_first_one_is_not_a_bottle():
    camera = _Camera([_bmp(1), _bmp(1), _bmp(2), _bmp(2), _bmp(3)])
    frames = cognex_frames(camera, sleep=lambda _: None)
    first, second = next(frames), next(frames)
    assert int(first.image[0, 0, 0]) == 2 and int(second.image[0, 0, 0]) == 3
    assert second.number == first.number + 1


def test_a_lost_camera_is_retried_and_its_picture_after_is_the_new_baseline():
    sleeps = []
    camera = _Camera([_bmp(1), OSError("gone"), OSError("gone"), _bmp(5), _bmp(6)])
    frames = cognex_frames(camera, sleep=sleeps.append)
    frame = next(frames)
    assert int(frame.image[0, 0, 0]) == 6  # 5 was there when the camera came back: not a bottle
    assert len(sleeps) == 2


def test_cognex_frames_stop_when_asked():
    stop = threading.Event()
    stop.set()
    assert list(cognex_frames(_Camera([_bmp(1)]), stop=stop)) == []


class _Clock:
    def __init__(self):
        self.now = 0.0

    def __call__(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


def test_a_trigger_takes_one_picture_and_waits_for_it():
    clock = _Clock()
    camera = _Camera([_bmp(1), _bmp(1), _bmp(1), _bmp(9)])
    original = camera.fetch

    def fetch():
        clock.now += 0.1
        return original()

    camera.fetch = fetch
    grabber = CognexGrabber(camera, clock=clock, sleep=clock.sleep)
    image = grabber.frame_between(0.05, 0.2)
    assert camera.triggers == 1 and int(image[0, 0, 0]) == 9


def test_a_trigger_without_a_new_picture_is_none():
    clock = _Clock()
    camera = _Camera([_bmp(1)])
    original = camera.fetch

    def fetch():
        clock.now += 0.5
        return original()

    camera.fetch = fetch
    assert CognexGrabber(camera, clock=clock, sleep=clock.sleep).frame_between(0, 0) is None
    broken = _Camera([OSError("gone")])
    assert CognexGrabber(broken, clock=clock, sleep=clock.sleep).frame_between(0, 0) is None
