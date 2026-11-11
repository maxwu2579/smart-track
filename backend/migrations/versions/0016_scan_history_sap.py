"""SAP code, DN number, customer and carton extra digits copied into a History row when it is recorded."""
from alembic import op
import sqlalchemy as sa

revision = "0016"
down_revision = "0015"
branch_labels = None
depends_on = None

_TEXT = "{0} IS NULL OR (char_length({0}) BETWEEN 1 AND {1} AND {0} IS NFC NORMALIZED AND {0} !~ '[[:cntrl:]]')"


def upgrade() -> None:
    op.add_column("scan_history", sa.Column("sap_code", sa.String(6), nullable=True))
    op.add_column("scan_history", sa.Column("dn_number", sa.String(64), nullable=True))
    op.add_column("scan_history", sa.Column("customer", sa.String(200), nullable=True))
    op.add_column("scan_history", sa.Column("carton_extra", sa.String(7), nullable=True))
    op.create_check_constraint(op.f("ck_scan_history_sap_code"), "scan_history", "sap_code IS NULL OR sap_code ~ '^[0-9]{6}$'")
    op.create_check_constraint(op.f("ck_scan_history_carton_extra"), "scan_history",
                               "carton_extra IS NULL OR carton_extra ~ '^[0-9]{7}$'")
    op.create_check_constraint(op.f("ck_scan_history_dn_number"), "scan_history", _TEXT.format("dn_number", 64))
    op.create_check_constraint(op.f("ck_scan_history_customer"), "scan_history", _TEXT.format("customer", 200))


def downgrade() -> None:
    for name in ("customer", "dn_number", "carton_extra", "sap_code"):
        op.drop_constraint(op.f(f"ck_scan_history_{name}"), "scan_history", type_="check")
    for name in ("carton_extra", "customer", "dn_number", "sap_code"):
        op.drop_column("scan_history", name)
