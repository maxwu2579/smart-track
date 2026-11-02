"""Central backend configuration.

Values come from SMARTTRACK_* environment variables, then the repo-root `.env`
file, then the defaults below. Configuration fails closed: the environment must
be named explicitly, and unknown SMARTTRACK_* names or unsupported values stop
startup instead of falling back to a default.
"""

import ipaddress
import os
from pathlib import Path
from typing import Literal

from pydantic import Field, SecretStr, ValidationError, field_validator, model_validator
from pydantic_settings import BaseSettings, SettingsConfigDict

from app.infrastructure.database import parse_database_url

REPO_ROOT = Path(__file__).resolve().parents[2]

ENV_PREFIX = "SMARTTRACK_"
# `SmartTrack__*` (double underscore) is the .NET client's configuration
# namespace. Those variables are not backend settings and are left alone.
_CLIENT_ENV_PREFIX = "SMARTTRACK__"


class ConfigurationError(Exception):
    """Configuration is invalid. The message never contains configured values."""


def is_loopback_address(value: object) -> bool:
    """True only for a literal loopback IP address: 127.0.0.0/8 or ::1.

    Host names are not accepted, `localhost` included: what a name resolves to
    is decided outside this application. The wildcard addresses (0.0.0.0, ::)
    are not loopback.
    """
    if not isinstance(value, str):
        return False
    try:
        address = ipaddress.ip_address(value)
    except ValueError:
        return False
    if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped is not None:
        address = address.ipv4_mapped
    return address.is_loopback


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_prefix=ENV_PREFIX,
        env_file=REPO_ROOT / ".env",
        env_file_encoding="utf-8",
        extra="forbid",
        # A validation error must not quote what was configured (the database
        # URL carries a password), however the error ends up being printed.
        hide_input_in_errors=True,
    )

    # Required, with no default: a missing or misspelled environment setting
    # must never turn into a development server.
    environment: Literal["development", "test", "production"]
    log_level: Literal["DEBUG", "INFO", "WARNING", "ERROR"] = "INFO"

    # Bind address. Always a loopback IP address: development and test serve
    # endpoints that have no authentication, and production (same-machine
    # deployment) serves plain HTTP with station credentials, which must never
    # cross the network (see _check_supported).
    host: str = "127.0.0.1"
    port: int = Field(default=8000, ge=1, le=65535)

    # Stable identifier of this backend installation. It is an identifier only:
    # not a credential, not a license secret.
    installation_id: str | None = Field(default=None, min_length=1, max_length=64)

    # Architecture boundaries reserved for later milestones. Each accepts only
    # the single mode the prototype supports; nothing is enforced in M0.
    deployment_model: Literal["single_instance_prototype"] = "single_instance_prototype"
    license_authority_mode: Literal["local_admin"] = "local_admin"
    scan_auth_mode: Literal["operator_session"] = "operator_session"
    scanner_mode: Literal["fake"] = "fake"

    # Feature availability. A flag is not an entitlement and not a permission.
    feature_print_enabled: bool = False
    feature_report_enabled: bool = False
    feature_ai_enabled: bool = False

    # Mounts the internal, unauthenticated, Fake-only scan observation endpoint
    # (app.api.internal_fake_scan). Off unless asked for, and refused outright
    # in production (see _check_supported). Every Barcode it records occupies
    # a permanent key, so it belongs with a development or test database only.
    internal_fake_scan_enabled: bool = False

    # Whether the station API accepts synthetic scans (scan_source FAKE: FakeCamera
    # or test bench). Off unless asked for. Set only for a Fake acceptance
    # installation with its own database; a production database never receives a
    # synthetic scan. It does not mount any Fake endpoint.
    synthetic_scans_allowed: bool = False

    # Local PostgreSQL URL, credentials included, so it is a secret. There is no
    # default and no fallback database: when unset, anything that needs the
    # database fails with DatabaseNotConfiguredError.
    database_url: SecretStr | None = None

    @field_validator("database_url")
    @classmethod
    def _check_database_url(cls, value: SecretStr | None) -> SecretStr | None:
        if value is not None:
            # Raises ValueError with fixed text; the URL itself is never quoted.
            parse_database_url(value)
        return value

    @model_validator(mode="before")
    @classmethod
    def _reject_unknown_environment_variables(cls, data: object) -> object:
        # pydantic-settings only forbids unknown keys in the .env file; unknown
        # process environment variables would otherwise be ignored silently.
        known = {f"{ENV_PREFIX}{name}".upper() for name in cls.model_fields}
        unknown = sorted(
            name
            for name in os.environ
            if name.upper().startswith(ENV_PREFIX)
            and not name.upper().startswith(_CLIENT_ENV_PREFIX)
            and name.upper() not in known
        )
        if unknown:
            # Names only: the values are never read or reported.
            raise ValueError(f"unknown environment variable(s): {', '.join(unknown)}")
        return data

    @model_validator(mode="after")
    def _check_supported(self) -> "Settings":
        for name in ("print", "report", "ai"):
            if getattr(self, f"feature_{name}_enabled"):
                raise ValueError(
                    f"feature_{name}_enabled cannot be true: the module is not implemented"
                )
        if self.environment == "production" and not self.installation_id:
            raise ValueError("installation_id is required when environment is production")
        if self.environment == "production" and self.internal_fake_scan_enabled:
            raise ValueError(
                "internal_fake_scan_enabled cannot be true when environment is production:"
                " the internal fake scan mode has no authentication"
            )
        if not is_loopback_address(self.host):
            # Development and test mount configuration endpoints without
            # authentication; production serves plain HTTP for stations on this
            # computer only. Neither may be reachable from another machine.
            raise ValueError(
                "host must be a loopback IP address (127.0.0.1 or ::1): unauthenticated endpoints"
                " (development, test) and plain-HTTP station credentials (production) must not leave this computer"
            )
        return self

    @property
    def is_production(self) -> bool:
        return self.environment == "production"


def load_settings(**overrides: object) -> Settings:
    try:
        return Settings(**overrides)
    except ValidationError as exc:
        errors = exc.errors(include_input=False)
        problems = "; ".join(
            f"{'.'.join(str(part) for part in err['loc']) or 'settings'}: {err['msg']}"
            for err in errors
        )
        hint = ""
        if any(err["loc"] == ("environment",) and err["type"] == "missing" for err in errors):
            hint = (
                " Set SMARTTRACK_ENVIRONMENT to development, test or production"
                " (for local development, copy .env.example to .env)."
            )
        raise ConfigurationError(f"Invalid backend configuration: {problems}.{hint}") from None
