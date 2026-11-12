"""Factory role features replace the per-account History export flag."""
from alembic import op
import sqlalchemy as sa

revision = "0019"
down_revision = "0018"
branch_labels = None
depends_on = None

FEATURES = ("history_export", "profiles", "batches", "sap_mappings", "export_templates", "fixed_fields",
            "diagnostics", "camera", "plc", "accounts", "audit", "license")
OP_FEATURES = FEATURES[:7]


def upgrade():
    op.add_column("factories", sa.Column("role_features_version", sa.Integer(), server_default=sa.text("1"), nullable=False))
    op.create_table("factory_role_features",
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True),
        sa.Column("role", sa.String(16), primary_key=True),
        sa.Column("feature", sa.String(32), primary_key=True),
        sa.CheckConstraint("role IN ('FACTORY_ADMIN', 'OPERATOR')", name="role"),
        sa.CheckConstraint("feature IN (" + ", ".join(f"'{key}'" for key in FEATURES) + ")", name="feature"),
        sa.CheckConstraint("role <> 'OPERATOR' OR feature IN (" + ", ".join(f"'{key}'" for key in sorted(OP_FEATURES)) + ")",
                           name="operator_feature"))
    for feature in FEATURES:
        op.execute(f"INSERT INTO factory_role_features (factory_id, role, feature) "
                   f"SELECT id, 'FACTORY_ADMIN', '{feature}' FROM factories")
    op.execute("INSERT INTO factory_role_features (factory_id, role, feature) "
               "SELECT DISTINCT factory_id, 'OPERATOR', 'history_export' FROM user_accounts "
               "WHERE role = 'OPERATOR' AND can_export_history = true")
    op.drop_column("user_accounts", "can_export_history")


def downgrade():
    op.add_column("user_accounts", sa.Column("can_export_history", sa.Boolean(), server_default=sa.text("false"), nullable=False))
    op.execute("UPDATE user_accounts SET can_export_history = true WHERE role = 'OPERATOR' AND factory_id IN "
               "(SELECT factory_id FROM factory_role_features WHERE role = 'OPERATOR' AND feature = 'history_export')")
    op.drop_table("factory_role_features")
    op.drop_column("factories", "role_features_version")
