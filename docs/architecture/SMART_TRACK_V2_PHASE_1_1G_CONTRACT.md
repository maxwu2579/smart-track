# Smart Track V2 — Phase 1.1G Implementation Contract: Dynamic Traceability (M1: Camera fields, M2: fixed fields, M3: History)

> 2026-10-15 (Asia/Shanghai) · Implementation contract linked from the [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) (revision 1.6, section 22). Builds on the [Phase 1.1F contract](SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md) and the 1.1D/1.1E contracts, which stay in force unchanged.<br>
> The MVP Requirements stay authoritative for business rules. Where the two disagree, the MVP Requirements win.<br>
> Design basis: the Phase 1.1G-M0 design, revision 3 (independent verdict PASS WITH NOTES).<br>
> Labels: **CONFIRMED** (owner decision), **PROPOSED** (engineering choice, open to review), **PENDING** (undecided; not assumed).<br>
> Fake devices and synthetic data only. Nothing here connects to a camera or a PLC, and nothing here is approved for production.

## 1. Scope

Phase 1.1G adds dynamic traceability in four milestones: **M1** Camera fields parsing and persistence (ACCEPTED WITH NOTES, commit `0e3a387`), **M2** operator fixed-value fields and their per-scan snapshots (section 10, ACCEPTED WITH NOTES, commit `68df96e`), **M3** Batch-specific History and Excel export (section 11; M3-0 and M3-1 ACCEPTED WITH NOTES, commit `9565293`; M3-2 ACCEPTED WITH NOTES, commit `6f5d71e`; M3-3A backend Excel export and M3-3B Windows Excel export ACCEPTED WITH NOTES, commit `7a3a781`; M3-4 final acceptance ACCEPTED WITH NOTES), **M4** complete Fake end-to-end and regression acceptance (ACCEPTED WITH NOTES; section 11.8). Fake mode only; not production-ready.

M1 delivers: a synthetic Camera `Key=Value` line format parsed in the Windows client; mapping of `OCR`, `Score`, `Count` to the existing core scan; accepted extra fields and parser issues transmitted, fingerprinted, stored with History ON and catalogued per Batch; and the live incomplete-traceability feedback on the Fake Console.

Unchanged (CONFIRMED, 1.1F contract): global exact Barcode uniqueness; Product Minimum Score / Expected Count; PASS, RED, NO_READ, FAULT, UNCONFIRMED; backend-authoritative evaluation; one authorised Reject dispatch attempt per RED event; Event ID replay; manual Lock / Start / Stop; U3 automatic association; Profile-save Start protection; StateDirectory single instance; no historical redispatch after restart.

## 2. Owner decisions (CONFIRMED)

| # | Decision |
|---|---|
| D2 | A problem confined to an extra field never turns a valid core scan into a FAULT; core evaluation and any required RED/Reject are preserved; an incomplete-traceability warning is shown |
| D3 | Extra names compare under a locale-independent ASCII case-insensitive identity. A repeated name is ambiguous: no occurrence is used; every occurrence is an issue |
| D4 | Name rule `^[A-Za-z][A-Za-z0-9_.-]{0,63}$`; no trimming or normalisation; identity folds A–Z to a–z only. Core mapping unchanged |
| D6 | History OFF: no optional scan-level Camera fields, issues or fixed-value snapshots are kept; every mandatory receipt, fingerprint, Barcode key, decision and Reject audit record is kept |
| D13 | Raw Camera lines are never stored or logged |
| D14 | 4096 bytes per frame (with or without terminator), 32 accepted extra fields, 32 issues, 256 characters per extra value, 64 catalogue entries per Batch per source |

## 3. Synthetic Camera line (client, `ClientCore/Scanning/CameraLine.cs`)

```
frame      = segment *( ";" segment ) [ ";" ] terminator
segment    = name "=" value          (split at the FIRST "=")
terminator = LF | CR LF
```

- Split on bytes `;` then the first `=`, before UTF-8 decoding (both bytes never occur inside a multi-byte sequence). **Position** = 1-based segment index counting core and extra segments; one trailing empty segment is not counted. A 4096-byte frame has at most 4097 segments.
- Nothing is trimmed. CR is removed only as part of the terminator.
- Text typed on the Fake Console is converted to bytes without a whole-line check: valid characters as UTF-8, and an unpaired UTF-16 surrogate as its three-byte generalised UTF-8 form, which strict UTF-8 decoding refuses. Invalid text is therefore never replaced: it makes a core field an input FAULT and an extra field an issue (`VALUE_INVALID_ENCODING`, or `NAME_INVALID` in a name), and the 4096-byte limit counts those same bytes (3 per unpaired surrogate).
- Core names are exactly `OCR`, `Score`, `Count`. `OCR` → Barcode (as today: an empty OCR is a `NO_READ`; whitespace-only is refused by the backend, P-09). `Score` → invariant decimal, optional sign, at most 8 integer digits and 4 decimals. `Count` → digits only, 0 to 2 147 483 647.

| Situation | Result |
|---|---|
| Frame longer than 4096 bytes before its terminator, with or without one; no terminator at connection close (`CameraLineReader`) | input FAULT, nothing submitted |
| A core name missing or repeated; a core value not valid UTF-8; Score or Count unreadable | input FAULT, nothing submitted |
| Any problem confined to an extra segment | an issue; the scan is submitted with its core values |

Issue codes, at most one per segment, first match wins: `SEGMENT_EMPTY`, `SEGMENT_WITHOUT_SEPARATOR`, `NAME_INVALID` (name not kept), `NAME_RESERVED` (a core name in another case), `DUPLICATE_NAME` (D3), `VALUE_INVALID_ENCODING`, `VALUE_INVALID_CHARACTER` (Unicode `Cc` or unpaired surrogate), `VALUE_TOO_LONG` (> 256 code points), `TOO_MANY_FIELDS` (33rd valid field on), and `ISSUES_TRUNCATED` as the 32nd entry when more would be reported (its position is the first unreported one). An issue never carries a value; it carries a name only when the name passed the rule.

Supported: one result per LF/CRLF line, any field order, extra fields, an empty OCR. Not supported: several results per line, quoted or escaped values, `;` inside a value, multi-line values, binary or XML/JSON payloads. Before sending, `CameraFieldRules.Enforce` re-checks every accepted field and turns any breach into its issue, so the backend never refuses a scan for traceability data (which would lose a RED).

The Console's "Camera line" box and **Emit Camera line** button use the same running-context check as Emit Scan (`ProductionConsole.EmitFrame`); a core FAULT is counted and shown and nothing is sent. The three typed boxes and Emit Scan are unchanged.

## 4. Transport and replay

