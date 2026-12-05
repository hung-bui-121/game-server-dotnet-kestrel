# Research: 025 store-analytics

Read on `improve-r3` @ `c4d5824` (tag `v0.8.0`, 2026-12-05). Paths are relative to the framework root; short forms: `pers/` =
`src/GameServer.Platform/Persistence/`, `cb/` = `src/GameServer.Platform.Couchbase/`, `ls/` = `src/GameServer.Platform.LocalStore/`,
`ana/` = `src/GameServer.Platform/Analytics/`, `obsa/` = `src/GameServer.Platform.Observability/Analytics/`. Game repository
`D:\mpsworkspace\deadgate-server` read at `ba381cc` (read-only): friction log `docs/framework-feedback/FRICTION_LOG.md` FG-060
(l. 989), FG-061 (l. 1003), FG-064 (l. 1059). The friction log cites `v0.7.0` paths; every reference below is the current code.

## R1 — Key-value store and expiry today (FG-060, FR-001..FR-009)

**Facts (current code).**

| # | Place | File:line | What it does |
| --- | --- | --- | --- |
| 1 | Interface | `pers/KeyValueStore.cs:11-26` | `GetAsync`, `InsertAsync(key, content, expiry)`, `ReplaceAsync(existing, content, expiry)` (CAS), `RemoveAsync(key)`, `RemoveAsync(existing)` (CAS, slice 019). No member changes the expiry alone |
| 2 | Write guard | `pers/KeyValueStore.cs:34-53` (`KeyValueCollections.EnsureWritable`) | refuses `receipts`, `pa_*` (CMD-05), `gm_audit` (SEC-14), transaction-only collections (DAT-04) |
| 3 | Couchbase get | `cb/CouchbaseDocumentStore.cs:91-103` | `StoredDocument(key, content, cas)`; the expiry is not read |
| 4 | Couchbase insert / replace | `cb/CouchbaseDocumentStore.cs:391-410`, `:412-431` | `Durability(Majority)`; expiry sent only when given. A replace without expiry clears the stored one (SDK default, no `PreserveTtl`) — the game relies on it (`GhostStore.cs:21` "a replace without one clears the document's expiry") |
| 5 | Couchbase remove | `cb/CouchbaseDocumentStore.cs:433-465` | `DocumentNotFound` swallowed / false |
| 6 | "No expiry" constant | `cb/CouchbaseDocumentStore.cs:43-44` | `TimeSpan.Zero` = never expires (Couchbase rule) |
| 7 | In-memory get / insert / replace / remove | `ls/InMemoryDocumentStore.cs:242-250`, `:252-268`, `:270-287`, `:289-320` | under `_lock`; `Live(key)` (`:597-601`) hides an expired entry; every write is `Write(key, content, expiresAt)` (`:531-544`), which bumps the version (the CAS handle) |
| 8 | Expiry math | `ls/InMemoryDocumentStore.cs:628` (`ExpiresAt`), `:604` (`IsLive`) | `clock.UtcNow + expiry`; null = none |
| 9 | File store | `ls/FileStore/FileDocumentStore.cs:9-15`, `:36` | an `InMemoryDocumentStore` with `IDocumentPersistence` (`ls/FileStore/IDocumentPersistence.cs:10-17`): every `Write` persists `{key, expiresAtUtc, content}` (`ls/FileStore/FileDocumentFormat.cs:10`, `:23-27`) before it is visible. A touch is therefore a rewrite of one file — nothing File-specific to build |
| 10 | DI | `cb/CouchbaseServiceCollectionExtensions.cs:22-30`, `ls/InMemoryServiceCollectionExtensions.cs:16-33`, `ls/FileStore/FileStoreServiceCollectionExtensions.cs:61-72` | one instance behind every store interface |
| 11 | Implementers outside the stores | `tests/GameServer.Gm.Tests/GateEvaluatorTests.cs:16` (`ScriptedStore`), `tests/GameServer.Platform.Web.Tests/CountingStore.cs:164-198` (decorator), `tests/SampleGame.Tests/StagingInMemoryStore.cs:14` (wrapper); game: `tests/ZhPvp.Tests/Support/CountingKeyValueStore.cs:22` (decorator, `KvOperation` enum `:8-14`) | a new interface member breaks each of them at compile time |
| 12 | Conformance suite | `tests/GameServer.Platform.Tests/Persistence/StoreConformanceTests.cs:12-23` (base), KV cases `:181-224`; subclasses `InMemoryDocumentStoreTests.cs:7`, `FileStoreConformanceTests.cs:13` (reopen invariant after every case), `tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseStoreConformanceTests.cs:9` | expiry is checked per store: fake clock in memory, `CouchbaseReceiptExpiryTests.ExpiryOfAsync` (`:68-69`) on Couchbase |

