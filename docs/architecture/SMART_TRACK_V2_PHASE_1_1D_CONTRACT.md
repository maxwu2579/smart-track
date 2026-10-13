# Smart Track V2 — Phase 1.1D Implementation Contract: Global Barcode Store and Minimal Event Receipts

> 2026-10-13 (Asia/Shanghai) · Implementation contract linked from the [MVP Requirements](SMART_TRACK_V2_MVP_REQUIREMENTS.md) (revision 1.2, section 18).<br>
> The MVP Requirements stay authoritative for business rules. This document states how increment 1.1D implements sections 5 and 8 of that document, and where 1.1D stops. Where the two disagree, the MVP Requirements win.<br>
> Labels have the meaning given in section 1 of the MVP Requirements: **CONFIRMED** (owner decision), **PROPOSED** (engineering choice, open to review), **PENDING** (undecided; not assumed).

## 1. Scope of increment 1.1D

1.1D is the persistence component that answers two questions for one scan observation, atomically and durably:

- has this **source event** been recorded before (idempotency), and
- is its **Barcode** the first occurrence in this database or a duplicate (global uniqueness).

It handles only a **complete, valid, synthetic scan observation with an explicitly supplied usable Product context**. It is not the scan-processing engine. A 1.1D result says nothing about PASS, RED, `LOW_SCORE`, `COUNT_TOO_SHORT`, format validity or Reject: none of that is evaluated, stored or reported in this increment.

## 2. Owner decisions recorded on 2026-10-13 (CONFIRMED)

| # | Decision |
|---|---|
| D1 | History OFF does not disable global Duplicate detection and does not stop Minimal Event Receipts from being written. Both stores are kept in both History modes. |
| D2 | Event Receipts have no automatic expiry and no automatic deletion in the MVP. |
| D3 | The maximum Barcode length is 256 Unicode characters. The Barcode is kept as received: no trimming, no case conversion, no Unicode normalization. Comparison is exact, so case, spaces, leading zeros and the Unicode representation all distinguish two Barcodes. |
| D4 | No additional `BarcodeRecord` table. The only stores of this increment are one Global Barcode Store and one Minimal Event Receipt Store. (Closes P-26.) |
| D5 | The same `source_event_id` sent again with the same content returns the original committed result and is not `DUPLICATE`. The same `source_event_id` with different meaningful content is rejected as an idempotency conflict. |
| D6 | P-25: a strictly Development/Test-only, loopback-protected, Fake-only internal mode may be implemented. Production must reject this unauthenticated mode. |

Carried over unchanged from section 5.1 of the MVP Requirements (CONFIRMED): one uniqueness scope for all Products, Batches and Factories sharing the customer's authoritative database; the first complete valid scan of a non-empty Barcode with a usable Product context occupies the key even when `LOW_SCORE` or `COUNT_TOO_SHORT` applies; a later independent scan of it is `DUPLICATE`; `NO_READ` and communication/input faults occupy no key.

## 3. Engineering interpretations (PROPOSED)

| # | Interpretation | Reason |
|---|---|---|
| E1 | "256 Unicode characters" is counted in **Unicode code points** (scalar values). Not UTF-8 bytes, not UTF-16 code units, not grapheme clusters. | The only count that Python (`len`), PostgreSQL (`char_length` in a UTF-8 database) and C# (`EnumerateRunes`) can all produce identically. A character outside the Basic Multilingual Plane counts as 1; a base letter followed by a combining mark counts as 2. |
| E2 | `source_event_id` is a UUID, unique in the whole database. | Main architecture document, chapter 20.1 and the data dictionary; MVP Requirements section 5.2. |
| E3 | Two technical refusals, because the value cannot be stored as text at all: a Barcode containing U+0000, or a lone UTF-16 surrogate. The request is rejected; nothing is written. | PostgreSQL `text` cannot hold U+0000; a lone surrogate is not a Unicode scalar value and has no UTF-8 form. Every other character, control characters included, is accepted and kept exactly. |
| E4 | The database must use UTF-8 server encoding. Revision `0004` refuses to run otherwise. | E1 relies on `char_length` counting code points. |
| E5 | The key column uses the byte-order collation `"C"` explicitly. | Equality is then byte-for-byte whatever the database's default collation is; the exact-string rule does not depend on an unverified default. |
| E6 | The Barcode store carries no key-rule-version column. | There is exactly one rule (exact string). A migration that ever introduces a second rule adds the column and back-fills it; until then the column would hold one constant. This narrows the PROPOSED text of section 5.2 of the MVP Requirements. |

