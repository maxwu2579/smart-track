# Smart Track V2 — Phase 2: Mitsubishi PLC adapter (development)

> **Current evidence, 2026-10-29:** MX Component 5.002C is installed. The owner ran the separate x86 MX bench against a real FX5U on 2026-10-28: logical station 1 Open=0, GetDevice(D1000/D1002/D1004)=0, SetDevice(M1,1)=0; Y0 indicator illumination was confirmed. The registered ActUtlType class matches the independent bench. These are independent-tool results, **not** formal-client Test or full production-chain acceptance. Production M420 reset/timing, formal-client hardware calls and real camera remain unverified. The following original phase snapshot records the earlier, fake-only state; its "not installed/never connected" statements are historical and superseded by this update. Manual Test and database maintenance changes are described in [maintenance notes](../operations/MAINTENANCE_AND_FIELD_TEST.md).

> Status: **in development; real writes disabled by default; never connected to a PLC.** Branch `feature/plc-mx-component`; scaffold `52dce64` (independent read-only review: PASS, no P0/P1); WinForms status `656e4bb` (accepted with notes); COM preparation `d64fdeb`. **Binding rounds 1–3 (2026-10-20, uncommitted):** ActUtlType call binding (dedicated STA thread, late-bound calls), field write gates, Reject deadline enforced up to the vendor call on the monotonic clock, uncertain-write interlock with a write-ahead in-flight record and guarded manual recovery, one real PLC output per computer, simulated M420 relay. Tested **with fakes only**. MX Component is **not installed** on the development PC: no real MX registration, Open, SetDevice or Close has been executed (section 7, stage B). Not approved for production.

Scope (Owner, 2026-10-16): a simple PLC interface — one Reject output and a product-passage input. Not machinery control.

## 0. Owner decisions (2026-10-20)

| Item | Decision |
|---|---|
| Path | Camera → Windows client → MX Component → Mitsubishi PLC. No MC Protocol; Smart Track V2 manages no PLC IP address or port |
| Component | MX Component Version 4, control **ActUtlType** (not ActMulti, not ActEasyIF), logical station **1** |
| Route | The route saved in the factory's Communication Settings Utility: PC interface Ethernet, PLC CPU FX5U, PLC side interface CPU module (FX5), utility timeout 30000 ms. Owned by the utility, not by Smart Track V2 |
| Reject device | `M420` for this station (confirmed site parameter, with logical station 1). A deployment setting (`Plc:RejectDevice`, or the System & PLC field settings), never in business code; real writes still need authorisation |
| Write semantics (P-15) | `Plc:RejectSignalBehaviour`: `OnOnly` = one `SetDevice("M420", 1)` per authorised Reject event; `Pulse` = 1, then 0 after `Plc:RejectPulseMilliseconds` (20–5000 ms); `Unconfirmed` (default) writes nothing. **Open (updated 2026-11-02):** the PLC engineer could not say whether the PLC resets M420 itself (only "like M2/M3"); the choice is made by the site test (does a second `1` fire again; does M420 reset in GX Works3) |
| Interface agreement | Address M420 and logical station 1 **confirmed**; the signal form (OnOnly or Pulse) is **decided by the site test**. One write per authorised RED either way |
| Engineer readiness (`Plc:FieldInterfaceConfirmed`) | The PLC engineer's confirmation that the PLC program on this machine implements the agreement and the PLC side is ready for **controlled** real writes. Set with `Manage-SmartTrack.ps1 plc-engineering` (with the engineer's name). Not an acceptance result |
| Real-device acceptance | **Not run, not passed.** Decided by the Owner after the controlled site test; never recorded or implied by the software |
| Reject time window | **Not provided.** No value is assumed; the 30 s utility timeout is not a Reject window. `Plc:RejectTimeWindowMilliseconds` has no default and real writes stay disabled without it |

Business rules are unchanged (backend only): PASS no Reject; DUPLICATE, LOW_SCORE, COUNT_TOO_SHORT Reject; NO_READ no Reject; global duplicate detection across Products and Batches; NO_READ only from a complete result with an empty OCR, never from a missing event, a disconnection, a cut-off frame or a format error.