**Game workaround** (`deadgate-server` `ba381cc`): `src/ZhPvp.Game.Adapters/Ghosts/GhostStore.cs:157-179` (`RenewDirectoryAsync`: Get +
CAS Replace of the same content, marker `:172`), throttled to 1 / day / pool / instance by
`src/ZhPvp.Game.Adapters/Ghosts/GhostDirectoryKeepAlive.cs:14-40`, called from `GhostOutboxConsumer.cs:146-156` (step 4b); tests
`tests/ZhPvp.Tests/Game/GhostConsumerTests.cs:359`, `:365`, `:377`.

**Couchbase SDK check** (`CouchbaseNetClient` 3.10.0, `Directory.Packages.props:3`; XML doc of
`D:\devcache\nuget\couchbasenetclient\3.10.0\lib\net8.0\Couchbase.NetClient.xml`):

- `ICouchbaseCollection.TouchAsync(string id, TimeSpan expiry, TouchOptions)` — "updates the expiration of a document … without
  modifying or returning its value" (l. 20675); `TouchWithCasAsync` returns the new CAS (l. 20684); `GetAndTouchAsync` (l. 20694).
- `TouchOptions` has only `RequestSpan`, `RetryStrategy`, `Timeout`, `CancellationToken` (l. 22272-22295): **no durability level**.
  Every other KV write of the store uses `Majority` (row 4).
- A missing document → `DocumentNotFoundException` (as `GetAsync`, row 3). A touch changes the CAS (server behaviour; the SDK's
  `TouchWithCasAsync` exists for that reason) → VERIFY V-CB10.
- Expiry > 30 days is converted by the SDK to an absolute Unix time (same path as `InsertOptions.Expiry`, already used by the game
  with `RecordTtlDays + 2` days) → VERIFY V-CB10 with 90 days.

**Decision.**

1. `IKeyValueStore.TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken)` → `Task<bool>`: true when a live document had its
   expiry set, false when absent or expired (proposal FG-060 as written). Abstract member, no default interface implementation
   **[DEFAULT]**: a decorator that inherited a Get + Replace fallback would silently change what it counts or injects (row 11).
2. `expiry` null = "never expires" (Couchbase `TimeSpan.Zero`), like `InsertAsync`/`ReplaceAsync` null **[DEFAULT]**; `TimeSpan.Zero` or
   negative → `ArgumentOutOfRangeException` (zero is ambiguous on Couchbase, negative is meaningless).
3. Same refusals as the other writes (`EnsureWritable`, row 2) **[DEFAULT]**: touching a receipt would fight the outbox relay's expiry
   (019 FR-003); a `pa_*` or transaction-only document is written by transactions only.
4. Couchbase: plain `TouchAsync` (no durability, `TouchOptions` has none) **[DEFAULT]**; documented: a failover right after the touch
   can lose the new expiry (the document then expires at the old time). A durable alternative (sub-document `MutateIn` with an xattr
   spec + `Expiry` + `Durability(Majority)`) writes an xattr and is not worth it for an expiry renewal.
5. The touch changes the CAS / in-memory version: a `StoredDocument` read before it no longer matches (`ReplaceAsync`/`RemoveAsync(existing)`
   → false). Pinned in the conformance suite on all three stores (in-memory: one `Write` = new version, row 7).
6. In-memory / File: under `_lock`, `Live(key)` null → false; else `Write(key, sameContentInstance, ExpiresAt(expiry))` (the File store
   persists one file; content not cloned, persistence only reads it, `IDocumentPersistence.cs:16`).

**Traps.** `Write` runs `RemoveExpiredIfDue` (`:533`) — harmless. `InMemoryDocumentStore` exposes `IKeyValueStore` members explicitly
(`IKeyValueStore.InsertAsync`, `:252`): add `TouchAsync` the same way. `Faults.ThrowIfUnavailable()` is called only by reads
(`:245`); keep the touch like the other KV writes (no fault hook) — tests needing a faulted touch use a decorator.

## R2 — Listing keys without an index (FG-061, FR-010..FR-022)

**Facts.**