## 4. Stores (revision `0004`)

### 4.1 Global Barcode Store — table `global_barcodes`

| Column | Meaning |
|---|---|
| `barcode` (primary key, `text COLLATE "C"`, 1–256 code points) | The key, exactly as received. |
| `first_source_event_id` (unique, references `event_receipts`) | The event whose transaction occupied the key. |
| `created_at` | When the key was occupied. |

- **Ownership.** A key belongs to the database, not to a Factory, Product or Batch. Those are found through the receipt of the first event.
- **Lifetime.** Permanent in the MVP. Nothing in the application updates or deletes a row: not a Batch change, not History OFF, not a restart, not a profile change. No release procedure exists (P-31).
- **One key per event.** An event can occupy at most one key (`first_source_event_id` is unique).

### 4.2 Minimal Event Receipt Store — table `event_receipts`

| Column | Meaning |
|---|---|
| `source_event_id` (primary key, UUID) | Identity of one independent scan observation. |
| `fingerprint_version`, `fingerprint` | Version of the fingerprint rule and the SHA-256 digest of the event's meaningful content (section 5). |
| `product_id`, `profile_version_id`, `batch_id` (optional) | References for later reconciliation: the Product context supplied, the profile version in force for that Product when the event was recorded, and the Batch if one was supplied. |
| `barcode_claim` | The outcome snapshot: `FIRST_OCCURRENCE`, `DUPLICATE` or `NOT_APPLICABLE` (empty OCR; no key involved). |
| `created_at` | When the receipt was committed. |

- **Minimal.** A receipt does not hold the Barcode text, the Camera Score or the Camera Count. It is not Scan History and is not searchable by Barcode. The Barcode of a first occurrence is found from `global_barcodes`; the Barcode of a duplicate is not stored anywhere by 1.1D.
- **One timestamp.** A receipt is written complete, in the same transaction as the Barcode claim. There is no "started but not completed" state to time, so there is no separate completion timestamp.
- **Lifetime.** Permanent in the MVP: no TTL, no clean-up job, no deletion (D2). Nothing updates a receipt after its transaction commits.
- **History OFF.** Receipts and keys are written identically with History ON and OFF (D1). 1.1D contains no History switch and no code path that reads one; when the switch is built it must not reach these two tables.

## 5. Event fingerprint, replay and conflict

**Fingerprint, version 1.** SHA-256 over a canonical JSON object with these fields, sorted by name, ASCII-escaped:

| Field | Canonical form |
|---|---|
| `product_id` | lower-case UUID text |
| `batch_id` | lower-case UUID text, or `null` |
| `barcode` | the string exactly as received |
| `camera_score` | plain decimal notation of its numeric value (`30`, `30.0` and `3E+1` are the same measurement and give `30`) |
| `camera_count` | integer |

Not part of the fingerprint: the `source_event_id` itself (it is the lookup key), and anything about transport or the server (correlation ID, receive time, retry count, the profile version the server resolved). The fingerprint is computed by the backend only; no client computes or sends one.

**Behaviour** for a submitted observation:

| Situation | Result |
|---|---|
| `source_event_id` not seen before | A receipt is written. Non-empty Barcode not yet a key → the key is written, `FIRST_OCCURRENCE`. Non-empty Barcode already a key → `DUPLICATE`, key store unchanged. Empty Barcode → `NOT_APPLICABLE`, key store untouched. |
| Same `source_event_id`, same fingerprint | The stored receipt is returned unchanged, marked as a replay. Nothing is written. A replay of a first occurrence is `FIRST_OCCURRENCE` again, never `DUPLICATE`. |
| Same `source_event_id`, different fingerprint (or a different fingerprint version) | Idempotency conflict (`409`, `idempotency_conflict`). Nothing is written: no key is claimed and the stored receipt is not changed. |

A replay returns what was stored. It does not look at the Product's current profile, so a profile version added after the original event changes nothing about that event's result.

## 6. Transaction and concurrency contract

One observation is one database transaction (`Database.transaction()` of Phase 1.1A, default `READ COMMITTED`):

