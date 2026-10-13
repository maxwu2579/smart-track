# Smart Track V2 — Phase 1.1E Implementation Contract: First Fake Scanning Vertical Slice

> 2026-10-13 (Asia/Shanghai) · Implementation contract linked from the [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) (revision 1.4, sections 19 and 20). Builds on the [Phase 1.1D contract](SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md), which stays in force unchanged.<br>
> The MVP Requirements stay authoritative for business rules. Where the two disagree, the MVP Requirements win.<br>
> Labels: **CONFIRMED** (owner decision), **PROPOSED** (engineering choice, open to review), **PENDING** (undecided; not assumed).<br>
> Fake devices and synthetic data only. Nothing here connects to a camera or a PLC, and nothing here is approved for production.

## 1. Scope and gates

One synthetic scan travels: FakeCamera (client) → ClientCore → backend evaluates and commits → response → FakePLC (client), only for a committed Reject Request → live display.

| Gate | Content | Review |
|---|---|---|
| A — Backend | Sections 3 to 8 of this contract: scan evaluation, atomic persistence (revision `0005`), History setting, Reject dispatch state, internal Fake API | Independent review before Gate B starts |
| B — Client | Section 9: FakeCamera, HTTP transport and retries, FakePLC and dispatcher, minimal WinForms view | Independent review, including real C# → HTTP → PostgreSQL → FakePLC runs |
| Final | Section 10: one cross-layer acceptance run | Independent approval completes Phase 1.1E |

The gates are review steps inside Phase 1.1E, not separate phases. All scan rules live in the backend; the client evaluates nothing.

## 2. Owner decisions recorded on 2026-10-13 (CONFIRMED, for the internal Fake MVP)

| # | Decision |
|---|---|
| H1 | History is ON when no setting has ever been recorded. |
| H2 | Every change of the History setting is kept in an append-only log. |
| H3 | History ON saves a complete, searchable Scan History record per scan. History OFF creates no new Scan History record. |
| H4 | History OFF still keeps Global Barcode keys, Event Receipts, Scan Decisions and Reject Requests, and deletes no existing History. |
| H5 | A Reject Request keeps the original Barcode text, its reasons and its dispatch information, also when History is OFF. |
| H6 | Operational records must not become an alternative public or searchable Scan History. |
| R1 | The FakePLC dispatcher belongs in C# ClientCore. The backend owns the scan decision, the persistent Reject Request and its dispatch state. |
| R2 | A Reject Request that was not dispatched promptly is never dispatched automatically later (after a crash, a restart or exhausted retries). It stays visible as an operational warning. |
| R3 | No real-world stale timeout or PLC timing budget is invented. |
| R4 | A Reject action whose outcome is uncertain is never resent automatically. |
| R5 | A committed logical Reject Request is not proof that a PLC call or a physical rejection succeeded. |
| V1 | The applicable Product Profile version is fixed during the first backend processing of a scan event and persisted with the committed decision. A replay returns the original version and decision; a committed event is never re-evaluated with a newer profile. (P-32 stays pending for production.) |

### 2.1 Owner decisions recorded after the Gate B review (CONFIRMED)

| # | Decision |
|---|---|
| C1 | **RED** is `DUPLICATE`, `LOW_SCORE` or `COUNT_TOO_SHORT`. Windows issues one Reject signal, through the authorised dispatch flow, for each RED scan event. |
| C2 | **ORANGE** is `NO_READ`: a valid production event with missing Camera scan data. Windows records it and issues no Reject signal. |
| C3 | **GREEN / WHITE** is `PASS`. Windows records it and issues no Reject signal. |
| C4 | Input faults, protocol errors and unconfirmed database outcomes are never presented as PASS and never silently turned into a normal `NO_READ` event. |
| C5 | All scan evaluation stays in the Python backend. |
| D1 | The earlier blanket rule "`replayed` true means never dispatch" is withdrawn. A newly confirmed RED scan follows the normal dispatch flow. If the first answer was lost and a retry of the **same, currently active** scan event returns RED with `replayed` true, Windows still dispatches, provided the Reject Request is `PENDING` and no dispatch attempt has been made. |
| D2 | The dispatch always goes through the backend's dispatch-start authorisation and the ClientCore once-only guard. One active event produces at most one FakePLC driver call. |
| D3 | Nothing is dispatched again for `DISPATCHING`, `DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN`. |
| D4 | An unknown database commit result triggers no PLC call until the result is confirmed. |
| D5 | Historical `PENDING` requests are never dispatched automatically after Windows restarts. Warning refresh and History views never trigger a dispatch. |
| D6 | A new physical scan of the same Barcode has a new event ID, is evaluated as `DUPLICATE` and follows the normal RED dispatch flow. |

