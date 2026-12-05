# Feature Specification: Store touch, key scan and game analytics envelope (slice 025)

**Feature Branch**: `improve-r3` (from `main` @ `c4d5824`, tag `v0.8.0`; slices 025–028 run sequentially on this branch, target tag
`v0.8.1`)

**Created**: 2026-12-05

**Status**: Draft

**Input**: Improvement round 3, owner decisions 2026-12-05 (`AgentMemories/features/improve-r3/00_summary.md`: clear every outstanding
friction-log item, breaking changes acceptable, zh-pvp resets its databases at the bump, defaults marked `[DEFAULT]`), friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read-only): FG-060, FG-061, FG-064 a/b/d.
Research with file:line against the current code: `research.md`.

## Scope

| FG | Problem (game, `v0.7.0`) | This slice |
| --- | --- | --- |
| FG-060 | renewing an expiry = Get + CAS Replace of the whole document (2 ops, up to 2.5 KB, can lose the CAS) | `IKeyValueStore.TouchAsync` |
| FG-061 | no way to list the documents of a non-aggregate collection without a field + index | `IMaintenanceScanStore.ScanKeysAsync`: one unordered, streamed pass over the keys (KV prefix scan on Couchbase) — orchestrator decision 2026-12-05 |
| FG-064 a | analytics envelope lacks the command's operation and actor although the outbox delivery has them | envelope keys `operation`, `actorId` |
| FG-064 b | `AddAnalyticsEvent` drops only nulls | per event type `Omit = Empty` |
| FG-064 d | `RetainLocalDays` cleans only the current instance id: files of old k8s pods on a reused volume stay | retention over every instance of the game |

Out of this slice: FG-064 c (at-least-once analytics outside the runner → slice 028), FG-064 e (owner 2026-12-04: keep the fsync
guarantee, require SSD — documented only, FR-056).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A job renews an expiry in one operation (Priority: P1) — FG-060

The Dead Gate ghost consumer keeps a pool directory (`gdir::<pool>`, up to 2.5 KB) alive by renewing its expiry once a day, without
rewriting it and without racing a concurrent writer.

**Acceptance Scenarios**:

1. **Given** a live document with or without an expiry, **When** `TouchAsync(key, 90 days)` runs, **Then** it returns true, the content
   is unchanged, the document expires 90 days from now (in-memory clock; Couchbase expiry read back) (FR-001, FR-003).
2. **Given** a missing or expired key, **Then** `TouchAsync` returns false and creates nothing (FR-001).
3. **Given** `TouchAsync(key, null)`, **Then** the document no longer expires (FR-002).
4. **Given** a `StoredDocument` read before a touch, **Then** `ReplaceAsync`/`RemoveAsync(existing)` with it return false (FR-004).
5. **Given** a key in `receipts`, `pa_*`, `gm_audit` or a transaction-only collection, **Then** `InvalidOperationException` (FR-005).
6. **Given** the File store, **When** the host restarts after a touch, **Then** the document has the new expiry (FR-006).

### User Story 2 - A lease job lists the documents of a collection without an index (Priority: P1) — FG-061

A Dead Gate maintenance job walks the `gband::` / `ghost::` keys of the ghost collections to find orphans, with no field and no index
to provision; slice 026 walks every `pa_*` collection (every player) for a census / bulk upgrade. **Changed by the orchestrator decision 2026-12-05:**
the sorted, `afterKey`-paged design (Couchbase cost ~`N² / (2 × Limit)` ids per full pass) is replaced by one unordered, streamed
pass.

**Acceptance Scenarios**:

1. **Given** keys `a::1`, `a::2`, `a::10`, `b::1` in a collection, **When** `ScanKeysAsync(new KeyScanQuery(col, "a::"))` is enumerated,
   **Then** it yields `a::1`, `a::2`, `a::10`, each once, in an unspecified order, on in-memory, File and Couchbase (FR-010..FR-013).
2. **Given** a pass over 2 500 keys, **When** no document changes meanwhile, **Then** every key is yielded exactly once (FR-012).
3. **Given** an expired document, **Then** it is not yielded (FR-014; Couchbase V-CB12).
4. **Given** an unprovisioned collection, **Then** enumerating throws `CollectionNotProvisionedException`; an invalid query (bad
   collection name, null prefix, prefix over 250 UTF-8 bytes) → `ArgumentException` from the call itself (FR-011, FR-015).
