# Smart Track V2 — MVP Requirements and Revised Roadmap

> Version 1.0 · 2026-10-09 (Asia/Shanghai) · Architecture amendment to `SMART_TRACK_V2_ARCHITECTURE.md` (v1.0) and `SMART_TRACK_V2_ARCHITECTURE_ADDENDUM.md` (v1.0).<br>
> Status: **documentation only.** Independently reviewed with the result PASS WITH NOTES; the review findings are incorporated. Nothing described here is implemented. The repository contains the M0 foundation (baseline commit `492413af12c1d2b03cbcc58457e096cd8317c2cb`) and no scan, batch, camera, PLC, database, history or export functionality.<br>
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

## 2. System context and responsibilities

```mermaid
flowchart LR
    CAM[SICK Camera] -->|"TCP data stream: OCR/Barcode, Camera Score, Camera Count"| WIN
    CAM -.->|"existing independent path: NO_READ physical reject"| PLC
    subgraph WIN[Smart Track V2 on the Windows PC]
        AD[Camera adapter] --> EV[Scan evaluation]
        EV --> DB[(Local PostgreSQL)]
        EV --> RR[Logical Reject request]
        RR --> PA[PLC adapter]
    end
    PA -->|"RED only: Reject request, M420"| PLC[Mitsubishi PLC]
    PLC --> MECH[Positioning, timing, Reject program, mechanics]
```

- **CONFIRMED** — The camera sends scan data to the Windows application. The PLC does **not** provide a separate scan event to Windows, and no PLC-to-Windows Scan Event input is to be implemented.
- **CONFIRMED** — NO_READ physical rejection is handled by an existing Camera/PLC path that does not involve Windows.
- **CONFIRMED** — For RED results, Windows issues a Reject request to the PLC through M420.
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
- **PROPOSED** — `192.168.3.100:8500` is a site value. It belongs in deployment configuration and is never a built-in default in source code or in the committed `appsettings` / `.env.example` files.
- **PROPOSED** — The camera source implements the existing `IScanSource` contract (main document, chapter 18). The scan envelope gains the raw OCR text, the raw Camera Score and the raw Camera Count exactly as received, before any interpretation. `FakeCamera` produces the same envelope from synthetic data and opens no socket.
- **PROPOSED** — Parsing is a pure, separately testable function from received bytes to "one scan envelope", "valid empty OCR" or "parse failure". It is written and tested against synthetic frames in Phase 1; its real frame definition is fixed only after **P-02** and **P-03** are resolved.

## 4. Scan classification

### 4.1 The four exception categories

| Category | Condition | Display | Windows M420 Reject request | Label |
|---|---|---|---|---|
| `DUPLICATE` | The non-empty Barcode has already appeared in the current Batch | RED | Yes | CONFIRMED |
| `LOW_SCORE` | Camera Score is strictly below 30 | RED | Yes | CONFIRMED |
| `COUNT_TOO_SHORT` | Camera Count is below the factory-configured Expected Count | RED | Yes | CONFIRMED |
| `NO_READ` | Barcode is empty | ORANGE | **No** | CONFIRMED |

Boundaries (**CONFIRMED**), stated explicitly so they are tested:

- The Score threshold is fixed at 30 for this MVP. A Camera Score of exactly 30 is not `LOW_SCORE`; a Camera Score below 30 is.
- Camera Count below Expected Count is `COUNT_TOO_SHORT`. Camera Count equal to Expected Count is not a Count shortage. Camera Count above Expected Count is not `COUNT_TOO_SHORT` either.

### 4.2 Combination rules

