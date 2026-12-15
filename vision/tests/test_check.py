from collections import Counter

from smarttrack_vision.check import CameraFacts, ReadingStats, _exposure_ms, verdict


def _facts(fps=30.0, exposure=33.3, settable=False):
    return CameraFacts(0, 1280, 720, fps, exposure, settable)


def test_directshow_exposure_is_log2_seconds():
    assert _exposure_ms(-6) == 1000 / 64
    assert _exposure_ms(5) is None  # not a DirectShow value: unknown


def test_a_webcam_is_for_bottles_that_stop():
    lines = verdict(_facts(exposure=33.3), None)
    assert any("must stop" in line for line in lines)
    assert any("enough for 3 bottles" in line for line in lines)


def test_too_few_images_a_second_is_reported():
    assert any("too slow" in line for line in verdict(_facts(fps=5.0), None))


def test_two_different_numbers_from_one_label_is_a_warning():
    stats = ReadingStats(frames=10, read=10, milliseconds=[40.0] * 10, texts=Counter({"417017": 9, "417011": 1}))
    assert any("WARNING" in line for line in verdict(_facts(), stats))


def test_slow_reading_is_reported():
    stats = ReadingStats(frames=4, read=4, milliseconds=[300.0] * 4, texts=Counter({"1": 4}))
    assert any("too long" in line for line in verdict(_facts(), stats))
