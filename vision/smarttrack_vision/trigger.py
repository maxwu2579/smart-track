"""Trigger mode: one bottle in position, one picture, one result.

The PLC tells Smart Track that a bottle has stopped under the camera (an M bit
it already reads through MX Component). Smart Track sends one command line on
the camera connection:

    TRIGGER;Seq=<n>\\n        (Seq: digits, optional)

and gets exactly one result line back, with the same Seq:

    OCR=417017;Score=99.75;Count=6;Img=12;Seq=<n>\\n
    OCR=;Score=0;Count=0;Img=13;Seq=<n>\\n          (no read: no picture, no label, unreadable)

So every bottle that stopped gives one result, and a bottle the camera could not
read is a no-read that Smart Track can reject. No bottle is read twice.

The picture must be taken while the bottle stands still. A webcam sends images
all the time, some time after it took them; the grabber keeps the last second
of them with the time each arrived, and a trigger is served with the first image
that arrived at least ``latency`` after it, and no later than ``latency +
window``. Reading the previous bottle does not make the next picture late: the
picture is chosen by time, not by when the reader is free.
"""

from __future__ import annotations

import logging
import queue
import re
import threading
import time
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import cv2
import numpy as np

from .reader import DigitReader, ReadReport, read_safely
from .result_line import ReadResult, safe_line
from .sources import IMAGE_SUFFIXES, read_image

log = logging.getLogger(__name__)

_TRIGGER = re.compile(r"^TRIGGER(?:;Seq=(\d{1,18}))?$", re.IGNORECASE)


def parse_trigger(line: str) -> str | None:
    """The Seq of a trigger line ("" when it has none). None when the line is not a trigger."""
    match = _TRIGGER.match(line.strip())
    if match is None:
        return None
    return match.group(1) or ""


class Grabber(Protocol):
    def frame_between(self, earliest: float, latest: float) -> np.ndarray | None:
        """The first image that arrived in [earliest, latest] (monotonic seconds); waits until ``latest`` at most."""

    def close(self) -> None: ...


class FrameHistory:
    """The last images of a camera with the time each arrived."""

    def __init__(self, keep: int = 90, clock: Callable[[], float] = time.monotonic):
        self._frames: deque[tuple[float, np.ndarray]] = deque(maxlen=keep)
        self._clock = clock
        self._changed = threading.Condition()

    def add(self, image: np.ndarray, at: float | None = None) -> None:
        with self._changed:
            self._frames.append((self._clock() if at is None else at, image))
            self._changed.notify_all()

    def frame_between(self, earliest: float, latest: float) -> np.ndarray | None:
        with self._changed:
            while True:
                for at, image in self._frames:
                    if at > latest:
                        return None  # the right moment has passed and no image arrived in it
                    if at >= earliest:
                        return image
                wait = latest - self._clock()
                if wait <= 0:
                    return None
                self._changed.wait(wait)


class WebcamGrabber:
    """A USB camera read all the time, so a trigger always finds a fresh image."""

    def __init__(self, index: int = 0, width: int = 1920, height: int = 1080):
        self._capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
        if not self._capture.isOpened():
            raise RuntimeError(f"camera {index} could not be opened")
        self._capture.set(cv2.CAP_PROP_FRAME_WIDTH, width)
        self._capture.set(cv2.CAP_PROP_FRAME_HEIGHT, height)
        self._capture.set(cv2.CAP_PROP_BUFFERSIZE, 1)  # fewer old images queued in the driver, where it allows
        self.history = FrameHistory()
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, name="webcam", daemon=True)
        self._thread.start()

    def _run(self) -> None:
        while not self._stop.is_set():
            ok, image = self._capture.read()
            if not ok:
                log.error("The camera stopped sending images")
                return
            self.history.add(image)

    def frame_between(self, earliest: float, latest: float) -> np.ndarray | None:
        return self.history.frame_between(earliest, latest)

    def close(self) -> None:
        self._stop.set()
        self._thread.join(timeout=2)
        self._capture.release()


class FolderGrabber:
    """A pretend camera for tests: each trigger gets the next photo of the folder, round and round."""

    def __init__(self, folder: Path):
        self._paths = sorted(p for p in folder.iterdir() if p.suffix.lower() in IMAGE_SUFFIXES)
        if not self._paths:
            raise FileNotFoundError(f"no images in {folder}")
        self._next = 0

    def frame_between(self, earliest: float, latest: float) -> np.ndarray | None:
        path = self._paths[self._next % len(self._paths)]
        self._next += 1
        return read_image(path)

    def close(self) -> None:
        pass


@dataclass(frozen=True)
class TriggerOutcome:
    seq: str
    number: int
    report: ReadReport
    line: bytes
    sent: bool
    image: np.ndarray | None


class TriggerService:
    """Turns each trigger line into exactly one result line, in the order the triggers came."""

    def __init__(self, grabber: Grabber, reader: DigitReader, send: Callable[[bytes], bool], *,
                 latency: float = 0.0, window: float = 0.15,
                 on_result: Callable[[TriggerOutcome], None] | None = None,
                 clock: Callable[[], float] = time.monotonic):
        self._grabber = grabber
        self._reader = reader
        self._send = send
        self._latency = latency
        self._window = window
        self._on_result = on_result
        self._clock = clock
        self._number = 0
        self._queue: queue.Queue[tuple[str, float] | None] = queue.Queue()
        self._thread = threading.Thread(target=self._work, name="trigger", daemon=True)

    def start(self) -> "TriggerService":
        self._thread.start()
        return self

    def on_line(self, line: str) -> None:
        """Called by the server for each line from Smart Track. The time is taken first, before anything waits."""
        at = self._clock()
        seq = parse_trigger(line)
        if seq is None:
            log.warning("Not a trigger, ignored: %r", line[:80])
            return
        self._queue.put((seq, at))

    def _work(self) -> None:
        while (item := self._queue.get()) is not None:
            seq, at = item
            try:
                self._serve(seq, at)
            except Exception:  # one bad bottle must not stop the line
                log.exception("Trigger Seq=%s failed", seq)

    def _serve(self, seq: str, at: float) -> None:
        self._number += 1
        extra = {"Img": str(self._number)}
        if seq:
            extra["Seq"] = seq
        earliest = at + self._latency
        image = self._grabber.frame_between(earliest, earliest + self._window)
        if image is None:
            report = ReadReport(ReadResult.no_read(extra), "", "no_image_in_time", 0.0)
        else:
            report = read_safely(self._reader, image, extra)
        line, fitted = safe_line(report.result)
        if fitted:
            log.warning("Seq=%s Img=%d %s", seq or "-", self._number, fitted)
        sent = self._send(line)
        outcome = TriggerOutcome(seq, self._number, report, line, sent, image)
        log.info("Seq=%s Img=%d %s %s %.1f ms%s", seq or "-", self._number, report.reason,
                 line.decode().strip(), report.milliseconds, "" if sent else "  (not sent: Smart Track not connected)")
        if self._on_result is not None:
            self._on_result(outcome)

    def close(self) -> None:
        self._queue.put(None)
        self._thread.join(timeout=5)
