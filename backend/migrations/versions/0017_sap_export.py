"""Automatic CSV export of History rows into the customer's `outgoing` folder."""
from alembic import op
import sqlalchemy as sa

revision = "0017"
down_revision = "0016"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.create_table(
        "sap_export_settings",
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True),
        sa.Column("enabled", sa.Boolean(), server_default=sa.text("false"), nullable=False),
        sa.Column("outgoing_folder", sa.Text(), nullable=False),
        sa.Column("staging_folder", sa.Text(), nullable=False),
        sa.Column("template_id", sa.Uuid(), sa.ForeignKey("export_templates.id", ondelete="SET NULL"), nullable=True),
        sa.Column("mode", sa.String(8), nullable=False),
        sa.Column("interval_minutes", sa.Integer(), nullable=True),
        sa.Column("last_run_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("last_success_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("last_error", sa.String(64), nullable=True),
        sa.Column("last_file", sa.String(255), nullable=True),
        sa.Column("updated_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
        sa.CheckConstraint("mode IN ('UNLOCK', 'INTERVAL')", name="mode"),
        sa.CheckConstraint("(mode = 'UNLOCK' AND interval_minutes IS NULL) OR "
                           "(mode = 'INTERVAL' AND interval_minutes BETWEEN 1 AND 1440)", name="interval"),
    )
    op.create_table(
        "sap_export_requests",
        sa.Column("id", sa.BigInteger(), sa.Identity(always=True), primary_key=True),
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), nullable=False),
        sa.Column("batch_id", sa.Uuid(), sa.ForeignKey("batches.id", ondelete="RESTRICT"), nullable=False),
        sa.Column("requested_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
    )
    op.create_table(
        "sap_export_files",
        sa.Column("id", sa.Uuid(), primary_key=True),
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), nullable=False),
        sa.Column("file_name", sa.String(255), nullable=False),
        sa.Column("rows", sa.Integer(), nullable=False),
        sa.Column("state", sa.String(10), nullable=False),
        sa.Column("created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False),
        sa.Column("delivered_at", sa.DateTime(timezone=True), nullable=True),
        sa.UniqueConstraint("factory_id", "file_name", name="uq_sap_export_files_factory_file"),
        sa.CheckConstraint("state IN ('STAGED', 'DELIVERED')", name="state"),
        sa.CheckConstraint("rows >= 1", name="rows"),
    )
    op.create_table(
        "sap_exported_scans",
        sa.Column("source_event_id", sa.Uuid(), sa.ForeignKey("scan_history.source_event_id", ondelete="RESTRICT"),
                  primary_key=True),
        sa.Column("file_id", sa.Uuid(), sa.ForeignKey("sap_export_files.id", ondelete="RESTRICT"), nullable=False),
    )
    op.create_index("ix_sap_exported_scans_file_id", "sap_exported_scans", ["file_id"])


def downgrade() -> None:
    op.drop_index("ix_sap_exported_scans_file_id", "sap_exported_scans")
    op.drop_table("sap_exported_scans")
    op.drop_table("sap_export_files")
    op.drop_table("sap_export_requests")
    op.drop_table("sap_export_settings")
