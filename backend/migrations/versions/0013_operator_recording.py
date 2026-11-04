"""Per-Factory operator recording and immutable scan-history snapshots."""
from alembic import op
import sqlalchemy as sa

revision = "0013"
down_revision = "0012"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.add_column("factories", sa.Column("record_operator", sa.Boolean(), nullable=False, server_default=sa.text("false")))
    op.add_column("scan_history", sa.Column("operator_user_id", sa.Uuid(), nullable=True))
    op.add_column("scan_history", sa.Column("operator_username", sa.String(64), nullable=True))
    op.create_foreign_key("fk_scan_history_operator_user_id_user_accounts", "scan_history", "user_accounts",
                          ["operator_user_id"], ["id"], ondelete="RESTRICT")


def downgrade() -> None:
    op.drop_constraint("fk_scan_history_operator_user_id_user_accounts", "scan_history", type_="foreignkey")
    op.drop_column("scan_history", "operator_username")
    op.drop_column("scan_history", "operator_user_id")
    op.drop_column("factories", "record_operator")
