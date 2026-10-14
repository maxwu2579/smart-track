# Smart Track V2 — Phase 1.1F Implementation Contract: Product Profiles, Batches and the Production Console

> 2026-10-13 (Asia/Shanghai) · Implementation contract linked from the [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) (revision 1.5, section 21). Builds on the [Phase 1.1E contract](SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md), which stays in force unchanged.<br>
> The MVP Requirements stay authoritative for business rules. Where the two disagree, the MVP Requirements win.<br>
> Labels: **CONFIRMED** (owner decision), **PROPOSED** (engineering choice, open to review), **PENDING** (undecided; not assumed).<br>
> Fake devices and synthetic data only. Nothing here connects to a camera or a PLC, and nothing here is approved for production.

## 1. Scope and gates

Phase 1.1F gives the Fake station an operator workflow: maintain Product Profiles, create and select Batches, and run production from a Console with an explicitly selected Product and a manually locked Batch selection. Scans still come from the FakeCamera and Reject calls still go to the FakePLC.

| Gate | Content | Review |
|---|---|---|
| A — Contract and backend verification | This document; MVP Requirements revision 1.5; verification that the existing backend API supplies what the three screens need (section 5). No application code, no migration | Independent review before Gate B starts |
| B — Client | ClientCore console state and the three WinForms areas (sections 3, 4, 6); the two UI corrections of section 7 | Independent review |
| Final | Fake end-to-end acceptance against the real backend and PostgreSQL (section 8) | Independent approval completes Phase 1.1F |

Not changed by this phase: scan evaluation, the scan-event transaction, Reject Requests, the dispatch state machine, the once-only guard, the scan answer consistency check, the replay dispatch rule, History ON/OFF, and the Fake-only, loopback and Production restrictions (Phase 1.1E contract).

Not in this phase: PLC event record ingestion, Camera TCP integration, event pairing (**P-33**, **P-34**), a configurable PLC Reject address, login or roles, History query, Excel export.

## 2. Owner decisions recorded on 2026-10-13 (CONFIRMED)

The owner approved the defaults U1 to U8. For U1 the owner explicitly selected Option A: the operator must lock the Batch selection manually before Start Production is permitted. After the Gate A review the owner also decided G2 (Option B, below) and confirmed the two points that Gate A had marked PROPOSED (the Factory selector while locked, and a scan in flight at Stop).

| # | Decision |
|---|---|
| U1 | **Lock Batch freezes the Batch selected in the Windows Console. It is not a state of the Batch.** It does not close, archive, complete or lock a Batch in PostgreSQL. While the selection is locked, scanning continues normally, RED, ORANGE and PASS behave as before, and scan data is stored under the selected Batch. The backend refuses no scan because of it. The Batch selection cannot be changed while locked, and changing the Factory never changes a locked Batch silently. **Start Production is unavailable until a valid Product and a Batch are selected and the Batch has been locked manually; Start never locks automatically.** Unlock Batch is allowed only after Stop Production, by an explicit action with a confirmation. The lock stays through Stop → Product change → Start within one run of the application. There is no `OPEN → LOCKED` database status and no migration `0006` for this. |
| U2 | The Console requires a selected Batch before Start Production. This is a Console workflow rule. The internal Fake API continues to accept events without a Batch. |
| U3 | The Product is fixed during an active production session. To change it the operator stops production, selects another Product and starts again; the locked Batch may stay. A Batch may contain several Products. Before scanning under a Product and a Batch, the Console creates or verifies their association through the existing backend interface. Every scan event keeps the Product and Batch identifiers captured when it was submitted, also while a Stop or a later context change is being processed. The context of an existing event is never changed afterwards. |
| U4 | After a client restart production is not started, no Product or Batch is restored, and the Batch selection is not locked: the operator selects, locks and starts again. Historical `PENDING` or `DISPATCHING` Reject Requests are never resent, and reading warnings never starts a dispatch. |
| U5 | While production is active in a client, its Product Profile editing controls are read-only. Saving a Minimum Score or an Expected Count creates a new profile version; a historical version is never changed. The backend remains authoritative for the version that applies when an event is first processed. If the limits the Console displays differ from the limits the backend reports for a scan, the Console says so and refreshes its display. ClientCore does not reinterpret a Score or a Count. |
| U6 | No login and no roles in the Phase 1.1F Fake MVP. Profile editing and Batch unlock are available to the local operator. Access control for production stays open for a later phase. |
| U7 | The backend's existing technical validation of Minimum Score and Expected Count is kept. No factory threshold range is invented (**P-04**). The Camera Count is not the length of the Barcode text. |
| U8 | A Factory selector. When exactly one Factory exists it is preselected; when several exist the operator must choose. Changing the Factory clears or revalidates the Product and Batch context and never bypasses the Batch lock. |