- **CONFIRMED** — If more than one RED condition applies to the same scan, every applicable reason is stored, the record is displayed in red, and exactly **one** logical PLC Reject request is generated for that scan.
- **CONFIRMED** — `NO_READ`: an empty-Barcode scan record is saved when History is enabled, shown in orange, and Windows does not issue an M420 Reject request for it.
- **CONFIRMED** — `PASS`: a non-empty Barcode passes only when all applicable confirmed checks are satisfied. A missing or invalid Camera Score or Camera Count is never defaulted to PASS.
- Consequence of the two rules above (not a new rule): `NO_READ` is exclusive. An empty-Barcode scan carries no RED reason, because any RED reason would create an M420 request, which is forbidden for NO_READ. The Camera Score and Camera Count received with an empty Barcode are stored as raw values and are not evaluated into reasons.
- **PENDING P-06** — What a non-empty Barcode with a missing or unparseable Camera Score or Camera Count becomes. It is not PASS. It is not one of the four confirmed categories, and this document does not invent a fifth. Whether it produces a Reject request is a safety decision for the owner and PLC engineers. Until decided, the implementation must surface it as an unclassified input fault that is visible to the operator and never green.
- **CONFIRMED** (closes P-08) — A Camera Count *above* Expected Count is not `COUNT_TOO_SHORT`, creates no reason of its own and triggers no M420 request. Any additional restriction on a Barcode belongs to the separate factory-format requirements (**P-11**); no new Reject category or M420 trigger is added for it here.

### 4.3 Worked examples

Expected Count is whatever the factory configured; "ok" means Count ≥ Expected Count (equal or above). "Seen" means the same Barcode key already exists in the current Batch.

| # | Barcode | Camera Score | Camera Count | Seen in current Batch | Result | Stored reasons | Reject requests |
|---|---|---|---|---|---|---|---|
| 1 | A | 90 | ok | No | PASS | — | 0 |
| 2 | A | 30 | equal | No | PASS | — | 0 |
| 3 | A | 20 | ok | No | RED | `LOW_SCORE` | 1 |
| 4 | A | 90 | short | No | RED | `COUNT_TOO_SHORT` | 1 |
| 5 | A | 90 | ok | Yes | RED | `DUPLICATE` | 1 |
| 6 | A | 20 | short | Yes | RED | `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT` | 1 |
| 7 | empty | any | any | n/a | ORANGE | `NO_READ` | 0 |
| 8 | A | missing / invalid | ok | No | not PASS — see **P-06** | pending | pending |
| 9 | (no frame, disconnect, parse failure) | — | — | — | not a scan — device/input fault | — | 0 |
| 10 | A | 90 | above | No | PASS | — | 0 |

## 5. Current-Batch Duplicate policy

This policy is **CONFIRMED** and replaces every earlier "Duplicate scope TBC" statement.

**Every non-empty Barcode participates in Duplicate detection within the current Batch, including Barcodes previously rejected for `LOW_SCORE` or `COUNT_TOO_SHORT`.**

Confirmed example: first scan, Barcode A, Score 20 → `LOW_SCORE`, one Reject request. Second independent scan, Barcode A, Score 90 → `DUPLICATE`, one Reject request.

| Rule | Label |
|---|---|
| Duplicate scope is the current Factory and Batch. | CONFIRMED |
| A new Batch has a separate Duplicate scope. The same Barcode in a different Batch is not a duplicate. | CONFIRMED |
| A non-empty Barcode occupies its key on its first appearance in the Batch, whatever the result of that scan (PASS or RED). | CONFIRMED (follows directly from the policy and its example) |
| `NO_READ` does not occupy a Barcode key. | CONFIRMED |
| A transmission retry of an event is not a new scan and cannot create a duplicate. | CONFIRMED |
| Batch state is durable and protected by a database transaction. | CONFIRMED |
| Raw OCR, Camera Count and rule-version details are preserved. | CONFIRMED |
| Barcode normalization follows explicit factory-specific rules. | CONFIRMED |
| The normalization rules themselves (case, whitespace, control characters, leading zeros, length). | PENDING **P-09** |

Design consequences:

- **PROPOSED** — Retries are told apart from new scans by the source event identifier already defined in the main document (chapter 20.1): a new observation gets a new identifier, a retry reuses it. The Duplicate store records which event occupied each key, so a retry of that same event returns its original result instead of being reported as a duplicate of itself. This must hold with History OFF as well.
- **PROPOSED** — Because the scope is now confirmed, the concurrency guard can be a uniqueness guarantee on *(Factory, Batch, normalized Barcode key)* in the Batch Duplicate store, taken in the same transaction that records the scan result and the Reject request. Two simultaneous independent scans of the same Barcode must yield exactly one "first" and one `DUPLICATE`. This is not a global `UNIQUE(barcode)`: the main document's rule against a global Barcode uniqueness constraint still stands. In-process locks are not an acceptable substitute.
- **PROPOSED** — Duplicate comparison uses the normalized key; the raw OCR text is stored unchanged next to it. Until **P-09** is resolved the only normalization used is identity (exact string match), recorded with an explicit rule version, and never silently extended with trimming or case folding.
- **PROPOSED** — Durable means the Duplicate scope survives an application restart, a backend restart and a PC reboot in the middle of a Batch.

**Onsite regression case `STV2-SITE-BUG-001` (CONFIRMED as a required test).** Reported onsite: two independent scans of the same Barcode in the same Batch were not detected as duplicates. The MVP must carry a permanent regression test with this identifier: two scans with different event identifiers, same Factory, same Batch, same Barcode → the second is `DUPLICATE` with exactly one Reject request. The required variants are listed in section 14.

## 6. Factory Barcode Profile and Batch lifecycle

| Item | Statement | Label |
|---|---|---|
| Factory Barcode Profile | Per-Factory, versioned configuration holding at least the Expected Count and the normalization rules. The version in force is stored with each evaluated scan. | DECISION (Phase 1 scope); contents PROPOSED |
| Score threshold | Fixed at 30 for this MVP, strict "below". It is not a Factory Barcode Profile setting and is not configurable per Factory. Per-Factory configurability may be reconsidered later as a separate feature. | CONFIRMED (closes P-10) |
| Expected Count | Configured per Factory in the profile. | CONFIRMED |
| Barcode format | Factory-specific. | CONFIRMED |
| Further factory-specific format rules (length, pattern, character set, any limit on a Camera Count above Expected Count) | None confirmed. No additional category or M420 trigger is defined for them. | PENDING **P-11** |
| Batch | Unit of Duplicate scope within a Factory. Has a durable lifecycle. | CONFIRMED |
| Who creates or names a Batch, how it is opened and closed, whether a closed Batch can be reopened, whether one Factory can have more than one open Batch | Not stated. | PENDING **P-12** |
| What happens to a scan that arrives when no Batch is open | Not stated. It must not be silently attached to the previous Batch or silently passed. | PENDING **P-13** |
| How "Factory" relates to the `customers` / `lines` / `machines` scope of the main document | Not stated. Phase 1 uses Factory and Batch as the scope keys; the mapping to the Customer model is settled before Phase 2 authentication work. | PENDING **P-14** |

## 7. PLC Reject request boundary

### 7.1 Responsibilities

| Windows (Smart Track V2) | PLC engineers |
|---|---|
| Evaluating valid scan data | Product positioning and timing |
| Creating a single logical Reject request for RED conditions | Internal Reject program |
| Sending the request through an approved PLC adapter | Mechanical operation |
| Recording request and dispatch states | |

All four Windows responsibilities and all three PLC-engineer responsibilities are **CONFIRMED**.

### 7.2 Known configuration and limits

| Item | Statement | Label |
|---|---|---|
| PLC access | Mitsubishi MX Component, Logical Station 1 | CONFIRMED |
| Reject trigger | M420 | CONFIRMED |
| What Windows writes to M420 (ON only, pulse, value), who resets it, pulse width, handshake or busy bit | Not stated. **Must not be invented.** | PENDING **P-15** |
| How the PLC associates a request with a physical product, and the time budget from scan to M420 | Owned by PLC engineers; the budget Windows must meet is not stated. | PENDING **P-07** |
| MX Component version, bitness and its compatibility with the .NET 10 client process | Not verified. | PENDING **P-16** |
| Any feedback from PLC to Windows that a product was actually rejected | None known. | PENDING **P-17** |

### 7.3 Rules

