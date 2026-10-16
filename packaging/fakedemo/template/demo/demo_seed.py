"""Loads the approved synthetic Demo data through the real backend API.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

Not a command: called by demo_setup_db.py and demo_reset.py after they have
verified the Demo database. The backend application is run in this process on
an ephemeral 127.0.0.1 port, the data in seed_data.json is posted to it exactly
as the client would, every decision is compared with the expected one, and the
server is shut down again. Nothing here creates, drops or empties a table.
"""

from __future__ import annotations

import json
import socket
import threading
import time
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone

from demo_common import DEMO_DIR, DemoRefused, prepare_backend_import_path

SEED_FILE = DEMO_DIR / "seed_data.json"
_STARTUP_SECONDS = 30


def load_seed() -> dict:
    return json.loads(SEED_FILE.read_text(encoding="utf-8"))


class _Api:
    def __init__(self, port: int) -> None:
        self._base = f"http://127.0.0.1:{port}/api/v1"

    def call(self, method: str, path: str, body: object | None = None) -> object:
        data = None if body is None else json.dumps(body).encode("utf-8")
        request = urllib.request.Request(
            self._base + path, data=data, method=method,
            headers={"Content-Type": "application/json"} if data is not None else {})
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                return json.loads(response.read().decode("utf-8") or "null")
        except urllib.error.HTTPError as exc:
            try:
                code = json.loads(exc.read().decode("utf-8")).get("error_code", "?")
            except ValueError:
                code = "?"
            raise DemoRefused(f"seeding failed: {method} {path.split('/')[1]} answered {exc.code} ({code})") from None
        except OSError as exc:
            raise DemoRefused(f"seeding failed: the in-process backend did not answer ({type(exc).__name__})") from None


def _post_seed(api: _Api, seed: dict) -> dict[str, int]:
    factory = api.call("POST", "/factories", seed["factory"])
    factory_id = factory["id"]
    products: dict[str, str] = {}
    for product in seed["products"]:
        created = api.call("POST", f"/factories/{factory_id}/products",
                           {"code": product["code"], "name": product["name"]})
        products[product["key"]] = created["id"]
        api.call("POST", f"/products/{created['id']}/barcode-profile-versions", {
            "min_camera_score": product["min_camera_score"],
            "expected_camera_count": product["expected_camera_count"],
            "barcode_format": {},
        })
    batches: dict[str, str] = {}
    for batch in seed["batches"]:
        created = api.call("POST", f"/factories/{factory_id}/batches", {"code": batch["code"]})
        batches[batch["key"]] = created["id"]
        for key in batch["products"]:
            api.call("PUT", f"/batches/{created['id']}/products/{products[key]}")
    targets = {"FACTORY": factory_id, **products, **batches}
    for field in seed["fixed_fields"]:
        api.call("POST", f"/factories/{factory_id}/custom-fields", {
            "scope": field["scope"], "target_id": targets[field["target"]],
            "name": field["name"], "value": field["value"],
        })

    setting = api.call("GET", "/internal/fake/history-setting")
    if not setting.get("enabled"):
        raise DemoRefused("seeding failed: History is OFF in a freshly emptied Demo database")

    now = datetime.now(timezone.utc).replace(microsecond=0)
    outcomes = {"PASS": 0, "RED": 0, "NO_READ": 0}
    for event in seed["scan_events"]:
        body = {
            "source_event_id": str(uuid.UUID(event["id"])),
            "product_id": products[event["product"]],
            "batch_id": batches[event["batch"]],
            "barcode": event["barcode"],
            "camera_score": event["score"],
            "camera_count": event["count"],
            "captured_at": (now - timedelta(minutes=event["minutes_ago"])).isoformat(),
        }
        if event["camera_fields"]:
            # Positions as in "OCR=..;Score=..;Count=..;Name=Value;...": extras start at 4.
            body["camera_fields"] = [
                {"position": 4 + index, "name": name, "value": value}
                for index, (name, value) in enumerate(event["camera_fields"])
            ]
        answer = api.call("POST", "/internal/fake/scan-events", body)
        if answer.get("replayed"):
            raise DemoRefused("seeding failed: a seed scan event was already recorded")
        if answer.get("result") != event["expect"] or sorted(answer.get("reasons", [])) != sorted(event["reasons"]):
            raise DemoRefused(f"seeding failed: seed scan {event['id'][-4:]} was not decided as expected")
        if not answer.get("history_recorded"):
            raise DemoRefused("seeding failed: a seed scan was not recorded in History")
        outcomes[event["expect"]] += 1
    return {"factories": 1, "products": len(products), "batches": len(batches),
            "fixed_fields": len(seed["fixed_fields"]), "scan_events": len(seed["scan_events"]), **outcomes}


def seed_through_backend(settings) -> dict[str, int]:
    """Runs the backend in this process on a free loopback port and posts the seed."""
    prepare_backend_import_path()
    import uvicorn  # noqa: PLC0415

    from app.main import create_app  # noqa: PLC0415

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.bind(("127.0.0.1", 0))
    port = listener.getsockname()[1]
    # WARNING: keeps the console readable; the Demo backend itself logs at INFO.
    seed_settings = settings.model_copy(update={"port": port, "log_level": "WARNING"})
    server = uvicorn.Server(uvicorn.Config(
        create_app(seed_settings), log_config=None, access_log=False, proxy_headers=False))
    thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
    thread.start()
    try:
        deadline = time.monotonic() + _STARTUP_SECONDS
        while not server.started:
            if not thread.is_alive() or time.monotonic() > deadline:
                raise DemoRefused("seeding failed: the in-process backend did not start")
            time.sleep(0.05)
        return _post_seed(_Api(port), load_seed())
    finally:
        server.should_exit = True
        thread.join(timeout=15)
        listener.close()