1. Read: is there a receipt for this `source_event_id`? If so, replay or conflict (section 5); nothing is written.
2. Resolve the Product context (section 7). If it is not usable, stop; nothing is written.
3. `INSERT` the receipt with `ON CONFLICT (source_event_id) DO NOTHING`. If the row was not inserted, another transaction committed the same ID in the meantime: go to step 1's replay-or-conflict outcome.
4. For a non-empty Barcode, `INSERT` the key with `ON CONFLICT (barcode) DO NOTHING`. Inserted → `FIRST_OCCURRENCE`; not inserted → `DUPLICATE`. The claim is recorded on the receipt.
5. `COMMIT`.

Consequences:

- **The constraints decide, not a prior query.** Step 1 is a shortcut for the common replay; the primary keys of the two tables are what guarantee uniqueness. There is no in-process lock.
- **Atomic.** The receipt and the key are written in the same transaction. There is no earlier, separate commit of a Barcode claim.
- **Concurrent first observations.** Transactions with different event IDs and the same new Barcode: the second waits on the first's uncommitted key. If the first commits, the second becomes `DUPLICATE`. If the first rolls back, the second becomes `FIRST_OCCURRENCE`. Exactly one first occurrence; no error for the others.
- **Concurrent submissions of the same event.** The second waits on the first's uncommitted receipt, then replays it (or conflicts, if its content differs).
- **Rollback.** A transaction that fails or is rolled back leaves no receipt and no key.
- **Extension point for 1.1E.** The claim is a function that works inside a transaction opened by its caller. 1.1E adds the scan decision and the Reject Request to that same transaction (MVP Requirements, section 7.4); it must not commit the claim separately.

**Outcomes the caller can see:**

| Outcome | Meaning | What to do |
|---|---|---|
| Result returned | `COMMIT` acknowledged. Durable. | — |
| Known failure (validation, unusable context, conflict, database unavailable, transaction failed) | Nothing was saved for this attempt. | Correct the request, or send the same event again later. |
| Commit outcome unknown | `COMMIT` was sent and no answer came back. The receipt and key may or may not exist. | **Not** a failure. Send the same event again with the same `source_event_id` and the same content: the answer is then the original result, whether the first attempt committed or not. |

After an unknown commit outcome the backend itself looks the receipt up once by `source_event_id`. If it is found, the committed result is returned. If it is not found, or the lookup fails, the outcome stays **unknown**: not finding the receipt at that moment does not prove that the original transaction did not commit. The answer is never converted into "not saved", and a new event ID must never be generated for the same observation.

## 7. Product context in 1.1D

- The observation names its Product explicitly. This is test scaffolding (MVP Requirements, section 6.4); it does not answer **P-28**.
- 1.1D treats the context as usable when the Product exists and has a profile version in force. The receipt records that version; 1.1D does not evaluate anything with it.
- A Batch is optional, because whether a scan needs an open Batch is undecided (**P-12**, **P-13**). If one is named it must exist and belong to the Product's Factory. The Batch/Product association is not checked: whether it restricts scanning is undecided (**P-12**).
- If the Product does not exist, or has no profile version, the component **refuses the request and writes nothing**. This is the Fake-only component declining input outside its scope. It is not the business outcome for a scan without a usable Product context, which stays **PENDING P-29**: no status, key occupation, Reject or recovery rule is implied.

## 8. Barcode text in 1.1D

| Input | Treatment | Label |
|---|---|---|
| Zero-length string | Valid empty OCR. Receipt with `NOT_APPLICABLE`; no key. | CONFIRMED (`NO_READ` occupies no key) |
| 1–256 code points, at least one of them not whitespace | Occupies or matches a key, exactly as received. | CONFIRMED |
| More than 256 code points | Request rejected; nothing written. | CONFIRMED (D3) |
| Non-empty and consisting only of whitespace | Request **rejected as not yet classified**; nothing written. Whether it is empty OCR or a Barcode is **PENDING P-09**. Refusing writes no permanent key that a later decision could contradict. "Whitespace" here is the Unicode definition used by Python `str.isspace`. | Holding position; PENDING **P-09** |
| Contains U+0000 or a lone surrogate | Request rejected; nothing written (E3). | PROPOSED |

Leading, trailing and inner spaces of an otherwise non-blank Barcode are part of the key (D3).

## 9. Internal Fake-only mode (P-25)

| Protection | How |
|---|---|
| Off by default | New setting `SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED`, default `false`. The routes are not mounted unless it is `true`. |
| Rejected by Production | With `SMARTTRACK_ENVIRONMENT=production` the setting set to `true` is a configuration error: the backend does not start. Independently, the router is never mounted in production. |
| Loopback only | Every route requires a loopback connection at both ends (the Phase 1.1B check), and Development/Test refuse a non-loopback bind address. |
| No header trust | `Host`, `X-Forwarded-For`, `Forwarded` and `X-Real-IP` are never consulted; proxy headers stay disabled. |
| Explicit path | `/api/v1/internal/fake/…`. Not the future scan-submission API. |