| G2 | **OWNER APPROVED, Option B: Create Factory is offered in the Windows Fake-mode UI**, in the Product Profiles area, through the existing `POST /api/v1/factories`. No Factory API is added. With an empty Factory list the window shows an empty state and offers Create Factory; no default Factory is ever created. The backend's validation of code and name applies; a duplicate code, invalid input, a network failure and a refusal are shown as readable messages. After a successful creation the list is read again and the new Factory is selected, as the result of that explicit action. Restricted to the approved Fake Development/Test configuration; the configuration API stays unavailable in Production. |

| S1 | **OWNER APPROVED after the Final E2E self-test: Start Production is blocked while a save of Product Profile limits that this Windows client sent is not settled.** Not settled means: under way, ended without a known outcome, restored as unsettled after a restart, or confirmed but not yet read back from the backend. The save is tracked in ClientCore, across the tabs, in a durable local record. A save is sent once and never repeated automatically. An unknown outcome stays blocking until the outcome of that very save is established; it cannot be lifted by an operator confirmation, and a reading of the version history does not establish it. No assumed or cached limit is ever used: the backend's rule for which version applies is unchanged. |

Confirmed earlier and unchanged: the operator selects the active Product before production starts and the Product determines Minimum Score and Expected Count; RED causes one authorised Reject request, ORANGE and PASS are recorded without one; the PLC provides event records and the Camera provides Barcode, Score and Count (not implemented here).

## 3. Console state (ClientCore)

The Console context is held in memory by the client, in one place. It is not stored in the backend and not written to disk (U4).

| State | Factory | Product | Batch | Batch lock | Emit Scan |
|---|---|---|---|---|---|
| **Not started, unlocked** (also the state after every start of the application) | selectable | selectable | selectable | off | disabled |
| **Not started, Batch locked** | see below | selectable | frozen | on | disabled |
| **Running** | frozen | frozen | frozen | on | enabled |

Transitions:

| Action | Allowed when | Effect |
|---|---|---|
| Lock Batch | Not started; a Batch is selected | The Batch selection is frozen. Nothing is sent to the backend |
| Unlock Batch | Not started (never while running); explicit action and confirmation | The Batch can be selected again |
| Start Production | Not started; a Product with a current profile is selected; **no save of limits sent by this window for that Product is under way or unresolved (S1)**; the Batch is locked; the association of this Product and Batch has been created or verified by the backend (`201` or `200`) | Running. If the association or the profile cannot be confirmed, production does not start and the reason is shown |
| Stop Production | Running | Not started, Batch still locked. Ends the local scanning session only. It does not claim to stop any equipment |
| Change Factory | Not started **and** Batch unlocked | Product and Batch selections are cleared and their lists reloaded |