| # | Place | File:line | What it does |
| --- | --- | --- | --- |
| 1 | Maintenance queries | `pers/MaintenanceQueries.cs:133-142` (`IMaintenanceQueryStore`), `DueQuery` `:39-112`, `ReferenceQuery` `:122-130`, rules `:154-183` (`MaxLimit = 1000` `:157`, collection / field validation via `PagedQuery`) | N1QL (Couchbase) at `RequestPlus`, each query needs an index (PERF-07); `ReferenceQuery` pages by `AfterKey` in key order |
| 2 | Couchbase reference query | `cb/CouchbaseDocumentStore.cs:307-337`, statement `:384-387`; keyspace-not-found → `CollectionNotProvisionedException` `:330-333`, `:340-341` | ordered by `META().id`, `> $after` |
| 3 | In-memory reference query | `ls/InMemoryDocumentStore.cs:128-146` | `EnsureCollection` (unprovisioned → `CollectionNotProvisionedException`), `IsLive`, `string.CompareOrdinal` order |
| 4 | Consumers | `src/GameServer.Platform/Privacy/AccountPurgeService.cs:25`, `PlayerDataEraser.cs:18-28`, `AccountDeletionRecords.cs:127`, `src/GameServer.Modules.Identity.Adapters/AccountPurgeJob.cs:21` | jobs only |
| 5 | DI | same rows as R1 row 10 (`IMaintenanceQueryStore` at `cb/…Extensions.cs:29-30`, `ls/InMemory…:19`, `:33`, `ls/FileStore/…:64`, `:72`) | |
| 6 | Constructor rule | `src/GameServer.Platform/Registry/ConstructorDependencies.cs:36-59` (`Forbidden`, `IKeyValueStore` `:39`, `IMaintenanceQueryStore` `:41`) | query handlers, scope resolvers, self-granting resolvers may not take a store |
| 7 | Keys | `pers/DocumentStore.cs:6` (`DocumentKey(Collection, Key)`), no charset rule; File store encodes any UTF-8 (`ls/FileStore/FileKeyCodec.cs:6-10`); Couchbase keys ≤ 250 bytes | |

**Couchbase SDK check (3.10.0).** `ICouchbaseCollection.ScanAsync(IScanType, ScanOptions?)` → `IAsyncEnumerable<IScanResult>` is in
the assembly (no XML doc for the method; `ScanAsync` present in `Couchbase.NetClient.dll`); scan types `PrefixScan(string)`,
`RangeScan(ScanTerm from, ScanTerm to)` with `ScanTerm.Inclusive/Exclusive` (XML l. 22845-22935, 23028-23056), `SamplingScan`;
`ScanOptions.IdsOnly(bool)` (l. 22969), `ItemLimit`, `ByteLimit` (per batch, per vbucket stream, l. 22995-23004), `TimeLimit`,
`ConsistentWith(MutationState)`, `Token(CancellationToken)`; `IScanResult.Id`, `ExpiryTime`, `Cas`. Server side: KV range scan needs
**Couchbase Server 7.6+** (the gate ran EE 7.6.13; docs name 7.6.x, `docs/guides/local-real-env-testing.md:14`); an older server →
`FeatureNotAvailableException` (type present in the dll). The scan runs one stream per vbucket (1024) concurrently: **results are not
globally ordered** (each vbucket stream is in key order, the merge is not). The scan reads a snapshot per vbucket: a document written
during the scan may or may not be seen (`ConsistentWith` would make it wait for given mutations). Couchbase's guidance: range scans are
for small collections or one-off jobs, not the request path. Runtime role needed: `Data Reader` on the scope (the runtime identity has
it, `docs/pcr/platform.md:888`) → VERIFY V-CB12.

**Options for paging semantics.**

| Option | Contract | Couchbase cost per page | Resumable across runs | Same on all stores |
| --- | --- | --- | --- | --- |
| A stream | `IAsyncEnumerable<DocumentKey>`, unordered, at-least-once, no cursor | one scan in total | no (a run that stops starts again) | order differs |
| B opaque continuation | batch + token (vbucket progress) | proportional to the batch | only while the vbucket map is stable; token format store-specific | no |
| **C sorted page by key** | keys > `AfterKey` with the prefix, ascending UTF-8 byte order, at most `Limit`; exactly once for documents present for the whole paging | scan of every key > `AfterKey` with the prefix (ids only) keeping the `Limit` smallest (bounded heap) | yes (the job keeps the last key) | yes |

