"""ORM models: Factory, Product, versioned Product Barcode Profile (Phase 1.1B),
Batch and its association with Products (Phase 1.1C), the global Barcode store
and the minimal event receipts (Phase 1.1D), scan decisions, Reject Requests,
Scan History and the History setting log (Phase 1.1E), the extra Camera fields
of a History row and the Batch field catalogue (Phase 1.1G-M1), operator fixed
fields and their per-scan snapshot (Phase 1.1G-M2).

The tables are created by Alembic revisions 0002 to 0007, never by the application;
revision 0008 adds the History query indexes.

A barcode profile version is written once and never changed or deleted: later
scan records will store the ID of the version that evaluated them, and that
reference only means something if the row stays as it was. The limits have no
column default, so a profile without a Score threshold or an Expected Count
cannot be stored.
"""

import uuid
from datetime import datetime
from decimal import Decimal
from typing import Any

from sqlalchemy import (
    text,
    BigInteger,
    CHAR,
    Boolean,
    CheckConstraint,
    DateTime,
    ForeignKey,
    ForeignKeyConstraint,
    Identity,
    Index,
    Integer,
    LargeBinary,
    Numeric,
    SmallInteger,
    String,
    Text,
    UniqueConstraint,
    Uuid,
    func,
)
from sqlalchemy.dialects.postgresql import JSONB
from sqlalchemy.orm import Mapped, mapped_column

from app.domain.product_configuration import CODE_MAX_LENGTH, NAME_MAX_LENGTH
from app.domain.scan_event import RejectState, ScanResult
from app.domain.scan_observation import BARCODE_MAX_LENGTH, BarcodeClaim
from app.infrastructure.orm_base import Base
from app.domain.permissions import FEATURES, OPERATOR_FEATURES, sql_choices


