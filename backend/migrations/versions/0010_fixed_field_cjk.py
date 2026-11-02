"""Allow NFC Chinese characters in fixed-field names.

Revision ID: 0010
Revises: 0009
"""
from alembic import op

revision = "0010"
down_revision = "0009"
branch_labels = None
depends_on = None

_OLD = "^[A-Za-z][A-Za-z0-9_.-]{0,63}$"
_FIXED = "^[A-Za-z\u3400-\u4dbf\u4e00-\u9fff][A-Za-z0-9_.\u3400-\u4dbf\u4e00-\u9fff-]{0,31}$"


def _syntax(column: str, pattern: str) -> str:
    return f"({column} COLLATE \"C\") ~ '{pattern}'"


def _replace(table: str, constraint: str, condition: str) -> None:
    name = op.f(f"ck_{table}_{constraint}")
    op.drop_constraint(name, table, type_="check")
    op.create_check_constraint(name, table, condition)


def upgrade() -> None:
    for table in ("custom_fields", "custom_field_versions"):
        _replace(table, "name_syntax", f"{_syntax('name', _FIXED)} AND name IS NFC NORMALIZED")
    _replace("batch_field_catalog", "display_name_syntax",
             f"(source = 'CAMERA' AND {_syntax('display_name', _OLD)}) OR "
             f"(source = 'FIXED' AND {_syntax('display_name', _FIXED)} AND display_name IS NFC NORMALIZED)")


def downgrade() -> None:
    # All history versions and catalog entries must also be representable by 0009.
    op.execute(f"""
        DO $$ BEGIN
          IF EXISTS (SELECT 1 FROM custom_fields WHERE NOT ({_syntax('name', _OLD)}))
          OR EXISTS (SELECT 1 FROM custom_field_versions WHERE NOT ({_syntax('name', _OLD)}))
          OR EXISTS (SELECT 1 FROM batch_field_catalog WHERE source = 'FIXED' AND NOT ({_syntax('display_name', _OLD)}))
          THEN RAISE EXCEPTION 'Cannot downgrade 0010: fixed field names do not satisfy the 0009 ASCII rule' USING ERRCODE = 'P0010';
          END IF;
        END $$
    """)
    for table in ("custom_fields", "custom_field_versions"):
        _replace(table, "name_syntax", _syntax("name", _OLD))
    _replace("batch_field_catalog", "display_name_syntax", _syntax("display_name", _OLD))