D1 refines R2: a Reject Request is still never dispatched "later" (after the submission of its event ended, after a restart, from a warning list). What changed is that the repetition of a lost answer inside the same submission is part of that submission, not "later".

## 3. Scan event and fingerprint

A scan event is one complete, valid, synthetic camera result plus an explicitly supplied test context:

| Field | Rule |
|---|---|
| `source_event_id` | UUID, generated once per observation by the source; every retry reuses it. |
| `barcode` | Raw OCR text, kept exactly; the 1.1D rules apply unchanged (256 code points, exact, whitespace-only refused, empty = empty read). |
| `camera_score`, `camera_count` | As received. Only technical limits (finite decimal with bounded digits; non-negative 32-bit integer). |
| `captured_at` | Capture time with an explicit UTC offset. |
| `product_id` | Test Product context. Required. |
| `batch_id` | Test Batch context. Optional. |

**Fingerprint, version 2** (PROPOSED): SHA-256 over the version 1 fields plus `captured_at` (as UTC, microsecond precision). A scan event and a 1.1D observation therefore never share a fingerprint version: an event ID already used by one kind is an idempotency conflict for the other, never a silent replay.

## 4. Deterministic evaluation (backend only)

| Condition | Outcome |
|---|---|
| Empty Barcode | `NO_READ`. Exclusive: Score and Count are not evaluated into reasons. No key, no Reject Request. |
| Non-empty Barcode whose key was already occupied (1.1D claim `DUPLICATE`) | reason `DUPLICATE` |
| Camera Score strictly below the profile version's minimum | reason `LOW_SCORE` |
| Camera Count strictly below the profile version's Expected Count | reason `COUNT_TOO_SHORT` |
| Non-empty Barcode with at least one reason | `RED`, with every applicable reason kept |
| Non-empty Barcode with no reason | `PASS` |

- Equality with either limit is not a reason. A Count above the Expected Count is not a reason.
- The Count is the received value, never the length of the Barcode string.
- Both limits come from one profile version of the supplied Product. No built-in limit exists: 30 is never used, and a missing limit stops evaluation.
- Barcode format rules are not evaluated (**P-11**).
- The first occurrence of a non-empty Barcode occupies the global key whatever its Score and Count (1.1D, unchanged).

## 5. Atomic persistence (revision `0005`)

One database transaction per scan event writes all of the following, or none:

1. Event Receipt and Global Barcode claim, through the unchanged 1.1D `claim_in_transaction`. The receipt records the profile version in force (V1).
2. **Scan Decision** (`scan_decisions`): result, the three reason flags, and whether History recorded this scan.
3. For `RED`, exactly one **Reject Request** (`reject_requests`) in state `PENDING`, keyed by the event ID, holding the original Barcode text.
4. With History ON, one **Scan History** row (`scan_history`): Barcode, Camera Score, Camera Count and capture time as received.

Rules:

- The Barcode claim is never committed ahead of the decision. A failed or rolled-back transaction leaves no receipt, key, decision, Reject Request or History row.
- A replay (same ID, same content) returns the stored decision, the original profile version and its limits, and the existing Reject Request with its current dispatch state. It writes nothing: no new History row, no second Reject Request.
- Same ID with different content is `409 idempotency_conflict`; nothing is written.
- Replay and recovery read the receipt and the decision only. They never depend on Scan History.
- Unknown commit outcome: the backend looks the event up once by `source_event_id`. Found → the committed result. Not found or lookup failed → `commit_outcome_unknown`; never "failed", never PASS. The caller sends the same event again with the same ID.
- Rows of `scan_decisions` and `scan_history` are never updated or deleted. A Reject Request changes only its dispatch state and timestamps (section 7).

Context checks (unchanged from 1.1D): the Product must exist and have a profile version, and that version must belong to the Product; a supplied Batch must exist and belong to the Product's Factory. No Batch lifecycle is assumed and the Batch/Product association is not used as a whitelist (**P-12**, **P-13**). A refusal writes nothing and is not a business outcome (**P-29**).

## 6. History setting

