"""The History setting: an append-only log whose latest entry is in force (Phase 1.1E).

History is on when nothing was ever recorded. Changing it stops or resumes new
Scan History rows and does nothing else: it deletes no History, and it does not
reach Barcode keys, event receipts, scan decisions or Reject Requests.
"""

from dataclasses import dataclass
from datetime import datetime

from sqlalchemy import select
from sqlalchemy.orm import Session

from app.infrastructure.database import Database
from app.infrastructure.models import HistorySettingChange

HISTORY_ENABLED_BY_DEFAULT = True


@dataclass(frozen=True)
class HistorySetting:
    enabled: bool
    # When the setting in force was recorded; None while the default applies.
    changed_at: datetime | None


def current_setting(session: Session) -> HistorySetting:
    """The setting in force, read inside the caller's session or transaction."""
    latest = session.scalars(
        select(HistorySettingChange).order_by(HistorySettingChange.id.desc()).limit(1)
    ).one_or_none()
    if latest is None:
        return HistorySetting(enabled=HISTORY_ENABLED_BY_DEFAULT, changed_at=None)
    return HistorySetting(enabled=latest.enabled, changed_at=latest.changed_at)


def get_history_setting(database: Database) -> HistorySetting:
    with database.session() as session:
        return current_setting(session)


def set_history_setting(database: Database, *, enabled: bool) -> HistorySetting:
    """Records a change. Setting the value already in force records nothing."""
    if not isinstance(enabled, bool):
        raise TypeError("enabled must be a boolean")
    with database.transaction() as session:
        setting = current_setting(session)
        if setting.enabled == enabled:
            return setting
        change = HistorySettingChange(enabled=enabled)
        session.add(change)
        session.flush()
        session.refresh(change)
        return HistorySetting(enabled=change.enabled, changed_at=change.changed_at)