class ExportTemplate(Base):
    __tablename__ = "export_templates"
    __table_args__ = (
        UniqueConstraint("factory_id", "name_key", name="uq_export_templates_factory_name"),
        CheckConstraint("file_format IN ('xlsx', 'csv')", name="file_format"),
        CheckConstraint("utc_offset_minutes BETWEEN -720 AND 840 AND utc_offset_minutes % 15 = 0", name="offset"),
        CheckConstraint("version_number >= 1", name="version"),
        CheckConstraint("char_length(name) BETWEEN 1 AND 64 AND name = btrim(name) AND name IS NFC NORMALIZED AND name !~ '[[:cntrl:]]'", name="name"),
        CheckConstraint('name_key = lower(name COLLATE "C") AND name_key <> \'standard\'', name="name_key"),
        CheckConstraint("jsonb_typeof(columns) = 'array' AND jsonb_array_length(columns) BETWEEN 1 AND 64", name="columns"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    name: Mapped[str] = mapped_column(String(64))
    name_key: Mapped[str] = mapped_column(String(64, collation="C"))
    utc_offset_minutes: Mapped[int] = mapped_column(Integer)
    file_format: Mapped[str] = mapped_column(String(4), server_default="xlsx")
    columns: Mapped[list[dict[str, str]]] = mapped_column(JSONB)
    version_number: Mapped[int] = mapped_column(Integer, server_default=text("1"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class Factory(Base):
    __tablename__ = "factories"
    __table_args__ = (
        UniqueConstraint("code", name="uq_factories_code"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
        CheckConstraint("btrim(name) <> ''", name="name_not_blank"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    name: Mapped[str] = mapped_column(String(NAME_MAX_LENGTH))
    record_operator: Mapped[bool] = mapped_column(Boolean, server_default=text("false"))
    role_features_version: Mapped[int] = mapped_column(Integer, server_default=text("1"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class Product(Base):
    __tablename__ = "products"
    __table_args__ = (
        # A code identifies a Product within its Factory, not across Factories.
        UniqueConstraint("factory_id", "code", name="uq_products_factory_id_code"),
        # Lets batch_products refer to a Product together with its Factory.
        UniqueConstraint("id", "factory_id", name="uq_products_id_factory_id"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
        CheckConstraint("btrim(name) <> ''", name="name_not_blank"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    name: Mapped[str] = mapped_column(String(NAME_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class BarcodeProfileVersion(Base):
    __tablename__ = "barcode_profile_versions"
    __table_args__ = (
        UniqueConstraint(
            "product_id", "version_number", name="uq_barcode_profile_versions_product_id_version"
        ),
        CheckConstraint("version_number >= 1", name="version_number_positive"),
        CheckConstraint("expected_camera_count >= 1", name="expected_camera_count_positive"),
        # PostgreSQL numeric can hold NaN and infinities; a threshold cannot.
        CheckConstraint(
            "min_camera_score <> 'NaN'::numeric"
            " AND min_camera_score < 'Infinity'::numeric"
            " AND min_camera_score > '-Infinity'::numeric",
            name="min_camera_score_finite",
        ),
        CheckConstraint("jsonb_typeof(barcode_format) = 'object'", name="barcode_format_is_object"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    product_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("products.id", ondelete="RESTRICT"))
    # 1, 2, 3 ... per Product. The highest number is the version in force.
    version_number: Mapped[int] = mapped_column(Integer)
    # Unconstrained numeric: the value is kept exactly as configured (30 stays
    # 30, 30.50 stays 30.50). Whether Camera Score is an integer is not decided.
    min_camera_score: Mapped[Decimal] = mapped_column(Numeric)
    expected_camera_count: Mapped[int] = mapped_column(Integer)
    barcode_format: Mapped[dict[str, Any]] = mapped_column(JSONB)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class Batch(Base):
    """A production grouping within one Factory.

    It has no status column: how a Batch is opened, closed or reopened is not
    decided yet (P-12). It does not scope Barcode uniqueness in any way.
    """

    __tablename__ = "batches"
    __table_args__ = (
        # A code identifies a Batch within its Factory, not across Factories.
        UniqueConstraint("factory_id", "code", name="uq_batches_factory_id_code"),
        # Lets batch_products refer to a Batch together with its Factory.
        UniqueConstraint("id", "factory_id", name="uq_batches_id_factory_id"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class BatchProduct(Base):
    """Associates a Batch with a Product: many Products per Batch, many Batches per Product.

    Both must belong to the Factory in `factory_id`; the composite foreign keys
    make a link across Factories impossible. The link names no profile version:
    each Product keeps its own versioned Barcode Profile.
    """

    __tablename__ = "batch_products"
    __table_args__ = (
        ForeignKeyConstraint(
            ["batch_id", "factory_id"],
            ["batches.id", "batches.factory_id"],
            name="fk_batch_products_batch_id_batches",
            ondelete="RESTRICT",
        ),
        ForeignKeyConstraint(
            ["product_id", "factory_id"],
            ["products.id", "products.factory_id"],
            name="fk_batch_products_product_id_products",
            ondelete="RESTRICT",
        ),
        Index("ix_batch_products_product_id", "product_id"),
    )

    batch_id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True)
    product_id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True)
    factory_id: Mapped[uuid.UUID] = mapped_column(Uuid)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class EventReceipt(Base):
    """What is kept about one recorded source event, for idempotency and recovery.

    Written once, complete, in the same transaction as the Barcode claim, and
    never changed or deleted afterwards. It is not scan history: it holds no
    Barcode text, Camera Score or Camera Count, only a digest of them. The
    Factory follows from the Product.

    Exception: app/application/production_data.py, which SUPER uses to clear a Factory's production data.
    """

    __tablename__ = "event_receipts"
    __table_args__ = (
        CheckConstraint("fingerprint_version >= 1", name="fingerprint_version_positive"),
        CheckConstraint("fingerprint ~ '^[0-9a-f]{64}$'", name="fingerprint_is_sha256_hex"),
        CheckConstraint(
            "barcode_claim IN ("
            + ", ".join(f"'{claim.value}'" for claim in BarcodeClaim)
            + ")",
            name="barcode_claim_known",
        ),
        # Revision 0008 (Phase 1.1G-M3-1): the History query's order (recorded time, then
        # event ID) on its own, within a Batch and within a Product.
        Index("ix_event_receipts_created_at", "created_at", "source_event_id"),
        Index("ix_event_receipts_batch_id_created_at", "batch_id", "created_at", "source_event_id"),
        Index("ix_event_receipts_product_id_created_at", "product_id", "created_at", "source_event_id"),
    )

    # One independent scan observation. A retry reuses it; a new observation never does.
    source_event_id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True)
    fingerprint_version: Mapped[int] = mapped_column(SmallInteger)
    fingerprint: Mapped[str] = mapped_column(String(64))
    product_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("products.id", ondelete="RESTRICT"))
    # The version in force for the Product when the event was recorded.
    profile_version_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("barcode_profile_versions.id", ondelete="RESTRICT")
    )
    # Optional: whether a scan needs a Batch is not decided (P-12, P-13).
    batch_id: Mapped[uuid.UUID | None] = mapped_column(
        ForeignKey("batches.id", ondelete="RESTRICT")
    )
    barcode_claim: Mapped[str] = mapped_column(String(16))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    # Revision 0009: the authenticated station that submitted the event. Null for every
    # event recorded before stations existed and for the internal Fake endpoints: an
    # owner is never invented. Only that station may read the event or dispatch its
    # Reject Request through the station endpoints.
    station_id: Mapped[uuid.UUID | None] = mapped_column(
        ForeignKey("stations.id", ondelete="RESTRICT")
    )


class GlobalBarcode(Base):
    """One row per Barcode that occupies the database-wide uniqueness key.

    The primary key is the uniqueness rule. The Barcode is stored exactly as
    received and compared byte for byte: the "C" collation is named explicitly
    so that this does not depend on the database's default collation. There is
    no Factory, Product or Batch column: the scope is the whole database.

    Rows are never updated or deleted, whatever happens to Batches, History or
    profiles. Exception: app/application/production_data.py, which SUPER uses to clear a Factory's production data.
    """

    __tablename__ = "global_barcodes"
    __table_args__ = (
        UniqueConstraint("first_source_event_id", name="uq_global_barcodes_first_source_event_id"),
        # char_length counts Unicode code points in a UTF-8 database, which
        # revision 0004 requires.
        CheckConstraint(
            f"char_length(barcode) BETWEEN 1 AND {BARCODE_MAX_LENGTH}", name="barcode_length"
        ),
    )

    barcode: Mapped[str] = mapped_column(Text(collation="C"), primary_key=True)
    # The event whose transaction occupied the key.
    first_source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("event_receipts.source_event_id", ondelete="RESTRICT")
    )
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class ScanDecision(Base):
    """The committed decision of one scan event: result and every applicable reason.

    Written once, in the same transaction as the event receipt and the Barcode
    claim, and never changed. With the receipt (Product, profile version, Batch)
    it is everything a replay returns, so replay never needs Scan History. It
    holds no Barcode text, Camera Score or Camera Count.
    """

    __tablename__ = "scan_decisions"
    __table_args__ = (
        CheckConstraint(
            "result IN (" + ", ".join(f"'{result.value}'" for result in ScanResult) + ")",
            name="result_known",
        ),
        # RED exactly when at least one reason applies; PASS and NO_READ carry none.
        CheckConstraint(
            "(result = 'RED') = (is_duplicate OR is_low_score OR is_count_too_short)",
            name="red_iff_reason",
        ),
    )

    source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("event_receipts.source_event_id", ondelete="RESTRICT"), primary_key=True
    )
    result: Mapped[str] = mapped_column(String(8))
    is_duplicate: Mapped[bool] = mapped_column(Boolean)
    is_low_score: Mapped[bool] = mapped_column(Boolean)
    is_count_too_short: Mapped[bool] = mapped_column(Boolean)
    # The History setting this scan's transaction used. A scan_history row
    # exists exactly when it is true.
    history_recorded: Mapped[bool] = mapped_column(Boolean)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class RejectRequest(Base):
    """The one logical Reject Request of a RED or NO_READ scan, and its dispatch state.

    Created PENDING in the transaction that commits the decision. Its reasons
    are those of the decision (none for a NO_READ). It keeps the original Barcode
    text whether History is on or off (empty for a NO_READ); that column has no
    index and nothing searches by it.

    Only the dispatch columns ever change, and only forward (see
    app.application.reject_dispatch). No state means "physically rejected".
    """

    __tablename__ = "reject_requests"
    __table_args__ = (
        CheckConstraint(
            "state IN (" + ", ".join(f"'{state.value}'" for state in RejectState) + ")",
            name="state_known",
        ),
        # 0021: empty for the Reject Request of a NO_READ.
        CheckConstraint(f"char_length(barcode) <= {BARCODE_MAX_LENGTH}", name="barcode_length"),
        # An attempt is recorded exactly when the request has left PENDING, and a
        # result time exactly when an outcome was reported.
        CheckConstraint(
            "(state = 'PENDING') = (dispatch_attempt_id IS NULL)"
            " AND (dispatch_attempt_id IS NULL) = (dispatch_started_at IS NULL)",
            name="attempt_iff_started",
        ),
        CheckConstraint(
            "(state IN ('PENDING', 'DISPATCHING')) = (dispatch_result_at IS NULL)",
            name="result_time_iff_outcome",
        ),
    )

    source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("scan_decisions.source_event_id", ondelete="RESTRICT"), primary_key=True
    )
    barcode: Mapped[str] = mapped_column(Text(collation="C"))
    state: Mapped[str] = mapped_column(String(16))
    # Chosen by the client. A request accepts exactly one, ever.
    dispatch_attempt_id: Mapped[uuid.UUID | None] = mapped_column(Uuid)
    dispatch_started_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    dispatch_result_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class ScanHistory(Base):
    """The complete record of one scan, written only while History is on.

    Holds what no other table keeps: the OCR text, Camera Score, Camera Count
    and capture time exactly as received. The Product, profile version, Batch,
    result and reasons are those of the receipt and the decision of the same
    event. The Barcode is not unique here: every observation is kept.
    When enabled, the operator ID and username are saved as a scan-time snapshot.
    Revision 0016: the SAP code (a six-digit Product code), the DN number and customer its SAP -> DN
    mapping held at that moment, and the last 7 digits of the carton barcode the client selected the
    Batch with, are saved as a scan-time snapshot too; a later mapping change never alters them.
    """

    __tablename__ = "scan_history"
    __table_args__ = (
        CheckConstraint(f"char_length(barcode) <= {BARCODE_MAX_LENGTH}", name="barcode_length"),
        CheckConstraint("jsonb_typeof(camera_fields) = 'array'", name="camera_fields_is_array"),
        CheckConstraint(
            "jsonb_typeof(camera_field_issues) = 'array'", name="camera_field_issues_is_array"
        ),
        CheckConstraint("jsonb_typeof(fixed_fields) = 'array'", name="fixed_fields_is_array"),
        CheckConstraint("sap_code IS NULL OR sap_code ~ '^[0-9]{6}$'", name="sap_code"),
        CheckConstraint("carton_extra IS NULL OR carton_extra ~ '^[0-9]{7}$'", name="carton_extra"),
        CheckConstraint("dn_number IS NULL OR (char_length(dn_number) BETWEEN 1 AND 64 AND dn_number IS NFC NORMALIZED"
                        " AND dn_number !~ '[[:cntrl:]]')", name="dn_number"),
        CheckConstraint("customer IS NULL OR (char_length(customer) BETWEEN 1 AND 200 AND customer IS NFC NORMALIZED"
                        " AND customer !~ '[[:cntrl:]]')", name="customer"),
        # Revision 0008 (Phase 1.1G-M3-1): exact Barcode lookup in History (COLLATE "C").
        Index("ix_scan_history_barcode", "barcode"),
    )

    source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("scan_decisions.source_event_id", ondelete="RESTRICT"), primary_key=True
    )
    # Empty for an empty read.
    barcode: Mapped[str] = mapped_column(Text(collation="C"))
    camera_score: Mapped[Decimal] = mapped_column(Numeric)
    camera_count: Mapped[int] = mapped_column(Integer)
    captured_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    # Phase 1.1G-M1, revision 0006. The accepted extra Camera fields
    # ([{"position", "name", "value"}], values as text) and the parser issues
    # ([{"position", "name", "code"}], never a value), in position order. NULL
    # when the event carried neither, and for every row written before 0006.
    # none_as_null: Python None is SQL NULL here, never the JSON value null (the CHECKs refuse that).
    camera_fields: Mapped[list[dict[str, Any]] | None] = mapped_column(JSONB(none_as_null=True))
    camera_field_issues: Mapped[list[dict[str, Any]] | None] = mapped_column(JSONB(none_as_null=True))
    # Phase 1.1G-M2, revision 0007. The operator fixed fields in force for this
    # scan, resolved by the backend in the scan transaction (Batch > Product >
    # Factory, D7) and never rewritten (D10): [{"name", "value", "scope",
    # "custom_field_id", "version"}] in name-key order. NULL when none applied,
    # for rows written before 0007, and never written while History is OFF (D16).
    fixed_fields: Mapped[list[dict[str, Any]] | None] = mapped_column(JSONB(none_as_null=True))
    operator_user_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("user_accounts.id", ondelete="RESTRICT"))
    operator_username: Mapped[str | None] = mapped_column(String(64))
    sap_code: Mapped[str | None] = mapped_column(String(6))
    dn_number: Mapped[str | None] = mapped_column(String(64))
    customer: Mapped[str | None] = mapped_column(String(200))
    carton_extra: Mapped[str | None] = mapped_column(String(7))


class BatchFieldCatalog(Base):
    """The extra-field names recorded for a Batch: the columns of that Batch (Phase 1.1G-M1).

    One row per name per Batch and source, added by the scan transaction that
    first records the name with History ON, and never changed or deleted.
    Exception: app/application/production_data.py, which SUPER uses to clear a Factory's production data.

    Identity is case-insensitive and does not depend on the database locale:
    `name_key` is `lower(display_name COLLATE "C")` (ASCII A-Z to a-z only; a
    Turkish locale cannot turn `I` into `ı` here), every name column is
    COLLATE "C", and the primary key is the uniqueness rule. `display_name` is
    the spelling of the first committed discovery; `ordinal` orders the columns.
    At most 64 rows per Batch and source (D14), counted under a lock on the
    Batch row. The `FIXED` source is reserved for operator fields (M2).
    """

    __tablename__ = "batch_field_catalog"
    __table_args__ = (
        CheckConstraint("source IN ('CAMERA', 'FIXED')", name="source_known"),
        CheckConstraint(
            "(display_name COLLATE \"C\") ~ '^[A-Za-z][A-Za-z0-9_.-]{0,63}$'",
            name="display_name_syntax",
        ),
        CheckConstraint('name_key = lower(display_name COLLATE "C")', name="name_key_folded"),
    )

    batch_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("batches.id", ondelete="RESTRICT"), primary_key=True
    )
    source: Mapped[str] = mapped_column(String(8, collation="C"), primary_key=True)
    name_key: Mapped[str] = mapped_column(String(64, collation="C"), primary_key=True)
    display_name: Mapped[str] = mapped_column(String(64, collation="C"))
    ordinal: Mapped[int] = mapped_column(BigInteger, Identity(always=True), unique=True)
    first_source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("event_receipts.source_event_id", ondelete="RESTRICT")
    )
    first_seen_at: Mapped[datetime] = mapped_column(
        DateTime(timezone=True), server_default=func.now()
    )


class HistorySettingChange(Base):
    """Append-only log of the History setting. The latest row is the setting in force.

    No row at all means History is on.
    """

    __tablename__ = "history_setting_changes"

    id: Mapped[int] = mapped_column(BigInteger, Identity(always=True), primary_key=True)
    enabled: Mapped[bool] = mapped_column(Boolean)
    changed_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


# --- Operator fixed fields (Phase 1.1G-M2) -------------------------------------------

_NAME_CHECKS = (
    # Free names since revision 0020 (app.domain.custom_fields holds the full rule).
    (
        "char_length(name) BETWEEN 1 AND 64 AND name IS NFC NORMALIZED"
        " AND (name COLLATE \"C\") !~ '[\\u0001-\\u001f\\u007f-\\u009f]'"
        " AND (name COLLATE \"C\") !~ '^[[:space:]]|[[:space:]]$'",
        "name_syntax",
    ),
    ('name_key = lower(name COLLATE "C")', "name_key_folded"),
    # 1 to 256 characters (code points in a UTF-8 database), no C0/C1 control character.
    ("char_length(value) BETWEEN 1 AND 256 AND (value COLLATE \"C\") !~ '[\\u0001-\\u001f\\u007f-\\u009f]'", "value_text"),
    ("version_number >= 1", "version_number_positive"),
)


class CustomField(Base):
    """An operator fixed field and its current state (Phase 1.1G-M2).

    Scoped to a Factory, one of its Products or one of its Batches; the
    composite foreign keys make a target of another Factory impossible.
    `target_id` is the Factory, Product or Batch the field belongs to. Identity
    of the name is the M1 rule: `name_key = lower(name COLLATE "C")`, every name
    column COLLATE "C". Among enabled fields one name per target (unique index).

    Every change is a new `custom_field_versions` row and moves `version_number`
    forward; a change names the version it was made from, so a stale edit is
    refused. Never deleted: a field is disabled instead.
    """

    __tablename__ = "custom_fields"
    __table_args__ = (
        ForeignKeyConstraint(
            ["product_id", "factory_id"],
            ["products.id", "products.factory_id"],
            name="fk_custom_fields_product_id_products",
            ondelete="RESTRICT",
        ),
        ForeignKeyConstraint(
            ["batch_id", "factory_id"],
            ["batches.id", "batches.factory_id"],
            name="fk_custom_fields_batch_id_batches",
            ondelete="RESTRICT",
        ),
        CheckConstraint("scope IN ('FACTORY', 'PRODUCT', 'BATCH')", name="scope_known"),
        CheckConstraint(
            "(scope = 'FACTORY' AND product_id IS NULL AND batch_id IS NULL)"
            " OR (scope = 'PRODUCT' AND product_id IS NOT NULL AND batch_id IS NULL)"
            " OR (scope = 'BATCH' AND batch_id IS NOT NULL AND product_id IS NULL)",
            name="scope_target",
        ),
        CheckConstraint("target_id = COALESCE(batch_id, product_id, factory_id)", name="target_id_matches"),
        *(CheckConstraint(sql, name=name) for sql, name in _NAME_CHECKS),
        Index(
            "uq_custom_fields_enabled_name",
            "scope",
            "target_id",
            "name_key",
            unique=True,
            postgresql_where=text("enabled"),
        ),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    scope: Mapped[str] = mapped_column(String(8, collation="C"))
    product_id: Mapped[uuid.UUID | None] = mapped_column(Uuid)
    batch_id: Mapped[uuid.UUID | None] = mapped_column(Uuid)
    target_id: Mapped[uuid.UUID] = mapped_column(Uuid)
    name: Mapped[str] = mapped_column(String(64, collation="C"))
    name_key: Mapped[str] = mapped_column(String(64, collation="C"))
    value: Mapped[str] = mapped_column(Text)
    enabled: Mapped[bool] = mapped_column(Boolean)
    version_number: Mapped[int] = mapped_column(Integer)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class CustomFieldVersion(Base):
    """One state of a fixed field, written once and never changed (Phase 1.1G-M2).

    Version 1 is the creation. A snapshot names the field and version it took
    its value from; this row keeps what that version was.
    """

    __tablename__ = "custom_field_versions"
    __table_args__ = tuple(CheckConstraint(sql, name=name) for sql, name in _NAME_CHECKS)

    custom_field_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("custom_fields.id", ondelete="RESTRICT"), primary_key=True
    )
    version_number: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(64, collation="C"))
    name_key: Mapped[str] = mapped_column(String(64, collation="C"))
    value: Mapped[str] = mapped_column(Text)
    enabled: Mapped[bool] = mapped_column(Boolean)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


# --- Stations (revision 0009) ---------------------------------------------------------


class Station(Base):
    """A scanning station (workstation) of one Factory: the only caller of the station API.

    Created and disabled by the management command only. Never deleted: recorded
    events keep pointing at it.
    """

    __tablename__ = "stations"
    __table_args__ = (
        UniqueConstraint("factory_id", "code", name="uq_stations_factory_id_code"),
        CheckConstraint("char_length(code) >= 1", name="code_not_empty"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    name: Mapped[str] = mapped_column(String(NAME_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    # Set once by the management command; a disabled station authenticates nothing.
    disabled_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))


class StationCredential(Base):
    """A station's bearer credential. Only its SHA-256 digest is stored, never the secret.

    At most one credential per station is active (not revoked). Issuing a new one
    revokes the previous one in the same transaction. Never deleted.
    """

    __tablename__ = "station_credentials"
    __table_args__ = (
        UniqueConstraint("secret_sha256", name="uq_station_credentials_secret_sha256"),
        CheckConstraint("secret_sha256 ~ '^[0-9a-f]{64}$'", name="secret_sha256_hex"),
        Index(
            "uq_station_credentials_active_station",
            "station_id",
            unique=True,
            postgresql_where=text("revoked_at IS NULL"),
        ),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    station_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("stations.id", ondelete="RESTRICT"))
    secret_sha256: Mapped[str] = mapped_column(String(64))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    revoked_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))


class UserAccount(Base):
    __tablename__ = "user_accounts"
    __table_args__ = (
        UniqueConstraint("username_key", name="uq_user_accounts_username_key"),
        CheckConstraint("role IN ('SUPER', 'FACTORY_ADMIN', 'OPERATOR')", name="role"),
        CheckConstraint("(role = 'SUPER' AND factory_id IS NULL) OR (role <> 'SUPER' AND factory_id IS NOT NULL)", name="role_factory"),
        CheckConstraint("char_length(username) BETWEEN 1 AND 64 AND username = btrim(username) AND username IS NFC NORMALIZED AND username !~ '[[:cntrl:]]'", name="username"),
        CheckConstraint('username_key = lower(username COLLATE "C")', name="username_key"),
        Index("uq_user_accounts_super", "role", unique=True, postgresql_where=text("role = 'SUPER'")),
    )
    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    username: Mapped[str] = mapped_column(String(64))
    username_key: Mapped[str] = mapped_column(String(64, collation="C"))
    display_name: Mapped[str] = mapped_column(String(64))
    role: Mapped[str] = mapped_column(String(16))
    password_hash: Mapped[str] = mapped_column(Text)
    active: Mapped[bool] = mapped_column(Boolean, server_default=text("true"))
    failed_attempts: Mapped[int] = mapped_column(Integer, server_default=text("0"))
    locked_until: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    password_changed_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    version_number: Mapped[int] = mapped_column(Integer, server_default=text("1"))


class UserSession(Base):
    __tablename__ = "user_sessions"
    __table_args__ = (CheckConstraint("token_sha256 ~ '^[0-9a-f]{64}$'", name="token_sha256_hex"),)
    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    user_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("user_accounts.id", ondelete="RESTRICT"))
    station_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("stations.id", ondelete="RESTRICT"))
    token_sha256: Mapped[str] = mapped_column(CHAR(64), unique=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    last_seen_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))
    expires_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))
    ended_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    end_reason: Mapped[str | None] = mapped_column(String(16))


