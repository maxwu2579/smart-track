"""Factory role features. Console operation and History reads are always available."""

FEATURES = (
    "history_export", "profiles", "batches", "sap_mappings", "export_templates", "fixed_fields",
    "diagnostics", "camera", "plc", "accounts", "audit", "license",
)
OPERATOR_FEATURES = frozenset(FEATURES[:7])
ROLES = ("FACTORY_ADMIN", "OPERATOR")


def sql_choices(values) -> str:
    return ", ".join(f"'{value}'" for value in values)
