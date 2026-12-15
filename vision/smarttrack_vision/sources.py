"""Where images come from. Everything after this module is the same for every source,
so moving from photos to a webcam to an industrial camera changes only the source.
"""

from __future__ import annotations

import time
from collections.abc import Iterator
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

IMAGE_SUFFIXES = {".jpg", ".jpeg", ".png", ".bmp"}


@dataclass
class Frame:
    number: int                 # the image number sent to Smart Track as Img=<number>
    image: np.ndarray
    name: str                   # file name, or "camera"
    expected: str | None = None  # the right answer, when known (photo tests)


def expected_from_name(path: Path) -> str | None:
    """A test photo named after its number ("417017.jpg", "417017_glare.jpg") carries the right answer."""
    head = path.stem.split("_")[0]
    return head if head.isdigit() else None


def read_image(path: Path) -> np.ndarray | None:
    # imdecode, not imread: imread cannot open paths with Chinese characters on Windows.
    data = np.fromfile(str(path), dtype=np.uint8)
    return cv2.imdecode(data, cv2.IMREAD_COLOR) if data.size else None


def folder_frames(folder: Path, per_second: float = 0.0, repeat: bool = False) -> Iterator[Frame]:
    """The photos of a folder in name order, as a pretend camera.

    ``per_second`` > 0 paces them like a production line (e.g. 3 bottles a second).
    """
    paths = sorted(p for p in folder.iterdir() if p.suffix.lower() in IMAGE_SUFFIXES)
    if not paths:
        raise FileNotFoundError(f"no images in {folder}")
    number = 0
    next_at = time.monotonic()
    while True:
        for path in paths:
            image = read_image(path)
            if image is None:
                continue
            if per_second > 0:
                next_at += 1.0 / per_second
                time.sleep(max(0.0, next_at - time.monotonic()))
            number += 1
            yield Frame(number, image, path.name, expected_from_name(path))
        if not repeat:
            return


def webcam_frames(index: int = 0, per_second: float = 3.0) -> Iterator[Frame]:
    """A USB or built-in webcam, sampled ``per_second`` times. For desk tests only:
    a webcam's exposure is too long for labels moving on a conveyor."""
    capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
    if not capture.isOpened():
        raise RuntimeError(f"camera {index} could not be opened")
    try:
        number = 0
        next_at = time.monotonic()
        while True:
            ok, image = capture.read()  # keeps the stream flowing between samples
            if not ok:
                raise RuntimeError("the camera stopped sending images")
            if time.monotonic() < next_at:
                continue
            next_at += 1.0 / per_second
            number += 1
            yield Frame(number, image, "camera")
    finally:
        capture.release()
