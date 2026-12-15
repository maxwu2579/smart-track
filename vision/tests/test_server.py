import socket
import time

from smarttrack_vision.server import ResultServer


def _wait_until(condition, seconds=3.0):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if condition():
            return True
        time.sleep(0.02)
    return False


def _lines(sock: socket.socket, n: int) -> list[bytes]:
    reader = sock.makefile("rb")
    return [reader.readline() for _ in range(n)]


def test_lines_reach_the_connected_client_in_order():
    server = ResultServer("127.0.0.1", 0).start()
    try:
        with socket.create_connection(server.address, timeout=3) as client:
            assert _wait_until(lambda: server.connected)
            assert server.send(b"OCR=1;Score=90;Count=1\n")
            assert server.send(b"OCR=;Score=0;Count=0\n")
            assert _lines(client, 2) == [b"OCR=1;Score=90;Count=1\n", b"OCR=;Score=0;Count=0\n"]
    finally:
        server.close()


def test_nothing_is_kept_while_no_client_is_connected():
    server = ResultServer("127.0.0.1", 0).start()
    try:
        assert not server.send(b"OCR=1;Score=90;Count=1\n")
        with socket.create_connection(server.address, timeout=3) as client:
            assert _wait_until(lambda: server.connected)
            server.send(b"OCR=2;Score=90;Count=1\n")
            assert _lines(client, 1) == [b"OCR=2;Score=90;Count=1\n"]
    finally:
        server.close()


def test_a_new_connection_replaces_the_old_one():
    server = ResultServer("127.0.0.1", 0).start()
    try:
        first = socket.create_connection(server.address, timeout=3)
        assert _wait_until(lambda: server.connected)
        second = socket.create_connection(server.address, timeout=3)
        time.sleep(0.3)  # let the server take the second connection
        server.send(b"OCR=3;Score=90;Count=1\n")
        assert _lines(second, 1) == [b"OCR=3;Score=90;Count=1\n"]
        assert first.recv(10) == b""  # the old connection was closed
        first.close()
        second.close()
    finally:
        server.close()