5. **Given** a query handler, scope resolver or self-granting resolver whose constructor takes `IMaintenanceScanStore`, **Then** the
   host does not start (one line, existing rule) (FR-018).
6. **Given** Couchbase Server older than 7.6, **Then** the scan throws `NotSupportedException` with a `Fix:` (FR-016).
7. **Given** a pass in progress, **When** its token is cancelled, **Then** the enumeration stops with `OperationCanceledException`; a
   lease job restarts the pass on its next run and its per-key work is idempotent (FR-012, FR-021).

### User Story 3 - Analytics lines of a command name the command and the actor (Priority: P1) — FG-064 a

The data team groups Dead Gate's `audit_*` lines by command without a game-written `op` field, and sees which GM ran a command for a
player.

**Acceptance Scenarios**:

1. **Given** a player command that adds an analytics event, **Then** its line has `"operation":"<op>"` right after `receiptId` and no
   `actorId` (FR-030, FR-031).
2. **Given** a GM (or system) actor running a command for a player, **Then** the line also has `"actorId":"<actor>"` after `operation`
   (FR-031).
3. **Given** a `ledger` or `dev_command` line, **Then** it has the same keys and values as at `v0.8.0` (`operation`, `actorId` now
   from the envelope) and `schemaVersion` 1; the receipt no longer stores them in the payload (FR-034).
4. **Given** a login (emitted) event, **Then** no `operation`/`actorId` key (FR-032).
5. **Given** a game outbox event with a field `operation`, **Then** the envelope value wins and one Error line per event type is
   logged; the same field on an emitted event is kept (FR-033).
6. **Given** a purged account whose pending payment is delivered late, **Then** `userID` is `anon_…` and no `actorId` is written
   (FR-035).

### User Story 4 - An event type opts out of empty fields (Priority: P2) — FG-064 b

Dead Gate declares its `audit_*` types with `Omit = AnalyticsFieldOmission.Empty` and passes its detail records as they are.

**Acceptance Scenarios**:

1. **Given** a type with `Omit = Empty` and fields `{a:"", b:false, c:[], d:{}, e:0, f:{g:null, h:"x"}, i:[false, {j:""}], k:true}`,
   **Then** the stored payload and the line hold `{e:0, f:{h:"x"}, i:[false, {}], k:true}` (FR-040, FR-041).
2. **Given** a type without `Omit` (default `Null`), **Then** payload and line are byte-for-byte those of `v0.8.0` (goldens) (FR-042).
3. **Given** an emitted event of an `Empty` type, **Then** the line is pruned the same way (FR-043).

### User Story 5 - Old pods' analytics files are cleaned on a reused volume (Priority: P2) — FG-064 d

A k8s Deployment restarts pods with new `HOSTNAME`s on the same volume; `RetainLocalDays = 7` cleans every pod's old files.

**Acceptance Scenarios**:

1. **Given** files `{game}-pod-a-login-<day>.jsonl` (pod gone) and `{game}-pod-b-…` (current) older than 7 days, **When** the sink starts
   or the UTC day changes, **Then** both are deleted; files of the last 7 days, other games' files, non-data files and lock files stay
   (FR-050..FR-053).
2. **Given** a file that cannot be deleted, **Then** the pass goes on with the others and logs one Warning (FR-052).

### Edge Cases

- Touch with `TimeSpan.Zero` or a negative expiry → `ArgumentOutOfRangeException` (zero means "never" on Couchbase) (FR-002).
- Touch races a CAS replace: whichever lands second wins; the replace sets its own expiry (a replace without expiry clears it — unchanged
  KV rule); a CAS replace whose handle predates the touch fails (FR-004).
- Couchbase touch has no durability option: a failover right after it can lose the new expiry; the document then expires at the old
  time (documented) (FR-007).
- Scan while documents are inserted / removed: a document present for the whole pass is yielded exactly once; one created or removed
  during the pass may or may not appear (Couchbase: snapshot per vbucket) (FR-012).
- Couchbase reads the vbuckets' on-disk snapshots: a document written or removed shortly before the pass and not yet persisted
  may be missing / still yielded (measured at the gate, slice 025: 56 % of a fresh 100 000-document burst seen). A job reads each
  key and skips a missing document; its next pass sees the rest (FR-012, FR-016).
- Order: unspecified on every store; in-memory and File happen to yield ordinal order, Couchbase yields vbucket streams interleaved —
  no test, doc or caller relies on order (FR-013).
