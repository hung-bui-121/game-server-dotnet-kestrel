# Feature Specification: Storage footprint — replay-only receipts that expire, ledger as analytics, slim aggregate envelope, one session per player (slice 019)

**Feature Branch**: `019-storage-footprint`

**Created**: 2026-12-02

**Status**: Draft

**Input**: Improvement round 2 (owner, 2026-12-02) from the consumer game `D:\mpsworkspace\deadgate-server` (zh-pvp; submodule
`framework/` pinned to `v0.7.0`), friction log `docs/framework-feedback/FRICTION_LOG.md`, "Đợt tối ưu DB" (owner priority
**HIGH**). Round order: 019 storage-footprint → 020 query-route → 021 ops-devtools → 022 sdk-testkit → 023 iap; one tag at the
end of the round (`main` already holds 017 + 018 untagged). Entries:

- **FG-051 (HIGH)**: receipts never expire, copy the whole outbox (ledger + audit lines that projections already stored), and
  carry duplicate fields. Measured by the game: 7 of 23 documents and 52 % of the bytes of one account at checkpoint 4-1.
- **FG-052 (HIGH)**: ledger and game audit projections have no retention; the ledger repeats `playerId` / `actorId`.
- **FG-050 (HIGH)**: every `pa_*` document carries `gameId`, `environmentId`, `playerId`, `aggregateId` that no reader uses
  (~226 B envelope per document); state and framework documents store nulls and defaults; timestamps are long strings.
- **FG-053 (HIGH)**: each login inserts one `sessions` document and only logout removes one, so replaced sessions stay up to
  the 30-day sliding expiry (~150 dead sessions for a player who opens the app 5 times a day).
- **FG-040**: the cross rule between `ResultCompactMaxBytes` and `ReceiptMaxBytes` ignores the JSON escape of `'+'` in the
  standard base64 of the stored result, so a valid result can still overflow the receipt at run time.
- **FG-017 (audit part)**: game audit trails stored as projections (e.g. `zhpvp_audit`) — the game moves them to analytics
  events itself once the ledger shows the path; the framework only documents it.

Owner decisions (2026-12-02): a receipt exists only to detect duplicate commands and replay their result (also for future
client-predicted commands); it expires after the replay window. The ledger becomes an analytics stream **by default**
(breaking: the `ledger` collection, its index and its purge handling go away); staff actions (`gm_audit`) stay in the
database. Decisions taken by default here are marked **[DEFAULT]** and repeated under Assumptions.

## Scope note