- **CONFIRMED** — One logical Reject request per RED scan, however many RED reasons apply.
- **CONFIRMED** — No Reject request for `NO_READ` and none for PASS.
- **CONFIRMED** — A successful driver call does not prove mechanical rejection. No state, label, log line or export column may say or imply that the product was rejected.
- **CONFIRMED** — An uncertain PLC request is never resent automatically. A stale Reject request is never sent automatically.
- **CONFIRMED** — No PLC-to-Windows Scan Event input.
- **CONFIRMED** — A Reject request must be durably committed to the local database before FakePLC or the real PLC adapter may be invoked (section 7.4).
- **PROPOSED** — A Reject request is identified by the scan event that caused it, so a transmission retry of that event can never create a second request.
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
2. Evaluate the current Factory and Batch rules.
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
- **DECISION** — Real-time Duplicate detection must never depend on a cloud service, in any phase.
- **PROPOSED** — Storage is described as logical stores. Tables, columns and migrations are decided in the Phase 1 schema review, not here.

| Logical store | Content | Written when |
|---|---|---|
| Factory, Factory Barcode Profile versions | Section 6 | Always |
| Batch | Batch identity and lifecycle state | Always |
| **Batch Duplicate store** | One entry per non-empty Barcode key per Batch: Factory, Batch, normalized key, the event that occupied it, when, and the rule version used | **Always — History ON and OFF** |
| **Reject request records** | One per RED scan: causing event, Batch, reasons, state, state timestamps | **Always — History ON and OFF** |
| Operational safety and audit records | History switch changes, Batch lifecycle changes, profile changes, device and dispatch faults | **Always — History ON and OFF** |
| **Scan History** | Full, user-queryable record of every scan: PASS and all four categories, raw OCR, Camera Score, Camera Count, Expected Count, reasons, rule version, link to the Reject request | **History ON only** |

The Batch Duplicate store is logically separate from Scan History. Duplicate detection never reads Scan History, so it behaves identically in both modes.

### 8.2 The History switch

A configurable History switch is a **DECISION** for the MVP.

| | History ON | History OFF |
|---|---|---|
| Full scan history written | Yes: PASS, `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT`, `NO_READ` | **No new entries** |
| Queries, filters, Excel export | Available | Available for what was recorded while ON; scans made while OFF never appear |
| Duplicate detection in the current Batch | Active | **Active, unchanged** |
| Batch Duplicate store written | Yes | Yes |
| Reject request created, dispatched and its state recorded | Yes | Yes |
| Operational safety and audit records | Yes | Yes |
| Empty-Barcode (`NO_READ`) scan record | Saved | Not saved (no History entry; it occupies no key and creates no Reject request, so nothing durable remains) |

Rules (all **CONFIRMED** unless marked):

- Changing the switch never erases existing history automatically.
- Changing the switch never clears, closes or resets the current Batch. The Duplicate scope continues across the change in both directions.
- History OFF does not disable Duplicate detection, Reject requests or their state records.
- **PROPOSED** — Scans made while History was OFF are not back-filled when it is switched ON again. The export for that period is simply empty of them.
- **PROPOSED** — Every change of the switch is itself recorded (old value, new value, time, and the actor once authentication exists in Phase 2; before that, the installation).
- **PROPOSED** — The live UI still shows each scan result as it happens in both modes; History OFF affects what is stored and later queryable, not the operator's immediate feedback.

### 8.3 What the user must be told

The product must state this plainly wherever the switch is offered (**CONFIRMED** requirement; wording **PROPOSED**):

> **History OFF does not mean "nothing is stored".** While History is OFF the system still stores, for the current Batch: each scanned Barcode (as a duplicate-detection key, with the time it was first seen), every Reject request with its reasons and dispatch state, and operational records such as this switch change. It does not store the full scan record, so scans made while History is OFF cannot be searched, filtered or exported to Excel later, and PASS and NO_READ scans from that period leave no queryable record.

### 8.4 Audit and retention boundaries

