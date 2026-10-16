# Smart Track V2 — MVP Requirements and Revised Roadmap

> Version 1.8 · 2026-10-15 (Asia/Shanghai) · first issued as 1.0 on 2026-10-09 · Architecture amendment to `SMART_TRACK_V2_ARCHITECTURE.md` (v1.0) and `SMART_TRACK_V2_ARCHITECTURE_ADDENDUM.md` (v1.0).<br>
> Status: **requirements document.** Version 1.0 was independently reviewed with the result PASS WITH NOTES and committed; each later revision was reviewed with the increment it belongs to. Implemented so far, with Fake devices and synthetic data only: the PostgreSQL infrastructure (increment 1.1A), Factories, Products and versioned Barcode Profiles (1.1B), Batches and their Product associations (1.1C), the global Barcode store and event receipts (1.1D), and the first Fake scanning slice with scan decisions, Reject requests, FakePLC dispatch and the History setting (1.1E, commit `ca602fe1f3856aaebf484de42c050907350c0063`). Increment 1.1F (operator screens for Product Profiles, Batches and the Production Console, Fake mode only) is ACCEPTED WITH NOTES and committed (`89a64049eec3707531badb4037248666d267209a`). Increment 1.1G-M1 (synthetic Camera Key=Value lines, extra Camera fields and the Batch field catalogue, Fake mode only) is ACCEPTED WITH NOTES and committed (`0e3a387bed55079292772e488067cb9ba684b442`). Increment 1.1G-M2 (operator fixed-value fields and their per-scan snapshots, Fake mode only) is ACCEPTED WITH NOTES and committed (`68df96e983564600c2a4af8d682cf4a5b44c6b4e`); 150 % DPI remains NOT VERIFIED. Increment 1.1G-M3-0 and M3-1 (documentation, the M2 Add-button correction and the backend History query) are ACCEPTED WITH NOTES and committed (`9565293f5896e2faf78a448370d98960d7eec5ab`). Increment 1.1G-M3-2 (the Windows History tab) is ACCEPTED WITH NOTES and committed (`6f5d71e381714e74dbe3e73744566f2c8f442325`). M3-3A (the backend Excel export of History) and M3-3B (the Windows Excel export) are ACCEPTED WITH NOTES and committed (`7a3a7813fdf2a2570b58b0a866c322cb588e4da3`). The 1.1G closure (M3-4 final acceptance and M4 Fake end-to-end acceptance) is ACCEPTED WITH NOTES (Fake mode only; the complete manual Demo checklist has not passed); the internal Fake DEMO 0.1.0 is frozen for internal use as tag `fakedemo-v0.1.0`, not production-ready. Not implemented: any real Camera or PLC connection, PLC event record ingestion, Camera/PLC event pairing, login and roles. Nothing here is approved for production.<br>
> **Revision 1.1** records three owner decisions made after Phase 1.1A: the Score threshold, the Expected Count and the Barcode format rules are configured **per Product**; a **Batch may contain several Products**; and **Barcode uniqueness is global** within the customer's database instead of per Factory and Batch. Section 17 lists every statement of version 1.0 that this revision replaces.<br>
> **Revision 1.2** (2026-10-13) records the owner decisions for increment 1.1D (global Barcode store and minimal event receipts): the 256-character Barcode limit, exact comparison without trimming or normalization, permanent event receipts kept in both History modes, the idempotency conflict rule, no separate `BarcodeRecord` table, and the internal Fake-only test mode. Section 18 lists the changes; the implementation detail is in the [Phase 1.1D contract](SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md).<br>
> **Revision 1.3** (2026-10-13) records the owner decisions for increment 1.1E (first Fake scanning vertical slice): History defaults to ON and its changes are logged; a Reject request keeps the Barcode text in both History modes; the FakePLC dispatcher is in the client and the dispatch state in the backend; a request not dispatched promptly is never dispatched automatically later; the profile version is fixed at first processing. Section 19 lists the changes; the implementation detail is in the [Phase 1.1E contract](SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md).<br>
> **Revision 1.4** (2026-10-13) records the owner's clarification of the factory workflow and one changed rule: the PLC provides production event records to Windows and the Camera provides Barcode, Score and Count; events without Camera data are kept (ORANGE); the operator selects the active Product; the PLC Reject address is configurable (M420 is an example); and a RED result confirmed by the replay of its own lost answer is dispatched. Section 20 lists every statement this revision replaces. None of the real-device parts is implemented.<br>
> **Revision 1.8** (2026-10-15) records the owner decisions for increment 1.1G-M3 (History and Excel export): a stable live Console, an optional Batch filter with pinned columns, a 100 000-row export limit and scan-time Product and threshold only, UTC timestamps, formula-safe text cells, the `openpyxl` writer and an optional Product filter. Section 24 lists them.<br>
> **Revision 1.7** (2026-10-15) records the owner decisions for increment 1.1G-M2 (operator fixed-value fields): precedence Batch > Product > Factory, Camera and fixed fields as separate namespaces, editing refused only in the running window, recorded snapshots never rewritten, snapshots for NO_READ too and none while History is OFF. Section 23 lists them. No earlier rule is changed.<br>
> **Revision 1.6** (2026-10-15) records the owner decisions for increment 1.1G-M1 (extra Camera fields): a problem in an extra field never turns a valid scan into a FAULT; duplicate extra names are ambiguous; the field-name rule and its locale-independent case-insensitive identity; nothing optional is kept while History is OFF; raw Camera lines are never kept; the limits. Section 22 lists them; the implementation detail is in the [Phase 1.1G contract](SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md). No earlier rule is changed.<br>
> **Revision 1.5** (2026-10-13) records the owner decisions for increment 1.1F (Product Profiles, Batches and the operator Production Console): "Lock Batch" freezes the Batch selected in the Windows Console and is not a state of the Batch; the operator must lock the Batch manually before production can start; the Console requires a Batch; the Product is fixed during a production session; nothing is restored after a restart. Section 21 lists the changes; the implementation detail is in the [Phase 1.1F contract](SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md).<br>
> No real device was contacted and no customer production data was accessed to write this document.

## 1. Purpose, precedence and labels

This document records the onsite requirements confirmed after the first two architecture documents were written, and the owner-approved MVP-first delivery sequence.

**Precedence.** Where this document and the two earlier documents disagree, this document wins. Section 13 lists every earlier section that is overridden. Earlier content that is not listed there still applies. The earlier documents carry a short pointer at each overridden section and are otherwise left as written; their V1 review (main document, chapters 2–3) is historical context and is not changed.

**Single source.** The scan rules, the Duplicate policy, the History modes, the Excel export contract, the PLC boundary and the roadmap are stated here once. Other documents refer to this one and do not restate them.

Every statement in sections 3–11 carries one of these labels:

| Label | Meaning |
|---|---|
| **CONFIRMED** | Fact or rule confirmed onsite or by the owner. Not open for reinterpretation during implementation. |
| **DECISION** | Product or delivery decision approved by the owner. |
| **PROPOSED** | Engineering proposal made in this document. Subject to review; may change before or during implementation. |
| **PENDING** | Unresolved. Must not be assumed. Tracked in section 15 with an ID. |

A label followed by *(rev 1.1)* was added or changed by revision 1.1 on the owner's decision of that revision. Section 17 names the version 1.0 statement it replaces. Version 1.0 remains readable in Git history (commit `9624112cc6c009e089bf33081989cbcc17e4020a`); that commit is not rewritten.

## 2. System context and responsibilities

```mermaid
flowchart LR
    CAM[SICK Camera] -->|"TCP data stream: OCR/Barcode, Camera Score, Camera Count"| WIN
    PLC -->|"production / scan event records (interface PENDING P-33)"| WIN
    subgraph WIN[Smart Track V2 on the Windows PC]
        AD[Camera adapter] --> EV[Scan evaluation]
        EV --> DB[(Local PostgreSQL)]
        EV --> RR[Logical Reject request]
        RR --> PA[PLC adapter]
    end
    PA -->|"RED only: Reject signal, configurable address (example M420)"| PLC[Mitsubishi PLC]
    PLC --> MECH[Positioning, timing, Reject program, mechanics]
```

- **CONFIRMED** *(rev 1.4, replaces the version 1.0 statement that the PLC provides no scan event)* — The PLC provides production/scan event records to Windows. The Camera provides the Barcode, the Camera Score and the Camera Count to Windows at approximately the same time. Windows receives and associates the two, has the scan evaluated, stores the records and sends a Reject signal only for RED.
- **CONFIRMED** *(rev 1.4)* — If the Camera disconnects, the PLC can still send event records without those three Camera fields. These events are retained; they are never silently discarded (section 4.1, ORANGE).
- **CONFIRMED** *(rev 1.4)* — The operator selects the active Product in Windows before production starts (section 6.4).
- **CONFIRMED** *(rev 1.4, replaces "through M420")* — For RED results, Windows issues a Reject signal to the PLC at a configurable PLC address. M420 is an example of that address, not a permanently hardcoded requirement. Wherever this document says "M420", read "the configured PLC Reject address".
- **CONFIRMED** *(rev 1.4)* — Windows does not control or verify the PLC's downstream mechanical action. Internal Camera-to-PLC communication is outside this system: it is neither designed nor investigated here. *(This replaces the version 1.0 statement about an existing Camera/PLC path for NO_READ physical rejection; nothing in this document depends on such a path. Windows issues no Reject signal for `NO_READ`.)*
- **PENDING P-33, P-34** *(rev 1.4)* — The PLC's event record interface (transport, content, identity, how missing Camera data is represented) and the way a PLC event record and a Camera result are associated are not known. Neither is implemented or assumed; both need actual interface evidence and belong to the real-device integration work.
- **PROPOSED** — "The Windows application" in the onsite requirements means the Smart Track V2 system running on the Windows PC as a whole. The M0 layering is kept: device adapters (Camera, PLC) live on the C# client side; evaluation of a scan (Score, Count, Duplicate) and all persistence stay in the Python backend, reached over the local API; the backend talks to local PostgreSQL. Business rules are not duplicated in C#. This keeps the M0 foundation intact and is the reason the reject path includes one local API round trip (see **P-27**).

In the MVP (Phase 1) both devices are fakes. Real Camera and real PLC integration are Phase 2 and need separate approval and controlled testing.

## 3. Camera input

| Item | Statement | Label |
|---|---|---|
| Device | SICK Camera, sending a configured data stream | CONFIRMED |
| Stream content | OCR / Barcode, Camera Score, Camera Count | CONFIRMED |
| Onsite TCP configuration | `192.168.3.100:8500` | CONFIRMED |
| Name of the score | "Camera Score", until its underlying metric is independently confirmed. It must not be renamed to quality, confidence, grade or similar. | CONFIRMED |
| Which side owns `192.168.3.100` and which side opens the connection | Not stated. Must not be assumed. | PENDING **P-01** |
| Framing: field order, separators, terminator, encoding, one or several results per message | Not stated. | PENDING **P-02** |
| How a valid empty OCR result appears on the wire | Not stated. | PENDING **P-03** |
| Score range, integer or decimal; exact meaning of Camera Count | Not stated. | PENDING **P-04** |
| Connection lifetime, reconnect, keep-alive, whether the camera expects any reply | Not stated. | PENDING **P-05** |

Rules for the input boundary:

- **CONFIRMED** — A valid empty OCR result is a scan (NO_READ). It must not be confused with a TCP disconnection, a missing frame or a parsing failure. Those three are device or input faults: they are not scan results, do not create a scan record, do not occupy a Barcode key and do not belong to any of the four categories in section 4.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — In the intended normal workflow the camera provides the Barcode/OCR, the Camera Score and the Camera Count together, as one complete scan result. A **valid scan event** is such a complete result, received and parsed successfully. A valid result with a non-empty Barcode is evaluated under sections 4–6. A valid result with empty OCR is `NO_READ`; it is not a disconnection.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — A camera disconnection, an incomplete frame or an unparseable scan message is a **communication/input fault**, not a valid scan event. It generates no Duplicate key, no PASS and no `NO_READ`, even when part of a Barcode can be read from it.
- **CONFIRMED** *(rev 1.4)* — The rule above is about what arrives from the Camera. A production event record that the PLC sends while the Camera data is missing is a different thing: it is a valid production event, it is retained, and it is ORANGE (section 4.1). The fault does not create that event; the PLC record does. How such a record looks, and how Windows knows that its Camera data is missing rather than late, is fixed by the real PLC event contract (**P-33**, **P-34**). Until then no malformed or incomplete input is assumed to be a valid ORANGE event.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — The Product context is available during normal factory operation, and it can remain available when camera communication is disconnected. Where the Product context comes from has not been conclusively established and is **PENDING P-28** (section 6.4).
- **CONFIRMED** *(rev 1.1)* — The OCR text, the Camera Score and the Camera Count are measurements received from the camera. Configuration supplies the limits they are compared against (section 6.2). It never changes, rounds, defaults or replaces a measurement, and the measurements are stored as received.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — The Camera Count is the measurement received from the camera. It is never replaced by a locally calculated length of the Barcode string. Its exact protocol semantics still require confirmation by the camera engineer (**P-04**).
- **PROPOSED** — `192.168.3.100:8500` is a site value. It belongs in deployment configuration and is never a built-in default in source code or in the committed `appsettings` / `.env.example` files.
- **PROPOSED** — The camera source implements the existing `IScanSource` contract (main document, chapter 18). The scan envelope gains the raw OCR text, the raw Camera Score and the raw Camera Count exactly as received, before any interpretation. `FakeCamera` produces the same envelope from synthetic data and opens no socket.
- **PROPOSED** — Parsing is a pure, separately testable function from received bytes to "one scan envelope", "valid empty OCR" or "parse failure". It is written and tested against synthetic frames in Phase 1; its real frame definition is fixed only after **P-02** and **P-03** are resolved.

## 4. Scan classification

### 4.1 The four exception categories