- **APPROVED as a Fake MVP client-side engineering rule** — While the Batch is locked the Factory selector is disabled. A Batch belongs to one Factory, so this is how "changing the Factory never changes a locked Batch silently" (U1, U8) is kept: the operator unlocks first. It is a rule of this Fake MVP window. It is not a verified restriction of any real device or of a production workflow.
- **Captured context.** A scan takes the Product and Batch identifiers of the context at the moment it is emitted, as one immutable value, and keeps them through submission, retries, the answer and the dispatch. Stop, Unlock and later selections never touch a scan that was already emitted.
- **In-flight scans (CONFIRMED).** A scan that was submitted before Stop finishes its existing flow. Stop does not cancel it, does not change its Product or Batch, does not replace its event ID, does not have it evaluated under another Product, causes no additional dispatch and never turns an unknown result into PASS or `NO_READ`. Its answer is shown, and a RED result of it completes its normal authorised once-only dispatch under the Phase 1.1E rules. After Stop no new scan can be emitted. A result that arrives after another session has begun is marked as belonging to the earlier session and is not counted in the new one.
- **Restart.** Every start of the application begins in "not started, unlocked" with nothing selected except a single existing Factory (U8). Nothing is read from a previous run.
- **Limits.** The Console displays the current profile of the selected Product as read from the backend. Each scan answer carries the profile version and limits that were applied; when they differ from the displayed ones, the Console shows a visible notice and reloads the profile. The result shown is always the backend's.
- **Limits on display only move forward.** An answer about the limits is applied only when it belongs to the Product (and so the Factory) selected now, when no later request about that Product was applied before it, and when it does not carry a lower version number than the one already confirmed for that same Product. Versions are only ever added, so a lower number is an older answer. Version numbers of different Products are never compared. Minimum Score, Expected Count and version always come from one version record. Start's own reading of the limits follows the same rule.
- **A Batch selection invalidates nothing.** Whether an answer about the limits is still wanted depends on the Factory and Product selection only. Selecting a Batch while the limits are being read does not discard them. When a reading fails, the Console says that the limits are not confirmed and offers **Refresh limits**; nothing stays "reading" forever.
- **Session counters** (PASS, RED, NO_READ, FAULT, UNCONFIRMED) count what this run of the client has shown since the last Start. They are a display aid, not a stored record.

## 4. The three WinForms areas

The FAKE MODE banner and every development-only restriction of Phase 1.1E stay.

| Area | Content |
|---|---|
| **Product Profiles** | Products of the selected Factory; create a Product; current Minimum Score and Expected Count; save new limits as a new version; version history, read-only. Editing disabled while production is running in this client (U5). Refusals of the backend's validation are shown as received (U7) |
| **Batches** | Batches of the selected Factory; create a Batch; choose a Batch for the Console; the Products associated with a Batch. No lock and no status column: a Batch has neither (U1) |
| **Production Console** | Factory, active Product, selected Batch, lock state; Lock Batch / Unlock Batch; Start Production / Stop Production; the current limits and profile version; FakeCamera inputs; FakePLC controls; live results with PASS / RED / NO_READ / FAULT / UNCONFIRMED as text and colour; session counters; Reject Warnings; backend connection; History ON/OFF |

## 5. Backend verification (Gate A)

The backend is not changed by Gate A. The following was checked in the code and is covered by tests, including `backend/tests/test_operator_console_contract_integration.py`, which walks these calls over HTTP against PostgreSQL.

| Screen need | Method and route (`/api/v1`) | Relevant fields | Notes |
|---|---|---|---|
| Factory selector | `GET /factories` | `id`, `code`, `name` | Ordered by code. No Factory is `200` with an empty list |
| Products of a Factory | `GET /factories/{factory_id}/products` | `id`, `factory_id`, `code`, `name` | Ordered by code. Carries no limits |
| Create Product | `POST /factories/{factory_id}/products` | body `code`, `name` | `201`; `409` when the code exists in that Factory; `422` invalid text |
| Current limits of a Product | `GET /products/{product_id}/barcode-profile` | `id`, `version_number`, `min_camera_score` (string), `expected_camera_count` | `404 barcode_profile_not_configured` when the Product has no version. Never a default |
| Version history | `GET /products/{product_id}/barcode-profile-versions` | the same fields, per version | Ordered by version number. Empty list when none |
| Save new limits | `POST /products/{product_id}/barcode-profile-versions` | body `min_camera_score`, `expected_camera_count`, `barcode_format` (`{}`) | `201` with the next version number. `422` with field details when refused. No route changes or deletes a version |
| Batches of a Factory | `GET /factories/{factory_id}/batches` | `id`, `factory_id`, `code`, `created_at` | Ordered by code. No status of any kind |
| Create Batch | `POST /factories/{factory_id}/batches` | body `code` | `201`; `409` duplicate code in that Factory; unknown members such as a status are `422` |
| Create or verify the association | `PUT /batches/{batch_id}/products/{product_id}` | `batch_id`, `product_id` | `201` when new, `200` when it existed: safe to repeat. `409 product_factory_mismatch` across Factories |
| Products of a Batch; Batches of a Product | `GET /batches/{batch_id}/products`, `GET /products/{product_id}/batches` | Product or Batch fields | For the Batches area |
| Scan under the context | `POST /internal/fake/scan-events` (Phase 1.1E) | request `product_id`, `batch_id`; answer `product_id`, `batch_id`, `profile_version_id`, `min_camera_score`, `expected_camera_count` | The answer names the version and limits applied, which is what the mismatch notice of U5 needs |
| Warnings, History state, dispatch | Phase 1.1E routes | unchanged | — |

