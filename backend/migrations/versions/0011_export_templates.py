"""Factory-scoped, presentation-only History export templates."""
from alembic import op
import sqlalchemy as sa
from sqlalchemy.dialects import postgresql

revision = "0011"
down_revision = "0010"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.create_table(
        "export_templates",
        sa.Column("id", sa.Uuid(), primary_key=True),
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), nullable=False),
        sa.Column("name", sa.String(64), nullable=False),
        sa.Column("name_key", sa.String(64, collation="C"), nullable=False),
        sa.Column("utc_offset_minutes", sa.Integer(), nullable=False),
        sa.Column("file_format", sa.String(4), server_default="xlsx", nullable=False),
        sa.Column("columns", postgresql.JSONB(), nullable=False),
        sa.Column("version_number", sa.Integer(), server_default="1", nullable=False),
        sa.Column("created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
        sa.Column("updated_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
        sa.UniqueConstraint("factory_id", "name_key", name="uq_export_templates_factory_name"),
        sa.CheckConstraint("file_format IN ('xlsx', 'csv')", name="file_format"),
        sa.CheckConstraint("utc_offset_minutes BETWEEN -720 AND 840 AND utc_offset_minutes % 15 = 0", name="offset"),
        sa.CheckConstraint("version_number >= 1", name="version"),
        sa.CheckConstraint("char_length(name) BETWEEN 1 AND 64 AND name = btrim(name) AND name IS NFC NORMALIZED AND name !~ '[[:cntrl:]]'", name="name"),
        sa.CheckConstraint('name_key = lower(name COLLATE "C") AND name_key <> \'standard\'', name="name_key"),
        sa.CheckConstraint("jsonb_typeof(columns) = 'array' AND jsonb_array_length(columns) BETWEEN 1 AND 64", name="columns"),
    )


def downgrade() -> None:
    op.drop_table("export_templates")