- Table `history_setting_changes` is append-only: one row per change, with the new value and the time. The current setting is the latest row; with no row it is **ON** (H1).
- Setting the value it already has records nothing.
- Each scan transaction reads the setting once and stores what it used on the Scan Decision (`history_recorded`). A History row exists exactly when that flag is true.
- Changing the setting deletes nothing, and reaches none of: `global_barcodes`, `event_receipts`, `scan_decisions`, `reject_requests`.
- With History OFF, a PASS or `NO_READ` scan leaves its receipt and decision (no Barcode text, Score or Count). A RED scan also leaves its Reject Request with the Barcode text (H5).
- Not searchable history (H6): no endpoint lists decisions or Reject Requests by Barcode, and neither table has a Barcode index. The only listing is of Reject Requests that still need attention (section 7).
- History query, filters and export are later increments. Search indexes on `scan_history` are added with them.

## 7. Reject dispatch state machine

States of a Reject Request:

| State | Meaning |
|---|---|
| `PENDING` | Committed with the RED decision. No dispatch attempt authorised. |
| `DISPATCHING` | One attempt authorised and durably recorded. The driver may have been called; the outcome is not recorded yet. |
| `DISPATCHED` | The adapter reported success. "Handed to the driver", nothing more: not proof of a PLC write or a physical rejection (R5). |
| `DISPATCH_FAILED` | The adapter reported a failure and it is known nothing was sent. |
| `UNCERTAIN` | The client reported that the outcome of the call is unknown. |

Transitions, all persisted by the backend:

| Operation | Rule |
|---|---|
| **Start** with a client-generated attempt ID | `PENDING` → `DISPATCHING`, atomically, recording the attempt ID. The response says `authorised: true`. |
| Start repeated with the **same** attempt ID while `DISPATCHING` | The same authorisation is returned (`authorised: true`): this is how a client whose first answer was lost learns that it may make its one call. It is not a second authorisation. |
| Start with a **different** attempt ID, or in any state after `DISPATCHING` | `authorised: false`. A request accepts exactly one attempt ID, ever. |
| **Result** (`DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN`) with the attempt ID | `DISPATCHING` → that state. Repeating the same result is harmless. A different result afterwards, a wrong attempt ID or a request that was never started is refused with `409`. |

Client obligations (Gate B), which the backend cannot enforce:

- One attempt ID authorises **at most one** driver call. The client calls the driver only after it received `authorised: true`.
- The client starts a dispatch only as part of the processing of its own, currently active scan submission, and only for a `PENDING` request: when the answer says the event was newly recorded, or when the answer is the replay that a repetition of that same submission received after its earlier attempt ended unknown (D1). It never starts one for a request it finds later (after a restart, after its retries were exhausted, from a warning list, or from a replay of an event submitted earlier) (R2, D5).
- An unknown outcome is reported as `UNCERTAIN` and never retried (R4).

Warnings, with no timing rule (R3): every request not in `DISPATCHED` is listed by the warnings endpoint with a `warning` value: `NOT_DISPATCHED` (`PENDING`), `OUTCOME_UNCERTAIN` (`DISPATCHING` or `UNCERTAIN`: a client that crashed mid-attempt leaves `DISPATCHING`, which is treated as uncertain), or `DISPATCH_FAILED`. Nothing moves a request out of these states automatically, and nothing resends. There is no `EXPIRED` state and no stale threshold in this increment (**P-07**).

### 7.1 Reading the warnings: pagination

The warnings endpoint never returns the backlog as one unbounded or silently truncated list. Each response is one page and says how much it does not contain.

| Aspect | Rule |
|---|---|
| Order | Newest first: creation time descending, then event ID descending. The event ID is unique, so the order is total even when creation times are equal. |
| Page size | `limit`, 1 to 200, default 50. Anything else is `422`. |
| Position | Keyset, not offset. `cursor` is the opaque `next_cursor` of the previous page; it names that page's last item, and the next page holds what is strictly older. A malformed cursor is `422`. |
| Cursor anchor | A cursor must name a stored Reject Request **and** carry that request's stored creation time. A well-formed cursor naming no stored request, or pairing a stored request with another time, is `422`: such a position was never issued, and reading from it would silently skip warnings. The request need not still be a warning: a cursor whose request has since become `DISPATCHED` stays valid. The page is read from the stored position, not from the text of the cursor. |
| `total_count` | The number of all warnings at the moment the page was read, whatever the page size. |
| `has_more`, `next_cursor` | `has_more` is true when older warnings exist beyond this page; `next_cursor` is then present, and absent otherwise. |
| Database work | One count and one query of at most `limit + 1` rows per page. The backlog is never loaded into memory. |

