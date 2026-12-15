"""Finds the row of digits on a label and returns it upright.

Two anchors:

* ``qr`` - the label's QR code is found (not decoded) and the digit row is
  taken at a fixed place in the QR code's own frame, taught once from a sample
  image. The QR code fixes position, scale and rotation, so the label may turn.
* ``fixed`` - the digit row is a fixed rectangle of the image, for a camera
  that sees every label at the same place.
"""

from __future__ import annotations

import json
from dataclasses import asdict, dataclass
from pathlib import Path

import cv2
import numpy as np

OUTPUT_HEIGHT = 48  # what the text recogniser works at


@dataclass
class LabelLayout:
    anchor: str  # "qr" or "fixed"
    # "qr": the four corners (TL, TR, BR, BL) of the digit row in the QR frame,
    #       where the QR code spans (0,0)-(1,1). "fixed": the same in image pixels.
    corners: list[list[float]]

    def save(self, path: Path) -> None:
        path.write_text(json.dumps(asdict(self), indent=2), encoding="utf-8")

    @staticmethod
    def load(path: Path) -> "LabelLayout":
        data = json.loads(path.read_text(encoding="utf-8"))
        layout = LabelLayout(data["anchor"], [[float(x), float(y)] for x, y in data["corners"]])
        if layout.anchor not in ("qr", "fixed") or len(layout.corners) != 4:
            raise ValueError(f"{path}: not a label layout")
        return layout


_UNIT_SQUARE = np.float32([[0, 0], [1, 0], [1, 1], [0, 1]])
# Both detectors give the corners in the QR code's own order. Each misses some
# images at some scales, so a fast attempt is followed by slower ones.
_CLASSIC = cv2.QRCodeDetector()
_ARUCO = cv2.QRCodeDetectorAruco()


def _gray(image: np.ndarray) -> np.ndarray:
    return image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)


def find_qr(image: np.ndarray, work_width: int = 960) -> np.ndarray | None:
    """The QR code's corners in its own order (TL, TR, BR, BL), or None.

    The first attempt runs on a copy no wider than ``work_width`` for speed.
    """
    gray = _gray(image)
    scale = min(1.0, work_width / gray.shape[1])
    attempts = [(_CLASSIC, scale), (_ARUCO, 1.0), (_CLASSIC, 1.0)] if scale < 1 else [(_CLASSIC, 1.0), (_ARUCO, 1.0)]
    for detector, s in attempts:
        im = cv2.resize(gray, None, fx=s, fy=s, interpolation=cv2.INTER_AREA) if s < 1 else gray
        found, points = detector.detect(im)
        if found and points is not None:
            corners = (points.reshape(4, 2) / s).astype(np.float32)
            if is_plausible_square(corners):
                return corners
    return None


def is_plausible_square(corners: np.ndarray, max_side_ratio: float = 1.3) -> bool:
    """A detection is kept only if it looks like a QR code seen roughly from above:
    convex, four sides of similar length. Detectors sometimes return a wrong quad."""
    if not cv2.isContourConvex(corners.reshape(-1, 1, 2)):
        return False
    sides = [float(np.linalg.norm(corners[(i + 1) % 4] - corners[i])) for i in range(4)]
    return min(sides) >= 10 and max(sides) / min(sides) <= max_side_ratio


def teach(image: np.ndarray, digit_box: tuple[int, int, int, int]) -> LabelLayout:
    """A ``qr`` layout from a sample image and the digit row's box (x, y, w, h) in it.

    The box is drawn upright in the sample image, so the sample's digits must be
    horizontal and readable.
    """
    qr = find_qr(image)
    if qr is None:
        raise ValueError("no QR code found in the sample image")
    x, y, w, h = digit_box
    box = np.float32([[x, y], [x + w, y], [x + w, y + h], [x, y + h]]).reshape(-1, 1, 2)
    to_qr = cv2.getPerspectiveTransform(qr, _UNIT_SQUARE)
    corners = cv2.perspectiveTransform(box, to_qr).reshape(4, 2)
    return LabelLayout("qr", corners.round(4).tolist())


def fixed_layout(digit_box: tuple[int, int, int, int]) -> LabelLayout:
    x, y, w, h = digit_box
    return LabelLayout("fixed", [[x, y], [x + w, y], [x + w, y + h], [x, y + h]])


def extract_digits(image: np.ndarray, layout: LabelLayout) -> np.ndarray | None:
    """The digit row, upright, ``OUTPUT_HEIGHT`` pixels high; None when the anchor is not found."""
    corners = np.float32(layout.corners)
    if layout.anchor == "qr":
        qr = find_qr(image)
        if qr is None:
            return None
        to_image = cv2.getPerspectiveTransform(_UNIT_SQUARE, qr)
        corners = cv2.perspectiveTransform(corners.reshape(-1, 1, 2), to_image).reshape(4, 2)
    width = float(np.linalg.norm(corners[1] - corners[0]))
    height = float(np.linalg.norm(corners[3] - corners[0]))
    if width < 4 or height < 4:
        return None
    out_w = max(8, round(OUTPUT_HEIGHT * width / height))
    target = np.float32([[0, 0], [out_w, 0], [out_w, OUTPUT_HEIGHT], [0, OUTPUT_HEIGHT]])
    warp = cv2.getPerspectiveTransform(corners, target)
    return cv2.warpPerspective(image, warp, (out_w, OUTPUT_HEIGHT), flags=cv2.INTER_CUBIC,
                               borderMode=cv2.BORDER_REPLICATE)
