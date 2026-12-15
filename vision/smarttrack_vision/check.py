"""Camera check: plug in any camera and find out what it can do.

Reports what the camera says about itself (resolution, frames per second,
exposure) and, with a taught layout, how well it reads labels held in front of
it. Nothing is saved and nothing is sent to Smart Track.
"""

from __future__ import annotations

import statistics
import time
from collections import Counter
from collections.abc import Iterable
from dataclasses import dataclass, field

import cv2
import numpy as np

from .reader import DigitReader


@dataclass
class CameraFacts:
    index: int
    width: int
    height: int
    frames_per_second: float
    exposure_ms: float | None      # None when the driver does not say
    exposure_settable: bool


@dataclass
class ReadingStats:
    frames: int = 0
    read: int = 0
    no_read: int = 0
    milliseconds: list[float] = field(default_factory=list)
    texts: Counter = field(default_factory=Counter)

    @property
    def read_rate(self) -> float:
        return self.read / self.frames if self.frames else 0.0

    @property
    def median_ms(self) -> float:
        return statistics.median(self.milliseconds) if self.milliseconds else 0.0


def list_cameras(max_index: int = 6) -> list[tuple[int, int, int]]:
    """(index, width, height) of every camera Windows can open."""
    found = []
    for index in range(max_index):
        capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
        try:
            if capture.isOpened():
                ok, image = capture.read()
                if ok:
                    found.append((index, image.shape[1], image.shape[0]))
        finally:
            capture.release()
    return found


def _exposure_ms(value: float) -> float | None:
    # DirectShow reports exposure as log2(seconds): -6 means 1/64 s.
    return 2.0 ** value * 1000 if -16 <= value <= 0 else None


def probe(index: int, seconds: float = 2.0) -> CameraFacts:
    capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
    if not capture.isOpened():
        raise RuntimeError(f"camera {index} could not be opened")
    try:
        # ask for the largest common size; the driver keeps what it supports
        capture.set(cv2.CAP_PROP_FRAME_WIDTH, 1920)
        capture.set(cv2.CAP_PROP_FRAME_HEIGHT, 1080)
        ok, image = capture.read()
        if not ok:
            raise RuntimeError(f"camera {index} sends no images")
        count, start = 0, time.perf_counter()
        while time.perf_counter() - start < seconds:
            if capture.read()[0]:
                count += 1
        fps = count / (time.perf_counter() - start)
        exposure = _exposure_ms(capture.get(cv2.CAP_PROP_EXPOSURE))
        before = capture.get(cv2.CAP_PROP_EXPOSURE)
        capture.set(cv2.CAP_PROP_AUTO_EXPOSURE, 0.25)  # manual, where the driver allows it
        settable = capture.set(cv2.CAP_PROP_EXPOSURE, -8) and capture.get(cv2.CAP_PROP_EXPOSURE) != before
        capture.set(cv2.CAP_PROP_AUTO_EXPOSURE, 0.75)  # back to automatic
        return CameraFacts(index, image.shape[1], image.shape[0], round(fps, 1), exposure, settable)
    finally:
        capture.release()


def measure_reading(images: Iterable[np.ndarray], reader: DigitReader, seconds: float) -> ReadingStats:
    """Reads every image for ``seconds`` and counts the outcome."""
    stats, end = ReadingStats(), time.monotonic() + seconds
    for image in images:
        report = reader.read(image)
        stats.frames += 1
        stats.milliseconds.append(report.milliseconds)
        if report.result.is_no_read:
            stats.no_read += 1
        else:
            stats.read += 1
            stats.texts[report.result.text] += 1
        if time.monotonic() >= end:
            break
    return stats


def verdict(facts: CameraFacts, stats: ReadingStats | None) -> list[str]:
    """Plain conclusions for the operator."""
    lines = []
    if facts.frames_per_second < 10:
        lines.append(f"Only {facts.frames_per_second} images a second: too slow for 3 bottles a second.")
    else:
        lines.append(f"{facts.frames_per_second} images a second: enough for 3 bottles a second.")
    if facts.exposure_ms is not None and facts.exposure_ms > 2:
        lines.append(f"Exposure about {facts.exposure_ms:.1f} ms: bottles must stop under the camera (moving labels blur).")
    elif facts.exposure_ms is None:
        lines.append("The camera does not report its exposure: use it only where bottles stop under it.")
    if not facts.exposure_settable:
        lines.append("Exposure cannot be set by software: the image depends on the camera's automatic exposure.")
    if stats is not None and stats.frames:
        lines.append(f"Read {stats.read} of {stats.frames} images ({stats.read_rate:.0%}), median {stats.median_ms:.0f} ms.")
        if len(stats.texts) > 1:
            lines.append(f"WARNING: different numbers read from the same label: {dict(stats.texts)}")
        if stats.median_ms > 250:
            lines.append("Reading takes too long for 3 bottles a second (333 ms each).")
    return lines
