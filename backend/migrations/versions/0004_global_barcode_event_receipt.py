"""Global Barcode store and minimal event receipts (Phase 1.1D).

Creates `event_receipts` and `global_barcodes`. Changes no existing table.

`global_barcodes.barcode` is the database-wide uniqueness key: its primary key
is the rule that a Barcode occupies the key once, across every Factory, Product
and Batch. The column uses the "C" collation, so two values are equal only when
they are the same bytes; the default collation of the database is not relied on.

The length limit (256) is counted by `char_length`, which counts Unicode code
points only when the server encoding is UTF-8. The upgrade refuses to run in a
database with any other encoding.

`event_receipts` holds one row per recorded source event. Neither table has an
expiry, and nothing in the application updates or deletes their rows.

Not created here: any scan decision, Reject request or History table.

Downgrading drops the two tables WITH THEIR ROWS. That discards the uniqueness
keys, which the MVP otherwise never deletes: do not downgrade a database whose
keys matter.

Revision ID: 0004
Revises: 0003
Create Date: 2026-10-13
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op

revision: str = "0004"
down_revision: str | Sequence[str] | None = "0003"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def upgrade() -> None:
    op.execute(
        "DO $$ BEGIN"
        " IF current_setting('server_encoding') <> 'UTF8' THEN"
        " RAISE EXCEPTION 'Revision 0004 requires a UTF8 database';"
        " END IF;"
        " END $$"
    )
    op.create_table(
        "event_receipts",
        sa.Column("source_event_id", sa.Uuid(), nullable=False),
        sa.Column("fingerprint_version", sa.SmallInteger(), nullable=False),
        sa.Column("fingerprint", sa.String(length=64), nullable=False),
        sa.Column("product_id", sa.Uuid(), nullable=False),
        sa.Column("profile_version_id", sa.Uuid(), nullable=False),
        sa.Column("batch_id", sa.Uuid(), nullable=True),
        sa.Column("barcode_claim", sa.String(length=16), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("source_event_id", name=op.f("pk_event_receipts")),
        sa.ForeignKeyConstraint(
            ["product_id"],
            ["products.id"],
            name=op.f("fk_event_receipts_product_id_products"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["profile_version_id"],
            ["barcode_profile_versions.id"],
            name=op.f("fk_event_receipts_profile_version_id_barcode_profile_versions"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["batch_id"],
            ["batches.id"],
            name=op.f("fk_event_receipts_batch_id_batches"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "fingerprint_version >= 1",
            name=op.f("ck_event_receipts_fingerprint_version_positive"),
        ),
        sa.CheckConstraint(
            "fingerprint ~ '^[0-9a-f]{64}$'",
            name=op.f("ck_event_receipts_fingerprint_is_sha256_hex"),
        ),
        sa.CheckConstraint(
            "barcode_claim IN ('FIRST_OCCURRENCE', 'DUPLICATE', 'NOT_APPLICABLE')",
            name=op.f("ck_event_receipts_barcode_claim_known"),
        ),
    )
    op.create_table(
        "global_barcodes",
        sa.Column("barcode", sa.Text(collation="C"), nullable=False),
        sa.Column("first_source_event_id", sa.Uuid(), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("barcode", name=op.f("pk_global_barcodes")),
        sa.ForeignKeyConstraint(
            ["first_source_event_id"],
            ["event_receipts.source_event_id"],
            name=op.f("fk_global_barcodes_first_source_event_id_event_receipts"),
            ondelete="RESTRICT",
        ),
        sa.UniqueConstraint(
            "first_source_event_id", name=op.f("uq_global_barcodes_first_source_event_id")
        ),
        sa.CheckConstraint(
            "char_length(barcode) BETWEEN 1 AND 256",
            name=op.f("ck_global_barcodes_barcode_length"),
        ),
    )


def downgrade() -> None:
    op.drop_table("global_barcodes")
    op.drop_table("event_receipts")
