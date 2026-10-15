# Smart Track V2 — Phase 1.1G Implementation Contract: Dynamic Traceability (M1: Camera fields, M2: fixed fields)

> 2026-10-15 (Asia/Shanghai) · Implementation contract linked from the [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) (revision 1.6, section 22). Builds on the [Phase 1.1F contract](SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md) and the 1.1D/1.1E contracts, which stay in force unchanged.<br>
> The MVP Requirements stay authoritative for business rules. Where the two disagree, the MVP Requirements win.<br>
> Design basis: the Phase 1.1G-M0 design, revision 3 (independent verdict PASS WITH NOTES).<br>
> Labels: **CONFIRMED** (owner decision), **PROPOSED** (engineering choice, open to review), **PENDING** (undecided; not assumed).<br>
> Fake devices and synthetic data only. Nothing here connects to a camera or a PLC, and nothing here is approved for production.

## 1. Scope

Phase 1.1G adds dynamic traceability in four milestones: **M1** Camera fields parsing and persistence (ACCEPTED WITH NOTES, commit `0e3a387`), **M2** operator fixed-value fields and their per-scan snapshots (section 10, implemented, awaiting independent review), **M3** Batch-specific History and Excel export, **M4** complete Fake end-to-end and regression acceptance. M3 and M4 are not implemented.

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

## 10. M2: Operator fixed-value fields (implemented, awaiting review)

### 10.1 Owner decisions (CONFIRMED)

| # | Decision |
|---|---|
| D7 | The same logical name (ASCII-folded identity) at several scopes resolves **Batch > Product > Factory**; exactly one effective FIXED value per name. Camera fields are not affected |
| D8 | Camera fields and fixed fields are separate namespaces: neither overwrites the other; both are kept with History ON; source identity is kept in storage (`camera_fields` / `fixed_fields`, catalogue `source`), APIs and the window (`CAMERA:` / `FIXED:`) |
| D9 | The Windows Console refuses fixed-field edits while its production session runs. A rule of that window, not a backend lock: other authorised clients may change the configuration at any time; every scan records what applied to it |
| D10 | A recorded snapshot (names and values) is never rewritten. Edit, rename, disable apply to later scans only |
| D16 | With History ON, every recorded scan — PASS, RED and NO_READ — stores its snapshot. FAULT and UNCONFIRMED create none (a FAULT is never sent; an UNCONFIRMED scan is whatever the backend did or did not record). With History OFF no snapshot is stored; every mandatory record is kept |

### 10.2 Configuration (migration `0007`)

- `custom_fields`: id, factory, scope (`FACTORY`/`PRODUCT`/`BATCH`), product or batch (composite foreign keys to the same Factory), `target_id` (= the Factory, Product or Batch; CHECK), `name`, `name_key`, `value`, `enabled`, `version_number`. Name rule and identity exactly as M1 (`COLLATE "C"`, CHECK `name_key = lower(name COLLATE "C")`, syntax CHECK under `"C"`); reserved names `timestamp captured factory product batch barcode ocr score count result reasons` refused (CHECK on the key); value 1–256 characters, no control characters (CHECK under `"C"`). Partial unique index `(scope, target_id, name_key) WHERE enabled`: one enabled field per name per target, enforced by PostgreSQL.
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
