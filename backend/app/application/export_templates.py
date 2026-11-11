"""Factory-scoped template CRUD; no scan configuration is changed here."""
import uuid
from datetime import UTC, datetime

from sqlalchemy import select
from sqlalchemy.exc import IntegrityError

from app.application.custom_fields import StaleVersionError
from app.application.product_configuration import FactoryNotFoundError
from app.domain.export_templates import TEMPLATE_SOURCES, validate
from app.domain.product_configuration import InvalidConfigurationValueError
from app.infrastructure.models import Batch, BatchFieldCatalog, CustomField, ExportTemplate, Factory


class ExportTemplateNotFoundError(Exception):
    def __init__(self) -> None:
        super().__init__("The export template does not exist.")


class DuplicateTemplateNameError(Exception):
    def __init__(self) -> None:
        super().__init__("A template with this name already exists in this Factory.")


def version(value: object) -> int:
    if type(value) is not int or value < 1:
        raise InvalidConfigurationValueError("expected_version", "must be a whole number from 1")
    return value


def get(database, template_id):
    with database.session() as session:
        row = session.get(ExportTemplate, template_id)
        if row is None:
            raise ExportTemplateNotFoundError()
        return row


def list_templates(database, factory_id):
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        return session.scalars(select(ExportTemplate).where(ExportTemplate.factory_id == factory_id).order_by(ExportTemplate.name_key)).all()


def save(database, *, factory_id=None, template_id=None, expected_version=None, **body):
    values = validate(**body)
    if template_id is not None:
        version(expected_version)
    try:
        with database.transaction() as session:
            if template_id is None:
                if session.get(Factory, factory_id) is None:
                    raise FactoryNotFoundError()
                row = ExportTemplate(id=uuid.uuid4(), factory_id=factory_id, version_number=1, **values)
                session.add(row)
            else:
                row = session.scalar(select(ExportTemplate).where(ExportTemplate.id == template_id).with_for_update())
                if row is None:
                    raise ExportTemplateNotFoundError()
                if row.version_number != expected_version:
                    raise StaleVersionError()
                for key, value in values.items():
                    setattr(row, key, value)
                row.version_number += 1
                row.updated_at = datetime.now(UTC)
            session.flush()
            session.refresh(row)
        return row
    except IntegrityError as exc:
        if getattr(exc.orig, "sqlstate", None) == "23505":
            raise DuplicateTemplateNameError() from None
        raise


def delete(database, template_id, expected_version):
    version(expected_version)
    with database.transaction() as session:
        row = session.scalar(select(ExportTemplate).where(ExportTemplate.id == template_id).with_for_update())
        if row is None:
            raise ExportTemplateNotFoundError()
        if row.version_number != expected_version:
            raise StaleVersionError()
        session.delete(row)


def sources(database, factory_id):
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        found = {key: dict(source=key, name_key=key, display_name=key) for key in TEMPLATE_SOURCES}
        for key, name in session.execute(select(CustomField.name_key, CustomField.name).where(CustomField.factory_id == factory_id)):
            found[f"fixed:{key}"] = dict(source=f"fixed:{key}", name_key=key, display_name=name)
        for source, key, name in session.execute(select(BatchFieldCatalog.source, BatchFieldCatalog.name_key, BatchFieldCatalog.display_name).join(Batch, Batch.id == BatchFieldCatalog.batch_id).where(Batch.factory_id == factory_id)):
            identifier = f"{source.lower()}:{key}"
            found[identifier] = dict(source=identifier, name_key=key, display_name=name)
        return list(found.values())
