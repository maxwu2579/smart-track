# Smart Track V2

> **本分支 `edition/no-login` 是无登录版**：去掉了登录、账号、角色权限和授权码（License），打开软件即可使用全部功能；站点凭据（工位认证）仍保留。版本号以 `-nl` 结尾。带登录和授权的正式版在 `main`。

现场故障排查：[现场出问题时如何发送诊断包](docs/operations/现场出问题时如何发送诊断包.md)。

**2026-10-29 update:** MX Component 5.002C is installed on the development PC. On 2026-10-28 the separate x86 MX bench connected to an actual FX5U, read D registers and wrote M1=1; the owner/engineer observed the Y0 indicator illuminate. This does **not** validate the formal client's Test, production RED→PLC chain, production M420, or real camera. See [maintenance and field-test notes](docs/operations/MAINTENANCE_AND_FIELD_TEST.md). Older phase descriptions below are historical evidence, not a current hardware acceptance statement.

Barcode tracking system: **C# / .NET 10 / WinForms client → HTTPS JSON API → Python / FastAPI backend → PostgreSQL**.

Status: Phase 0 (M0 foundation, with the M0.1 hardening and the M0.2 logging foundation) is complete, and the Phase 1 internal MVP is implemented in **Fake mode only** (FakeCamera, FakePLC, synthetic data): the PostgreSQL infrastructure (1.1A), Factory, Product and versioned Product Barcode Profile (1.1B), Batch records with their Product associations (1.1C), the global Barcode store with event receipts (1.1D), the Fake scanning slice with scan decisions, Reject Requests, FakePLC dispatch and the History setting (1.1E, commit `ca602fe`), the operator screens (1.1F, commit `89a6404`), and dynamic traceability (1.1G): extra Camera fields (M1, `0e3a387`), operator fixed fields (M2, `68df96e`), the History query and Windows History tab (M3-0 to M3-2, `9565293`, `6f5d71e`) and the Excel export (M3-3, `7a3a781`), each ACCEPTED WITH NOTES. The 1.1G closure (M3-4 final acceptance and M4 Fake end-to-end acceptance, [contract section 11.8](docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md)) is ACCEPTED WITH NOTES; the complete manual Demo checklist has not passed. The internal Fake DEMO 0.1.0 is frozen for internal use as tag `fakedemo-v0.1.0` (accepted with notes, not production-ready). An internal Fake DEMO package is built from this repository (see [Internal Fake DEMO package](#internal-fake-demo-package)). No real Camera or PLC is connected and nothing is approved for production.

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
    SmartTrack.ClientCore/        # UI-independent: configuration, backend HTTP access, file logging, Fake station (FakeCamera, FakePLC, dispatcher)
  backend/
    app/
      main.py                     # composition root, startup/shutdown
      config.py                   # central configuration and validation
      api/                        # routers, error responses, request middleware
      application/                # use cases (empty in M0)
      domain/                     # barcode rules and policies (empty in M0)
      infrastructure/             # structured logging, PostgreSQL engine/session/transactions
    alembic.ini                   # migration tooling; holds no connection URL
    migrations/                   # Alembic environment and revisions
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

No scanner or network access beyond package restore is needed. PostgreSQL is optional at this stage: the backend starts and the tests run without it (the integration tests are then skipped), and only the database-dependent parts need it. See [Database](#database).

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

- Health (liveness, never touches the database): `GET http://127.0.0.1:8000/api/v1/health`
- Readiness (the database answers): `GET http://127.0.0.1:8000/api/v1/health/ready` — `503` when the database is not configured or not reachable
- Interactive API docs (not served in production): `http://127.0.0.1:8000/docs`
- History export: `GET /api/v1/history/scans/export.xlsx` with the History filters (`batch_id`, `product_id`, `recorded_from`, `recorded_to`, `barcode`, `result`, `reason`). Omitting `template_id` keeps the built-in, immutable **Standard** Excel export unchanged. At most 100 000 rows; otherwise `422 export_too_large` and no file. Production requires the station credential and enforces its Factory scope; all endpoints are loopback-only.
- Optional Factory export templates: Settings → **EXPORT TEMPLATES** configures ordered columns, editable headers, repeated sources, a fixed UTC offset (default `UTC+08:00`) and Excel/CSV format. Core columns and recorded `fixed:<name_key>` / `camera:<name_key>` values are supported; missing fields remain blank. Editing templates is allowed while production runs and never changes recorded scans or their classification. Template edits and deletes require `expected_version`; conflicts reload without overwriting.
- History → **Template** → **Export...** uses the applied search, remembering the selection per Factory on this computer. Excel templates use `export.xlsx?template_id=<UUID>`; CSV templates require `export.csv?template_id=<UUID>`. A format mismatch returns `422 export_template_format_mismatch`. A missing template is refused and the list refreshed; it never silently exports Standard instead. Template times use their fixed offset, with seconds; numeric count/version cells stay numeric in Excel.
- CSV is UTF-8 with BOM, every field quoted and CRLF record separators. Formula-like text (including headers) is prefixed with an apostrophe. Excel may reinterpret long numbers or leading zeros when opening CSV; the CSV itself retains the original text. Both formats are fully generated before download, with no automatic retry and no partial destination replacement.
- `X-SmartTrack-Export-Blanks` is percent-encoded JSON, for example `{"columns":[{"header":"BRAND","blank":120}],"more":0}` (encoded on the wire). It reports up to ten nonzero missing-column counts, descending, for fixed/camera fields and Batch only. History shows this advisory after a successful save. Template Excel's `Export` worksheet includes all eligible columns' blank counts, template/version/time zone and the number of scans with incomplete traceability; Standard has no new metadata or blank header.
- Template API: `GET/POST /api/v1/factories/{factory_id}/export-templates`, `GET/PUT/DELETE /api/v1/export-templates/{template_id}` and `GET /api/v1/factories/{factory_id}/export-template-sources`. Delete takes `?expected_version=n`. Production scopes both template IDs and Factory IDs. Database migration `0011` creates only `export_templates`; existing history and template-free exports are preserved.

Stop it with Ctrl+C.

## Database

The backend uses a local PostgreSQL through SQLAlchemy 2 and psycopg 3. Installing PostgreSQL, creating the database and creating its login are manual steps; nothing in this repository installs a service, creates or drops a database, or migrates one at startup.

Configure it in the git-ignored `.env`:

```text
SMARTTRACK_DATABASE_URL=postgresql://USER:PASSWORD@127.0.0.1:5432/DATABASE
```

- Only `postgresql://` and `postgresql+psycopg://` URLs with a host, a database name and (if given) a port from 1 to 65535 are accepted. Anything else stops startup. There is no SQLite or in-memory fallback.
- The URL is a secret. It is masked wherever settings are printed, and it never appears in an error message, an API response or a log line.
- Without it the backend still starts and `/health` answers; anything that needs the database fails with a clear error and `/health/ready` returns `503`.
- Starting the backend opens no connection. The application owns one connection pool and closes it at shutdown.

Migrations are run explicitly, from the `backend` directory:

```powershell
.\.venv\Scripts\python.exe -m alembic upgrade head        # apply
.\.venv\Scripts\python.exe -m alembic upgrade head --sql  # print the SQL, connect to nothing
```

Revisions so far:

| Revision | Content |
|---|---|
| `0001` | Empty baseline: Alembic's `alembic_version` table and no application table. |
| `0002` | `factories`, `products` and `barcode_profile_versions` (Phase 1.1B). Downgrading it drops the three tables with their rows. |
| `0003` | `batches` and `batch_products` (Phase 1.1C), plus a unique constraint on `products (id, factory_id)` that the association refers to. Downgrading it drops the two tables with their rows and removes that constraint. |
| `0004` | `event_receipts` and `global_barcodes` (Phase 1.1D). Requires a UTF-8 database. Downgrading it drops the two tables with their rows, which discards the uniqueness keys: never downgrade a database whose keys matter. |
| `0005` | `scan_decisions`, `reject_requests`, `scan_history` and `history_setting_changes` (Phase 1.1E, Gate A). Alters no existing table. Downgrading it drops the four tables with their rows; keys and event receipts remain. |

### Product configuration (Phase 1.1B)

| Table | Holds | Rules enforced by the database |
|---|---|---|
| `factories` | `code`, `name` | `code` unique; no blank or padded code or name |
| `products` | `factory_id`, `code`, `name` | belongs to one Factory; `code` unique within its Factory |
| `barcode_profile_versions` | `product_id`, `version_number`, `min_camera_score`, `expected_camera_count`, `barcode_format` | version numbers unique per Product; threshold and count required, with no default; count at least 1; threshold finite; format is a JSON object |

- A profile version is written once and never changed or deleted. A change to a Product's limits is a new version; the highest version number is the one in force. Later scan records will store the ID of the version that evaluated them.
- Nothing supplies a built-in Score threshold or Expected Count. A profile cannot be stored without both, and a Product without a profile answers with an error (`barcode_profile_not_configured`), never with default limits.
- The Barcode format options are not specified yet, so the only accepted `barcode_format` is the empty object `{}`.
- Records can be created and read. There is no update and no delete.

Endpoints, under `/api/v1`:

| Method and path | Purpose |
|---|---|
| `POST /factories`, `GET /factories`, `GET /factories/{factory_id}` | Create, list, read a Factory |
| `POST /factories/{factory_id}/products`, `GET /factories/{factory_id}/products`, `GET /products/{product_id}` | Create, list, read a Product |
| `POST /products/{product_id}/barcode-profile-versions` | Add the next profile version |
| `GET /products/{product_id}/barcode-profile-versions`, `GET .../barcode-profile-versions/{version_number}` | List versions, read one |
| `GET /products/{product_id}/barcode-profile` | The version in force; `404` when the Product has none |

The product configuration endpoints above and the Batch endpoints below have no authentication, because authentication arrives in Phase 2. Until then they are restricted to this machine:

- **Production:** the endpoints are not mounted at all.
- **Development and test, configuration:** `SMARTTRACK_HOST` must be a loopback IP address. `0.0.0.0`, a LAN address or a host name (including `localhost`) stops startup.
- **Development and test, every request:** the endpoints answer `403` unless the connection is loopback at both ends: the local address it was accepted on and the peer address. This holds even if the server is started another way, for example `uvicorn app.main:create_app --factory --host 0.0.0.0`. The `Host` header and forwarding headers (`X-Forwarded-For`, `Forwarded`, `X-Real-IP`) are never used for this decision.

This is not authentication. Any program or user on the same machine can use the endpoints, and a reverse proxy, port forward or tunnel on the same machine that relays outside traffic to the backend makes that traffic look local. Do not put one in front of a development or test backend.

Several design points behind these endpoints are proposals awaiting owner approval (one Factory per Product, append-only versions, the identifying `code`, the numeric limits); see the MVP requirements, section 6 and items P-04, P-11 and P-32.

### Batches (Phase 1.1C)

| Table | Holds | Rules enforced by the database |
|---|---|---|
| `batches` | `factory_id`, `code` | belongs to one Factory; `code` unique within its Factory; no blank or padded code |
| `batch_products` | `batch_id`, `product_id`, `factory_id` | one row per Batch and Product; both must belong to the same Factory; neither end can be removed or moved to another Factory while the row exists |

- A Factory has many Batches. A Batch can be associated with several Products, and a Product with several Batches.
- The association names no profile version. Each Product keeps its own versioned Barcode Profile, and a Batch is never tied to one Product or one profile.
- A Batch has no status. Opening, closing and reopening a Batch, how many may be open, and what happens to a scan when none is open are undecided (MVP requirements, P-12 and P-13) and are not implemented.
- The association is a record only. Whether it limits which Products may be scanned in a Batch is undecided (P-12); nothing enforces it.
- Records can be created and read, and a Product can be added to a Batch. There is no update, no removal of an association and no delete.
- A Batch has no effect on Barcode uniqueness. No Duplicate key exists yet, and none will be scoped by Batch.

Endpoints, under `/api/v1`, with the same restrictions as the configuration endpoints (not mounted in production, loopback connections only):

| Method and path | Purpose |
|---|---|
| `POST /factories/{factory_id}/batches`, `GET /factories/{factory_id}/batches`, `GET /batches/{batch_id}` | Create, list, read a Batch |
| `PUT /batches/{batch_id}/products/{product_id}` | Associate a Product with a Batch. Safe to repeat: `201` when new, `200` when it already existed; `409` (`product_factory_mismatch`) for a Product of another Factory |
| `GET /batches/{batch_id}/products` | Products associated with a Batch |
| `GET /products/{product_id}/batches` | Batches a Product is associated with |

Proposals in this increment that await owner approval: the Batch `code` being unique per Factory, and a Batch being limited to Products of its own Factory.

### Global Barcode store and event receipts (Phase 1.1D)

The contract for this increment is [`docs/architecture/SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md`](docs/architecture/SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md).

| Table | Holds | Rules enforced by the database |
|---|---|---|
| `global_barcodes` | `barcode`, `first_source_event_id`, `created_at` | the Barcode is the primary key for the whole database (no Factory, Product or Batch in it); compared byte for byte (`"C"` collation); 1 to 256 Unicode code points; one key per event |
| `event_receipts` | `source_event_id`, fingerprint and its version, `product_id`, `profile_version_id`, optional `batch_id`, `barcode_claim`, `created_at` | one receipt per source event; the claim is `FIRST_OCCURRENCE`, `DUPLICATE` or `NOT_APPLICABLE` |

- This is the duplicate and idempotency component only. It does not evaluate Camera Score, Camera Count or format rules, produces no PASS or RED result and creates no Reject request. Those belong to the next increment, which extends the same database transaction.
- A Barcode is kept and compared exactly as received: case, spaces, leading zeros and the Unicode representation all matter. Nothing is trimmed or normalized. More than 256 Unicode code points is refused.
- The first recorded observation of a non-empty Barcode occupies the key, whatever its Score and Count. A later observation with another event ID is `DUPLICATE`, in any Product, Batch or Factory of the same database.
- The same `source_event_id` sent again with the same content returns the original receipt (it is never a duplicate of itself). The same ID with different content is refused with `409` (`idempotency_conflict`) and changes nothing.
- The receipt and the key are written in one transaction. A failed or rolled-back transaction leaves neither.
- When the commit outcome is unknown, the backend looks the receipt up once by `source_event_id`. If that does not settle it, the answer is `500` (`commit_outcome_unknown`): send the same event again with the same ID. Never generate a new ID for the same observation, which would turn it into a false duplicate.
- An empty Barcode (empty read) leaves a receipt and occupies no key. Whitespace-only text is refused, because whether it is an empty read is undecided (MVP requirements, P-09).
- Rows of both tables are never updated or deleted: there is no expiry, no clean-up job and no release of a key. Both are kept whether History is on or off (the History switch itself is not built yet).
- A receipt holds no Barcode text, Score or Count, only a SHA-256 fingerprint of them. It is not scan history and cannot be searched by Barcode.
- The Product context is supplied explicitly by the caller, as test scaffolding. In production the operator selects the active Product (MVP Requirements, section 20); the details still open (P-28) and what happens to a result without a usable Product context (P-29) are undecided. A Product that does not exist or has no profile version is refused and nothing is written; that refusal is not a scan outcome.

Internal Fake-only endpoints, under `/api/v1/internal/fake`:

| Method and path | Purpose |
|---|---|
| `POST /scan-observations` | Record one synthetic observation (`source_event_id`, `product_id`, optional `batch_id`, `barcode`, `camera_score`, `camera_count`). `201` when recorded, `200` when it is a replay |
| `GET /scan-observations/{source_event_id}` | Read a receipt. `404` means it is not there now; after an unknown commit outcome that is not proof it was never committed |

These endpoints have no authentication and are more restricted than the configuration endpoints:

- They exist only when `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED=true`. The default is `false`.
- Setting it to `true` with `SMARTTRACK_ENVIRONMENT=production` is a configuration error and the backend does not start. The router is never mounted in production either.
- Loopback connections only, checked on the connection itself and never on request headers, as for the configuration endpoints.
- The same limitation applies: do not expose them through a local proxy, tunnel or port forward.
- **Use only with a development or test database.** Every Barcode recorded occupies a key permanently; there is no way to release it.

### Fake scanning slice, backend (Phase 1.1E, Gate A)

The contract for this increment is [`docs/architecture/SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md`](docs/architecture/SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md). Only the backend half exists. Nothing calls a camera or a PLC: the backend never calls a device, and the FakePLC of this slice will live in the client.

| Table | Holds | Rules enforced by the database |
|---|---|---|
| `scan_decisions` | result (`PASS`, `RED`, `NO_READ`), three reason flags, whether History recorded the scan | one per event receipt; `RED` exactly when at least one reason applies |
| `reject_requests` | original Barcode text, dispatch state, attempt ID, dispatch timestamps | at most one per decision; state and timestamps consistent; no index on the Barcode |
| `scan_history` | Barcode, Camera Score, Camera Count and capture time as received | one per decision; the Barcode is not unique here |
| `history_setting_changes` | each change of the History setting | append-only; the newest row is in force |

- **Evaluation**, in the backend only. `LOW_SCORE`: Camera Score strictly below the minimum of the scan's Product. `COUNT_TOO_SHORT`: Camera Count strictly below its Expected Count. `DUPLICATE`: the Barcode already occupied the global key. Equality with a limit is not a reason, and a Count above the Expected Count is not a reason. An empty Barcode is `NO_READ` and nothing else. All applicable reasons are kept. No limit is built in (30 is never used), the Count is never replaced by the Barcode's length, and format rules are not evaluated (P-11).
- **One transaction** writes the event receipt, the Barcode claim, the decision, one Reject Request for a `RED` decision and, while History is on, one History row. A failed transaction leaves none of them.
- **Profile version.** The version in force when an event is first processed is recorded and never re-evaluated: a replay returns the original decision and limits even if a newer version exists.
- **Replay and conflict** work as in 1.1D. A scan event and a 1.1D observation use different fingerprint versions, so an event ID used by one kind is a conflict for the other.
- **History** is on until a change is recorded. Off stops new History rows and nothing else: keys, receipts, decisions and Reject Requests are written as before, a `RED` scan's Barcode is kept on its Reject Request, and no existing History is deleted. Replay never reads History.
- **Reject Request states**: `PENDING` → `DISPATCHING` → `DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN`. A request accepts one client-generated attempt ID, ever; starting records it durably before the client may call the driver. `DISPATCHED` means the adapter reported success, not that anything was physically rejected. The backend never dispatches, resends or expires a request, and no timeout exists (P-07). Requests not in `DISPATCHED` are listed as warnings, newest first and one bounded page at a time; every page states the total number of warnings and whether more remain. A paging cursor must name a stored Reject Request with its stored creation time; anything else is `422`.
- **Unknown commit outcome**: reconciled once by `source_event_id`; otherwise `500` (`commit_outcome_unknown`). It is never a result: nothing may be shown as PASS and nothing dispatched until the same event is confirmed.

Internal Fake-only endpoints, under `/api/v1/internal/fake`, with the same restrictions as the 1.1D endpoints (opt-in setting, rejected by production, loopback only):

| Method and path | Purpose |
|---|---|
| `POST /scan-events`, `GET /scan-events/{source_event_id}` | Process one synthetic scan event (`201` new, `200` replay); read its committed outcome |
| `GET /history-setting`, `PUT /history-setting` | Read and change the History setting |
| `POST /reject-requests/{source_event_id}/dispatch-start` | Authorise one dispatch attempt; answers `authorised: true` or `false` |
| `POST /reject-requests/{source_event_id}/dispatch-result` | Record `DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN` for that attempt |
| `GET /reject-requests/{source_event_id}` | One Reject Request |
| `GET /reject-requests/warnings?limit=&cursor=` | One page (1 to 200 rows, default 50) of the Reject Requests not in `DISPATCHED`, newest first, with `total_count`, `has_more` and `next_cursor` |

Held positions on undecided items, none of which is a production rule: the Product and optional Batch are supplied by the test caller (P-28); an unusable Product context is refused and nothing is written (P-29); a Batch has no lifecycle and its Product association is not checked (P-12, P-13); any finite Score and non-negative Count is evaluated as received (P-06).

Proposals in increment 1.1D that await owner approval: counting the 256-character limit in Unicode code points; refusing whitespace-only text until P-09 is decided; a UUID as the event ID; the Batch being optional on an observation.

Code that needs the database uses `Database.transaction()` (`app/infrastructure/database.py`). What the caller knows afterwards:

| Result | Meaning |
|---|---|
| The block exits normally | The commit was acknowledged; the work is saved. |
| `DatabaseCommitOutcomeUnknownError` | The commit was sent and no definite answer came back (for example the connection dropped). The work **may or may not** be saved. |
| Any other exception | Nothing was saved: the block raised, the server rejected the commit (`DatabaseTransactionError`), or the connection was lost before the commit was sent (`DatabaseUnavailableError`). |

An unknown outcome is never reported as "not saved" and nothing is retried automatically. Future scan workflows must write a stable event ID with their data and, after an unknown outcome, look that ID up in the database before deciding whether to retry. The Phase 1.1D observation component does this: see the section above.

## Client

Start the backend first, then:

```powershell
dotnet run --project client\SmartTrack.Client
```

`dotnet run` uses the Development environment (see `Properties/launchSettings.json`). A window titled "Smart Track V2" opens and shows the configured backend URL, the result of a health check, and the health of the local log file. If the backend is not running, the window still opens and reports that the backend is not reachable.

### Operator areas in Fake mode (Phase 1.1F)

The window has one backend status line, a Factory selector and three tabs. Everything below is Fake mode: FakeCamera, FakePLC and synthetic data. Contract: [`docs/architecture/SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md`](docs/architecture/SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md).

| Area | What it does |
|---|---|
| Header | **One** backend status: `REACHABLE - last answer <time>`, `NOT REACHABLE - checked <time>` or `UNKNOWN`. An answer older than 30 seconds is shown as `UNKNOWN (stale)` and the backend is asked again. **Check backend** asks at once |
| Factory selector | Preselected when exactly one Factory exists; with several the operator chooses. Disabled while the Batch is locked |
| Product Profiles | **Create Factory** (also the way out of an empty database: nothing is created automatically), create a Product, see the limits in force, **Save as new version**, read-only version history. Read-only while production is running in the window |
| Batches | List and create Batches, see the Products associated with a Batch, add an association, hand a Batch to the Console. A Batch has no status and no lock in the database |
| Production Console | Select the Product and the Batch, **Lock Batch** by hand, then **Start Production**. Start is unavailable until the Batch is locked and never locks it. While running the context is frozen and **Emit Scan** is available. **Stop Production** ends scanning in this window only (no equipment is stopped) and keeps the lock; the Product can then be changed and production started again under the same Batch. **Unlock Batch** is available only while stopped and asks for confirmation |

Start Production is also unavailable while a save of limits sent from this client for the selected Product is not settled: under way, ended without a known outcome, or confirmed but not yet read back. A save is sent once. If its outcome is unknown it is not sent again, the Product stays blocked for Start on this client and no further save is sent for it, also after a restart; **Read backend profile** in Product Profiles shows what the backend holds as information only. There is no way to accept or override an unknown save in the application: the version history cannot show whether this client's save was stored, because another client can save the same limits. The unsettled saves are kept in `%LOCALAPPDATA%\SmartTrackV2\state\unresolved-profile-saves.json` (configuration values only); if that file cannot be written a save is not sent, and if it cannot be read every Product is blocked. The limits on display never go back to an older version, and **Refresh limits** on the Console reads them again.

Only one client may run per state folder: a second `SmartTrack.Client.exe` using the same folder shows a message and exits. This is not protection across PCs, Windows users or differently configured folders. A safety record that cannot be read (denied access, locked, corrupt, folder unreadable) blocks Start and saves for every Product; deleting it by hand is not a supported recovery.

"Lock Batch" freezes the Batch selection of this window. Nothing is sent to the backend, the Batch gets no state, and scans are accepted as usual. Nothing is remembered across a restart: the window opens not started and unlocked, and no earlier Reject Request is dispatched. A scan that was already emitted when Stop is pressed keeps its Product and Batch and finishes, including its one dispatch when it is RED.

The Console's scan input, results and warnings are the Fake scanning station of Phase 1.1E:

### Fake scanning station (Phase 1.1E, Gate B)

With `SmartTrack:FakeScanEnabled` true (the Development settings file sets it) and a backend started with `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED=true`, the window is a Fake scanning station. It is marked "FAKE MODE" throughout: the camera and the PLC are synthetic objects in memory, and no device is contacted.

| Area | What it does |
|---|---|
| Active context | Since Phase 1.1F the Product and the Batch come from the Console's active context (above), not from a free test panel. In production the operator selects the active Product before production starts (confirmed); what is still open for real devices is under P-28 |
| FakeCamera | Enter Barcode/OCR text, Camera Score and Camera Count and press **Emit Scan**; each press is a new scan with a new event ID. The two **Input Fault** buttons show a disconnect or a malformed message as a fault; nothing is submitted for them |
| Camera line (Phase 1.1G-M1) | Type a synthetic Camera line such as `OCR=THA7693649;Score=85;Count=10;SAP=00114503;Model=100 Plus` and press **Emit Camera line**. `OCR`, `Score` and `Count` are the scan, evaluated exactly as with **Emit Scan**; every other `Name=Value` is an extra field, kept as text and never evaluated. A Camera field called `Batch` is text only: the scan always belongs to the Console's Batch. A line whose `OCR`, `Score` or `Count` is missing, repeated or unreadable is an input `FAULT` and nothing is sent; a problem in an extra field only adds an **INCOMPLETE TRACEABILITY** warning to the row. With History OFF the extra fields are shown but not kept, and the row says so. The line itself is never stored or logged. Contract: [`docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md`](docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md) |
| Fixed Fields tab (Phase 1.1G-M2) | Operator fixed fields of the selected Factory, its Products and its Batches: add a field (scope, target, name, value), change its value or name, disable or enable it. Each change is a new version; scans recorded earlier keep their values. When a scan is recorded with History ON, the backend attaches the fields in force (Batch over Product over Factory) as an immutable snapshot; with History OFF none is kept. The live results show `CAMERA: …` and `FIXED: …` apart. Read-only while production runs in this window. Contract: [`docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md`](docs/architecture/SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md), section 10 |
| History tab (Phase 1.1G-M3-2) | Read-only list of recorded scans, newest first: filters (Batch, Product, Result, Reason, UTC time range, exact Barcode, page size), Search, Refresh and Load more (at most 5 000 rows). With a Batch, its CAMERA and FIXED fields as columns headed `CAMERA:`/`FIXED:`; otherwise one labelled Fields column. The API has no Factory filter: without a Batch or Product, scans of every Factory are listed with their Factory. **Export Excel...** (Phase 1.1G-M3-3B) saves the backend's workbook of every scan matching the last Search (not only the rows shown; at most 100 000) to a chosen file: asynchronous, cancellable, never retried automatically, and the chosen file is replaced only by a complete workbook. Contract: sections 11.5 and 11.7 |
| FakePLC | Choose the outcome of the next synthetic call (Success, Failure, Timeout) and an optional delay |
| Live Scan Results | Capture time, Barcode, Score, Count, the status as text (`PASS`, `RED`, `NO_READ`, `FAULT`, `UNCONFIRMED`), every RED reason, the Reject Request's dispatch state, and whether the answer was a replay. Green, red and orange repeat `PASS`, `RED` and `NO_READ` (provisional, P-20) |
| Status | Backend reachability, the History setting with the notice of what is still stored when it is OFF, the last communication or input fault |
| Reject Warnings | Total count, number loaded, a visible "more warnings exist" when not all are loaded, **Refresh** and **Load More**. Read-only: listing never dispatches |

The client decides nothing about a scan: the result and the reasons are the backend's. A scan whose outcome is unknown (no answer, timeout, `commit_outcome_unknown`) is shown as `UNCONFIRMED`, never as `PASS`. So is a success answer that contradicts itself or the request (for example `PASS` together with a Reject Request, or an answer for another Product): it is shown as `UNCONFIRMED` with "PROTOCOL FAULT", and nothing is dispatched for it.

Reject dispatch: for a RED result that the scan has just had committed, the client asks the backend to authorise one attempt, takes a one-time in-memory permission for that event, calls FakePLC once and reports the outcome. An unclear step never leads to a call or to a second call, a failed or uncertain request is never resent, and nothing is dispatched at start-up or from the warning list. `DISPATCHED` means the FakePLC adapter acknowledged one call; it is not a confirmed physical rejection. Details and limits: [Phase 1.1E contract](docs/architecture/SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md), sections 9.2 and 9.3.

To run the built `SmartTrack.Client.exe` directly, set `DOTNET_ENVIRONMENT=Development` first; without it the client runs as Production, which has no API URL configured and refuses to start with a configuration message. With the project-local SDK, also set `DOTNET_ROOT` to the `.dotnet` folder.

## Internal Fake DEMO package

A one-click internal demonstration package (FakeCamera/FakePLC, synthetic data, a dedicated local Demo database) is built by `packaging/fakedemo/build_package.py` from a committed revision; see [`packaging/fakedemo/README.md`](packaging/fakedemo/README.md) for the build and verification commands. The package carries its own Chinese user guide (`README_ZH.md`), known limitations and Owner verification checklist. It never uses the development or integration-test database and never contacts a real device. It is not a production release.

## Tests

```powershell
dotnet build SmartTrackV2.sln
dotnet test SmartTrackV2.sln

cd backend
.\.venv\Scripts\python.exe -m pytest
```

All tests use synthetic data. HTTP tests use in-memory transports, except the client's integration tests described below; the file-logger tests write to a throw-away folder under the user's temp directory. No test touches equipment or contacts a real service. The only network activity is on the local machine: the failure tests try to connect to a loopback port nothing listens on, and the client's integration tests talk to a backend on a loopback port.

The client's integration tests (`tests/SmartTrack.ClientCore.Tests/BackendIntegrationTests.cs`) run ClientCore against the real backend in a separate process and real PostgreSQL: FakeCamera, HTTP, FastAPI, PostgreSQL, FakePLC. The test run starts `backend/tests/fake_backend_server.py` with the backend's virtual environment; that script applies the same guard as the PostgreSQL integration tests below, migrates the guarded test database, serves on `127.0.0.1` on a free port, and drops everything it created when the run ends. These tests are reported as skipped unless `STV2_TEST_DATABASE_URL` and `SMARTTRACK_ENVIRONMENT=test` are set in the terminal that runs `dotnet test`. Do not run them at the same time as the backend's PostgreSQL tests: both need the test database to be clean.

The PostgreSQL integration tests (`backend/tests/test_database_integration.py`) create and drop schema objects, so they are skipped unless `STV2_TEST_DATABASE_URL` is set, and they refuse to run unless all of these hold:

- `SMARTTRACK_ENVIRONMENT` is set to `test` in the same terminal;
- the host is the local machine and the database name ends with `_test`;
- the database name does not look like a development or production database (`smarttrack_dev` is always refused);
- the role is a dedicated test role, not `postgres` and not a superuser;
- the target is not the database the application is configured to use (`SMARTTRACK_DATABASE_URL` in the environment or in `.env`).

To set the URL for the current PowerShell session without the password appearing on screen or in the command history, from the `backend` directory:

```powershell
$secure = Read-Host "Password for smarttrack_test_user" -AsSecureString
$plain  = [System.Net.NetworkCredential]::new("", $secure).Password
$env:STV2_TEST_DATABASE_URL = "postgresql://smarttrack_test_user:$([uri]::EscapeDataString($plain))@127.0.0.1:5432/smarttrack_integration_test"
$env:SMARTTRACK_ENVIRONMENT = "test"
Remove-Variable secure, plain
.\.venv\Scripts\python.exe -m pytest -rs
```

The two variables last until that terminal is closed. Never put the test password in a file in this repository. If the role's password is stored in the PostgreSQL password file (`%APPDATA%\postgresql\pgpass.conf`), the URL can omit it: `postgresql://smarttrack_test_user@127.0.0.1:5432/smarttrack_integration_test`.

A run that reports these tests as skipped has not verified anything against PostgreSQL.

## Configuration

### Backend

Read from `SMARTTRACK_*` environment variables, then a `.env` file in the repository root, then built-in defaults.

| Setting | Default | Notes |
|---|---|---|
| `SMARTTRACK_ENVIRONMENT` | **none — required** | `development`, `test` or `production` |
| `SMARTTRACK_LOG_LEVEL` | `INFO` | `DEBUG`, `INFO`, `WARNING`, `ERROR` |
| `SMARTTRACK_HOST` / `SMARTTRACK_PORT` | `127.0.0.1` / `8000` | bind address; in development and test the host must be a loopback IP address (`127.0.0.1`, `::1`), anything else stops startup |
| `SMARTTRACK_INSTALLATION_ID` | unset | stable identifier of this backend instance; required in production; not a credential |
| `SMARTTRACK_DEPLOYMENT_MODEL` | `single_instance_prototype` | only supported value |
| `SMARTTRACK_LICENSE_AUTHORITY_MODE` | `local_admin` | only supported value; license checks arrive in Phase 2 |
| `SMARTTRACK_SCAN_AUTH_MODE` | `operator_session` | only supported value; device authentication is a separate, future concept |
| `SMARTTRACK_SCANNER_MODE` | `fake` | only supported value |
| `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED` | `false` | mounts the internal Fake-only scan observation endpoints; development and test only; `true` in production stops startup |
| `SMARTTRACK_FEATURE_PRINT_ENABLED`, `..._REPORT_ENABLED`, `..._AI_ENABLED` | `false` | must stay `false`; the modules do not exist |
| `SMARTTRACK_DATABASE_URL` | unset | local PostgreSQL URL (`postgresql://…`); a secret, masked wherever settings are printed; no fallback database. See [Database](#database) |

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
| `SmartTrack:ApiBaseUrl` | absolute http/https URL without credentials or query string; https required in Production. Development file uses `http://127.0.0.1:8000`, the address the backend binds. No production value is shipped. |
| `SmartTrack:FakeScanEnabled` | turns on the Fake scanning station and the use of the backend's internal Fake endpoints. Default false; the Development file sets true. Refused in Production, and unless `ApiBaseUrl` is a loopback address |
| `SmartTrack:HttpRetryCount` | how often a request with an unknown outcome is sent again with the same content; 0–5, default 2. Refusals are never retried |
| `SmartTrack:HttpRetryDelayMilliseconds` | pause between those attempts; 0–5000, default 300. A communication setting, not a PLC timing rule |
| `SmartTrack:StateDirectory` | where the client keeps its small local state (the record of profile saves that are not settled). Empty, the default, means `%LOCALAPPDATA%\SmartTrackV2\state`. Must be empty or a fully qualified path |
| `SmartTrack:HttpTimeoutSeconds` | 1–300, default 10 |
| `Logging:LogLevel:Default` | standard .NET logging levels |
| `Logging:File:MaxFileSizeBytes` | largest size of one log file, and of one entry if below 8 KiB; 1024–104857600, default 5 MiB |
| `Logging:File:RetainedFileCount` | log files kept; 1–100, default 10. Twice this number is the hard limit when old files cannot be deleted |
| `Logging:File:QueueCapacity` | entries waiting to be written; 1–65536, default 2048 |
| `Logging:File:ShutdownFlushMilliseconds` | how long shutdown waits for the queue to drain; 0–30000, default 2000 |

Unknown keys under `SmartTrack` and invalid values stop the client at startup with a message. The client holds no database settings, credentials or license data.

Camera source (Phase 2, in development; [`docs/architecture/SMART_TRACK_V2_PHASE_2_CAMERA_ADAPTER.md`](docs/architecture/SMART_TRACK_V2_PHASE_2_CAMERA_ADAPTER.md)), section `Camera`. No settings file contains it: the FakeCamera is used unless it is set explicitly.

| Setting | Notes |
|---|---|
| `Camera:Mode` | `Fake` (default) or `SickTcp` (the real SICK InspectorP611 result stream; the Camera is the TCP server) |
| `Camera:RealDeviceConnectionApproved` | must be `true` as well for `SickTcp`: records the Owner's approval to connect to a real device. Default false |
| `Camera:Host` / `Camera:Port` | the Camera's literal IP address and TCP port; required for `SickTcp`, no default |
| `Camera:ConnectTimeoutSeconds` | 1–60, default 5 |
| `Camera:ReconnectDelayMilliseconds` / `Camera:MaxReconnectDelayMilliseconds` | first pause before reconnecting (100–60000, default 1000), doubled up to the maximum (default 30000, at most 300000) |

Unknown keys under `Camera` and invalid values also stop the client at startup.

**Camera Settings tab** (in development): the operator can choose the Camera source (Fake Camera or SICK TCP) and enter the Camera's literal IP address and TCP port. **Save and apply** checks the values, writes them to `camera-settings.json` in the client state folder (`SmartTrack:StateDirectory`, by default `%LOCALAPPDATA%\SmartTrackV2\state`), and applies them at once; they are loaded again at the next start. Rules:

- Only while production is stopped (not running, starting or stopping) and no Camera connection exists. Saving never connects: a SICK TCP connection opens when production starts.
- The file holds the mode, address and port only. `Camera:RealDeviceConnectionApproved` is never saved and cannot be given in the window: it comes from the startup configuration alone. SICK TCP selected without that approval is shown as **BLOCKED**: nothing connects, the FakeCamera input is off and Start Production is unavailable. A settings file that cannot be read, or holds anything else, is ignored and also blocks the Camera until the settings are saved again.
- `Camera:Mode`, `Camera:Host` and `Camera:Port` set explicitly in the startup configuration (settings file or environment variable, for example `Camera__Port`) take precedence over the saved values; the tab marks them. Existing launch configurations therefore behave as before.

Reject device (Phase 2, in development; [`docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md`](docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md)), section `Plc`. No settings file contains it: the FakePLC is used unless it is set explicitly.

| Setting | Notes |
|---|---|
| `Plc:Mode` | `Fake` (default) or `MxComponent` (Mitsubishi MX Component V4, ActUtlType, through the logical station saved in its Communication Settings Utility; late-bound on one dedicated STA thread; **not yet verified against an installed SDK**, see the [PLC adapter contract](docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md)) |
| `Plc:RealDeviceWriteApproved` | the approval to write to a real PLC. The production launcher always supplies it; acceptance needs `Start-SmartTrack.ps1 -ApproveRealPlcWrite`. Default false: `MxComponent` stays selected and writes nothing (every Reject is `DISPATCH_FAILED`, the reason is shown; never a FakePLC, never a simulated success). With it, only one client per computer may run (the real PLC output lock, taken at startup whatever the state folder; a second one exits with code 3) |
| `Plc:LogicalStationNumber` | the MX Component logical station (0–1023); required for `MxComponent` |
| `Plc:RejectDevice` | one internal relay bit, `M<number>` (for example `M420`, `M430`); required for `MxComponent` |
| `Plc:RejectSignalBehaviour` | `Unconfirmed` (default: nothing is written), `OnOnly` (`SetDevice(<device>, 1)` once per authorised Reject; the PLC must reset the bit) or `Pulse` (1, then 0 after `Plc:RejectPulseMilliseconds`, 20–5000 ms). Which one M420 needs is decided by the site test; whether the PLC resets M420 itself is not confirmed |
| `Plc:FieldInterfaceConfirmed` | default false: no real write. The PLC engineer's readiness confirmation for controlled real writes on this machine (the PLC program implements the agreed interface and the PLC side is ready). Set with `Manage-SmartTrack.ps1 plc-engineering` together with the engineer's name. An engineering confirmation, not an acceptance result: the real-device acceptance is decided by the Owner after the controlled site test and is never recorded by the software |

**PLC field settings in the window (same-machine release).** System & PLC saves the driver mode (`Fake` / `MxComponent`), the logical station and the Reject M bit for this installation (`plc-settings.json` in the client state folder, including the Reject signal OnOnly or Pulse). They are editable only while production is stopped and apply at the next start; explicit startup values win. A saved `MxComponent` stays `MxComponent`: without the startup approval (always supplied by the production launcher) or another write condition it writes nothing and the page shows why; only an explicit `Fake` selection uses the FakePLC. Saving never connects to a PLC, writes to a device or gives an approval. The Camera approval is supplied the same way (production always; acceptance with `-ApproveRealCameraConnection`). **PLC Test** on the same page writes 1 or 0 once (the operator's choice) to an operator-entered M bit on the entered logical station (saved or not), after a confirmation, through the production MX Component driver: only with every test gate met and production fully stopped; never retried; an unknown outcome latches the Reject interlock; it saves nothing and creates no scan or History. Details: [PLC adapter contract, section 1.2](docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md).
| `Plc:RejectTimeWindowMilliseconds` | no default (unset: no real write); 1–600000; the factory's value, set with `Manage-SmartTrack.ps1 plc-engineering`. The longest time from scan capture to the Reject write, measured on the monotonic clock and checked up to the device call itself; an older Reject is never written, and a scan without a capture time is never written. Not provided by the factory yet; the utility's 30 s timeout is not this window |
| `Plc:OperationTimeoutSeconds` | 1–30, default 5; how long the client waits for one MX Component call. A write that does not answer in time is UNCERTAIN and not resent; it latches the Reject interlock (no further Reject is written until an operator resumes in the Console; kept across restarts in `plc-reject-interlock.json`) |

Unknown keys under `Plc` and invalid values also stop the client at startup.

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
- PostgreSQL infrastructure (Phase 1.1A): validated database URL, one application-owned engine, session and transaction helpers with an explicit "commit outcome unknown" result, credential-free database errors, a readiness endpoint, Alembic with an empty baseline revision
- Product configuration (Phase 1.1B): Factory, Product and versioned Product Barcode Profile tables (revision `0002`), value rules, create/read use cases and endpoints, not mounted in production
- Batches (Phase 1.1C): Batch and Batch/Product association tables (revision `0003`), create/read use cases, an idempotent association endpoint, the same access restrictions
- Global Barcode store and minimal event receipts (Phase 1.1D): two tables (revision `0004`), database-wide exact-string Barcode uniqueness, event idempotency with replay and conflict detection, reconciliation after an unknown commit outcome, and an opt-in internal Fake-only endpoint that production rejects
- Fake scanning slice, backend half (Phase 1.1E, Gate A): four tables (revision `0005`), Score / Count / Duplicate / NO_READ evaluation against the Product's profile version, one atomic transaction per scan event, one Reject Request per RED scan with a persistent dispatch state machine, the History setting with an append-only log
- Fake scanning slice, client half (Phase 1.1E, Gate B): FakeCamera, HTTP transport with bounded same-content retries, FakePLC, a dispatcher with a once-only driver-call guard, the Reject warning list with paging, and the WinForms Fake scanning station
- Operator screens in Fake mode (Phase 1.1F): Product Profiles, Batches and the Production Console
- Dynamic traceability (Phase 1.1G): extra Camera fields (revision `0006`), operator fixed fields with per-scan snapshots (revision `0007`), the History query with its indexes (revision `0008`), the Windows History tab and the Excel export
- Fixed-field names allow NFC Chinese characters (Owner decision 2026-10-30; migration 0010). Camera-field naming remains unchanged.
- pytest and xUnit suites, including client tests against the real backend and PostgreSQL
- The internal Fake DEMO packaging (`packaging/fakedemo`): build script, Setup/Start/Stop/Reset/Verify tools, Demo database safeguards and packaging checks

## What it does not include

Real Camera or PLC communication (only FakeCamera and FakePLC exist), PLC event record ingestion and Camera/PLC event pairing; Batch lifecycle (open, close, reopen, current Batch); Barcode format options and the evaluation of format rules; updating or deleting recorded scans; changing the History setting from the client; authentication, users and roles, permissions, customer licenses and entitlements, device authentication; print, reports, AI, Tailscale or any production deployment.

## Known limitations

- With the internal Fake-only scan mode enabled, anyone on the same machine can occupy Barcode keys permanently. The mode is off by default and must only be used with a development or test database.
- Reject Requests are never dispatched by the backend. The Fake client dispatches a `PENDING` request only while it is submitting that request's scan event: when the answer says the event was newly recorded, or when the answer to that submission was lost and the repetition of the same event returns the replay. One event gets one FakePLC call at most. A request that already has a dispatch attempt, a request found after a restart or in the warning list, and a replay of an event submitted earlier are never dispatched.
- The backend cannot tell a prompt dispatch from a late one, because no timing rule has been decided. Not starting a dispatch for a request found later is an obligation the client keeps by design, not something the backend enforces.
- The client's once-only guard for FakePLC calls is in memory: it covers one running client process. It does not survive a restart and does not coordinate two clients; there the protection is that no client dispatches a request it did not just create. A client that stops between the backend's authorisation and its report leaves the request `DISPATCHING`, shown as `OUTCOME_UNCERTAIN`, and it is not resent.
- `DISPATCHED` means the FakePLC adapter acknowledged a call. Nothing in this repository confirms a physical rejection or promises exactly-once physical execution.
- The History query has no Factory filter: without a Batch or Product filter it lists the scans of every Factory (stated in the History tab).
- A 100 000-row Excel export takes about 70 seconds; cancelling it in the client does not stop the backend building the workbook.
- `SmartTrack.Client.exe` once terminated with `0xC0000005` (access violation in `coreclr.dll`, stack in `ListView.WndProc`) while UI Automation was reading the History list at 300 % scaling. The cause is unknown and the crash is **not fixed**; it did not occur in the first manual Demo session (2026-10-16, about 3.5 minutes).
- The configuration endpoints are protected by a loopback-only rule, not by authentication: anyone on the same machine can use them, and a local proxy or tunnel that relays outside traffic defeats the rule. Authentication is Phase 2.
- The backend serves plain HTTP on localhost. TLS is a deployment concern for a later milestone.
- A crash before logging is configured (for example an import error at startup) is printed by Python as an ordinary traceback, outside the structured log.
- If application startup or shutdown code raises, the web server reports it as a pre-formatted traceback. The log formatter removes that text, so the entry says only that a traceback was removed; startup code added later should catch and log its own failures to stay diagnosable.
- The client has one window and no Presenter layer yet; it will be introduced with the first real screen.
- `production` cannot be meaningfully run: the only supported scanner mode is `fake` and no production values exist in this repository.
- The backend test client emits a deprecation warning from Starlette about `httpx`; tests pass. Revisit when dependencies are next updated.
- Python dependencies are pinned at the top level only; there is no full lock file yet.
- The database layer has been exercised against a real PostgreSQL only if the integration tests were run with `STV2_TEST_DATABASE_URL`; they are skipped otherwise.
- When a migration cannot connect or fails, the Alembic command line prints one `FAILED:` line with fixed text (for a failed migration, the error type and SQLSTATE) and no traceback. The driver's own message is not shown; reproduce under a debugger to see it.

## Roadmap

The proposed revised roadmap is MVP-first. It is defined in [`docs/architecture/SMART_TRACK_V2_MVP_REQUIREMENTS.md`](docs/architecture/SMART_TRACK_V2_MVP_REQUIREMENTS.md) (sections 11–12) and summarised here.

| Phase | Content | State |
|---|---|---|
| 0 | M0 foundation and baseline | Completed |
| 1 — Internal MVP Core | Factory, Product and versioned per-Product Barcode Profile, Batch lifecycle, local PostgreSQL, FakeCamera and parsing, Score / Count validation against the Product's profile, global Duplicate detection (unique Barcodes across Products, Batches and Factories in the customer database, as defined in section 5.1 of the MVP requirements), NO_READ handling, FakePLC and logical Reject request flow, History ON/OFF, History query with colour status, Excel export | Done in Fake mode: 1.1A–1.1F and 1.1G M1–M3-3, each accepted with notes and committed; 1.1G closure (M3-4/M4) accepted with notes. Batch lifecycle and real devices are not implemented |
| 2 — Production Readiness | Authentication, roles and permissions, customer licence and entitlements, production device identity, real Camera / PLC integration and safety verification, optional customer-configured cloud storage or cloud SQL, connection and sync | Not started |
| 3 — AI and Mobile | Local AI Server, summary and anomaly reports, read-only mobile monitoring | Not started |

Phase 1 uses fake devices and synthetic data only. Authentication, permissions and customer licensing were previously planned first (as "M1"); they now follow the internal MVP and remain mandatory before any customer production deployment. Cloud services are not part of the internal MVP and must never be required for local duplicate detection.


### Optional local image preview

Set `Camera__ImagePreview__Folder` (or `Camera:ImagePreview:Folder` in startup configuration) to an existing dedicated local folder; blank disables preview. The Camera settings page shows this startup-only value read-only; changing Host/Port does not change it. Local Camera settings do not override the preview folder. Restart to change the preview folder.

In the default Latest mode, Console displays only the latest JPG/JPEG/PNG/BMP image, without linking it to a scan result or adding it to History/Excel. Successfully read images and older supported images are deleted; failed deletes are retried. Unreadable images are skipped/deleted after 60 seconds of unsuccessful observation. Use a dedicated input folder: its supported image files are disposable. Roots, protected locations, program/state folders and their parents, linked folders and network drives are refused. Only the folder's own files are processed. The real camera's image transport is not configured by this feature.

In the separate `--test-bench` entry, `Write test image` and `Auto: one image per second` generate disposable sample PNG images in the configured folder. Preview errors appear only in its own status line and do not affect scan decisions, Reject dispatch or counters.


### Optional SICK Nova live view

Settings > Camera includes **LIVE VIEW (SICK NOVA)**. Nothing loads until **Show live view**; **Hide live view**, leaving Camera (including another Settings tab), or closing the window destroys the browser. `Camera__LiveView__Url` / `Camera:LiveView:Url` optionally specifies HTTP/HTTPS; otherwise the URL is `http://<effective Camera Host>/`, using the normal startup-over-local-settings Host precedence. Without a valid Host/URL the button is disabled.

WebView2 Runtime is required; an unavailable Runtime is shown only in the live view status. The WebView2 user data directory is `<SmartTrack state directory>/webview2`, explicitly configured outside the program folder. The viewer uses an InPrivate profile, disables password/autofill saving, developer tools, context menus, new windows and downloads, and restricts navigation/resources to the configured host and port. It is not linked to scan results or evidence, and Smart Track does not export or save images from it. **View only: changes made inside Nova apply directly to the camera.** Folder-based Console image preview remains a separate feature.


### Optional image-number matching

`Camera:ImagePreview:Match` (`Camera__ImagePreview__Match`) defaults to `Latest`, retaining the unlinked latest-image preview. Set it to `ImageNumber` for display-only matching. `NumberField` defaults to `Img` (case-sensitive Camera field name); `MatchTimeoutMilliseconds` defaults to `3000`, valid from `500` to `10000`. These are startup-only settings alongside `Folder`.

In Nova, append `;Img=<ImageNumber>` using the global ImageNumber result in Result String. Configure Image Collection to send JPG/PNG/BMP via FTP with a filename ending in the same ImageNumber (for example `nova_im_1053.jpg`). Smart Track does not provide the FTP service. It reads the receiving folder locally, deletes processed images, and keeps at most 30 unmatched images / 60 MB for 30 seconds. A newer result clears the previous image and wait. Missing/invalid numbers and timeouts remain blank; another image is never substituted. Repeated buffered numbers use the most recent arrival. The match relies on these identifiers; it does not prove physical product identity across a camera restart or counter reuse.

The separate Test Bench entry includes `Emit scan with image`, `Emit scan, image later (1 s)` and `Emit scan without image`, using the existing Camera line with the configured number field. `Write test image` uses numbered filenames in matching mode and shows the next number. Scans follow the existing Fake scan pipeline; the preview matcher never changes decisions, dispatch or counts and never sends image bytes to the backend, History or Excel.