**Decision: A, one unordered streamed pass (orchestrator decision 2026-12-05; supersedes the C default below).** Slice 026 runs this
scan over every `pa_*` collection — every player — for a census / bulk upgrade, so the C cost (~`N² / (2 × Limit)` ids per full pass:
~5 M ids for 100 000 keys, ~5 G ids for 10 M players) is unacceptable. The contract becomes:

1. `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery query, CancellationToken)` → `IAsyncEnumerable<string>`: enumerating it runs one
   complete pass over the keys of `query.Collection` that start with `query.Prefix` (empty = whole collection); keys only; order
   unspecified (in-memory and File may yield ordinal order, tests and docs never rely on it); every matching document that exists for
   the whole pass is yielded exactly once (the "at-least-once" of option A above is tightened: a KV range scan visits each vbucket
   once and each key once per vbucket); documents created / removed during the pass may or may not appear; expired documents are
   skipped where the store knows it. Cancellation stops the pass.
2. `KeyScanQuery(string Collection, string Prefix = "")`: no `Limit`, no `AfterKey`, no `CompareKeys`. Validation (collection rule,
   prefix non-null and ≤ 250 UTF-8 bytes) is thrown by the call itself, before enumeration; store errors (unprovisioned collection,
   old server, cancellation) surface from the enumeration.
3. Resumption is the caller's concern: a lease job doing per-key work must make that work idempotent and may restart a pass after a
   crash or a lost lease (no cursor; a vbucket-progress token would be store-specific and break on rebalance — option B).
4. Couchbase: `PrefixScan(prefix)` (empty prefix: `RangeScan()` = whole collection), `ScanOptions().IdsOnly(true).Token(ct)`, ids yielded
   as the SDK streams them — no client-side buffering of the collection, no client-side sort. Cost: each matching id read once,
   linear; the gate measures keys/second of a full pass over 100 000 keys (V-CB11). In-memory / File: snapshot of the matching live
   keys under the lock (they already hold every document in memory), yielded outside it.
5. Kept from the C design: separate interface, Couchbase 7.6+ with a clear `NotSupportedException` on older servers (no startup check),
   forbidden in query handlers / scope resolvers / grant resolvers (`ConstructorDependencies`), any collection may be scanned.
6. Implementation finding (slice 025 gate, EE 7.6.13): the KV range scan reads each vbucket's **on-disk** snapshot. Right after
   a 100 000-document burst a pass saw 55 823 keys (the rest still in the disk write queue, drained at ~1 500 items/s on the test
   machine); with a backlog in that queue, a pass right after plain inserts saw none of them. A probe (200 keys) showed that even a
   `PersistToMajority` write is not visible at once: the scans right after the acks saw 184, 191, 197, then 200; a scan
   `ConsistentWith` the writes' mutation tokens waited until all were visible (45 s for 200 plain inserts on that disk), after
   which every plain scan saw them. On Couchbase, "exists for the whole pass" therefore means "in the vbuckets' scan snapshot
   before the pass starts" (persisted, plus a short lag); the contract, PCR §27 and the consumer guide say so, jobs skip a key
   whose read returns null and rely on the next pass, and the gate tests write without durability and then poll a plain scan until
   it shows their writes (`CouchbaseScanWrites`). A `ConsistentWith` wait is no option: with the 100 000 tokens of the V-CB11
   burst its `RangeScanCreate` never answered (15 min timeout, disk queue drained after 2.5 min; SDK 3.10). No product change: the
   store API takes no mutation state (a job has no tokens of other writers).

**Superseded default (kept for the record): C [DEFAULT].** Same contract as `ReferenceQuery` (key order, `AfterKey`, `Limit` 1..1000), so a job pages the same way
whichever query it uses and can persist its cursor; identical results on in-memory, File and Couchbase (testable in the conformance
suite). Cost on Couchbase: each page transfers every matching id above the cursor (ids only); a full pass over `N` keys costs about
`N² / (2 × Limit)` ids — for `N = 100 000`, `Limit = 1000`: ~5 M ids, measured at the gate (V-CB11) and documented with the number. The
API is for lease jobs over moderate collections; a job over millions of documents still needs a field + index (`ReferenceQuery`).

Details of the superseded C design (items 1–3 and the cost no longer apply; 4–7 still do):