| Category | Condition | Display | Windows M420 Reject request | Label |
|---|---|---|---|---|
| `DUPLICATE` | The non-empty Barcode already occupies a key in the global Duplicate key store of the customer's database: it was scanned before, in any Product, Batch or Factory (section 5) | RED | Yes | CONFIRMED *(rev 1.1)* |
| `LOW_SCORE` | Camera Score is strictly below the minimum Camera Score threshold of the scan's Product (section 6.2) | RED | Yes | CONFIRMED *(rev 1.1)* |
| `COUNT_TOO_SHORT` | Camera Count is below the Expected Count of the scan's Product (section 6.2) | RED | Yes | CONFIRMED *(rev 1.1)* |
| `NO_READ` | Barcode is empty. *(rev 1.4)* More generally: a valid production event whose Camera scan data is missing. Windows records the event | ORANGE | **No** | CONFIRMED |
| PASS *(not an exception; listed for completeness, rev 1.4)* | None of the above | GREEN / WHITE | **No** | CONFIRMED |

- **CONFIRMED** *(rev 1.4)* — Windows issues one Reject signal, through the authorised PLC dispatch flow, for each RED scan event. PASS and ORANGE events are recorded and cause no Reject signal.
- **CONFIRMED** *(rev 1.4)* — Input faults, protocol errors and unconfirmed database outcomes are never presented as PASS and are never silently converted into normal `NO_READ` events.
- **CONFIRMED** *(rev 1.4)* — All scan evaluation remains in the Python backend.

Boundaries (**CONFIRMED**), stated explicitly so they are tested:

- *(rev 1.1)* The Score threshold is the one configured for the scan's Product, in the profile version that applies to the scan. It is no longer fixed at 30. A Camera Score equal to the threshold is not `LOW_SCORE`; a Camera Score below it is.
- *(rev 1.1)* Both limits come from the same Product profile version. A scan is never evaluated against one Product's threshold and another Product's Expected Count.
- Camera Count below Expected Count is `COUNT_TOO_SHORT`. Camera Count equal to Expected Count is not a Count shortage. Camera Count above Expected Count is not `COUNT_TOO_SHORT` either.

### 4.2 Combination rules

- **CONFIRMED** — If more than one RED condition applies to the same scan, every applicable reason is stored, the record is displayed in red, and exactly **one** logical PLC Reject request is generated for that scan.
- **CONFIRMED** — `NO_READ`: an empty-Barcode scan record is saved when History is enabled, shown in orange, and Windows does not issue an M420 Reject request for it.
- **CONFIRMED** — `PASS`: a non-empty Barcode passes only when all applicable confirmed checks are satisfied. A missing or invalid Camera Score or Camera Count is never defaulted to PASS.
- Consequence of the two rules above (not a new rule): `NO_READ` is exclusive. An empty-Barcode scan carries no RED reason, because any RED reason would create an M420 request, which is forbidden for NO_READ. The Camera Score and Camera Count received with an empty Barcode are stored as raw values and are not evaluated into reasons.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — A message from which the Barcode/OCR, the Camera Score and the Camera Count cannot all be obtained is not "a scan with missing fields". It is a communication/input fault (section 3): never PASS, never `NO_READ`, none of the four categories, and it occupies no Duplicate key. It is shown to the operator as a fault and is never green.
- **PENDING P-06** *(narrowed by rev 1.1)* — Two exceptional points remain open. Neither can change the Duplicate rule of section 5. (a) Whether any action beyond the operator-visible fault is required when an input fault occurs, for example for a product that passed the camera without a valid scan. A Reject request for that case is a safety decision for the owner and PLC engineers; none is defined here. (b) How a complete, parseable result is treated when its Camera Score or Camera Count lies outside the values the protocol allows (**P-04**): either as an unparseable message (input fault, no key) or as a valid scan (never PASS; the section 5.1 contract applies to its Barcode). There is no third outcome.
- **CONFIRMED** (closes P-08) — A Camera Count *above* Expected Count is not `COUNT_TOO_SHORT`, creates no reason of its own and triggers no M420 request. Any additional restriction on a Barcode belongs to the Product-specific format rules (**P-11**); no new Reject category or M420 trigger is added for it here.
- **PENDING P-11** *(rev 1.1)* — A Product profile holds Barcode format and validation rules (section 6.2), but what a non-empty Barcode that does not match them becomes is undecided. A format mismatch does not create an M420 Reject request of its own and is not a fifth category. It also does not exempt the Barcode from Duplicate detection: the Barcode is non-empty, so the section 5.1 contract applies to it unchanged.

### 4.3 Worked examples

*(rev 1.1)* Rows 1–10 use a Product whose profile has a Score threshold of 30. "ok" means Count ≥ that Product's Expected Count (equal or above). "Key occupied" means the same Barcode already has an entry in the global Duplicate key store, from any Product, Batch or Factory in the same customer database. Every row that is a scan is a complete valid scan with a usable Product context.

| # | Barcode | Camera Score | Camera Count | Key occupied | Result | Stored reasons | Reject requests |
|---|---|---|---|---|---|---|---|
| 1 | A | 90 | ok | No | PASS | — | 0 |
| 2 | A | 30 | equal | No | PASS | — | 0 |
| 3 | A | 20 | ok | No | RED | `LOW_SCORE` | 1 |
| 4 | A | 90 | short | No | RED | `COUNT_TOO_SHORT` | 1 |
| 5 | A | 90 | ok | Yes | RED | `DUPLICATE` | 1 |
| 6 | A | 20 | short | Yes | RED | `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT` | 1 |
| 7 | empty | any | any | n/a | ORANGE | `NO_READ` | 0 |
| 8 | A, in an incomplete or unparseable message (for example no usable Score) | — | — | — | not a scan — communication/input fault; not PASS, not `NO_READ`, no key occupied | — | none defined (**P-06**) |
| 9 | (no frame, disconnect, parse failure) | — | — | — | not a scan — device/input fault | — | 0 |
| 10 | A | 90 | above | No | PASS | — | 0 |

Rows added by revision 1.1. Product X has threshold 30, Product Y has threshold 50; both Counts are ok.

| # | Scan | Earlier in the same customer database | Result | Stored reasons | Reject requests |
|---|---|---|---|---|---|
| 11 | Barcode B, Score 40, Product X | B never scanned | PASS | — | 0 |
| 12 | Barcode C, Score 40, Product Y | C never scanned | RED | `LOW_SCORE` | 1 |
| 13 | Barcode A, Score 90, Product X, Batch 2 | A scanned in Batch 1 | RED | `DUPLICATE` | 1 |
| 14 | Barcode A, Score 90, Product Y | A scanned as Product X | RED | `DUPLICATE` | 1 |
| 15 | Barcode A, Score 90, Factory 2 | A scanned in Factory 1 | RED | `DUPLICATE` | 1 |
| 16 | Barcode A, Score 90 | A scanned once and rejected for `LOW_SCORE` | RED | `DUPLICATE` | 1 |
| 17 | Barcode A, the same source event sent again | That event already has a result | The original result of that event; not `DUPLICATE` | as originally stored | no additional request |

## 5. Global Duplicate policy

*(rev 1.1)* This policy is **CONFIRMED** by the owner. It replaces the current-Batch policy of version 1.0 and every earlier "Duplicate scope TBC" statement.

**Within one customer's authoritative database, non-empty Barcodes are unique across all Products, all Batches and all Factories that share that database. For a complete valid scan with a usable Product context, the first occurrence of a non-empty Barcode occupies the global uniqueness key, even when `LOW_SCORE` or `COUNT_TOO_SHORT` applies, and every later independent such scan of the same Barcode is `DUPLICATE`.**

Section 5.1 is the authoritative contract; other sections refer to it. The one exception is a complete Camera result without a usable Product context: it never silently passes, and whether its Barcode occupies a key is pending under **P-29**. Communication/input faults are not scans and occupy no key.

Confirmed example (complete valid scans with a usable Product context): first scan, Barcode A, Score 20, Product threshold 30 → `LOW_SCORE`, one Reject request. A later independent scan of Barcode A with Score 90 → `DUPLICATE`, one Reject request. This holds whether the later scan is in the same Batch, another Batch, another Product or another Factory of the same customer database.

### 5.1 Rules

| Rule | Label |
|---|---|
| The Duplicate scope is one customer's authoritative database: all Products, all Batches and all Factories sharing it. The scope is no longer Factory + Batch. | CONFIRMED *(rev 1.1)* |
| A new Batch does not start a new Duplicate scope. The same Barcode in a different Batch, a different Product or a different Factory of the same database is `DUPLICATE`. | CONFIRMED *(rev 1.1)* |
| For a complete valid scan with a usable Product context, the first occurrence of a non-empty Barcode occupies the global uniqueness key, even when `LOW_SCORE` or `COUNT_TOO_SHORT` applies. A complete Camera result without a usable Product context remains governed by pending decision **P-29**. | CONFIRMED *(rev 1.1)*; exception PENDING **P-29** |
| A communication/input fault (section 3) is not a scan and occupies no key. | CONFIRMED *(rev 1.1, onsite clarification)* |
| `NO_READ` never occupies a key. | CONFIRMED |
| A retry with the same source event ID is not a new scan. It cannot create a duplicate and receives the original result of that event. | CONFIRMED |
| A source event ID reused with different meaningful content is rejected as an idempotency conflict. It claims no key and does not change the stored result. | CONFIRMED *(rev 1.2)* |
| The global Duplicate key store survives restarts, Batch changes and History OFF. | CONFIRMED *(rev 1.1)* |
| The MVP has no automatic key deletion and no Barcode reuse. | CONFIRMED *(rev 1.1)* |
| The uniqueness mechanism is enforced by the database and is atomic and concurrency-safe. | CONFIRMED *(rev 1.1)* |
| Product-specific format rules must not silently alter the global uniqueness key. | CONFIRMED *(rev 1.1)* |
| The global Duplicate key store is separate from the optional Scan History. Scan History allows repeated observations of the same Barcode. | CONFIRMED |
| Any future database migration or storage-mode change must preserve the global Barcode uniqueness records. | CONFIRMED *(rev 1.1)* |
| Raw OCR, Camera Score, Camera Count, and the Product and profile version of each evaluated scan are preserved. | CONFIRMED |
| For the MVP the global key is matched as an exact string, preserving case and leading zeros. | CONFIRMED *(rev 1.1)* |
| The Barcode is kept as received, with no trimming, case conversion or Unicode normalization. Spaces and the Unicode representation distinguish two Barcodes, as case and leading zeros do. | CONFIRMED *(rev 1.2)* |
| The maximum Barcode length is 256 Unicode characters. A longer value is rejected and occupies no key. | CONFIRMED *(rev 1.2)* |
| The 256 characters are counted as Unicode code points, not UTF-8 bytes or UTF-16 code units. | PROPOSED *(rev 1.2)* |
| No additional `BarcodeRecord` table exists beside the global key store and the minimal event receipt store (section 8.1). | CONFIRMED *(rev 1.2)* |
| Whether any normalization will be introduced in the future, and what counts as "empty" beyond the zero-length string (for example whitespace only). | PENDING **P-09** |
| Which database is authoritative when one customer has more than one installation, and how uniqueness holds between separate databases. | PENDING **P-30** |

### 5.2 Design consequences

Unless marked otherwise, the items in this subsection are **PROPOSED** engineering design for review. *(rev 1.2)* Increment 1.1D implements the key store and the event receipts as specified in the [Phase 1.1D contract](SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md); where that contract is more specific than this subsection, the contract describes what is built.

- **One key store per database, with no scope columns in the key.** The store holds one entry per key occupied under section 5.1. The key is the Barcode string alone. The entry also records, as attributes and not as part of the key: the source event that occupied it and when. *(rev 1.2)* The Product, the profile version and the Batch of that first scan are held once, on the minimal event receipt of that event (section 8.1), and the Factory follows from the Product; they are not repeated in the key entry.
- **Database-level uniqueness.** A uniqueness constraint on the key in that store, taken in the same transaction that records the scan decision and the Reject request (section 7.4). The decision "first or duplicate" is the outcome of attempting the insert, not of a query made beforehand: check-then-insert is not acceptable, and neither are in-process locks.
- **Concurrent first observations.** Two independent scans of the same new Barcode submitted at the same time yield exactly one first occurrence and one `DUPLICATE`. Neither is reported as an error and they are never both "first". If the transaction of the scan that reached the key first rolls back, the other becomes the first occurrence.
- **Retries.** A retry is recognised by its source event ID (main document, chapter 20.1): a new observation gets a new ID, a retry reuses it. Because the key entry names the event that occupied it, a retry of that event returns its original result instead of being reported as a duplicate of itself. A retry never changes the key entry. This must hold with History OFF. Source event IDs therefore have to be unique within the database, across Factories.
- **Unknown commit outcome.** The Phase 1.1A transaction contract can report that a commit was sent and no answer came back. The caller then looks up the source event ID in the database before deciding anything. The occupying event recorded in the key entry is what makes that lookup conclusive for a first occurrence.
- **Exact string means exactly that.** The rule itself is CONFIRMED for the MVP (section 5.1); what follows spells it out. No trimming, case folding, Unicode normalization, padding or removal of leading zeros. `ABC` and `abc` are different keys; `0012` and `12` are different keys. *(rev 1.2)* While exact string is the only rule, the key entry carries no rule-version field; a migration that introduces a second rule adds it. If a normalization is approved in the future (**P-09**), existing keys are converted by an explicit, reviewed migration that detects collisions; the rule is never changed implicitly.
- **Format rules stay outside the key.** A Product's format rules (section 6.2) may judge a Barcode. They do not rewrite it, and the key is taken from the Barcode as received.
- **The uniqueness constraint is on the key store only.** Scan History and any scan-event record keep every observation, including repeats, and carry no Barcode uniqueness constraint. This is the remaining meaning of the main document's rule against `UNIQUE(barcode)`: that rule was written while the scope was undecided, and it still forbids making the scan record itself unique.
- **Durable** means the store survives an application restart, a backend restart, a PC reboot, the end of a Batch and any change of the History switch.

Consequences of permanence that the owner should be aware of. They follow from the confirmed rules and are not new rules.

