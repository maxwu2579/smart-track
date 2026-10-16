# Smart Track V2 — Phase 2: Mitsubishi PLC adapter (development)

> Status: **in development; disabled by default; never connected to a PLC.** Branch `feature/plc-mx-component`; scaffold committed as `52dce64` (independent read-only review: PASS, no P0/P1); WinForms status `656e4bb` (accepted with notes). Binding preparation: the COM registration probe and the shutdown coordination are implemented; the ActUtlType call binding is **not** (MX Component is not installed on the development PC). Real Reject writes are **disabled** until the signal behaviour is confirmed (section 3). Not approved for production.

Scope (Owner, 2026-10-16): a simple PLC interface — one Reject output and a product-passage input. Not machinery control.

Confirmed factory interface (existing factory application): driver MitsubishiMxComponent, interface `ActUtlType`, logical station 1, Reject signal configurable (currently `M420`). No MC Protocol or other network protocol is used.

## 1. Reject output

| Part | Where | Behaviour |
|---|---|---|
| Configuration | `Configuration/PlcOptions.cs` | Section `Plc`. `Mode` = `Fake` (default) or `MxComponent`. The real driver also needs `RealDeviceWriteApproved=true`, `LogicalStationNumber` (0–1023, as set in the MX Component Communication Setup Utility; the factory uses station 1) and `RejectDevice` = one internal relay bit `M<number>` (for example `M420`, `M430`). `RejectSignalBehaviour` = `Unconfirmed` (default and the only value accepted in this build; `OnOnly` is reserved and refused at startup). Unknown keys and invalid values stop the client at startup |
| Selection | `ServiceCollectionExtensions` | `IRejectDriver` is the FakePLC unless `MxComponent` **and** approved; one driver per process |
| Driver | `Dispatch/MxComponentRejectDriver.cs` | Writes only with a confirmed signal behaviour: with `Unconfirmed` it opens nothing and writes nothing (`DISPATCH_FAILED`). With `OnOnly` (tests only in this build) one request = `SetDevice(<RejectDevice>, 1)` once. Never writes OFF, never pulses (no ON-then-OFF policy exists). Never retries. Calls one at a time, each bounded by `OperationTimeoutSeconds` (default 5). Closing the driver never closes a session a call is still using (section 4) |
| Vendor seam | `IMxComponentSession` / `IMxComponentSessionFactory` | Only `Open`, `SetDevice`, `Close` of MX Component's `ActUtlType`. The session owns its threading as the installed SDK requires |
| COM binding (preparation) | `Dispatch/MxComponentCom.cs` | `ComMxComponentSessionFactory` (the registered factory) asks `MxComponentComProbe`, which reads the COM registration only (`WindowsComRegistrationSource`, HKEY_CLASSES_ROOT, 32-bit and 64-bit views; read-only, creates no object): not Windows, not installed, registered for the other bitness only (architecture mismatch: an in-process 32-bit server cannot be loaded by the 64-bit client), registry unreadable, or registered (with its threading model). It creates **no** session in any case: the call binding is added only after validation with the installed SDK. ProgIDs looked for: `ActUtlType.ActUtlType`, `ActUtlType64.ActUtlType64` — unconfirmed; a wrong name only makes MX Component look not installed |
| Operator display | `Presentation/PlcStatusView.cs`, `SmartTrack.Client/ProductionConsoleView.cs` | Read-only "PLC (Reject output)" panel: the mode (FakePLC, or MX Component with logical station), the configured Reject signal, and MX Component availability ("MX Component unavailable (SDK binding missing)" when the binding is absent). The FakePLC outcome/delay controls are hidden when MX Component is selected. Nothing on screen can select a mode or approve a write: configuration only |
| Result rows | `Presentation/ScanRow.cs`, `RejectDispatcher` | Each dispatch text names the driver used: `FakePLC` (wording unchanged) or `MX Component (M420)`; a real-mode RED never shows FakePLC or a simulated success. DISPATCHED always says "not a confirmed physical rejection" |

Outcomes (unchanged dispatcher semantics: one authorised request per RED, at most one driver call per event, never resent):