1. **Interface** `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery query, CancellationToken)` → `Task<IReadOnlyList<DocumentKey>>`,
   separate from `IMaintenanceQueryStore` **[DEFAULT]** so a custom maintenance store (e.g. `StagingInMemoryStore`) does not break;
   `KeyScanQuery(string Collection, string Prefix, int Limit, string? AfterKey = null)` with `Validate()` (collection rule of row 1,
   prefix non-null and ≤ 250 UTF-8 bytes, `AfterKey` null or 1..250 bytes, limit 1..1000). Empty prefix = the whole collection
   **[DEFAULT]**. Keys only (the job reads what it needs with `IKeyValueStore.GetAsync`) **[DEFAULT]**.
2. **Order**: ascending by the UTF-8 bytes of the key (the server's order) **[DEFAULT]**, exposed as public
   `KeyScanQuery.CompareKeys(string, string)` (compare by Unicode scalar values = UTF-8 byte order). `string.CompareOrdinal` (row 3)
   differs only for supplementary characters vs U+E000–U+FFFF; the in-memory scan uses `CompareKeys`, so the two never disagree.
3. **Couchbase**: `AfterKey` null or below the prefix → `PrefixScan(prefix)`; else `RangeScan(ScanTerm.Exclusive(AfterKey), <prefix
   end>)`; `ScanOptions().IdsOnly(true).Token(ct)`; client keeps the `Limit` smallest ids `> AfterKey` that start with the prefix
   (bounded max-heap with `CompareKeys`), sorts, returns. How the SDK encodes `PrefixScan`'s upper bound (raw `0xFF` byte) decides whether
   a `RangeScan` with a string `to` term can express "end of prefix": if not, the implementation uses `PrefixScan` and filters `> AfterKey`
   on the client (VERIFY V-CB11 decides; same contract either way). Empty prefix: `RangeScan(Inclusive(""), <max>)` or `PrefixScan("")`
   — VERIFY V-CB11.
4. **Errors**: collection missing → `CollectionNotProvisionedException` (as row 2; SDK `CollectionNotFoundException`, or — as for every
   KV operation on SDK 3.10 — a timeout whose retry reasons say `CollectionNotFound`, `CouchbaseCollectionProbe.IsUnknownCollection`);
   `FeatureNotAvailableException` → `NotSupportedException("KV range scan needs Couchbase Server 7.6 or later … Fix: …")`
   **[DEFAULT: no startup version check]** — only hosts that call the scan care.
5. **Visibility**: expired documents are not returned (in-memory `IsLive`; Couchbase — VERIFY V-CB12); a document written during the
   call may be missing (snapshot per vbucket); documented "a job never relies on seeing what it just wrote".
6. **DI**: the three store extensions register `IMaintenanceScanStore` → the store instance (rows 5). `ConstructorDependencies.Forbidden`
   gains `IMaintenanceScanStore` (row 6).
7. **Scope**: any provisioned collection, `pa_*` and `receipts` included (read-only) **[DEFAULT]**; documented cost.

**Traps.** `InMemoryDocumentStore.EnsureCollection` takes a `DocumentKey` (`:585-592`): call it with `(collection, "")` like
`QueryReferencesAsync` (`:134`). `StagingInMemoryStore` (SampleGame tests) wraps the in-memory store for Staging hosts and does not
register the new interface: nothing in the framework resolves `IMaintenanceScanStore`, so only a test that adds a scanning job needs it.

## R3 — The analytics envelope and the outbox delivery (FG-064 a, FR-030..FR-037)

**Facts.**

| # | Place | File:line | What it does |
| --- | --- | --- | --- |
| 1 | Delivery | `src/GameServer.Platform/Outbox/OutboxEntry.cs:9-15` (`OutboxDelivery(Entry, ReceiptId, PlayerId, ActorId, Operation, CommittedAtUtc)`), built from the receipt `OutboxRelay.cs:243` | operation and actor available to every consumer |
| 2 | Analytics consumer | `ana/AnalyticsOutboxConsumer.cs:21-45` (envelope `:37-43`) | uses `PlayerId`, `CommittedAtUtc`, `ReceiptId`; drops `Operation`, `ActorId` |
| 3 | Envelope | `ana/AnalyticsSinks.cs:51-57` (`AnalyticsEnvelope(Type, EventId, UserId, OccurredAtUtc, ReceiptId, Fields)`) | public positional record |
| 4 | Formatter | `ana/AnalyticsRecordFormatter.cs:50-80` (key order: `event`, `schemaVersion`, `eventId`, `gameId`, `environmentId`, `userID`, `{time}`, `{time}Utc`, `timeZone`, `utcOffset`, `receiptId`?), fields `:82-123`, collision rule `:125-139` (field named like an envelope key → ignored, one Error per event type) | |
| 5 | Emitted events | `ana/AnalyticsPipeline.cs:78-99` (`TryEmit` → envelope without receipt), interface `ana/AnalyticsSinks.cs:32-42` | login, resume, game `TryEmit` (Dead Gate `LinkTakeOverWriter`) |
| 6 | `dev_command` fields | `src/GameServer.Core/Analytics/DevCommandAnalytics.cs:21-37` (`operation`, `actorType`, `actorId` when ≠ player); added by `CommandRunner.cs:390` and the kit `src/GameServer.TestKit/CommandContextDouble.cs:544` | duplicates the receipt's operation and actor |
| 7 | `ledger` fields | `src/GameServer.Modules.Economy/EconomyAnalytics.cs:21-43` (`actorId` when ≠ player); callers `EconomyOperations.cs:142`, `src/GameServer.Modules.Economy.Adapters/LedgerAnalytics.cs:66-72` (legacy `v0.7.0` ledger consumer) | duplicates the receipt's actor |
| 8 | Receipt actor after purge | `src/GameServer.Platform/Privacy/PurgeRewrites.cs:20-50` (`Anonymize`: every string equal to the player id → the anonymous id, also `actorId`) | after purge actor = player = `anon_…` |
| 9 | Actor ids | `src/GameServer.TestKit/CommandContextDouble.cs:634` (GM actor id = staff id), account creation `src/GameServer.Platform/Commands/AccountWriterCreation.cs:204-210` (operation `AccountCreation.Operation`) | staff ids already reach `ledger`/`dev_command` today |
| 10 | Data-team doc | `docs/guides/analytics.md:33-49` (common fields), `:92-117` (`ledger`, `dev_command`) | |

**Game workaround:** `deadgate-server` `src/ZhPvp.Game/GameAudit.cs:16` (marker), `:24-25` (`OperationField = "op"`), `:80-99`
(`{op, ...detail}`); tests `tests/ZhPvp.Tests/Game/GameAuditTests.cs:36-39` (reserved names), `:62-63`, `:143`, `:157`;
`tests/ZhPvp.Tests/Support/AuditEvents.cs:59-60`, `:79`.

**Decision.**

1. Envelope gains `operation` and `actorId`, written after `receiptId`, **for outbox events only** (they come from the receipt);
   `operation` always, `actorId` only when the receipt's actor differs from its player (the rule `ledger` and `dev_command` already
   apply, rows 6-7) **[DEFAULT]**. Emitted events (row 5) carry neither — no `IAnalyticsEmitter` change **[DEFAULT]**: events outside
   the runner are slice 028's (FG-064 c), and the Dead Gate take-over writer becomes a command there.
