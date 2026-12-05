# Tasks: 025 store-analytics

Spec: `spec.md`; research with file:line: `research.md`. Owner decisions 2026-12-05 (round 3, `AgentMemories/features/improve-r3/00_summary.md`).
Two file-disjoint tracks: the **store track** (phases 1 → 2: `KeyValueStore.cs`, `MaintenanceScans.cs`, the three stores, DI,
conformance) and the **analytics track** (phases 3 → 4 share `AnalyticsRecordFormatter.cs`; phase 5 touches only the file sink and may run
in parallel with 3–4). The tracks may run in parallel worktrees; phase 6 (docs) needs both. Each phase ends with a commit and a green run
of the projects it touches (checkpoint). Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File (`GAMESERVER_TEST_STORE=File`).
Couchbase items (gate): T014, T026, T072 — run on the gate machine (Couchbase EE 7.6.13) if available, else they join the round gate list
of `docs/releases/v0.8.1.md`.

## Phase 0 — Baseline and pins (before any production change)

- [x] T001 Record the baseline at the spec commit: `--no-incremental` Release build 0 warnings; full suite totals on in-memory and File
  (v0.8.0 end: 3 854 tests, 3 721 passed / 133 skipped / 0 failed on both, `docs/releases/v0.8.0.md:593`). Done when: numbers written
  under this task (known flake: `TelemetryTests` timing cases under the full parallel run — rerun alone before calling it a failure).
  Effort S.
  — worktree `../gs-025-base` on `60006b6`: `--no-incremental` Release build 0 warnings / 0 errors; in-memory 3860 / 3727 passed /
  133 skipped / 0 failed; File 3860 / 3727 / 133 / 0 (no flake this time).
