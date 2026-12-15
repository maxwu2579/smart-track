import pytest

from smarttrack_vision.result_line import ReadResult, format_line


def test_a_reading_is_sent_in_the_sick_format():
    line = format_line(ReadResult("417017", 99.75, {"Img": "12"}))
    assert line == b"OCR=417017;Score=99.75;Count=6;Img=12\n"


def test_count_follows_the_length_of_the_text():
    assert format_line(ReadResult("4170172301", 98.0)) == b"OCR=4170172301;Score=98;Count=10\n"


def test_a_no_read_is_an_empty_ocr_never_a_literal():
    assert format_line(ReadResult.no_read({"Img": "3"})) == b"OCR=;Score=0;Count=0;Img=3\n"


def test_leading_zeros_are_kept():
    assert format_line(ReadResult("007120", 91.5)).startswith(b"OCR=007120;")


@pytest.mark.parametrize("text", ["41;017", "4170\n17", "41\r017", "41\x00017"])
def test_text_that_would_break_the_line_is_refused(text):
    with pytest.raises(ValueError):
        format_line(ReadResult(text, 90.0))


@pytest.mark.parametrize("name", ["OCR", "score", "Count", "1Img", "Im g", ""])
def test_extra_fields_cannot_use_core_or_invalid_names(name):
    with pytest.raises(ValueError):
        format_line(ReadResult("1", 90.0, {name: "x"}))


@pytest.mark.parametrize("score", [-1.0, 100.01])
def test_score_stays_between_0_and_100(score):
    with pytest.raises(ValueError):
        format_line(ReadResult("1", score))