Request (`POST /api/v1/internal/fake/scan-events`), two optional members; everything else unchanged:

```json
"camera_fields": [ { "position": 4, "name": "SAP", "value": "00114503" },
                   { "position": 6, "name": "Model", "value": "100 Plus" } ],
"camera_field_issues": [ { "position": 5, "name": "Batch", "code": "DUPLICATE_NAME" },
                         { "position": 7, "name": "batch", "code": "DUPLICATE_NAME" },
                         { "position": 8, "name": null, "code": "SEGMENT_WITHOUT_SEPARATOR" } ]
```

The backend (`backend/app/domain/camera_fields.py`) refuses with 422, without echoing any value, a list longer than 32, a position outside 1–4097, positions not strictly ascending or overlapping between the lists, an invalid or core name, a name repeated ignoring case, a value breaking the value rule, an unknown code, a name where a code forbids one (or none where it needs one), `NAME_RESERVED` whose name is not another spelling of `OCR`, `Score` or `Count` (an exact core name included), a core-name spelling under any other code, `ISSUES_TRUNCATED` anywhere but as the 32nd and last issue, an accepted name also reported as `DUPLICATE_NAME`, and `TOO_MANY_FIELDS` with fewer than 32 accepted.

Response additions: `traceability_recorded` (equals `history_recorded`), `camera_fields` and `camera_field_issues` (exactly as stored; null with History OFF or when none were sent), `uncatalogued_field_names` (accepted names that are not Batch columns because the catalogue is full; derived from stored data, so a replay agrees). `traceability_recorded` is a required response member: an answer without it is not understood (unknown outcome, sent again with the same bytes a bounded number of times, then UNCONFIRMED). The client's consistency gate requires it to equal `history_recorded` in both directions and refuses a null element in any echoed list, an echo that differs from what was sent, or an echo while not recorded: protocol fault, nothing dispatched. The gate runs before any dispatch. This is a response requirement only: the request and the version-2 fingerprint of a scan without Camera fields are unchanged.

**Fingerprint.** An event without both lists (absent, null or `[]`) keeps **version 2 byte for byte**; the client then sends exactly the Phase 1.1F body. Otherwise **version 3** = version-2 content plus `camera_fields` as `[[position, name, value], …]` and `camera_field_issues` as `[[position, name|null, code], …]`, in position order, canonical JSON (`sort_keys`, ASCII escapes, compact), SHA-256. Any change of a value, a name's spelling, a position or an issue under the same event ID is a 409 conflict, in both History modes (the receipt always keeps the fingerprint). Reconciliation after an unknown commit outcome compares with the event's own version.

## 5. Storage (migration `0006`)

