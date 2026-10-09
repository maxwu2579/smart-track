# Smart Track V2 — M0.1 Fix Report

Foundation Hardening and Safe Project Relocation  
Date: 2026-10-08 (Asia/Shanghai)  
Responds to: `M0_REVIEW.md` (decision B, PASS WITH FIXES)  
Active project: `C:\Dev\SmartTrackV2`

## 1. Executive Summary

All five P1 findings from the M0 review are addressed. No P0 existed and none was introduced.

| Finding | Status | Evidence |
|---|---|---|
| P1-01 Backend configuration fails open | Fixed | 33 config tests; the real process exits with code 2 on missing, misspelled or incomplete configuration |
| P1-02 Exception text in backend logs | Fixed | 11 log-safety tests across development, test and production; one additional leak path found and closed |
| P1-03 Client logging blocks, grows, fails silently | Fixed | 31 new xUnit tests; logger rebuilt around a bounded background queue with rolling, retention and a visible health status |
| P1-04 Project inside OneDrive | Fixed | Working copy at `C:\Dev\SmartTrackV2`; hashes verified; original left intact |
| P1-05 No Git repository | Fixed | Local repository initialised, ignore rules verified with `git check-ignore`; no commit, no remote |

Test totals in the relocated project: **pytest 60 passed, xUnit 59 passed, build 0 warnings / 0 errors.** Before M0.1 they were 33 and 28.

No business feature was added. M1 was not started. V1 was not touched. Nothing was committed, pushed or uploaded.

## 2. Original Findings

From `M0_REVIEW.md` section 10:

- **P1-01** — `environment` defaulted to `development`; a misspelled `SMARTTRACK_ENVIRONMNET=production` was ignored, so docs stayed on and the production `installation_id` check never ran.
- **P1-02** — every non-production environment wrote full tracebacks, including the exception message, to the log.
- **P1-03** — the client logger called `File.AppendAllText` on the calling thread, had no size or retention limit, and swallowed write failures.
- **P1-04** — `C:\Users\25795\source` is a junction to `C:\Users\25795\OneDrive\Desktop\Projects\source`, so the project, a 0.75 GiB SDK, the venv and build output sat in a sync tree.
- **P1-05** — no Git repository, so no diff, history or rollback point before M1.
- **P2-01** — Starlette deprecation warning for `httpx`; no full dependency lock. **Not in M0.1 scope; still open.**

## 3. Relocation Details

Preconditions checked before any change:

| Check | Result |
|---|---|
| `C:\Users\25795\source` | Junction → `C:\Users\25795\OneDrive\Desktop\Projects\source` (confirmed) |
| `C:\Dev` and `C:\Dev\SmartTrackV2` | Did not exist; created as plain directories |
| Reparse points on the destination path | None: `C:\` is a fixed NTFS volume; `C:\Dev` and `C:\Dev\SmartTrackV2` have no link type |
| Destination under OneDrive (`C:\Users\25795\OneDrive`) | No |
| Interfering processes (backend, build, test, IDE on this project) | None running; ports 8000/8765 free |

Procedure:

1. Recorded a SHA-256 inventory of the original project (46 files, excluding generated directories).
2. Copied with `robocopy /E`, excluding `.venv`, `.dotnet`, `bin`, `obj`, `__pycache__`, `.pytest_cache`.
3. Copied `.dotnet` separately. Copying was chosen over reinstalling because it needs no download and can be verified byte for byte.
4. Recreated `backend\.venv` with the installed Python 3.12.10 from `requirements-dev.txt`. The old venv was not copied; `pyvenv.cfg` now records the `C:\Dev` path.

Not changed: the `source` junction, OneDrive settings, the original project, and V1. Nothing was installed globally.

## 4. Source Hash Verification

| Set | Original | Destination | Mismatches |
|---|---|---|---|
| Source, configuration, tests, documents (immediately after copy) | 46 files | 46 files | 0 |
| Project-local .NET SDK (`.dotnet`) | 5,577 files | 5,577 files | 0 |

SDK verification beyond hashes: `dotnet.exe` carries a valid Microsoft signature, and `dotnet --info` from `C:\Dev\SmartTrackV2\.dotnet` reports SDK 10.0.401, host 10.0.12, and the NETCore, AspNetCore and WindowsDesktop 10.0.12 runtimes, all resolved from the new path.

Unchanged reference files (identical in both locations):

| File | SHA-256 |
|---|---|
| `M0_REVIEW.md` | `B8C57FA927A11679E72FD61F25F7EE25434CF3E9135DE48D225066466AAD5DF8` |
| `docs/architecture/SMART_TRACK_V2_ARCHITECTURE.md` | `BC24FDAE95C8E71EE47F2E9576D6C6CFAB24424148553D653556B58520057E0F` |
| `docs/architecture/SMART_TRACK_V2_ARCHITECTURE_ADDENDUM.md` | `56263FF09A299EDF16432B81041F650F4C880205AEF88A9357BC37308B852C31` |

At the end of the task the original project was re-hashed against the inventory taken at the start: 46 files, 0 differences. Every difference between the two locations is a deliberate M0.1 change listed in section 9; there is no unexplained mismatch.

## 5. P1-01 Fix — Fail-closed Backend Configuration

Files: `backend/app/config.py`, `backend/app/main.py`, `backend/tests/test_config.py`, `.env.example`, `README.md`.

| Requirement | Implementation |
|---|---|
| Explicit environment | `environment` has no default. A missing value is a validation error with a hint pointing at `SMARTTRACK_ENVIRONMENT` and `.env.example`. |
| Reject unknown `SMARTTRACK_*` variables | A validator compares the process environment against the known settings and rejects anything else. pydantic-settings only did this for the `.env` file, which is why the typo slipped through. |
| Reject unsupported values | `Literal` types, unchanged; now also covered for the environment variable itself. |
| Documented development setup | `Copy-Item .env.example .env`. `.env.example` sets `SMARTTRACK_ENVIRONMENT=development` and says it is required. |
| No silent fallback | `python -m app.main` exits with code 2 and a one-line reason. |
| Production requirements | `installation_id` required; `/docs`, `/redoc`, `/openapi.json` not served; no stack locations in logs. |
| No values in errors | Messages contain setting names only. Unknown variables are reported by name; their values are never read. |

The check runs inside `Settings` itself, so constructing settings directly is fail-closed too, not only `load_settings()`.

One deliberate exemption: names starting `SmartTrack__` (double underscore) are the .NET client's configuration namespace, for example `SmartTrack__ApiBaseUrl`. On Windows they would otherwise collide with the backend prefix. They are ignored by the backend and covered by a test.

Verified against the real process:

```text
no environment        -> exit 2: environment: Field required. Set SMARTTRACK_ENVIRONMENT ...
SMARTTRACK_ENVIRONMNET=production -> exit 2: unknown environment variable(s): SMARTTRACK_ENVIRONMNET
production, no ID     -> exit 2: installation_id is required when environment is production
production over HTTP  -> /docs 404, /redoc 404, /openapi.json 404, /api/v1/health 200
development over HTTP -> /docs 200
```

Regression tests requested, all present: missing environment, misspelled variable, unsupported value (five variants), valid development, valid test, valid production, production without installation ID, production documentation disabled. No license logic was introduced.

## 6. P1-02 Fix — Safe Backend Exception Logging

Files: `backend/app/infrastructure/logging_setup.py`, `backend/app/main.py`, `backend/app/api/middleware.py`, `backend/tests/test_log_safety.py`, `backend/tests/conftest.py`.

The formatter no longer writes exception messages in **any** environment. An error entry now contains:

| Field | Environments | Content |
|---|---|---|
| `error_code`, `correlation_id` | all | stable code and request ID |
| `exception_type` | all | class name only |
| `caused_by` | all | class names of chained exceptions, at most five |
| `stack` | development, test | `file:line in function` for each frame — no message, no arguments, no source lines |

There is no opt-in switch for raw exception text. A switch is a setting that can be left on; the frame locations plus the exception type are enough to find the failing line, and the message can be seen by reproducing under a debugger or in a test.

Because this is done in the formatter, it also covers exceptions logged by other components through the standard logging module.

**Additional leak found during verification.** When a startup hook raises, the web server formats the traceback itself and logs it as an ordinary message, which bypasses exception handling entirely. I reproduced this with a synthetic secret. Nothing in M0 can trigger it, but M1 will add startup code, so the formatter now removes any pre-formatted traceback embedded in a message. After the fix the same reproduction logs `[traceback removed: exception text is not logged]` followed by `Application startup failed. Exiting.`

Tests use four synthetic secrets: one in an exception message, one in a chained exception shaped like a connection string, one in a request body password, one in an `Authorization` header. For development, test and production they assert that none appears in HTTP responses, in captured stderr or stdout, and that every stderr line parses as JSON (a raw traceback would not). Further tests assert that non-production entries remain diagnosable and that production entries have no `stack`. HTTP 500 bodies remain the generic message with the correlation ID.

## 7. P1-03 Fix — Client Logging

Files: `client/SmartTrack.ClientCore/Logging/` (new: `FileLoggerProvider.cs`, `FileLoggerOptions.cs`, `FileLogStatus.cs`, `LogRedactor.cs`), `client/SmartTrack.Client/Program.cs`, `MainForm.cs`, `MainForm.Designer.cs`, `appsettings.json`, `tests/SmartTrack.ClientCore.Tests/FileLoggerProviderTests.cs`.

No logging framework or new package was added. The logger was moved from the WinForms project into ClientCore: it has no UI dependency, and it could not be unit-tested from where it was. This is the only structural change in M0.1.

| Requirement | Implementation |
|---|---|
| No synchronous disk write on the UI thread | A log call formats one line and calls `TryWrite` on a bounded channel. One background task does all file I/O. |
| Bounded queue | `QueueCapacity`, default 2048. |
| Maximum file size | A file rolls before exceeding `MaxFileSizeBytes`, default 5 MiB. A single entry is capped at 4,000 characters. |
| Retention | Only the newest `RetainedFileCount` files are kept, default 10. Disk use is bounded at about 50 MiB by default. |
| Timestamps, levels, components | `2026-10-08T09:28:06.313Z [Information] SmartTrack.Client: ...` |
| Concurrency | Many producers, one writer; no lock is held across I/O. |
| Shutdown | The provider is owned by the DI container, so disposing the host completes the queue and waits up to `ShutdownFlushMilliseconds` (default 2000) for it to drain. |
| Observable failure | `FileLogStatus` holds dropped and lost counts and the failing exception type. The main window shows it on a "Local log" line, refreshed by a UI timer. The first failure also goes to `System.Diagnostics.Trace`. None of this uses the logger that failed. |
| Sensitive values | Exception messages are never written. Values labelled as secrets are masked, both in structured placeholders (`{Password}`, `{AccessToken}`) and in free text (`password=…`, `Authorization: …`, `Bearer …`). |

Documented failure policy:

- **Queue full** — the new entry is dropped and counted. The caller never waits.
- **Write fails** — the entries in that write are dropped and counted; the next entry tries again.
- **Recovery** — the next successful write begins with a line stating how many entries were lost.
- **Shutdown timeout** — whatever is still queued is abandoned and counted.

What is not claimed: the log is not durable. Queued entries are lost if the process is killed, and nothing protects the files from disk failure. The redactor cannot recognise an unlabelled secret.

Tests requested, all present:

| Area | Test |
|---|---|
| Concurrent logging | 8 threads × 500 entries: 4,000 well-formed lines, no loss, no interleaving |
| Rolling files | every file within the size limit; entries complete and in order across files |
| Retention | 300 entries with a 3-file limit leave exactly 3 files within the byte budget, newest kept |
| Queue limits | writer stalled, capacity 4, 10 entries: exactly 6 dropped, the caller returns immediately, the loss is recorded in the file |
| Simulated write failure | failing open: status reports `IOException` and 3 lost entries, nothing throws, logging recovers; plus a real exclusively-locked file |
| Shutdown | dispose flushes 1,000 queued entries; with a stalled disk dispose returns after the configured wait; logging after dispose is counted, not thrown |
| Sensitive data | five secrets through the real logger, eight redaction patterns, three ordinary messages left untouched |

The .NET suite was run eight times consecutively with no failures.

## 8. Git Initialization

Initialised in `C:\Dev\SmartTrackV2` on branch `main`. The old OneDrive project has no `.git`.

`.gitignore` was extended with temporary files (`*.tmp`, `*.temp`, `tmp/`, `~$*`), further key formats (`*.p12`, `*.pem`), `*.backup`, and tool caches. Verified with `git check-ignore -v` — every one of these is ignored:

`.env`, `.env.production`, `backend/.venv/`, `.dotnet/`, `bin/`, `obj/`, `__pycache__/`, `.pytest_cache/`, `logs/`, `*.log`, `*.tmp`, `*.db`, `*.dump`, `*.bak`, `.vs/`, `.idea/`, `secrets/`, `*.pfx`, `appsettings.Local.json`

Confirmed still trackable: `.env.example`, `appsettings.json`, `appsettings.Development.json`, `README.md`.

The complete untracked list was inspected: 52 files at that point, 53 with this report. It contains only source, tests, project files, configuration templates and documents. No file from `.venv`, `.dotnet`, `bin`, `obj` or any cache appears, and there is no `.env`. A pattern scan for credentials outside tests and documents produced one hit, a false positive (`token = correlation_id_var.set(...)`, a context-variable token).

State: no commits, no remote, nothing staged. The baseline commit is left for after independent review, as instructed.

## 9. Files Changed

Relative to the M0 copy. 30 files are byte-identical.

**Added (8)**

- `M0_1_FIX_REPORT.md`
- `backend/tests/__init__.py` — lets tests import shared synthetic values from `conftest`
- `backend/tests/test_log_safety.py`
- `client/SmartTrack.ClientCore/Logging/FileLoggerProvider.cs`
- `client/SmartTrack.ClientCore/Logging/FileLoggerOptions.cs`
- `client/SmartTrack.ClientCore/Logging/FileLogStatus.cs`
- `client/SmartTrack.ClientCore/Logging/LogRedactor.cs`
- `tests/SmartTrack.ClientCore.Tests/FileLoggerProviderTests.cs`

**Modified (15)**

- `.env.example`, `.gitignore`, `README.md`
- `backend/app/config.py`, `backend/app/main.py`, `backend/app/api/middleware.py`, `backend/app/infrastructure/logging_setup.py`
- `backend/tests/conftest.py`, `backend/tests/test_config.py`, `backend/tests/test_errors.py`
- `client/SmartTrack.Client/Program.cs`, `MainForm.cs`, `MainForm.Designer.cs`, `appsettings.json`
- `client/SmartTrack.ClientCore/SmartTrack.ClientCore.csproj` — `InternalsVisibleTo` for the test project

**Removed (1)**

- `client/SmartTrack.Client/Logging/FileLoggerProvider.cs` — replaced by the ClientCore implementation

## 10. Test Results

All run from `C:\Dev\SmartTrackV2` with the relocated SDK and the rebuilt venv.

| Check | Result |
|---|---|
| `dotnet --info` | SDK 10.0.401, runtimes 10.0.12, resolved from `C:\Dev\SmartTrackV2\.dotnet` |
| `dotnet build SmartTrackV2.sln` | Succeeded, 0 warnings, 0 errors |
| `dotnet test SmartTrackV2.sln` | 59 passed, 0 failed, 0 skipped |
| `python -m pytest` | 60 passed; 1 Starlette deprecation warning (P2-01) |
| `GET /api/v1/health` | HTTP 200, `{"status":"ok","service":"smart-track-backend","version":"0.1.0"}` — contract unchanged |
| Correlation ID | A supplied valid ID is echoed in header and logs; an invalid one is replaced with a UUID |
| Error response | 404 returns `{"error_code":"not_found","message":"Not Found","correlation_id":"m01-body-check"}` with the same ID in the header; 405 likewise |
| WinForms client | Started, window "Smart Track V2" visible, health check succeeded against the local backend, closed normally with exit code 0 |
| Client log | `client-20261008-0001.log` contains start, health check and "Client stopped", so the shutdown flush works |

All tests use synthetic data. Only loopback addresses were contacted.

Not verified:

- The backend was stopped by terminating the process, so a Ctrl+C shutdown of the live process was not observed in this run. The shutdown hook runs under the test client, and the M0 review observed a clean Ctrl+C shutdown.
- The "Local log" line was exercised only in its `OK` state through the real window. The failing state is covered by unit tests of `FileLogStatus`, not by looking at the window.
- The client's invalid-configuration dialog was not opened interactively.

## 11. Remaining Risks

**Process and environment**

- Two copies of the project now exist. The OneDrive copy is the untouched M0 state and is kept as the rollback copy; editing it by mistake is the main practical risk. Deleting or archiving it is your decision and was not done.
- `C:\Users\25795\source` still points into OneDrive. Anything else created there will be synced.
- There is no baseline commit yet, so M0.1 itself has no history until one is made.
- `.dotnet` (about 770 MiB) is duplicated in both locations.
- No `.env` was created. The backend will not start until `.env.example` is copied, by design.

**Backend**

- A crash before logging is configured, such as an import error, is still printed by Python as a plain traceback.
- When a startup hook fails, the sanitised entry no longer says which exception it was. Startup code added in M1 should catch and log its own failures.
- Any unrelated tool that sets a `SMARTTRACK_*` variable on the machine will stop the backend from starting. That is the intended fail-closed behaviour, but it can surprise.

**Client**

- Redaction is a safety net keyed on labels. It will over-redact harmless values such as `TokenCount=5`, and it cannot catch a secret logged without a label.
- One M0-format file, `client-20261008.log`, remains in `%LOCALAPPDATA%\SmartTrackV2\logs`. It counts toward retention and will be removed by it in time.

**Open findings**

- **P1**: none remaining.
- **P2-01** (httpx deprecation warning, no full dependency lock): open, unchanged.
- Review items 6–8 (license time semantics, entitlement mapping, management roles, expiry policy, deployment topology, unattended operation) are business decisions, not code, and remain open.

## 12. Whether M1 Is Ready for Independent Review

**M0.1 is ready for independent review.** M1 has not been started and there is nothing of M1 to review.

After M0.1 is reviewed, two things stand between this state and starting M1:

1. A baseline commit in `C:\Dev\SmartTrackV2`, so M1 changes can be diffed.
2. The decisions in `M0_REVIEW.md` section 11, items 6 and 7: license validity and time-zone semantics, whether perpetual licenses exist, the entitlement and feature-to-permission mapping, who may manage licenses, expiry and read-only policy, and confirmation that M1 uses local license authority.

Not done in this task: no M1 work, no commit, no push, no remote, no upload, no change to V1, no change to the junction or OneDrive, no deletion of the original project.