| Data | Boundary | Label |
|---|---|---|
| Existing Scan History | Never deleted by the switch, by a Batch change or by any automatic job in the MVP. | CONFIRMED / DECISION |
| Batch Duplicate store | Kept at least for as long as its Batch is open. | CONFIRMED (needed for the policy) |
| Batch Duplicate store after the Batch is closed | Retention period not stated. | PENDING **P-19** |
| Reject request and operational records | Retention period not stated. Proposed: retained like audit records, not user-deletable. | PENDING **P-19** |
| Actor attribution | The internal MVP has no authentication, so records cannot name a person. They are attributed to the installation. Named attribution arrives with Phase 2 and is mandatory before customer production. | DECISION |
| Technical logs | Unchanged from M0: diagnostic, rotatable, never a data source, never containing raw Barcode values. | CONFIRMED (M0) |

The main document's statement "SQL history is permanent" now reads: **history that was recorded is kept**; whether a scan is recorded in full depends on the History switch at the time of the scan.

## 9. History query and UI status

- **DECISION** — Phase 1 includes a History query over Scan History with filters by date range, Batch, Barcode and status / exception reason.
- **CONFIRMED** — Colour rules, used identically in the live scan view, the History view and the Excel export:

| Result | Styling |
|---|---|
| RED: `DUPLICATE`, `LOW_SCORE`, `COUNT_TOO_SHORT` (the Windows M420 Reject cases) | Red |
| `NO_READ` | Orange |
| PASS | Normal styling |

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
| 7 | Expected Count | The value in force when the scan was evaluated |
| 8 | Validation Status | Text: `PASS`, `REJECT` (any RED reason) or `NO_READ`. Label wording **PROPOSED** |
| 9 | Exception Reasons | Text, all applicable reasons, e.g. `DUPLICATE; LOW_SCORE` |
| 10 | Reject Request Status | Text state from section 7.3; empty when no request exists |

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

- Factory Barcode Profile
- Batch lifecycle and persistence
- Local PostgreSQL foundation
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
- Optional cloud API connection and local-to-cloud data sync
- Cloud credentials, connectivity tests and failure recovery

**Production gates.** Authentication, permissions and customer licensing remain **mandatory before any customer production deployment**. Deferring them to Phase 2 changes their order, not their necessity; their design in the main document (chapters 13–15) and in the addendum (chapters 2–4) remains the reference. Cloud services must not become a required dependency for real-time local Duplicate detection.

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
| D3 | Duplicate scope, action and normalization were TBC; only `UnconfiguredPolicy` and a test-only policy were planned | Scope **confirmed**: current Factory and Batch. Action confirmed: RED and one Reject request. Normalization: factory-specific, rules still pending | Requirement resolved |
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

## 13. What this document overrides

Main document `SMART_TRACK_V2_ARCHITECTURE.md`:

| Chapter | Earlier statement | Now |
|---|---|---|
| 1, 4 | Flow "Scan → Validation → Duplicate → SQL → History → CSV"; Duplicate rules TBC; permanent history of every scan | Sections 4, 5, 8 and 10 here |
| 5 | Business TBC list: Duplicate scope/action, CSV format | Duplicate scope and action resolved (section 5). T05–T11 partly answered by section 3; the rest is P-01 to P-05 |
| 9, 12 | Diagram and endpoint list with CSV export and authenticated access as Phase 1 | Export is Excel; authentication is Phase 2 |
| 13–15 | Authentication, permissions and user management as Phase 1 steps | Design kept as the Phase 2 reference; schedule per section 11 |
| 16.3 | `validation_status` Valid/Invalid; `duplicate_status` incl. Undetermined; `processing_status` incl. PendingPolicy; nullable `batch_reference`; "no History table" | Status model follows section 4; Batch is a first-class entity; stores follow section 8.1. Concrete schema is a Phase 1 review item |
| 18–19 | Scan envelope with `raw_value` only; Fake scanner | Envelope also carries raw Camera Score and Camera Count; FakeCamera (section 3) |
| 20 | Pipeline ends at CSV; "Phase 1 sends no device command"; Invalid events for empty values | Empty Barcode is `NO_READ` (section 4); RED creates a Reject request (section 7) |
| 21 | Four candidate scopes all TBC; `UnconfiguredPolicy` / `TestDuplicatePolicy`; "do not use a unique index as the duplicate service" | Section 5. The confirmed Batch scope permits a scoped uniqueness guard; still no global Barcode uniqueness |
| 22 | BarcodeRecord as the policy-approved tracking record | Whether BarcodeRecord is still needed beside the Batch Duplicate store is a Phase 1 schema review item (**P-26**) |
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