- Verified on `main` = `0a4fb52` (2026-12-02). The claims of the entries hold, with one correction (FG-053, below).
- **Already in place:**
  - Command runner (CMD-01..09): the receipt `rcpt::{receiptId}` is inserted in the command transaction
    (`CommandRunner.cs`), id = hash(actor, player, operation, requestId); replay within `ReplayWindowHours` (24 h).
    `ReceiptDocument` serializes every property with `GameServerJson.Options` (`DefaultIgnoreCondition = Never`), including
    the computed `CommittedAt` (no `[JsonIgnore]`). `ResultCompact` = standard base64 (`ReceiptBuilder`).
  - Outbox (JOB-02): after commit the relay hands each entry to its consumer, then `MarkOutboxRelayedAsync` sets
    `outboxPending = false` (Couchbase: sub-document mutation). Failures back off (`outboxAttempts`,
    `outboxNextAttemptAtUtc`) and dead-letter after `MaxRelayAttempts`. The sweeper queries pending receipts by index
    `ix_receipts_pending`. Projections (`OutboxProjection(kind, collection)`) insert `<kind>::<entryId>` documents with
    `gameId`, `environmentId`, `receiptId`, `playerId`, `actorId`, `operation`, `committedAtUtc`, `payload`.
  - Analytics (012, ANA-01): `ctx.AddAnalyticsEvent(type, fields)` commits an outbox entry of kind `analytics`; the platform
    consumer adds the envelope (userID = receipt player, time = commit time, event id, receipt id) and writes every sink
    (files). Enabled without a sink fails startup outside Development/Test; `Enabled = false` acknowledges without writing.
  - Economy: `EconomyOperations.Apply` writes a `LedgerEntry(playerId, actorId, sourceType, resource, delta, balanceAfter,
    externalReference, orderId)` outbox entry of kind `ledger`, projected into collection `ledger` (index
    `ix_ledger_player`); account purge anonymizes it. GM `economy.adjust` audits with no before/after ("resource
    adjustments reference the receipt", `Audit.cs`). No GM endpoint reads `ledger`; GM reads `receipts`
    (`gm.player_receipts`, `gm.receipt`) and `gm_audit`.
  - Aggregate envelope (`AggregateDocumentSerializer.BuildDocument`): `gameId`, `environmentId`, `playerId`, `aggregateId`,
    `schemaVersion`, `rev`, `createdAtUtc`, `updatedAtUtc`, `state`. Load reads `schemaVersion`, `rev`, `createdAtUtc` (copied
    to the next write) and `state`; GM reads `updatedAtUtc`. `CommitRules` (and the test kit) measure the same envelope.
  - Sessions (IDN-08): `SessionService.CreateAsync` inserts `sessions/{sha256(token)}` with `playerId`, `epoch`, `gameId`,
    `environmentId`, `createdAtUtc`, `lastTouchAtUtc`, expiry = sliding 30 d / absolute 90 d. The bearer handler answers
    `SESSION_REPLACED` when `session.epoch < profile.sessionEpoch`.
- **Correction to FG-053:** the profile write at login is **not** a no-op. It raises `profile.sessionEpoch` (single session
  and takeover, IDN-08/IDN-10; ban and deletion raise it too) and records the mapping key in `profile.identities`. It stays.
  What this slice removes is the dead session documents.
- **Not included:** a query route (020), resources without ledger / lifetime counters (J, deferred), a generic
  "projection to sink" API (games call `AddAnalyticsEvent`, FR-019), migrating stored documents in place (old documents stay
  readable and shrink on their next write or expire), Couchbase compression settings.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A receipt holds only what replay needs and disappears after the replay window (Priority: P1) — FG-051, FG-040

A game operator sees the `receipts` collection stay bounded: every receipt expires after the replay window, its outbox copy
is dropped as soon as the relay delivered it, and no field is stored twice. Replay inside the window works as before.

**Why this priority**: receipts are the largest share of an account's bytes (52 %) and grow without bound.

**Independent Test**: run a command with a ledger and an audit entry on Couchbase; after the relay the receipt has no
`outbox` and no relay fields, has a document expiry at commit + retention, and a resend with the same request id inside the
window replays the same result; after the expiry (shortened in the test) the resend runs as a new command.

**Acceptance Scenarios**:

1. **Given** a committed command whose outbox was delivered, **When** the relay marks it relayed, **Then** the stored receipt
   keeps only the replay fields (FR-002) and has an expiry of `committedAt + ReceiptRetentionHours`.
2. **Given** a receipt whose outbox could not be delivered, **When** the relay records the failure, **Then** the outbox and
   the relay fields stay until delivery; a dead-lettered receipt keeps its outbox and never expires before an operator
   handles it (FR-004).
3. **Given** a command without outbox entries, **When** it commits, **Then** its receipt expires on the same schedule.
4. **Given** the same request id resent inside `ReplayWindowHours`, **When** the runner sees the receipt, **Then** the result
   replays byte-identical, whether the receipt still holds its outbox or not.
5. **Given** a receipt written by `v0.7.0` (standard base64, full outbox, no expiry), **When** it is replayed or relayed,
   **Then** it works; it gets the new shape and expiry on its relay update, or stays as is if already relayed (FR-006).
6. **Given** `ResultCompactMaxBytes` = R, **When** a result of R bytes made of the worst-case bytes for JSON escaping is
   committed, **Then** the receipt never exceeds what the startup cross rule promised (FR-005).

### User Story 2 - The money ledger is an analytics stream, not a growing collection (Priority: P1) — FG-052

A game operator gets every balance change as an analytics record (same pipeline and files as payments) and no `ledger`
documents in the database. GM still sees what a staff adjustment changed.

**Why this priority**: the ledger is the second-largest per-command growth and has no retention.

**Independent Test**: grant and debit through economy; the analytics file contains one `ledger` record per delta with the
envelope; the `ledger` collection is neither provisioned nor written; a GM `economy.adjust` audit shows before and after.

**Acceptance Scenarios**:

1. **Given** a command that grants or debits a resource, **When** it commits and relays, **Then** one analytics event
   `ledger` per delta is written with `sourceType`, `resource`, `delta`, `balanceAfter` and, when set, `externalReference`
   and `orderId`; player, actor-if-not-the-player, time and receipt come from the envelope (FR-010).
2. **Given** economy is registered, **When** the host starts in Staging or Production with analytics inactive, **Then**
   startup fails with one line naming the ledger (FR-012).
3. **Given** a GM `economy.adjust`, **When** it commits, **Then** its `gm_audit` line carries the resource with the balance
   before and after (FR-013), so the audit stands without the receipt.
4. **Given** a database provisioned by `v0.7.0`, **When** `--provision` runs, **Then** it creates nothing for `ledger` and
   reports the existing collection as no longer used (FR-014); existing ledger documents are left for the operator.
5. **Given** an account purge, **When** it runs, **Then** it no longer touches `ledger`; the deletion guide says how
   analytics files are handled (FR-015).

### User Story 3 - Aggregate documents carry no envelope field nobody reads (Priority: P2) — FG-050

**Why this priority**: ~100 B per document, 7+ documents per account, every write.

**Independent Test**: write each aggregate once; the stored document has only `schemaVersion`, `rev`, `updatedAtUtc` and
`state`; a `v0.7.0` document with the full envelope loads and is rewritten in the new shape on its next commit.

**Acceptance Scenarios**:

1. **Given** any aggregate commit, **When** the document is built, **Then** it has `schemaVersion`, `rev`, `updatedAtUtc`,
   `state` and nothing else (FR-020).
2. **Given** a document with the old envelope, **When** it is loaded, **Then** it loads as before; its extra fields are
   dropped at the next write (FR-021).
3. **Given** the test kit commit check, **When** it measures an aggregate, **Then** it measures the new envelope (FR-022).

### User Story 4 - An aggregate can opt in to a compact state format (Priority: P3) — FG-050 (a), (b)

A module author marks an aggregate compact: nulls and default values are left out of the stored state and timestamps are
stored as Unix milliseconds. A test kit check proves the state type survives the round trip before it ships.

**Independent Test**: an aggregate marked compact stores no null/default member and numeric timestamps; reading old ISO
timestamps still works; the kit check fails for a state type whose member initializer differs from the default.

**Acceptance Scenarios**:

1. **Given** an aggregate declared compact, **When** it is written, **Then** members equal to their default are not stored
   and `DateTimeOffset` members are stored as Unix ms (FR-030).
2. **Given** a stored state with ISO timestamps (written before the switch), **When** the compact aggregate loads it,
   **Then** the timestamps read correctly, and the next write stores ms (FR-031).
3. **Given** a compact state type with `public int Level { get; init; } = 1;`, **When** the kit storage round-trip check
   runs, **Then** it fails naming `Level` (a stored 0 would read back as 1) (FR-032).
4. **Given** an aggregate not declared compact, **When** it is written, **Then** its state bytes are unchanged from
   `v0.7.0` (FR-033).

### User Story 5 - One session document per player (Priority: P2) — FG-053

A player who logs in many times keeps exactly one session document; an older token is refused with `SESSION_REPLACED` as
before.

**Independent Test**: log in five times; `sessions` holds one document for the player; the first four tokens answer
`SESSION_REPLACED`, the last one works; logout removes the document; a token issued by `v0.7.0` answers `UNAUTHENTICATED`.

**Acceptance Scenarios**:

1. **Given** a player with a live session, **When** they log in again, **Then** the new session replaces the stored one in the
   same document key (FR-040).
2. **Given** a replaced token, **When** it is used, **Then** the answer is `SESSION_REPLACED` (unchanged code, FR-041).
3. **Given** a ban, deletion or takeover that raised the profile epoch, **When** the stored session is used, **Then** the
   answer is unchanged from `v0.7.0` (FR-042).
4. **Given** logout with the current token, **When** it completes, **Then** the session document is gone; logout with a
   replaced token removes nothing (FR-043).
5. **Given** a token in the `v0.7.0` format, **When** it is used, **Then** the answer is `UNAUTHENTICATED` and the SDK logs in
   again (one-time effect of the upgrade, FR-044).

### User Story 6 - Measured footprint, docs and release notes (Priority: P3)

**Independent Test**: the measurement script reports the bytes of one sample account at a fixed point before and after on
Couchbase, and the release note lists every breaking change with its migration step.

**Acceptance Scenarios**:

1. **Given** the sample account script, **When** it runs on `v0.7.0` and on this slice, **Then** the documents and bytes per
   collection are recorded in `research.md` (SC-001..SC-003).
2. **Given** the docs, **When** a consumer reads them, **Then** PCR platform/identity/economy, the consumer guide, the HTML
   pages and the release-note draft describe receipts, ledger, envelope, compact state and sessions as built.

### Edge Cases

- A receipt relayed by `v0.7.0` code before the upgrade has `outboxPending = false`, a full outbox and no expiry: it is never
  touched again → it stays forever. **[DEFAULT]** accepted; the release note gives the one N1QL statement that sets an
  expiry on those receipts (operator step, optional).
- A dead-lettered receipt handled by an operator: the operator tool that clears dead letters (today: a document edit) sets
  the expiry; documented.
- Replay after expiry: same as a request id older than the window today — the command runs again; commands stay idempotent
  by state for long gaps (consumer guide already says so).
- Clock skew between instances: retention ≥ replay window + margin (FR-001) so a receipt is never gone while the window says
  it must replay.
- Analytics file sink down: ledger records wait in the receipt outbox (relay retries, dead letter) exactly like payment events.
- Two logins of one player at the same time: the later write of the session document wins; the other token answers
  `SESSION_REPLACED` on use. The profile epoch decides as before.
- A compact aggregate whose state type is changed later: the kit check runs on every build of the game tests.

## Requirements *(mandatory)*

### Functional Requirements

**Receipts (US1)**

- **FR-001**: New setting `GameServer:Commands:ReceiptRetentionHours`, default `ReplayWindowHours + 1` **[DEFAULT]**; startup
  rejects a value below `ReplayWindowHours`. A receipt's document expiry is `committedAt + ReceiptRetentionHours`.
- **FR-002**: A relayed receipt stores only: `requestId`, `bodyHash`, `operation`, `actorId`, `actorType`, `playerId`,
  `resultCode`, `resultCompact`, `configVersion`, `schemaVersions`, `aggregates`, `claimKeys`, `committedAtUtc`, and
  `correlationId` only when it differs from `requestId`. `gameId`, `environmentId`, `receiptId` (= key) and the computed
  `committedAt` are not stored **[DEFAULT: actor/player/operation kept — GM list and purge read them]**.
- **FR-003**: When every outbox entry is delivered, the relay's single update removes `outbox`, `outboxPending`,
  `outboxAttempts`, `outboxNextAttemptAtUtc`, `outboxDeadLetter` and sets the expiry. The update is a CAS/sub-document
  mutation of the committed receipt, like today.
- **FR-004**: A receipt with undelivered entries keeps them; a dead-lettered receipt has no expiry until an operator clears it.
  Every receipt, with or without outbox entries, is committed pending and finished by the relay/sweeper, which sets the
  expiry (research R1; no collection `maxTTL`). Verified on Couchbase EE 7.6.
- **FR-005**: `resultCompact` is stored as unpadded base64url (no JSON escaping). The startup cross rule becomes
  `⌈4R/3⌉ + ReceiptOverheadBytes ≤ ReceiptMaxBytes` with the overhead re-measured for the new shape; a test proves the
  worst-case result of R bytes fits.
- **FR-006**: Readers accept both receipt shapes: standard or url base64 result, with or without outbox/relay fields, with or
  without `gameId`/`environmentId`/`committedAt`. GM receipt views show what is stored.
- **FR-007**: GM docs and OpenAPI descriptions of `gm.player_receipts` / `gm.receipt` say receipts cover the last
  `ReceiptRetentionHours` only.

**Ledger (US2)**

- **FR-010**: `EconomyOperations` records each delta with `ctx.AddAnalyticsEvent(EconomyAnalytics.Ledger, …)`: event `ledger`,
  schema version 1, time field `changeTime` **[DEFAULT]**; fields `sourceType`, `resource`, `delta`, `balanceAfter`,
  `externalReference?`, `orderId?`, `actorId` only when the actor is not the player.
- **FR-011**: Outbox kind `ledger`, `OutboxProjection` of economy, collection `ledger` and index `ix_ledger_player` are removed.
  An outbox entry of kind `ledger` found in an old receipt is relayed as the analytics event (compatibility consumer) so
  pending receipts across the upgrade are not dead-lettered.
- **FR-012**: When economy is registered and analytics is not active outside Development/Test, startup reports one fault:
  `[economy] the ledger is written to analytics, which is not active … Fix: …` **[DEFAULT: fault, not warning]**.
- **FR-013**: GM `economy.adjust` audits with `before` = `{resource, balance}` and `after` = `{resource, balance}`; `Audit.cs`
  doc no longer says adjustments reference the receipt.
- **FR-014**: Provisioning no longer creates `ledger` or its index; the provisioning report lists an existing `ledger`
  collection as "unused since 019" without dropping it.
- **FR-015**: Account purge drops its `ledger` treatment; `docs/guides` (deletion / analytics) state that analytics files are
  outside the purge and how operators handle a deletion request for them (retention of the file sink, shipper).
- **FR-016**: The receipt size of an economy command is measured again (kit and runner); the consumer guide numbers are updated.

**Envelope (US3)**

- **FR-020**: `BuildDocument` writes `schemaVersion`, `rev`, `updatedAtUtc`, `state` only. `createdAtUtc` is dropped
  **[DEFAULT: no reader besides the copy-forward; account creation time is in the creation receipt analytics/`login` record]**
  — research R3 confirms no GM/purge/job reader.
- **FR-021**: `Load` ignores unknown envelope fields; old documents load unchanged.
- **FR-022**: `CommitRules` and the test kit measure the new envelope; `AGGREGATE_TOO_LARGE` thresholds are unchanged.
- **FR-023**: Framework-owned documents written by this slice's code paths (receipt, session, projections still in use such as
  `gm_audit`, claims) leave out null members **[DEFAULT]**; no framework document stores `gameId`/`environmentId` where the
  scope/bucket already says it, except where a reader checks them (GM sessions keep theirs, `GmSessionService.cs:138`).