2. `AnalyticsEnvelope` gains `string? Operation = null, string? ActorId = null` (positional, last). The consumer sets `Operation =
   delivery.Operation`, `ActorId = delivery.ActorId == delivery.PlayerId ? null : delivery.ActorId` (ordinal).
3. Collision rule per record: a type field named `operation` / `actorId` is ignored (existing Error, once per type) **only when the
   envelope writes that key for this record** **[DEFAULT]**; an emitted event may still carry such a field (Dead Gate's best-effort
   `audit_account` keeps the same column name until 028).
4. `ledger` drops its `actorId` field and `dev_command` its `operation` and `actorId` fields: the envelope writes the same keys with the
   same values, so every record line keeps its key set and values (only the key position moves into the envelope block) and the
   **schema versions stay 1** **[DEFAULT]**; receipts get smaller. `EconomyAnalytics.Fields(source, resource, delta, balanceAfter)` and
   `DevCommandAnalytics.Fields(ActorType)` lose their player/actor parameters (compile break, 025/BC-4).
5. Privacy: after purge the receipt's actor equals its player (row 8) → no `actorId`; a GM / system actor id is what `ledger` writes
   today. No new personal data in the files.

**Traps.** `AnalyticsRecordFormatterTests.Payment_reproduces_the_data_model_example_byte_for_byte`
(`tests/GameServer.Platform.Tests/Analytics/AnalyticsRecordFormatterTests.cs:28`) builds the payment envelope by hand: with
`Operation = "iap.purchase"` the expected bytes gain `"operation":"iap.purchase"` after `receiptId`; keep a case without operation
(emitted shape). The receipt goldens (`tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-unscoped.json`,
`tests/SampleGame.Tests/Fixtures/receipt-golden-iap-*.json`) hold `ledger` / `payment` payloads of a player actor: no `actorId`
today, so they stay byte-for-byte (a moved `actorId` would only show for GM/system actors). Any test that pins `dev_command` payload
fields changes (grep `DevCommandFields`, `"actorType"`).

