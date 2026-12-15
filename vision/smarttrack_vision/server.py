"""Serves result lines the way the SICK camera does: the camera is the TCP
server, Smart Track the client.

In timer mode Smart Track never writes. In trigger mode it sends one command
line per bottle on the same connection ("TRIGGER;Seq=<n>", see trigger.py):
each line received is handed to ``on_line``.

One client at a time; a new connection replaces the old one. A result produced
while no client is connected is not kept (a real camera does not queue either):
Smart Track records nothing it did not receive.
"""

from __future__ import annotations

import logging
import socket
import threading
from collections.abc import Callable

log = logging.getLogger(__name__)


class ResultServer:
    MAX_LINE = 4096  # bytes, like a result line

    def __init__(self, host: str = "127.0.0.1", port: int = 2111,
                 on_line: Callable[[str], None] | None = None):
        self._on_line = on_line
        self._listener = socket.create_server((host, port))
        self._listener.settimeout(0.5)
        self.address = self._listener.getsockname()[:2]
        self._client: socket.socket | None = None
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._accept_loop, name="result-server", daemon=True)

    def start(self) -> "ResultServer":
        self._thread.start()
        log.info("Waiting for Smart Track on %s:%s", *self.address)
        return self

    @property
    def connected(self) -> bool:
        with self._lock:
            return self._client is not None

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                client, peer = self._listener.accept()
            except (TimeoutError, socket.timeout):
                continue
            except OSError:
                return
            client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            with self._lock:
                old, self._client = self._client, client
            if old is not None:
                old.close()
            log.info("Smart Track connected from %s:%s", *peer[:2])
            if self._on_line is not None:
                threading.Thread(target=self._read_loop, args=(client,), name="result-server-read",
                                 daemon=True).start()

    def _read_loop(self, client: socket.socket) -> None:
        """Lines from Smart Track, until it or the server closes the connection."""
        try:
            stream = client.makefile("rb")
            while not self._stop.is_set():
                raw = stream.readline(self.MAX_LINE + 1)
                if not raw:
                    return
                if len(raw) > self.MAX_LINE:
                    log.warning("Line from Smart Track longer than %d bytes: connection closed", self.MAX_LINE)
                    client.close()
                    return
                try:
                    text = raw.decode("ascii").strip()
                except UnicodeDecodeError:
                    log.warning("Line from Smart Track is not ASCII: ignored")
                    continue
                if text:
                    self._on_line(text)
        except (OSError, ValueError):
            return  # closed: replaced by a new connection, or the server stopped

    def send(self, line: bytes) -> bool:
        """Sends one line; False when no client is connected or the send failed."""
        with self._lock:
            client = self._client
            if client is None:
                return False
            try:
                client.sendall(line)
                return True
            except OSError:
                log.warning("Smart Track connection lost")
                client.close()
                self._client = None
                return False

    def close(self) -> None:
        self._stop.set()
        self._listener.close()
        self._thread.join(timeout=2)
        with self._lock:
            if self._client is not None:
                self._client.close()
                self._client = None
