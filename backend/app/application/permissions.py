"""Effective permissions and atomic, versioned role-feature replacement."""
from sqlalchemy import delete, select

from app.application.accounts import AccountError, record_audit
from app.domain.permissions import FEATURES, OPERATOR_FEATURES, ROLES
from app.infrastructure.models import Factory, FactoryRoleFeature


def effective_features(session, user) -> frozenset[str]:
    if user.role == "SUPER":
        return frozenset(FEATURES)
    if user.factory_id is None or user.role not in ROLES:
        return frozenset()
    rows = session.execute(select(FactoryRoleFeature.role, FactoryRoleFeature.feature)
                           .where(FactoryRoleFeature.factory_id == user.factory_id)).all()
    admin = {feature for role, feature in rows if role == "FACTORY_ADMIN"}
    if user.role == "FACTORY_ADMIN":
        return frozenset(admin)
    return frozenset(feature for role, feature in rows
                     if role == "OPERATOR" and feature in admin and feature in OPERATOR_FEATURES)


def _manager(actor, factory_id):
    # No actor is used only by unauthenticated development/test routes.
    if actor is not None and (actor.role not in ("SUPER", "FACTORY_ADMIN")
                              or actor.role != "SUPER" and actor.factory_id != factory_id):
        raise AccountError("role_required", 403)


def _view(session, factory):
    rows = session.execute(select(FactoryRoleFeature.role, FactoryRoleFeature.feature)
                           .where(FactoryRoleFeature.factory_id == factory.id)).all()
    return {"version": factory.role_features_version,
            "admin": sorted(feature for role, feature in rows if role == "FACTORY_ADMIN"),
            "operator": sorted(feature for role, feature in rows if role == "OPERATOR"),
            "features": [{"key": feature, "operator_allowed": feature in OPERATOR_FEATURES} for feature in FEATURES]}


def read(database, actor, factory_id):
    _manager(actor, factory_id)
    with database.session() as session:
        factory = session.get(Factory, factory_id)
        if factory is None:
            raise AccountError("not_found", 404)
        return _view(session, factory)


def replace(database, actor, factory_id, role, features, expected_version, station=None):
    _manager(actor, factory_id)
    if role == "FACTORY_ADMIN" and actor is not None and actor.role != "SUPER":
        raise AccountError("role_required", 403)
    if (role not in ROLES or not isinstance(features, list) or not all(isinstance(f, str) for f in features)
            or len(set(features)) != len(features) or not set(features) <= set(FEATURES)
            or type(expected_version) is not int or expected_version < 1):
        raise AccountError("invalid_features", 422)
    wanted = set(features)
    with database.transaction() as session:
        factory = session.get(Factory, factory_id, with_for_update=True)
        if factory is None:
            raise AccountError("not_found", 404)
        if factory.role_features_version != expected_version:
            raise AccountError("stale_features", 409)
        current = _view(session, factory)
        if role == "OPERATOR" and not wanted <= OPERATOR_FEATURES & set(current["admin"]):
            raise AccountError("invalid_features", 422)
        previous = set(current["admin" if role == "FACTORY_ADMIN" else "operator"])
        disabled_op = set(current["operator"]) - wanted if role == "FACTORY_ADMIN" else set()
        session.execute(delete(FactoryRoleFeature).where(FactoryRoleFeature.factory_id == factory_id,
                                                       FactoryRoleFeature.role == role))
        if disabled_op:
            session.execute(delete(FactoryRoleFeature).where(FactoryRoleFeature.factory_id == factory_id,
                            FactoryRoleFeature.role == "OPERATOR", FactoryRoleFeature.feature.in_(disabled_op)))
        session.add_all(FactoryRoleFeature(factory_id=factory_id, role=role, feature=feature) for feature in sorted(wanted))
        factory.role_features_version += 1
        record_audit(session, "role_features_changed", actor=actor, station=station, factory_id=factory_id,
                     details={"role": role, "enabled": sorted(wanted - previous), "disabled": sorted(previous - wanted),
                              "operator_disabled": sorted(disabled_op)})
        session.flush()
        return _view(session, factory)
