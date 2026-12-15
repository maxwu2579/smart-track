# Smart Track V2 — Phase 2: real SICK Camera TCP adapter (development)

> Status: **Camera adapter and WinForms integration ACCEPTED WITH NOTES (2026-10-16) against a local simulated Camera only; disabled by default, never connected to a real device.** The real Camera protocol and the PLC-driven NO_READ (section 8) are NOT verified. Branch `feature/real-camera-sick-tcp`, from the frozen Fake DEMO baseline `fakedemo-v0.1.0`. Not approved for production.

## 1. Scope

- Camera: SICK InspectorP611. The Camera performs OCR itself and is the **TCP server**; the Windows client is the **TCP client**. Previously confirmed endpoint: `192.168.3.100:8500` (not configured anywhere; see section 4).
- String formatter (expected): `OCR=<TextResult>;Score=<MatchScore>;Count=<NumChars>` followed by LF.
- Smart Track only receives and parses results. The adapter **never sends a byte** to the Camera, except the trigger lines of trigger mode (section 9), which is off unless a bottle counter is set.
- PLC: out of scope here; FakePLC remains the only Reject driver.

## 2. What is implemented (ClientCore)

| Part | Where | Behaviour |
|---|---|---|
| Configuration | `Configuration/CameraOptions.cs` | Section `Camera`. `Mode` = `Fake` (default) or `SickTcp`. The real adapter additionally requires `RealDeviceConnectionApproved=true`, a literal unicast IP (`Host`) and a `Port`; unknown keys and invalid values stop the client at startup |
| Adapter | `Scanning/SickCameraTcpAdapter.cs` | Read-only TCP client. Frames bytes with the existing `CameraLineReader` (LF or CR LF, 4096-byte limit) and parses them with the existing strict `CameraLineParser`. Publishes ordered events: connection changes and received frames. Reconnects with a doubling pause (default 1 s up to 30 s); connect timeout default 5 s; TCP keep-alive (10 s idle, 2 s interval, 3 probes) |
| Scan mapping | `Scanning/FakeCamera.cs` (`CameraEmissions`) | One mapping for FakeCamera lines and real frames: a readable frame becomes a scan with a new event ID; an unreadable one becomes an input fault, never a scan |
| Console entry | `Production/ProductionConsole.EmitCameraResult` | Same rules as the Fake Camera line: only while production runs, for the Console's own Product and Batch, then the one existing scan flow (`ProcessAsync`) |
| Console feed | `Production/CameraFeed.cs` (ClientCore, DI singleton) | Owns at most one adapter and one reading loop. Inactive unless `SickTcp` and approved. Started after Start Production succeeds, stopped after Stop Production and at client exit (host disposal). Handles frames one at a time in the order received through `EmitCameraResult` and `ProcessAsync`; a frame received while production is not running is not submitted. Status: Stopped, Connecting, Connected, Disconnected (with reason), Error. One input fault per connection lost while running, never per failed reconnection, never a scan |
| WinForms | `SmartTrack.Client/ProductionConsoleView.cs` | "Camera source" status line; FakeCamera inputs disabled while the real Camera is configured; feed events (raised on a background thread) marshalled to the UI thread in order with `OnUi`; real Camera scans shown in the same result rows as FakeCamera scans; Reject warnings re-read after a RED or UNCONFIRMED result |

Not yet implemented: an observe-only capture mode for the first hardware session (section 5). The WinForms runtime behaviour (layout, live status updates, rows) is NOT VERIFIED graphically; its logic is tested in ClientCore (`CameraFeedTests`).

## 3. Rules kept (unchanged)

- OCR text is kept **exactly**: leading zeros, inner and outer spaces, case. Nothing is trimmed or normalised; the Score keeps its decimal scale.
- Evaluation stays in the backend: PASS (no PLC signal), DUPLICATE / LOW_SCORE (below the configured threshold; equal is not low) / COUNT_TOO_SHORT → RED (one Reject request), NO_READ (empty OCR) → recorded, no PLC signal. **Changed 2026-12-15 (section 9): NO_READ is rejected like a RED.**
- **A Camera disconnection on its own is a communication FAULT, never a product scan.** A closed, reset or unreachable connection is a connection event only: no scan, no NO_READ, no key occupied. A result cut off by the disconnection is an input fault (`FRAME_NOT_TERMINATED`), never a scan. In this Camera-only stage the only NO_READ input is a complete frame with an empty OCR; the factory NO_READ driven by PLC product events (section 8) is not implemented yet.
- An incomplete or unreadable result (missing, repeated or invalid OCR/Score/Count) is an input fault: not PASS, not NO_READ, nothing submitted.
- The Camera sends no timestamp: the capture time is the Windows time at which the frame's terminator arrived.
- Nothing of a frame is logged (D13): only connection reasons and fault codes.

## 4. Safety controls