- A key occupied under section 5.1 by mistake, during commissioning or as a test in a customer database stays occupied. The MVP has no procedure to release it (**P-31**). Synthetic test data must therefore never be scanned into a customer database, and a customer database must start empty.
- The key store grows by one entry for every key occupied under section 5.1 and is never trimmed. Its size is a capacity-planning input, not a reason to delete keys.
- Uniqueness is guaranteed inside one database. Two installations with separate local databases do not see each other's keys (**P-30**).

**Onsite regression case `STV2-SITE-BUG-001` (CONFIRMED as a required test).** Reported onsite: two independent scans of the same Barcode in the same Batch were not detected as duplicates. The MVP must carry a permanent regression test with this identifier: two scans with different event identifiers, same Factory, same Batch, same Barcode → the second is `DUPLICATE` with exactly one Reject request. The global policy covers this case and widens it; the required variants are listed in section 14.

## 6. Factory, Product, Barcode Profile and Batch

*(rev 1.1)* Version 1.0 described one Barcode Profile per Factory and a Score threshold fixed at 30. Both are replaced by the owner decisions below.

### 6.1 Relationships

| Relationship | Statement | Label |
|---|---|---|
| Factory → Product | A Factory can have multiple Products. | CONFIRMED *(rev 1.1)* |
| Product → Barcode Profile | Each Product has its own Barcode Profile. The profile is versioned. | CONFIRMED *(rev 1.1)* |
| Batch → Product | A single Batch may contain multiple Products. No one-Batch-to-one-Product relationship is enforced. | CONFIRMED *(rev 1.1)* |
| Scan → Product and profile version | Each scan identifies the applicable Product and the profile version used to evaluate it. | CONFIRMED *(rev 1.1)* |
| Factory → Batch | A Batch belongs to a Factory. Carried over from version 1.0; not changed by this revision. | CONFIRMED |
| Product in several Batches | A Product is not tied to one Batch either: the same Product may be scanned in any number of Batches. | PROPOSED |
| Product in several Factories | A Product belongs to exactly one Factory; the same article made in two Factories is two Products, each with its own profile. | PROPOSED — see **P-32** |
| Global Duplicate key | Belongs to none of the above. It is scoped by the database only (section 5). | CONFIRMED *(rev 1.1)* |

### 6.2 Product Barcode Profile

| Item | Statement | Label |
|---|---|---|
| Minimum Camera Score threshold | Configured per Product in the profile. A Camera Score strictly below it is `LOW_SCORE`. | CONFIRMED *(rev 1.1)* |
| The value 30 | No longer a fixed, universal threshold. It may remain the proposed initial default. It is not hardcoded in the evaluation. | CONFIRMED *(rev 1.1)* |
| Expected Camera Count | Configured per Product in the profile. A Camera Count below it is `COUNT_TOO_SHORT`. | CONFIRMED *(rev 1.1)* |
| Barcode format and validation rules | Configured per Product in the profile. | CONFIRMED *(rev 1.1)* |
| Content of the format rules (length, pattern, character set) and what a mismatch produces | Not stated. No additional category or M420 trigger is defined for a mismatch. | PENDING **P-11** |
| Measurements | The profile never modifies the OCR text, the Camera Score or the Camera Count (section 3). | CONFIRMED *(rev 1.1)* |
| Global uniqueness key | The profile never alters it (section 5). | CONFIRMED *(rev 1.1)* |
| Missing required limits (fail closed) | A missing Score threshold or Expected Count must never be silently replaced by a built-in default, including 30, and must never produce PASS. A profile without both limits is invalid configuration. | CONFIRMED *(rev 1.1)* |
| How 30 is used as a default | Every profile version stores its threshold explicitly. 30 is only the value offered when a profile is first created; it is never applied at evaluation time. | PROPOSED |
| Permitted range and numeric type of the threshold and of the Expected Count | Depend on the Camera Score range and the meaning of Camera Count. | PENDING **P-04** |

### 6.3 Profile versions

- **CONFIRMED** *(rev 1.1)* — The profile is versioned, and the version used is stored with each evaluated scan.
- **PROPOSED** — A profile version is immutable once it has been used. A change to the threshold, the Expected Count or the format rules creates a new version of that Product's profile; the earlier version is kept.
- **PROPOSED** — A scan is evaluated against exactly one profile version, the one in force for its Product when the scan is evaluated. A new version never re-evaluates earlier scans, never changes their stored reasons, and never touches the global Duplicate key store.
- **PROPOSED** — Every profile change is recorded in the operational records (section 8.1): Product, old version, new version, time, and the actor once authentication exists.
- **PENDING P-32** — Who creates Products and profiles, how a Product is identified, and when a new profile version takes effect relative to scans already in progress.

### 6.4 Product context of a scan

- **CONFIRMED** *(rev 1.1)* — Each scan must identify its Product and profile version.
- **CONFIRMED** *(rev 1.1, onsite clarification)* — The Product context is available during normal factory operation. It can remain available when camera communication is disconnected: a disconnection is a communication fault (section 3), not in itself a loss of Product context.
- **CONFIRMED** *(rev 1.4, narrows P-28)* — The operator selects the active Product in Windows before production starts. That selection is the source of the Product context.
- **PENDING P-28** *(rev 1.4, narrowed; rev 1.5)* — For the Fake MVP operator Console the way a Product is changed is decided and is not open: Stop Production, select another Product, Start Production (next item). Still not stated, for production with real devices: who is allowed to select, what happens to events that arrive while no Product is selected (see **P-29**), and how a change of Product relates in time to the events the PLC and the Camera deliver. No automatic identification from the Barcode and no mapping from SAP or any other system is assumed.
- **CONFIRMED** *(rev 1.5, for the Fake MVP operator Console)* — The Product is fixed during an active production session. To change it the operator stops production, selects another Product and starts again. Every scan event keeps the Product and Batch it was submitted with; the context of an existing event is never changed afterwards. After a restart of the client no Product is restored and production is not started. Still open under **P-28**: who may select, and what happens to events that arrive while no Product is selected.
- **CONFIRMED** *(rev 1.1)* — Fail closed. If a complete camera result arrives without a usable Product context (no Product context, no usable profile version for the Product, or a required limit missing), it must never silently produce PASS, no built-in default takes the place of a missing limit, and it is never assigned to an arbitrary, default or previously used Product. This condition is distinct from a camera disconnection and from a malformed camera message: here the camera result itself is complete and valid.
- The global uniqueness of section 5 is confirmed for normal, valid scanning with a usable Product context. It is **not** confirmed for this exceptional condition, and this document does not decide it.
- **PENDING P-29** — For a complete camera result without a usable Product context, all of the following are undecided: whether a non-empty Barcode occupies the global Duplicate key, the final status of the result, any Reject behaviour, and how the condition is recovered from. No Reject request or M420 action is defined for it here.
- **PROPOSED** — In Phase 1 the fake scan source is given the Product context explicitly as part of its synthetic test setup. This is test scaffolding so that the evaluation can be built and tested; it is not an answer to **P-28**.

### 6.5 Batch

| Item | Statement | Label |
|---|---|---|
| Batch | A production grouping within a Factory, with a durable lifecycle. It is used to group, filter and export scans. | CONFIRMED |
| Batch and Duplicate scope | A Batch is no longer the unit of Duplicate scope. Opening, closing or changing a Batch has no effect on the global Duplicate key store. | CONFIRMED *(rev 1.1)* |
| Products in a Batch | Several Products may be scanned in one Batch. | CONFIRMED *(rev 1.1)* |
| Whether a Batch declares in advance which Products it may contain | Not stated. | PENDING **P-12** |
| Who creates or names a Batch, how it is opened and closed, whether a closed Batch can be reopened, whether one Factory can have more than one open Batch | Not stated. *(rev 1.5)* "Lock Batch" in the operator Console is not part of this: it freezes the Console's Batch selection and gives a Batch no state (section 21) | PENDING **P-12** |
| What happens to a scan that arrives when no Batch is open | Not stated. It must not be silently attached to the previous Batch or silently passed. *(rev 1.5)* The Fake MVP operator Console requires a selected Batch before production can start; this is a Console workflow rule, and the backend rule stays undecided. | PENDING **P-13** |
| How "Factory" relates to the `customers` / `lines` / `machines` scope of the main document, and what "one customer's database" corresponds to in that model | Not stated. Phase 1 uses Factory, Product and Batch as the scope keys; the mapping to the Customer model is settled before Phase 2 authentication work. | PENDING **P-14** |

## 7. PLC Reject request boundary

### 7.1 Responsibilities

| Windows (Smart Track V2) | PLC engineers |
|---|---|
| Evaluating valid scan data | Product positioning and timing |
| Creating a single logical Reject request for RED conditions | Internal Reject program |
| Sending the request through an approved PLC adapter | Mechanical operation |
| Recording request and dispatch states | |

All four Windows responsibilities and all three PLC-engineer responsibilities are **CONFIRMED**. *(rev 1.4)* Also confirmed: the PLC provides the production/scan event records (section 2); Windows receives them, associates them with the Camera result, stores them and sends the Reject signal only for RED; Windows does not control or verify the PLC's downstream mechanical action.

### 7.2 Known configuration and limits

| Item | Statement | Label |
|---|---|---|
| PLC access | Mitsubishi MX Component, Logical Station 1 | CONFIRMED |
| Reject trigger | A PLC address that is configurable. M420 is an example, not a permanently hardcoded requirement *(rev 1.4)* | CONFIRMED |
| Where the Reject address is configured, who may change it and how a change is validated | Not stated. | PENDING **P-15** |
| What Windows writes to the Reject address (ON only, pulse, value), who resets it, pulse width, handshake or busy bit | Not stated. **Must not be invented.** | PENDING **P-15** |
| How the PLC associates a request with a physical product, and the time budget from scan to M420 | Owned by PLC engineers; the budget Windows must meet is not stated. | PENDING **P-07** |
| MX Component version, bitness and its compatibility with the .NET 10 client process | Not verified. | PENDING **P-16** |
| Any feedback from PLC to Windows that a product was actually rejected | None known. | PENDING **P-17** |

### 7.3 Rules

- **CONFIRMED** — One logical Reject request per RED scan, however many RED reasons apply.
- **CONFIRMED** — No Reject request for `NO_READ` and none for PASS.
- **CONFIRMED** — A successful driver call does not prove mechanical rejection. No state, label, log line or export column may say or imply that the product was rejected.
- **CONFIRMED** — An uncertain PLC request is never resent automatically. A stale Reject request is never sent automatically.
- **CONFIRMED** *(rev 1.4, replaces "No PLC-to-Windows Scan Event input")* — The PLC provides production/scan event records to Windows (section 2). The interface is **PENDING P-33** and is not implemented.
- **CONFIRMED** — A Reject request must be durably committed to the local database before FakePLC or the real PLC adapter may be invoked (section 7.4).
- **PROPOSED** — A Reject request is identified by the scan event that caused it, so a transmission retry of that event can never create a second request.
- **CONFIRMED** *(rev 1.3, internal Fake MVP)* — The FakePLC dispatcher is in the C# ClientCore; the backend owns the scan decision, the persistent Reject request and its dispatch state. A Reject request that was not dispatched promptly is never dispatched automatically later (after a crash, a restart or exhausted retries); it stays visible as an operational warning. No stale timeout or PLC timing budget is invented for this (**P-07** stays pending), so the `EXPIRED` state below is not implemented in increment 1.1E. A committed Reject request is not proof that a PLC call or a physical rejection succeeded.
- **CONFIRMED** *(rev 1.4, replaces the earlier reading that a replayed RED result is never dispatched)* — Dispatch of a RED result:
  - A newly confirmed RED scan follows the normal Reject dispatch flow.
  - If the first backend answer was lost and a retry of the **same, currently active** scan event returns RED as a replay, Windows still dispatches, provided its Reject request is `PENDING` and no dispatch attempt has been made. The backend's dispatch-start authorisation and the client's once-only guard are used as for any dispatch; the same active event produces at most one driver call.
  - Nothing is dispatched again for a request that is `DISPATCHING`, `DISPATCHED`, `DISPATCH_FAILED` or `UNCERTAIN`.
  - An unknown database commit result triggers no PLC call until the result is confirmed.
  - Historical `PENDING` requests are never dispatched automatically after Windows restarts. Refreshing warnings and viewing History never trigger a dispatch.
  - A new physical scan of the same Barcode has a new event ID, is evaluated as `DUPLICATE` and follows the normal RED dispatch flow.
- **PROPOSED** — Reject request states. Names are provisional; the meanings are the point:

| State | Meaning |
|---|---|
| `PENDING` | Created and committed with the RED result; not yet handed to the PLC adapter. |
| `DISPATCHED` | The adapter call returned success. Means "request delivered to the driver", nothing more. |
| `DISPATCH_FAILED` | The adapter reported a failure and it is known that nothing was written. |
| `UNCERTAIN` | The outcome of the adapter call is unknown (timeout, exception mid-call, crash before the outcome was recorded). Not resent automatically. |
| `EXPIRED` | The request became stale before it could be dispatched. Not sent. |

- **PROPOSED** — "Stale" means older than the time budget of **P-07**. Until that budget is given by PLC engineers, the FakePLC flow uses a clearly marked test value and no real PLC work starts.
- **PROPOSED** — `DISPATCH_FAILED`, `UNCERTAIN` and `EXPIRED` are operator-visible alarms. What the operator or the line must do in those cases is a site safety procedure and is **PENDING P-18**; the software does not claim to stop the line.
- **PROPOSED** — `FakePLC` implements the same adapter contract as the future MX Component adapter, records what it was asked to do, and can be scripted to succeed, fail, time out and delay, so every state above is testable without equipment.

### 7.4 Database commit barrier

**CONFIRMED — A Reject request must be durably committed to the local database before FakePLC or the real PLC adapter may be invoked.**

Required order:

1. Receive one valid scan event.
2. Evaluate the scan against the profile version of its Product and against the global Duplicate key store (sections 4–6).
3. Persist the necessary scan decision, the Duplicate state and the unique Reject request atomically, in one database transaction.
4. Commit that transaction successfully.
5. Only after the commit, allow the approved Reject Dispatcher to invoke FakePLC or the PLC adapter.
6. Record the execution result separately from the original business decision.

If the transaction fails (**CONFIRMED**):