Example: `GET /api/v1/internal/fake/reject-requests/warnings?limit=2`

```json
{
  "items": [
    {"source_event_id": "…", "barcode": "SYN-0002", "reasons": ["LOW_SCORE"], "state": "UNCERTAIN",
     "warning": "OUTCOME_UNCERTAIN", "dispatch_attempt_id": "…", "dispatch_started_at": "…",
     "dispatch_result_at": "…", "created_at": "2026-10-13T08:15:02.418Z"},
    {"source_event_id": "…", "barcode": "SYN-0001", "reasons": ["DUPLICATE"], "state": "PENDING",
     "warning": "NOT_DISPATCHED", "dispatch_attempt_id": null, "dispatch_started_at": null,
     "dispatch_result_at": null, "created_at": "2026-10-13T08:15:01.007Z"}
  ],
  "total_count": 263,
  "has_more": true,
  "next_cursor": "MjAyNi0xMC0xM1QwODoxNTowMS4wMDcwMDArMDA6MDB8…"
}
```

The next page is `GET …/warnings?limit=2&cursor=<next_cursor>`.

Consistency while paging. The order key (creation time, event ID) is fixed when a request is created and never changes, so following the cursors returns every request that is still a warning exactly once. What changes between two page reads is reflected, not hidden:

- a request that became `DISPATCHED` is not listed on later pages (a cursor naming such a request still works: it is a position, not a row);
- a warning created after the first page was read is newer than every cursor, so it is seen only by reading again from the first page;
- `total_count` is counted at each read and may differ from page to page. The pages are not one snapshot.
- Within one read, the anchor check, the count and the items are separate statements under PostgreSQL's default `READ COMMITTED` isolation. A change committed between them can make `total_count` differ by that change from what the items imply. `total_count` is an indication for display, not a figure to reconcile against the rows (tracked, section 12).

What the anchor check is, and is not. It refuses positions that do not exist in the database, so a made-up cursor cannot move reading to an arbitrary point. It is **not** a cryptographic guarantee that the server issued the cursor: any stored Reject Request with its true creation time is a valid position, including one that was never the end of a page. Reading from such a position returns exactly the warnings older than it, which the same caller can already read page by page. No signing, secret or key is used in this internal Fake MVP.

Reading warnings changes nothing: no expiry, no dispatch, no resolution.

## 8. Internal Fake API (Gate A)

All under `/api/v1/internal/fake`, with the 1.1D restrictions unchanged: mounted only when `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED=true`, a configuration error in production and never mounted there, loopback connections only, no header trust.

| Method and path | Purpose | Responses |
|---|---|---|
| `POST /scan-events` | Process one synthetic scan event | `201` new, `200` replay; `409 idempotency_conflict`; `409 product_context_not_usable`; `409 product_factory_mismatch`; `404` unknown Product or Batch; `422` invalid input; `500 commit_outcome_unknown`; `503` |
| `GET /scan-events/{source_event_id}` | The committed result of an event | `200`; `404` (not there now; not proof it was never committed) |
| `GET /history-setting`, `PUT /history-setting` | Read and change the History setting | `200` |
| `POST /reject-requests/{source_event_id}/dispatch-start` | Authorise one dispatch attempt | `200` with `authorised`; `404` |
| `POST /reject-requests/{source_event_id}/dispatch-result` | Record the outcome of the attempt | `200`; `409 dispatch_not_started`, `dispatch_attempt_mismatch`, `dispatch_result_conflict`; `404` |
| `GET /reject-requests/{source_event_id}` | One Reject Request | `200`; `404` |
| `GET /reject-requests/warnings?limit=&cursor=` | One page of the Reject Requests not in `DISPATCHED`, newest first, with `total_count`, `has_more` and `next_cursor` (section 7.1) | `200`; `422` invalid `limit`, malformed `cursor`, or a `cursor` that names no stored position |

The scan response carries: result, reasons, the Barcode claim, the Product, Batch and profile version, the two limits that were applied, whether History recorded the scan, the Reject Request (or none) and `replayed`. The 1.1D `scan-observations` endpoints are unchanged.

## 9. Gate B — client (after Gate A approval)

