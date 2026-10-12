"""Request-scoped access to resources the application owns, and connection checks."""

import logging

from fastapi import HTTPException, Request

from app.config import is_loopback_address
from app.infrastructure.database import Database, DatabaseNotConfiguredError

logger = logging.getLogger("smarttrack.api.access")


def get_database(request: Request) -> Database:
    database: Database | None = request.app.state.database
    if database is None:
        raise DatabaseNotConfiguredError()
    return database


def require_loopback_connection(request: Request) -> None:
    """Allows a request only when it arrived over the loopback interface.

    Protects endpoints that have no authentication yet. Both ends of the TCP
    connection must be loopback addresses:

    - the local address the connection was accepted on (ASGI `server`), which
      holds even when the server was started bound to 0.0.0.0 or a LAN address;
    - the peer address (ASGI `client`).

    Neither comes from the request: the `Host` header and the forwarding headers
    (`X-Forwarded-For`, `Forwarded`, `X-Real-IP`) are never consulted. A missing
    or unparseable address is refused.
    """
    server = request.scope.get("server")
    client = request.scope.get("client")
    local_is_loopback = bool(server) and is_loopback_address(server[0])
    peer_is_loopback = bool(client) and is_loopback_address(client[0])
    if local_is_loopback and peer_is_loopback:
        return
    logger.warning(
        "Refused a request to an unauthenticated endpoint: not a loopback connection",
        extra={
            "fields": {
                "error_code": "forbidden",
                "local_is_loopback": local_is_loopback,
                "peer_is_loopback": peer_is_loopback,
            }
        },
    )
    raise HTTPException(status_code=403)
