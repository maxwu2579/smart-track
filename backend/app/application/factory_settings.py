"""Per-Factory scan operator recording settings."""
import uuid

from sqlalchemy import select

from app.application.accounts import record_audit
from app.application.product_configuration import FactoryNotFoundError
from app.infrastructure.database import Database
from app.infrastructure.models import Factory


def get_operator_recording(database: Database, factory_id: uuid.UUID) -> bool:
    """Read the current setting without changing it."""
    with database.session() as session:
        factory = session.get(Factory, factory_id)
        if factory is None:
            raise FactoryNotFoundError()
        return factory.record_operator


def set_operator_recording(database: Database, factory_id: uuid.UUID, enabled: bool, *, actor=None, station=None) -> bool:
    """Change and audit only a changed value, in one transaction."""
    with database.transaction() as session:
        factory = session.scalar(select(Factory).where(Factory.id == factory_id).with_for_update())
        if factory is None:
            raise FactoryNotFoundError()
        if factory.record_operator != enabled:
            factory.record_operator = enabled
            record_audit(session, "setting_changed", actor=actor, station=station, factory_id=factory_id,
                         details={"setting": "record_operator", "enabled": enabled})
    return enabled