- A job that stops mid-pass (crash, lease lost, cancellation) has no cursor: its next run starts a new pass; per-key work must be
  idempotent (FR-012).
- Keys with any Unicode characters (supplementary ones included) are yielded unchanged (FR-020).
- Scan with an empty prefix: the whole collection (FR-011).
- An outbox event added by an account initializer: `operation` = the account-creation operation of its receipt (FR-030).
- Game field `actorId` on an outbox event of a player command (envelope writes no `actorId`): the field is kept (FR-033).
- `Omit = Empty` on a top-level object that becomes empty: the line has only the envelope (FR-041).
- Two deployments of the same game id, or games `x` and `x-y`, sharing one analytics directory: the shorter retention / game `x` deletes
  the others' files older than its retention — documented "one directory per deployment" (FR-054).
- A pod still writing yesterday's file while another pod's pass runs: never deleted (oldest deleted day ≥ 1 day before today) (FR-051).

## Requirements *(mandatory)*

### Key-value touch (FG-060)

- **FR-001** `IKeyValueStore` (`src/GameServer.Platform/Persistence/KeyValueStore.cs:11-26`) gains
  `Task<bool> TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken)` with XML doc: sets the expiry of a
  live document without reading or writing its content; true when the document existed and now has the new expiry, false when it is
  missing or expired (nothing created). Abstract member (no default implementation) **[DEFAULT]**.
- **FR-002** `expiry` null = the document never expires (Couchbase `TimeSpan.Zero`), as for `InsertAsync`/`ReplaceAsync` **[DEFAULT]**;
  `<= TimeSpan.Zero` → `ArgumentOutOfRangeException` before any store call.
- **FR-003** Couchbase (`CouchbaseDocumentStore`): `collection.TouchAsync(key, expiry ?? NoExpiry, new TouchOptions().CancellationToken(ct))`;
  `DocumentNotFoundException` → false. In-memory (`InMemoryDocumentStore`, explicit interface member like the others): under the lock,
  `Live(key)` null → false; else `Write(key, entry.Content, ExpiresAt(expiry))`.
- **FR-004** A touch gives the document a new CAS (Couchbase) / version (in-memory): a `StoredDocument` read before it no longer matches.
  Pinned in the conformance suite.
