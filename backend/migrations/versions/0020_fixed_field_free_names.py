"""Free fixed-field names (owner decision 2026-12-04).

A fixed field name is free text: 1 to 64 characters, NFC, no space at either end, no control character. Spaces inside,
digits first, symbols and Chinese punctuation are allowed, and the scan column names are no longer reserved. The
application rule (app.domain.custom_fields) is the stricter one (it also refuses format and other invisible
characters); these checks keep the database from holding a name it could never have accepted. Camera names in the
Batch catalogue keep their rule.

Revision ID: 0020
Revises: 0019
"""
from alembic import op

revision = "0020"
down_revision = "0019"
branch_labels = None
depends_on = None

_CAMERA = "^[A-Za-z][A-Za-z0-9_.-]{0,63}$"
# 0010's fixed rule, restored by downgrade.
_OLD_FIXED = "^[A-Za-z㐀-䶿一-鿿][A-Za-z0-9_.㐀-䶿一-鿿-]{0,31}$"
_RESERVED = ("name_key NOT IN ('timestamp', 'captured', 'factory', 'product', 'batch', 'barcode',"
             " 'ocr', 'score', 'count', 'result', 'reasons')")


def _free(column: str) -> str:
    return (f"char_length({column}) BETWEEN 1 AND 64 AND {column} IS NFC NORMALIZED"
            f" AND ({column} COLLATE \"C\") !~ '[\\u0001-\\u001f\\u007f-\\u009f]'"
            f" AND ({column} COLLATE \"C\") !~ '^[[:space:]]|[[:space:]]$'")


def _old(column: str) -> str:
    return f"({column} COLLATE \"C\") ~ '{_OLD_FIXED}' AND {column} IS NFC NORMALIZED"


def _replace(table: str, constraint: str, condition: str) -> None:
    name = op.f(f"ck_{table}_{constraint}")
    op.drop_constraint(name, table, type_="check")
    op.create_check_constraint(name, table, condition)


def upgrade() -> None:
    for table in ("custom_fields", "custom_field_versions"):
        _replace(table, "name_syntax", _free("name"))
        op.drop_constraint(op.f(f"ck_{table}_name_not_reserved"), table, type_="check")
    _replace("batch_field_catalog", "display_name_syntax",
             f"(source = 'CAMERA' AND (display_name COLLATE \"C\") ~ '{_CAMERA}') OR "
             f"(source = 'FIXED' AND {_free('display_name')})")


def downgrade() -> None:
    # Only when every stored name also meets the 0010 rule; otherwise nothing is changed.
    op.execute(f"""
        DO $$ BEGIN
          IF EXISTS (SELECT 1 FROM custom_fields WHERE NOT ({_old('name')}) OR NOT ({_RESERVED}))
          OR EXISTS (SELECT 1 FROM custom_field_versions WHERE NOT ({_old('name')}) OR NOT ({_RESERVED}))
          OR EXISTS (SELECT 1 FROM batch_field_catalog WHERE source = 'FIXED' AND NOT ({_old('display_name')})) THEN
            RAISE EXCEPTION 'fixed field names outside the 0010 rule exist; downgrade refused';
          END IF;
        END $$;
    """)
    for table in ("custom_fields", "custom_field_versions"):
        _replace(table, "name_syntax", _old("name"))
        op.create_check_constraint(op.f(f"ck_{table}_name_not_reserved"), table, _RESERVED)
    _replace("batch_field_catalog", "display_name_syntax",
             f"(source = 'CAMERA' AND (display_name COLLATE \"C\") ~ '{_CAMERA}') OR "
             f"(source = 'FIXED' AND {_old('display_name')})")