- FakePLC is not invoked.
- The real PLC adapter is not invoked.
- Nothing reports the Reject as successfully dispatched.
- An explicit failure state is preserved. The scan is not shown as PASS, as saved or as rejected.

Consequences:

- The Reject Dispatcher is the only component allowed to call the PLC adapter, and its only input is a committed Reject request. Evaluation code never calls the adapter, and no request is dispatched from inside the open transaction.
- Step 6 changes only the dispatch state and its timestamps (section 7.3). It never changes the stored reasons or the business decision. If the result cannot be recorded, the request is `UNCERTAIN` and is not resent automatically.
- The rules of section 7.3 are unchanged: one logical Reject request per scan, shared by all its RED reasons; zero Windows M420 requests for `NO_READ`; an unknown execution outcome is never blindly retried; driver success is never reported as confirmed mechanical rejection.
- **PROPOSED** — With the layering of section 2, the backend returns a Reject request to the client only in the response to a committed transaction, and the client-side dispatcher acts only on such a response. A failed transaction returns an explicit error and is raised as an operator-visible fault and a technical-log entry; it is also written to the operational records when the database accepts writes again. The exact form of that failure state is a Phase 1 design review item.

## 8. Local storage and History modes

### 8.1 Storage

- **DECISION** — The first MVP stores data in **local PostgreSQL**. Cloud storage, cloud APIs and local-to-cloud synchronisation are **not** part of the internal MVP (they are optional Phase 2 items, section 11).
- **CONFIRMED** *(rev 1.1)* — Phase 1 remains local PostgreSQL only. Optional customer-configured cloud storage or cloud SQL belongs to a later phase. No cloud connection, remote database selection or synchronisation is built in Phase 1, including increment 1.1B.
- **CONFIRMED** *(rev 1.1)* — Any future database migration or storage-mode change must preserve the global Barcode uniqueness records.
- **DECISION** — Real-time Duplicate detection must never depend on a cloud service, in any phase.
- **PROPOSED** — Storage is described as logical stores. Tables, columns and migrations are decided in the Phase 1 schema review, not here.

| Logical store | Content | Written when |
|---|---|---|
| Factory, Product, Product Barcode Profile versions | Section 6 | Always |
| Batch | Batch identity and lifecycle state | Always |
| **Global Duplicate key store** *(rev 1.1)* | One entry per key occupied under the section 5.1 contract, for the whole database: the key, the event that occupied it and when. Never deleted in the MVP | **Always — History ON and OFF** |
| **Minimal event receipt store** *(rev 1.2)* | One entry per recorded source event: its ID, a fingerprint of its content, the Product, profile version and Batch it referred to, and whether it was a first occurrence, a duplicate or carried no Barcode. No Barcode text, Score or Count; not searchable history. Never expires and is never deleted automatically in the MVP | **Always — History ON and OFF** |
| **Scan decision records** *(rev 1.3)* | One per recorded scan event: result and reasons, and whether History recorded it. With the event receipt this is what a replay returns. No Barcode text, Score or Count; not searchable history | **Always — History ON and OFF** |
| **Reject request records** | One per RED scan: causing event, Batch, Product and profile version, reasons, state, state timestamps. *(rev 1.3)* Also the original Barcode text, in both History modes. Not searchable by Barcode | **Always — History ON and OFF** |
| Operational safety and audit records | History switch changes, Batch lifecycle changes, profile changes, device and dispatch faults | **Always — History ON and OFF** |
| **Scan History** | Full, user-queryable record of every scan: PASS and all four categories, raw OCR, Camera Score, Camera Count, Product, profile version and the limits it applied, reasons, link to the Reject request. Repeated observations of the same Barcode are all kept | **History ON only** |

The global Duplicate key store is logically separate from Scan History. Duplicate detection never reads Scan History, so it behaves identically in both modes. The key store holds each occupied key once; Scan History holds every observation.

### 8.2 The History switch

A configurable History switch is a **DECISION** for the MVP. *(rev 1.3)* **CONFIRMED** — History is ON when no setting has ever been recorded, and every change of the setting is kept in an append-only log.

| | History ON | History OFF |
|---|---|---|
| Full scan history written | Yes: PASS, `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT`, `NO_READ` | **No new entries** |
| Queries, filters, Excel export | Available | Available for what was recorded while ON; scans made while OFF never appear |
| Global Duplicate detection | Active | **Active, unchanged** |
| Global Duplicate key store written | Yes | Yes |
| Minimal event receipt written *(rev 1.2)* | Yes | Yes |
| Reject request created, dispatched and its state recorded | Yes | Yes |
| Scan decision recorded *(rev 1.3)* | Yes | Yes |
| Operational safety and audit records | Yes | Yes |
| Empty-Barcode (`NO_READ`) scan record | Saved | Not saved (no History entry; it occupies no key and creates no Reject request). *(rev 1.2)* Its minimal event receipt remains, as for every recorded event; it holds no scan content |

Rules (all **CONFIRMED** unless marked):

- Changing the switch never erases existing history automatically.
- Changing the switch never clears, closes or resets the current Batch, and never changes the global Duplicate key store. Duplicate detection continues across the change in both directions.
- History OFF does not disable Duplicate detection, Reject requests or their state records.
- **PROPOSED** — Scans made while History was OFF are not back-filled when it is switched ON again. The export for that period is simply empty of them.
- **PROPOSED** — Every change of the switch is itself recorded (old value, new value, time, and the actor once authentication exists in Phase 2; before that, the installation).
- **PROPOSED** — The live UI still shows each scan result as it happens in both modes; History OFF affects what is stored and later queryable, not the operator's immediate feedback.

### 8.3 What the user must be told

The product must state this plainly wherever the switch is offered (**CONFIRMED** requirement; wording **PROPOSED**):

> **History OFF does not mean "nothing is stored".** History OFF stops new complete Scan History records from being written. While History is OFF the system still stores: each Barcode that occupied a global duplicate-detection key (with the time, Factory, Product and Batch of its first scan); a minimal Event Receipt for every processed scan event (its identifier and a fingerprint, without the Barcode text); the Scan Decision of every processed scan event (its result and reasons); every Reject request of a RED scan, **with the original Barcode text of that scan**, its reasons and its dispatch state; and operational records such as this switch change. Duplicate-detection keys are kept permanently and are not removed when a Batch ends. History that was recorded earlier is not deleted by switching History OFF. What is not stored is the full scan record, so scans made while History is OFF cannot be searched, filtered or exported to Excel later, and PASS and NO_READ scans from that period leave no queryable record.

*(rev 1.3, Gate B)* The Fake client shows the current setting and, next to it, a short form of this notice (`HistoryNotice` in ClientCore): "History OFF does not mean "nothing is stored". New complete Scan History records are not written. Still stored: Global Barcode keys, Event Receipts, Scan Decisions and Reject Requests. A Reject Request of a RED scan keeps the original Barcode text and its reasons. History recorded earlier is not deleted." The wording stays **PROPOSED**. The Fake client only displays the setting; it offers no switch.

### 8.4 Audit and retention boundaries

| Data | Boundary | Label |
|---|---|---|
| Existing Scan History | Never deleted by the switch, by a Batch change or by any automatic job in the MVP. | CONFIRMED / DECISION |
| Global Duplicate key store | Never deleted automatically and never reused in the MVP. It survives restarts, Batch changes and History OFF, and must be preserved by any later migration or storage-mode change. | CONFIRMED *(rev 1.1)* |
| Minimal event receipt store | No automatic expiry and no automatic deletion in the MVP. Kept with History ON and OFF. | CONFIRMED *(rev 1.2)* |
| Releasing or correcting a key by a controlled manual procedure | None exists in the MVP. Whether one will ever exist is not stated. | PENDING **P-31** |
| Reject request and operational records | Retention period not stated. Proposed: retained like audit records, not user-deletable. | PENDING **P-19** |
| Actor attribution | The internal MVP has no authentication, so records cannot name a person. They are attributed to the installation. Named attribution arrives with Phase 2 and is mandatory before customer production. | DECISION |
| Technical logs | Unchanged from M0: diagnostic, rotatable, never a data source, never containing raw Barcode values. | CONFIRMED (M0) |

The main document's statement "SQL history is permanent" now reads: **history that was recorded is kept**; whether a scan is recorded in full depends on the History switch at the time of the scan.

## 9. History query and UI status

- **DECISION** — Phase 1 includes a History query over Scan History with filters by date range, Batch, Barcode and status / exception reason.
- **PROPOSED** *(rev 1.1)* — Because a Batch can contain several Products, the History view shows the Product of each scan and offers Product as an additional filter. Awaiting owner confirmation; the four filters above stay as decided.
- **CONFIRMED** — Colour rules, used identically in the live scan view, the History view and the Excel export:

| Result | Styling |
|---|---|
| RED: `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT` (the Windows M420 Reject cases) | Red |
| `NO_READ` | Orange |
| PASS | Green or white *(rev 1.4; "normal styling" in earlier revisions)* |

- **CONFIRMED** — Colour is never the only distinction. A textual status and the textual reasons are always shown next to it.
- **PROPOSED** — The paging, stable ordering and time-range rules of the main document (chapter 23) apply to the History view.
- **PENDING P-20** — Exact colour values and the wording of the on-screen labels.

## 10. Excel export

- **DECISION** — The MVP provides `Export to Excel (.xlsx)`. It replaces CSV as the MVP export format; a CSV export is not part of the MVP (**PENDING P-21**: whether any downstream consumer still needs CSV).
- **DECISION** — Filters: date range, Batch, Barcode, status / exception reason. The export uses exactly the same filter definition as the History query, so what is exported is what was listed.

Recommended columns (**DECISION** as the starting contract; order and header wording **PROPOSED**):

| # | Column | Notes |
|---|---|---|
| 1 | Timestamp | Time zone and format: **PENDING P-22** |
| 2 | Factory | |
| 3 | Batch | |
| 4 | Barcode | Text. Empty for `NO_READ`. Leading zeros preserved. |
| 5 | Camera Score | As received |
| 6 | Camera Count | As received |
| 7 | Expected Count | The value in force when the scan was evaluated, from the profile version of the scan's Product |
| 8 | Validation Status | Text: `PASS`, `REJECT` (any RED reason) or `NO_READ`. Label wording **PROPOSED** |
| 9 | Exception Reasons | Text, all applicable reasons, e.g. `DUPLICATE; LOW_SCORE` |
| 10 | Reject Request Status | Text state from section 7.3; empty when no request exists |

**PROPOSED** *(rev 1.1)* — Two further columns, awaiting owner confirmation: **Product**, and **Score Threshold** (the value in force when the scan was evaluated). Without them a row from a multi-Product Batch does not show which limits it was judged against. The ten columns above stay as decided.

Rules:

- **CONFIRMED** — Row colouring follows section 9: red for Windows M420 Reject cases, orange for `NO_READ`, normal styling for PASS. Columns 8–10 keep the textual status so the file is fully readable without colour (printing, filtering, accessibility, conversion to another format).
- **CONFIRMED** — Excel formula injection is handled safely for the Barcode and every other untrusted text field.
- **PROPOSED** — How: every untrusted value is written as an explicit text (string) cell and never as a formula cell or a general-typed cell; Barcode is always text so it is not converted to a number or to scientific notation. Tests cover values beginning with `=`, `+`, `-`, `@`, tab and carriage return, and confirm that opening the file evaluates nothing. Whether an additional neutralising prefix is wanted for people who re-save the sheet as CSV is **PENDING P-23**.
- **PROPOSED** — The export principles of the main document (chapter 24) carry over unchanged: generated by the backend from the authorised History query, read in one consistent snapshot, bounded in rows with an explicit "narrow your filter" error instead of silent truncation, never deleting or altering source records, and an export failure never affecting scanning.
- **PROPOSED** — "Reject Request Status" never uses a word that implies the product was physically rejected (section 7.3).
- **PENDING P-24** — The library used to write `.xlsx`. Choosing it adds a dependency and is therefore a Phase 1 implementation decision with its own review; no dependency is introduced by this document.
- Only scans recorded while History was ON can be exported (section 8.2).

## 11. Revised delivery roadmap (proposed)

The owner has approved an **MVP-first** approach. The roadmap below is presented as the proposed revised roadmap for review.

### Phase 0 — Completed

M0 foundation and baseline (commit `492413af12c1d2b03cbcc58457e096cd8317c2cb`), independently verified with the result PASS WITH NOTES.

### Phase 1 — Internal MVP Core

- Factory, Product and versioned Product Barcode Profile *(rev 1.1)*
- Batch lifecycle and persistence
- Local PostgreSQL foundation — increment 1.1A completed (commit `1b1be701190d6dcef185803670c2cffedd16bf59`)
- Global Duplicate key store *(rev 1.1)*
- FakeCamera and testable parsing
- Score / Count / Duplicate validation
- NO_READ handling
- FakePLC and logical Reject request flow
- History ON/OFF
- History query and UI colour status
- Excel export

Conditions: implemented incrementally, each increment with independent tests and an explicit review gate before the next begins. **Fake devices and synthetic data only.** Real Camera and PLC integration require separate approval and controlled testing and are not part of Phase 1. The Phase 1 result is an internal MVP; it is not approved for customer production.

### Phase 2 — Production Readiness and Advanced Features

- Authentication, user roles and permissions
- Customer Licence and entitlement controls
- Production device identity
- Real Camera / PLC integration and safety verification
- Optional customer-configured cloud storage or cloud SQL, cloud API connection and local-to-cloud data sync *(rev 1.1 wording)*
- Cloud credentials, connectivity tests and failure recovery

**Production gates.** Authentication, permissions and customer licensing remain **mandatory before any customer production deployment**. Deferring them to Phase 2 changes their order, not their necessity; their design in the main document (chapters 13–15) and in the addendum (chapters 2–4) remains the reference. Cloud services must not become a required dependency for real-time local Duplicate detection. How that rule and the global uniqueness of section 5 are both kept if a customer later chooses a cloud database as its authoritative store is unresolved (**P-30**) and must be settled before any cloud storage work starts.

### Phase 3 — AI and Mobile

- Local AI Server integration
- Production summary and anomaly reports
- Mobile app or mobile-accessible interface
- Read-only monitoring initially