**Compact state (US4)**

- **FR-030**: `PlayerAggregateDescriptor` gets an opt-in `StateFormat.Compact` **[DEFAULT: opt-in per aggregate; framework
  aggregates opt in after their own kit check passes]**. Compact = `WhenWritingDefault` + Unix-ms `DateTimeOffset` writer.
- **FR-031**: The compact reader accepts ISO strings and numbers for `DateTimeOffset`; switching an aggregate to compact needs
  no schema bump and no upgrader.
- **FR-032**: Test kit `StorageConformance.Check<TState>()` builds the state, sets each settable member in turn to its
  default, round-trips it through the compact format and reports every member that reads back different (initializer trap),
  and every `required` member (missing on read would throw). Startup refuses a compact aggregate whose state type has a
  `required` member.
- **FR-033**: Non-compact aggregates keep the `v0.7.0` state bytes.

**Sessions (US5)**

- **FR-040**: The session document key is the player id; the document holds `tokenHash`, `epoch`, `createdAtUtc`,
  `lastTouchAtUtc`; login upserts it with the session expiry. The token encodes the player id and a 32-byte secret: 128
  random bits and a 128-bit MAC of the player id and those bits, keyed from the Data Protection master key (format decided in
  research R4, MAC added by review r2 M1; ≤ 128 chars as checked by the bearer handler).