class AuditEvent(Base):
    __tablename__ = "audit_events"
    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    occurred_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    factory_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    station_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("stations.id", ondelete="RESTRICT"))
    actor_user_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("user_accounts.id", ondelete="RESTRICT"))
    actor_username: Mapped[str | None] = mapped_column(String(64))
    action: Mapped[str] = mapped_column(String(48))
    target_type: Mapped[str | None] = mapped_column(String(32))
    target_id: Mapped[uuid.UUID | None] = mapped_column(Uuid)
    details: Mapped[dict[str, Any]] = mapped_column(JSONB, server_default=text("'{}'::jsonb"))


class LicenseState(Base):
    __tablename__ = "license_state"
    __table_args__ = (CheckConstraint("id = 1", name="ck_license_state_singleton"),)
    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    last_seen_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))


class LicenseKeyRecord(Base):
    __tablename__ = "license_keys"
    __table_args__ = (
        CheckConstraint("octet_length(key_id) = 8", name="ck_license_keys_key_id_length"),
        CheckConstraint("octet_length(machine) = 8", name="ck_license_keys_machine_length"),
        CheckConstraint("octet_length(signature) = 64", name="ck_license_keys_signature_length"),
        CheckConstraint("duration_days IN (3, 7, 30, 365)", name="ck_license_keys_duration"),
    )
    key_id: Mapped[bytes] = mapped_column(LargeBinary, primary_key=True)
    machine: Mapped[bytes] = mapped_column(LargeBinary)
    issued_day: Mapped[int] = mapped_column(Integer)
    duration_days: Mapped[int] = mapped_column(Integer)
    signature: Mapped[bytes] = mapped_column(LargeBinary)
    applied_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))
    applied_by_user_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("user_accounts.id", ondelete="RESTRICT"))
    applied_by_username: Mapped[str | None] = mapped_column(String(64))