No remote PLC control in this phase without a separately approved safety design.

## 12. Deviations from the previous plan

The previous plan used two overlapping vocabularies: milestones **M0 / M1 / M2** (addendum, chapter 7: M0 Project Foundation, M1 Authentication / Permission, M2 Barcode Core) and **Phase 1 / Phase 2** (main document, chapters 31–32: Phase 1 = Fake prototype steps 1–13 including authentication; Phase 2 = on-site integration). From now on only the Phase 0–3 names of section 11 are used. "Phase 1" and "Phase 2" in the earlier documents keep their earlier meaning where they have not been amended.

| # | Previous plan | Revised plan | Kind of change |
|---|---|---|---|
| D1 | M1 = Authentication / Permission, including the minimal Customer Licence model, came **before** the Barcode core | Authentication, roles, permissions and Customer Licence move to **Phase 2**, after the internal MVP | Reordered. Still mandatory before customer production. |
| D2 | M2 = Barcode Core came after authentication | Barcode core (profile, Batch, validation, Duplicate) is **Phase 1** | Reordered, brought forward |
| D3 | Duplicate scope, action and normalization were TBC; only `UnconfiguredPolicy` and a test-only policy were planned | Scope **confirmed**: current Factory and Batch *(scope and normalization changed again by revision 1.1, see R3 and R6 in section 12.1)*. Action confirmed: RED and one Reject request. Normalization: factory-specific, rules still pending | Requirement resolved |
| D4 | Validation was a format check with statuses Valid / Invalid | Validation is Camera Score, Camera Count vs Expected Count and Duplicate, with four named categories | Requirement replaced |
| D5 | "Phase 1 sends no device command"; a duplicate was only recorded | Windows creates and dispatches a logical Reject request (M420) for RED results; FakePLC in Phase 1, real PLC in Phase 2 | New scope |
| D6 | Scan source was an unspecified scanner (V1 context: Keyence); sender, port and payload all TBC; Camera/Vision out of scope | Source is a **SICK Camera** data stream with OCR/Barcode, Camera Score and Camera Count at `192.168.3.100:8500`; framing details still pending | Requirement resolved in part |
| D7 | Every scan event was stored permanently; no switch | **History ON/OFF** switch. OFF stops full history but keeps the Duplicate store, Reject request state and operational records | Requirement changed |
| D8 | Export format was CSV | Export format is **Excel `.xlsx`** with colour and text status; CSV not in the MVP | Requirement changed |
| D9 | Phase 1 scans required an authenticated Operator Session (`actor_user_id` mandatory); a session expiry paused the Fake source | The internal MVP has no authentication; records are attributed to the installation. Operator and device identity arrive in Phase 2 | Deferred. See **P-25** for the reserved M0 setting. |
| D10 | Scope key was Customer (with Line / Machine / Scanner) | MVP scope keys are **Factory** and **Batch**; mapping to Customer pending (**P-14**) | Vocabulary added |
| D11 | Production data on-premise; cloud production database out of scope; a possible central licence service discussed only as a future option | Unchanged for the MVP (local only). Phase 2 adds an **optional** cloud API connection and local-to-cloud sync, never required for local Duplicate detection | New optional later scope. Data-location approval (addendum D01) still applies. |
| D12 | AI and reports were unscheduled future modules; no mobile interface was planned | **Phase 3**: local AI Server, summary and anomaly reports, mobile read-only monitoring | New later scope |
| D13 | Print was an optional future module | Unchanged; not scheduled in any phase of this roadmap | No change |

### 12.1 Changes made by revision 1.1

These rows change version 1.0 of this document. The details are in section 17.

| # | Version 1.0 | Revision 1.1 | Kind of change |
|---|---|---|---|
| R1 | One Barcode Profile per Factory | A versioned Barcode Profile per Product; a Factory has many Products | Requirement changed |
| R2 | Score threshold fixed at 30, not configurable (P-10 closed) | Threshold configured per Product; 30 is only a proposed initial default | Requirement changed; closure of P-10 superseded |
| R3 | Duplicate scope = current Factory and Batch; the same Barcode in another Batch is not a duplicate | Duplicate scope = the customer's whole database, across Products, Batches and Factories | Requirement changed |
| R4 | Batch is the unit of Duplicate scope | Batch is a production grouping that may contain several Products and has no effect on Duplicate detection | Requirement changed |
| R5 | "Still no global Barcode uniqueness"; a scoped guard on (Factory, Batch, key) | A database-level uniqueness guarantee on the global Duplicate key store. Scan History stays non-unique | Design changed |
| R6 | Normalization "follows explicit factory-specific rules"; identity until P-09 | One common key rule for the database, confirmed for the MVP as exact string. Product rules never alter the key | Requirement changed |
| R7 | Duplicate store kept "at least while its Batch is open"; later retention pending | Keys are never deleted automatically and never reused in the MVP | Requirement resolved |
| R8 | Cloud: optional API connection and sync in Phase 2 | Unchanged in substance. Optional customer-configured cloud storage or cloud SQL is named explicitly as later-phase work; any storage change must preserve the key records | Clarified |

## 13. What this document overrides

Main document `SMART_TRACK_V2_ARCHITECTURE.md`:

| Chapter | Earlier statement | Now |
|---|---|---|
| 1, 4 | Flow "Scan → Validation → Duplicate → SQL → History → CSV"; Duplicate rules TBC; permanent history of every scan | Sections 4, 5, 8 and 10 here |
| 1 | "No `UNIQUE(barcode)`, and no `UNIQUE(customer_id, barcode)` to settle the business question" | *(rev 1.1)* The business question is settled: Barcodes are globally unique within the customer's database. A uniqueness guarantee is required on the global Duplicate key store (section 5). Scan events and Scan History remain free of any Barcode uniqueness constraint |
| 5 | Business TBC list: Duplicate scope/action, CSV format | Duplicate scope and action resolved (section 5). T05–T11 partly answered by section 3; the rest is P-01 to P-05 |
| 9, 12 | Diagram and endpoint list with CSV export and authenticated access as Phase 1 | Export is Excel; authentication is Phase 2 |
| 13–15 | Authentication, permissions and user management as Phase 1 steps | Design kept as the Phase 2 reference; schedule per section 11 |
| 16.3 | `validation_status` Valid/Invalid; `duplicate_status` incl. Undetermined; `processing_status` incl. PendingPolicy; nullable `batch_reference`; "no History table" | Status model follows section 4; Factory, Product and Batch are first-class entities (section 6); stores follow section 8.1. Concrete schema is a Phase 1 review item |
| 18–19 | Scan envelope with `raw_value` only; Fake scanner | Envelope also carries raw Camera Score and Camera Count; FakeCamera (section 3) |
| 20 | Pipeline ends at CSV; "Phase 1 sends no device command"; Invalid events for empty values | Empty Barcode is `NO_READ` (section 4); RED creates a Reject request (section 7) |
| 21 | Four candidate scopes all TBC; `UnconfiguredPolicy` / `TestDuplicatePolicy`; "do not use a unique index as the duplicate service" | Section 5. *(rev 1.1)* The scope is the customer's whole database, and a database-level uniqueness guarantee on the global Duplicate key store is required |
| 22 | BarcodeRecord as the policy-approved tracking record | Whether BarcodeRecord is still needed beside the global Duplicate key store is a Phase 1 schema review item (**P-26**) |
| 23 | Permanent retention of every scan; no switch | Section 8 |
| 24 | CSV export | Section 10. The chapter's safety principles carry over |
| 28 | "Phase 1 has no stop/release protocol" | Section 7. Still no line-stop claim |
| 30 | Test plan built on test-only Duplicate policy | Section 14 adds the required MVP cases |
| 31 | Phase 1 implementation order, steps 1–13 | Section 11 |
| 32 | Phase 2 on-site integration plan around an unknown scanner | Still valid as a method; its subject is now the SICK Camera and the PLC adapter, within Phase 2 of section 11 |
| 34 | P0 open questions on Duplicate scope and action | Resolved by section 5 and section 7 |
| 35.1 | Camera/Vision listed as out of scope for Phase 1 | A camera *data stream* is the scan source. Vision quality inspection by Smart Track remains out of scope. Real devices remain out of Phase 1 |

Addendum `SMART_TRACK_V2_ARCHITECTURE_ADDENDUM.md`:

| Chapter | Earlier statement | Now |
|---|---|---|
| 1.1, 2, 7.2 | Minimal Customer Licence model "belongs to M1" | Belongs to Phase 2; mandatory before customer production |
| 4, 6.1, 7.3 | Phase 1 Fake scanning depends on a valid Operator Session | The internal MVP has no session; operator/device identity is Phase 2 |
| 7 | M0 / M1 / M2 impact | Read with the mapping in section 12 (D1, D2) |
| 8 | Decision deadlines expressed as "before M1" | Read as "before the Phase 2 authentication and licensing work" |
| 5 | Multi-customer deployment options A, B and C | Unchanged as analysis. *(rev 1.1)* The Duplicate scope is now "one customer's authoritative database", so the deployment topology decides which Barcodes are unique against which: **P-30** |

Not overridden: the technology stack, the client/backend/database layering, the M0 configuration and logging behaviour, the licence, permission and identity *designs*, the deployment-topology analysis, and the whole V1 review.

## 14. Required acceptance cases for the MVP

These are requirements for future tests. None has been written or run. All use fakes and synthetic data, in a test database that is never a customer database.

*(rev 1.1)* "Same database" below means the same customer database. Unless a row says otherwise, scans are complete valid scans with a usable Product context, independent (different source event IDs), and each Product has a valid profile version. The Changed column marks rows added or altered by revision 1.1.

### 14.1 Duplicate