- **FR-005** `KeyValueCollections.EnsureWritable` applies (same refusals as every KV write) **[DEFAULT]**.
- **FR-006** File store: the touch is persisted like any write (one document file rewritten with the new `expiresAtUtc`), so a reopen
  sees it (the conformance suite's reopen invariant covers it).
- **FR-007** XML doc and PCR platform state: Couchbase touch is not majority-durable (`TouchOptions` has no durability) **[DEFAULT]**;
  use it for expiry renewal only, never as a lock or a commit point.
- **FR-008** Every `IKeyValueStore` implementation in the repository implements it: the three stores, `CountingStore.KeyValue`
  (counts a write), `GateEvaluatorTests.ScriptedStore`, `StagingInMemoryStore` (forwards).
- **FR-009** Conformance (`StoreConformanceTests`, runs on in-memory, File and Couchbase): touch of a live document → true, content and
  CAS-protected writes as FR-004; missing / removed → false; `null` → no expiry; refused collections throw; argument checks. Expiry
  instants checked per store (fake clock in memory and File; `CouchbaseReceiptExpiryTests.ExpiryOfAsync` on Couchbase).

### Key scan for maintenance jobs (FG-061)

- **FR-010** New public interface in `src/GameServer.Platform/Persistence/MaintenanceScans.cs`:
  `IMaintenanceScanStore { IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery query, CancellationToken cancellationToken); }`,
  separate from `IMaintenanceQueryStore` **[DEFAULT]**. (orchestrator decision 2026-12-05: replaces the sorted
  `Task<IReadOnlyList<DocumentKey>>` page.)
- **FR-011** `public sealed record KeyScanQuery(string Collection, string Prefix = "")` with `Validate()`: collection =
  `MaintenanceQueryRules.ValidateCollection`; `Prefix` non-null, at most 250 UTF-8 bytes, empty = whole collection **[DEFAULT]**.
  Violations → `ArgumentException` naming the part, thrown by `ScanKeysAsync` itself (before enumeration). No `Limit`, no `AfterKey`
  (orchestrator decision 2026-12-05).
- **FR-012** Contract (orchestrator decision 2026-12-05): enumerating the result runs **one complete pass** over the keys of `Collection` that
  start with `Prefix` and yields keys only **[DEFAULT]**; the order is unspecified (FR-013); every matching document that exists for the
  whole pass is yielded exactly once; documents created or removed during the pass may or may not appear; expired documents are
  skipped where the store knows it (in-memory, File; Couchbase skips what the server has expired — V-CB12). Cancellation stops the pass
  (`OperationCanceledException`). Enumerating the same result twice runs two passes. Resumption is the caller's concern: a lease job
  doing per-key work must make that work idempotent and may restart a pass after a crash or a lost lease. Not for the request path
  (FR-016, FR-018). On Couchbase "exists for the whole pass" means "in the vbuckets' scan snapshot before the pass starts" (persisted,
  plus a short lag; implementation finding, slice 025 gate, FR-016); a job therefore skips a key whose `GetAsync` returns null.
- **FR-013** Order: unspecified **[orchestrator decision 2026-12-05]**. In-memory and File may yield ordinal order; tests and docs never rely
  on it. (The `CompareKeys` comparer of the earlier design is dropped.)
- **FR-014** In-memory / File: at enumeration, under the lock, `EnsureCollection` (unprovisioned → `CollectionNotProvisionedException`)
  and a snapshot of the matching live keys (these stores hold every document in memory already); the keys are then yielded outside the
  lock, checking the token between keys.
- **FR-015** Couchbase: `ScanAsync` on the collection with `ScanOptions().IdsOnly(true).Token(ct)` — `PrefixScan(Prefix)` for a non-empty
  prefix, `RangeScan()` (whole collection) for an empty one — yielding each id as the SDK streams it (no client-side buffering of the
  collection). Unknown collection (the SDK's `CollectionNotFoundException`, or a timeout whose retry reasons say `CollectionNotFound`,
  as `CouchbaseCollectionProbe.IsUnknownCollection`) → `CollectionNotProvisionedException`.
- **FR-016** Couchbase cost and requirements, in the XML doc and PCR platform: one pass reads every matching id once (ids only, the
  1024 vbucket streams of the SDK), so its cost grows linearly with the collection; the rate (keys/second of a full pass over
  100 000 keys) is measured at the gate (V-CB11) and written in PCR platform §27. Needs Couchbase Server 7.6+ (an older server →
  `NotSupportedException("… KV range scan needs Couchbase Server 7.6 or later … Fix: …")`, no startup check **[DEFAULT]**) and
  `Data Reader` (the runtime identity has it). Fit for full passes over any collection — every `pa_*` collection (every player)
  included, the use slice 026 makes of it — from a lease job, never from the request path. Freshness (implementation finding,
  slice 025 gate): the scan reads each vbucket's on-disk snapshot, so writes and removals still in the disk write queue are not
  reflected (and a persisted write may lag a moment); documented in the XML doc, PCR platform §27 and consumer guide §18. The
  Couchbase gate tests poll a plain scan until it shows their writes before the pass (research R2 item 6).
- **FR-017** DI: `AddCouchbaseDocumentStore`, `AddInMemoryDocumentStore` and the File store registration remove and register
  `IMaintenanceScanStore` → the same store instance (as `IMaintenanceQueryStore`).
- **FR-018** `ConstructorDependencies.Forbidden` (`src/GameServer.Platform/Registry/ConstructorDependencies.cs:36-59`) gains
  `IMaintenanceScanStore`: query handlers, scope resolvers and self-granting resolvers may not take it (existing startup line).
- **FR-019** Any provisioned collection may be scanned, `pa_*` and `receipts` included (read-only) **[DEFAULT]**.
- **FR-020** Conformance (`StoreConformanceTests`, orchestrator decision 2026-12-05): a pass over 2 500 keys with two sub-prefixes yields each
  key of the scanned prefix exactly once (set equality, no duplicate, order not asserted); prefix respected; empty prefix (the whole
  collection: the test's keys each once among the others); expired document skipped (in-memory / File, fake clock); removed document
  skipped; unprovisioned collection; validation cases; cancellation mid-pass stops it; keys with a supplementary character and a
  U+E000 character are yielded unchanged.
- **FR-021** A lease-job example in tests (`LeaseJobHostTests` style) walks a collection with the scan inside its budget and removes the
  documents whose content says `orphan: true` (idempotent per key); a run cancelled mid-pass leaves the rest, the next run restarts the
  pass and finishes (no framework job uses the scan).
- **FR-022** Docs: PCR platform §10 capability row, §16 maintenance table row, new §27; consumer guide §18.2.

### Analytics envelope: operation and actor (FG-064 a)

- **FR-030** `AnalyticsEnvelope` (`src/GameServer.Platform/Analytics/AnalyticsSinks.cs:51-57`) gains `string? Operation = null,
  string? ActorId = null` (last positional parameters). `AnalyticsOutboxConsumer` (`AnalyticsOutboxConsumer.cs:37-43`) sets
  `Operation = delivery.Operation` and `ActorId = string.Equals(delivery.ActorId, delivery.PlayerId, StringComparison.Ordinal) ? null :
  delivery.ActorId`.
- **FR-031** `AnalyticsRecordFormatter.Format` writes, after `receiptId`, `"operation"` when `Operation` is non-null, then `"actorId"`
  when `ActorId` is non-null. Key order of the rest unchanged.
- **FR-032** Emitted events (`IAnalyticsEmitter.TryEmit`, `AnalyticsPipeline.cs:78-99`) carry neither; `IAnalyticsEmitter` unchanged
  **[DEFAULT]** (events outside the runner: slice 028).
- **FR-033** Collision rule (`AnalyticsRecordFormatter.cs:125-139`): `operation` / `actorId` are envelope names **only for a record whose
  envelope writes them** **[DEFAULT]**: such a type field is ignored with the existing Error line (once per event type); otherwise kept.
- **FR-034** `ledger` and `dev_command` stop storing what the envelope now writes: `LedgerFields` loses `ActorId`
  (`EconomyAnalytics.Fields(LedgerSource source, string resource, long delta, long balanceAfter)`), `DevCommandFields` loses `Operation`
  and `ActorId` (`DevCommandAnalytics.Fields(ActorType actorType)`); callers updated (`EconomyOperations.cs:142`,
  `LedgerAnalytics.cs:66-72`, `CommandRunner.cs:390`, `CommandContextDouble.cs:544`). The record lines keep the same keys and values,
  `schemaVersion` stays 1 **[DEFAULT]** (test compares the parsed lines before / after for a player actor and a GM actor).
- **FR-035** After an account purge the receipt's actor equals its player (`PurgeRewrites.Anonymize`), so no `actorId` is written (test).
- **FR-036** Tests: formatter (with / without operation and actor, collision per record), consumer (player / GM / system actor), the
  `payment` byte-for-byte example gains `operation`, receipt goldens unchanged.
- **FR-037** Docs: analytics guide §3 (two rows), §5 (`ledger`, `dev_command` notes), PCR platform §18 "Event và envelope".

### Omit empty fields per event type (FG-064 b)

- **FR-040** Core (`src/GameServer.Core/Analytics/AnalyticsEvents.cs`): `public enum AnalyticsFieldOmission { Null = 0, Empty = 1 }`;
  `AnalyticsEventType` gains `public AnalyticsFieldOmission Omit { get; init; }` (default `Null`), XML doc with the rule; public static
  `AnalyticsFields.Omit(JsonObject fields, AnalyticsFieldOmission omission)` (in place) — `Null`: top-level null members (today's
  behaviour, `:109-113`); `Empty`: FR-041.
- **FR-041** `Empty` rule **[DEFAULT]**: recursively drop object members whose value is null, `""`, `false`, an array with no item, or an
  object that is empty after dropping; numbers are kept (0 included); array items are kept in position (object items are pruned and
  may become `{}`, null / `""` / `false` items stay).
- **FR-042** `AddAnalyticsEvent` applies `AnalyticsFields.Omit(node, type.Omit)` instead of its own loop; the omission is not stored in
  the outbox payload. `Null` is byte-for-byte `v0.8.0` (goldens, `AnalyticsOutboxTests`).
- **FR-043** The formatter applies `Empty` to emitted events of a type that says so (fields serialized to a node first); outbox events
  arrive already pruned.
- **FR-044** Framework types (`payment`, `ledger`, `dev_command`, `login`) keep `Null` **[DEFAULT]**.
- **FR-045** Tests: the US4 case, nested arrays / objects, `Null` unchanged, kit double sees pruned payload (`CommandContextDouble.Outbox`).
- **FR-046** Docs: analytics guide §9 "Event của game", PCR platform §18 extension-point row, consumer guide §18.3.

### Retention over every instance (FG-064 d)

- **FR-050** `AnalyticsFileSink.ApplyRetention` (`AnalyticsFileSink.cs:212-235`) deletes every data file of the directory whose name
  parses (`AnalyticsFileNames.TryParse`) with an owner starting with `Sanitize(gameId) + "-"` and a UTC day earlier than today −
  `RetainLocalDays`; runs when it does today (start, UTC day change). New `AnalyticsFileNames.GamePrefix` and `IsGameDataFile(fileName,
  out DateOnly day)`.
- **FR-051** Files of today − `RetainLocalDays` and later are never deleted (`RetainLocalDays` ≥ 1, validator unchanged).
- **FR-052** Per-file `try/catch` (`IOException`, `UnauthorizedAccessException`): the pass continues; one Warning per pass with the
  failure count and the directory. One Information line per pass that deleted files: total and how many of other instances.
- **FR-053** Lock files and non-data files are never deleted **[DEFAULT]**.
- **FR-054** `AnalyticsOptions.RetainLocalDays` XML doc and docs: "files of every instance of this game in the directory"; one analytics
  directory per deployment (beta and uat of one game, or games `x` and `x-y`, must not share one).
- **FR-055** Tests: rewrite `AnalyticsFileSinkTests.Retention_deletes_only_this_instances_files_older_than_n_days` (`:170-195`) into the
  new rule (other instance's old file deleted, other game's file kept, lock file kept, boundary day kept, undeletable file → Warning and
  the rest deleted).
- **FR-056** FG-064 e (document only): analytics guide §2 and consumer guide §18.4 restate that every batch holding an outbox record is
  flushed to disk before its ack and the directory must be on SSD / block storage (owner 2026-12-04); no code change.

### Docs and release

- **FR-060** PCR platform: §10 rows (`IKeyValueStore` touch, `IMaintenanceScanStore`), §16 maintenance table row, §17 store semantic
  (touch), §18 (envelope, omission, retention, FG-064 e line), new **§27 "Store và analytics cho job (slice 025 — FG-060, FG-061,
  FG-064 a/b/d)"** with the contracts and the breaking table.
- **FR-061** Consumer guide: §11 step 7 (a custom `IKeyValueStore` implements `TouchAsync`), new **§18 "Stores and analytics for jobs
  (slice 025, v0.8.1)"**: 18.1 touch, 18.2 key scan in a lease job (example compiled as a test, 023 T046 pattern), 18.3 game analytics
  events (`operation`, `actorId`, `Omit`), 18.4 analytics files on a reused volume.
- **FR-062** Analytics guide (data team): §2, §3, §5, §9. Environments guide §7.2 (retention, instance id). `docs/html/03-deploy.html`
  (the analytics list item on instance id / retention). The other Vietnamese html pages only name `AddAnalyticsEvent`: no change.
- **FR-070** `specs/025-store-analytics/release-notes-draft.md` (024 format): fixed FG list, BC table with migration, unchanged list,
  zh-pvp upgrade checklist (game file:line at `ba381cc`), VERIFY table, defaults.

## Breaking Changes

| Id | Change | Impact | Migration |
| --- | --- | --- | --- |
| 025/BC-1 | `IKeyValueStore` gains abstract `TouchAsync` (FR-001) | every custom implementation / decorator: CS0535 (zh-pvp `tests/ZhPvp.Tests/Support/CountingKeyValueStore.cs:22`) | implement it (forward to the inner store; count it) |
| 025/BC-2 | `AnalyticsEnvelope` gains two positional parameters (FR-030) | code that deconstructs it or is not recompiled (custom sinks / tests) | recompile; a 6-argument construction still compiles |
| 025/BC-3 | Outbox analytics lines gain `operation` (always) and `actorId` (actor ≠ player); a game outbox event field with either name is dropped (envelope wins, one Error per type) (FR-031, FR-033) | data-team ingestion (new columns on every event of a command, e.g. `payment`); a game event that has such a field | accept the columns; rename the game field (zh-pvp: drop `op`) |
| 025/BC-4 | `EconomyAnalytics.Fields` and `DevCommandAnalytics.Fields` lose player / actor (and operation) parameters; `LedgerFields.ActorId`, `DevCommandFields.Operation` / `ActorId` removed; their receipt payloads no longer hold those keys (FR-034) | callers of these helpers (none in zh-pvp at `ba381cc`); tests that read `actorId`/`operation` from an outbox payload | call the new signatures; read the record line (the keys are there, from the envelope) |
| 025/BC-5 | `RetainLocalDays` deletes old files of **every** instance of the game in the directory (FR-050) | operators who shared one directory between deployments of the same game id, or between games `x` and `x-y` | one analytics directory per deployment |

Additive: `IMaintenanceScanStore`, `KeyScanQuery`, `AnalyticsFieldOmission`, `AnalyticsEventType.Omit`,
`AnalyticsFields.Omit`, `AnalyticsFileNames.GamePrefix` / `IsGameDataFile`, the `IMaintenanceScanStore` constructor rule (a new type, no
existing code uses it). Wire, SDK, error codes, receipts' shape, `--provision`, collections, indexes: unchanged.

## zh-pvp upgrade items (`deadgate-server` at `ba381cc`; part of the combined v0.7.0 → v0.8.1 checklist)

1. **Touch (025/BC-1, FG-060).** `tests/ZhPvp.Tests/Support/CountingKeyValueStore.cs:8-14` add `KvOperation.Touch`, `:22` implement
   `TouchAsync` (count, run `Before`, forward; record the expiry in `WriteExpiries` like a write). Replace the Get + CAS Replace of
   `src/ZhPvp.Game.Adapters/Ghosts/GhostStore.cs:157-179` (`RenewDirectoryAsync`) with `return await store.TouchAsync(DirectoryKey(pool),
   expiry, cancellationToken);` and delete the FG-060 marker (`:172`) and the doc comment about the lost CAS (`:158-160`).
   `GhostOutboxConsumer.cs:146-156` keeps its fallback (`false` → `SetDirectoryCountAsync`). `GhostDirectoryKeepAlive.cs` may stay (the
   throttle still saves a KV op per delivery) — game choice. Tests `tests/ZhPvp.Tests/Game/GhostConsumerTests.cs:359`, `:365`, `:377`:
   expect one `Touch` on `gdir` instead of `Get` + `Replace`. `docs/pcr/game.md:139-142`, `:557`, `:577`: "gia hạn = Touch".
2. **Key scan (FG-061).** No workaround to remove. Optional (owner decided no job, DG-395 Q1): a lease job over
   `GhostCollections.Index`/record keys with `IMaintenanceScanStore` could clean orphans (`docs/KNOWN_LIMITATIONS.md:64-65`); the
   `RecordTtlDays ≥ 1` rule stays either way.
3. **Envelope operation / actor (025/BC-3, FG-064 a).** `src/ZhPvp.Game/GameAudit.cs`: delete `OperationField` (`:24-25`) and the `op`
   member of `Fields` (`:89`); `Record` (`:50-55`) adds the detail as is. The marker `:16` goes. The best-effort take-over events
   (`src/ZhPvp.Game.Adapters/Account/LinkTakeOverWriter.cs:229-231`, `TryEmit`) get no envelope operation: pass `operation` as a field
   there (kept on emitted events, FR-033) until slice 028 turns the take-over into a command. Tests:
   `tests/ZhPvp.Tests/Game/GameAuditTests.cs:36-39` (reserved names: `operation`, `actorId`, no `op`), `:62-63`, `:98`, `:143`, `:157`;
   `tests/ZhPvp.Tests/Support/AuditEvents.cs:59-60`, `:79` read `operation` from the line.
4. **Omit empty (FG-064 b).** `GameAudit.cs:27-39`: each type `new(...) { Omit = AnalyticsFieldOmission.Empty }`; delete `Prune`
   (`:101-137`) and the prune loop of `Fields` (`:90-96`). Keep serializing the detail with the game's `DetailOptions` (`:44-47`, enums
   as camelCase names) and pass the `JsonObject`: the framework serializes a POCO with web defaults (enums as numbers). Difference:
   empty items **inside arrays** are kept now (`GameAuditTests.cs:62` case: check the expected JSON).