| Driver result | When | Shown as |
|---|---|---|
| Acknowledged | MX Component returned 0 for the write | `DISPATCHED` — the API acknowledged the write; **not** a confirmed physical rejection |
| Failed | known that nothing was written: signal behaviour not confirmed, MX Component unavailable or its session could not be created (including an exception), the station could not be opened (error code, exception or no answer), a previous call still running, driver closed, driver not approved | `DISPATCH_FAILED` |
| Uncertain | the write was attempted and its effect is unknown: a non-zero return code, an exception, no answer in time (the station is then closed and reopened for the next request) | `UNCERTAIN` |

PASS and NO_READ never reach the driver (no Reject request exists for them).

## 2. Product-passage input (preparation only)

| Part | Where | What it is |
|---|---|---|
| Event | `Plc/PlcProductEvents.cs` `PlcProductEvent` | A local ID and the Windows receive time. No PLC address, edge, counter or correlation key (none is confirmed). Not a scan, and not "scan complete" |
| Source | `IPlcProductEventSource` | Ordered stream of events. Only `SimulatedPlcProductEventSource` exists; no real source, no polling |
| NO_READ rule | `ProductPassageLedger` | The confirmed rule per product event: when its scan cycle is **definitively complete** and no Camera result is attached → `NoReadRequired`, exactly once; never a Reject. The caller supplies both the pairing (attach) and the completion; no timeout, FIFO or cycle number is assumed. Late or second Camera results are reported, not decided |

Not wired into the Console or the Camera path: **production Camera/PLC matching and the PLC-driven NO_READ are NOT implemented.** A Camera disconnection without a product event remains a communication FAULT.

## 3. Missing factory and SDK details (must not be invented)

| # | Item | Status |
|---|---|---|
| P-16 | MX Component version and installation; the ProgID actually registered (`ActUtlType` 32-bit or `ActUtlType64` for the 64-bit .NET 10 client); COM apartment threading; licensing | **Not installed here** (no ActUtlType registration found). Registration probe implemented; call binding not implemented |
| P-15 | Write semantics. **Unresolved:** the Owner understood that Windows sets the bit and the PLC resets it; an existing factory screen describes HIGH -> 100 ms -> LOW. The PLC engineer must confirm ON only, or ON then OFF (and then the width), and whether a handshake or busy bit exists; who may configure the Reject device | **Unresolved: real writes disabled** (`RejectSignalBehaviour` only `Unconfirmed`) |
| — | The actual Reject device (M420 or M430), the logical station's route (Ethernet module, CPU type, network/station numbers in the Communication Setup Utility) | Not provided |
| — | Which MX Component return codes prove that nothing was written (today every write error is UNCERTAIN) | Not provided |
| P-07 | Time budget from scan to Reject; how the PLC associates the request with the physical product | PLC engineers |
| P-17 | Any PLC feedback that a product was actually rejected | None known |
| new | Product-passage signal: which device or event, its edge, whether a counter or sequence number exists, whether it is pushed or must be read, and when a scan cycle is definitively complete | Not provided |

## 4. Mandatory release gates before any real MX Component write

The scaffold cannot write (no binding). Before a real binding is enabled, all of the following are required, reviewed and tested with the real SDK:

1. **Shutdown and in-flight writes (independent review finding) — implemented, tested with doubles; to be re-checked with the real SDK.** The call that holds the session owns it. `Dispose()` closes the session itself only when no call is running (bounded by the operation timeout); when a call is running, including one that did not answer in time, it returns at once and that call closes the session when it ends. Requests after closing write nothing. A call's outcome is never changed by closing.
2. **Timeouts stay UNCERTAIN.** A write without a definite answer is UNCERTAIN, recorded as such, and never retried automatically — also across a restart.
3. **No automatic retry of any ambiguous outcome**, including after a session is reopened.
4. **Threading per the real SDK.** `ActUtlType`/`ActUtlType64` apartment and bitness requirements (P-16) are implemented inside the session binding, not guessed here.
5. **Return codes.** Only codes documented as "nothing was written" may become DISPATCH_FAILED; all others stay UNCERTAIN.
6. **Signal behaviour (P-15).** ON only, or ON then OFF, confirmed by the PLC engineer; only then is a value other than `Unconfirmed` accepted, and an ON-then-OFF policy, if required, is designed, reviewed and tested separately.
7. **The call binding**, validated on a PC with MX Component installed: ProgID, bitness, apartment threading, `ActLogicalStationNumber`/`Open`/`SetDevice`/`Close` behaviour, return codes.
8. **Owner approval and factory details** of section 3: the Reject device, the logical station route and the timing budget.