Identifiers during scanning, as implemented: an unknown Product or Batch is `404`; a Batch of another Factory is `409 product_factory_mismatch`; a Product without a profile version is `409 product_context_not_usable`; none of these writes anything. A scan without a Batch is accepted (U2). The association is not a whitelist: a scan neither requires nor creates it, so creating or verifying it before Start is the Console's step (U3).

**Result: no backend API gap that needs a new endpoint, a changed endpoint or a migration.** Points the client has to handle, and one decision:

| # | Finding | Handling |
|---|---|---|
| G1 | The Product list carries no limits | The Profiles screen reads `barcode-profile` per Product. `404 barcode_profile_not_configured` is displayed as "no profile yet", not as a fault. Acceptable for the list sizes of a Fake station |
| G2 | No screen created a Factory, although the endpoint `POST /factories` exists | **Resolved: OWNER APPROVED Option B** (section 2). Create Factory is in the Product Profiles area, through the existing endpoint; no backend change |
| G3 | There is no rename, edit or delete for a Factory, Product or Batch | By design since 1.1B and 1.1C. Not offered in the UI |
| G4 | The three listings are not paginated | Noted as P2. Not changed in this phase |
| G5 | The configuration and Batch routers are not mounted when the environment is `production` | Unchanged and intended: there is no authentication yet (U6). The operator screens are a development and test feature in this phase |
| G6 | `min_camera_score` accepts at most 8 integer digits and 4 decimal places; `expected_camera_count` is 1 to 2 147 483 647 | Technical limits only (U7). The client sends what was typed and shows the backend's refusal |

## 6. Gate B as implemented

| Part | Where | What it does |
|---|---|---|
| Console state | `ClientCore/Production/ProductionConsole.cs` | The three states of section 3, the selections, the manual Batch lock, Start and Stop, the immutable context of each scan, session counters, the limits mismatch notice. In memory only. No scan rule |
| Unsettled saves | `ClientCore/Production/ProfileSaveGuard.cs` | The durable record of saves of limits that are not settled, and the reason Start is refused for their Products (below) |
| Configuration editor | `ClientCore/Production/ConfigurationEditor.cs` | Create Factory, Product and Batch; save limits as a new version; associate a Product with a Batch. Adds records only, through the routes of section 5 |
| Transport | `ClientCore/Api/FakeScanApiClient.cs` | New calls for those routes, behind the same Fake-mode switch as the scan calls. A request that creates a record under a new code (Factory, Product, profile version, Batch) is sent once and never repeated automatically: after an unknown outcome the operator is told that it is not known whether the record was created. Reads and the association (safe to repeat) keep the bounded retries. The retry rules of scans and dispatch are unchanged |
| Backend status | `ClientCore/Api/BackendLink` (in `ApiResult.cs`), `ClientCore/Presentation/BackendStatus.cs` | Section 7 |
| Window | `Client/MainForm`, `ProductionConsoleView`, `ProductProfilesView`, `BatchesView`, `OperatorView` | Section 4. The Phase 1.1E `FakeScanView` is replaced by the Console area, which hands every scan to the same `ScanProcessor` |

Unchanged: `ScanProcessor`, `RejectDispatcher`, `DispatchAttemptGuard`, `ScanResponseConsistency`, `FakePlc`, `FakeCamera`, `RejectWarningsList`, and all backend code.

