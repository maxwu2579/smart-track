"""History-format automatic CSV exports with an explicit column source and local time offset."""
from alembic import op
import sqlalchemy as sa

revision = "0018"
down_revision = "0017"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.add_column("sap_export_settings", sa.Column("columns_from", sa.String(8),
                                                 server_default="history", nullable=False))
    op.add_column("sap_export_settings", sa.Column("utc_offset_minutes", sa.Integer(),
                                                 server_default=sa.text("480"), nullable=False))
    # Every existing configuration used a template, including those whose template was deleted.
    op.execute("UPDATE sap_export_settings SET columns_from = 'template'")
    op.create_check_constraint("columns_from", "sap_export_settings", "columns_from IN ('history', 'template')")
    op.create_check_constraint("utc_offset_minutes", "sap_export_settings",
                               "utc_offset_minutes BETWEEN -720 AND 840 AND utc_offset_minutes % 15 = 0")


def downgrade() -> None:
    op.drop_constraint("utc_offset_minutes", "sap_export_settings", type_="check")
    op.drop_constraint("columns_from", "sap_export_settings", type_="check")
    op.drop_column("sap_export_settings", "utc_offset_minutes")
    op.drop_column("sap_export_settings", "columns_from")