### 0.1 Pending Owner decision: the score limit

The request "Score < 30 is LOW_SCORE" differs from the implementation, which is kept unchanged:

- **Evidence.** `backend/app/domain/scan_event.py` compares `camera_score < min_camera_score` and states that no threshold is built in, "not even 30". `backend/app/application/scan_observations.py` takes the Product's highest Barcode Profile version when the event is recorded and stores its `profile_version_id` in the event receipt; `scan_events.py` evaluates and replays with that stored version. The client submits the Product of the Console's locked context and re-reads the profile when production starts.
- **Option A:** every Product uses a fixed 30 (a backend rule change, contrary to the current per-Product design).
- **Option B:** keep the per-Product profile; the target Product's profile is configured with minimum 30 (a data change through Product Profiles, by an authorised person).

**Not decided.** B is not assumed; no Product data was changed.

## 1. Reject output

| Part | Where | Behaviour |
|---|---|---|
| Configuration | `Configuration/PlcOptions.cs` | Section `Plc`: `Mode` (`Fake` default, `MxComponent`), `RealDeviceWriteApproved`, `LogicalStationNumber` (factory: 1), `RejectDevice` (`M<number>`), `RejectSignalBehaviour` (`Unconfirmed` default, `OnOnly`), `FieldInterfaceConfirmed` (default false), `RejectTimeWindowMilliseconds` (no default; 1–600000), `OperationTimeoutSeconds` (1–30, default 5: how long the client waits for one call; not the utility timeout). Unknown keys and invalid values stop the client at startup |
| Write gate | `PlcOptions.WriteBlockReason` | A real write needs **all** of: `MxComponent`, `RealDeviceWriteApproved`, a valid station and device, `OnOnly`, `FieldInterfaceConfirmed`, a time window. Otherwise nothing is created, opened or written (`DISPATCH_FAILED`) and the panel names the first missing condition. An installed component or a registered class never enables a write |
| Selection | `ServiceCollectionExtensions` | FakePLC unless `MxComponent` **and** approved; one driver per process. No silent fallback: unusable MX Component gives `DISPATCH_FAILED - MX Component (M420)` and an UNAVAILABLE/DISABLED panel |
| Deadline | `Dispatch/RejectDeadline.cs`, `RejectDispatcher`, driver, `StaMxComponentSession` | Measured on the **monotonic** clock (`TimeProvider.GetTimestamp`); wall-clock times are for the record only. Scans carry a monotonic capture stamp (`ScanObservation.CapturedTimestamp`). Real Camera frames are stamped by the adapter (`CameraFrameEvent.Timestamp`) at the same moment as their wall-clock receive time, and the stamp is passed unchanged through `CameraFeed` and `ProductionConsole.EmitCameraResult` (metadata only; protocol and connection unchanged); there is **no wall-clock back-dating**. A frame without a stamp gives a scan without one, for which a windowed driver is never called. Checked: before dispatch-start (not requested when late; request stays PENDING, never sent later), before the driver call, before and after waiting for the device gate (the wait never outlasts the deadline), after session creation and Open, and **on the STA thread immediately before the vendor call**. A windowed driver is never called, and no dispatch-start is requested, for a scan without a monotonic capture stamp, however recent its wall-clock time (fail closed; there is no wall-clock fallback) |
| Driver | `Dispatch/MxComponentRejectDriver.cs` | One request = `SetDevice(<device>, 1)` at most once; never 0, never a pulse, never retried. One call at a time; the session stays open between Rejects; `PrepareAsync` opens at production start (no write). Session creation, Open, SetDevice and Close run off the caller's thread |
| Queued writes | `WriteTicket` in the driver, `StaMxComponentSession` | Each write has one permission: "started" (taken on the STA thread if deadline, interlock, driver state and cancellation still allow) or "abandoned" (taken by the caller that stops waiting). A write abandoned while still queued **never starts**, even when the queue resumes later; its outcome is DISPATCH_FAILED (known not written). A write that has started is UNCERTAIN if it does not answer |
| Interlock | `Dispatch/RejectInterlock.cs` | **Write-ahead:** before each write an in-flight record is written (flushed) to `plc-reject-interlock.json` in the state folder; it is removed after an acknowledged or never-started write. An UNCERTAIN write latches. A record left by a process that ended during a write latches the next start. A record that cannot be written means no write and a latch; one that cannot be read or removed latches. **Resume** (Console, confirmation required) is refused while any PLC call has not returned, never happens automatically when an old call ends, affects only future requests and replays nothing |
| COM binding | `Dispatch/MxComponentCom.cs` | `StaComWorker`: one dedicated STA thread, items strictly in order. `StaMxComponentSession`: every call is one item on it (vendor-neutral, tested with a double). `ActUtlTypeControl`: the ActUtlType object, late-bound (`ActLogicalStationNumber`, `Open`, `SetDevice`, `Close` from the V4 manual), created, called and released (`FinalReleaseComObject`) only on that thread. ProgID from the registry probe (`ActUtlType.ActUtlType`, `ActUtlType64.ActUtlType64`; unconfirmed, not extended) |
| Operator display | `PlcStatusView.cs`, `ProductionConsoleView.cs` | Mode, station, device, availability, first missing write condition, interlock with **Resume Reject output** |

