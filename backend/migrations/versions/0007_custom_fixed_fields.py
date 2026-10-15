"""Operator fixed fields and their per-scan snapshot (Phase 1.1G-M2).

- `custom_fields`: one row per fixed field with its current state. Scoped to a
  Factory, a Product or a Batch of that Factory (composite foreign keys). Name
  identity is the M1 rule: every name column COLLATE "C", `name_key` checked to
  be `lower(name COLLATE "C")`. Among enabled fields a name is unique per
  target (partial unique index). Never deleted.
- `custom_field_versions`: every state of a field, append-only.
- `scan_history.fixed_fields`: a nullable JSONB array, the snapshot of the
  fields in force for the scan. Existing rows keep NULL; nothing is back-filled.

No column is ever added per field name. No other table is changed; revision
0006 is not modified.

Downgrading drops the two tables and the snapshot column WITH THEIR CONTENT.

Revision ID: 0007
Revises: 0006
Create Date: 2026-10-15
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op
from sqlalchemy.dialects import postgresql

revision: str = "0007"
down_revision: str | Sequence[str] | None = "0006"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None

_NAME_CHECKS = (
    ("(name COLLATE \"C\") ~ '^[A-Za-z][A-Za-z0-9_.-]{0,63}$'", "name_syntax"),
    ('name_key = lower(name COLLATE "C")', "name_key_folded"),
    (
        "name_key NOT IN ('timestamp', 'captured', 'factory', 'product', 'batch', 'barcode',"
        " 'ocr', 'score', 'count', 'result', 'reasons')",
        "name_not_reserved",
    ),
    (
        "char_length(value) BETWEEN 1 AND 256 AND (value COLLATE \"C\") !~ '[\\u0001-\\u001f\\u007f-\\u009f]'",
        "value_text",
    ),
    ("version_number >= 1", "version_number_positive"),
)


def _created_at() -> sa.Column:  # type: ignore[type-arg]
    return sa.Column(
        "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
    )


def _checks(table: str) -> list[sa.CheckConstraint]:
    return [sa.CheckConstraint(sql, name=op.f(f"ck_{table}_{name}")) for sql, name in _NAME_CHECKS]


def upgrade() -> None:
    op.create_table(
        "custom_fields",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("factory_id", sa.Uuid(), nullable=False),
        sa.Column("scope", sa.String(length=8, collation="C"), nullable=False),
        sa.Column("product_id", sa.Uuid(), nullable=True),
        sa.Column("batch_id", sa.Uuid(), nullable=True),
        sa.Column("target_id", sa.Uuid(), nullable=False),
        sa.Column("name", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("name_key", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("value", sa.Text(), nullable=False),
        sa.Column("enabled", sa.Boolean(), nullable=False),
        sa.Column("version_number", sa.Integer(), nullable=False),
        _created_at(),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_custom_fields")),
        sa.ForeignKeyConstraint(
            ["factory_id"],
            ["factories.id"],
            name=op.f("fk_custom_fields_factory_id_factories"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["product_id", "factory_id"],
            ["products.id", "products.factory_id"],
            name=op.f("fk_custom_fields_product_id_products"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["batch_id", "factory_id"],
            ["batches.id", "batches.factory_id"],
            name=op.f("fk_custom_fields_batch_id_batches"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "scope IN ('FACTORY', 'PRODUCT', 'BATCH')", name=op.f("ck_custom_fields_scope_known")
        ),
        sa.CheckConstraint(
            "(scope = 'FACTORY' AND product_id IS NULL AND batch_id IS NULL)"
            " OR (scope = 'PRODUCT' AND product_id IS NOT NULL AND batch_id IS NULL)"
            " OR (scope = 'BATCH' AND batch_id IS NOT NULL AND product_id IS NULL)",
            name=op.f("ck_custom_fields_scope_target"),
        ),
        sa.CheckConstraint(
            "target_id = COALESCE(batch_id, product_id, factory_id)",
            name=op.f("ck_custom_fields_target_id_matches"),
        ),
        *_checks("custom_fields"),
    )
    op.create_index(
        "uq_custom_fields_enabled_name",
        "custom_fields",
        ["scope", "target_id", "name_key"],
        unique=True,
        postgresql_where=sa.text("enabled"),
    )
    op.create_table(
        "custom_field_versions",
        sa.Column("custom_field_id", sa.Uuid(), nullable=False),
        sa.Column("version_number", sa.Integer(), nullable=False),
        sa.Column("name", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("name_key", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("value", sa.Text(), nullable=False),
        sa.Column("enabled", sa.Boolean(), nullable=False),
        _created_at(),
        sa.PrimaryKeyConstraint(
            "custom_field_id", "version_number", name=op.f("pk_custom_field_versions")
        ),
        sa.ForeignKeyConstraint(
            ["custom_field_id"],
            ["custom_fields.id"],
            name=op.f("fk_custom_field_versions_custom_field_id_custom_fields"),
            ondelete="RESTRICT",
        ),
        *_checks("custom_field_versions"),
    )
    op.add_column("scan_history", sa.Column("fixed_fields", postgresql.JSONB(), nullable=True))
    op.create_check_constraint(
        op.f("ck_scan_history_fixed_fields_is_array"),
        "scan_history",
        "jsonb_typeof(fixed_fields) = 'array'",
    )


def downgrade() -> None:
    op.drop_constraint(op.f("ck_scan_history_fixed_fields_is_array"), "scan_history", type_="check")
    op.drop_column("scan_history", "fixed_fields")
    op.drop_table("custom_field_versions")
    op.drop_index("uq_custom_fields_enabled_name", table_name="custom_fields")
    op.drop_table("custom_fields")
