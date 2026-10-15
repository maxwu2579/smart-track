"""Extra Camera fields of a History row and the Batch field catalogue (Phase 1.1G-M1).

- `scan_history` gains two nullable JSONB columns, `camera_fields` and
  `camera_field_issues` (JSON arrays). Existing rows keep NULL; nothing is
  rewritten or back-filled. They are written only while History is on, like the
  row itself (owner decision D6).
- `batch_field_catalog`: one row per extra-field name per Batch and source,
  append-only. Its identity is case-insensitive and independent of the database
  locale: every name column is COLLATE "C", the key is checked to be
  `lower(display_name COLLATE "C")`, and the primary key on it is a "C" index.

No column is ever added per Camera key. No other table is changed.

Downgrading drops the catalogue and the two columns WITH THEIR CONTENT: the extra
fields and issues of every History row are lost. Everything else stays.

Revision ID: 0006
Revises: 0005
Create Date: 2026-10-15
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op
from sqlalchemy.dialects import postgresql

revision: str = "0006"
down_revision: str | Sequence[str] | None = "0005"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def upgrade() -> None:
    op.add_column("scan_history", sa.Column("camera_fields", postgresql.JSONB(), nullable=True))
    op.add_column(
        "scan_history", sa.Column("camera_field_issues", postgresql.JSONB(), nullable=True)
    )
    op.create_check_constraint(
        op.f("ck_scan_history_camera_fields_is_array"),
        "scan_history",
        "jsonb_typeof(camera_fields) = 'array'",
    )
    op.create_check_constraint(
        op.f("ck_scan_history_camera_field_issues_is_array"),
        "scan_history",
        "jsonb_typeof(camera_field_issues) = 'array'",
    )
    op.create_table(
        "batch_field_catalog",
        sa.Column("batch_id", sa.Uuid(), nullable=False),
        sa.Column("source", sa.String(length=8, collation="C"), nullable=False),
        sa.Column("name_key", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("display_name", sa.String(length=64, collation="C"), nullable=False),
        sa.Column("ordinal", sa.BigInteger(), sa.Identity(always=True), nullable=False),
        sa.Column("first_source_event_id", sa.Uuid(), nullable=False),
        sa.Column(
            "first_seen_at",
            sa.DateTime(timezone=True),
            server_default=sa.func.now(),
            nullable=False,
        ),
        sa.PrimaryKeyConstraint(
            "batch_id", "source", "name_key", name=op.f("pk_batch_field_catalog")
        ),
        sa.UniqueConstraint("ordinal", name=op.f("uq_batch_field_catalog_ordinal")),
        sa.ForeignKeyConstraint(
            ["batch_id"],
            ["batches.id"],
            name=op.f("fk_batch_field_catalog_batch_id_batches"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["first_source_event_id"],
            ["event_receipts.source_event_id"],
            name=op.f("fk_batch_field_catalog_first_source_event_id_event_receipts"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "source IN ('CAMERA', 'FIXED')", name=op.f("ck_batch_field_catalog_source_known")
        ),
        sa.CheckConstraint(
            "(display_name COLLATE \"C\") ~ '^[A-Za-z][A-Za-z0-9_.-]{0,63}$'",
            name=op.f("ck_batch_field_catalog_display_name_syntax"),
        ),
        sa.CheckConstraint(
            'name_key = lower(display_name COLLATE "C")',
            name=op.f("ck_batch_field_catalog_name_key_folded"),
        ),
    )


def downgrade() -> None:
    op.drop_table("batch_field_catalog")
    op.drop_constraint(
        op.f("ck_scan_history_camera_field_issues_is_array"), "scan_history", type_="check"
    )
    op.drop_constraint(
        op.f("ck_scan_history_camera_fields_is_array"), "scan_history", type_="check"
    )
    op.drop_column("scan_history", "camera_field_issues")
    op.drop_column("scan_history", "camera_fields")