5. **Retention (025/BC-5, FG-064 d).** `docs/DEVOPS_CONTAINER.md:285` (O2): a Deployment with changing `HOSTNAME` is cleaned by
   `RetainLocalDays`; StatefulSet / fixed `OBSERVABILITY__INSTANCEID` is still needed for distinct concurrent writers (`:148`, `:248`),
   not for cleanup; one directory per deployment. `docs/pcr/game.md:1111`, `:1442` if they describe the old rule.
6. **Ledger payload (025/BC-4).** `tests/ZhPvp.Tests/Support/LedgerEvents.cs:32` reads ledger fields from the outbox payload: a test
   that expected `actorId` there (GM-run command) reads the record line instead. None found at `ba381cc` (grep `"actorId"` in
   `tests/`).
7. **Friction log.** FG-060, FG-061, FG-064 a/b/d → `fixed-in-v0.8.1`, then `workaround-removed` after steps 1, 3, 4, 5; FG-064 c stays
   open for slice 028; FG-064 e stays "decided: keep fsync, SSD".

## Success Criteria

- **SC-001** Touch: conformance cases green on in-memory and File; on Couchbase the expiry read back equals the touched one (V-CB10).
- **SC-002** Scan: a pass over 2 500 keys yields each key exactly once (order not asserted) on in-memory and File; on Couchbase the
  same test passes and the keys/second of a full pass over 100 000 keys is measured and written in PCR platform §27 (V-CB11).