- **FR-041**: A token whose player document exists with another `tokenHash` answers `SESSION_REPLACED` when its MAC
  verifies with the current or a previous master key, `UNAUTHENTICATED` otherwise (a forged secret must not tell whether
  the player has a session); constant-time compares; a missing document answers `UNAUTHENTICATED`.
- **FR-042**: The profile epoch check is unchanged.
- **FR-043**: Logout removes the document only if its `tokenHash` matches (CAS on the read document).
- **FR-044**: Tokens in the old format answer `UNAUTHENTICATED`; the release note says every player logs in again once.
  Old `sessions/{hash}` documents expire on their own TTL **[DEFAULT: no cleanup job]**.
- **FR-045**: The session cache keys by token hash as today; a replaced session cached on another instance is refused at most
  `CacheSeconds` later — same as the epoch check today **[DEFAULT]**.

**Measurement and docs (US6)**

- **FR-050**: A repeatable measurement (test or tool under `tools/`) builds one sample account (login + a fixed command list of
  SampleGame), then reports documents and bytes per collection; results before/after are in `research.md`.
- **FR-051**: Docs: `docs/pcr/platform.md` (receipts, envelope, compact state), `docs/pcr/identity.md` (sessions),
  `docs/pcr/economy.md` (ledger), consumer guide, analytics guide (ledger event), HTML pages touched by these, release-note
  draft with breaking changes and the first-consumer migration.