## R4 — Skipping empty fields (FG-064 b, FR-040..FR-046)

**Facts.** `AnalyticsOutbox.AddAnalyticsEvent` (`src/GameServer.Core/Analytics/AnalyticsEvents.cs:99-116`) serializes the fields with
`WhenWritingNull` (`:88-91`) and removes **top-level** null members of a `JsonObject` (`:109-113`); nested nulls inside a passed
`JsonObject` stay. The formatter drops null members again (`AnalyticsRecordFormatter.cs:88`, `:115`). `AnalyticsEventType` is a positional
record (`AnalyticsEvents.cs:12`) built by modules as a static (`IapAnalytics.cs:20`, `EconomyAnalytics.cs:15`, `LoginAnalytics.cs:33`,
`DevCommandAnalytics.cs:15`); the outbox consumer rebuilds it from the payload (`AnalyticsOutboxConsumer.cs:63`), so a type property
is not visible at delivery unless stored. Game rule (`GameAudit.cs:76-137`): recursive, drops null, `""`, `false`, `[]`, `{}`, keeps
numbers (0 too), **removes empty array items**.

**Decision.**

1. `public enum AnalyticsFieldOmission { Null = 0, Empty = 1 }` and `AnalyticsEventType.Omit { get; init; }` (default `Null` = today)
   **[DEFAULT]**; an enum leaves room (e.g. zero) without another bool.
2. `Empty`: recursively drop object members whose value is null, `""`, `false`, an empty array, or an object that is empty after
   dropping; numbers kept (0 included); **array items kept in position** (an object item is pruned of its members and may become `{}`;
   an array is dropped only when it has no item) **[DEFAULT]** — removing items changes positions (`[true, false, true]`); differs from
   Dead Gate's rule only for empty items inside arrays.
3. Applied once, in Core, at `AddAnalyticsEvent` (before `AddOutbox`: receipts shrink) via public `AnalyticsFields.Omit(JsonObject,
   AnalyticsFieldOmission)`; and in the formatter for emitted events whose type says `Empty` (fields serialized to a node first). The
   omission is **not** stored in the outbox payload (already applied).
4. Framework event types (`payment`, `ledger`, `dev_command`, `login`) keep `Null` (e.g. `isTest: false` stays) **[DEFAULT]**.

**Traps.** `Null` must stay byte-identical (goldens, `AnalyticsOutboxTests.A_json_object_keeps_its_order_and_loses_its_null_values`,
`tests/GameServer.Platform.Tests/Analytics/AnalyticsOutboxTests.cs:67`). Record equality of `AnalyticsEventType` now includes `Omit`
(no framework code compares types; grep `AnalyticsEventType` in `src/`: the four statics, the consumer, the pipeline, the file names).

## R5 — Retention across instance ids (FG-064 d, FR-050..FR-055)

**Facts.** `obsa/AnalyticsFileSink.cs:212-235` (`ApplyRetention`): enumerates `{gameId}-{instanceId}-*.jsonl` and deletes own files
(`AnalyticsFileNames.IsOwnDataFile`, `obsa/AnalyticsFileNames.cs:61-63`) whose UTC day < today − `RetainLocalDays`; runs at start
(`:174-175`) and at each UTC day change (`:79-86`); one `IOException` aborts the pass (`:231-234`). File names
`{gameId}-{instanceId}-{event}-{yyyyMMdd}.jsonl`, parsed from the right (`AnalyticsFileNames.cs:34-59`), game and instance sanitized
(`:15-19`); lock `.{gameId}-{instanceId}.lock` held with `FileShare.None` (`AnalyticsFileSink.cs:156-172`). Option
`ana/AnalyticsOptions.cs:40-41` ("this instance's own files"), validator `:74-77`, wiring `obsa/AnalyticsFileExtensions.cs:45`. Test
`tests/GameServer.Observability.Tests/AnalyticsFileSinkTests.cs:170-195` pins the old rule (an `inst-2` file is kept). Docs saying
so: `docs/guides/environments-and-local-run.md:523-527`, `docs/pcr/platform.md:1057-1060`, `:1065`, `docs/html/03-deploy.html:693`;
game `docs/DEVOPS_CONTAINER.md:285` (O2).