1. Default `Camera:Mode=Fake`; no Camera section is shipped in any settings file, so no device address exists in the build or the Fake DEMO package.
2. Two separate switches for a real connection: `Camera:Mode=SickTcp` **and** `Camera:RealDeviceConnectionApproved=true`. `SickCameraTcpAdapter.Create` refuses otherwise.
3. Literal IP only (no host names, not any/broadcast/multicast), port 1–65535, bounded timeouts and backoff.
4. The adapter is created but does not connect until it is explicitly started.
5. Read-only socket: no command or reply is ever sent to the Camera.
6. Scans from the real Camera currently go through the backend's internal development scan endpoint (the same as the Fake station), which exists only in development/test, loopback only. A production ingestion endpoint with authentication is Phase 2 work.

Example (for the approved hardware session only; never committed):

```text
Camera__Mode=SickTcp
Camera__RealDeviceConnectionApproved=true
Camera__Host=192.168.3.100
Camera__Port=8500
```

## 5. Camera protocol details still to confirm with real samples

| # | Question | Why it matters |
|---|---|---|
| P-02 | Exact bytes of one result: field order, separator, terminator (LF, CR LF, STX/ETX?), encoding (ASCII/UTF-8), one or several results per message | Framing; a different terminator would make every frame a FRAME_TOO_LONG fault |
| P-03 | How a no-read is sent: `OCR=` (empty), a literal such as `NoRead`/`ERROR`/`---`, or no output at all | **Critical:** a literal would be treated as a real Barcode, occupy the global key and make later no-reads DUPLICATE RED. Only `OCR=` (empty) is NO_READ today |
| P-04 | Score range and format (integer 0–100? decimals? decimal comma?), meaning of Count (characters read?) | Threshold configuration; a decimal comma is an input fault today |
| P-05 | Connection lifetime: does the Camera accept one client, close idle connections, send keep-alives or expect any reply/acknowledgement | Reconnect behaviour; the adapter currently never replies |
| P-07 | Whether the Camera can send a result while no product is in front of it (test triggers, teach mode) | Unwanted scans while production runs |
| new | Whether the OCR text can contain `;`, `=` or a line break | Would break the `Name=Value;` format |
| new | Behaviour on Camera restart/power loss: does it send a partial line? | FRAME_NOT_TERMINATED handling |

Recommended first hardware session (requires explicit Owner approval): an **observe-only capture** — connect, record the raw bytes of a set of known parts (good, low score, short count, no-read, deliberately blank), and submit nothing. Then fix P-02 to P-05 in this document and in the parser tests before any scan is submitted.

## 6. Tests

`CameraFeedTests.cs` (10): Fake mode default connects nothing and leaves the FakeCamera path unchanged; no connection without the approval; Start connects once (a second start opens no second connection), Stop closes it; states shown; results in order with the exact Barcode through the Console (one at a time); an unreadable result and a lost connection are faults, never scans; reconnection; Stop and Start again use one new connection without duplicate results; a result in transit at Stop is not submitted; an unusable configuration shows Error; one feed per host, disposed synchronously at exit.

`tests/SmartTrack.ClientCore.Tests/SickCameraTcpAdapterTests.cs` (34, local fake TCP server on 127.0.0.1): SICK formatter parsing (exact OCR, leading zeros, spaces, decimal scale, CR LF, empty OCR, incomplete results as faults, framing across reads), transport (ordered delivery, never writes, orderly close and reset as disconnection without a frame, reconnect, cut-off frame as fault, unreachable Camera retries without frames, stop), configuration safety, and real frames through the Console with the in-memory backend. `SickCameraIntegrationTests.cs` (1, real backend and PostgreSQL): PASS, PASS at the threshold, LOW_SCORE, COUNT_TOO_SHORT, DUPLICATE and NO_READ with exactly three FakePLC calls, and nothing recorded after a disconnection.

## 7. Acceptance (2026-10-16): ACCEPTED WITH NOTES

Owner manual session with the test kit (`C:\Dev\SmartTrackV2-CameraUiTest`, outside the repository): the WinForms client of this branch, a **simulated** SICK Camera on 127.0.0.1:23500, the guarded test backend and database, FakePLC only.

| Check | Result | Evidence |
|---|---|---|
| Start Production connects the Camera feed | PASS (Owner) | client log 07:25:53Z CONNECTING → CONNECTED |
| Camera results reach the Console | PASS (Owner) | backend: 6 scan events recorded |
| Barcode `00114503` keeps its leading zeros | PASS (Owner) | Owner screenshot |
| PASS | PASS (Owner) | 3 PASS recorded (2 before the disconnection tests, 1 after reconnection) |
| RED LOW_SCORE, COUNT_TOO_SHORT, DUPLICATE, each FakePLC DISPATCHED | PASS (Owner) | backend: 3 RED, 3 dispatch-start/result pairs; client: 3 "Reject driver called once (Dispatched)" |
| Disconnection detected, no scan created | PASS (Owner) | client: two separate CLOSED_BY_CAMERA disconnections (07:29:57Z, 07:30:09Z); backend: no scan event at either time. The two FAULT rows on screen are these two distinct connection losses (one each), not duplicate processing |
| Automatic reconnection, then a PASS scan | PASS (Owner) | client: CONNECTED 1 s after each disconnection; backend: PASS at 07:30:34Z |
| Normal client shutdown with the Camera connected | PASS (logs) | client: "Client stopped" 07:31:30.503Z, Camera connection STOPPED 07:31:30.510Z (closed by the host at exit); test backend then stopped |
| Stop Production closes the Camera connection | NOT VERIFIED manually | no Camera STOPPED event before the client exit; covered by automated tests only (`CameraFeedTests`) |
| Camera-only NO_READ (empty OCR) and FAULT (unreadable result) rows in the window | NOT VERIFIED manually | covered by automated tests only |
| Default FakeCamera mode in the window (`-Mode Fake`) | NOT VERIFIED manually | covered by automated tests (Fake-mode regression 208/208) |