- `scan_history.camera_fields`, `scan_history.camera_field_issues`: nullable JSONB arrays (CHECK `jsonb_typeof(...) = 'array'`), written with the History row only (D6), values as JSON strings. Python `None` is SQL NULL (`JSONB(none_as_null=True)`); the CHECKs refuse a JSON `null`. Existing rows stay NULL. No column per Camera key.
- `batch_field_catalog(batch_id, source, name_key, display_name, ordinal, first_source_event_id, first_seen_at)`: primary key `(batch_id, source, name_key)`; `source`, `name_key`, `display_name` are `COLLATE "C"`; CHECK `name_key = lower(display_name COLLATE "C")`; CHECK the name rule under `"C"`; `ordinal` an identity column, unique. Append-only.
- **Locale independence.** `lower()` follows its input's collation, and a Turkish collation turns `I` into `ı`. Under `"C"` only A–Z are folded, and an explicit `COLLATE "C"` overrides both the column and the database default. Python folds with an explicit A–Z table and C# with an explicit A–Z mapping; neither uses a culture or Unicode case mapping. Verified on the test database (default locale `Chinese (Simplified)_China.936`, ICU Turkish collations installed).
- **Discovery** (last write of the scan transaction, History ON, scan with a Batch): if every name is known, nothing is locked; otherwise the Batch row is locked `FOR NO KEY UPDATE` (compatible with the receipt's `FOR KEY SHARE`), names are re-read, the Batch's entries counted, and missing names inserted in key order with `ON CONFLICT DO NOTHING` up to 64. The display spelling is the first committed one; columns are ordered by `ordinal`. A name beyond the limit stays stored with its scan and is reported in `uncatalogued_field_names` and on the live row.
- `GET /api/v1/batches/{batch_id}/fields` → `{items: [{source, name_key, display_name, ordinal, first_seen_at}], column_set_version}`; 404 for an unknown Batch. Same gating as the other Batch routes (not in production, loopback only).
- Logging: the scan log line carries only `camera_field_count` and `camera_field_issue_count` (D13).

## 6. Live feedback (Fake Console)

The results list has a new last column "Camera fields / traceability": accepted fields as `SAP=00114503; Model=100 Plus`, then `INCOMPLETE TRACEABILITY: n Camera field issue(s): position p CODE (Name); …` when there are issues, the History OFF warning ("History is OFF: the extra Camera field values and the issue details of this scan are shown here only and are NOT durably recorded. …", wording PROPOSED) when the backend did not record them, and the full-catalogue notice. Existing columns are unchanged.

## 7. Real Camera assumptions still PENDING (Phase 2 validation)

Byte encoding (UTF-8 assumed), CR handling, the wire form of an empty OCR (`OCR=` assumed), Score format and range, whether a value can contain `;`, connection ownership and lifetime: P-01 to P-05. M1 implements and tests the synthetic format only; no real SICK transport exists.

## 8. Differences from the M0 design, revision 3 (for review)

- Position bound 1–4097 instead of 1–2048: a 4096-byte frame can hold 4097 segments; the smaller bound could have refused a valid scan and lost a RED.
- Core names are fixed constants, not a client setting (D4 keeps the mapping unchanged; no configuration was needed).
- `CameraFieldRules.Enforce` treats duplicates exactly like the parser (D3: no occurrence kept).
- JSONB columns use `none_as_null` (found by the CHECK during testing: without it a Python `None` would have been stored as JSON `null`).

## 9. Tests

Backend: `tests/test_camera_fields.py` (shared vectors, request contract, 422 without echo, fingerprint v2/v3, L-07 static check), `tests/test_camera_fields_integration.py` (persistence, History OFF, RED with malformed extras, replay and conflicts, reconciliation, case identity, scope and order, route, L-01 to L-05, deterministic concurrency C-04, C-05, C-07), migration tests for `0006`. Client: `CameraLineParserTests` (shared vectors, format, faults, issues, limits, 4096-byte framing, Turkish culture), `CameraTraceabilityTests` (Console, transport, History OFF warning, consistency gate, lost answer, once-only dispatch), `CameraTraceabilityIntegrationTests` (real backend and PostgreSQL). Shared vectors: `tests/shared/camera_field_vectors.json`. L-08 belongs to M2; L-09 (a second database with a Turkish default) was not run.

**Owner update (2026-10-30, migration 0010):** Fixed-field names accept the NFC Chinese ranges described below. Camera-field names and the M1 ASCII rule remain unchanged. Downgrade refuses names that cannot be represented under the previous ASCII rule.

## 10. M2: Operator fixed-value fields (ACCEPTED WITH NOTES, commit `68df96e`)

### 10.1 Owner decisions (CONFIRMED)

| # | Decision |
|---|---|
| D7 | The same logical name (ASCII-folded identity) at several scopes resolves **Batch > Product > Factory**; exactly one effective FIXED value per name. Camera fields are not affected |
| D8 | Camera fields and fixed fields are separate namespaces: neither overwrites the other; both are kept with History ON; source identity is kept in storage (`camera_fields` / `fixed_fields`, catalogue `source`), APIs and the window (`CAMERA:` / `FIXED:`) |
| D9 | The Windows Console refuses fixed-field edits while its production session runs. A rule of that window, not a backend lock: other authorised clients may change the configuration at any time; every scan records what applied to it |
| D10 | A recorded snapshot (names and values) is never rewritten. Edit, rename, disable apply to later scans only |
| D16 | With History ON, every recorded scan — PASS, RED and NO_READ — stores its snapshot. FAULT and UNCONFIRMED create none (a FAULT is never sent; an UNCONFIRMED scan is whatever the backend did or did not record). With History OFF no snapshot is stored; every mandatory record is kept |

### 10.2 Configuration (migration `0007`)

- `custom_fields`: id, factory, scope (`FACTORY`/`PRODUCT`/`BATCH`), product or batch (composite foreign keys to the same Factory), `target_id` (= the Factory, Product or Batch; CHECK), `name`, `name_key`, `value`, `enabled`, `version_number`. Fixed-field name rule updated by Owner decision 2026-10-30 and migration 0010: NFC; 1-32 Unicode code points; initial ASCII letter or CJK unified ideograph (U+3400-U+4DBF or U+4E00-U+9FFF); remaining characters may also be ASCII digits, underscore, hyphen or period. The key folds ASCII A-Z only (`COLLATE "C"`, CHECK `name_key = lower(name COLLATE "C")`); reserved names `timestamp captured factory product batch barcode ocr score count result reasons` refused (CHECK on the key); value 1–256 characters, no control characters (CHECK under `"C"`). Partial unique index `(scope, target_id, name_key) WHERE enabled`: one enabled field per name per target, enforced by PostgreSQL.
- `custom_field_versions`: every state, append-only (version 1 = creation). A snapshot names the field and version it took its value from.
- Never deleted: a field is disabled (a new version). A disabled field frees its name; enabling it again while another enabled field holds the name is a 409.
- A change names `expected_version`; the row is locked for the change; a different current version is `409 stale_version` and writes nothing, so a repeated change can never apply twice. A change equal to the current state is `200` and writes nothing.

### 10.3 Resolution and snapshot (scan transaction)

`app.application.custom_fields.resolve_in_session` is the only rule. With History ON, the scan transaction reads, in **one SELECT**, the enabled fields of the scan's Factory, of its Product and (if any) of its Batch, keeps the most specific per name key (D7) and stores them in `scan_history.fixed_fields` (`[{"name","value","scope","custom_field_id","version"}]`, name-key order), then adds new names to the Batch catalogue under source `FIXED` (separate from `CAMERA`, same 64-entry limit, same Batch lock and key order). One statement reads one committed state, so a scan never sees a mixture of an edit in progress: it sees all of the state before the edit's commit, or all of it after. A scan does not wait for an open configuration change. Nothing is resolved by the client; the snapshot is server-derived and not part of the fingerprint (v2/v3 unchanged); a replay returns the stored snapshot and never resolves again. A failed scan transaction leaves no snapshot and no catalogue entry. Fixed fields never reach `evaluate()` or the Reject logic.

### 10.4 API (configuration routes: not in production, loopback only)

`GET/POST /api/v1/factories/{factory_id}/custom-fields` (create: `{scope, target_id, name, value}` → 201; 404 unknown target; 409 `target_factory_mismatch`, 409 `duplicate_field_name`; 422 invalid, never echoing the value), `POST /api/v1/custom-fields/{id}/versions` (`{expected_version, name, value, enabled}` → 201 new version, 200 no change, 409 `stale_version`/`duplicate_field_name`, 404), `GET /api/v1/custom-fields/{id}/versions`, `GET /api/v1/products/{id}/effective-fields?batch_id=` (the same resolution a scan uses). Scan response: `fixed_fields` (stored snapshot or null) and `uncatalogued_fixed_field_names`. The client gate refuses a null element in either, and any fixed field echoed while `traceability_recorded` is false.

### 10.5 Windows

A **Fixed Fields** tab: the fields of the selected Factory, its Products and its Batches (scope, target, name, value, state, version); add (scope, target, name, value); change value or name; disable / enable; reload; the effective fields for the Console's Product and Batch (from the backend). Read-only while this window runs production (D9), with the reason shown. A create or change is sent once; after an unknown outcome the list is cleared and read again, so nothing is shown as saved when that is not known (`FixedFieldEditor`). An unknown fixed-field save does not block Start: fixed fields take no part in PASS/RED or in a Reject, and every scan records what applied. The live results column shows `CAMERA: … | FIXED: …`.

### 10.6 Tests

Backend: `tests/test_custom_fields.py` (validation, reserved names, 422 without echo), `tests/test_custom_fields_integration.py` (precedence incl. the owner's example, multi-Product Batch, isolation, no-Batch scan, preview; Camera/Fixed separation and catalogues; edit/rename/disable immutability with versions; History ON PASS/RED/NO_READ and OFF; decisions unchanged; replay after a change; NO_READ replay; scan during an open two-field change; concurrent scans; concurrent edits (one stale); concurrent create of SAP/sap; rollback; scope/target and cross-Factory refusals; conflicts; L-08 Turkish collation; schema CHECKs; persistence across connections; HTTP round trip), migration tests for `0007`. Client: `FixedFieldsTests` (RUNNING restriction, Stop, unknown create, snapshot gate, row labels), `FixedFieldsIntegrationTests` (real backend: three scopes and Camera/Fixed separation, immutability after a rename, stale edit from another window, lost create answer, History OFF and NO_READ, persistence).

### 10.7 Acceptance notes

M2 was accepted with notes by the owner and committed locally (`68df96e983564600c2a4af8d682cf4a5b44c6b4e`). Verified: backend pytest 1363 passed, xUnit 559/559, real WinForms M2 19/20 checks at 300 %, 1.1F UI 105/105, M1 UI 14/14, 100 % layout 6/6. Deferred, not passed:

1. P2: after changing Scope and choosing a target, Add Fixed Field could stay disabled until another refresh. Corrected in M3-0 (section 11.2).
2. 150 % DPI: NOT VERIFIED.

## 11. M3: History and Excel export (M3-0 to M3-4 and M4 accepted with notes)

### 11.1 Owner decisions (CONFIRMED)

| # | Decision |
|---|---|
| D1 | The Production Console keeps its labelled `CAMERA: … \| FIXED: …` text column while a Batch runs. No per-field columns appear or change in the live production grid; per-field columns belong to History and Excel |
| D11 | The Batch filter of History is optional. With a Batch: its CAMERA and FIXED columns, pinned for the whole page sequence. Without a Batch: the core columns and one source-labelled aggregate Fields column (CAMERA and FIXED kept apart), including recorded scans without a Batch; never a union of the columns of every Batch |
| D12 | Excel export: hard limit 100 000 rows; above it an `export_too_large` answer and no file, never a partial one. History and export show the Product from the scan's own record. A Score Threshold is shown only from a genuine scan-time value, never from the Product's current configuration |
| P-22 | UTC throughout. Presentation `yyyy-MM-dd HH:mm:ss.fff` with the time zone in the header, e.g. `Recorded (UTC)`. Ordering and cursors keep the full stored precision |
| P-23 | User text never executes as an Excel formula: text cells only, quote-prefix for formula-like text, exact text kept (leading zeros, decimal scale). An M3-3 requirement |
| P-24 | Excel writer: `openpyxl` in write-only mode, added only when the export milestone needs it; memory and time measured before M3-3 acceptance. No custom ZIP/XML writer |
| R-1.1 | History offers an optional Product filter. It never leaks other records or shows a Product other than the scan's own |

M3-0: documentation and the M2 P2 correction. M3-1: backend History query (section 11.3). M3-0 and M3-1 are accepted with notes (commit `9565293`). M3-2 (Windows History tab, section 11.5) is accepted with notes (commit `6f5d71e`). M3-3A (backend Excel export, section 11.6) and M3-3B (Windows Excel export, section 11.7) are accepted with notes (commit `7a3a781`). M3-4 (final acceptance) and M4 (Fake end-to-end acceptance) are accepted with notes (section 11.8).

### 11.2 M3-0: Add Fixed Field refresh (M2 P2)

Cause: on a Scope change the target box kept the previous Scope's target id, which the new list does not hold, so it showed no target; and choosing a target did not refresh the Add action. Correction (`FixedFieldAddRules`, `FixedFieldsView`): after a Scope or list change the previous target is kept only if the new list offers it, otherwise the only offered target is selected, otherwise none (never the previous Scope's target); choosing a target, or typing a name or value, recomputes the Add state without re-rendering the tab and without any request; Add is enabled only for an editable window (not running, Factory selected, not busy), a known Scope, a target the current list offers, and a non-blank name and value. The backend still decides validity. The draft/version handling of the Reload/Save fix is unchanged.

A second Fixed Fields defect, found during the M3-0 real-window runs and present in the committed M2 view: selecting a list row could raise an unhandled `ArgumentOutOfRangeException` ("index ('-1') must be a non-negative value", from `ListView.ListViewItemCollection.get_Item` in `FixedFieldsView.FieldPicked`) and show the client's "unexpected error" dialog. Cause: the list's `SelectedIndexChanged` handler rebuilt every row (`Render`) while the ListView was still inside the selection change that raised the event; the ListView then reported a selected item at index -1. Correction: the picked row is applied after the ListView has finished (posted, once per burst of selection events), and the selection is read by index with a bounds check. Reproduced with the committed M2 view and with M3-0 before the correction; not reproduced in three consecutive real-window runs after it (each with ten rapid row selections).

### 11.3 M3-1: History query (ACCEPTED WITH NOTES, commit `9565293`)

`GET /api/v1/history/scans` (`app.api.history`, `app.application.history`). Not mounted in production; loopback connections only, checked first (the configuration-route restrictions). Read only: each page is one `REPEATABLE READ`, `READ ONLY` transaction.

**Filters** (all optional, combined with AND): `batch_id`, `product_id` (R-1.1), `recorded_from` (inclusive) and `recorded_to` (exclusive), both with an explicit time zone; `barcode` (exact, case-sensitive, byte for byte, never normalised; 1–256 characters, no NUL); `result` (`PASS`, `RED`, `NO_READ`: the stored `ScanResult` values); `reason` (`DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT`: the stored `RedReason` flags; a scan matches when it has that reason); `limit` (1–500, default 100); `cursor`. An unknown or repeated parameter, an invalid value, a time without a zone, an empty or reversed range, or a malformed cursor is a 422 that never quotes the value. Unknown Batch or Product: 404.

**What is listed.** Exactly the scans with a `scan_history` row: History OFF scans never appear (their receipt, Barcode key, decision and Reject Request stay); FAULT and UNCONFIRMED are never fabricated. PASS, RED and recorded NO_READ appear as recorded (NO_READ: empty Barcode, no reasons, no Reject Request).

**Each row** comes only from the scan's own records, written once and never changed: `recorded_at` (`event_receipts.created_at`, UTC, full microseconds), `captured_at` (UTC), Factory (via the Product), Product (`event_receipts.product_id`) with its code and name, Batch (`event_receipts.batch_id`, may be null), Barcode, `camera_score` as text with its stored scale (`85.50` stays `85.50`), `camera_count`, `result`, `reasons` (fixed order), `reject_request_state` (null when there is none), the immutable `camera_fields`, `camera_field_issues` and `fixed_fields` snapshots (empty when none was recorded), `column_values`, `other_fields`. Presentation (`yyyy-MM-dd HH:mm:ss.fff`, "(UTC)" in headers, P-22) is the History view's and the export's.

**Score Threshold provenance (D12).** `score_threshold`, `expected_camera_count` and `profile_version_number` come from the `barcode_profile_versions` row named by `event_receipts.profile_version_id`. That field is written in the scan's claim transaction (the Product's newest version at that moment) and the decision is evaluated with exactly that row (`scan_events._profile_of`, then `evaluate(min_camera_score=..., expected_camera_count=...)`), so it is the scan-time value. Profile versions are never updated or deleted by any code path, and the receipt's foreign key is `RESTRICT`; there is no database trigger forbidding an UPDATE by hand (an audit item). A row whose profile version belongs to another Product is refused, never shown. Nothing is read from a Product's current configuration. Product and Batch codes are shown as stored; no route renames them.