## 5. Product events and NO_READ (pending)

The simulated product-event source and `ProductPassageLedger` are kept as they are and are **not** connected to production Camera events. The PLC-driven NO_READ stays pending until these are confirmed: the product-event signal and its meaning; how the end of a scan cycle is indicated; how a Camera result is correlated with a product event; the required timing behaviour. No timeout and no FIFO rule are assumed.

## 6. Safety

- FakePLC by default; no `Plc` section in any settings file; two switches (`Mode=MxComponent` and `RealDeviceWriteApproved=true`) select the real driver, and a confirmed `RejectSignalBehaviour`, which this build refuses, is also needed for any write.
- Only `M` bits, one configured device, value 1 only; no reads, no resets, no other devices.
- The build cannot write to a PLC at all: no session is ever created (no call binding) and the signal behaviour cannot be confirmed by configuration.

## 7. Tests

`PlcRejectDriverTests.cs` (26, local double of `ActUtlType`): FakePLC default; approval required; device validation (`M420`, `M430` valid; other device types, lower case, leading zeros, padding refused); station required; unknown keys refused; approved configuration selects the MX driver, which refuses while MX Component is unavailable; ON written once per request, never OFF; open failure = FAILED with no write; error code / exception = UNCERTAIN, never resent, station reopened; a hung write = UNCERTAIN and blocks further writes until it ends; PASS and NO_READ write nothing, each RED writes once through the existing dispatcher; the same authorisation handled concurrently writes once; an UNCERTAIN write is reported UNCERTAIN to the backend. `PlcProductEventTests.cs` (7): ordered simulated events; Camera result present → no NO_READ; no Camera result → NO_READ exactly once; Camera disconnected → one NO_READ per product event; no product event → nothing; any completion order; late and second Camera results not attached. `PlcStatusViewTests.cs` (10): Fake mode text and controls kept; a signal configured in Fake mode shown as not written; MX Component not installed shown as "MX Component unavailable: not installed on this PC" with the FakePLC controls hidden; an unconfirmed signal behaviour shown as writes DISABLED even when MX Component is available; an available double names the signal without claiming a physical rejection; describing the status opens and writes nothing; default dependencies resolve to the FakePLC; Fake-mode row wording unchanged; a real-mode RED row says `DISPATCH_FAILED - MX Component (M420)` (never FakePLC, never DISPATCHED) while PASS and NO_READ rows have no dispatch; an available double writes once and names `MX Component (M430)`. `MxComponentBindingTests.cs` (21): not installed = unavailable and no write; registered for the other bitness only = architecture mismatch (64-bit and 32-bit client); a matching registration is reported with its threading model but no session is created; unreadable registry and non-Windows unavailable without an exception; the Windows registry reader finds a standard class and nothing for an unknown ProgID (read-only); default dependencies use the probe and the panel explains why; startup accepts only `Unconfirmed`; with it an approved driver opens and writes nothing; the configured logical station (0, 1, 1023) is the one opened; a session that cannot be created or an open that throws or does not answer is a known failure with no write; a cancelled request during a write is UNCERTAIN and not resent; closing the driver while Open is pending (late Open succeeds or fails) never lets that request write: DISPATCH_FAILED, session closed once after Open returns; closing the driver during a write or after a write that did not answer never closes the session under it, and the call closes it when it ends; closing an idle driver closes the session once; closing concurrently with requests (25 rounds) never closes a busy session and closes every session once.