Outcomes (dispatcher semantics unchanged: decision and Reject Request committed first; the backend durably authorises the attempt before any device call; one authorised request per RED; at most one device call per event; a failed report is reported again, the device is never written again):

| Driver result | When | Shown as |
|---|---|---|
| Acknowledged | the vendor call returned 0 | `DISPATCHED` — the write call was acknowledged; **not** a confirmed physical rejection |
| Failed | known not written: a gate unmet, unavailable, session not created, Open failed or did not answer, the gate not free in time, interlock latched, deadline passed (at any check), the write abandoned or refused before it started, in-flight record not written, driver closed | `DISPATCH_FAILED` |
| Uncertain | the vendor call began and its effect is unknown: non-zero code, exception, no answer in time, cancellation after it began. The interlock latches (persisted) and UNCERTAIN is decided first; the session is then closed (Close only) **off the dispatch path**, so a blocking Close/Release does not delay the return or the UNCERTAIN report. Until that clean-up ends it keeps the device gate: no new write, no resume, no concurrent release, no retry | `UNCERTAIN` |

### 1.1 Fault boundaries and limits

- **Once the vendor `SetDevice` has begun, nothing can stop, cancel or undo it.** A timeout only ends the wait; a late answer cannot change the recorded outcome (UNCERTAIN) and does not clear the interlock. Forcing the process to end (a manual recovery step for a hung call) does **not** withdraw a write the PLC may already have received; the next start is latched by the in-flight record.
- **Not exactly-once.** At most one write call per event is made by this client. Whether the PLC performed the physical rejection is not known (no feedback, P-17), and a write of 1 while M420 is still ON may be merged by the PLC (no new edge).
- **Protection scope:** in one process, the device gate and the write permission. Per computer: **one client with real PLC writes** (`RealPlcOutputLock`, a Global named mutex taken at startup in `Program` whenever `Mode=MxComponent` with approval, whatever the state folder; a second such client is refused with exit code 3). It reuses the state folder lock's single-owner protection (`NamedOwnership`: no waiting, in-process set, abandoned mutex passes on). Per state folder: the interlock and in-flight record, also across restarts. The interlock record is **not** a lock. **Not** covered: other computers; two logical stations of the utility routed to the same PLC from different computers; a client whose state folder holds an unresolved interlock while another client with a different folder is started on the same computer later (the output lock prevents them running at the same time, not the latch being carried over) — deployment should use one fixed state folder per station. The backend's DISPATCHING/UNCERTAIN records stay the audit trail: they are not used to restore the block because they carry no operator acknowledgement and the backend may be unreachable at start.
- **Clock:** all Reject timing uses the monotonic stamp taken when the frame (or Fake scan) was received; wall-clock times are only recorded. The adapter, the Console and the dispatcher must use the same `TimeProvider` (one per process in the client).
- **Cost:** two flushed file operations per real write (in-flight record, removal) are added to the Reject path; to be measured in stage C.

### 1.2 Manual PLC test (Settings › PLC › Test; 2026-10-29, uncommitted, tested with the simulated session only)