| ID | Case | Expected | Changed |
|---|---|---|---|
| `STV2-SITE-BUG-001` | Two independent scans, same Factory, same Batch, same Barcode | First per its own checks; second `DUPLICATE`; exactly one Reject request for the second | — |
| `STV2-SITE-BUG-001-a` | Same, with History OFF for both scans | Same result | — |
| `STV2-SITE-BUG-001-b` | Same, with the application and backend restarted between the scans | Same result | — |
| `STV2-SITE-BUG-001-c` | Same, first scan `LOW_SCORE` (Score below its Product's threshold), second scan with a passing Score | First `LOW_SCORE` + one request; second `DUPLICATE` + one request | reworded |
| `STV2-SITE-BUG-001-d` | Same, the two scans submitted concurrently | Exactly one first occurrence and one `DUPLICATE` | — |
| `STV2-SITE-BUG-001-e` | Same, History switched between the two scans (both directions) | Same result; Batch not cleared; key store unchanged by the switch | — |
| DUP-PRODUCT | Same Barcode scanned as two different Products | Second is `DUPLICATE`, one Reject request | **new** |
| DUP-NEWBATCH | Same Barcode in two different Batches | Second is `DUPLICATE`, one Reject request. (Version 1.0 expected "not a duplicate"; that expectation is withdrawn.) | **reversed** |
| DUP-FACTORY | Same Barcode in two different Factories sharing the same database | Second is `DUPLICATE`, one Reject request | **new** |
| DUP-REJECTED-FIRST | First scan of a Barcode is rejected (`LOW_SCORE`, `COUNT_TOO_SHORT`, or both); the Barcode is scanned again in another Batch and Product | Second is `DUPLICATE`; the first scan's reasons are unchanged | **new** |
| DUP-RETRY | The same source event transmitted twice, for a first occurrence and for a scan that was itself `DUPLICATE` | One scan, the original result returned both times, at most one Reject request, never a duplicate of itself, key entry unchanged; holds with History OFF and after a restart | extended |
| DUP-HISTORY-OFF | History OFF throughout: a Barcode scanned in one Batch and Product, then again in another | Second is `DUPLICATE`; identical to the History ON result | **new** |
| DUP-CONCURRENT | Two concurrent first observations of the same new Barcode, in different Batches and different Products | Exactly one first occurrence and exactly one `DUPLICATE`; one key entry; neither fails with an error | **new** |
| DUP-CONCURRENT-ROLLBACK | Two concurrent first observations; the transaction that reached the key first fails | The other becomes the first occurrence; exactly one key entry; no request dispatched for the failed one | **new** |
| DUP-BATCH-CLOSE | A Barcode is scanned, its Batch is closed, a new Batch is opened, the Barcode is scanned again | Second is `DUPLICATE`; no key was released by the Batch change | **new** |
| DUP-EXACT | `ABC` then `abc`; `0012` then `12`; `A1` then `A1` | The first two pairs are four distinct keys and not duplicates of each other; the third pair is a duplicate. Stored Barcodes are unchanged | **new** |
| DUP-PROFILE-INDEPENDENT | Two Products with different format rules scan the same Barcode string | Second is `DUPLICATE`; the format rules of neither Product altered the key | **new** |
| DUP-NOREAD | Several empty-Barcode scans, in one Batch and across Batches | Each `NO_READ`; none `DUPLICATE`; no key occupied | extended |
| DUP-NO-REUSE | Any sequence of restarts, Batch changes, History switches and profile changes | No key entry is deleted or changed | **new** |
| HIST-REPEAT | History ON; the same Barcode observed three times | Three Scan History entries, one key entry | **new** |

### 14.2 Product rules

| ID | Case | Expected | Changed |
|---|---|---|---|
| RULE-BOUNDARY | Score equal to the Product's threshold; Count equal to its Expected Count | PASS | reworded |
| RULE-PRODUCT-THRESHOLD | Two Products with different thresholds, two different Barcodes with the same Score lying between the thresholds | PASS for the lower threshold, `LOW_SCORE` for the higher | **new** |
| RULE-PRODUCT-COUNT | Two Products with different Expected Counts, same Camera Count lying between them | PASS for one, `COUNT_TOO_SHORT` for the other | **new** |
| RULE-THRESHOLD-NOT-30 | A Product with a threshold other than 30; Scores on both sides of 30 and of its threshold | The Product's threshold decides; 30 has no effect | **new** |
| RULE-NO-FALLBACK | A Product profile lacking the Score threshold or the Expected Count: (a) when it is saved; (b) when a complete camera result meets it anyway | (a) Refused as invalid configuration. (b) Never PASS; never evaluated against 30 or any other built-in value. Everything else about (b) is the condition of RULE-NO-PRODUCT and is pending under **P-29** | **new** |
| RULE-PROFILE-VERSION | A Product's profile is changed between two scans | Each scan stores the version that evaluated it; the earlier scan's result and reasons are unchanged | **new** |
| RULE-MIXED-BATCH | One Batch containing scans of two Products with different limits | Each scan is judged by its own Product's profile version | **new** |
| RULE-RAW | Any evaluated scan | OCR text, Camera Score and Camera Count are stored exactly as received, whatever the profile says | **new** |
| RULE-COUNT-MEASURED | A Barcode whose string length differs from the Camera Count received with it, in both directions | The received Camera Count is the value stored and compared with the Expected Count; the string length is never used in its place | **new** |
| RULE-COUNT-ABOVE | Count above Expected Count, passing Score, Barcode not seen | PASS; not `COUNT_TOO_SHORT`; no Reject request | reworded |
| RULE-MULTI | Duplicate + low score + short count in one scan | Three reasons stored, red, one Reject request | — |
| RULE-MISSING | A message that carries a Barcode but from which the Score or the Count cannot be obtained (incomplete or unparseable) | Communication/input fault, not a scan: never PASS, not `NO_READ`, no key occupied; the same Barcode in a later valid scan is a first occurrence. Any further action per **P-06** | reworded |
| RULE-NO-PRODUCT | A complete, valid camera result arriving without a usable Product context (camera connected, message well-formed) | Required now: never PASS; never assigned to an arbitrary, default or previously used Product; no built-in limits used; not reported as a camera disconnection or a malformed message. Not decided, so not asserted by this case until **P-29** is closed: whether the Barcode occupies the global key, the final status, any Reject behaviour, and recovery | **new** |
| RULE-FORMAT | A non-empty Barcode that does not match its Product's format rules | No M420 request caused by the mismatch itself (final treatment per **P-11**) | **new** |

### 14.3 Other cases

Unchanged from version 1.0 except where noted.

| ID | Case | Expected | Changed |
|---|---|---|---|
| NOREAD-NOREJECT | Empty Barcode | Orange, History entry when ON, **no** Reject request | — |
| INPUT-FAULT | Camera disconnection, incomplete frame, unparseable message | Not a scan: no PASS, no `NO_READ`, no key occupied; visible as a fault. The fault does not by itself remove an available Product context, and the next valid scan is evaluated normally | extended |
| NOREAD-NOT-FAULT | A valid, complete camera result with empty OCR, received while the connection is healthy | `NO_READ` (orange, no Reject request); not reported as a disconnection or input fault | **new** |
| DB-COMMIT-FAIL | A RED scan whose database transaction fails | A failed database transaction must produce zero FakePLC calls. Not reported as dispatched; explicit failure state visible; no key entry remains from that transaction | extended |
| PLC-ONE | RED scan with FakePLC success | One request, `DISPATCHED`; no wording implying physical rejection | — |
| PLC-UNCERTAIN | FakePLC times out | `UNCERTAIN`; no automatic resend | — |
| PLC-STALE | Dispatch delayed beyond the budget | `EXPIRED`; not sent | — |
| HIST-OFF | History OFF, then query and export | Earlier history intact; scans made while OFF absent; Duplicate detection and Reject requests unaffected | — |
| XLSX-COLOUR | Export with all result types | Red / orange / normal rows, and text status present in every row | — |
| XLSX-INJECT | Barcodes beginning with `=`, `+`, `-`, `@`, tab, CR | Stored as text; nothing evaluated on open; leading zeros kept | — |
| NO-CLOUD | Network to anything but the local machine unavailable | Scanning, Duplicate detection, Reject request flow, History and export all work | — |

## 15. Remaining TBD register

Closed items keep their ID so earlier references stay valid.

| ID | Open item | Owner | Needed before |
|---|---|---|---|
| P-01 | Which device owns `192.168.3.100:8500` and which side opens the TCP connection | Site / camera engineer | Real Camera integration (Phase 2); FakeCamera is not blocked |
| P-02 | Stream framing: field order, separators, terminator, encoding, results per message | Camera engineer; captured samples | Final parser; synthetic parser tests are not blocked |
| P-03 | Wire representation of a valid empty OCR result | Camera engineer | Final parser |
| P-04 | Camera Score range and numeric type; exact protocol semantics of Camera Count (it is the received measurement and is not replaced by a locally calculated Barcode length, section 3); underlying metric of Camera Score | Camera engineer / SICK configuration | Final parser; renaming "Camera Score" |
| P-05 | Connection lifetime, reconnect behaviour, any expected reply | Camera engineer | Real Camera integration |
| P-06 | *(rev 1.1, narrowed)* An incomplete or unparseable message is a communication/input fault and occupies no key (section 4.2, confirmed). Still open: (a) whether any action beyond the operator-visible fault is required when an input fault occurs; (b) whether a complete result with a Score or Count outside the protocol's allowed values is an input fault or a valid scan. Neither changes the Duplicate rule | Owner + PLC engineers; camera engineer for (b) | Phase 1 validation increment |
| P-07 | Time budget from scan to M420, and how the PLC ties a request to a product | PLC engineers | Real PLC integration; stale threshold |
| ~~P-08~~ | **Closed 2026-10-09.** A Camera Count above Expected Count is not `COUNT_TOO_SHORT` and triggers no Reject request (section 4). Any further restriction is a factory-format rule under P-11 | — | — |
| P-09 | *(rev 1.1, reworded)* Exact-string matching of the global key, preserving case and leading zeros, is confirmed for the MVP and is not open. *(rev 1.2)* The maximum length is closed: 256 Unicode characters, kept without trimming, case conversion or normalization (section 5.1). Open: whether any normalization will be introduced in the future; whether anything other than the zero-length string counts as empty (for example whitespace only). Until that is decided, increment 1.1D refuses whitespace-only text and writes nothing for it | Owner | Not blocking the MVP key rule; the empty definition is needed before a real scan flow accepts camera text |
| ~~P-10~~ | Closed 2026-10-09 as "fixed at 30, not configurable". **That closure is superseded by revision 1.1 (2026-10-12):** the threshold is configured per Product in the versioned profile, and 30 is only a proposed initial default (section 6.2). The item stays closed | — | — |
| P-11 | *(rev 1.1, reworded)* Product-specific Barcode format and validation rules: their content, and what a non-empty Barcode that does not match them becomes (display, status, whether it can be PASS). No M420 trigger is added for it without an explicit decision | Owner / factory | Before format rules are evaluated; the profile's threshold and Expected Count are not blocked |
| P-12 | Batch identity, open/close/reopen rules, number of open Batches per Factory. *(rev 1.1)* Also whether a Batch declares in advance which Products it may contain. *(rev 1.5)* Not answered by "Lock Batch", which is a Console selection lock only (section 21) | Owner / factory | Batch lifecycle increment |
| P-13 | Handling of a scan when no Batch is open. *(rev 1.5)* The Fake MVP Console requires a selected Batch before Start Production; the backend still accepts an event without a Batch, and the production rule is undecided | Owner | Batch lifecycle increment |
| P-14 | Mapping of Factory to the Customer / Line / Machine model. *(rev 1.1)* Also what "one customer's database" corresponds to in that model | Owner | Phase 2 authentication and licensing work |
| P-15 | Reject signal write semantics: value, pulse, reset owner, handshake. *(rev 1.4)* The address is configurable and M420 is an example (confirmed); open: where it is configured, who may change it and how a change is validated | PLC engineers; owner | Real PLC integration |
| P-16 | MX Component version, bitness, compatibility with the .NET 10 client | PLC engineers / developer, on a test bench | Real PLC integration |
| P-17 | Whether any physical-reject feedback exists | PLC engineers | Real PLC integration; wording of statuses |
| P-18 | Site procedure when a Reject request fails, is uncertain or expires | Owner / site safety | Real PLC integration |
| P-19 | Retention of Reject request and operational records. *(rev 1.1)* The Duplicate-store part is closed: keys are never deleted automatically in the MVP (section 8.4). *(rev 1.2)* The event-receipt part is closed too: no expiry and no automatic deletion in the MVP | Owner | Phase 1 storage increment |
| P-20 | Exact colours and on-screen label wording | Owner | UI increment |
| P-21 | Whether CSV export is still needed by anyone | Owner | Not blocking |
| P-22 | Timestamp time zone and format in UI and export | Owner | History / export increment |
| P-23 | Extra neutralising prefix for formula-like text in exports | Owner | Export increment |
| P-24 | `.xlsx` writer library | Developer, reviewed | Export increment |
| P-25 | *(rev 1.2)* **Decided 2026-10-13 for the internal mode:** a strictly Development/Test-only, loopback-protected, Fake-only internal mode is approved and Production must reject it; increment 1.1D implements it as an explicit setting that is off by default ([Phase 1.1D contract](SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md), section 9). `SMARTTRACK_SCAN_AUTH_MODE` is unchanged. Original text: M0 reserves `SMARTTRACK_SCAN_AUTH_MODE=operator_session` as the only supported value, but the internal MVP has no operator session. How the MVP expresses "no authentication, internal only" in configuration is undecided and is a separate implementation task; no configuration is changed by this document. The future design must provide an explicit safe internal testing mode: Development/Test only; loopback-only backend access; FakeCamera and FakePLC only; no real device control; rejected by Production configuration; existing M0 fail-closed behaviour intact | Developer, reviewed | Required decision before the first end-to-end scan submission |
| ~~P-26~~ | **Closed 2026-10-13.** No additional `BarcodeRecord` table: the global Duplicate key store and the minimal event receipt store are the only two stores of increment 1.1D | — | — |
| P-27 | Whether evaluation staying in the backend (section 2) meets the reject timing once **P-07** is known | Developer + PLC engineers | Real PLC integration |
| P-28 | *(rev 1.1)* The actual source of the Product context and the mechanism by which a Product is selected. Confirmed: the Product context is available during normal factory operation and can remain available when camera communication is disconnected. *(rev 1.4, narrowed)* Confirmed: the operator selects the active Product in Windows before production starts. Open: changing the active Product after production has started and which Product applies to events around the change; who may select; events arriving while no Product is selected. Not assumed: automatic identification from the Barcode, SAP mapping. *(rev 1.5)* Decided for the Fake MVP Console and no longer open there: the Product is fixed during a session, changed through Stop → Select → Start, and not restored after a restart. Open for production with real devices: who may select; events arriving while no Product is selected; the timing of a change relative to PLC and Camera events | Owner / factory / site engineers | Production Product selection |
| P-29 | *(rev 1.1)* Behaviour when a complete camera result arrives without a usable Product context (distinct from a camera disconnection and from a malformed message). Confirmed: it never silently produces PASS, never uses built-in defaults and is never assigned an arbitrary Product. Undecided: whether a non-empty Barcode occupies the global Duplicate key, the final status, any Reject behaviour (none is defined), and recovery handling | Owner + PLC engineers | Phase 1 validation increment |
| P-30 | *(rev 1.1)* The boundary of "one customer's authoritative database": which database is authoritative when a customer has several PCs, lines or sites with separate local databases; how global uniqueness is kept between them; and how it is kept, without making real-time Duplicate detection depend on a cloud service, if a cloud database is later chosen | Owner | Any deployment with more than one database for a customer; any cloud storage work |
| P-31 | *(rev 1.1)* Whether a controlled manual procedure to release or correct a Duplicate key will ever exist (a Barcode scanned by mistake, in commissioning, or legitimately reworked). None in the MVP | Owner | Before customer production |
| P-32 | *(rev 1.1)* Product identity and lifecycle: who creates Products and profile versions, how a Product is identified, whether a Product can be shared between Factories, and when a new profile version takes effect relative to scans in progress | Owner / factory | Product and profile increment |
| P-33 | *(rev 1.4)* The PLC's production/scan event record interface: transport and direction, record content and identity, ordering and repetition, how an event without Camera data is represented, and what Windows must do when the PLC itself is unreachable | PLC engineers; actual interface evidence | Real PLC record ingestion |
| P-34 | *(rev 1.4)* Association of a PLC event record with a Camera result: the key or time relation used, tolerance for "approximately the same time", order of arrival, and the treatment of a Camera result without a PLC record, of two candidates for one record, and of Camera data that arrives after its event was recorded as ORANGE | PLC and camera engineers; owner | Event pairing; real-device integration |

Still open from the earlier documents and unaffected by this amendment: T01–T04, T12–T13 (V1 site baseline and Print), the non-Duplicate items of the main document's chapter 34, and the addendum's L01–L05, I01–I04 and D01–D04, with deadlines read per section 13.

## 16. Boundaries of the version 1.0 amendment (2026-10-09)

Kept as written for version 1.0. It describes the state on 2026-10-09; the boundaries of revision 1.1 are in section 17.3.

- Documentation only. No application source, test, configuration, project or dependency file was changed.
- No database model, migration, API route, UI screen, Camera adapter or PLC adapter was created.
- No real industrial equipment was contacted; no customer production data was accessed.
- The M0 baseline commit is unchanged. Nothing was committed, amended, reset or pushed.
- This document does not authorise the start of Phase 1 coding. That needs its own approval after independent review.

## 17. Revision 1.1 (2026-10-12)

### 17.1 Statements of version 1.0 that are replaced

| Section | Version 1.0 | Revision 1.1 | Source |
|---|---|---|---|
| 4.2, 4.3 | P-06: a non-empty Barcode with a missing Score or Count as an undecided kind of scan | An incomplete or unparseable message is a communication/input fault: not a scan, no key | Onsite clarification |
| 4.1 | `DUPLICATE`: "already appeared in the current Batch" | Already occupies a key in the customer database, in any Product, Batch or Factory | Owner decision |
| 4.1 | `LOW_SCORE`: "strictly below 30"; "the Score threshold is fixed at 30 for this MVP" | Strictly below the threshold of the scan's Product | Owner decision |
| 4.1 | `COUNT_TOO_SHORT`: below "the factory-configured Expected Count" | Below the Expected Count of the scan's Product | Owner decision |
| 5 | "Current-Batch Duplicate policy"; scope "current Factory and Batch"; "the same Barcode in a different Batch is not a duplicate" | Global Duplicate policy; scope is the customer's database | Owner decision |
| 5 | "Barcode normalization follows explicit factory-specific rules" (CONFIRMED) | One common key rule for the whole database; Product rules never alter the key | Owner decision |
| 5 | Identity normalization "until P-09 is resolved" | Exact-string matching confirmed for the MVP, preserving case and leading zeros; future normalization pending | Owner decision |
| 5 | "This is not a global `UNIQUE(barcode)`" ; guard on (Factory, Batch, key) | Database-level uniqueness on the global Duplicate key store | Owner decision (atomic, concurrency-safe); mechanism proposed |
| 6 | "Factory Barcode Profile", per Factory | Product Barcode Profile, per Product, versioned | Owner decision |
| 6 | Score threshold "not a Factory Barcode Profile setting and not configurable" | A setting of each Product's profile | Owner decision |
| 6 | Batch: "unit of Duplicate scope within a Factory" | Batch: production grouping that may contain several Products | Owner decision |
| 8.1, 8.2 | "Batch Duplicate store", one entry per key per Batch | Global Duplicate key store, one entry per key per database | Owner decision |
| 8.3 | Notice text "for the current Batch" | Notice says keys are kept permanently | Follows from the decision; wording proposed |
| 8.4 | Duplicate store "kept at least for as long as its Batch is open"; retention after close pending | Never deleted automatically, never reused in the MVP | Owner decision |
| 14 | DUP-NEWBATCH expected "not a duplicate" | Expected `DUPLICATE` | Owner decision |
| 15 | P-10 closed as "fixed at 30" | Closure superseded | Owner decision |

### 17.2 What revision 1.1 does not change

- The four categories and their colours; `NO_READ` is orange and creates zero Windows M420 requests.
- One logical Reject request per RED scan, however many reasons apply, with every reason retained.
- The database commit barrier of section 7.4, and every rule of section 7 on the PLC boundary.
- History ON/OFF behaviour, the History query and the Excel export contract, apart from the proposed Product additions in sections 9 and 10.
- Local PostgreSQL as the only Phase 1 storage; no cloud dependency for Duplicate detection.
- The roadmap phases and the production gates of section 11.
- The Phase 1.1A PostgreSQL infrastructure. Nothing in this revision requires a change to it.

### 17.3 Confirmed, proposed and unresolved in this revision

| Kind | Items |
|---|---|
| Confirmed by the owner | Per-Product versioned profile with threshold, Expected Count and format rules. 30 not hardcoded. Measurements never modified by configuration. A Batch may contain several Products. Each scan identifies its Product and profile version. Global uniqueness of non-empty Barcodes within the customer database (contract: section 5.1). Retry by the same source event is not a new scan. `NO_READ` never occupies a key. Keys survive restarts, Batch changes and History OFF, with no automatic deletion or reuse. Format rules never alter the key. Exact-string key matching for the MVP, preserving case and leading zeros. For a complete valid scan with a usable Product context, the first occurrence of a non-empty Barcode occupies the global uniqueness key, even when `LOW_SCORE` or `COUNT_TOO_SHORT` applies. Communication/input faults are not scans. Product context available during normal factory operation and able to remain available during a camera disconnection. A result without a usable Product context never silently produces PASS and is never assigned an arbitrary Product. Camera Count is the received measurement, not a calculated string length. Missing Product limits fail closed. Key store separate from Scan History. Atomic, concurrency-safe database mechanism. Phase 1 local PostgreSQL only. Future migrations preserve the key records |
| Proposed engineering design | Key store entry content and the insert-decides approach (section 5.2). 30 offered only as the initial value when a profile is created (section 6.2). Immutable profile versions (section 6.3). A Product belonging to one Factory (section 6.1). Test-supplied Product in Phase 1 fakes (section 6.4). Product filter and the Product and Score Threshold export columns (sections 9, 10) |
| Unresolved | **P-28** the source of the Product context and the selection mechanism. **P-29** key occupation, final status, Reject behaviour and recovery for a complete camera result without a usable Product context. Future normalization (**P-09**). Exact Camera Count semantics (**P-04**). **P-30** boundary of the customer database. **P-31** key release procedure. **P-32** Product identity and lifecycle. Reworded: **P-06**, **P-09**, **P-11**, **P-12**, **P-14**, **P-19** |

### 17.4 Boundaries of this revision

- Documentation only. No application source, test, configuration, project, dependency or migration file was changed.
- No database table, model or migration was created. No Factory, Product or Batch model exists.
- The Phase 1.1A infrastructure (commit `1b1be701190d6dcef185803670c2cffedd16bf59`) is unchanged.
- No real industrial equipment was contacted; no production database was accessed.
- Earlier commits are not rewritten. Nothing was staged, committed, amended or pushed.
- This revision does not start Phase 1.1B.

### 17.5 Corrections after the review of revision 1.1

Made on 2026-10-12 after the independent review of revision 1.1 (result: FAIL) and an onsite clarification. They correct revision 1.1 before it is committed; the revision number is unchanged.

| # | As first written in revision 1.1 | Corrected |
|---|---|---|
| C1 | Exact-string key matching labelled PROPOSED | CONFIRMED for the MVP, preserving case and leading zeros. Only future normalization stays pending (P-09) |
| C2 | No explicit definition of a valid scan event | Sections 3 and 4.2: a valid scan event is one complete camera result (Barcode/OCR, Score, Count). Disconnection, incomplete frames and unparseable messages are communication/input faults and generate no Duplicate key, PASS or `NO_READ`. Empty OCR in a valid result remains `NO_READ` |
| C3 | P-06 left open whether a message with missing fields occupies the global key | An incomplete or unparseable message is a communication/input fault and occupies no key; P-06 is narrowed to the points still undecided (see C8 for P-29) |
| C4 | Section 6.4 treated the Product context as wholly pending | Confirmed: the Product context is available during normal factory operation and can remain available during a camera disconnection. Its source and the selection mechanism stay pending (P-28; see C9) |
| C5 | Camera Count described only as "stored as received" | Stated explicitly: the received measurement, never replaced by a locally calculated Barcode length; exact semantics pending (P-04) |
| C6 | "No built-in fallback" labelled PROPOSED; RULE-NO-FALLBACK covered only saving a profile | Fail-closed configuration is CONFIRMED: missing limits never use a built-in default and never produce PASS. RULE-NO-FALLBACK covers both saving and scan time |
| C7 | Acceptance cases | Reworded: RULE-NO-FALLBACK, RULE-MISSING, RULE-NO-PRODUCT, INPUT-FAULT. Added: RULE-COUNT-MEASURED, NOREAD-NOT-FAULT |
| C8 | First correction round stated as following from the confirmed rule that a result without a usable Product context still occupies the global key | Withdrawn as unsupported. Global uniqueness is confirmed for normal valid scanning with a usable Product context. For a complete camera result without one, key occupation, final status, Reject behaviour and recovery are all pending under P-29; only "never silently PASS, never an arbitrary Product, no built-in defaults" is required. RULE-NO-PRODUCT and RULE-NO-FALLBACK (b) no longer assert the pending behaviours |
| C9 | First correction round stated as confirmed that the Product context does not come from the camera message | Withdrawn as unsupported. The source of the Product context is not conclusively established and stays pending under P-28; manual selection, automatic Barcode identification and SAP mapping are not assumed |
| C10 | Several passages still stated key occupation without its condition: the section 5 policy statement and example, section 5.2 (key store entry, permanence), section 8.1 (store description and the sentence after the table), the section 8.3 notice, the section 4.3 and section 14 introductions, and section 17.3 | All now state or refer to the section 5.1 contract: key occupation is confirmed for a complete valid scan with a usable Product context; a complete Camera result without one stays pending under P-29; communication/input faults occupy no key |

## 18. Revision 1.2 (2026-10-13)

Owner decisions for increment 1.1D. The implementation detail (tables, fingerprint, transaction steps, the Fake-only mode and the boundary with increment 1.1E) is in the [Phase 1.1D contract](SMART_TRACK_V2_PHASE_1_1D_CONTRACT.md) and is not repeated here.

| Decision (CONFIRMED) | Where |
|---|---|
| History OFF keeps both the global Duplicate key store and the minimal event receipt store | Sections 8.1, 8.2, 8.3 |
| Event receipts have no automatic expiry or deletion in the MVP | Section 8.4; P-19 |
| Maximum Barcode length of 256 Unicode characters; the Barcode is kept without trimming, case conversion or Unicode normalization | Section 5.1; P-09 |
| No additional `BarcodeRecord` table; one global key store and one minimal event receipt store | Sections 5.1, 8.1; P-26 closed |
| Same source event ID and same content returns the original result; same ID and different content is an idempotency conflict | Section 5.1 |
| A Development/Test-only, loopback-protected, Fake-only internal mode; rejected by Production | P-25 |

Proposed engineering choices of this revision, open to review: counting the 256 characters as Unicode code points; the key entry holding only the key, the occupying event and the time, with the Product, profile version and Batch on the event receipt; no rule-version field while one rule exists.

Changed by this revision in one respect that the owner should note: with History OFF, an empty-Barcode (`NO_READ`) event was described in revision 1.1 as leaving nothing durable. Because every recorded event now leaves a minimal receipt in both History modes, it leaves that receipt (no Barcode text, no Score, no Count).

Not changed and still pending: **P-28** (source of the Product context), **P-29** (a complete result without a usable Product context), the whitespace-only part of **P-09**, real Camera behaviour (P-01 to P-05), PLC timing and M420 semantics (P-07, P-15 to P-18), Batch lifecycle (P-12, P-13), and every other open item of section 15. Earlier commits are not rewritten.

## 19. Revision 1.3 (2026-10-13)

Owner decisions for increment 1.1E, confirmed for the internal Fake MVP. The implementation detail (evaluation, tables, transaction, dispatch state machine, API and acceptance cases) is in the [Phase 1.1E contract](SMART_TRACK_V2_PHASE_1_1E_CONTRACT.md) and is not repeated here.

| Decision (CONFIRMED) | Where |
|---|---|
| History defaults to ON when no setting was ever recorded; changes are kept in an append-only log | Section 8.2 |
| History OFF keeps keys, event receipts, scan decisions and Reject requests, creates no new Scan History record and deletes no existing one | Sections 8.1, 8.2 |
| A Reject request keeps the original Barcode text, reasons and dispatch information in both History modes; operational records are not a searchable Scan History | Section 8.1 |
| FakePLC dispatcher in the client; decision, Reject request and dispatch state in the backend | Section 7.3 |
| A request not dispatched promptly is never dispatched automatically later; no timing budget is invented; an uncertain action is never resent | Section 7.3 |
| The profile version is fixed at the first backend processing of a scan event and never re-evaluated. For the Fake MVP only: **P-32** stays pending for production | Section 6.3; contract |

To be noted with the section 8.3 notice: with History OFF, the Barcode text of a RED scan is now stored on its Reject request (revision 1.2 stored it only as a duplicate-detection key). The notice was revised with the client half of increment 1.1E (Gate B) and now says so, together with the Scan Decisions that are kept; its wording remains PROPOSED.

Not changed and still pending: **P-06**, **P-09** (whitespace only), **P-11**, **P-12**, **P-13**, **P-28**, **P-29**, **P-32** (production), the Camera protocol (P-01 to P-05) and the PLC items (P-07, P-15 to P-18). A refusal by the internal Fake API establishes no production policy for any of them. Earlier commits are not rewritten.

## 20. Revision 1.4 (2026-10-13)

The owner clarified the real factory workflow and changed one dispatch rule. Everything below is **CONFIRMED** by the owner unless marked otherwise.

### 20.1 Final scan classification

| Class | Members | What Windows does |
|---|---|---|
| RED | `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT` | Records the event and issues one Reject signal through the authorised PLC dispatch flow for each RED scan event |
| ORANGE | `NO_READ`: a valid production event with missing Camera scan data | Records the event. No Reject signal |
| GREEN / WHITE | PASS | Records the result. No Reject signal |

Input faults, protocol errors and unconfirmed database outcomes are not one of these classes: they are never presented as PASS and never silently converted into normal `NO_READ` events. All scan evaluation remains in the Python backend.

### 20.2 Factory responsibility boundary

- The PLC provides production/scan event records to Windows.
- The Camera provides Barcode, Score and Count to Windows at approximately the same time.
- Windows receives and associates the information, evaluates the scan, stores the records and sends a Reject signal only for RED.
- If the Camera disconnects, the PLC can still send event records without those three Camera fields. These events are retained rather than silently discarded.
- The operator selects the active Product in Windows before production starts.
- The PLC Reject address is configurable. M420 is an example, not a permanently hardcoded requirement.
- Windows does not control or verify the PLC's downstream mechanical action.
- Internal Camera-to-PLC communication is not designed or investigated.

### 20.3 Statements of earlier revisions that are replaced

| Where | Earlier statement | Now |
|---|---|---|
| Section 2; section 7.3 | The PLC does not provide a scan event to Windows; no PLC-to-Windows Scan Event input | The PLC provides production/scan event records to Windows (interface **P-33**) |
| Section 2 | NO_READ physical rejection is handled by an existing Camera/PLC path | Not asserted and not relied on. Internal Camera-to-PLC communication is outside this system |
| Sections 2, 7.2 and every mention of "M420" | The Reject request goes through M420 | A configurable PLC Reject address; M420 is an example |
| Sections 3, 4.1 | `NO_READ` is only a valid Camera result with empty OCR; a Camera disconnection produces no `NO_READ` | Still true for what the Camera sends. In addition, a PLC event record without Camera data is a valid production event, retained and ORANGE (representation **P-33**, **P-34**) |
| Section 6.4; P-28 | The source of the Product context is not established; manual selection not assumed | The operator selects the active Product in Windows before production starts. P-28 is narrowed to what is still open |
| Section 9 | PASS: normal styling | PASS: green or white |
| Section 7.3 (rev 1.3); Phase 1.1E contract | A RED result confirmed only by a replay is not dispatched | The replay of the active event's own lost answer is dispatched while its Reject request is `PENDING` and no attempt was made (section 7.3) |

The acceptance cases of section 14 keep their meaning for Camera input. INPUT-FAULT and RULE-MISSING describe faults of the Camera message; they do not describe a PLC event record without Camera data, for which no acceptance case can be written before **P-33** and **P-34** are answered.

### 20.4 What is implemented, and what is not

| Item | State |
|---|---|
| Classification RED / ORANGE / PASS, evaluated in the backend, with one Reject request per RED event | Implemented in increment 1.1E for the Fake flow (FakeCamera, FakePLC, synthetic data) |
| The dispatch rule of section 7.3, including the replay of a lost answer | Implemented in the 1.1E client and tested against the real backend and PostgreSQL with a FakePLC; awaiting independent review |
| PLC event record ingestion | **Not implemented.** PENDING **P-33** |
| Camera TCP integration | **Not implemented.** PENDING **P-01** to **P-05** |
| Association of PLC event records with Camera results; events without Camera data | **Not implemented.** PENDING **P-34**. In the Fake flow, `NO_READ` is a synthetic event with an empty Barcode and nothing else is treated as ORANGE |
| Operator selection of the active Product for production | **Not implemented as a production function.** The Fake window's Test Context is test scaffolding. Remaining questions: **P-28** |
| Configurable PLC Reject address; any write to a PLC | **Not implemented.** No address setting exists and no PLC is contacted. PENDING **P-15**, **P-16** |
| Signal timing, pulse, reset, feedback, site procedure | **Not decided.** PENDING **P-07**, **P-15**, **P-17**, **P-18**. No timing threshold or automatic expiry is invented |

Not changed and still pending: **P-06**, **P-09** (whitespace only), **P-11**, **P-12**, **P-13**, **P-28** (narrowed), **P-29**, **P-32** (production), the Camera protocol (P-01 to P-05), the PLC items (P-07, P-15 to P-18) and the new **P-33** and **P-34**. Earlier commits are not rewritten.

## 21. Revision 1.5 (2026-10-13)

Owner decisions for increment 1.1F (Product Profiles, Batches and the operator Production Console), confirmed for the Fake MVP. The owner approved the defaults U1 to U8 and, for U1, explicitly chose that the operator must lock the Batch manually before Start Production. The implementation detail is in the [Phase 1.1F contract](SMART_TRACK_V2_PHASE_1_1F_CONTRACT.md) and is not repeated here.

| # | Decision (CONFIRMED) | Where |
|---|---|---|
| U1 | **Lock Batch** freezes the Batch selected in the Windows Console. It does not close, archive, complete or lock a Batch in the database, and causes no scan refusal: scanning, validation, RED / ORANGE / PASS and storage under the selected Batch continue unchanged. The selection cannot be changed while locked. Start Production requires a selected Product, a selected Batch and a manual lock; Start never locks automatically. Unlock is allowed only after Stop Production, by an explicit confirmed action. The lock stays through Stop, a Product change and Start within one run of the application | Section 6.5; P-12 |
| U2 | The Console requires a selected Batch before Start Production. A Console workflow rule: the internal Fake API still accepts an event without a Batch | Section 6.5; P-13 |
| U3 | The Product is fixed during a production session and changed through Stop, select, Start. A Batch may contain several Products. The Console creates or verifies the Batch–Product association before scanning. An event keeps the Product and Batch it was submitted with | Section 6.4; P-28 |
| U4 | After a restart production is not started, no Product or Batch is restored and nothing is locked. Historical Reject requests are never resent; reading warnings never dispatches | Sections 6.4, 7.3 |
| U5 | Profile editing is read-only in a client while it runs production. New limits create a new profile version; historical versions are never changed. The backend decides which version applies; a difference between displayed and applied limits is shown, and the client reinterprets nothing | Section 6.3; P-32 |
| U6 | No login and no roles in the 1.1F Fake MVP. Access control for production stays open | — |
| U7 | Existing technical validation of the Minimum Score and the Expected Count is kept; no threshold range is invented. The Camera Count is not the length of the Barcode text | Sections 3, 6.2; P-04 |
| U8 | A Factory selector, preselected when exactly one Factory exists. Changing the Factory clears or revalidates the Product and Batch context and never bypasses the Batch lock | — |
| G2 | **OWNER APPROVED (Option B):** Create Factory is offered in the Windows Fake-mode UI, in the Product Profiles area, through the existing backend endpoint. An empty Factory list is shown as an empty state with Create Factory; no default Factory is created. After a successful creation the new Factory is selected, as the result of that explicit action. Fake Development/Test configuration only; the configuration API is not offered in Production | — |
| S1 | **OWNER APPROVED: Start Production is blocked while a save of Product limits sent by this Windows client is not settled:** under way, ended without a known outcome, restored as unsettled after a restart, or confirmed but not yet read back from the backend. A save is sent once. Its outcome is CONFIRMED or REFUSED only by the backend's own answer to that request; anything else is UNKNOWN. An unknown outcome is never retried automatically and cannot be lifted by an operator confirmation. Matching limits or a higher version number in the version history are not proof that the save was stored, because another client can save the same limits; their absence is not proof that it will not still arrive. The unsettled save is kept in a durable local record that is written before the request is sent and read at start-up; if it cannot be written the save is not sent, and if it cannot be read every Product is blocked. The record is separate from the production session, which is never restored. **Limitation:** with the existing backend interface an unknown save cannot be established afterwards, so that Product stays blocked on that client; ending that needs backend support for identifying a save request, to be approved separately. The backend alone decides which profile version applies to a scan; the client uses no assumed or cached limit, and the limits on display never go back to an older version of the same Product | Sections 6.3, 6.4 |
| — | **Single client per state folder (P1-4 fix):** only one running client process may own a state folder (a Windows named mutex scoped to its canonical path); a second one is refused before it reads the record. **Unreadable record fails closed (P1-5 fix):** only a confirmed absence in a verified, readable folder counts as "nothing recorded". This is protection per state folder on one computer, not across PCs, Windows users or separately configured folders. Deleting the record by hand is not a supported recovery. An unknown save may stay blocked permanently without backend operation tracking | — |
| — | **Fake MVP client-side engineering rule (approved):** while the Batch selection is locked, the Factory selector is disabled, because a Batch belongs to one Factory. This is a rule of the Fake MVP window, not a verified real-device restriction | — |
| — | **A scan in flight at Stop:** a scan submitted before Stop Production keeps the Product, the Batch and the event ID it was submitted with and finishes its existing flow. A RED result of it completes its normal authorised once-only dispatch. Stop cancels nothing, repeats nothing, causes no additional dispatch and never turns an unknown result into PASS or `NO_READ`. Stop ends the local Windows scanning session only; it sends no command to any equipment | Section 7.3 |

What "Lock Batch" is not: it is not an answer to **P-12**. A Batch still has no open, closed or locked state, and no rule about how many Batches may be in use. No database change is made for it.

Implemented for this revision: the client half of increment 1.1F, in Fake mode only. *(Status corrected in revision 1.6:)* increment 1.1F passed its final Fake end-to-end acceptance, the independent acceptance (PASS WITH NOTES) and the owner's manual acceptance (PASS WITH NOTES), and is committed as `89a64049eec3707531badb4037248666d267209a`. No backend code, endpoint or migration was needed or changed: the existing interface was verified to be sufficient first. Phase 1.1F is Fake-only: FakeCamera and FakePLC, synthetic data, a backend on the same machine, and a configuration that Production refuses.

Not changed and still pending: **P-04**, **P-06**, **P-09** (whitespace only), **P-11**, **P-12**, **P-13** (backend rule), **P-28** (who may select; events with no Product selected), **P-29**, **P-32** (production), the Camera protocol (P-01 to P-05), the PLC items (P-07, P-15 to P-18), **P-33** and **P-34**. Real PLC record ingestion, Camera integration and event pairing are not part of increment 1.1F. Earlier commits are not rewritten.

## 22. Revision 1.6 (2026-10-15)

Owner decisions for increment 1.1G-M1: synthetic Camera `Key=Value` lines, extra Camera fields and the Batch field catalogue, Fake mode only. All six were approved by the owner (D2, D3 and D6 on 2026-10-14 with the M0 design, D4, D13 and D14 on 2026-10-15 with the M1 authorisation). The implementation detail is in the [Phase 1.1G contract](SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md) and is not repeated here. None of them changes a rule of sections 3 to 10: Barcode, Camera Score and Camera Count are evaluated exactly as before, and nothing here is evaluated.

| # | Decision (CONFIRMED) | Where |
|---|---|---|
| D2 | A problem confined to an **extra** Camera field never turns an otherwise valid core scan (OCR, Score, Count) into a FAULT. The core is evaluated by the backend as before and any required RED and its authorised Reject dispatch are kept; the problem becomes a visible "incomplete traceability" issue. A missing, repeated or unreadable core field remains an input fault (section 3) | Section 3 |
| D3 | Extra field names are compared with a locale-independent ASCII case-insensitive identity. A name present more than once is ambiguous: none of its values is used, and every occurrence is recorded as an issue | — |
| D4 | An extra field name matches `^[A-Za-z][A-Za-z0-9_.-]{0,63}$`. Names are not trimmed or otherwise normalised; identity folds A–Z to a–z only (PostgreSQL `COLLATE "C"`). The core mapping OCR → Barcode, Score → Camera Score, Count → Camera Count is unchanged. A Camera field called `Batch` is traceability text only and never replaces the operator-selected Batch | Sections 3, 6.4 |
| D6 | With History OFF no optional scan-level Camera fields, parser issues or (later) fixed-value snapshots are kept. Every mandatory record of section 8.2 is kept exactly as before; the event receipt's fingerprint still binds the extra fields to the event ID. The Console says so for each such scan | Section 8.2 |
| D13 | Raw Camera lines are never stored or logged. Only accepted fields and safe issue metadata (position, a name that passed the rule, a code; never a rejected value) are kept, under D6 | Section 8.4 |
| D14 | Limits: 4096 bytes per frame, with or without a terminator; 32 accepted extra fields; 32 issues; 256 characters per extra value; 64 catalogue entries per Batch per source. A breach is observable and never compromises the core scan | — |

Still pending and not decided by this revision: the real Camera wire format (**P-01** to **P-05**: encoding, CR handling, the empty-OCR form, Score format, whether a value can contain `;`). The synthetic format is developed and tested in M1; compatibility with captured SICK samples is Phase 2 validation. Operator fixed-value fields (M2), the History query with Batch columns and the Excel export (M3) are later milestones of increment 1.1G.

## 23. Revision 1.7 (2026-10-15)

Owner decisions for increment 1.1G-M2: operator fixed-value fields (a name and a text value attached to a Factory, a Product or a Batch) and their per-scan snapshots, Fake mode only. All five were approved by the owner on 2026-10-15 with the M2 authorisation. The implementation detail is in the [Phase 1.1G contract](SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md), section 10. None of them changes a rule of sections 3 to 10: fixed fields are traceability text and never take part in PASS/RED or in a Reject.

| # | Decision (CONFIRMED) |
|---|---|
| D7 | When Factory, Product and Batch define the same logical fixed-field name (locale-independent ASCII case folding), **Batch > Product > Factory**; exactly one effective FIXED value per name. Camera-origin fields are not affected |
| D8 | Camera fields and operator fixed fields are separate namespaces: a Camera `Brand` never overwrites a fixed `Brand` or the reverse; both are kept with History ON; the source is kept in storage, APIs and the display |
| D9 | The Windows Console refuses fixed-field edits while its production session is RUNNING. This is a local rule of that window, not a global lock: authorised changes elsewhere can happen at any time, and each scan records, consistently within its backend transaction, the configuration that applied |
| D10 | Names and values recorded with a scan are never changed by later configuration changes; editing, renaming, disabling or replacing a definition affects later scans only |
| D16 | With History ON, recorded normal scans and recorded `NO_READ` scans include the fixed-field snapshot; FAULT and UNCONFIRMED create no full History snapshot. With History OFF no scan-level snapshot is stored; every mandatory receipt, Barcode key, decision and Reject record is kept (section 8.2) |

The fixed-field configuration itself is operation data and is kept in both History modes.

## 24. Revision 1.8 (2026-10-15)

Owner decisions for increment 1.1G-M3 (History query, Windows History view, Excel export), Fake mode only, approved by the owner on 2026-10-15 with the M3-0 + M3-1 authorisation. Detail in the [Phase 1.1G contract](SMART_TRACK_V2_PHASE_1_1G_CONTRACT.md), section 11. They settle P-22, P-23, P-24 and the revision 1.1 proposals for Product (sections 9 and 10); no rule of sections 3 to 8 changes, and History stays a read of what was recorded: scans recorded while History was OFF are not listed.

| # | Decision (CONFIRMED) |
|---|---|
| D1 | The Production Console keeps its labelled `CAMERA: … \| FIXED: …` text column while a Batch runs. No per-field columns appear or change in the live production grid; per-field columns belong to History and Excel |
| D11 | The Batch filter of History is optional. With a Batch: its CAMERA and FIXED columns, pinned for the whole page sequence. Without a Batch: the core columns and one source-labelled aggregate Fields column (CAMERA and FIXED kept apart), including recorded scans without a Batch; never a union of the columns of every Batch |
| D12 | Excel export: hard limit 100 000 rows; above it an `export_too_large` answer and no file, never a partial one. History and export show the Product from the scan's own record. A Score Threshold is shown only from a genuine scan-time value, never from the Product's current configuration |
| P-22 | UTC throughout. Presentation `yyyy-MM-dd HH:mm:ss.fff` with the time zone in the header, e.g. `Recorded (UTC)`. Ordering and cursors keep the full stored precision |
| P-23 | User text never executes as an Excel formula: text cells only, quote-prefix for formula-like text, exact text kept (leading zeros, decimal scale). An M3-3 requirement |
| P-24 | Excel writer: `openpyxl` in write-only mode, added only when the export milestone needs it; memory and time measured before M3-3 acceptance. No custom ZIP/XML writer |
| R-1.1 | History offers an optional Product filter. It never leaks other records or shows a Product other than the scan's own |