- **SC-003** Every outbox analytics line has `operation`; `ledger` / `dev_command` lines parse to the same key/value set as at `v0.8.0`;
  receipt goldens (`receipt-golden-unscoped`, `receipt-golden-iap-*`) unchanged.
- **SC-004** An `Empty` type stores the pruned payload; every `Null` type is byte-for-byte `v0.8.0`.
- **SC-005** Retention deletes another instance's old file and keeps everything inside the window, other games' files and lock files.
- **SC-006** zh-pvp can delete the Get + Replace renewal, the `op` field and its prune (release-notes checklist read against the game).
- **SC-007** Release build `--no-incremental` 0 warnings; full suite green on in-memory and File; Couchbase rows run at the gate.

## Defaults applied (owner may override)

- [DEFAULT] `TouchAsync` is abstract (no fallback implementation) (FR-001).
- [DEFAULT] Touch `null` = never expires; zero / negative refused (FR-002).
- [DEFAULT] Touch refuses the same collections as every KV write (FR-005).
- [DEFAULT] Couchbase touch without durability (SDK has none for touch) (FR-007).
- orchestrator decision 2026-12-05 (replaces the sorted-page default): scan = one unordered, streamed pass (`IAsyncEnumerable<string>`),
  keys only, exactly once for documents present for the whole pass, resumption by the caller (idempotent per-key work, restart the
  pass); Couchbase `PrefixScan` / `RangeScan` with ids only, streamed (FR-010..FR-016).