**Decision.**

1. Retention stays in the sink (no new job) and covers **every instance of the game** in the directory: a data file whose parsed owner
   starts with `Sanitize(gameId) + "-"` and whose UTC day < today − `RetainLocalDays` is deleted **[DEFAULT]**. Option name unchanged
   (025/BC-5).
2. Safe for live writers: a writer only appends to its current UTC day's file; the oldest deleted day is ≥ `RetainLocalDays` (≥ 1) days
   before today, so no live process writes it (clock skew < 1 day). An idle writer keeps no handle on an older day (handles close at the
   first batch of a new day, `:81-85`) — on Linux an unlinked open file would lose data; documented.
3. One file failing (concurrent delete by another pod, permission) no longer aborts the pass: per-file `try/catch`, one Warning per pass
   with the count; `File.Delete` of a missing file is a no-op (two pods racing).
4. Lock files of dead instances are **not** removed **[DEFAULT]** (0 bytes; deleting a held lock on Linux would let a second writer in).
5. One Information line per pass that deleted files: count, of which other instances.
6. Prefix ambiguity: a game id `x` matches files of a game `x-y` (owner `x-y-pod1` parses as game `x`, instance `y-pod1`); two
   deployments of the same game id (beta, uat) sharing a directory delete each other's old files with the shortest retention. Rule
   documented: **one analytics directory per deployment** (already the volume rule, `docs/html/03-deploy.html:693`); risk Low (only
   files older than the retention the operator chose).

**FG-064 e** (owner 2026-12-04): unchanged — every batch with an outbox record `fsync`s before the ack; the directory must be on SSD /
block storage. Already written in `docs/pcr/platform.md:1045-1049`; 025 adds one line to the analytics guide and the consumer guide
(document only, FR-056).

## R6 — Cross-cutting constraints

- **Architecture:** Core gains only `AnalyticsFieldOmission`, `AnalyticsEventType.Omit`, `AnalyticsFields` (System.Text.Json, already
  referenced by `AnalyticsEvents.cs:1-3`) — `ArchitectureTests.Core_and_business_projects_are_independent_of_web_database_wire_and_logging`
  (`tests/GameServer.Architecture.Tests/ArchitectureTests.cs:113`) unchanged; the scan uses the SDK only in `cb/`
  (`Only_the_couchbase_adapter_uses_the_couchbase_sdk`, `:136`); the file sink stays in observability (`:220`).
- **Public API pins:** the server has none (grep `PublicApi` in `tests/`: only `tests/GameServer.Client.Tests/SdkPublicApiTests.cs`,
  the Unity SDK, untouched by 025). Breaking members are listed in the BC table instead; the constructor rule list is pinned by
  `ConstructorDependencies` tests (add the new type).
- **Wire / SDK / receipts / error codes:** unchanged (receipt payloads of `ledger` for GM/system actors and of `dev_command` get
  smaller; no new field).
- **Couchbase:** no new collection, index or `--provision` change; the scan needs Server 7.6+ and `Data Reader`.
- **Performance:** touch = 1 KV op instead of 2 (and no content transfer); `operation` adds ~30 bytes per outbox analytics line;
  omission runs only for `Empty` types; retention pass lists the directory once per day (unchanged).
- **Baseline:** v0.8.0 end: 3 854 tests (in-memory 3 721 passed / 133 skipped; File the same, `docs/releases/v0.8.0.md:593`); T001
  records the numbers at the spec commit.
- **Docs to update:** `docs/pcr/platform.md` §10 (capability table rows `:274`, `:283`), §16 (maintenance queries `:659-665`), §17 store
  semantic, §18 analytics (`:980-1066`), new §27; `docs/guides/analytics.md` §3, §5, §9, §2 (retention); `docs/guides/environments-and-local-run.md`
  §7.2 (`:515-537`); `docs/guides/consumer-guide.md` §11 step 7 (custom `IKeyValueStore`, `:1165`), new §18; `docs/html/03-deploy.html:693`
  (retention, instance id); `docs/html/01-gioi-thieu.html:661` and `02-them-command.html:703` only name `AddAnalyticsEvent` (no change).
