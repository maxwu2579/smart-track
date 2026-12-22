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


def test_a_line_too_long_still_goes_out_shorter_never_not_at_all():
    from smarttrack_vision.result_line import safe_line

    ok = ReadResult("417017", 99.0, {"Img": "1"})
    assert safe_line(ok) == (format_line(ok), "")

    many = {f"Code_{i}": "码" * 240 for i in range(6)} | {f"Code_{i}.Info": "len 200, 4.1 px/module, 0 deg" for i in range(6)}
    line, done = safe_line(ReadResult("417017", 99.0, {"Img": "7", **many}))
    assert line.startswith(b"OCR=417017;Score=99;Count=6;Img=7;") and len(line) <= 4097
    assert b".Info" not in line and "cut to 64" in done

    names = {f"F{i}": "x" * 256 for i in range(40)} | {"Img": "8", "Seq": "3"}
    line, done = safe_line(ReadResult("417017", 99.0, names))
    assert line.startswith(b"OCR=417017") and len(line) <= 4097

    bad = ReadResult("41;7", 99.0, {"Img": "9", "Seq": "4"})
    line, done = safe_line(bad)
    assert line == b"OCR=;Score=0;Count=0;Img=9;Seq=4;Check=FAIL: result not sendable\n" and "no-read" in done