**Saves of limits and Start (S1), as implemented.**

The three outcomes of a save, and how they are told apart:

| Outcome | What establishes it | Effect |
|---|---|---|
| **CONFIRMED** | The backend's own answer to that request: `201` with a version of that Product, newer than the newest one before the save, carrying the limits that were sent | The returned version goes on display. Start stays blocked until the profile has been read back from the backend successfully; then the record is cleared |
| **REFUSED** | The backend's own answer to that request with a refusal (`400/403/404/405/409/413/422`) | Nothing was stored. The record is cleared, the reason is shown, and the profile is read again |
| **UNKNOWN** | Anything else: no answer, a timeout, a server error, an answer that cannot be read or does not fit the request, the application stopping while the request was under way | Not sent again. Start stays blocked for that Product and no further save is sent for it |

| State of the save | Start for that Product | Product Profiles shows |
|---|---|---|
| Under way | Blocked: "Profile save in progress. Wait for confirmation before starting." | "SAVE IN PROGRESS" |
| Confirmed, not yet read back | Blocked: "The limits were saved as version N, but the profile has not been read back from the backend yet." | "SAVED as version N, but ..." and **Read backend profile**, which performs that reading |
| Confirmed and read back; or refused | Available | "Saved as version N", or the backend's reason |
| Unknown (also after a restart) | Blocked: "The outcome of a profile save for this Product is unknown and cannot be established from this client." | "SAVE OUTCOME UNKNOWN". **Read backend profile** shows the backend's newest version as information only |
| The record exists and cannot be read | Blocked for **every** Product; no save is sent | The fault, with the file name |

**The durable record.** `ClientCore/Production/ProfileSaveGuard.cs` keeps one small file, `unresolved-profile-saves.json`, in the per-user local application data folder (`SmartTrackV2\state`; the folder can be set with `SmartTrack:StateDirectory`).

- The entry is written **before** the request is sent. If it cannot be written, the request is not sent.
- It holds the Product ID and code, the two limits that were sent, the version number before the save, the state, the confirmed version when there is one, a time, and an identifier made by the client for its own record. No credential, no Barcode, no scan, no dispatch state.
- It is replaced as a whole: written to a new file, flushed to the disk, then moved over the old one.
- It is read when the application starts. A save that was under way then is unknown.
- A record that exists but cannot be read is not treated as empty: everything is blocked and the file is left untouched.
- It is separate from the production session. The selection, the Batch lock and a running state are never stored; a restart restores none of them.

**Why the version history does not settle an unknown save.** The backend has no identifier for a save request, and none is invented here. After an unknown outcome the client can read the versions of the Product, but another client can save the same Minimum Score and Expected Count at any time. A newer version with matching values is therefore not evidence that this client's save was stored, a higher version number is not either, and their absence is not evidence that the save will not still arrive. **Read backend profile** displays what the backend holds and says that it settles nothing.

**Operational limitation (not solved in this phase).** With the existing backend interface an unknown save can never be established afterwards from the client. The Product then stays blocked for Start on that Windows client, and no further save is sent for it from that client, across restarts. There is no button for it. Other Products are not affected, and another client is not blocked. Ending the block needs either backend support for identifying a save request (an idempotency key or an operation identifier, to be approved separately) or a deliberate maintenance procedure on the PC, outside the application, by someone who has established what the backend holds. Neither is part of Phase 1.1F.

Manual deletion of the state record or its folder is **not** a supported recovery mechanism: the client cannot tell a deleted record from one that was never written. Different state folders, Windows users and PCs do not share unsettled-save state.

Scope of the guard: per Product. A save for one Product does not block Start for another; it blocks again when its own Product is selected, whatever Batch is selected. It concerns saves sent by this client only: limits saved by another client are covered, as before, by Start's own reading and by the "LIMITS CHANGED" notice.

**Findings of the focused review of S1 (P1), and their fixes:**