FakeCamera in ClientCore with stable event IDs and a synthetic input fault that is never submitted as a scan; a clearly labelled test Product and optional Batch context; HTTP transport with bounded retries using the same event identity; unknown outcomes shown as unconfirmed, never PASS; `409` shown as a fault; FakePLC adapter and dispatcher honouring section 7; a minimal WinForms live view (Barcode, Score, Count, result text and colour, reasons, dispatch state, faults, backend reachability, History state). No scan rule is implemented in C#.

Reject warnings in the client (required): the view shows the warning count from `total_count`, not the number of rows it happens to have loaded; whenever `has_more` is true it says visibly that more warnings exist than are shown, and offers a way to load the next page with `next_cursor`. A first page must never be presented as the complete list. Because new warnings arrive at the front, the client refreshes from the first page rather than only extending an old one.

### 9.1 Warning view (required)

- The view displays both `total_count` and the number of warnings currently loaded (for example "50 of 263 loaded").
- It indicates visibly when more warnings exist than are loaded, and supports both refresh (from the first page) and loading further pages.
- Reading warnings is display only. A warning GET, a refresh or a page load never triggers a FakePLC dispatch, a dispatch-start or a dispatch-result, for any listed request in any state.

### 9.2 Dispatcher (required)

- **One-time driver-call guard.** ClientCore holds an atomic guard keyed by `(source_event_id, attempt_id)`. The driver is invoked only by the caller that wins the guard for that key, and the guard is taken before the call, never after it. A key that has been taken is never released for another call.
- **Duplicate authorisation.** Receiving the same `authorised: true` dispatch-start response twice, in sequence or handled concurrently (for example after a retry whose first answer arrived late), produces at most one FakePLC invocation.
- **Unknown dispatch-start outcome.** A dispatch-start whose outcome is unknown (timeout, lost response, `500 commit_outcome_unknown`) authorises nothing. The client may repeat the start with the same attempt ID to learn the outcome; it never calls the driver blindly.
- **Unknown adapter outcome.** Once the FakePLC call for an attempt has an unknown outcome, the client reports `UNCERTAIN`. Later retries may reconcile or report status with the backend; they never invoke FakePLC again for that request.
- **Restart.** On start-up the client does not resume, dispatch or re-dispatch any `PENDING` or `DISPATCHING` request it finds. They remain warnings (R2). The in-memory guard being empty after a restart is therefore never a reason to call the driver.
- **Claims.** Neither the client nor its documentation claims guaranteed physical rejection or exactly-once physical execution. The guarantee is at most one FakePLC adapter invocation per authorised attempt within the client's control; `DISPATCHED` means the adapter reported success, nothing more (R5).

### 9.3 Gate B as implemented

| Part | Where | What it does |
|---|---|---|
| FakeCamera | `ClientCore/Scanning/FakeCamera.cs` | New event ID per scan, generated once; measurements carried as supplied (the Count is never derived); capture time in UTC microseconds; input faults are a separate type that the scan flow cannot accept. Opens no socket |
| Transport | `ClientCore/Api/FakeScanApiClient.cs` | The Gate A endpoints and the read-only Factory, Product and Batch lists. A request is serialised once and every retry sends the same bytes. `400/403/404/405/409/413/422` are refusals and are never retried; no answer, a timeout, any other status (including `500 commit_outcome_unknown` and `503`) and an answer that is not understood are an unknown outcome, retried `HttpRetryCount` times (default 2) and never a success |
| Scan flow | `ClientCore/Scanning/ScanProcessor.cs` | Shows what the backend decided. The only place a dispatch is started (rule below) |
| Answer check | `ClientCore/Scanning/ScanResponseConsistency.cs` | The one gate between a `2xx` scan answer and a confirmed result (below) |
| Dispatcher and guard | `ClientCore/Dispatch/RejectDispatcher.cs` | Section 9.2 |
| FakePLC | `ClientCore/Dispatch/FakePlc.cs` | In memory. Outcome Success, Failure or Timeout, optional delay, every call counted |
| Warning list | `ClientCore/Presentation/RejectWarningsList.cs` | Section 9.1. Has the API client and nothing else: it cannot reach the dispatcher or the driver |
| Window | `Client/FakeScanView.cs` | Test context, FakeCamera panel, live results, status, warnings. Text and colour only |

**Consistency of a scan answer (fail closed).** A `2xx` answer to a scan becomes a result only if it is the answer to that observation and does not contradict itself. The check runs once, before the result is shown and before any dispatch step. It compares parts of the answer with each other and with what was sent; it compares no Score or Count with a limit and decides no duplicate.

