"""Picklist CSV and carton barcode rules (pure, no database)."""
import pytest

from app.domain.sap_mapping import (
    MAX_ROWS,
    MappingRow,
    PicklistError,
    parse_carton_barcode,
    parse_picklist,
)

HEADER = "SAP,DN NUMBER,CUSTOMER\r\n"


def _refused(content: bytes) -> PicklistError:
    with pytest.raises(PicklistError) as exc:
        parse_picklist(content)
    return exc.value


def test_valid_file_with_quoted_customer() -> None:
    rows = parse_picklist((HEADER + '113301,S26082000008,HIGH N LUBRICANT SDN BHD\r\n'
                           '113322, S1 ,"A, B & C"\r\n').encode())
    assert rows == [MappingRow("113301", "S26082000008", "HIGH N LUBRICANT SDN BHD"),
                    MappingRow("113322", "S1", "A, B & C")]


def test_bom_and_header_case_and_spaces() -> None:
    rows = parse_picklist(("﻿ sap , dn number,Customer\n113301,D1,C1\n").encode())
    assert rows == [MappingRow("113301", "D1", "C1")]


@pytest.mark.parametrize("header", ["SAP,DN,CUSTOMER", "DN NUMBER,SAP,CUSTOMER", "SAP,DN NUMBER,CUSTOMER,BATCH"])
def test_wrong_header(header: str) -> None:
    error = _refused((header + "\n113301,D1,C1\n").encode())
    assert error.code == "bad_header" and error.line == 1
    # Without a header the first non-blank line is read as one.
    assert _refused(b"\n113301,D1,C1\n").line == 2


@pytest.mark.parametrize("sap", ["11330", "1133011", "11330A", "１１３３０１", ""])
def test_sap_code_must_be_six_digits(sap: str) -> None:
    error = _refused((HEADER + f"113300,D0,C0\n{sap},D1,C1\n").encode())
    assert error.code == "bad_sap_code" and error.line == 3


def test_conflicting_duplicate_refuses_the_file() -> None:
    error = _refused((HEADER + "113301,D1,C1\n113302,D2,C2\n113301,D9,C1\n").encode())
    assert error.code == "conflicting_sap_code" and error.line == 4


def test_identical_duplicate_counts_once() -> None:
    assert parse_picklist((HEADER + "113301,D1,C1\n113301, D1 ,C1\n").encode()) == [MappingRow("113301", "D1", "C1")]


def test_blank_lines_are_skipped() -> None:
    rows = parse_picklist(("\n" + HEADER + "\n113301,D1,C1\n  ,  ,  \n\n113302,D2,C2\n").encode())
    assert [row.sap_code for row in rows] == ["113301", "113302"]


def test_row_limit() -> None:
    body = "".join(f"{100000 + i},D,C\n" for i in range(MAX_ROWS))
    assert len(parse_picklist((HEADER + body).encode())) == MAX_ROWS
    error = _refused((HEADER + body + "999999,D,C\n").encode())
    assert error.code == "too_many_rows"


@pytest.mark.parametrize(("content", "code"), [
    ("SAP,DN NUMBER,CUSTOMER\n113301,D1\n".encode(), "bad_column_count"),
    ("SAP,DN NUMBER,CUSTOMER\n113301,,C1\n".encode(), "bad_dn_number"),
    ("SAP,DN NUMBER,CUSTOMER\n113301,D1,C\x07\n".encode(), "bad_customer"),
    ("SAP,DN NUMBER,CUSTOMER\n113301,D1,Caf\xe9\n".encode("latin-1"), "not_utf8"),
    ("SAP,DN NUMBER,CUSTOMER\n".encode(), "no_rows"),
])
def test_other_refusals(content: bytes, code: str) -> None:
    assert _refused(content).code == code


def test_values_are_nfc_normalised() -> None:
    rows = parse_picklist((HEADER + "113301,D1,Café\n").encode())
    assert rows[0].customer == "Café"


def test_carton_barcode() -> None:
    carton = parse_carton_barcode("11332211139066892629")
    assert (carton.sap_code, carton.batch_code, carton.extra) == ("113322", "1113906", "6892629")
    for value in ("3374650421858", "1133221113906689262", "113322111390668926290", "1133221113906689262A"):
        assert parse_carton_barcode(value) is None