| # | Finding | Fix |
|---|---|---|
| P1-A | An "Accept unknown outcome" action let the operator lift an unknown save with a Yes/No confirmation | Removed, with its confirmation box. Nothing operator-facing lifts an unknown save, and a check never authorises Start |
| P1-B | "Check save outcome" declared the save stored when a newer version had the same Minimum Score and Expected Count | Removed. The reading is information only; values and version numbers are never used as proof (above) |
| P1-C | The unsettled save was held in memory, so a restart erased it and allowed Start | The durable record above: written before the request, read at start-up, fail closed when unreadable |
| P1-4 | Two client processes on the same state folder each held their own copy of the record; one could load an empty record before the other wrote an unknown save, and allow Start | `StateDirectoryLock`: a Windows named mutex derived from the canonical full path of the state folder (case, separators, trailing separator and `.`/`..` normalised), taken before the record is read and before any Console operation, held for the life of the process. A second process on the same folder shows a message and exits (exit code 3). A crashed owner's mutex is released by Windows, so a restart works and reads the durable record again. If ownership cannot be established, the client does not start. **Scope: one folder on one computer** - not across PCs, Windows users with different folders, independently configured folders, or path aliases such as junctions, mapped drives or 8.3 names |
| P1-5 | The record was read only if `File.Exists` said so; an inaccessible file looked absent | The folder is created if needed and listed (proving it exists and is readable), then the file is opened. Only "file not found" from that open, in that verified folder, is a clean first run. A denied read, a sharing violation, a missing or unlistable folder, any other I/O or path error, and corrupt content are a fault: Start and saves are blocked for every Product, and the record is never deleted, replaced or repaired |

Decisions taken in the implementation, for review:

- **One Factory selector for the whole window.** It sits above the three tabs, so it is on screen with the Console, the Profiles and the Batches alike, and there is only one of it to keep consistent. The Console repeats the selected Factory as text.
- **What Start asks the backend, in this order:** the Products of the Factory (the Product must be among them), the Batches of the Factory (the Batch must be among them), the current profile of the Product, then the association (`PUT`, `201` or `200`). Any answer that is refused, unknown or does not match leaves production not started with the specific reason. Start checks the manual lock first and never sets it.
- **Late answers.** Every change of a selection invalidates the requests that were still under way for the earlier selection: their answers are discarded. While a Start is being verified, selections, Lock, Unlock and a second Start are refused.
- **Editing while running.** Saving limits, creating a Product and creating a Factory are refused while production runs in the window (U5). Creating a Factory is also refused while the Batch is locked, because the new Factory would have to be selected. Creating a Batch and adding an association are allowed at any time: they change no context.
- **Limits fields.** They show the limits in force, or nothing for a Product without a profile. No value is suggested. The only check in the client is that a number was typed; everything else is the backend's refusal, shown as received (U7).
- **Counters** count scans by the session that emitted them. A result of an earlier session is shown with a note and is not counted in the current one. An input fault is counted as FAULT while production runs.

## 7. UI corrections carried from Phase 1.1E (Gate B)

1. **One backend status.** The header and the Console show the same current state from one source, and cannot contradict each other.
2. **Honest freshness.** The status says when the backend was last heard from, or that the state is unknown or stale, instead of repeating an old "reachable".
3. **Scaling.** The layout is usable at 100 %, 150 % and 300 % display scaling. No control is clipped; where everything cannot be visible at once, the window scrolls or reflows. It is not assumed that all controls fit a small screen at 300 %.
4. **Text with colour.** Every coloured indicator keeps its text.

None of these changes a scan or dispatch decision.

As implemented:

- **One source.** Every request of the client, the health check included, reports into `BackendLink`. The window has one status line, in the header above the tabs; the former second line is gone. A failed scan request therefore changes the same line that a health check had set.
- **Freshness.** The line reads `REACHABLE - last answer HH:mm:ss UTC`, `NOT REACHABLE - checked HH:mm:ss UTC` or `UNKNOWN`. An observation older than 30 seconds is shown as `UNKNOWN ... (stale)` with its time and age, never as the current state, and the window then asks the health endpoint again by itself. The 30 seconds are a display setting of this window (**PROPOSED**), not a device or PLC timing rule.
- **Scaling.** The window opens no larger than the working area of its screen. The editor columns scroll vertically, the result lists scroll horizontally, and the list areas take the remaining width.
- **Verified:** at 300 % on a 3840 x 2160 display (the real executable, 56 scripted checks), and at 100 % by running the same executable as a DPI-unaware process on a 1280 x 720 working area. **Not verified: 150 %.** No display at that scaling was available; it is on the manual checklist.