Not overridden: the technology stack, the client/backend/database layering, the M0 configuration and logging behaviour, the licence, permission and identity *designs*, the deployment-topology analysis, and the whole V1 review.

## 14. Required acceptance cases for the MVP

These are requirements for future tests. None has been written or run. All use fakes and synthetic data.

| ID | Case | Expected |
|---|---|---|
| `STV2-SITE-BUG-001` | Two independent scans (different event identifiers), same Factory, same Batch, same Barcode | First per its own checks; second `DUPLICATE`; exactly one Reject request for the second |
| `STV2-SITE-BUG-001-a` | Same, with History OFF for both scans | Same result |
| `STV2-SITE-BUG-001-b` | Same, with the application and backend restarted between the scans | Same result |
| `STV2-SITE-BUG-001-c` | Same, first scan `LOW_SCORE` (Score 20), second Score 90 | First `LOW_SCORE` + one request; second `DUPLICATE` + one request |
| `STV2-SITE-BUG-001-d` | Same, the two scans submitted concurrently | Exactly one first and one `DUPLICATE` |
| `STV2-SITE-BUG-001-e` | Same, History switched between the two scans (both directions) | Same result; Batch not cleared |
| DUP-NEWBATCH | Same Barcode in two different Batches | Not a duplicate |
| DUP-RETRY | The same event transmitted twice | One scan, one result, at most one Reject request, not a duplicate of itself; holds with History OFF |
| DUP-NOREAD | Several empty-Barcode scans in one Batch | Each `NO_READ`; none `DUPLICATE`; no key occupied |
| RULE-BOUNDARY | Score 30; Count equal to Expected Count | PASS |
| RULE-COUNT-ABOVE | Count above Expected Count, Score 30 or more, Barcode not seen | PASS; not `COUNT_TOO_SHORT`; no Reject request |
| RULE-MULTI | Duplicate + low score + short count in one scan | Three reasons stored, red, one Reject request |
| RULE-MISSING | Non-empty Barcode with missing or invalid Score or Count | Never PASS (final treatment per **P-06**) |
| NOREAD-NOREJECT | Empty Barcode | Orange, History entry when ON, **no** Reject request |
| INPUT-FAULT | Disconnect, missing frame, parse failure | Not recorded as `NO_READ`, not a scan, visible as a fault |
| DB-COMMIT-FAIL | A RED scan whose database transaction fails | A failed database transaction must produce zero FakePLC calls. Not reported as dispatched; explicit failure state visible |
| PLC-ONE | RED scan with FakePLC success | One request, `DISPATCHED`; no wording implying physical rejection |
| PLC-UNCERTAIN | FakePLC times out | `UNCERTAIN`; no automatic resend |
| PLC-STALE | Dispatch delayed beyond the budget | `EXPIRED`; not sent |
| HIST-OFF | History OFF, then query and export | Earlier history intact; scans made while OFF absent; Duplicate detection and Reject requests unaffected |
| XLSX-COLOUR | Export with all result types | Red / orange / normal rows, and text status present in every row |
| XLSX-INJECT | Barcodes beginning with `=`, `+`, `-`, `@`, tab, CR | Stored as text; nothing evaluated on open; leading zeros kept |
| NO-CLOUD | Network to anything but the local machine unavailable | Scanning, Duplicate detection, Reject request flow, History and export all work |

## 15. Remaining TBD register

Closed items keep their ID so earlier references stay valid.