**Order and cursor.** Newest first: `(event_receipts.created_at DESC, source_event_id DESC)`, a total order. Keyset paging: the opaque cursor (`h1`, base64) holds the last row's recorded time in integer microseconds and its event ID, a digest of the filters and the order (never the values), and the pin (below). It must be canonical (re-encoding gives the same text), must be used with the same filters, and must name a recorded scan with exactly that recorded time; otherwise 422. It is not signed: it is a position, not a credential.

**Pinned columns (D11).** With a Batch filter (`view: "BATCH"`): `columns` are the Batch's catalogue entries with `ordinal` up to `column_set_version` (the Batch's highest ordinal when the first page was read), CAMERA by ordinal then FIXED by ordinal; the cursor carries the pin and the column count, and every later page returns exactly those columns (a count that no longer matches is a 409 `history_columns_changed`: read the first page again). `column_values` is aligned with `columns`: `{present: true, value}` (an empty recorded value is present) or `{present: false, value: null}` (this scan recorded no such value; never guessed). A value is matched to a column by its source and its ASCII-folded name key; CAMERA and FIXED never share a column. Values whose names are not pinned (catalogued later, or beyond the 64-entry limit) are in `other_fields` with their source. Without a Batch filter (`view: "ALL"`): no per-field columns and no union of Batch catalogues; every value of every scan, including scans without a Batch, is in `other_fields`, CAMERA first (position order) then FIXED (name-key order), each labelled. Camera field issues are returned as recorded (`position`, `name`, `code`, never a value).

