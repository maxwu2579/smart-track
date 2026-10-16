# Smart Track V2 — Phase 2: Mitsubishi PLC adapter (development)

> Status: **in development; disabled by default; never connected to a PLC.** Branch `feature/plc-mx-component` (from the Camera milestone `8cfae00`). MX Component is **not installed** on the development PC, so the vendor binding is not implemented. Not approved for production.

Scope (Owner, 2026-10-16): a simple PLC interface — one Reject output and a product-passage input. Not machinery control.

## 1. Reject output

| Part | Where | Behaviour |
|---|---|---|
| Configuration | `Configuration/PlcOptions.cs` | Section `Plc`. `Mode` = `Fake` (default) or `MxComponent`. The real driver also needs `RealDeviceWriteApproved=true`, `LogicalStationNumber` (0–1023, as set in the MX Component Communication Setup Utility; the factory uses station 1) and `RejectDevice` = one internal relay bit `M<number>` (for example `M420`, `M430`). Unknown keys and invalid values stop the client at startup |
| Selection | `ServiceCollectionExtensions` | `IRejectDriver` is the FakePLC unless `MxComponent` **and** approved; one driver per process |
| Driver | `Dispatch/MxComponentRejectDriver.cs` | One request = `SetDevice(<RejectDevice>, 1)` once (signal ON). Never writes OFF, never pulses, never resets: the PLC program owns the reset and the mechanical action. Never retries. Calls one at a time, each bounded by `OperationTimeoutSeconds` (default 5) |
| Vendor seam | `IMxComponentSession` / `IMxComponentSessionFactory` | Only `Open`, `SetDevice`, `Close` of MX Component's `ActUtlType`. The only factory in this build, `UnavailableMxComponentSessionFactory`, refuses every request before anything is written |

Outcomes (unchanged dispatcher semantics: one authorised request per RED, at most one driver call per event, never resent):

| Driver result | When | Shown as |
|---|---|---|
| Acknowledged | MX Component returned 0 for the write | `DISPATCHED` — the API acknowledged the write; **not** a confirmed physical rejection |
| Failed | known that nothing was written: MX Component unavailable, the station could not be opened (or did not answer), a previous call still running, driver not approved | `DISPATCH_FAILED` |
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
| P-16 | MX Component version and installation; `ActUtlType` (32-bit) or `ActUtlType64` for the 64-bit .NET 10 client; COM apartment threading; licensing | **Not installed here; binding not implemented** |
| P-15 | Write semantics: ON only (Owner: Windows issues the request, the PLC owns the reset) — confirm that no pulse width, handshake or busy bit is expected; who may configure the Reject device | Partly confirmed |
| — | The actual Reject device (M420 or M430), the logical station's route (Ethernet module, CPU type, network/station numbers in the Communication Setup Utility) | Not provided |
| — | Which MX Component return codes prove that nothing was written (today every write error is UNCERTAIN) | Not provided |
| P-07 | Time budget from scan to Reject; how the PLC associates the request with the physical product | PLC engineers |
| P-17 | Any PLC feedback that a product was actually rejected | None known |
| new | Product-passage signal: which device or event, its edge, whether a counter or sequence number exists, whether it is pushed or must be read, and when a scan cycle is definitively complete | Not provided |

## 4. Safety

- FakePLC by default; no `Plc` section in any settings file; two switches (`Mode=MxComponent` and `RealDeviceWriteApproved=true`) for a real write.
- Only `M` bits, one configured device, value 1 only; no reads, no resets, no other devices.
- The build cannot write to a PLC at all until an MX Component binding is added, reviewed and approved.

## 5. Tests

`PlcRejectDriverTests.cs` (26, local double of `ActUtlType`): FakePLC default; approval required; device validation (`M420`, `M430` valid; other device types, lower case, leading zeros, padding refused); station required; unknown keys refused; approved configuration selects the MX driver, which refuses while MX Component is unavailable; ON written once per request, never OFF; open failure = FAILED with no write; error code / exception = UNCERTAIN, never resent, station reopened; a hung write = UNCERTAIN and blocks further writes until it ends; PASS and NO_READ write nothing, each RED writes once through the existing dispatcher; the same authorisation handled concurrently writes once; an UNCERTAIN write is reported UNCERTAIN to the backend. `PlcProductEventTests.cs` (7): ordered simulated events; Camera result present → no NO_READ; no Camera result → NO_READ exactly once; Camera disconnected → one NO_READ per product event; no product event → nothing; any completion order; late and second Camera results not attached.