- [x] T002 Line-parity pin for `ledger` and `dev_command` (FR-034, SC-003): `tests/GameServer.Platform.Web.Tests/AnalyticsLineParityTests.cs`
  runs on a host with analytics files (fixed clock, ids): (a) a player `shop.buy`-style economy command (one `ledger` line), (b) the same
  resource change run by a GM actor (`ledger` with `actorId`), (c) a Dev command run by the player and (d) by a GM (`dev_command`).
  Each line is parsed and its **key → value set** (order-free; `eventId` kept) is compared with
  `tests/GameServer.Platform.Web.Tests/Fixtures/analytics-lines-v080.json`, generated at this commit with `UPDATE_GOLDEN=1` (the
  `GoldenFiles` helper of 024 T002). Done when: green on unmodified code; fixture committed; the expected **after-025** difference is only
  the extra `operation` key (written as an explicit allow-list in the test, enabled in T032). Effort M.
  — `AnalyticsLineParityTests` (runner on a TestHost, in-memory sink lines = file bytes, fixed clock and request ids): player
  `cheat.grant` (ledger + dev_command), GM `economy.adjust` (ledger with `actorId`), GM `cheat.grant` (ledger + dev_command with
  `actorId`) — 5 lines, keys sorted, compared order-free. **Deviation:** the player Dev command stands for (a) and (c) (one
  command writes both lines), a GM adjustment for (b); local fixture helper (Platform.Web.Tests does not reference the 024
  `GoldenFiles` of Platform.Tests). Fixture generated on `60006b6`; green on in-memory and File; a changed `balanceAfter` in
  the fixture fails it (checked, reverted). Allow-list `AddedByEnvelope = ["operation"]` (value = the command's operation).
- [x] T003 Confirm the receipt goldens hold no `actorId` / `dev_command` payload that 025 would change
  (`tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-unscoped.json`, `tests/SampleGame.Tests/Fixtures/receipt-golden-iap-*.json`).
  Done when: a note under this task lists the analytics payloads each golden holds and states "unchanged by 025" or names the one that
  must be regenerated (then regenerate it in the phase that changes it, with the reason in the commit). Effort S.
  — Goldens checked: `receipt-golden-unscoped.json` holds one game event (`golden_event`), `receipt-golden-iap-granted.json`
  `ledger` + `payment`, `receipt-golden-iap-parked.json` `payment`; all of a player actor. Their `actorId` / `operation` are the
  receipt's own top-level fields, no payload holds `actorId` or a `dev_command`: **unchanged by 025**.

Checkpoint 0: commit `test(analytics): line parity pin of ledger and dev_command before 025 (T002-T003)`.

## Phase 1 — Key-value touch (US1, FG-060, FR-001..FR-009)

- [x] T010 Interface and stores (FR-001..FR-007): `src/GameServer.Platform/Persistence/KeyValueStore.cs` adds
  `Task<bool> TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken)` with the XML doc of FR-001/FR-002/FR-007;
  shared argument check (`expiry <= TimeSpan.Zero` → `ArgumentOutOfRangeException`) as a static helper next to `KeyValueCollections`.
  `src/GameServer.Platform.Couchbase/CouchbaseDocumentStore.cs` (explicit member after `:431`): `EnsureWritable`, argument check,
  `collection.TouchAsync(key.Key, expiry ?? NoExpiry, new TouchOptions().CancellationToken(ct))`, `DocumentNotFoundException` → false.
  `src/GameServer.Platform.LocalStore/InMemoryDocumentStore.cs` (explicit member after `:287`): `EnsureOpen`, `EnsureWritable`, argument
  check, under `_lock`: `Live(key)` null → false, else `Write(key, entry.Content, ExpiresAt(expiry))`. Done when: Release build 0
  warnings with every implementer of T011 updated. Effort S.
  — As written: `TouchAsync` on `IKeyValueStore` (XML doc: not durable on Couchbase, changes the CAS, same refusals as writes) and
  `KeyValueExpiry.EnsureValidTouch` next to `KeyValueCollections`; explicit members in both stores. Release build 0 warnings.
- [x] T011 Other implementers (FR-008): `tests/GameServer.Platform.Web.Tests/CountingStore.cs:164-198` (`counts.Wrote()` + forward),
  `tests/GameServer.Gm.Tests/GateEvaluatorTests.cs:16` (`ScriptedStore`: scripted answer or `NotSupportedException` as its other
  unused members do), `tests/SampleGame.Tests/StagingInMemoryStore.cs:14` (forward to `_keyValue`). Grep `: IKeyValueStore`,
  `, IKeyValueStore` in `src/`, `tests/`, `samples/`, `templates/` = only these plus the two stores. Done when: build green. Effort S.
  — `CountingStore` counts a write then forwards, `GateEvaluatorTests.ScriptedStore` throws `NotSupportedException`,
  `StagingInMemoryStore` forwards; the grep finds no other implementer.
- [x] T012 Conformance (FR-004, FR-005, FR-009) in `tests/GameServer.Platform.Tests/Persistence/StoreConformanceTests.cs` (runs on
  in-memory, File — with the reopen invariant — and Couchbase):
  1. `Key_value_touch_keeps_the_content_and_reports_presence`: insert → touch(1 h) true, content equal; remove → touch false; never-written
     key → touch false and still missing;
  2. `Key_value_touch_changes_the_cas`: read → touch → `ReplaceAsync(read)` false, `RemoveAsync(read)` false; a fresh read replaces;
  3. `Key_value_touch_is_refused_where_writes_are`: `receipts`, `pa_counter` → `InvalidOperationException`;
  4. `Key_value_touch_refuses_a_zero_or_negative_expiry` (no store call: the key need not exist).
  Store-specific expiry checks: `tests/GameServer.Platform.Tests/Persistence/InMemoryDocumentStoreTests.cs` (fake clock: touch(1 h) on
  a document inserted with 1 min → alive after 30 min, gone after 61 min; touch(null) on one with 1 min → alive after a day; touch of an
  expired entry → false), `tests/GameServer.Platform.Tests/Persistence/FileDocumentStoreTests.cs` (touch, reopen, expiry kept; touch
  after expiry → false). Done when: green on in-memory and File. Effort M. Depends on T010, T011.
  — 4 conformance cases (case 4 a Theory, 0 and -1 s; `ParamName` "expiry"), `InMemoryDocumentStoreTouchTests` (3 cases, fake clock),
  File `A_touched_expiry_survives_a_restart_and_an_expired_document_cannot_be_touched`. Green on in-memory and File.
- [x] T014 **Gate item** — Couchbase touch (V-CB10): `tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseTouchTests.cs`
  with `CouchbaseReceiptExpiryTests.ExpiryOfAsync` (`:68-69`): insert with 1 h → touch(90 days) → expiry read ≈ now + 90 days (the SDK's
  > 30 days absolute-time path); touch(null) → no expiry; touch of a missing key → false; CAS changed (replace with the old handle false);
  the conformance cases of T012 pass on Couchbase (`CouchbaseStoreConformanceTests`). Done when: written and compiling; result recorded
  here or "not run: <reason>". Effort S. Depends on T012.
  — EE 7.6.13 local, `--parallel none`: `CouchbaseTouchTests` 4/4 (90-day expiry read back within 30 s) and
  `CouchbaseStoreConformanceTests` touch cases green (Touch + Conformance run 42/42). **V-CB10 passed.**

Checkpoint 1: commit `feat(store): IKeyValueStore.TouchAsync (025, FG-060)`; Platform, Platform.Web, Gm, SampleGame tests green on
in-memory and File.

## Phase 2 — Key scan (US2, FG-061, FR-010..FR-022)

Rewritten by the orchestrator decision 2026-12-05: one unordered, streamed pass (`IAsyncEnumerable<string>`) instead of sorted
`AfterKey` pages (spec FR-010..FR-021, research R2 "Decision: A").

- [x] T020 Types (FR-010, FR-011): new `src/GameServer.Platform/Persistence/MaintenanceScans.cs` with `IMaintenanceScanStore`
  (`IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery, CancellationToken)`), `KeyScanQuery(string Collection, string Prefix = "")`
  with `Validate()`, XML doc of FR-012/FR-016; reuse `MaintenanceQueryRules` (`MaintenanceQueries.cs:154-183`). Done when:
  `tests/GameServer.Platform.Tests/Persistence/KeyScanQueryTests.cs` — invalid collection, `Prefix` null, prefix of 251 UTF-8 bytes
  (multi-byte characters counted as bytes) → exceptions naming the part; a 250-byte prefix and the empty prefix are valid. Effort S.
  — As written; the interface XML doc also states the Couchbase on-disk snapshot caveat found at the gate (spec FR-012/FR-016,
  research R2 item 6). `KeyScanQueryTests` green.
- [x] T021 In-memory / File (FR-014, FR-017): `InMemoryDocumentStore` implements `IMaintenanceScanStore` (class declaration `:19-20`):
  `EnsureOpen`, `Validate` at the call; at enumeration, under `_lock`, `EnsureCollection(new DocumentKey(collection, ""))` and a
  snapshot of the live keys of the collection with the prefix (`StartsWith` ordinal), yielded outside the lock with
  `ThrowIfCancellationRequested` between keys. Register in `src/GameServer.Platform.LocalStore/InMemoryServiceCollectionExtensions.cs:16-33`
  and `src/GameServer.Platform.LocalStore/FileStore/FileStoreServiceCollectionExtensions.cs:61-72` (`RemoveAll` + `AddSingleton` → the
  store instance). Done when: build green; a host on each flavor resolves `IMaintenanceScanStore` to the same instance as
  `IKeyValueStore`. Effort S. Depends on T020.
  — As written (eager validation in `ScanKeysAsync`, lock snapshot in the iterator, ordinal order as an accident of the snapshot).
  `KeyScanJobTests.Every_flavor_resolves_the_scan_store_to_the_key_value_store_instance` green on in-memory and File.
- [x] T022 Couchbase (FR-015, FR-016, FR-017): `CouchbaseDocumentStore` implements `IMaintenanceScanStore` (declaration `:26-27`):
  `Validate` at the call; `collection.ScanAsync(prefix == "" ? new RangeScan() : new PrefixScan(prefix), new ScanOptions().IdsOnly(true)
  .Token(ct))`, each `IScanResult.Id` yielded as it streams (no buffering, no sort). Unknown collection
  (`CouchbaseCollectionProbe.IsUnknownCollection`) → `CollectionNotProvisionedException`; `FeatureNotAvailableException` →
  `NotSupportedException` with the FR-016 text and `Fix:`. Register in
  `src/GameServer.Platform.Couchbase/CouchbaseServiceCollectionExtensions.cs:22-30`. Done when: build green;
  `ArchitectureTests.Only_the_couchbase_adapter_uses_the_couchbase_sdk` green. Effort S. Depends on T020.
  — As written; manual enumerator loop so `IsUnknownCollection` → `CollectionNotProvisionedException` and
  `FeatureNotAvailableException` → `NotSupportedException` (FR-016 text) apply to every `MoveNextAsync`. Architecture tests green.
- [x] T023 Constructor rule (FR-018): `src/GameServer.Platform/Registry/ConstructorDependencies.cs:36-59` adds
  `typeof(IMaintenanceScanStore)`. Done when: a query-handler test in `tests/GameServer.Platform.Web.Tests/QueryStartupAndLimitTests.cs`
  (pattern of `:244`) with a handler taking `IMaintenanceScanStore` gets the line `… takes IMaintenanceScanStore 'scans'…`; existing
  dependency tests unchanged. Effort S. Depends on T020.
  — `QueryStartupAndLimitTests` handler `ScanHandler(IMaintenanceScanStore scans)` gets the startup line; other dependency tests unchanged.
- [x] T024 Conformance (FR-012, FR-014, FR-020) in `StoreConformanceTests` (Couchbase subclass needs the scan — T022): collection
  `conf_docs` (already provisioned by every subclass), keys inserted through `IKeyValueStore` with a per-test unique prefix
  (`"s-" + Guid` + `::`), so parallel cases never see each other; **no case asserts an order**:
  1. `Key_scan_yields_the_keys_with_the_prefix_once` (US2-1: `a::1`, `a::2`, `a::10`, `b::1` under the unique prefix);
  2. `Key_scan_yields_every_key_exactly_once` (2 500 keys, two sub-prefixes; one pass over one sub-prefix and one over both: set =
     inserted set, no duplicate);
  3. `Key_scan_with_an_empty_prefix_covers_the_whole_collection` (the test's keys each once among the others);
  4. `Key_scan_skips_removed_documents` (and, in-memory/File only — fake clock — expired ones; Couchbase expired case is V-CB12);
  5. `Key_scan_of_an_unprovisioned_collection_throws` (`CollectionNotProvisionedException` from the enumeration);
  6. `Key_scan_yields_keys_with_any_characters` (supplementary character, U+E000);
  7. `Key_scan_stops_when_cancelled` (cancel after the first key → `OperationCanceledException`);
  8. `Key_scan_validates_the_query_at_the_call` (invalid collection → `ArgumentException` before any enumeration).
  Done when: green on in-memory and File. Effort M. Depends on T021.
  — 7 cases as listed (case 5 lives in `InMemoryDocumentStoreScanTests` and `CouchbaseKeyScanTests`, since the conformance base has no
  unprovisioned collection per store; expired case in `InMemoryDocumentStoreScanTests`). Inserts and removals go through virtual
  `InsertKeysAsync` / `RemoveKeyAsync` so the Couchbase subclass waits until a scan sees the writes (`CouchbaseScanWrites` polls a
  plain scan). Green on
  in-memory and File.
- [x] T025 Lease-job example (FR-021): `tests/GameServer.Platform.Web.Tests/KeyScanJobTests.cs` — a test `ILeaseJob` that walks a
  collection with `IMaintenanceScanStore` and removes documents whose content says `orphan: true` (idempotent per key: a removed key is
  simply gone); a run cancelled mid-pass leaves the rest; the next run starts a new pass and finishes the cleanup. Done when: green on
  in-memory and File. Effort M. Depends on T024.
  — `OrphanSweepJob` (public, registered by a test module; consumer guide §18.2 copies it verbatim — **deviation:** no separate
  `ConsumerGuideKeyScanExampleTests.cs`, this file is the compiled example) skips a key whose read returns null. Cancelled run via a
  `CancellingScans` decorator, then `LeaseJobRunner.RunOnceAsync` → Completed and only the kept keys remain. Green on in-memory and File.
- [x] T026 **Gate item** — Couchbase scan (V-CB11, V-CB12): `tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseKeyScanTests.cs`:
  conformance cases of T024 on Couchbase (`CouchbaseStoreConformanceTests`); expired document (expiry 2 s, wait until `GetAsync` reads
  missing) not yielded; runtime data-only identity can scan (`DataOnlyUser`); opt-in `GAMESERVER_PERF=1` measurement: 100 000 keys
  under one prefix, one full pass — wall time and keys/second (plus time to first key) — written into PCR platform §27 (T060). Done
  when: written and compiling; results recorded here or "not run: <reason>". Effort M. Depends on T022, T024.
  — Gate run 2026-12-05 (EE 7.6.13 local node, `GAMESERVER_PERF=1`, `--parallel none`, Touch + Conformance + KeyScan classes):
  **53 / 53 passed**. V-CB12 passed (expired document not yielded); data-only identity scans; unknown collection throws.
  **V-CB11:** 100 000 keys under one prefix, 3 passes of 823–840 ms = ~120 000 keys/s, first key after 1–2 ms (PCR §27).
  Writes wait in `CouchbaseScanWrites` by polling a plain scan: `PersistToMajority` writes still lagged the scan (first runs: 5
  failures), and a `ConsistentWith(MutationState)` wait hung (`RangeScanCreate` no answer in 15 min for 2 500 and 100 000 tokens).

Checkpoint 2: commit `feat(store): key scan for maintenance jobs (025, FG-061)`; Platform, Platform.Web, Architecture tests green on
in-memory and File.

## Phase 3 — Envelope operation and actor (US3, FG-064 a, FR-030..FR-037)

- [x] T030 Envelope, consumer, formatter (FR-030..FR-033): `src/GameServer.Platform/Analytics/AnalyticsSinks.cs:51-57` adds
  `string? Operation = null, string? ActorId = null` (param docs); `AnalyticsOutboxConsumer.cs:37-43` sets both (actor only when ≠
  player, ordinal); `AnalyticsRecordFormatter.cs:70-75` writes `operation` then `actorId` after `receiptId`; `IsEnvelopeName`
  (`:125-139`) treats `operation` / `actorId` as envelope names only when the envelope writes them for this record (the "logged once per
  type" set unchanged). Class doc (`:29-33`) lists the new keys. Done when: build green. Effort S.
  — As written; `IsEnvelopeName` adds `operation` / `actorId` only when the record's envelope writes them.
- [x] T031 Remove the duplicates (FR-034): `src/GameServer.Modules.Economy/EconomyAnalytics.cs:21-43` (`Fields(source, resource, delta,
  balanceAfter)`, `LedgerFields` without `ActorId`; class doc), callers `EconomyOperations.cs:142`,
  `src/GameServer.Modules.Economy.Adapters/LedgerAnalytics.cs:66-72`; `src/GameServer.Core/Analytics/DevCommandAnalytics.cs:17-37`
  (`Fields(ActorType)`, `DevCommandFields(ActorType)`; class doc), callers `src/GameServer.Platform/Commands/CommandRunner.cs:390`,
  `src/GameServer.TestKit/CommandContextDouble.cs:544`. Done when: build green; grep `DevCommandFields(` / `EconomyAnalytics.Fields(` show
  only the new signatures. Effort S. Depends on T030.
  — As written; `CommandRunner` and the kit pass `invocation.Actor.ActorType`. Grep shows only the new signatures.
- [x] T032 Tests (FR-035, FR-036, SC-003):
  1. `tests/GameServer.Platform.Tests/Analytics/AnalyticsRecordFormatterTests.cs`: `Payment_reproduces_the_data_model_example_byte_for_byte`
     (`:28`) gains `"operation":"iap.purchase"` after `receiptId`; new cases: actor written after operation; no operation → no key
     (login shape unchanged, `:57`); a field `operation` on an outbox record → ignored + one Error; the same field on an emitted record
     → kept; `actorId` field kept when the envelope has none;
  2. `tests/GameServer.Platform.Tests/Analytics/` consumer test: player actor → no `actorId`; GM and `system:` actors → `actorId`;
  3. T002 parity test switched to "after" mode: each line = the fixture's key/value set + `operation`; nothing else differs;
  4. purge: `tests/GameServer.Platform.Web.Tests/AccountPurgeTests.cs` (existing late-payment case) asserts `userID` = `anon_…` and no
     `actorId`;
  5. fix every test that read `operation` / `actorId` from a `dev_command` or `ledger` **payload** (grep list in research R3 traps:
     `DevProfileRunnerTests`, `DevEndpointEnvelopeTests`, `CommitPreviewTests`, `ReceiptParityTests`, `StagingCheatSwitchTests`,
     `LegacyLedgerOutboxTests`, `GmAdjustTests`, …) — read the line instead where the test is about the record;
  6. receipt goldens (T003) unchanged; `ReceiptParityTests` host vs kit still equal.
  Done when: green on in-memory and File. Effort M. Depends on T031.
  — 1: payment bytes gain `"operation":"iap.purchase"`; new formatter cases (actor after operation, no operation → neither key,
  per-record collision incl. emitted record keeps both fields). 2: consumer Theory (GM, `system:` actor) + player case. 3: parity test
  requires `operation` = the command's operation on each line, nothing else differs. 4: purge late-payment case: `anon_…`, no `actorId`.
  5: no payload reader needed a change (they read the receipt's own `actorId` or the line, where the envelope now writes it);
  documented key sets gained `operation`: `AnalyticsSeamTests`, `AnalyticsPrivacyScanTests`, `IapAnalyticsTests`. 6: goldens unchanged.
  Platform, Platform.Web, Gm, SampleGame green on in-memory and File.

Checkpoint 3: commit `feat(analytics): operation and actor in the envelope of command events (025, FG-064 a)`.

## Phase 4 — Omit empty fields (US4, FG-064 b, FR-040..FR-046)

- [x] T040 Core (FR-040, FR-041): `src/GameServer.Core/Analytics/AnalyticsEvents.cs` — `AnalyticsFieldOmission`, `AnalyticsEventType.Omit`
  (XML doc with the rule), `public static class AnalyticsFields { public static void Omit(JsonObject fields, AnalyticsFieldOmission omission) }`
  (in place; recursive for `Empty`; array items kept in position). Done when: `tests/GameServer.Platform.Tests/Analytics/AnalyticsFieldsTests.cs`
  covers the US4-1 case, nested arrays of objects, an object that empties to nothing (member dropped), top-level emptied to `{}`,
  numbers 0 / 0.0 / -0 kept, `true` kept, strings `" "` kept, `Null` = only top-level nulls (nested null inside a passed `JsonObject` kept,
  as today); Core references nothing new (`ArchitectureTests`). Effort S.
  — As written; `AnalyticsFieldsTests` (6 cases) covers the listed shapes; Core references nothing new.
- [x] T041 Apply (FR-042, FR-043, FR-044): `AddAnalyticsEvent` (`AnalyticsEvents.cs:99-116`) calls `AnalyticsFields.Omit(node, type.Omit)`
  instead of its loop (`:109-113`); `AnalyticsRecordFormatter.WriteFields` (`:82-123`): when `envelope.Type.Omit == Empty` and the fields
  are not already a pruned outbox `JsonObject` (emitted path: `ReceiptId` null), serialize to a node, apply `Omit`, write the node.
  Framework types untouched. Done when: build green; `AnalyticsOutboxTests` (`:43`, `:67`) and the receipt goldens unchanged. Effort S.
  Depends on T040, T030.
  — `AddAnalyticsEvent` calls `AnalyticsFields.Omit`. The formatter prunes a copy whenever `envelope.Type.Omit != Null`: outbox events
  never reach it with `Empty` (the consumer rebuilds their type from the payload, default omission), so no `ReceiptId` test is needed.
  `AnalyticsOutboxTests` and receipt goldens unchanged.
- [x] T042 Tests (FR-045): `AnalyticsOutboxTests` — an `Empty` type stores the pruned payload (receipt `outbox[].payload.fields`), a
  `Null` type is byte-identical to the v0.8.0 shape; formatter — emitted `Empty` event pruned; kit — `CommandContextDouble.Outbox` holds
  the pruned payload (`tests/GameServer.Platform.Web.Tests/`, kit test file of `AddAnalyticsEvent` if one exists, else new
  `KitAnalyticsOmitTests.cs`). Done when: green on in-memory and File. Effort S. Depends on T041.
  — `AnalyticsOutboxTests`: `An_empty_omission_type_stores_the_pruned_fields`, `A_null_omission_type_keeps_empty_strings_false_and_empty_containers`;
  formatter `An_emitted_event_of_an_empty_omission_type_is_pruned_on_a_copy`; kit case added to `CommandContextDoubleTests`
  (`The_outbox_holds_the_analytics_fields_pruned_by_the_omission_of_the_event_type`) instead of a new file. Green on in-memory and File.

Checkpoint 4: commit `feat(analytics): per event type omission of empty fields (025, FG-064 b)`.

## Phase 5 — Retention over every instance (US5, FG-064 d, FR-050..FR-056) — may run in parallel with phases 3–4

- [x] T050 Sink (FR-050..FR-054): `src/GameServer.Platform.Observability/Analytics/AnalyticsFileNames.cs` adds `GamePrefix`
  (`Sanitize(gameId) + "-"`) and `IsGameDataFile(fileName, out DateOnly day)` (`TryParse` + owner starts with `GamePrefix`);
  `AnalyticsFileSink.ApplyRetention` (`:212-235`) enumerates `GamePrefix + "*" + Extension`, deletes per file with its own `try/catch`,
  logs one Information line (deleted total, of other instances) and at most one Warning per pass (failures, directory); class and ctor
  docs (`:8-13`, `:32`); `src/GameServer.Platform/Analytics/AnalyticsOptions.cs:40-41` XML doc. Done when: build green. Effort S.
  — As written (`IsGameDataFile` = parses, owner longer than and starting with `GamePrefix`); per-file `try/catch`, the listing failure
  counts as one; Information "deleted N file(s) older than yyyy-MM-dd …, M of other instances", one Warning with the first exception.
  `IsOwnDataFile` kept (public, now used only by tests). Delete seam `DeleteFile` (internal, like `FlushFile`).
- [x] T051 Tests (FR-055): rewrite `tests/GameServer.Observability.Tests/AnalyticsFileSinkTests.cs:170-195` as
  `Retention_deletes_old_files_of_every_instance_of_the_game`: own old file and `inst-2` old file deleted; boundary day (today −
  `RetainLocalDays`) kept; file of game `other` kept; `.{game}-inst-2.lock` kept; `notes.txt` kept; day change re-runs the pass. New
  `An_undeletable_file_does_not_stop_the_retention_pass` (a file held open with `FileShare.None` on Windows / read-only directory entry
  on Linux — pick the mechanism that works on the CI OS, else inject a delete seam like `FlushFile` `:54`): the other old files are
  deleted, one Warning. `Names_are_sanitized_and_parse_back_from_the_right` (`:60`) gains `GamePrefix` rows. Done when: green. Effort S.
  Depends on T050.
  — `Retention_deletes_old_files_of_every_instance_of_the_game` (own + `inst-2` old deleted, boundary day kept, game `other`, lock and
  `notes.txt` kept, exact Information line, day change re-runs over both instances), `An_undeletable_file_does_not_stop_the_retention_pass`
  (the delete seam throws `IOException` for one file — same on Windows and Linux; the others deleted, one Warning), `GamePrefix` /
  `IsGameDataFile` rows in the names test. Observability tests 71/71.

Checkpoint 5: commit `feat(analytics): retention over every instance of the game (025, FG-064 d)`; Observability tests green.

## Phase 6 — Docs (FR-022, FR-037, FR-046, FR-056, FR-060..FR-062)

- [x] T060 PCR platform (`docs/pcr/platform.md`): §10 rows (`:274` store row adds `TouchAsync`; new row "Quét key cho job (slice 025)"
  next to `:283`); §16 maintenance table (`:659-665`) new row `ScanKeysAsync(KeyScanQuery)` (no index, cost, Server 7.6+); §17 "Store"
  bullet on touch (not durable, refusals, CAS change); §18 "Event và envelope" (`:980-1010`: `operation`, `actorId` rule, collision per
  record), extension row `:1114` (`Omit`), "File" (`:1057-1060`, `:1065`: retention over every instance; one directory per deployment);
  new **§27 "Store và analytics cho job (slice 025 — FG-060, FG-061, FG-064 a/b/d)"**: contracts of FR-001..FR-007, FR-010..FR-016
  (with the V-CB11 numbers or "not measured yet"), FR-030..FR-034, FR-040..FR-044, FR-050..FR-054, test pointers, "### Breaking (slice 025
  — so với v0.8.0)" table = spec BC table. Done when: each named section mentions the slice-025 behaviour; grep "chỉ dọn file của
  \*\*chính\*\*" in `docs/` = 0. Effort M. Depends on phases 1–5.
  — §10 (store row `TouchAsync`, row "Quét key cho job"), §16 maintenance row `ScanKeysAsync`, §17 touch bullet, §18 envelope rows
  (`operation`, `actorId`, per-record collision), dev_command note, File retention/one directory per deployment, extension row `Omit`;
  new §27 (contracts, Couchbase snapshot freshness, V-CB11 numbers, test pointers, Breaking table = spec BC). Grep "chỉ dọn file của
  **chính**" in `docs/` = 0.
- [x] T061 Consumer guide (`docs/guides/consumer-guide.md`): §11 step 7 (`:1165`) adds "a custom `IKeyValueStore` implements `TouchAsync`
  (025/BC-1)" and the analytics bump notes (025/BC-3..BC-5); new §18 "Stores and analytics for jobs (slice 025, v0.8.1)": 18.1 renewing an
  expiry, 18.2 paging a collection in a lease job (the T025 job as the example, compiled as a test:
  `tests/GameServer.Platform.Web.Tests/ConsumerGuideKeyScanExampleTests.cs`, 023 T046 pattern), 18.3 game analytics events (`operation`,
  `actorId`, `Omit = Empty` with the rule and the enum-serialization note), 18.4 analytics files on a reused volume (retention, one
  directory per deployment, SSD / fsync — FG-064 e). Done when: the example test is green; the guide's table of contents (if any) lists
  §18. Effort M. Depends on T025, phases 3–5.
  — §11 step 7 paragraph (BC-1, BC-3..BC-5) and §18.1–18.4; §18.2 example = `OrphanSweepJob` of `KeyScanJobTests.cs` (compiled and
  run there, as the 023/024 guide examples; no separate `ConsumerGuideKeyScanExampleTests.cs`). The guide has no table of contents.
- [x] T062 Data-team and operations docs: `docs/guides/analytics.md` §2 (retention over every instance; SSD line, FG-064 e), §3 (rows
  `operation`, `actorId`; `receiptId` sentence `:48-49`), §5 (`ledger` / `dev_command`: same keys, now from the envelope, schema 1), §9
  "Event của game" (`:209-217`: `operation` automatic, `Omit`); `docs/guides/environments-and-local-run.md` §7.2 (`:523-527`, `:535-537`);
  `docs/html/03-deploy.html:693` (instance-id and retention bullets). Done when: no doc says retention covers only the current instance
  (grep `RetainLocalDays` in `docs/`); `docs/html/01-gioi-thieu.html` / `02-them-command.html` checked and left unchanged (they only name
  `AddAnalyticsEvent`). Effort S. Depends on phases 3–5.
  — `analytics.md` §2 (retention over every instance, SSD), §3 (rows `receiptId`, `operation`, `actorId`; order sentence), §5 / dev_command
  (keys now from the envelope, schema 1), §9 (`operation` automatic, `Omit`); `environments-and-local-run.md` §7.1 key list and §7.2
  instance-id bullet; `03-deploy.html:693` instance-id and retention bullets; PCR economy ledger row (not listed, same envelope rule).
  `01-gioi-thieu.html` / `02-them-command.html` checked: only name `AddAnalyticsEvent`, unchanged. No doc says retention covers only the
  current instance (grep `RetainLocalDays` in `docs/` outside `docs/releases/`).
- [x] T063 Doc sweep: `README.md`, `templates/module/README.md`, `docs/guides/module-authoring.md` (`:174`, `:181` analytics from commands:
  mention `operation` is automatic, `Omit`) — any page that lists `IKeyValueStore` members or the analytics envelope keys. Done when: the
  grep list is recorded here with "changed" / "nothing to change". Effort S. Depends on T060–T062.
  — `README.md`: nothing to change (no store members or envelope keys); `templates/module/README.md`: nothing to change;
  `docs/guides/module-authoring.md:174`: changed (`operation` / `actorId` automatic, `Omit`); `:181`: nothing to change.

Checkpoint 6: commit `docs: store touch, key scan and analytics envelope (025)`.

## Phase 7 — Release and verify

- [x] T070 `specs/025-store-analytics/release-notes-draft.md` (format of `specs/024-iap-grant-resolver/release-notes-draft.md`): status,
  Fixed (FG-060, FG-061, FG-064 a/b/d; FG-064 c → 028, e → document only), Unchanged list, Implementation (commit table, deviations),
  per-area sections, Breaking changes table (025/BC-1..BC-5 with "how it surfaces" and fix), zh-pvp upgrade checklist (spec section,
  re-read read-only against `deadgate-server` — record its HEAD; every step names a game file:line), Decisions taken without the owner
  (spec defaults), Verification (T071 totals), VERIFY table (V-CB10..V-CB12, below), Known limitations (scan cost, non-durable touch,
  emitted events without operation until 028, lock files kept, prefix ambiguity). Done when: every BC has a row and a fix; every
  checklist step names a game file; the draft is the input of `docs/releases/v0.8.1.md` at the round close. Effort S.
  — Written: status, Fixed / Unchanged, commit table and deviations, per-area sections, BC-1..BC-5 with fixes, zh-pvp checklist
  re-read at `deadgate-server` `ba381cc` (HEAD 2026-12-05; corrections marked), owner defaults, Verification, VERIFY, limitations.
- [x] T071 `--no-incremental` Release build 0 warnings; full suite in-memory and File; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests.
  Done when: totals recorded here (baseline T001 + new tests, 0 failed, same skips + the new Couchbase / perf opt-in skips). Effort S.
  — At `d3c2b8b`: build 0 warnings / 0 errors; in-memory 3 936 / 3 783 passed / 153 skipped / 0 failed; File 3 936 / 3 783 / 153 / 0
  (baseline 3 860 / 3 727 / 133: +56 run everywhere, +20 Couchbase skips); script Architecture.Tests 99 / 99. The first run had 6
  Couchbase scan cases failing without Couchbase instead of skipping; fixed in `d3c2b8b`.
- [x] T072 **Gate items** V-CB10..V-CB12 (T014, T026) on Couchbase EE 7.6.x if available, else "not run" with the reason; they then
  join the round gate in `docs/releases/v0.8.1.md`. Done when: each row has a result or the reason. Effort M.
  — EE 7.6.13 local node 2026-12-05: V-CB10 passed (T014), V-CB11 passed (~120 000 keys/s, first key 1–2 ms), V-CB12 passed;
  Touch + Conformance + KeyScan 53 / 53 (T026). Release notes VERIFY table filled.
- [ ] T073 tech-lead review on the slice range; fix; re-review until APPROVE. Done when: review sections appended here with every finding
  fixed or owner-deferred. Effort M.
  — Not done in the implementing session: the review is the orchestrator's next pipeline step (tech-lead-reviewer on `60006b6..HEAD`).
  — **Review r1 (2026-12-05): CONDITIONAL** — M1, m1–m6 and the four nits (N1–N4) all fixed; details below. Re-review: not run in
  this session (the brief asked for the fixes).

### Review r1 (2026-12-05, CONDITIONAL) — fix tasks, all done

- [x] T080 **M1** retention deleted files of another deployment (`IsGameDataFile` matched any owner starting with `{gameId}-`: game `zh`
  took `zh-pvp-pod1-…` as its instance `pvp-pod1`; beta / uat of one game share the prefix). The file-name scheme cannot express the
  difference (pinned: `new AnalyticsFileNames("zh", "pod1").IsGameDataFile("zh-pvp-pod1-ledger-…")` is true), so a guard: every sink
  writes `.{gameId}.{environmentId}.deployment` at start (sanitized; content = raw ids, so ids that sanitize alike still differ; an
  existing marker is never overwritten; unwritable → startup exception); a pass skips entirely with one Error
  (`Fix: one analytics directory per deployment — …`) while another deployment's marker (or an unreadable one) is in the directory.
  New `AnalyticsRetention` (pass + marker, out of the sink); `AnalyticsFileSink` takes `environmentId`. Tests:
  `Retention_is_skipped_while_the_directory_holds_the_marker_of_another_deployment`, `Two_games_sharing_a_directory_delete_nothing_of_each_other`,
  `A_marker_name_shared_by_another_deployment_after_sanitizing_stops_retention`, `A_deployment_marker_that_cannot_be_written_fails_startup_and_releases_the_lock`.
  Commits `40a16ec` (code), `51c5ca5` (a failed lock rewrite / marker write releases the lock), `936d848` (docs: PCR platform
  retention / §27 / BC-5, consumer guide §18.4, analytics guide, environments guide, `RetainLocalDays` XML doc).
- [x] T081 **m1** the pass ran under the write lock: now `Task.Run` guarded by an `Interlocked` flag (a day change while a pass runs
  starts none, one Information line); the pass gets the day as a value; `StoppedAsync` waits for it. Test
  `A_write_is_not_blocked_by_a_slow_retention_delete` (the delete seam blocks; two writes complete; the pass then finishes). `40a16ec`.
- [x] T082 **m2** `AnalyticsFields.Omit` threw on hand-built `JsonValue`s of kind String that are not strings: `TryGetValue<string>` (a
  `DateTimeOffset`, `Guid` or `char` is never empty). Test `Empty_handles_hand_built_values_that_are_not_strings` (fails with
  `InvalidOperationException` without the fix — checked). `2776a45`.
- [x] T083 **m3** rolling upgrade: release-notes draft section "Deploy: no mixed fleet" (stop every `v0.8.0` pod before `v0.8.1`; zh-pvp
  from `v0.7.0` the same) + zh-pvp item 5; PCR platform §27 "Deploy" (no separate PCR deploy note exists). This commit.
- [x] T084 **m4** scan contract headline: the on-disk-snapshot qualification moved into the first sentence of the
  `IMaintenanceScanStore` XML doc, PCR §27 "Hợp đồng" and consumer guide §18.2; the job rule (idempotent per key, restartable; a
  "complete" job ends only after a pass that found no work or one started a documented delay after the last relevant write) in all
  three. `f347895`.
- [x] T085 **m5** `CouchbaseScanWrites` waited up to 15 min per case: now `DefaultTimeout` 2 min with doubling delays 100 ms → 5 s;
  only the V-CB11 burst passes `BurstTimeout` (15 min). `400a800`.
- [x] T086 **m6** `An_expired_document_is_not_yielded` scanned once: it now polls the framework scan until the expired key leaves it
  (bounded `PollAsync`), then asserts. `400a800`.
- [x] T087 **N1** `actorId` = "a GM staff id (or a consumer-built system actor)", not "`system:…` of a job": analytics guide §3,
  consumer guide §18.3, PCR platform line table (13) and §27 envelope (the framework builds no system actor other than the player:
  account creation runs as system with `ActorId` = player). `936d848`.
- [x] T088 **N2** `FeatureNotAvailableException` → `NotSupportedException`: the id-stream mapping moved to internal static
  `CouchbaseDocumentStore.ScanIdsAsync`; `CouchbaseScanErrorMappingTests` feeds it a throwing stream — runs without a server. `400a800`.
- [x] T089 **N3** dead pods' lock files: the sink rewrites its lock at start (write time = last start); a pass deletes
  `.{game}-*.lock` of other instances last started before the horizon that open with `FileShare.None` (`DeleteOnClose`), after the
  marker guard. Test `Retention_deletes_the_unheld_lock_files_of_instances_last_started_before_the_horizon` (dead → deleted; held,
  recent, other game, own → kept). `40a16ec`.
- [x] T090 **N4** `QueryStartupAndLimitTests`: `ScanHandler` also takes `Lazy<IMaintenanceScanStore>` → its own startup line. `82be51d`.
- [x] T091 Verification at `51c5ca5`: Release `--no-incremental` 0 warnings / 0 errors; full suite **3 944**: in-memory 3 791 passed /
  153 skipped / 0 failed, File the same (+8 tests over T071: 6 sink, 1 fields, 1 Couchbase mapping that runs without a server).
  Couchbase EE 7.6.13 local node, `--parallel none`, classes `CouchbaseTouchTests`, `CouchbaseStoreConformanceTests`,
  `CouchbaseKeyScanTests`, `CouchbaseScanErrorMappingTests`: 54 = 53 passed + 1 skipped (perf opt-in), 11 min 30 s (run at `82be51d`;
  the later commits touch no Couchbase code). One earlier in-memory run had `AnalyticsFileHostTests.An_unwritable_analytics_directory_
  never_fails_a_login_or_purchase_and_payments_arrive_after_the_fix` fail once (sweep delivered 0, expected 1; no retention in that
  test); not reproduced in 4 class runs and 2 full runs — recorded as a load flake.

### Review r2 (2026-12-05) — fix tasks, all done

- [x] T092 **m1** shutdown during a slow retention pass: `StoppedAsync` awaited `RetentionPass.WaitAsync(hostToken)` on a pass that
  could not be cancelled, so a stop timeout threw `OperationCanceledException` ("Hosting failed to stop"). Now the sink owns a
  `CancellationTokenSource` cancelled in `StoppingAsync`; `AnalyticsRetention.Run(today, stopping)` checks it before each file of the
  data, dead-lock and temporary-marker loops (what was deleted is still logged, plus one Information "stopped early"); `StoppedAsync`
  catches the stop timeout with one Warning and closes the files in `finally`. Test
  `Stopping_during_a_slow_retention_pass_completes_without_throwing_and_stops_deleting` (blocked delete, 100 ms stop timeout: no
  exception, lock released, 1 of 3 files deleted after release). This commit.
- [x] T093 **m2** the marker was created, then written: a failed write left an empty marker (foreign forever), and a second pod
  starting at the same moment could read it empty. Now `WriteMarker` writes `{marker}.{instanceId}.tmp` (flushed to disk) and
  `File.Move(tmp, marker, overwrite: false)`; an existing marker → the temporary file is deleted (`finally`); an existing **empty**
  marker of the own name (an older build) is replaced atomically (`overwrite: true`). `*.deployment` never lists a `.tmp` (plus an
  ordinal suffix check against 8.3 short-name matches); a pass deletes `{marker}.*.tmp` last written before the horizon. Tests
  `The_marker_is_written_through_a_temporary_file_and_stale_temporary_markers_are_deleted`,
  `An_empty_own_marker_left_by_an_older_build_is_repaired_and_retention_runs`; the unwritable-marker test still passes (move onto a
  directory fails). This commit.
- [x] T094 **n1** Linux: a restarting pod could open its lock file just before another pod's retention unlinked it and lock it just
  after, then hold a lock on a file outside the directory. `AnalyticsFileSink.OpenLock`: when the lock path is gone after the open, the
  stream is disposed and the lock taken once more (the new file has a fresh write time, which retention never deletes); gone again →
  its own startup line. Internal seam `OpenLockFile`; tests `A_lock_file_deleted_while_being_taken_is_taken_again`,
  `A_lock_file_deleted_twice_while_being_taken_fails_startup` (the seam opens with `FileShare.Delete` and deletes the path: runs on
  Windows). This commit.
- [x] T095 Verification: Release `--no-incremental` 0 warnings / 0 errors; `GameServer.Observability.Tests` 82 passed (in-memory and
  File; +5 over r1), `GameServer.Platform.Web.Tests` classes `AnalyticsLineParityTests`, `AnalyticsSeamTests`, `AnalyticsStartupTests`,
  `LoginAnalyticsTests` 40 passed (in-memory and File), `GameServer.Architecture.Tests` 99 passed; `AnalyticsFileSinkTests` 3 more runs green.

### VERIFY rows (for the draft)

| # | What | Procedure | Expected |
| --- | --- | --- | --- |
| V-CB10 | Touch on Couchbase | `CouchbaseTouchTests` + touch cases of `CouchbaseStoreConformanceTests` (`& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none`, environment of `docs/guides/local-real-env-testing.md` §2) | 0 failed; 90-day expiry read back; CAS changes |
| V-CB11 | Key scan on Couchbase, contract and rate (orchestrator decision 2026-12-05) | `CouchbaseKeyScanTests` + scan cases of `CouchbaseStoreConformanceTests`; `GAMESERVER_PERF=1` full pass over 100 000 keys | 0 failed; exactly once, prefix respected; keys/second written in PCR platform §27 |
| V-CB12 | Scan visibility and roles | expired document skipped; data-only runtime identity scans | as listed |

## Dependency summary

T001 → T002 → T003 → store track: T010 → T011 → T012 → T014; T020 → {T021, T022, T023} → T024 → T025, T026. Analytics track: T030 →
T031 → T032 → T040 → T041 → T042; T050 → T051 (parallel with T030–T042). Docs: T060, T061, T062 (need both tracks) → T063 → T070 → T071 →
T072 → T073.

## Acceptance test map

| Spec scenario | Task / test |
| --- | --- |
| US1-1..US1-5 touch | T012 (conformance 1–4, in-memory / File expiry), T014 (Couchbase) |
| US1-6 File restart | T012 (`FileDocumentStoreTests`, reopen invariant of `FileStoreConformanceTests`) |
| US2-1..US2-4, US2-7 scan | T020, T024 (1–8), T025, T026 |
| US2-5 constructor rule | T023 |
| US2-6 old server | T022 (mapping, unit-level), V-CB11 note |
| US3-1..US3-6 envelope | T030–T032 (formatter, consumer, parity, purge) |
| US4-1..US4-3 omission | T040–T042 |
| US5-1, US5-2 retention | T050, T051 |

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| A game uses the scan on the request path, or a job assumes an order or a cursor | Med | Contract (orchestrator decision 2026-12-05): unordered, one pass, restart = new pass, per-key work idempotent — in XML doc, PCR §27 and the consumer guide; `IMaintenanceScanStore` forbidden in query handlers / resolvers (T023); linear cost measured (V-CB11) |
| KV range scan semantics on Couchbase differ from the docs read here (expired docs, empty-prefix range, unknown collection, permissions, server < 7.6) | Med | Contract does not depend on server order; gate rows V-CB11/V-CB12 check visibility and roles; old server → clear `NotSupportedException` |
| Adding `operation`/`actorId` changes data-team ingestion and could duplicate keys of existing events | Med | Line-parity pin before the change (T002) and after (T032); `ledger`/`dev_command` drop their own keys; collision rule logs once per type; BC-3 in the release notes |
| `Omit = Empty` drops a meaningful `false`/`""` for an event type that opts in | Low | Opt-in per type; framework types keep `Null`; rule documented; numbers kept |
| Retention deletes files another deployment / game still needs (shared directory, prefix ambiguity) | Low | Only files older than the operator's retention; "one directory per deployment" in every retention doc; review r1 M1: another deployment's `.deployment` marker in the directory stops the pass (one Error); only unheld locks of instances last started before the horizon are deleted (N3) |
| Non-durable Couchbase touch loses a renewal on failover | Low | Documented; callers renew periodically (Dead Gate daily); never a lock or commit point |
| New abstract `TouchAsync` breaks game test decorators | Low | Listed as 025/BC-1 with the exact game file; one-line forward |
| `AnalyticsEnvelope` positional change breaks custom sinks / tests compiled earlier | Low | Optional trailing parameters (source compatible for construction); BC-2 |
| Phase 2 conformance cases interfere through the shared `conf_docs` collection (parallel tests, Couchbase leftovers) | Low | Unique per-test prefix; assertions only on that prefix |