The limitation documented in the README still applies: these unauthenticated endpoints must not be exposed through a local proxy, tunnel or port forward, which would make a remote caller look local. The mode must only be pointed at a development or test database: every key it occupies is permanent (P-31).

Endpoints:

| Method and path | Purpose |
|---|---|
| `POST /api/v1/internal/fake/scan-observations` | Record one synthetic observation. `201` when recorded, `200` when replayed. |
| `GET /api/v1/internal/fake/scan-observations/{source_event_id}` | Read a receipt. `404` means "not found now", not "never committed" (section 6). |

## 10. Boundary between 1.1D and 1.1E

| 1.1D (this increment) | 1.1E and later |
|---|---|
| Receipt and key stores; claim, replay, conflict; atomic transaction | Scan decision (Score, Count, Duplicate reasons) evaluated with the recorded profile version |
| Fingerprint of the supplied content | Reject Request record, committed in the same transaction as the claim |
| Fake-only internal endpoint | FakePLC dispatch after commit; `NO_READ` handling; scan result contract for the client |
| — | History switch and Scan History; Batch lifecycle; Product context resolution (P-28); missing-context policy (P-29) |

## 11. Acceptance cases covered by 1.1D

At the level of the claim only (first occurrence or duplicate). The Reject-request and status parts of the same cases in section 14 of the MVP Requirements belong to later increments.

| Case | Covered as |
|---|---|
| `STV2-SITE-BUG-001`, `-b`, `-d` | Two events, same Batch, same Barcode → second `DUPLICATE`; after a restart (new connection pool); submitted concurrently |
| `STV2-SITE-BUG-001-c`, DUP-REJECTED-FIRST | First event with a Score or Count below the Product's limits still occupies the key; the later event is `DUPLICATE` |
| DUP-PRODUCT, DUP-NEWBATCH, DUP-FACTORY, DUP-PROFILE-INDEPENDENT | Same Barcode under another Product, Batch, Factory |
| DUP-RETRY | Replay of a first occurrence and of a duplicate; after a restart; key entry unchanged |
| DUP-CONCURRENT, DUP-CONCURRENT-ROLLBACK | Real concurrent transactions on PostgreSQL |
| DUP-EXACT | Case, leading zeros, spaces, Unicode representation |
| DUP-NOREAD | Empty OCR occupies no key, repeatedly |
| DUP-NO-REUSE, DUP-HISTORY-OFF, `STV2-SITE-BUG-001-a`/`-e` | Structural: no code path updates or deletes either store, and none depends on a History setting. The switch itself does not exist yet; these cases must be re-run when it does |
| DB-COMMIT-FAIL (store part) | A failed transaction leaves no receipt and no key |
| New: IDEM-CONFLICT | Same event ID with a changed Barcode, Product, Batch, Score or Count → conflict; nothing written |
| New: COMMIT-UNKNOWN | Unknown commit outcome is reported as unknown or reconciled by event ID; never reported as a failure |
| New: BARCODE-LENGTH | 256 code points accepted, 257 refused, with non-ASCII and supplementary-plane characters |

## 12. Pending decisions that 1.1D does not resolve

| ID | Open point | Position held by 1.1D |
|---|---|---|
| P-09 | Whether whitespace-only OCR is empty; whether any normalization is ever introduced | Whitespace-only refused, nothing written; no normalization |
| P-28 | Source of the Product context | Supplied explicitly by the test caller |
| P-29 | A complete result without a usable Product context | Request refused, nothing written; no business outcome implied |
| P-12, P-13 | Batch lifecycle; scan without an open Batch; whether a Batch restricts Products | Batch optional; no status; association not checked |
| P-04, P-06 | Range and type of Camera Score and Count; out-of-range values | Not evaluated. Only technical input limits (finite decimal with bounded digits; non-negative 32-bit integer) |
| P-11 | Format rules | Not evaluated |
| P-19 | Retention of Reject and operational records | Unaffected. Receipts: no expiry (D2) |
| P-30 | Boundary of the customer's authoritative database | One database is one scope |
| P-31 | Releasing or correcting a key or a receipt | None |
| P-07, P-15–P-18 | PLC timing and M420 semantics | Untouched |