**Guarantees across pages.** Following the cursors never returns a scan twice and never changes the order or the columns. A scan recorded after the first page is newer than every cursor and is seen by reading the first page again. Pages are separate transactions: a scan whose transaction started before a page was read and committed after it carries an earlier recorded time; if that time is older than the cursor it appears on a later page (tested), if it is newer it is seen only from a new first page. Within a page the column set and the rows come from one snapshot. A stored row of an unexpected shape is an error, never a guess. Missing optional values: a NULL snapshot column means nothing was recorded (for rows written before 0006/0007 this cannot be told apart from "none applied"; History shows both as absent).

**Migration 0008: indexes only.** Measured with `EXPLAIN (ANALYZE)` on 200 000 synthetic receipts (about 90 % with History), first without, then with each index:

| Index | Query shape | Without | With |
|---|---|---|---|
| `ix_event_receipts_created_at (created_at, source_event_id)` | no filter, time range, result | parallel seq scan, 127–352 ms | backward index scan, 2–6 ms |
| `ix_event_receipts_batch_id_created_at (batch_id, created_at, source_event_id)` | a Batch whose scans are old; Batch + Product with few matches | 110–123 ms | 2–9 ms |
| `ix_event_receipts_product_id_created_at (product_id, created_at, source_event_id)` | a rare or old Product | 55 ms | 2.6 ms |
| `ix_scan_history_barcode (barcode)` | exact Barcode | seq scan of all History, 22–61 ms (grows with History) | 0.3 ms |

No table, column, constraint or data changes; 0006 and 0007 untouched; downgrade drops the four indexes only. `CREATE INDEX` runs in the migration transaction (fine for test and Fake volumes; a large production table would need `CONCURRENTLY`, outside a transaction: an audit item for any future production rollout). Every History row now also maintains one more index entry (the Barcode index): a small write cost on the scan transaction.

### 11.4 Tests

Backend: `tests/test_history.py` (filters, digest, cursor canonical form and refusals, decimal text, row building, namespaces, pinned and missing values, stored-shape refusals, HTTP 422 without echo, loopback only, not in production), `tests/test_history_integration.py` (multi-page order, equal recorded times, microsecond cursor, UTC range bounds, concurrent scans during paging, late-committing older scan, Batch/Product isolation, mixed-Product Batch with scan-time thresholds after a profile change, case-sensitive Barcode with leading zeros, RED and NO_READ, History OFF absent with audit kept, CAMERA/FIXED columns and the aggregate view, column pin across a new discovery, pin violation 409, snapshots after edit/rename/disable, cursor misuse, read-only and rollback cleanliness, REPEATABLE READ READ ONLY, the 0008 indexes chosen on 30 000 rows, HTTP round trip), migration tests for 0008. Client: `FixedFieldAddRulesTests` (M3-0). Real window (scratchpad driver): the P2 checks, ten rapid row selections, and an unexpected-error dialog watcher that fails and stops a run.

### 11.5 M3-2: Windows History tab (ACCEPTED WITH NOTES, commit `6f5d71e`)

A fifth tab, **History** (`client/SmartTrack.Client/HistoryView.cs`), reading only `GET /api/v1/history/scans` through `FakeScanApiClient.GetHistoryAsync` (a GET: bounded retries on an unknown outcome, 4xx refused, the route template logged, never the query). It never submits a scan, dispatches, edits History, recomputes a result or changes a fixed field. No backend or migration change.

