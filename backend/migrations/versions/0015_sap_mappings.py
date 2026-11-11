"""SAP code -> DN / customer mappings and the per-Factory picklist import settings."""
from alembic import op
import sqlalchemy as sa

revision = "0015"
down_revision = "0014"
branch_labels = None
depends_on = None

_TEXT = "char_length({0}) BETWEEN 1 AND {1} AND {0} IS NFC NORMALIZED AND {0} !~ '[[:cntrl:]]'"


def upgrade() -> None:
    op.create_table(
        "sap_mappings",
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True),
        sa.Column("sap_code", sa.String(6), primary_key=True),
        sa.Column("dn_number", sa.String(64), nullable=False),
        sa.Column("customer", sa.String(200), nullable=False),
        sa.Column("source", sa.String(8), nullable=False),
        sa.Column("source_file", sa.String(255), nullable=True),
        sa.Column("updated_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
        sa.CheckConstraint("sap_code ~ '^[0-9]{6}$'", name="sap_code"),
        sa.CheckConstraint(_TEXT.format("dn_number", 64), name="dn_number"),
        sa.CheckConstraint(_TEXT.format("customer", 200), name="customer"),
        sa.CheckConstraint("source IN ('IMPORT', 'MANUAL')", name="source"),
    )
    op.create_table(
        "sap_import_settings",
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True),
        sa.Column("enabled", sa.Boolean(), server_default=sa.text("false"), nullable=False),
        sa.Column("incoming_folder", sa.Text(), nullable=False),
        sa.Column("processed_folder", sa.Text(), nullable=False),
        sa.Column("failed_folder", sa.Text(), nullable=False),
        sa.Column("last_poll_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("last_success_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("last_error", sa.String(64), nullable=True),
        sa.Column("last_file", sa.String(255), nullable=True),
        sa.Column("updated_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
    )


def downgrade() -> None:
    op.drop_table("sap_import_settings")
    op.drop_table("sap_mappings")