- [DEFAULT] Separate `IMaintenanceScanStore` interface; keys only; empty prefix = whole collection; any collection (FR-010..FR-012, FR-019).
- [DEFAULT] No startup check of the Couchbase server version for the scan (FR-016).
- [DEFAULT] `operation` on every outbox line; `actorId` only when actor ≠ player; nothing on emitted events; no emitter change
  (FR-030..FR-032).
- [DEFAULT] `operation` / `actorId` reserved only on records whose envelope writes them (FR-033).
- [DEFAULT] `ledger` / `dev_command` keep `schemaVersion` 1 (line keys and values unchanged) (FR-034).
- [DEFAULT] Omission is an enum on the event type; `Empty` keeps numbers and array positions (FR-040, FR-041); framework types keep
  `Null` (FR-044).
- [DEFAULT] Retention in the sink (no job), over every instance of the game, lock files kept, option name kept (FR-050, FR-053).

## Questions blocking implementation

None.

## Assumptions

- Couchbase Server 7.6+ in every Couchbase environment of zh-pvp (the framework gate ran EE 7.6.13; docs name 7.6.x).
- `GameServerFrameworkVersion` and the Unity package are bumped at the round close (0.8.1), not by this slice.
- zh-pvp resets its databases at the bump: no receipt written by 0.8.0 with a `dev_command` / `ledger` payload is pending across the
  upgrade (even if one were, its line would carry the field twice-equal and the collision rule would drop the field with one Error line).

## Out of Scope

FG-064 c (at-least-once analytics outside the runner, slice 028); FG-064 e code (fsync per event type — owner keeps the guarantee); a
framework job that uses the scan; removing the `v0.7.0` legacy ledger consumer; a durable (sub-document) touch; `GetAndTouch`; a scan that
returns content; deleting stale analytics lock files; any wire, SDK or GM console change.
