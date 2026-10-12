"""Factory, Product and versioned Product Barcode Profile (Phase 1.1B).

Creates `factories`, `products` and `barcode_profile_versions`. No Batch,
Duplicate, scan, Reject request or History table is created here.

The Score threshold and the Expected Count are NOT NULL and have no default:
a profile cannot be stored without them.

Downgrading drops the three tables together with their rows.

Revision ID: 0002
Revises: 0001
Create Date: 2026-10-12
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op
from sqlalchemy.dialects import postgresql

revision: str = "0002"
down_revision: str | Sequence[str] | None = "0001"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def upgrade() -> None:
    op.create_table(
        "factories",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("code", sa.String(length=64), nullable=False),
        sa.Column("name", sa.String(length=200), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_factories")),
        sa.UniqueConstraint("code", name=op.f("uq_factories_code")),
        sa.CheckConstraint(
            "code <> '' AND code = btrim(code)",
            name=op.f("ck_factories_code_trimmed_not_empty"),
        ),
        sa.CheckConstraint("btrim(name) <> ''", name=op.f("ck_factories_name_not_blank")),
    )
    op.create_table(
        "products",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("factory_id", sa.Uuid(), nullable=False),
        sa.Column("code", sa.String(length=64), nullable=False),
        sa.Column("name", sa.String(length=200), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_products")),
        sa.ForeignKeyConstraint(
            ["factory_id"],
            ["factories.id"],
            name=op.f("fk_products_factory_id_factories"),
            ondelete="RESTRICT",
        ),
        sa.UniqueConstraint("factory_id", "code", name=op.f("uq_products_factory_id_code")),
        sa.CheckConstraint(
            "code <> '' AND code = btrim(code)",
            name=op.f("ck_products_code_trimmed_not_empty"),
        ),
        sa.CheckConstraint("btrim(name) <> ''", name=op.f("ck_products_name_not_blank")),
    )
    op.create_table(
        "barcode_profile_versions",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("product_id", sa.Uuid(), nullable=False),
        sa.Column("version_number", sa.Integer(), nullable=False),
        sa.Column("min_camera_score", sa.Numeric(), nullable=False),
        sa.Column("expected_camera_count", sa.Integer(), nullable=False),
        sa.Column("barcode_format", postgresql.JSONB(), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_barcode_profile_versions")),
        sa.ForeignKeyConstraint(
            ["product_id"],
            ["products.id"],
            name=op.f("fk_barcode_profile_versions_product_id_products"),
            ondelete="RESTRICT",
        ),
        sa.UniqueConstraint(
            "product_id",
            "version_number",
            name=op.f("uq_barcode_profile_versions_product_id_version"),
        ),
        sa.CheckConstraint(
            "version_number >= 1",
            name=op.f("ck_barcode_profile_versions_version_number_positive"),
        ),
        sa.CheckConstraint(
            "expected_camera_count >= 1",
            name=op.f("ck_barcode_profile_versions_expected_camera_count_positive"),
        ),
        sa.CheckConstraint(
            "min_camera_score <> 'NaN'::numeric"
            " AND min_camera_score < 'Infinity'::numeric"
            " AND min_camera_score > '-Infinity'::numeric",
            name=op.f("ck_barcode_profile_versions_min_camera_score_finite"),
        ),
        sa.CheckConstraint(
            "jsonb_typeof(barcode_format) = 'object'",
            name=op.f("ck_barcode_profile_versions_barcode_format_is_object"),
        ),
    )


def downgrade() -> None:
    op.drop_table("barcode_profile_versions")
    op.drop_table("products")
    op.drop_table("factories")