## 8. Acceptance

**Gate A:** this contract and revision 1.5 record U1 to U8; the mapping of section 5 holds against the implementation; the full backend suite passes on the guarded PostgreSQL test database with no skip; no migration, no Batch status and no scan refusal for a locked Batch exist.

**Gate B (ClientCore and cross-process tests):**

1. After start-up: not started, nothing locked, Emit Scan unavailable; only read requests were sent.
2. Start is refused until a Product with a profile and a Batch are selected and the Batch was locked manually; selecting them does not lock, and Start does not lock.
3. Lock Batch and Unlock Batch send nothing to the backend.
4. While locked, the Batch and the Factory cannot be changed; while running, the Product cannot be changed either.
5. Unlock is refused while running, and needs a confirmation when stopped.
6. Start creates or verifies the association (`201` then `200`); a failed or unknown answer leaves production not started.
7. Every scan carries exactly the Product and Batch of the context at the moment it was emitted; scans made with the Batch locked are accepted and stored under that Batch.
8. Stop, another Product, Start: the Batch stays locked; later scans carry the new Product, earlier events keep theirs.
9. A scan in flight when Stop is pressed is neither cancelled nor sent again; its result is shown, and a RED result is dispatched exactly once.
10. New limits saved while production is stopped apply to the next scan; when the displayed limits differ from the answer's, the mismatch is shown and the display refreshed; the result is the backend's.
11. Profile editing is unavailable while running. A refused limit is shown with the backend's reason.
12. A restart restores nothing and dispatches nothing; warnings are only read.
13. With several Factories none is preselected; with one it is.
14. Every Phase 1.1E test passes unchanged.
15. A late answer with version 1 does not replace version 2 on display; a late answer for another Product is ignored; readings answered in any order end on the newest version; a Batch selected while the limits are read does not discard them.
16. Start is refused while a save of limits from this client for the selected Product is under way; available again only after a confirmed save and a successful reading back; not blocked after a refusal; blocked after an unknown outcome, with no second POST, and neither a reading of the backend nor any operator action lifts it; identical limits saved by another client do not resolve it; a restart after an unknown outcome or during a save still blocks; a record that cannot be written stops the request, and one that cannot be read blocks every Product.

**Final Fake end to end:** the workflow above through the real window against the real backend and PostgreSQL, including the UI corrections of section 7 at the three scaling levels, with screenshots, and a short manual checklist for what automation cannot prove.

## 9. Pending decisions that 1.1F does not resolve

| ID | Open point | Position held by 1.1F |
|---|---|---|
| P-12 | Batch lifecycle: open, close, reopen, number of open Batches | No lifecycle. "Lock Batch" is a Console selection lock only (U1) |
| P-13 | A scan when no Batch is selected | The Console requires a Batch (U2). The backend rule is unchanged and still undecided for production |
| P-28 | Product selection in production | Decided for the Fake MVP, not open: selection before start, fixed during a session, changed through Stop → Select → Start, not restored after a restart (U3, U4). Still open for production: who may select, and events that arrive from real devices while nothing is selected |
| P-29 | A result without a usable Product context | Cannot be emitted from the Console; the backend refuses it as before |
| P-32 | When a profile version takes effect; Product lifecycle | The version in force at first processing (1.1E, V1). Editing blocked in a client while it is running (U5) |
| P-04 | Score range and Count semantics | Technical validation only (U7) |
| P-33, P-34 | PLC event records; pairing with Camera results | Not implemented |
| P-07, P-15 to P-18 | PLC timing, Reject signal semantics, feedback, site procedure | Untouched |
| — | Access control for configuration and unlock in production | Open (U6) |
| — | Product and Batch switching against real devices, and any timing of it relative to PLC events | Open. What is decided here is the Fake MVP Console workflow only |