| Part | Where | Behaviour |
|---|---|---|
| Input and snapshot | `Dispatch/PlcManualTest.cs` `PlcManualTestRequest` | The Logical Station Number box (saved or not) and a separate **Test M bit** box. Only `M<number>` (the Reject device rule); never X, Y, D or another type; value fixed to 1. Invalid input creates no COM object. One immutable snapshot is shown in the confirmation (marked as this test's values; a note when it is the configured Reject bit) and is the one given to the driver |
| Gates | `PlcOptions.ManualTestBlockReason`, `PlcManualTest.BlockReason` | `MxComponent` in effect, the per-start write approval, `OnOnly`, the engineer's readiness confirmation, MX Component registered for this process, interlock not latched, production fully stopped (not running, not starting, no scan still in its flow), no PLC call running. **Not** the Reject time window (it bounds scan capture → Reject; a test has no scan; Owner decision 2026-10-29). Never falls back to the FakePLC. The button shows the first unmet condition |
| Serialisation | `MxComponentRejectDriver.SendManualTestAsync`, `ProductionConsole.TryBeginPlcTest` | The same device gate (taken without waiting: a busy gate refuses), the same STA session factory, write ticket and write-ahead interlock record as a Reject. An open production station is closed first; the test opens its own station, writes once, closes. While a test runs the Console refuses Start and the page locks the PLC inputs, Save and Discard |
| Outcomes | `PlcTestWriteOutcome` | `Acknowledged` (return 0: "PLC write acknowledged — confirm the action on site."; never "rejected"; UI text is English, Owner decision 2026-10-29), `Blocked` (nothing created), `NotCalled` (session or Open failed; Open code shown), `Abandoned` (the wait ended or was cancelled while the write was still queued: withdrawn, never runs later), `Uncertain` (non-zero code, exception, no answer, cancellation after the call began: the persistent interlock latches; nothing is resent). Never writes 0, never retries |
| Records | `plc-manual-test.log` in the state folder | One JSON line when confirmed (not written → the test is not run) and one with the result: test ID, station, device, value, outcome, codes, reason. No scan, Reject Request, attempt, History row or backend call. No credential or connection string |

Tests: `PlcManualTestTests.cs` (simulated session and relay; never the real control).

## 2. Product-passage input (preparation only)

| Part | Where | What it is |
|---|---|---|
| Event | `Plc/PlcProductEvents.cs` `PlcProductEvent` | A local ID and the Windows receive time. No PLC address, edge, counter or correlation key (none is confirmed). Not a scan, and not "scan complete" |
| Source | `IPlcProductEventSource` | Ordered stream of events. Only `SimulatedPlcProductEventSource` exists; no real source, no polling |
| NO_READ rule | `ProductPassageLedger` | The confirmed rule per product event: when its scan cycle is **definitively complete** and no Camera result is attached → `NoReadRequired`, exactly once; never a Reject. The caller supplies both the pairing (attach) and the completion; no timeout, FIFO or cycle number is assumed. Late or second Camera results are reported, not decided |

Not wired into the Console or the Camera path and not part of these rounds: **production Camera/PLC matching and the PLC-driven NO_READ are NOT implemented.** A Camera disconnection without a product event remains a communication FAULT.

## 3. Open items (must not be invented)

| # | Item | Status |
|---|---|---|
| P-16 | ProgID registered by the installed MX Component V4; type library and member signatures; threading model | **Not verifiable here (not installed).** Member names from the manual; ProgIDs unconfirmed |
| P-16a | Whether ActUtlType needs a **message loop** (window/message pump) on its STA thread, and its lifetime rules (Close before release, release after a failed Open) | **Unknown.** The worker relies on the COM-aware wait of a managed STA thread; the generic COM test with `Scripting.Dictionary` proves only the generic late-bound path, not MX compatibility |
| P-16b | Bitness | **x86 is the deployment target**: ActUtlType is expected to be a 32-bit in-process server. x86 publish builds and starts as a 32-bit process; not run against MX Component. AnyCPU/x64 is not assumed to work. The factory PC needs the x86 .NET 10 runtime, or a self-contained x86 publish |
| P-07 | Reject time window; how the PLC associates a request with the physical product | **Not provided** |
| P-15b | Consecutive Rejects and a second write while ON, observed end to end | On-site acceptance (the PLC's own reset after ON is confirmed by the PLC engineer) |
| — | Return codes that prove "nothing was written" | Not provided: every non-zero write return stays UNCERTAIN |
| P-17 | PLC feedback of a physical rejection | None known |
| — | Score limit (section 0.1) | Owner decision pending |
| — | Production API (section 6) | Owner decision pending; blocker |

## 4. Release gates before any real write

1. Stage B1 and B2 (section 7) passed: P-16, P-16a, P-16b closed with evidence.
2. Interface contract and time window confirmed by the factory **before** any write gate is set (C0).
3. Stage C passed in approved isolated conditions, including consecutive Rejects and the measured time budget; only then `FieldInterfaceConfirmed=true` for production, with Owner approval.
4. The production API (section 6) implemented after the Owner's decisions.

## 5. Product events and NO_READ (pending)

The simulated product-event source and `ProductPassageLedger` are kept as they are and are **not** connected to production Camera events. The PLC-driven NO_READ stays pending until these are confirmed: the product-event signal and its meaning; how the end of a scan cycle is indicated; how a Camera result is correlated with a product event; the required timing behaviour. No timeout and no FIFO rule are assumed.

## 6. Production API (blocker; design only, not implemented)

Today scans and dispatch use `FakeScanApiClient` → `/api/v1/internal/fake/...`, mounted only with `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED=true` in development/test, loopback only; production refuses that setting, and the product-configuration, Batch, fixed-field and History endpoints are **not mounted in production** either (`backend/app/main.py`, `if not settings.is_production`). A production run therefore has no API. It must **not** be unblocked by running production as development, relaxing the loopback rule or mounting the Fake routes in production.

**Minimum endpoints** (new router, mounted in production only, under `/api/v1/stations/{station_id}/`, all authenticated as that station):

| Endpoint | Reuses | Notes |
|---|---|---|
| `POST scan-events` | `application/scan_events.py` (`record`/replay), `scan_observations.py`, the event receipt | Same body as today (source_event_id, product_id, batch_id, barcode, score, count, captured_at, camera fields). Idempotent by `source_event_id` + fingerprint: same content → 200 replay, different content → 409. Records the station on the receipt |
| `POST reject-requests/{source_event_id}/dispatch-start` | `application/reject_dispatch.py` | Body: `dispatch_attempt_id`. **Design requirement:** authorised only if the request is PENDING **and** its event was recorded by this station; the authorisation stores station, event and attempt. Same attempt repeated → same answer; another attempt → refused |
| `POST reject-requests/{source_event_id}/dispatch-result` | `reject_dispatch.py` | Body: attempt + outcome. **Design requirement:** accepted only for the station, event and attempt that dispatch-start authorised (all three must match the stored authorisation; anything else is refused and changes nothing); repeating the same report is idempotent; a different outcome for the same attempt → 409 |
| `GET reject-warnings`, and read-only context (factories, products, current profile, batches, effective fixed fields) | existing read services | Read only; the Console needs the context. Configuration writes and History/Excel export stay out of the station API (separate decision) |

**Retries and unknown outcomes:** unchanged semantics. A scan is resent with the same event ID and content; `commit_outcome_unknown` → resend the same event; dispatch-start retried only with the same attempt ID within the same submission, an unknown start is never retried later and never leads to a device call; a lost report is resent with the same attempt and outcome, never a device write. Nothing is dispatched at start-up or from the warning list.

**Station identity (Owner decision; options):**

| Option | How | Pros | Cons |
|---|---|---|---|
| **A (recommended first)** | One random 256-bit key per station, stored hashed in the backend; client keeps it DPAPI-protected (LocalMachine); TLS whenever the backend is not on the same PC | Small; no user platform; easy to revoke per station | Key provisioning and rotation are manual |
| B | Mutual TLS, one client certificate per station from a small local CA | No shared secret on the wire; strong binding | Certificate lifecycle and CA operation on factory PCs |
| C | Windows integrated authentication (domain) behind a reverse proxy | Uses existing accounts | Needs a domain and proxy; heavier deployment |

Operator identity per scan (MVP "operator_session") is separate and not part of this minimum. **Isolation:** a separate `ProductionScanApiClient` behind the same client interface as `FakeScanApiClient`; Fake mode can only call internal routes, production mode only station routes; the backend keeps refusing the internal flag in production. A small migration adds the station to event receipts and reject requests.

**Decisions needed:** deployment topology (backend on the station PC or a server), identity option, key provisioning/rotation, and when operator identity is added. The station–event–attempt binding of dispatch-start and dispatch-result is a requirement, not an option. **Nothing of section 6 is implemented or exposed** until topology and identity are decided.

## 7. Verification stages

| Stage | Status | What |
|---|---|---|
| A. Fake testing | **Executed** (doubles, simulated session and relay, the production STA worker and session with a control double; generic COM path with `Scripting.Dictionary`) | Not an MX integration result |
| B1. Offline SDK check | **Not executed** (no SDK on the development PC). Check program ready: `tools/SmartTrack.MxSdkCheck` (separate x86 console process; README there) | On a PC with MX Component V4, **no PLC or Camera contact, no real-write gates**: process bitness; COM registration, server file version and hash, type library (loaded without registering it); the declared signatures of `Open`, `SetDevice`, `Close` and `ActLogicalStationNumber` compared with the binding's assumptions (never called); creation on a dedicated STA thread; `ActLogicalStationNumber = 1` set and read back; release on the same STA thread; each step's result, time and exception. Never Open, SetDevice, GetDevice or Close; no Utility change; nothing installed or registered. Without the SDK it reports **not executed**; no Fake substitutes for it. Creating the object or setting a station is **not** a communication result, and a successful B1 does not answer P-16a |
| B2. Isolated communication | **Not executed** | Only against an isolated test PLC or a simulation endpoint approved by the PLC engineer, never the production PLC: Open succeeds, `SetDevice` on an agreed **scratch** device, return codes, Close, behaviour when the link drops; whether a message loop is required, and Close/release after a failed Open (P-16a). Installing the SDK or Open to a station that does not exist is not a pass |
| C. Authorised factory testing | **Steps only** | Below |

Stage C (Owner and PLC engineer present; machine in an approved safe state):

0. **Before any write gate is set:** the interface contract is confirmed (logical station 1, M420, ON only, the PLC resets the bit itself). Still to obtain in writing: the behaviour of a second write while ON, consecutive Rejects, and the **allowed time window**. Do not set an arbitrary window to "try" production writes and decide the value afterwards.
1. In the Communication Settings Utility, confirm logical station 1 is the intended FX5U route and run its connection test.
2. Save logical station 1 / M420 / MX Component on the System & PLC page; the PLC engineer runs `Manage-SmartTrack.ps1 plc-engineering --field-interface-confirmed yes --reject-window-ms <factory value> --engineer <name>`; then start with `Start-SmartTrack.ps1 -ApproveRealPlcWrite` for this session only. The page lists the first missing write condition until all are met. Panel: available and enabled. Start production: station opens, **no write** (PLC monitor: M420 unchanged).
3. One RED: M420 ON once; the PLC consumes and resets it; record capture → write acknowledged → M420 ON → reset.
4. Consecutive REDs **in approved isolated conditions**, including one while M420 is still ON. If the PLC merges or misses a request, the stage **fails** and the system is not admitted; it is not patched by writing 1 again, automatic retry or Windows writing 0.
5. PASS and NO_READ: M420 untouched.
6. Link loss during production: UNCERTAIN or DISPATCH_FAILED, interlock latched, nothing resent. Resume is refused while a call is running; after it ends and the item is checked, resume; the next RED writes once. Restart: no old Reject written; a write interrupted by ending the process leaves the client blocked.
7. Report failure (backend unreachable after a write): the report is resent; M420 is **not** written again. Distinguish report retries from device writes in the record.
8. Close the client: M420 untouched (no 0).
9. Measure the end-to-end budget and confirm it fits the agreed window.

## 8. Tests

Existing: `PlcRejectDriverTests.cs`, `MxComponentBindingTests.cs`, `PlcStatusViewTests.cs`, `PlcProductEventTests.cs`. Round 1: `MxComponentRealBindingTests.cs` (STA worker, generic COM path, MX absent, write gates, interlock persistence, simulated relay, lost replies, late answers, crash and restart, report failures, no `SetDevice(..., 0)`). Round 2: `MxComponentTimingAndRecoveryTests.cs` — Open completing after the deadline; a write queued on the STA thread while the deadline passes; a queued write whose caller cancelled or stopped waiting does not run when the queue resumes; close or latch after the checks but before the vendor call; no capture time (fail closed) and the monotonic clock against wall-clock jumps; monotonic capture stamps; resume refused while an uncertain write still runs and never cleared by its end; in-flight record left by a process ending during the write; in-flight record not writable or not readable; a failing release does not keep the gate. Each round-2 safety check was confirmed by removing it and seeing the corresponding test fail. Round 3: `CameraStampAndPlcOutputLockTests.cs` — complete and cut-off frames carry the adapter's monotonic stamp independently of wall-clock jumps; the Console takes the stamp unchanged (no back-dating) and the deadline follows it; a real Camera scan through `CameraFeed` carries its frame's stamp (confirmed by removing the hand-over); the real PLC output lock: one owner in a process, another owner refuses without waiting, an abandoned lock passes on, different state folders do not allow a second owner, the state folder lock keeps its behaviour. The round-2 test of the removed back-dating now checks only Fake scan stamps. Manually: a second process holding the output mutex makes a real-PLC client refuse to start (exit code 3); without it the client starts. Review P1 fixes: a write that raises or returns non-zero while Close blocks returns and reports UNCERTAIN at once with the interlock already persisted, and refuses new writes and resume until the clean-up ends; a fresh record without a monotonic stamp requests no authorisation and never reaches the device (both confirmed by restoring the old behaviour and seeing the tests fail). Round-1 and earlier tests changed by round 2: two dispatcher calls now pass the scan's capture time (a windowed driver is never called without one); the test clock advances the monotonic clock too.

### 1.3 Reject signal "1" / "10", M/Y/D addresses and PLC Test 1/0/10 (2026-10-29, Owner decision; uncommitted; simulated session only)

| Part | Behaviour |
|---|---|
| Reject address | `Plc:RejectDevice` / Settings › PLC accepts one `M<n>` (decimal), `Y<n>` (octal as on the FX5U: Y0–Y7, Y10–Y17; never Y8/Y9) or `D<n>` (the value 1 or 0 is written). Nothing else (no X, no ranges) |
| Signal "1" (`OnOnly`) | Unchanged: one `SetDevice(address, 1)` per authorised RED; never 0; the PLC resets it |
| Signal "10" (`Pulse` + `Plc:RejectPulseMilliseconds` 20–5000) | One `SetDevice(address, 1)`; when acknowledged, after the pulse time one `SetDevice(address, 0)` on the same session, under the same device gate. The in-flight record stays until the 0 is acknowledged (a process ending in between restarts latched). A 0 that is not acknowledged (error code, exception, no answer) latches the persistent interlock with "may still be 1"; the Reject itself is reported DISPATCHED (its 1 was acknowledged); nothing is retried |
| Settings › PLC | Saves address, "1" or "10" and the pulse time (`plc-settings.json`; the pulse time is stored only for "10"); applies at the next start |
| PLC Test | Three buttons on the test address: **1**, **0** (bring back a signal left at 1), **10** (1, then 0 after the entered pulse time). Same gates, confirmation snapshot, interlock and local log (the log records the signal). A "10" whose 0 is not acknowledged is UNCERTAIN and latches |
| Recovery from a signal left at 1 | Check the machine → Resume on the Console → PLC Test **0** on the address |

Tests: `PlcManualTestTests` (production "10" order and pulse time, "1" never writes 0, failed 0 latches and is not retried, Test 0/10 on M/Y/D, pulse time limits), `PlcFieldSettingsTests` ("10" saved/loaded/applied), `MxComponentBindingTests` (behaviour and pulse validation), `PlcRejectDriverTests` (M/Y/D address rules).
