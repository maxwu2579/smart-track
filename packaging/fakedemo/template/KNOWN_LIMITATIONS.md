# Known limitations and unresolved risks / 已知限制与未解决风险

**INTERNAL FAKE DEMO — CANDIDATE — NOT PRODUCTION READY**

## Unresolved crash risk / 未解决的崩溃风险

- **`SmartTrack.Client.exe` exited with `0xC0000005` (access violation in `coreclr.dll`; managed stack `ListView.WndProc` → `DefWndProc`) once, during UI Automation of the History list at 300 % scaling (2026-10-16). The root cause is UNKNOWN. It is NOT fixed in this package.**
  客户端曾在 UI 自动化读取 History 列表时以 `0xC0000005`（访问冲突）退出一次，根因未知，本包**未修复**。
- It did not occur in the first manual Demo session (2026-10-16, about 3.5 minutes). Whether it can occur during longer manual use is not known. Start-DEMO detects and reports the exit code; it does not prevent the crash.
- If it happens: note the time, the last action and the screen; keep `%LOCALAPPDATA%\SmartTrackV2-FakeDemo\run\logs\`, `%LOCALAPPDATA%\SmartTrackV2\logs\` and the Windows Event Viewer → Application entries (Application Error / .NET Runtime). Optional, administrator only: enable Windows Error Reporting LocalDumps for `SmartTrack.Client.exe` to capture a crash dump.
- After a crash, the backend is stopped by Start-DEMO; data already committed in the database stays committed.

## Validation status / 验证状态

- Each build is checked by **non-GUI packaging checks** (files, checksums, configuration, script syntax, guard logic, refusal paths). The build never launches the client.
- First Owner manual session (2026-10-16, candidate 1 of the same application source): Setup created the Demo database and applied 0001–0008; Start verified the Demo database and started backend and client; 7 scans (4 RED, each dispatched once by FakePLC), configuration changes and History searches worked; the client closed normally (exit code 0) and the backend stopped gracefully; no new error or crash event.
- **The complete 24-step manual checklist (`OWNER_VERIFICATION_ZH.md`) has NOT passed.**
- **Not yet confirmed manually:** Excel export from the Demo, Fixed Field editing, FakePLC Failure/Timeout, Stop-DEMO, Reset-DEMO, the refusal checks (duplicate Start, bare exe), and a session of 15 minutes or more (`OWNER_VERIFICATION_ZH.md`).
- Test evidence: backend 1582/1582 and .NET 707/707 at M3-3 (`7a3a781`); .NET 708/708 including the M3-4 test (Owner-reported); the M3-4 integration test 1/1 on its own; targeted real-window M3-3 Excel E2E 9/9 (stopped at the Save dialog, incomplete). Automated real-window Excel acceptance remained incomplete; UI overwrite and cancellation are NOT VERIFIED.

## Scope / 范围

- Fake only: FakeCamera, FakePLC, synthetic data. No real Camera/PLC adapter exists; the backend's only scanner mode is `fake`.
- `DISPATCHED` means the FakePLC adapter acknowledged one call. Nothing confirms a physical rejection.
- No authentication, users, roles or licences (Phase 2). Configuration and Fake endpoints are protected only by the loopback-only rule: any program of any user on this PC can call `127.0.0.1:18080` while the Demo runs.
- Plain HTTP on loopback; no TLS.
- Seeded RED scans leave `PENDING` Reject Requests that are shown as warnings and are never dispatched (by design: nothing is dispatched from the warning list or after a restart).
- Barcodes are globally unique and permanent: every demonstrated Barcode stays occupied until Reset.

## Packaging and environment / 打包与环境

- Requires Python **3.12 x64** for Setup (the bundled wheels are cp312 win_amd64) and a local PostgreSQL with an administrator login for the one-time Setup.
- The Demo password is protected with DPAPI for the current Windows account: another account, or the same account on another PC, must run Setup again (Setup re-keys the Demo role).
- Setup sends the generated Demo role password to PostgreSQL in `CREATE/ALTER ROLE ... PASSWORD`; if the server logs all statements, it may appear in the PostgreSQL server log. It is a synthetic, local, non-administrator credential.
- The client writes its log to `%LOCALAPPDATA%\SmartTrackV2\logs` (fixed in the client code), shared with a developer client on the same account. Its state folder is separated (`%LOCALAPPDATA%\SmartTrackV2-FakeDemo\client-state`).
- Only one Demo per Windows account. The client's single-instance rule is per state folder.
- `-ExecutionPolicy Bypass` is used for the Demo scripts' own PowerShell process only.
- If the Start window is closed while the client runs, the backend keeps running until the client is closed and `Stop-DEMO.cmd` is run.
- The process-ownership check relies on PID + start time + executable path recorded by Start-DEMO; processes not recorded are never stopped.
- The Python venv launcher starts the real interpreter as a child process; Stop handles both, but a forced stop is the fallback only after a 20 s grace period.
- Python dependencies are locked in this package (`backend/requirements-demo.lock.txt`), not in the source repository (`requirements.txt` pins top-level packages only).

## Follow-up work (not in this package) / 后续工作

1. Make the client log directory configurable (or follow `StateDirectory`) so a Demo never shares logs with a developer client.
2. Move the Demo guard module's checks into the regular backend test suite (today they run as packaging checks, `packaging/fakedemo/checks`).
3. Pin the .NET SDK used for release builds (the repository-local SDK is used).
4. Investigate and resolve the `0xC0000005` client crash before any production use.