| ID | Open item | Owner | Needed before |
|---|---|---|---|
| P-01 | Which device owns `192.168.3.100:8500` and which side opens the TCP connection | Site / camera engineer | Real Camera integration (Phase 2); FakeCamera is not blocked |
| P-02 | Stream framing: field order, separators, terminator, encoding, results per message | Camera engineer; captured samples | Final parser; synthetic parser tests are not blocked |
| P-03 | Wire representation of a valid empty OCR result | Camera engineer | Final parser |
| P-04 | Camera Score range and numeric type; exact meaning of Camera Count; underlying metric of Camera Score | Camera engineer / SICK configuration | Final parser; renaming "Camera Score" |
| P-05 | Connection lifetime, reconnect behaviour, any expected reply | Camera engineer | Real Camera integration |
| P-06 | Classification and reject behaviour for a non-empty Barcode with missing or invalid Score or Count | Owner + PLC engineers | Phase 1 validation increment |
| P-07 | Time budget from scan to M420, and how the PLC ties a request to a product | PLC engineers | Real PLC integration; stale threshold |
| ~~P-08~~ | **Closed 2026-10-09.** A Camera Count above Expected Count is not `COUNT_TOO_SHORT` and triggers no Reject request (section 4). Any further restriction is a factory-format rule under P-11 | — | — |
| P-09 | Factory-specific normalization rules | Owner / factory | Before any real Barcode data; identity rule until then |
| ~~P-10~~ | **Closed 2026-10-09.** The Score threshold is fixed at 30 for this MVP and is not configurable per Factory (section 6). Configurability may be reconsidered as a separate future feature | — | — |
| P-11 | Any further factory-specific format rules | Owner / factory | Factory Barcode Profile increment |
| P-12 | Batch identity, open/close/reopen rules, number of open Batches per Factory | Owner / factory | Batch lifecycle increment |
| P-13 | Handling of a scan when no Batch is open | Owner | Batch lifecycle increment |
| P-14 | Mapping of Factory to the Customer / Line / Machine model | Owner | Phase 2 authentication and licensing work |
| P-15 | M420 write semantics: value, pulse, reset owner, handshake | PLC engineers | Real PLC integration |
| P-16 | MX Component version, bitness, compatibility with the .NET 10 client | PLC engineers / developer, on a test bench | Real PLC integration |
| P-17 | Whether any physical-reject feedback exists | PLC engineers | Real PLC integration; wording of statuses |
| P-18 | Site procedure when a Reject request fails, is uncertain or expires | Owner / site safety | Real PLC integration |
| P-19 | Retention of the Batch Duplicate store after Batch close, and of Reject request and operational records | Owner | Phase 1 storage increment |
| P-20 | Exact colours and on-screen label wording | Owner | UI increment |
| P-21 | Whether CSV export is still needed by anyone | Owner | Not blocking |
| P-22 | Timestamp time zone and format in UI and export | Owner | History / export increment |
| P-23 | Extra neutralising prefix for formula-like text in exports | Owner | Export increment |
| P-24 | `.xlsx` writer library | Developer, reviewed | Export increment |
| P-25 | M0 reserves `SMARTTRACK_SCAN_AUTH_MODE=operator_session` as the only supported value, but the internal MVP has no operator session. How the MVP expresses "no authentication, internal only" in configuration is undecided and is a separate implementation task; no configuration is changed by this document. The future design must provide an explicit safe internal testing mode: Development/Test only; loopback-only backend access; FakeCamera and FakePLC only; no real device control; rejected by Production configuration; existing M0 fail-closed behaviour intact | Developer, reviewed | Required decision before the first end-to-end scan submission |
| P-26 | Whether `barcode_records` remains beside the Batch Duplicate store | Developer, reviewed | Phase 1 schema review |
| P-27 | Whether evaluation staying in the backend (section 2) meets the reject timing once **P-07** is known | Developer + PLC engineers | Real PLC integration |

Still open from the earlier documents and unaffected by this amendment: T01–T04, T12–T13 (V1 site baseline and Print), the non-Duplicate items of the main document's chapter 34, and the addendum's L01–L05, I01–I04 and D01–D04, with deadlines read per section 13.

## 16. Boundaries of this amendment

- Documentation only. No application source, test, configuration, project or dependency file was changed.
- No database model, migration, API route, UI screen, Camera adapter or PLC adapter was created.
- No real industrial equipment was contacted; no customer production data was accessed.
- The M0 baseline commit is unchanged. Nothing was committed, amended, reset or pushed.
- This document does not authorise the start of Phase 1 coding. That needs its own approval after independent review.
