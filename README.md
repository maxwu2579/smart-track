# Smart Track V2

Barcode tracking system: **C# / .NET 10 / WinForms client → HTTPS JSON API → Python / FastAPI backend → PostgreSQL** (database arrives in a later milestone).

This repository is at the **M0 baseline — Project Foundation, completed** (Phase 0), including the M0.1 hardening and the M0.2 logging foundation: a buildable, testable skeleton with configuration, logging, an API skeleton and tests. It contains no business functionality. The Phase 1 internal MVP is planned and not implemented.

The design is defined by the documents in [`docs/architecture/`](docs/architecture/): the architecture, its addendum, and the [MVP requirements and revised roadmap](docs/architecture/SMART_TRACK_V2_MVP_REQUIREMENTS.md), which takes precedence where they differ. The first two were unmodified copies of the reviewed originals at the M0 baseline and have since been amended with pointers to the third. Read them before changing structure. The independent M0 review is [`M0_REVIEW.md`](M0_REVIEW.md); the responses to it and to the follow-up review are [`M0_1_FIX_REPORT.md`](M0_1_FIX_REPORT.md) and [`M0_2_FIX_REPORT.md`](M0_2_FIX_REPORT.md).

## Location

The working copy lives at `C:\Dev\SmartTrackV2`, a plain local directory. Keep it outside OneDrive and other synced folders: the project-local SDK, the virtual environment and build output do not belong in a sync tree, and `.gitignore` does not stop a sync client.

## Project structure

```text
SmartTrackV2/
  SmartTrackV2.sln
  global.json                     # pins the .NET 10 SDK band
  Directory.Build.props           # warnings are errors for all .NET projects
  .env.example                    # backend example configuration
  client/
    SmartTrack.Client/            # WinForms UI + composition root (DI, config)
    SmartTrack.ClientCore/        # UI-independent: configuration, backend HTTP access, file logging
  backend/
    app/
      main.py                     # composition root, startup/shutdown
      config.py                   # central configuration and validation
      api/                        # routers, error responses, request middleware
      application/                # use cases (empty in M0)
      domain/                     # barcode rules and policies (empty in M0)
      infrastructure/             # structured logging (persistence comes later)
    tests/                        # pytest
  tests/
    SmartTrack.ClientCore.Tests/  # xUnit
  docs/architecture/              # architecture, addendum, MVP requirements + roadmap
```

Layer boundaries to preserve: Client UI → ClientCore → Backend API → Application → Domain, with Infrastructure behind Application. Business rules (validation, duplicate detection, permissions, licensing) live in the backend only and are never re-implemented in C#.

## Prerequisites