Notes: the WinForms runtime was verified only on this PC and scaling; a cosmetic item remains (the disabled FakeCamera box briefly shows "Last scan: …" before returning to "FakeCamera is off"). The known `0xC0000005` client crash risk is unchanged (not seen in this session).

## 8. Outstanding requirement: PLC-driven NO_READ (next stage, NOT implemented)

Owner clarification (2026-10-16), to be implemented with PLC product-event input and Camera/PLC event matching (MVP requirements revision 1.4: the PLC provides production event records; events without Camera data are kept):

1. The PLC reports that a product has passed the Camera.
2. Smart Track expects the corresponding Camera result.
3. If no corresponding Camera result arrives within the agreed **matching window**, Smart Track records **NO_READ** for that product.
4. This applies also when the Camera is disconnected and a PLC product event arrives: each such product event becomes a NO_READ record.
5. NO_READ only creates a record; it never sends a Reject signal.
6. A Camera disconnection **without** a PLC product event is a communication FAULT and must not create a product scan (as implemented now).

Open for that stage: the matching window and its clock, the PLC event fields and identity, how a Camera result is paired with a product event (order, sequence number, time), a late Camera result after its window, and a Camera result without a PLC event. The current Camera-only simulation does **not** validate this rule; real NO_READ acceptance is **not** PASS.

## 9. Trigger mode and NO_READ rejected (2026-12-15, branch `feature/usb-camera`)

Owner decisions of 2026-12-15, for the USB-camera edition:

- **NO_READ is rejected.** The backend creates one Reject Request for a NO_READ, as for a RED (no reasons, empty Barcode); the client dispatches it through the same flow. This replaces rule 5 of section 8.
- **One picture per bottle, asked for by Smart Track.** The PLC counts the bottles that stop under the camera in a D register (the *bottle counter*, +1 per bottle; address free, set in Settings › Machine link). Smart Track reads it through its own MX Component control every 10 ms (`Machine:BottleCounterPollMilliseconds`), and for each step of 1 sends `TRIGGER;Seq=<n>` on the Camera connection. The camera program (`vision/`, serve `--trigger command`) answers exactly one result line with the same `Seq`.

Rules (`ClientCore/Production/BottleTrigger.cs`, `CameraFeed`):

| Case | Result |
|---|---|
| Answer with the bottle's `Seq` within the answer time (`CameraAnswerMilliseconds`, default 500) | the bottle's one scan; its monotonic time is the bottle's moment in the counter, so the Reject time window runs from the bottle |
| No answer in time | a NO_READ made by Smart Track (`OCR=;Score=0;Count=0;Seq=<n>;Answer=NONE`), rejected |
| Trigger could not be sent (camera not connected) | the same NO_READ at once, `Answer=NOT_SENT` |
| Answer after its NO_READ, without `Seq`, or with an unknown `Seq` | a fault (`InputFaultKind.BottleTrigger`), never a scan: a bottle is never counted twice |
| Counter up by more than 1 between two readings | one trigger (the bottle now under the camera) and a fault naming how many bottles had no picture |
| Counter back, or up by more than 20 | a fault; counting starts again from the new value |
| Counter not readable | one fault until it can be read again; the bottles in between show as missed when it is |
| Counter set but machine link Simulated, or MX Component not installed | production does not start (`CameraFeed.StartBlocker`) |

**Which bottle a Reject is for** (owner decision 2026-12-15, option B). A result can come after the next bottle has stopped, so the Reject signal alone cannot tell the PLC which bottle it is for. With a bottle number register (`BottleNumber`, Settings › Machine link, a D register other than the counter, for example D201), each Reject of a trigger-mode scan first writes that bottle's counter value (the 16-bit word exactly as read) to the register, then the Reject signal, on the same MX Component station and under the same write conditions. If the number cannot be written (refused, error code, exception or no answer in time), the Reject signal is not written: the request is Failed (`NOT_DISPATCHED` warning), the station is closed and opened again for the next request, and the interlock is not latched because no Reject signal was written. The number is timing metadata of the scan (`ScanObservation.Bottle`): it is not sent to the backend. Empty register: only the Reject signal, as before. The PLC program keeps, per counter value, whether that bottle is to be rejected.

Not verified on the machine: how long one MX Component read of the counter takes on the labeller's link, the camera latency, and the time from counter to Reject against the Reject time window.

