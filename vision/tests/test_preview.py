import cv2
import numpy as np

from smarttrack_vision.cli import save_preview


def _number_smart_track_reads(name: str) -> int | None:
    """ImageNumberMatcher.FileNumber: the digits at the end of the name without extension."""
    stem = name.rsplit(".", 1)[0]
    digits = len(stem) - len(stem.rstrip("0123456789"))
    return int(stem[-digits:]) if digits else None


def test_the_preview_is_a_complete_jpeg_named_by_its_image_number(tmp_path):
    image = np.full((120, 160, 3), 200, np.uint8)
    path = save_preview(image, tmp_path, 42)
    data = path.read_bytes()
    assert path.name == "usb_im_42.jpg"
    assert _number_smart_track_reads(path.name) == 42
    assert data[:2] == b"\xff\xd8" and data[-2:] == b"\xff\xd9"  # what ImageFileCheck accepts
    assert cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR).shape == (120, 160, 3)
    assert [p.name for p in tmp_path.iterdir()] == ["usb_im_42.jpg"]  # no temporary file left