| Rule | Detail |
|---|---|
| Correlation | `source_event_id`, `product_id` and `batch_id` are the ones sent; `profile_version_id` and `recorded_at` are present |
| Replay flag | `201` with `replayed` false, or `200` with `replayed` true. Nothing else |
| `PASS` | No reasons, no Reject Request, `barcode_claim` `FIRST_OCCURRENCE` |
| `NO_READ` | No reasons, no Reject Request, `barcode_claim` `NOT_APPLICABLE` (and only `NO_READ` has that claim) |
| `RED` | At least one reason; known values, each once, in the backend's order; exactly one Reject Request |
| `DUPLICATE` | The reason is present exactly when `barcode_claim` is `DUPLICATE` |
| Reject Request | For this event; the same reasons as the scan; the Barcode that was sent; `created_at` present |
| Reject Request state | `PENDING`: no attempt ID, no timestamps, warning `NOT_DISPATCHED`. `DISPATCHING`: attempt ID and start time, no result time, `OUTCOME_UNCERTAIN`. `DISPATCHED`, `DISPATCH_FAILED`, `UNCERTAIN`: attempt ID and both times, with no warning, `DISPATCH_FAILED` and `OUTCOME_UNCERTAIN` respectively. A newly recorded request (`replayed` false) is `PENDING` |

An answer that breaks a rule is shown as `UNCONFIRMED` with "PROTOCOL FAULT" and the rule that was broken (a field and a rule, never a value). No dispatch-start is sent, FakePLC is not called, the answer is discarded, and the event is neither sent again nor replaced by a new one; its `source_event_id` stays on the row. An answer that cannot be read at all (a missing member, a `null` where a value belongs, an unknown value) is an unknown outcome as before: the same event is repeated a bounded number of times and then shown as `UNCONFIRMED`.

**When a RED result is dispatched (D1 to D6, CONFIRMED).** After the answer passed the check above, the scan flow looks at three things: the result, how the answer was obtained, and the state of the Reject Request.

| Answer to the active submission | Reject Request | Action |
|---|---|---|
| `PASS` or `NO_READ`, new or replayed | none | Nothing. No dispatch-start, no FakePLC call |
| RED, newly recorded (`201`, `replayed` false) | `PENDING` | Dispatch: dispatch-start, guard, one FakePLC call, result |
| RED, replay (`200`) received by a **repetition inside this submission**, after every earlier attempt of it ended unknown (lost answer, timeout, `500 commit_outcome_unknown`, `503`) | `PENDING` | Dispatch, exactly as for a new record |
| RED, replay received by such a repetition | `DISPATCHING`, `DISPATCHED`, `DISPATCH_FAILED`, `UNCERTAIN` | Nothing. Shown with its state: an attempt was already made |
| RED, replay received by the **first** attempt of a submission | any, including `PENDING` | Nothing. The event was submitted before this submission began (an earlier call or an earlier run of the client): it is not the active event. Shown with its state |
| Outcome unknown after all repetitions | unknown | `UNCONFIRMED`. Nothing is dispatched |
| Answer refused by the check above | — | `UNCONFIRMED`, protocol fault. Nothing is dispatched |

"Active" is decided without any timing rule (R3): the client knows that a replay belongs to the active event only because the same submission sent that event a moment ago and did not learn the outcome. The repetition carries the same event ID and the same bytes. In every dispatching row the backend's dispatch-start authorisation (one attempt ID per request, ever) and the once-only guard still decide whether the driver is called, so repeated, duplicated or concurrent replays of one event produce one FakePLC call at most.

A new physical scan of the same Barcode is another event with a new ID. The backend evaluates it (`DUPLICATE`) and it follows the first RED row.

Decisions taken in the implementation, for review:

