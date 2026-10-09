"""Per-request context: correlation ID, request log line, last-resort error boundary."""

import logging
import re
import time
import uuid

from starlette.datastructures import Headers, MutableHeaders
from starlette.types import ASGIApp, Message, Receive, Scope, Send

from app.api.errors import error_response
from app.infrastructure.logging_setup import correlation_id_var

CORRELATION_ID_HEADER = "X-Correlation-ID"
_SAFE_CORRELATION_ID = re.compile(r"[A-Za-z0-9._-]{1,64}")

logger = logging.getLogger("smarttrack.api.request")


def _route_template(scope: Scope) -> str:
    """Full path with parameter values replaced by their names; never the query string.

    The matched route only knows its path relative to the router it was declared
    on, so the template is rebuilt from the request path.
    """
    route = scope.get("route")
    if route is None:
        return "unmatched"
    segments = scope["path"].split("/")
    for name, value in scope.get("path_params", {}).items():
        try:
            segments[segments.index(str(value))] = f"{{{name}}}"
        except ValueError:
            return route.path
    return "/".join(segments)


class RequestContextMiddleware:
    def __init__(self, app: ASGIApp) -> None:
        self.app = app

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] != "http":
            await self.app(scope, receive, send)
            return

        # A caller-supplied ID is reused only if it is short and plain; anything
        # else is replaced so it cannot carry junk into logs or responses.
        supplied = Headers(scope=scope).get(CORRELATION_ID_HEADER)
        correlation_id = (
            supplied if supplied and _SAFE_CORRELATION_ID.fullmatch(supplied) else str(uuid.uuid4())
        )
        token = correlation_id_var.set(correlation_id)
        started = time.perf_counter()
        status_code = 500
        response_started = False

        async def send_with_correlation_id(message: Message) -> None:
            nonlocal status_code, response_started
            if message["type"] == "http.response.start":
                status_code = message["status"]
                response_started = True
                MutableHeaders(scope=message)[CORRELATION_ID_HEADER] = correlation_id
            await send(message)

        try:
            await self.app(scope, receive, send_with_correlation_id)
        except Exception:
            # The formatter records the exception type and location, never its message.
            logger.exception(
                "Unhandled error while processing request",
                extra={"fields": {"error_code": "internal_error"}},
            )
            if response_started:
                raise
            response = error_response(500, "An unexpected error occurred.")
            await response(scope, receive, send_with_correlation_id)
        finally:
            logger.info(
                "Request completed",
                extra={
                    "fields": {
                        "method": scope["method"],
                        "route": _route_template(scope),
                        "status_code": status_code,
                        "latency_ms": round((time.perf_counter() - started) * 1000, 1),
                    }
                },
            )
            correlation_id_var.reset(token)
