# Smart Track V2 — Phase 2: real SICK Camera TCP adapter (development)

> Status: **in development, disabled by default, never connected to a real device.** Branch `feature/real-camera-sick-tcp`, from the frozen Fake DEMO baseline `fakedemo-v0.1.0`. Not approved for production.

## 1. Scope

- Camera: SICK InspectorP611. The Camera performs OCR itself and is the **TCP server**; the Windows client is the **TCP client**. Previously confirmed endpoint: `192.168.3.100:8500` (not configured anywhere; see section 4).
- String formatter (expected): `OCR=<TextResult>;Score=<MatchScore>;Count=<NumChars>` followed by LF.
- Smart Track only receives and parses results. The adapter **never sends a byte** to the Camera.
- PLC: out of scope here; FakePLC remains the only Reject driver.

## 2. What is implemented (ClientCore)

| Part | Where | Behaviour |
|---|---|---|
| Configuration | `Configuration/CameraOptions.cs` | Section `Camera`. `Mode` = `Fake` (default) or `SickTcp`. The real adapter additionally requires `RealDeviceConnectionApproved=true`, a literal unicast IP (`Host`) and a `Port`; unknown keys and invalid values stop the client at startup |
| Adapter | `Scanning/SickCameraTcpAdapter.cs` | Read-only TCP client. Frames bytes with the existing `CameraLineReader` (LF or CR LF, 4096-byte limit) and parses them with the existing strict `CameraLineParser`. Publishes ordered events: connection changes and received frames. Reconnects with a doubling pause (default 1 s up to 30 s); connect timeout default 5 s; TCP keep-alive (10 s idle, 2 s interval, 3 probes) |
| Scan mapping | `Scanning/FakeCamera.cs` (`CameraEmissions`) | One mapping for FakeCamera lines and real frames: a readable frame becomes a scan with a new event ID; an unreadable one becomes an input fault, never a scan |
| Console entry | `Production/ProductionConsole.EmitCameraResult` | Same rules as the Fake Camera line: only while production runs, for the Console's own Product and Batch, then the one existing scan flow (`ProcessAsync`) |

Not yet implemented: the WinForms wiring (starting the adapter with Start Production, showing the connection state, feeding frames to the Console in order) and an observe-only capture mode for the first hardware session (section 5).

## 3. Rules kept (unchanged)

- OCR text is kept **exactly**: leading zeros, inner and outer spaces, case. Nothing is trimmed or normalised; the Score keeps its decimal scale.
- Evaluation stays in the backend: PASS (no PLC signal), DUPLICATE / LOW_SCORE (below the configured threshold; equal is not low) / COUNT_TOO_SHORT → RED (one Reject request), NO_READ (empty OCR) → recorded, no PLC signal.
- **Disconnection is not NO_READ.** A closed, reset or unreachable connection is a connection event only: no scan, no NO_READ, no key occupied. A result cut off by the disconnection is an input fault (`FRAME_NOT_TERMINATED`), never a scan. A NO_READ is only ever a complete frame the Camera actually sent with an empty OCR.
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

`tests/SmartTrack.ClientCore.Tests/SickCameraTcpAdapterTests.cs` (34, local fake TCP server on 127.0.0.1): SICK formatter parsing (exact OCR, leading zeros, spaces, decimal scale, CR LF, empty OCR, incomplete results as faults, framing across reads), transport (ordered delivery, never writes, orderly close and reset as disconnection without a frame, reconnect, cut-off frame as fault, unreachable Camera retries without frames, stop), configuration safety, and real frames through the Console with the in-memory backend. `SickCameraIntegrationTests.cs` (1, real backend and PostgreSQL): PASS, PASS at the threshold, LOW_SCORE, COUNT_TOO_SHORT, DUPLICATE and NO_READ with exactly three FakePLC calls, and nothing recorded after a disconnection.