### Key Entities

- **Receipt (replay shape)**: key `rcpt::{receiptId}`; fields of FR-002; expiry.
- **Ledger event**: analytics event `ledger` v1, envelope from the receipt.
- **Aggregate document**: `{schemaVersion, rev, updatedAtUtc, state}`.
- **Session document**: key = player id; `{tokenHash, epoch, createdAtUtc, lastTouchAtUtc}`; expiry.

## Breaking changes (to consumers of `v0.7.0`)

1. No `ledger` collection: anything reading it must read the analytics `ledger` stream (zh-pvp: no reader).
2. Economy hosts outside Development/Test need active analytics (FR-012).
3. Receipts expire; GM receipt history covers the retention only.
4. Every player logs in again once (session token format).
5. `AuditEntry` for `economy.adjust` has before/after (GM UI shows more).
6. Test kit: receipt and envelope sizes change; tests that pin byte counts are updated.

## First-consumer migration (zh-pvp after the round tag)

- Move `zhpvp_audit` (`GameAudit.Record`) to `ctx.AddAnalyticsEvent` and drop its `CollectionSpec` / projection (FG-017,
  FG-052; the game planned it).
- Update `CommitSizes`-based numbers in `docs/pcr/game.md`.
- Optionally mark `progress`, `armory`, `chests` compact after `StorageConformance.Check` passes (DG-393..395 work).
- Turn analytics on wherever economy runs (beta/uat/live already do; check Dev).

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: For the sample account of FR-050, bytes stored after 24 h + retention drop by ≥ 50 % compared with `v0.7.0`
  (receipts gone, no ledger).