- **A replay received by the first attempt is never dispatched, even when its request is `PENDING`.** This is how "the same currently active scan event" (D1) and "never dispatch historical `PENDING` requests" (D5) are told apart in code. The client itself never produces such a replay: FakeCamera gives every scan a new event ID and an observation is submitted once. It arises only when something sends an old event again.
- **A submission that ends `UNCONFIRMED` is over.** If the backend did commit a RED result, its request stays `PENDING` and is listed as `NOT_DISPATCHED`; it is not dispatched afterwards (R2, D4).
- **The guard is stored per source event.** Taking the permission for `(source_event_id, attempt_id)` is one atomic insert keyed by the source event, so it also refuses any other attempt for that event in this process. It is in memory, never released, and empty after a restart.
- **An unknown dispatch-start is left alone.** The driver is not called, and the client does not try to correct the backend's record: if the backend did record the start, the request stays `DISPATCHING` and is listed as `OUTCOME_UNCERTAIN`, although this client knows it made no call. Nothing resends it.
- **No timeout of the client's own is applied to the driver call.** A timeout is something the FakePLC simulates. Any exception from the driver, and the window closing during the call, is `UNCERTAIN`.
- **Fake mode is opt-in in the client too:** `SmartTrack:FakeScanEnabled`, false by default, refused in Production and for a backend that is not on the loopback interface. When it is off the client sends nothing to the Fake endpoints.

Crash and restart, exactly:

| The client stops... | Backend state afterwards | After restart |
|---|---|---|
| before the scan answer arrives, or between a lost answer and its repetition | Scan committed or not; a RED request is `PENDING` | Listed as `NOT_DISPATCHED`. Never dispatched (D5) |
| after RED is confirmed, before dispatch-start is sent | `PENDING` | Listed as `NOT_DISPATCHED`. Never dispatched |
| after dispatch-start was recorded, before the FakePLC call | `DISPATCHING` | Listed as `OUTCOME_UNCERTAIN`. No call was made, but nothing can prove that afterwards, so nothing is sent |
| during the FakePLC call | `DISPATCHING` | Listed as `OUTCOME_UNCERTAIN`. Not called again |
| after the call, before the result is recorded | `DISPATCHING` | Listed as `OUTCOME_UNCERTAIN`, even if the adapter had acknowledged. Not called again |

Limits of the client-side guard. It guarantees at most one FakePLC adapter invocation per source event within one running client process. It does not survive a restart, and it does not coordinate two client processes; in both cases the protection is that a client dispatches only for the event it is submitting at that moment, together with the backend accepting one attempt ID per request. It says nothing about what a device does with a call: `DISPATCHED` means the FakePLC adapter acknowledged one call, not that anything was physically rejected, and nothing here is an exactly-once physical guarantee.

## 10. Acceptance

**Gate A (backend, unit and real PostgreSQL):** PASS at both limits; each RED reason alone; all three together with one Reject Request; `NO_READ` with no key and no request; uniqueness across Products, Batches and Factories; profile version fixed on first processing and unchanged on replay; History ON → OFF → ON; History OFF with a RED request keeping its Barcode; replay and conflict; concurrent scans of one Barcode; rollback and failed commit; unknown commit and reconciliation; dispatch transitions, concurrent starts and no double authorisation; warnings paging (none, exactly 200, more than 200, several pages, newest failures first, equal creation times, changes between pages, invalid parameters; a server-issued cursor accepted, a cursor naming no stored request or pairing a stored request with another time refused, a cursor whose request became `DISPATCHED` still valid; no state change from any GET); production and network restrictions; no regression of 1.1A to 1.1D.

**Gate B (client, explicit acceptance tests):** (1) the same authorised dispatch-start response delivered twice in sequence results in exactly one FakePLC invocation; (2) the same authorised response handled concurrently by several threads or tasks results in exactly one FakePLC invocation, repeated enough times to exercise the race; (3) an unknown dispatch-start outcome results in zero invocations until an `authorised: true` answer is received; (4) after an unknown adapter outcome, any number of retries results in no further invocation; (5) a restart with `PENDING` and `DISPATCHING` requests present results in zero invocations; (6) loading, refreshing and paging the warning view results in zero invocations and zero dispatch calls to the backend; (7) the warning view shows `total_count`, the loaded count and a visible "more exist" indication when `has_more` is true.

**Replay dispatch (D1 to D6; ClientCore tests, and the real backend with PostgreSQL where marked):** (1) a new RED makes one authorised FakePLC call; (2) a lost first scan answer, the same event ID repeated and a RED replay make one call *(also real backend)*; (3) a further replay of that event makes no additional call *(also real backend)*; (4) the same replay handled concurrently makes one call at most, with a shared guard and, separately, with clients that share nothing but the backend *(real backend)*; (5) a replay whose request is `DISPATCHING`, `DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN` makes no call; (6) a restart with historical `PENDING` requests makes no call; (7) `PASS` and `NO_READ` make no call, new or replayed; (8) a contradictory answer is `UNCONFIRMED` with no call; (9) a new scan of the same Barcode has a new event ID, is `DUPLICATE` and makes its own one call *(also real backend)*.

