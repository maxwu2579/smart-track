# Smart Track V2 — Internal Fake DEMO 0.1.0 release note

**INTERNAL FAKE DEMO — CANDIDATE — NOT PRODUCTION READY**

Status: **FROZEN FOR INTERNAL USE · ACCEPTED WITH NOTES · NOT PRODUCTION READY**. Git tag `fakedemo-v0.1.0` (local, annotated) on the source commit recorded in `RELEASE_MANIFEST.json`. The ZIP's SHA-256 is in the `.zip.sha256` file next to the ZIP and in the tag message.

This is an internal baseline for demonstrations with FakeCamera, FakePLC and synthetic data. It is not a production release, it connects to no real Camera or PLC, and it does not certify that the known client crash is fixed.

## What it contains

Phase 1 internal MVP in Fake mode: Factory, Product and versioned Barcode Profiles; Batches; global Duplicate detection; Score / Count / NO_READ evaluation; one FakePLC Reject dispatch per RED; History ON/OFF; extra Camera fields; operator fixed fields; History query and tab; Excel export. One-click Demo tools (Setup, Start, Stop, Reset, Verify) with a dedicated, identity-checked local Demo database (`smarttrack_fakedemo`).

## Passed

- Automated: backend 1582/1582 and .NET 707/707 at M3-3 (`7a3a781`); .NET 708/708 including the M3-4 test (Owner-reported, result file not retained); M3-4 integration test 1/1; M3-4 targeted cross-process Fake E2E regression 9/9 (reported by the independent reviewer); 68/68 non-GUI packaging checks on this package.
- Owner manual acceptance (2026-10-16), Owner-confirmed PASS: Setup and Start; History Search, Load More, Refresh and page switching; Fixed Field editing; Excel export; normal client closure (exit code 0 in both sessions); duplicate Start protection. No Windows crash or error event during either Demo session.

## Not verified

- A 15-minute continuous session; the Reset confirmation cases; the direct client EXE refusal; FakePLC Failure/Timeout; Stop-DEMO from a second window. The complete 24-step checklist (`OWNER_VERIFICATION_ZH.md`) has **not** passed.
- Fixed Field editing is Owner-confirmed but not visible in the Demo logs.
- M3-3 Excel real-window UI Automation remained incomplete; UI overwrite and cancellation are not verified; 150 % DPI is not verified.

## Known risks

- **`SmartTrack.Client.exe` `0xC0000005`** (access violation in `coreclr.dll`, stack `ListView.WndProc`) once, during UI Automation of the History list at 300 % scaling. Root cause unknown; **not fixed**. Not seen in the manual sessions.
- The client build is not bit-for-bit reproducible across build folders (path-derived type names in `SmartTrack.ClientCore.dll`; same source and behaviour).
- See `KNOWN_LIMITATIONS.md` for the full list.

## Next

Real Camera and PLC adapter development starts from this baseline (Phase 2). Nothing in this package is configured for real devices.
