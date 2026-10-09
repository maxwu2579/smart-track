"""Structured (JSON lines) logging on top of the standard logging module."""

import json
import logging
import sys
import traceback
from contextvars import ContextVar
from datetime import datetime, timezone

correlation_id_var: ContextVar[str | None] = ContextVar("correlation_id", default=None)

_MAX_CHAINED_EXCEPTIONS = 5
_TRACEBACK_MARKER = "Traceback (most recent call last)"


def _without_embedded_traceback(message: str) -> str:
    """Cuts a pre-formatted traceback out of a log message.

    Some libraries format a traceback themselves and log it as plain text (the
    web server does this when a startup hook fails). That text ends with the
    exception message, so everything from the marker onwards is dropped.
    """
    start = message.find(_TRACEBACK_MARKER)
    if start == -1:
        return message
    return message[:start] + "[traceback removed: exception text is not logged]"


class JsonFormatter(logging.Formatter):
    """One JSON object per line: timestamp, level, component, correlation_id, message.

    Callers pass extra structured values as `extra={"fields": {...}}`. Never put
    passwords, tokens, connection strings or request bodies in a log call.

    Exceptions are reduced to what is safe in every environment: the exception
    type names and, when `include_stack` is set, where it was raised (file, line,
    function). The exception message, its arguments and source lines are never
    written, because they routinely carry request data and credentials.
    """

    def __init__(self, include_stack: bool = False) -> None:
        super().__init__()
        self._include_stack = include_stack

    def format(self, record: logging.LogRecord) -> str:
        payload: dict[str, object] = {
            "timestamp": datetime.fromtimestamp(record.created, timezone.utc).isoformat(
                timespec="milliseconds"
            ),
            "level": record.levelname,
            "component": record.name,
            "correlation_id": correlation_id_var.get(),
            "message": _without_embedded_traceback(record.getMessage()),
        }
        fields = getattr(record, "fields", None)
        if isinstance(fields, dict):
            payload.update(fields)
        if record.exc_info and record.exc_info[1] is not None:
            payload.update(self._describe_exception(record.exc_info[1]))
        # json.dumps escapes CR/LF, so a log line cannot be forged from input.
        return json.dumps(payload, default=str)

    def _describe_exception(self, exc: BaseException) -> dict[str, object]:
        described: dict[str, object] = {"exception_type": type(exc).__name__}

        causes: list[str] = []
        cause = exc.__cause__ or exc.__context__
        while cause is not None and len(causes) < _MAX_CHAINED_EXCEPTIONS:
            causes.append(type(cause).__name__)
            cause = cause.__cause__ or cause.__context__
        if causes:
            described["caused_by"] = causes

        if self._include_stack:
            described["stack"] = [
                f"{frame.filename}:{frame.lineno} in {frame.name}"
                for frame in traceback.extract_tb(exc.__traceback__)
            ]
        return described


class _StderrHandler(logging.StreamHandler):
    """Writes to whatever sys.stderr currently is, rather than the one seen at setup."""

    def __init__(self) -> None:
        logging.Handler.__init__(self)

    @property
    def stream(self):
        return sys.stderr


def configure_logging(level: str, include_stack: bool = False) -> None:
    handler = _StderrHandler()
    handler.setFormatter(JsonFormatter(include_stack=include_stack))
    root = logging.getLogger()
    root.handlers[:] = [handler]
    root.setLevel(level)
    # httpx logs every request URL, query string included, at INFO.
    logging.getLogger("httpx").setLevel(logging.WARNING)
