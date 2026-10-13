from collections.abc import Callable
from pathlib import Path

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.config import ConfigurationError, Settings, load_settings


def load(**overrides: object) -> Settings:
    return load_settings(_env_file=None, **overrides)


# --- environment must be explicit (P1-01) ---------------------------------


def test_missing_environment_is_rejected_with_guidance() -> None:
    with pytest.raises(ConfigurationError) as excinfo:
        load()

    message = str(excinfo.value)
    assert "environment" in message
    assert "SMARTTRACK_ENVIRONMENT" in message
    assert ".env.example" in message


def test_misspelled_environment_variable_does_not_become_development(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMNET", "production")

    with pytest.raises(ConfigurationError, match="SMARTTRACK_ENVIRONMNET"):
        load()


def test_unknown_environment_variable_is_rejected_even_with_a_valid_environment(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "development")
    monkeypatch.setenv("SMARTTRACK_DISABLE_LICENSE_CHECK", "synthetic-secret-value")

    with pytest.raises(ConfigurationError) as excinfo:
        load()

    assert "SMARTTRACK_DISABLE_LICENSE_CHECK" in str(excinfo.value)
    assert "synthetic-secret-value" not in str(excinfo.value)


def test_unknown_environment_variable_is_rejected_when_settings_are_built_directly(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("smarttrack_typo", "1")

    # Windows upper-cases environment variable names; the match is case-insensitive.
    with pytest.raises(ValueError, match="(?i)smarttrack_typo"):
        Settings(_env_file=None, environment="test")


def test_client_configuration_variables_are_not_backend_settings(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("SmartTrack__ApiBaseUrl", "http://localhost:8000")

    assert load(environment="development").environment == "development"


@pytest.mark.parametrize("value", ["staging", "prod", "Production ", "", "dev"])
def test_unsupported_environment_value_is_rejected(
    monkeypatch: pytest.MonkeyPatch, value: str
) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", value)

    with pytest.raises(ConfigurationError, match="environment"):
        load()


@pytest.mark.parametrize("value", ["development", "test"])
def test_valid_non_production_environment_from_variable(
    monkeypatch: pytest.MonkeyPatch, value: str
) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", value)

    settings = load()

    assert settings.environment == value
    assert not settings.is_production


def test_valid_production_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "production")
    monkeypatch.setenv("SMARTTRACK_INSTALLATION_ID", "synthetic-install-01")

    settings = load()

    assert settings.is_production
    assert settings.installation_id == "synthetic-install-01"


def test_production_requires_installation_id(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "production")

    with pytest.raises(ConfigurationError, match="installation_id"):
        load()


def test_environment_can_come_from_the_env_file(tmp_path: Path) -> None:
    env_file = tmp_path / ".env"
    env_file.write_text("SMARTTRACK_ENVIRONMENT=development\n", encoding="utf-8")

    assert load_settings(_env_file=env_file).environment == "development"


def test_unknown_key_in_env_file_is_rejected(tmp_path: Path) -> None:
    env_file = tmp_path / ".env"
    env_file.write_text(
        "SMARTTRACK_ENVIRONMENT=development\nSMARTTRACK_DISABLE_LICENSE_CHECK=true\n",
        encoding="utf-8",
    )

    with pytest.raises(ConfigurationError):
        load_settings(_env_file=env_file)


# --- production behaviour of the application ------------------------------


def test_production_disables_api_documentation(make_app: Callable[..., FastAPI]) -> None:
    app = make_app(environment="production", installation_id="synthetic-install-01")

    with TestClient(app) as client:
        assert client.get("/docs").status_code == 404
        assert client.get("/redoc").status_code == 404
        assert client.get("/openapi.json").status_code == 404
        assert client.get("/api/v1/health").status_code == 200


@pytest.mark.parametrize("environment", ["development", "test"])
def test_non_production_serves_api_documentation(
    make_app: Callable[..., FastAPI], environment: str
) -> None:
    with TestClient(make_app(environment=environment)) as client:
        assert client.get("/docs").status_code == 200
        assert client.get("/openapi.json").status_code == 200


# --- other settings --------------------------------------------------------


def test_defaults_are_safe_local_values() -> None:
    settings = load(environment="development")

    assert settings.host == "127.0.0.1"
    assert settings.database_url is None
    assert settings.deployment_model == "single_instance_prototype"
    assert settings.license_authority_mode == "local_admin"
    assert settings.scan_auth_mode == "operator_session"
    assert settings.scanner_mode == "fake"
    assert settings.internal_fake_scan_enabled is False
    assert not (
        settings.feature_print_enabled
        or settings.feature_report_enabled
        or settings.feature_ai_enabled
    )


def test_environment_variables_override_defaults(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "test")
    monkeypatch.setenv("SMARTTRACK_PORT", "8123")

    settings = load()

    assert (settings.environment, settings.port) == ("test", 8123)


@pytest.mark.parametrize(
    "overrides",
    [
        {"log_level": "VERBOSE"},
        {"port": 0},
        {"port": 70000},
        {"deployment_model": "shared_multi_customer"},
        {"license_authority_mode": "remote"},
        {"scan_auth_mode": "device"},
        {"scanner_mode": "tcp"},
        {"feature_print_enabled": True},
        {"feature_report_enabled": True},
        {"feature_ai_enabled": True},
    ],
)
def test_unsupported_values_are_rejected(overrides: dict[str, object]) -> None:
    with pytest.raises(ConfigurationError):
        load(environment="development", **overrides)


def test_error_message_does_not_echo_configured_values() -> None:
    with pytest.raises(ConfigurationError) as excinfo:
        load(environment="development", scanner_mode="synthetic-secret-value")

    assert "scanner_mode" in str(excinfo.value)
    assert "synthetic-secret-value" not in str(excinfo.value)


def test_database_url_is_masked_when_settings_are_printed() -> None:
    settings = load(
        environment="development",
        database_url="postgresql://synthetic_user:synthetic_pw@db.invalid/synthetic",
    )

    assert "synthetic_pw" not in repr(settings)
    assert "synthetic_pw" not in str(settings.model_dump())