**Final end to end (after Gate B):** FakeCamera → ClientCore → FastAPI → PostgreSQL → committed decision → FakePLC → WinForms, covering the Gate A cases plus: two Products with different profiles in one Batch; `STV2-SITE-BUG-001`; a lost HTTP response, retries and a process restart; a commit failure with zero FakePLC calls; an unknown commit never shown as PASS; FakePLC failure or uncertainty with no resend; logical Reject, driver acknowledgement and physical rejection kept visibly apart.

## 11. Pending decisions that 1.1E does not resolve

| ID | Open point | Position held by 1.1E |
|---|---|---|
| P-06 | Action beyond showing an input fault; a complete result with abnormal Score or Count | Input faults are not submitted. Any finite Score and non-negative Count is evaluated as received; technically unusable values are refused and write nothing. No Reject for faults |
| P-09 | Whitespace-only OCR | Refused; nothing written (1.1D) |
| P-11 | Format rules | Not evaluated |
| P-12, P-13 | Batch lifecycle; scan without an open Batch; Batch restricting Products | Batch optional; no status; association not checked |
| P-28 | Source of the Product context | Supplied explicitly as test scaffolding |
| P-29 | Complete result without a usable Product context | Refused; nothing written; no status, key or Reject implied |
| P-32 | When a profile version takes effect in production | Fake MVP only: the version in force at first processing (V1) |
| P-07, P-15 to P-18 | PLC timing, Reject signal semantics (the address is configurable; M420 is an example), feedback, site procedure | Untouched. No timeout, no `EXPIRED`, no real adapter, no address setting |
| P-01 to P-05 | Camera protocol | Untouched. FakeCamera opens no socket |
| P-33, P-34 | The PLC's event record interface; how a PLC event record and a Camera result are associated, and how missing Camera data is represented (MVP Requirements, section 20) | Not implemented. The Fake flow submits one already-complete synthetic event; `NO_READ` here is an empty Barcode. Malformed input is not treated as an ORANGE event |
| P-19 | Retention of Reject and operational records | No deletion in this increment; period undecided |

## 12. Tracked notes from the Gate A review

Not blocking Gate A. Kept here so they are not lost.

| Note | Status |
|---|---|
| The warnings listing returned the oldest 200 requests with no sign that more existed (P1) | Fixed: section 7.1 |
| A well-formed but made-up cursor named a position that did not exist, so warnings were skipped silently | Fixed: cursor anchor check, section 7.1. Not a cryptographic proof of issuance, by decision |
| `total_count` and the items of one response are read by separate statements under `READ COMMITTED` and may differ by a concurrent change | Open, P2: documented in section 7.1; not changed |
| The History OFF user notice (MVP Requirements, section 8.3; wording PROPOSED) does not yet say that a RED scan's Barcode is kept on its Reject Request | Done in Gate B: MVP Requirements 8.3 and the client's History notice say that RED Reject Requests keep the raw Barcode text. Wording still PROPOSED |
| The backend cannot tell a prompt dispatch from a late one, because no timing rule exists | Open by decision (R3): a client obligation, section 7 |
| One driver call per attempt ID is guaranteed by the client, not by the backend | Implemented in Gate B (sections 9.2, 9.3), within one client process; awaiting review |
| A RED result confirmed only by a replay was left undispatched | Superseded by owner decision D1 (section 2.1): the replay of the active event's own lost answer is dispatched while its request is `PENDING`. Implemented, section 9.3; awaiting review |
| The client accepted a scan answer that contradicted itself (`PASS` with a `PENDING` Reject Request) and dispatched it (P1, Gate B review) | Fixed: answer check, section 9.3 |
| The client ignores JSON members it does not know in a backend answer | Open, P2 |
| The once-only guard is local to one client process (section 9.3) | Open, P2: by design for the Fake MVP |
| After an unknown dispatch-start the backend may show `OUTCOME_UNCERTAIN` for a request this client never called the driver for (section 9.3) | Open, P2 |
| Reject Request responses carry the Barcode text to anyone who can reach the Fake endpoints | Accepted for the internal Fake MVP |
| No cross-table database constraints: the database does not itself enforce that a Reject Request belongs to a RED decision, or the other relations between receipt, decision, request and history; the application does | Open, P2: not changed |
| `scan_history` has no search index or query | Deferred to the History query increment |