- **Filters** (optional, AND): Batch and Product (from the Console's selected Factory), Result, Reason, Recorded from/to as UTC wall time (`(UTC)` in the labels; unchecked means no bound), exact Barcode (no trim, no case change; empty means none), page size 50/100/200/500 (default 100). Checked before sending (`HistoryQuery.Problem`): empty or reversed range, empty, over-long or NUL Barcode, page size. **Factory:** the API has no Factory filter, and the tab says so: without a Batch or a Product the list holds the scans of every Factory and the Factory column shows each scan's own; no client-side Factory filtering is applied to paged results.
- **Search** starts a new list with the filters; **Refresh** reads the same filters again from the newest scan (new pinned columns); **Load more** appends the next page. No automatic refresh.
- **Columns**: `Recorded (UTC)`, `Captured (UTC)`, Factory, Product, Batch, Barcode, Camera Score, Camera Count, Score Threshold (the scan's own profile version), Expected Count, Result, Reasons, Reject Request Status, then with a Batch filter the pinned per-field columns headed `CAMERA: name` / `FIXED: name` (always the source), then `Other fields (CAMERA / FIXED)` or, without a Batch, `Fields (CAMERA / FIXED)` (`CAMERA: a=1 | FIXED: b=2`) with `Incomplete traceability: N issue(s)` when the scan recorded Camera field issues. Times `yyyy-MM-dd HH:mm:ss.fff` UTC; Score and Threshold shown as the backend's text; a missing value is `—`, an empty recorded value stays empty. Row colour repeats the written Result (the Console's colours); `DISPATCHED` reads "adapter acknowledged; not a confirmed physical rejection".
- **Sequence rules** (`HistoryBrowser`): an answer to an older search is ignored; a page is appended only if understood and consistent (same view as the Batch filter, same pinned columns and `column_set_version`, aligned values, rows of the filtered Batch/Product, no repeated scan, recorded times not increasing, RED exactly with reasons); an unknown outcome keeps the rows and the cursor (a retry cannot add a page twice); a 409/422 on a later page asks for Refresh; 404 says the Batch or Product no longer exists; an empty result says History OFF scans are never listed. At most **5 000** rows are kept in the tab (the M3-3 export limit of 100 000 is separate).
- **UI safety**: requests run asynchronously (`GuardedAsync`); rendering happens on the UI thread; columns are rebuilt only when a new list or its first page arrives, rows are appended otherwise; the tab does not react to list selection (the M3-0 lesson).

**Decimal scale (pre-existing defect found by M3-2, corrected in the M3-2 closure, Option A).** A Camera Score `85.50` or a Score Threshold `60.50` used to lose its trailing zero before it was stored: the client sent them as JSON numbers and the backend's request models (Pydantic) read a JSON number into `Decimal('85.5')`. The client now sends exactly these two fields as JSON strings holding the decimal as typed (`"camera_score":"85.50"`, `"min_camera_score":"60.50"`, `"50"`, `"0.0001"`; never an exponent; `FakeScanApiClient.DecimalTextConverter`); the backend's decimal fields already accept the string form and keep its scale, so no backend change was made. Every other number keeps its form. Evaluation compares by value as before; the fingerprint normalises decimals, so an event first recorded in the old number form replays from the new string form; values stored before the fix keep the form they were stored in (no rewrite).

**UTC date boxes.** Each bound is a separate tick box (`Recorded from (UTC)`, `to (UTC)`) plus a picker that always holds the value it shows: a WinForms picker with its own tick box holds no date natively while unticked and shows the computer's local "now" instead of the value set (seen at 300 % and confirmed on hidden controls). The pickers start at the current UTC day (`HistoryQuery.DefaultUtcPickerRange`), are enabled only while ticked, and a bound is sent only when ticked, read as UTC exactly as typed (`HistoryQuery.UtcBound`, `FromUtcWallTime`).

**Column widths.** Designed at 96 dpi (`HistoryColumnLayout`) and scaled by the list's own DeviceDpi when a new list rebuilds the columns. The window's font scaling is not used for that: after the view has scaled, AutoScaleDimensions equals CurrentAutoScaleDimensions, so their ratio is 1 (the cause of the truncated columns seen at 300 %). The first columns, scaled by the framework with the window, are kept until the first search, so no column is scaled twice. Many per-field columns scroll horizontally.

**Sequence checks (Luna P2).** Newest first is checked by recorded time and then event ID, in the backend's UUID byte order, across page boundaries too; an explicit null for a required list or value is a malformed answer: nothing is added, earlier rows and the cursor stay.

Tests: `tests/SmartTrack.ClientCore.Tests/HistoryTests.cs` (33: the prototype's scenarios plus request, outcome, retry, Fake-mode-off and log-safety tests), `DecimalScaleTests.cs` (the two fields as strings with their scale, integers and other scales, unrelated numbers unchanged, the UTC date boxes), `HistoryIntegrationTests.cs` (10, real backend and guarded PostgreSQL: Batch view with pinned columns, aggregate view, paging and Refresh, exact Barcode, History OFF absent, scan-time thresholds after a limits change, refusals, the decimal scale round trip, other scales with unchanged evaluation, and old-form/new-form replay). No real-window test was run in this round.

### 11.6 M3-3A: backend Excel export (ACCEPTED WITH NOTES, commit `7a3a781`)

`GET /api/v1/history/scans/export.xlsx` (`app.api.history`, `app.application.history_export`). Same restrictions as the History query (not mounted in production; loopback only, checked first). Read only.

- **Filters**: exactly the History filters (`batch_id`, `product_id`, `recorded_from`, `recorded_to`, `barcode`, `result`, `reason`) with the same validation; no `limit` or `cursor` (an unknown or repeated parameter is a 422 that never quotes the value). Unknown Batch or Product: 404.
- **Rows**: the History query itself (`history._query`, `history._scan`, `history._columns`): the same rows in the same order (recorded time, then event ID, newest first), only scans with a History row (History OFF scans never appear), every value from the scan's own records (Product code and name, the Score Threshold, Expected Count and profile version number of the receipt's profile version, the immutable CAMERA/FIXED snapshots). Nothing is recomputed and no current configuration is substituted. Products, Batches and Factories have no update route, so their codes and names are as at scan time.
- **One snapshot, bounded (D12)**: one `REPEATABLE READ`, `READ ONLY` transaction for the count, the pinned columns and the rows. The matching rows are counted first; above **100 000** the answer is 422 `export_too_large` (message with the count and the limit) before any row is written: never a partial file. The workbook is complete before the first byte is sent, so every refusal is an ordinary JSON error.
- **Sheet `History`**: `Recorded (UTC)`, `Captured (UTC)`, Factory, Product, Product Name, Batch, Barcode, Camera Score, Camera Count, Score Threshold, Expected Count, Profile Version, Result, Reasons, Reject Request Status (`DISPATCHED (adapter acknowledged; not a confirmed physical rejection)`), then with a Batch filter the pinned `CAMERA: name` / `FIXED: name` columns (D11, pinned when the export is read; `—` when the scan recorded no value) and `Other fields (CAMERA / FIXED)`, otherwise `Fields (CAMERA / FIXED)` with the incomplete-traceability marker, then Event ID. **Sheet `Export`**: generation time (UTC), row count, row limit, the pinned column set and the filters.
- **Cells (P-22, P-23)**: every text is a text cell (`inlineStr`), never a formula and never converted by Excel to a number or a date: Barcode keeps leading zeros and case, Camera Score and Score Threshold keep their stored scale (`85.50`, `60.50`); text starting with `=`, `+`, `-`, `@`, TAB, CR or LF also carries the quote prefix. Characters XML cannot carry, and CR (an XML reader would make it LF), are written with the OOXML `_xHHHH_` escape, and a literal `_xHHHH_` in the data is escaped itself, so Excel shows the exact recorded text. A value longer than an Excel cell (32 767 characters) is an error, never truncated. Camera Count, Expected Count and Profile Version are whole numbers. Times are UTC text `yyyy-MM-dd HH:mm:ss.fff` (milliseconds, not rounded up).
- **Writer (P-24)**: `openpyxl==3.1.5` (MIT, with `et_xmlfile`) in write-only mode; rows are streamed from PostgreSQL (`yield_per` 1 000) into the sheet, and the file is spooled (memory up to 8 MiB, then a temporary file). Response: `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`, `Content-Disposition: attachment; filename="smarttrack-history-<UTC>.xlsx"`, `Content-Length`, `Cache-Control: no-store`, `X-SmartTrack-Export-Rows`.

**Measured** (local PostgreSQL 18.6, 100 000 synthetic recorded scans of one Batch, each with two Camera fields and one fixed field, three pinned columns): export **68–70 s**, file **7.3 MiB**; Python peak allocation 6.5 MiB at 10 000 rows and 6.4 MiB at 30 000 rows (does not grow with the row count); reading the file back with openpyxl 38–44 s; at 100 001 rows the 422 refusal takes 0.26–0.36 s. Profile: about 70 % of the time is openpyxl's XML serialisation (pure-Python `et_xmlfile`, because `lxml` is not installed), about 20 % building the cells.

Tests: `tests/test_history_export.py` (61, no database: formula-like payloads as quote-prefixed text cells and never formulas, number/date/boolean-looking text kept exact, control characters, CR and literal escapes round trip as Excel reads them, over-long values refused, UTC millisecond text, row values and types, decimal scales, NO_READ without guesses, pinned and aggregate fields, Reject wording, HTTP 422 without echo and without a connection, 503 for a valid query without a database, loopback only, not in production, GET only) and `tests/test_history_export_integration.py` (15, guarded PostgreSQL: the export equals the paged History read for four filter shapes, scan-time Product/threshold/scale after a later profile version, exact Barcode, History OFF absent, pinned CAMERA/FIXED columns with snapshots kept after an edit, the aggregate view, recorded formula-like values neutralised, 404s, headers only when nothing matches, the limit refused before any row is written, REPEATABLE READ READ ONLY and no writes, the HTTP attachment, HTTP 422 `export_too_large`, UTC range bounds, and the 100 000-row volume test above).

**Open (P2, recorded, not blocking M3-3A):** (1) 100 000 rows take about 70 s: the Windows client (M3-3B) needs a long timeout, a busy indicator and no automatic retry for this request; `lxml` (openpyxl's optional accelerator) is the first speed option and needs an Owner decision on the extra native dependency. (2) The export is built in the request thread; an asynchronous job is unnecessary at this limit and is not planned. (3) A future Product/Batch rename route would need scan-time names to be snapshotted, as for fixed fields. (4) When an export fails part-way (a stored row of an unexpected shape, an over-long value: errors that should not occur), openpyxl's temporary sheet file stays until the backend process exits (openpyxl removes it at exit); a refusal over the limit happens before any row is written.

### 11.7 M3-3B: Windows Excel export (ACCEPTED WITH NOTES, commit `7a3a781`)

The History tab's **Export Excel...** button downloads `GET /api/v1/history/scans/export.xlsx` (section 11.6) through `HistoryExportClient` (`client/SmartTrack.ClientCore/Api`). The workbook is the backend's, byte for byte: the client checks that it arrived whole and writes it; it reimplements none of the export rules (historical values, dynamic columns, UTC text, decimal scale, cell safety). No backend change.

- **Filters**: those of the **last Search** (`HistoryBrowser.Query`), not the filter boxes as edited since, and never the page size or a cursor (`HistoryQuery.ExportPath`): every matching recorded scan, not the rows shown or the 5 000 kept. A label names every exported filter, says the page size does not apply, gives the 100 000-row limit, and warns that without a Batch or Product the export holds every Factory. Before a Search the button is disabled and the label says to search first. Filters are checked before sending (`HistoryQuery.FilterProblem`, the History checks without the page size).
- **Destination**: a `SaveFileDialog` (`.xlsx`, overwrite prompt, default name `smarttrack-history-<UTC>.xlsx`).
- **Download**: asynchronous on its own `HttpClient` with the bounded setting `SmartTrack:HistoryExportTimeoutSeconds` (default **300**, allowed 30–1 800; the measured 100 000-row export takes about 70 s) covering the request and the body; the other requests keep `HttpTimeoutSeconds`. Sent **once**: an unknown outcome is never retried automatically. While it runs the button reads "Exporting..." and is disabled, **Cancel export** stops it, and the rest of the tab (Search, Load more) stays usable; the client also refuses a second export while one runs. Closing the window cancels it.
- **No partial file**: the body is written to a temporary `~smarttrack-export-<id>.partial` in the destination folder; only a complete workbook (status 200, the spreadsheet media type, a body exactly `Content-Length` long, the ZIP signature) replaces the chosen file, in one move. On a refusal, a timeout, a lost connection, a cancellation or a local write failure (for example the file is open in Excel) the temporary file is removed and the chosen file, if it existed, is left exactly as it was.
- **Messages**: 422 `export_too_large` (with the backend's count and limit, "narrow the filters"), 422 invalid filters (field and rule, never the value), 404 Batch or Product no longer exists, 403, 503 database not available, other 5xx, unreachable backend, timeout (with the bound, "not retried automatically"), cancelled, file not written. Saved: the row count from `X-SmartTrack-Export-Rows`, the size and the file path (on screen only).
- **Logs**: route template, status, error code, rows, bytes, elapsed time and correlation ID; never the query (it may hold a Barcode), the exception message or the destination path. The HTTP library's own request logs stay at Warning (`appsettings.json`).

Tests: `HistoryExportTests.cs` (in-memory handlers and a private temporary folder: exact export path, independence from the page size, escaping, the History page path unchanged, one GET with a correlation ID, byte-for-byte save, overwrite of a chosen file, six refusal kinds leaving an existing file unchanged and sent once, unreachable and timeout never retried, cancellation mid-download, connection lost mid-download, short body, wrong media type or non-ZIP body, destination locked, unusable destination, invalid filters and Fake mode off sent nothing, a second concurrent export refused, the call not blocking its caller, logs without query, Barcode or path, the tab's filter text, the timeout bounds), `ServiceRegistrationTests` (own timeout, default at least 180 s), and two real-backend tests in `HistoryIntegrationTests.cs` (an export after reading one page of a three-scan Batch holds all three with `00114503`, `85.50`, `60.50` and the `CAMERA: SAP` column and no formula; exact Barcode; an unknown Batch refused with 404 and the chosen file kept). No real-window test was run in this round.

**Open (P2):** the real-window path (SaveFileDialog, busy state, Cancel) is verified only by build and review until the next controlled UI run; the backend builds the whole workbook before answering, so Cancel during that phase stops the client but not the backend's work (it finishes and is discarded).

**M3-3 acceptance notes (commit `7a3a781`):** backend regression 1582/1582 and .NET regression 707/707 passed. A real Windows export wrote a valid 56-row workbook (Barcode, decimal scale, CAMERA/FIXED columns, UTC times correct). The automated UI acceptance remained INCOMPLETE: the Save dialog placed the workbook on the Desktop instead of the isolated test folder (cause not confirmed). UI overwrite and cancellation remain NOT VERIFIED. Open P2: a 100 000-row export takes about 70 s; client cancellation does not stop the backend's workbook generation; backend temporary-file cleanup after exceptional failures is deferred.

### 11.8 M3-4 and M4: final Fake acceptance (ACCEPTED WITH NOTES)

The Owner accepted M3-4 (final acceptance) and M4 (Fake end-to-end acceptance) with notes on 2026-10-16. This is an acceptance of the internal Fake MVP only: FakeCamera, FakePLC, synthetic data. **Nothing here is production-ready**, and no real Camera or PLC has been connected.

**M3-4 integration test** (`HistoryIntegrationTests.Fake_scan_to_history_and_excel_flow_keeps_decisions_audit_and_dispatch_aligned`): one ClientCore Console session against the real backend and PostgreSQL. FakeCamera lines produce PASS, LOW_SCORE, COUNT_TOO_SHORT, a DUPLICATE+LOW_SCORE+COUNT_TOO_SHORT RED and a NO_READ, with exactly one FakePLC call per RED and none for NO_READ. With History OFF a RED keeps its decision, Reject Request (DISPATCHED) and global Barcode key but writes no History row; with History ON again the same Barcode is a new DUPLICATE RED. Replaying a completed RED is read-only (no FakePLC call, no new row). Exact table counts are checked after each step. The History browser pages through the Batch one row at a time (6 rows, the History-OFF scan absent) with the scan-time threshold and the CAMERA/FIXED columns, and the Excel export of that query holds the same 6 scans, the RED reasons, `CAMERA: SAP` and `FIXED: Line`, and no formula or partial file.

**Test evidence** (kept apart; each result belongs to the revision named):

| Evidence | Result | Revision / date |
|---|---|---|
| Backend regression (pytest) | 1582/1582 passed | M3-3, commit `7a3a781` |
| .NET regression (xUnit) | 707/707 passed | M3-3, commit `7a3a781` (before the M3-4 test existed) |
| .NET regression including the M3-4 test | 708/708 passed | M3-4, 2026-10-16; reported by the Owner (the result file is not retained in this repository) |
| M3-4 integration test on its own | 1/1 passed | M3-4, 2026-10-16, guarded integration-test database |
| M3-4 targeted cross-process Fake E2E regression | 9/9 passed | M3-4, 2026-10-16; reported by the independent reviewer (Codex Luna); the result file is not retained in this repository |
| M3-3 Excel real-window UI Automation | INCOMPLETE | 2026-10-16 03:05 and 03:16 UTC; the first attempt stopped at the Save dialog (the driver could not locate the file-name box), the second saved a valid 56-row workbook to the wrong folder and failed its file check. Not the same run as the M3-4 9/9 regression above |
| Real-window E2E, M3-4 History | 11/11 passed, 0 failed, then the client crashed (`0xC0000005`) | 2026-10-16 03:33 UTC, 300 % scaling |

**M4 Owner manual session** with the internal Fake DEMO candidate (`SmartTrackV2-FakeDemo-7a3a781-candidate.1`, 2026-10-16, 13:51-13:54 local): Setup created the dedicated Demo database and applied 0001-0008; Start verified the Demo database identity and schema, the Fake-only backend became healthy and ready, and the client started. The logs show a Factory, Product and profile version created, a Batch association, 7 scans recorded, 4 RED scans each dispatched once by FakePLC and 5 History searches. The client closed normally with **exit code 0**, the backend stopped gracefully, every backend log entry was INFO, and **no new Windows Application error, WER report or crash event** was recorded.

**Second Owner manual session** with the release package `SmartTrackV2-FakeDemo-0.1.0-f9d9872` (2026-10-16, 14:20-14:22 local): package and Demo database identity verified, backend healthy and ready, a History search and an Excel export (14 rows saved), client closed normally (exit code 0), backend stopped gracefully, every backend log entry INFO, no Windows Application error, WER report or crash event.

**Owner manual acceptance** (2026-10-16):

| Scenario | Result | Evidence |
|---|---|---|
| Setup and Start | PASS (Owner-confirmed) | Both sessions' Start logs: identity and schema verified, backend healthy and ready |
| History: Search, Load More, Refresh, page switching | PASS (Owner-confirmed) | History requests in the first session's backend log |
| Fixed Field editing | PASS (Owner-confirmed) | Not visible in the Demo logs: neither Demo backend session recorded a Fixed Field create or change request |
| Excel export | PASS (Owner-confirmed) | Second session: export saved, 14 rows |
| Normal client closure | PASS (Owner-confirmed) | Both sessions: exit code 0, backend stopped gracefully |
| Duplicate Start protection | PASS (Owner-confirmed) | A refused Start writes no log by design |
| 15-minute continuous session | NOT VERIFIED | Sessions lasted about 3.5 and 2 minutes |
| Reset confirmation cases | NOT VERIFIED | No Reset was run (no reset backup exists) |
| Direct client EXE refusal | NOT VERIFIED | No evidence |
| FakePLC Failure / Timeout | NOT VERIFIED | Every recorded dispatch was a success |

**The complete 24-step manual checklist (`packaging/fakedemo/template/OWNER_VERIFICATION_ZH.md`) has NOT passed**; the scenarios above marked NOT VERIFIED, Stop-DEMO from a second window and the remaining checklist steps were not confirmed.

**Freeze:** the internal Fake DEMO 0.1.0 is **FROZEN FOR INTERNAL USE, ACCEPTED WITH NOTES, NOT PRODUCTION READY**, as the annotated tag `fakedemo-v0.1.0` on the commit that adds this paragraph; the release package built from that commit records the same commit in its `RELEASE_MANIFEST.json`. This is an internal baseline, not a certification that the `0xC0000005` crash is fixed. Release note: `packaging/fakedemo/template/RELEASE_NOTES.md` (also inside the package).

**Open, non-blocking for the internal Fake DEMO (recorded, not fixed):**

1. **Known risk:** `SmartTrack.Client.exe` terminated once with `0xC0000005` (access violation in `coreclr.dll`; managed stack `ListView.WndProc` -> `DefWndProc`) during the M3-4 History UI Automation run at 300 % scaling (2026-10-16 03:33 UTC), after UI Automation returned `E_UNEXPECTED` to the driver. Root cause unknown. Not seen in the manual session; **not fixed**.
2. Automated real-window Excel acceptance incomplete (section 11.7 notes); UI overwrite and cancellation NOT VERIFIED.
3. 150 % DPI NOT VERIFIED (M2).
4. The P2 items of sections 11.6 and 11.7.