- Windows 10/11 x64
- .NET 10 SDK (10.0.x)
- Python 3.12 or newer (3.13 is the architecture's target; this milestone was built and verified on 3.12)

No database, scanner, or network access beyond package restore is needed.

This working copy carries its own SDK in the git-ignored `.dotnet/` folder, so `dotnet` is not on PATH. Use `.\.dotnet\dotnet.exe` wherever a command below says `dotnet`, or install the .NET 10 SDK system-wide.

## Backend

Set up once:

```powershell
# 1. Project-local virtual environment (never copy one from another location)
cd backend
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements-dev.txt

# 2. Local development configuration
cd ..
Copy-Item .env.example .env
```

Step 2 is required. The backend **does not start without an explicit environment**: there is no default, and a missing, misspelled or unsupported setting stops startup with exit code 2. `.env.example` selects `development`; `.env` is git-ignored.

Start it:

```powershell
cd backend
.\.venv\Scripts\python.exe -m app.main
```

It listens on `http://127.0.0.1:8000` by default.

- Health: `GET http://127.0.0.1:8000/api/v1/health`
- Interactive API docs (not served in production): `http://127.0.0.1:8000/docs`

Stop it with Ctrl+C.

## Client

Start the backend first, then:

```powershell
dotnet run --project client\SmartTrack.Client
```

`dotnet run` uses the Development environment (see `Properties/launchSettings.json`). A window titled "Smart Track V2" opens and shows the configured backend URL, the result of a health check, and the health of the local log file. If the backend is not running, the window still opens and reports that the backend is not reachable.

To run the built `SmartTrack.Client.exe` directly, set `DOTNET_ENVIRONMENT=Development` first; without it the client runs as Production, which has no API URL configured and refuses to start with a configuration message. With the project-local SDK, also set `DOTNET_ROOT` to the `.dotnet` folder.

## Tests

```powershell
dotnet build SmartTrackV2.sln
dotnet test SmartTrackV2.sln

cd backend
.\.venv\Scripts\python.exe -m pytest
```

All tests use synthetic data. HTTP tests use in-memory transports; the file-logger tests write to a throw-away folder under the user's temp directory. No test opens a network connection, touches equipment, or contacts a real service.

## Configuration

### Backend

Read from `SMARTTRACK_*` environment variables, then a `.env` file in the repository root, then built-in defaults.

| Setting | Default | Notes |
|---|---|---|
| `SMARTTRACK_ENVIRONMENT` | **none — required** | `development`, `test` or `production` |
| `SMARTTRACK_LOG_LEVEL` | `INFO` | `DEBUG`, `INFO`, `WARNING`, `ERROR` |
| `SMARTTRACK_HOST` / `SMARTTRACK_PORT` | `127.0.0.1` / `8000` | local development bind address |
| `SMARTTRACK_INSTALLATION_ID` | unset | stable identifier of this backend instance; required in production; not a credential |
| `SMARTTRACK_DEPLOYMENT_MODEL` | `single_instance_prototype` | only supported value |
| `SMARTTRACK_LICENSE_AUTHORITY_MODE` | `local_admin` | only supported value; license checks arrive in Phase 2 |
| `SMARTTRACK_SCAN_AUTH_MODE` | `operator_session` | only supported value; device authentication is a separate, future concept |
| `SMARTTRACK_SCANNER_MODE` | `fake` | only supported value |
| `SMARTTRACK_FEATURE_PRINT_ENABLED`, `..._REPORT_ENABLED`, `..._AI_ENABLED` | `false` | must stay `false`; the modules do not exist |
| `SMARTTRACK_DATABASE_URL` | unset | placeholder, unused in M0, masked wherever settings are printed |

Configuration fails closed:

- `SMARTTRACK_ENVIRONMENT` must be set. Nothing falls back to development.
- Any other `SMARTTRACK_*` name — in the process environment or in `.env` — is rejected, so a typo such as `SMARTTRACK_ENVIRONMNET` stops startup instead of being ignored. Names beginning `SmartTrack__` (double underscore) are the .NET client's settings and are left alone.
- Unsupported values are rejected. Error messages name the setting, never its value.
- In production the backend additionally requires `SMARTTRACK_INSTALLATION_ID`, does not serve `/docs`, `/redoc` or `/openapi.json`, and omits stack locations from logs.

The four mode settings and three feature flags only reserve configuration boundaries described in the architecture addendum; nothing is enforced by them in M0. A feature flag is not an entitlement and not a permission.

### Client

Read from `client/SmartTrack.Client/appsettings.json`, then `appsettings.{Environment}.json`, then environment variables (for example `SmartTrack__ApiBaseUrl`). The environment is taken from `DOTNET_ENVIRONMENT` and defaults to `Production`.

| Setting | Notes |
|---|---|
| `SmartTrack:ApiBaseUrl` | absolute http/https URL without credentials or query string; https required in Production. Development file uses `http://localhost:8000`. No production value is shipped. |
| `SmartTrack:HttpTimeoutSeconds` | 1–300, default 10 |
| `Logging:LogLevel:Default` | standard .NET logging levels |
| `Logging:File:MaxFileSizeBytes` | largest size of one log file, and of one entry if below 8 KiB; 1024–104857600, default 5 MiB |
| `Logging:File:RetainedFileCount` | log files kept; 1–100, default 10. Twice this number is the hard limit when old files cannot be deleted |
| `Logging:File:QueueCapacity` | entries waiting to be written; 1–65536, default 2048 |
| `Logging:File:ShutdownFlushMilliseconds` | how long shutdown waits for the queue to drain; 0–30000, default 2000 |

Unknown keys under `SmartTrack` and invalid values stop the client at startup with a message. The client holds no database settings, credentials or license data.

## Logging and errors

### Backend

One JSON object per line on stderr with `timestamp` (UTC), `level`, `component`, `correlation_id`, `message`. Each request is logged with method, route template, status and latency — never the query string or body.

Exceptions are logged without their message in every environment, because exception text routinely contains request data, credentials and connection strings. An error entry carries:

- `error_code` and `correlation_id`
- `exception_type`, and `caused_by` (the types of chained exceptions)
- outside production only, `stack`: the file, line and function of each frame

To see the exception message itself, reproduce the failure under a debugger or in a test. There is deliberately no switch that writes raw exception text to the log.

### Client

Files are written to `%LOCALAPPDATA%\SmartTrackV2\logs\client-YYYYMMDD-NNNN.log`, one line per entry with UTC timestamp, level and component.

- **Non-blocking.** A log call formats the entry and puts it on a bounded in-memory queue; one background task writes to disk, one unbuffered write per entry. The UI thread never waits for the disk.
- **Entry size.** One entry is at most 8 KiB of UTF-8, or `MaxFileSizeBytes` if that is smaller. A longer entry is cut between characters and ends with `...[truncated]`; the timestamp, level, component and exception type are kept. An entry is never split across files.
- **File size and count.** A file rolls before it would exceed `MaxFileSizeBytes`, so no file exceeds it. Before a new file is created, older files are deleted so that at most `RetainedFileCount` exist (50 MiB in total by default).
- **Ownership.** Only files named exactly `client-YYYYMMDD-NNNN.log` are managed. Anything else in the folder is never deleted.
- **Queue full.** The new entry is refused and counted.
- **Write failure.** The entry and the rest of its batch are lost and counted; the next entry tries again. The next successful write starts with a line saying how many entries were lost.
- **Retention failure.** If an old file cannot be deleted (for example it is open in another program), logging continues, the failure is reported, and deletion is retried with every write. If undeletable files reach twice `RetainedFileCount`, no new file is created and entries are lost, reported as a write failure `LogStorageLimit`, until deletion succeeds. The size guarantee therefore is: at most `2 × RetainedFileCount × MaxFileSizeBytes` in files this logger owns. It does not cover other files in the folder or a disk that is already full.
- **Observable.** The main window's "Local log" line shows `OK`, or one of: not writing (with the failure type and entries lost), writing but old files cannot be deleted, or stopped after a shutdown timeout. The first failure of each kind is also sent to `System.Diagnostics.Trace`. Counters are available on `FileLogStatus`.
- **Sensitive values.** Exception messages are never written (type only). Values labelled as secrets — `password=…`, `Authorization: …`, `Bearer …`, a `{Password}` or `{Token}` placeholder — are replaced with `[REDACTED]`. This is a safety net and cannot recognise an unlabelled secret.

Shutdown, when the client closes:

1. New entries are refused from that moment.
2. The client waits up to `ShutdownFlushMilliseconds` for queued entries to be written.
3. If that times out, logging is abandoned: no further write is started, and everything not yet handed to the operating system is counted as dropped. A write already in progress cannot be cancelled; it is counted as *uncertain* until the call returns, then as written or lost.

Every accepted entry therefore ends as exactly one of written, lost to a write failure, dropped at shutdown, or uncertain; an entry is never counted twice and never reported as dropped if it might still be written.

The log is diagnostic, not durable: entries still queued are lost if the process is killed, "written" means the operating system accepted the data, not that it reached the disk, and nothing protects the files against disk failure.

### Shared

- **Correlation ID**: the backend echoes a well-formed `X-Correlation-ID` request header, or generates one. It appears in the response header, in every error body and in the logs. The client generates one per call and shows it as "Reference".
- **Error body** for every API error:

  ```json
  { "error_code": "not_found", "message": "Not Found", "correlation_id": "…", "details": [ { "field": "…", "message": "…" } ] }
  ```

  `details` appears only for request validation errors. Unhandled errors return a generic message; the cause goes to the log only.

Do not log passwords, tokens, credentials, connection strings, request bodies or raw barcode values.

## Version control

A local Git repository exists in this directory with no remote. `.gitignore` excludes secrets (`.env`, key and certificate files), the virtual environment, the project-local SDK, build output, caches, logs, temporary files, and database files and backups.

## What this milestone includes

- Solution with WinForms client, ClientCore library and xUnit tests
- Client dependency injection, layered configuration with validation, bounded background file logging, clean shutdown
- FastAPI application with `/api/v1` prefix, `GET /api/v1/health`, fail-closed central configuration, structured logging that never records exception text, standard error responses, correlation IDs, startup/shutdown hooks
- Reserved configuration boundaries for installation identity, deployment model, license authority, scan authentication mode, scanner mode and feature availability
- pytest and xUnit suites

## What it does not include

Database tables or migrations, authentication, users and roles, permissions, customer licenses and entitlements, device authentication, the scanner abstraction and fake scanner, real scanner integration, barcode validation, duplicate detection, batches, scan events, barcode records, camera or PLC communication, reject requests, history, Excel or CSV export, print, reports, AI, Tailscale or any production deployment.

## Known limitations

- The backend serves plain HTTP on localhost. TLS is a deployment concern for a later milestone.
- A crash before logging is configured (for example an import error at startup) is printed by Python as an ordinary traceback, outside the structured log.
- If application startup or shutdown code raises, the web server reports it as a pre-formatted traceback. The log formatter removes that text, so the entry says only that a traceback was removed; startup code added later should catch and log its own failures to stay diagnosable.
- The client has one window and no Presenter layer yet; it will be introduced with the first real screen.
- `production` cannot be meaningfully run: the only supported scanner mode is `fake` and no production values exist in this repository.
- The backend test client emits a deprecation warning from Starlette about `httpx`; tests pass. Revisit when dependencies are next updated.
- Python dependencies are pinned at the top level only; there is no full lock file yet.

## Roadmap

The proposed revised roadmap is MVP-first. It is defined in [`docs/architecture/SMART_TRACK_V2_MVP_REQUIREMENTS.md`](docs/architecture/SMART_TRACK_V2_MVP_REQUIREMENTS.md) (sections 11–12) and summarised here.

| Phase | Content | State |
|---|---|---|
| 0 | M0 foundation and baseline | Completed |
| 1 — Internal MVP Core | Factory Barcode Profile, Batch lifecycle, local PostgreSQL, FakeCamera and parsing, Score / Count / Duplicate validation, NO_READ handling, FakePLC and logical Reject request flow, History ON/OFF, History query with colour status, Excel export | Not started |
| 2 — Production Readiness | Authentication, roles and permissions, customer licence and entitlements, production device identity, real Camera / PLC integration and safety verification, optional cloud connection and sync | Not started |
| 3 — AI and Mobile | Local AI Server, summary and anomaly reports, read-only mobile monitoring | Not started |

Phase 1 uses fake devices and synthetic data only. Authentication, permissions and customer licensing were previously planned first (as "M1"); they now follow the internal MVP and remain mandatory before any customer production deployment. Cloud services are not part of the internal MVP and must never be required for local duplicate detection.
