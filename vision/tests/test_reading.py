"""End to end on a drawn label: a real QR code and printed digits, no photo needed."""

import cv2
import numpy as np
import pytest

from smarttrack_vision.locate import extract_digits, fixed_layout, is_plausible_square, teach
from smarttrack_vision.reader import DigitReader

DIGITS = "8204715536"
BOX = (40, 330, 420, 80)  # where the digits are drawn on the label


def _label() -> np.ndarray:
    qr = cv2.QRCodeEncoder.create().encode("http://example.test/t=0123456789abcdef")
    qr = cv2.resize(qr, (260, 260), interpolation=cv2.INTER_NEAREST)
    label = np.full((460, 520), 255, np.uint8)
    label[40:300, 40:300] = qr
    cv2.putText(label, DIGITS, (45, 395), cv2.FONT_HERSHEY_SIMPLEX, 1.9, 0, 4, cv2.LINE_AA)
    # on a dark cap, with a margin around it so any rotation stays in view
    scene = np.full((900, 900), 30, np.uint8)
    scene[220:680, 190:710] = label
    return cv2.cvtColor(scene, cv2.COLOR_GRAY2BGR)


@pytest.fixture(scope="module")
def taught():
    scene = _label()
    x, y, w, h = BOX
    layout = teach(scene, (x + 190, y + 220, w, h))
    return scene, layout, DigitReader(layout)


@pytest.mark.parametrize("angle", [0, 37, 90, 180, 270])
def test_the_digits_are_read_whatever_way_the_label_turns(taught, angle):
    scene, _, reader = taught
    turn = cv2.getRotationMatrix2D((450, 450), angle, 1.0)
    turned = cv2.warpAffine(scene, turn, (900, 900), borderValue=(30, 30, 30))
    report = reader.read(turned, extra={"Img": "7"})
    assert report.reason == "ok"
    assert report.result.text == DIGITS
    assert report.result.score > 90
    assert report.result.extra == {"Img": "7"}


def test_no_label_is_a_no_read_not_a_guess(taught):
    _, _, reader = taught
    report = reader.read(np.full((600, 600, 3), 30, np.uint8))
    assert report.result.is_no_read
    assert report.reason == "anchor_not_found"


def test_a_fixed_layout_cuts_the_same_place_every_time():
    scene = _label()
    x, y, w, h = BOX
    row = extract_digits(scene, fixed_layout((x + 190, y + 220, w, h)))
    assert row is not None and row.shape[0] == 48


def test_a_quad_that_is_not_square_is_not_a_qr_code():
    assert is_plausible_square(np.float32([[0, 0], [100, 0], [100, 100], [0, 100]]))
    assert not is_plausible_square(np.float32([[918, 709], [777, 834], [526, 834], [918, 462]]))