- **SC-002**: Right after the command list (before expiry), receipt bytes drop by ≥ 40 % (no relayed outbox, no duplicate
  fields).
- **SC-003**: Each aggregate document is ≥ 90 B smaller than with the `v0.7.0` envelope.
- **SC-004**: N logins of one player leave exactly 1 session document.
- **SC-005**: Full test suite green on in-memory, File and Couchbase; replay, relay, sweeper, purge, GM receipts tests pass.

## Assumptions

- [DEFAULT] `ReceiptRetentionHours` = `ReplayWindowHours + 1`.
- [DEFAULT] Receipts relayed before the upgrade keep no expiry; optional operator statement in the release note.
- [DEFAULT] Ledger event name `ledger`, time field `changeTime`.
- [DEFAULT] Economy + inactive analytics outside Development/Test = startup fault.
- [DEFAULT] Envelope drops `createdAtUtc`.
- [DEFAULT] Compact state is opt-in per aggregate.
- [DEFAULT] No cleanup job for old-format session documents.
- No game has launched; breaking storage changes are acceptable (owner, 2026-12-02).

## Out of Scope

Query route (020), ops/devtools (021), SDK/test kit items FG-031..036 (022), IAP (023), resources without ledger and lifetime
counters (FG-049, deferred), resource visibility/floor (FG-017 first part), identity take-over (FG-047), FG-020, FG-030,
FG-046.
