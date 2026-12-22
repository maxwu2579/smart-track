"""Trigger mode: one trigger, one picture taken after it, one result with the same Seq."""

import socket
import threading
import time

import numpy as np
import pytest

from smarttrack_vision.server import ResultServer
from smarttrack_vision.trigger import FrameHistory, TriggerService, parse_trigger

from test_reading import DIGITS, taught  # noqa: F401  (the drawn label and its reader)


def _fields(line: bytes) -> dict[str, str]:
    return dict(f.split("=", 1) for f in line.decode().strip().split(";"))


@pytest.mark.parametrize("line, seq", [
    ("TRIGGER", ""), ("trigger", ""), ("TRIGGER;Seq=17", "17"), ("  TRIGGER;Seq=0042\r", "0042"),
    ("TRIGGER;Seq=", None), ("TRIGGER;Seq=1a", None), ("TRIGGER;Seq=1;x=2", None), ("OCR=1", None), ("", None),
])
def test_only_trigger_lines_are_triggers(line, seq):
    assert parse_trigger(line) == seq


class _Clock:
    def __init__(self):
        self.now = 100.0

    def __call__(self):
        return self.now


def _image(value: int) -> np.ndarray:
    return np.full((2, 2), value, np.uint8)


def test_the_first_image_after_the_trigger_is_used_not_an_older_one():
    clock = _Clock()
    history = FrameHistory(clock=clock)
    for at, value in [(99.90, 1), (99.97, 2), (100.03, 3), (100.06, 4)]:
        history.add(_image(value), at)
    assert history.frame_between(100.0, 100.15)[0, 0] == 3


def test_a_late_worker_still_gets_the_image_taken_just_after_the_trigger():
    clock = _Clock()
    history = FrameHistory(clock=clock)
    for at, value in [(100.03, 3), (100.20, 4), (100.40, 5)]:
        history.add(_image(value), at)
    clock.now = 100.45  # the reader was busy with the bottle before
    assert history.frame_between(100.0, 100.15)[0, 0] == 3


def test_no_image_in_the_window_is_none_even_when_later_ones_exist():
    clock = _Clock()
    history = FrameHistory(clock=clock)
    history.add(_image(1), 99.9)
    history.add(_image(5), 100.4)  # the bottle has moved on by then
    assert history.frame_between(100.0, 100.15) is None


def test_waits_for_an_image_that_has_not_arrived_yet():
    history = FrameHistory()
    start = time.monotonic()
    threading.Timer(0.05, lambda: history.add(_image(9))).start()
    image = history.frame_between(start, start + 1.0)
    assert image is not None and image[0, 0] == 9
    assert time.monotonic() - start < 0.5


def test_gives_up_when_the_window_ends():
    history = FrameHistory()
    start = time.monotonic()
    assert history.frame_between(start, start + 0.1) is None
    assert time.monotonic() - start < 0.5


class _FixedGrabber:
    """Returns the given images in turn; None means the camera gave nothing in time."""

    def __init__(self, images):
        self._images = list(images)

    def frame_between(self, earliest, latest):
        return self._images.pop(0)

    def close(self):
        pass


def test_each_trigger_gets_exactly_one_answer_with_its_seq_over_tcp(taught):  # noqa: F811
    scene, _, reader = taught
    blank = np.full((600, 600, 3), 30, np.uint8)
    grabber = _FixedGrabber([scene, None, blank, scene])
    server = None
    service = TriggerService(grabber, reader, lambda line: server.send(line)).start()
    server = ResultServer("127.0.0.1", 0, on_line=service.on_line).start()
    try:
        with socket.create_connection(server.address, timeout=10) as client:
            for seq in (11, 12, 13, 14):
                client.sendall(f"TRIGGER;Seq={seq}\n".encode())
            client.sendall(b"HELLO\n")  # not a trigger: no answer
            replies = client.makefile("rb")
            lines = [_fields(replies.readline()) for _ in range(4)]
            client.settimeout(0.5)
            with pytest.raises((TimeoutError, socket.timeout)):
                replies.readline()
    finally:
        server.close()
        service.close()

    assert [line["Seq"] for line in lines] == ["11", "12", "13", "14"]
    assert [line["Img"] for line in lines] == ["1", "2", "3", "4"]
    assert lines[0]["OCR"] == DIGITS and float(lines[0]["Score"]) > 90
    assert lines[1] == {"OCR": "", "Score": "0", "Count": "0", "Img": "2", "Seq": "12"}  # no image in time
    assert (lines[2]["OCR"], lines[2]["Count"]) == ("", "0")                         # no label in the image
    assert lines[3]["OCR"] == DIGITS


def test_the_trigger_time_is_taken_when_the_line_arrives_not_when_the_reader_is_free(taught):  # noqa: F811
    _, _, reader = taught
    asked = []

    class _Recording:
        def frame_between(self, earliest, latest):
            asked.append((earliest, latest))
            return None

        def close(self):
            pass

    clock = _Clock()
    service = TriggerService(_Recording(), reader, lambda line: True, latency=0.04, window=0.1, clock=clock)
    service.on_line("TRIGGER;Seq=1")
    clock.now = 100.5
    service.on_line("TRIGGER;Seq=2")
    service.start()
    service.close()
    assert asked == [pytest.approx((100.04, 100.14)), pytest.approx((100.54, 100.64))]


class _BrokenReader:
    def read(self, image, extra=None):
        raise RuntimeError("the OCR engine failed")


def test_a_picture_that_cannot_be_read_is_a_no_read_and_the_next_one_is_still_read(taught):  # noqa: F811
    scene, _, reader = taught
    sent = []
    service = TriggerService(_FixedGrabber([scene]), _BrokenReader(), sent.append).start()
    try:
        service.on_line("TRIGGER;Seq=21")
        deadline = time.monotonic() + 10
        while not sent and time.monotonic() < deadline:
            time.sleep(0.01)
    finally:
        service.close()
    assert _fields(sent[0]) == {"OCR": "", "Score": "0", "Count": "0", "Img": "1", "Seq": "21",
                                "Check": "FAIL: read error (RuntimeError)"}