_MAPPING_TEXT = "char_length({0}) BETWEEN 1 AND {1} AND {0} IS NFC NORMALIZED AND {0} !~ '[[:cntrl:]]'"


class SapMapping(Base):
    """What a customer picklist says about one SAP code: its DN number and customer (revision 0015).

    The latest import or manual change wins. A scan copies the values when it is recorded, so a later
    change never alters History.
    """

    __tablename__ = "sap_mappings"
    __table_args__ = (
        CheckConstraint("sap_code ~ '^[0-9]{6}$'", name="sap_code"),
        CheckConstraint(_MAPPING_TEXT.format("dn_number", 64), name="dn_number"),
        CheckConstraint(_MAPPING_TEXT.format("customer", 200), name="customer"),
        CheckConstraint("source IN ('IMPORT', 'MANUAL')", name="source"),
    )

    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True)
    sap_code: Mapped[str] = mapped_column(String(6), primary_key=True)
    dn_number: Mapped[str] = mapped_column(String(64))
    customer: Mapped[str] = mapped_column(String(200))
    source: Mapped[str] = mapped_column(String(8))
    source_file: Mapped[str | None] = mapped_column(String(255))
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class SapImportSettings(Base):
    """Where a Factory's picklist files arrive, set by a management command only, and the importer's state."""

    __tablename__ = "sap_import_settings"

    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True)
    enabled: Mapped[bool] = mapped_column(Boolean, server_default=text("false"))
    incoming_folder: Mapped[str] = mapped_column(Text)
    processed_folder: Mapped[str] = mapped_column(Text)
    failed_folder: Mapped[str] = mapped_column(Text)
    last_poll_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    last_success_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    last_error: Mapped[str | None] = mapped_column(String(64))
    last_file: Mapped[str | None] = mapped_column(String(255))
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class SapExportSettings(Base):
    """A Factory's automatic History export into the customer's `outgoing` folder (revisions 0017–0018).

    Set by the management command `sap-export` only. Files are written in `staging_folder` (same drive)
    and moved into `outgoing_folder` complete, with History columns or a CSV export template.
    """

    __tablename__ = "sap_export_settings"
    __table_args__ = (
        CheckConstraint("mode IN ('UNLOCK', 'INTERVAL')", name="mode"),
        CheckConstraint("(mode = 'UNLOCK' AND interval_minutes IS NULL) OR "
                        "(mode = 'INTERVAL' AND interval_minutes BETWEEN 1 AND 1440)", name="interval"),
        CheckConstraint("columns_from IN ('history', 'template')", name="columns_from"),
        CheckConstraint("utc_offset_minutes BETWEEN -720 AND 840 AND utc_offset_minutes % 15 = 0",
                        name="utc_offset_minutes"),
    )

    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True)
    enabled: Mapped[bool] = mapped_column(Boolean, server_default=text("false"))
    outgoing_folder: Mapped[str] = mapped_column(Text)
    staging_folder: Mapped[str] = mapped_column(Text)
    template_id: Mapped[uuid.UUID | None] = mapped_column(ForeignKey("export_templates.id", ondelete="SET NULL"))
    columns_from: Mapped[str] = mapped_column(String(8), server_default=text("'history'"))
    utc_offset_minutes: Mapped[int] = mapped_column(Integer, server_default=text("480"))
    mode: Mapped[str] = mapped_column(String(8))
    interval_minutes: Mapped[int | None] = mapped_column(Integer)
    last_run_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    last_success_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))
    last_error: Mapped[str | None] = mapped_column(String(64))
    last_file: Mapped[str | None] = mapped_column(String(255))
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class SapExportRequest(Base):
    """A Batch to export, queued when the client unlocks it (mode UNLOCK). Removed once exported."""

    __tablename__ = "sap_export_requests"

    id: Mapped[int] = mapped_column(BigInteger, Identity(always=True), primary_key=True)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    batch_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("batches.id", ondelete="RESTRICT"))
    requested_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class SapExportFile(Base):
    """One exported file: STAGED (written, being moved) or DELIVERED (in `outgoing`)."""

    __tablename__ = "sap_export_files"
    __table_args__ = (
        UniqueConstraint("factory_id", "file_name", name="uq_sap_export_files_factory_file"),
        CheckConstraint("state IN ('STAGED', 'DELIVERED')", name="state"),
        CheckConstraint("rows >= 1", name="rows"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    file_name: Mapped[str] = mapped_column(String(255))
    rows: Mapped[int] = mapped_column(Integer)
    state: Mapped[str] = mapped_column(String(10))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
    delivered_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True))


class SapExportedScan(Base):
    """A History row already in an export file, so it is never exported twice."""

    __tablename__ = "sap_exported_scans"

    source_event_id: Mapped[uuid.UUID] = mapped_column(
        ForeignKey("scan_history.source_event_id", ondelete="RESTRICT"), primary_key=True)
    file_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("sap_export_files.id", ondelete="RESTRICT"), index=True)


class FactoryRoleFeature(Base):
    """An enabled feature in one factory's ADMIN or OP column."""
    __tablename__ = "factory_role_features"
    __table_args__ = (
        CheckConstraint("role IN ('FACTORY_ADMIN', 'OPERATOR')", name="role"),
        CheckConstraint(f"feature IN ({sql_choices(FEATURES)})", name="feature"),
        CheckConstraint(f"role <> 'OPERATOR' OR feature IN ({sql_choices(sorted(OPERATOR_FEATURES))})", name="operator_feature"),
    )
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"), primary_key=True)
    role: Mapped[str] = mapped_column(String(16), primary_key=True)
    feature: Mapped[str] = mapped_column(String(32), primary_key=True)
