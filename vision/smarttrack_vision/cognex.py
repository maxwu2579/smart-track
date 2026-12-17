"""A Cognex In-Sight vision sensor as the camera (tested with an In-Sight 2000-120C, firmware 5.8).

The sensor takes the pictures; reading them is done here, on the PC (the 2000
series has no OCR). Two ways to get one picture per bottle:

* the sensor triggers itself (trigger type "Camera": a photo-electric sensor on its
  trigger input, or the Trigger button of In-Sight Explorer): each new picture is
  read and sent, see :func:`cognex_frames`;
* Smart Track triggers it (bottle counter, ``TRIGGER;Seq=n``): the picture is asked
  for over Native Mode (telnet, ``SE8``), see :class:`CognexGrabber`.

The picture is fetched by FTP: ``image.bmp`` is always the sensor's last picture
(640x480, about 125 ms on a 100 Mbit link). A new picture is told from the
previous one by its content. A lost connection is retried every few seconds; it
never stops the reader.
"""

from __future__ import annotations

import hashlib
import io
import logging
import socket
import threading
import time
from collections.abc import Callable, Iterator
from ftplib import FTP, all_errors

import cv2
import numpy as np

from .sources import Frame

log = logging.getLogger(__name__)

RETRY_SECONDS = 3.0
NEW_PICTURE_SECONDS = 2.0  # after SE8, how long a new picture may take to appear


def first_number() -> int:
    """Image numbers start from the clock, so a restarted reader never reuses a number Smart Track has just seen."""
    return int(time.time()) % 100_000 * 10


class CognexCamera:
    """FTP for the pictures, Native Mode for the trigger. User admin, no password (the factory setting)."""

    def __init__(self, host: str, user: str = "admin", password: str = "", timeout: float = 5.0):
        self.host = host
        self._user = user
        self._password = password
        self._timeout = timeout
        self._ftp: FTP | None = None
        self._native: socket.socket | None = None
        self._lock = threading.Lock()

    # --- pictures (FTP) --------------------------------------------------------

    def fetch(self) -> bytes:
        """The bytes of the sensor's last picture. Raises OSError when the sensor cannot be reached."""
        with self._lock:
            for attempt in (1, 2):
                try:
                    if self._ftp is None:
                        ftp = FTP(self.host, timeout=self._timeout)
                        ftp.login(self._user, self._password)
                        self._ftp = ftp
                    buffer = io.BytesIO()
                    self._ftp.retrbinary("RETR image.bmp", buffer.write)
                    return buffer.getvalue()
                except all_errors as error:
                    self._close_ftp()
                    if attempt == 2:
                        raise OSError(f"no picture from the Cognex camera {self.host}: {error}") from error
        raise AssertionError("unreachable")

    # --- trigger (Native Mode) ---------------------------------------------------

    def trigger(self) -> None:
        """Takes one picture now (SE8). Raises OSError when the sensor refuses or cannot be reached."""
        with self._lock:
            for attempt in (1, 2):
                try:
                    if self._native is None:
                        self._native = self._login()
                    self._native.sendall(b"SE8\r\n")
                    answer = self._read(self._native).strip()
                    if answer != b"1":
                        raise OSError(f"the camera answered {answer!r} to the trigger (is it Online?)")
                    return
                except OSError as error:
                    self._close_native()
                    if attempt == 2:
                        raise OSError(f"the Cognex camera {self.host} could not be triggered: {error}") from error

    def _login(self) -> socket.socket:
        connection = socket.create_connection((self.host, 23), timeout=self._timeout)
        self._read(connection)
        connection.sendall(self._user.encode() + b"\r\n")
        self._read(connection)
        connection.sendall(self._password.encode() + b"\r\n")
        if b"Logged In" not in self._read(connection):
            connection.close()
            raise OSError("Native Mode login refused")
        return connection

    @staticmethod
    def _read(connection: socket.socket) -> bytes:
        out = b""
        connection.settimeout(2)
        try:
            while not out.endswith(b"\r\n") and not out.endswith(b": "):
                chunk = connection.recv(4096)
                if not chunk:
                    break
                out += chunk
        except socket.timeout:
            pass
        return out

    def _close_ftp(self) -> None:
        if self._ftp is not None:
            try:
                self._ftp.close()
            except all_errors:
                pass
            self._ftp = None

    def _close_native(self) -> None:
        if self._native is not None:
            try:
                self._native.close()
            except OSError:
                pass
            self._native = None

    def close(self) -> None:
        with self._lock:
            self._close_ftp()
            self._close_native()


def decode_picture(data: bytes) -> np.ndarray | None:
    return cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR) if data else None


def _digest(data: bytes) -> bytes:
    return hashlib.blake2b(data, digest_size=16).digest()


def cognex_frames(camera, stop: threading.Event | None = None, poll: float = 0.0,
                  sleep: Callable[[float], None] = time.sleep) -> Iterator[Frame]:
    """Each new picture the sensor takes by itself, once, numbered for Smart Track's preview (Img).

    The picture already there at the start is not a bottle and is not sent.
    """
    stop = stop or threading.Event()
    number = first_number()
    previous: bytes | None = None
    reported = False
    while not stop.is_set():
        try:
            data = camera.fetch()
        except OSError as error:
            if not reported:
                log.error("%s; retrying every %.0f s", error, RETRY_SECONDS)
                reported = True
            previous = None  # after a lost connection the first picture is the baseline again
            sleep(RETRY_SECONDS)
            continue
        if reported:
            log.info("The Cognex camera %s answers again", getattr(camera, "host", ""))
            reported = False
        digest = _digest(data)
        if previous is not None and digest != previous:
            image = decode_picture(data)
            if image is not None:
                number += 1
                yield Frame(number, image, "cognex")
        previous = digest
        if poll > 0:
            sleep(poll)


class CognexGrabber:
    """Trigger mode: each trigger from Smart Track takes one picture (SE8) and waits for it to arrive."""

    def __init__(self, camera, clock: Callable[[], float] = time.monotonic, sleep: Callable[[float], None] = time.sleep):
        self._camera = camera
        self._clock = clock
        self._sleep = sleep
        self._previous: bytes | None = None

    def frame_between(self, earliest: float, latest: float) -> np.ndarray | None:
        """The picture taken ``earliest`` (after the camera delay). ``latest`` is not used: the picture is taken on
        request, and fetching it takes longer than a webcam's window; it may take up to NEW_PICTURE_SECONDS."""
        wait = earliest - self._clock()
        if wait > 0:
            self._sleep(wait)
        try:
            if self._previous is None:
                self._previous = _digest(self._camera.fetch())
            self._camera.trigger()
            deadline = self._clock() + NEW_PICTURE_SECONDS
            while True:
                data = self._camera.fetch()
                digest = _digest(data)
                if digest != self._previous:
                    self._previous = digest
                    return decode_picture(data)
                if self._clock() >= deadline:
                    log.warning("No new picture from the Cognex camera within %.0f s of the trigger", NEW_PICTURE_SECONDS)
                    return None
        except OSError as error:
            log.error("%s", error)
            self._previous = None
            return None

    def close(self) -> None:
        self._camera.close()
