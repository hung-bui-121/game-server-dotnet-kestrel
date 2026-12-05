# Tasks: 026 aggregate-evolution

Spec: `spec.md`; research with file:line: `research.md`. Owner decisions 2026-12-05 (spec "Owner decisions"). Phases run in order on
`improve-r3` after slice 025 is merged. Phases 2–4 all touch `CommandRunner.cs` / `AggregateDocumentSerializer.cs` and stay sequential;
phase 5 (kit) needs phases 2–4; phase 6 (host modes) needs phase 3 **and** the merged 025 scan, and may run in a worktree in parallel with
phase 5 (it touches `GameServerCommandLine.cs`, new `Aggregates/Maintenance/` files and their tests only). Each phase ends with a commit and
a green run of the projects it touches (checkpoint). Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File
(`GAMESERVER_TEST_STORE=File`). Couchbase items are gate items (T082; local Couchbase EE 7.6.13 of the 0.8.0 gate if still available, else
they join the round gate list of `docs/releases/v0.8.1.md`).

Split fixture used by every phase (T003): test module `SplitProbe` with aggregate `stats` (code v3, upgraders 1→2, 2→3; the 2→3 upgrader
drops `badges` and `streak`), target `badges` (v1, `SplitFrom = new AggregateSplit("stats", 2, s => s["badges"] …)`), target `streak`
(v2, `SplitFrom = new AggregateSplit("stats", 2, s => …, InitialSchemaVersion: 1)` + its own upgrader 1→2), commands touching each
combination (`stats` only, `badges` only, `badges` read-only, `stats` + `badges`, a no-op touch of `stats`), a query reading `badges`.

## Phase 0 — Baseline and pins (before any production change)

- [x] T001 Record the baseline on `improve-r3` after 025 is merged (+ this spec commit): `--no-incremental` Release build 0 warnings; full
  suite totals in-memory and File; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests. Re-read the merged 025 spec / code and write here the exact
  scan API (type, method, parameters, page/cursor semantics, Couchbase requirement) that phase 6 uses; if it differs from
  `IMaintenanceScanStore.ScanKeysAsync(collection, prefix, after, limit)`, update research R6 and spec FR-061/FR-066 names (no design change).
  Done when: numbers and the API line are written under this task. Effort S.
  — Worktree `../gs-026` on `5d39850` (025 merged + docs): `--no-incremental` Release build 0 warnings / 0 errors; in-memory 3 936 / 3 783
  passed / 153 skipped / 0 failed; File 3 936 / 3 783 / 153 / 0; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99. **Scan API (025, merged):**
  `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery(collection, prefix = ""), CancellationToken)` → `IAsyncEnumerable<string>`: one
  unordered streamed pass, no cursor / `afterKey` / page size; every key that exists for the whole pass is yielded once; Couchbase = KV
  range scan of the on-disk snapshot (7.6+, Data Reader): a key written shortly before or during the pass may be missing and a yielded key
  may read back null (skip it). **Deviation (design, no API change):** phase 6 does not page by cursor; census and bulk upgrade stream the
  pass, batch the yielded keys `PageSize` at a time into one `GetManyAsync`, are idempotent per key and restartable, and report "complete"
  only after a pass that found no work (025 review input).
- [x] T002 Golden read-key pins of reads without splits (SC-001, FR-016): `tests/GameServer.Platform.Tests/Aggregates/
  SnapshotReadKeysGoldenTests.cs` — `PlayerSnapshotReader.ReadAvailableAsync` (all sections, and an explicit list) and `ReadOneAsync` on
  `tests/GameServer.Platform.Tests/Infrastructure/RecordingStore.cs` (`ReadKeys`), fixtures `Aggregates/Fixtures/snapshot-read-keys*.txt`
  generated at this commit with `UPDATE_GOLDEN=1` (`Infrastructure/GoldenFiles.cs`); the 024 command goldens
  (`Commands/CommandReceiptGoldenTests.cs`, `tests/SampleGame.Tests/IapReceiptGoldenTests.cs`) are re-run unchanged. Done when: green on
  unmodified code; fixtures committed; a one-line fixture change fails the test (checked once, reverted). Effort S.
  — `SnapshotReadKeysGoldenTests` + fixture `Aggregates/Fixtures/snapshot-read-keys.txt` (every `PlayerSnapshotReader` member: `getMany` /
  `get` with ordered keys); `RecordingStore.KeyValueReads` records reads outside transactions. Generated on `5d39850`; a one-line fixture
  change (`get` → `getMany`) failed the test, restored.
- [x] T003 Split fixture module `tests/Shared/SplitProbeModule.cs` (linked source, like `StartingStateModule.cs`) as described above, **without**
  `SplitFrom` yet (the property does not exist): the module compiles with the targets as plain aggregates; T012 adds the declarations.
  Done when: Platform.Tests and Platform.Web.Tests build with it; no test uses it yet. Effort S.
  — `tests/Shared/SplitProbeModule.cs` (`SplitProbe.Describe()`, Core types only: `stats` v3, `badges` v1, `streak` v2, `split_note` v1;
  commands `split.stats`, `split.badges`, `split.badges_read`, `split.both`, `split.stats_noop`, `split.targets_noop`; query
  `split.badges_of`); linked into Platform.Tests explicitly (Platform.Web.Tests links `tests/Shared/*.cs`). Types are `internal` (fixed in the phase 1 commit: the phase 0 commit broke the solution build with CS0436, as Client/Gm/Observability/Couchbase/SampleGame tests link `tests/Shared` and reference Platform.Tests). The web tests add routes and
  wire mappers around it (T025).

Checkpoint 0: commit `test(platform): snapshot read-key pins and split fixture module (026 T002-T003)`.

## Phase 1 — Core API and startup rules (US1, US3; FR-001..FR-005, FR-050)

- [x] T010 Core types (FR-001, FR-002): new `src/GameServer.Core/Aggregates/AggregateSplit.cs` (record + XML doc of FR-001);
  `PlayerAggregateDescriptor.SplitFrom` init property (`src/GameServer.Core/Aggregates/PlayerAggregateDescriptor.cs:76` style). Done when:
  `tests/GameServer.Platform.Tests/Aggregates/AggregateSplitDeclarationTests.cs` — the property round-trips on the typed descriptor, defaults
  to null, `InitialSchemaVersion` defaults to 1; Core references nothing new (Architecture.Tests green). Effort S.
  — `src/GameServer.Core/Aggregates/AggregateSplit.cs` (sealed record with an explicit constructor, parameters camelCase so `new
  AggregateSplit("progress", sourceSchemaVersion: 3, initialState: …)` compiles; properties as FR-001),
  `PlayerAggregateDescriptor.SplitFrom`. Tests in `AggregateSplitDeclarationTests` (round trip, null default, `InitialSchemaVersion` 1).
- [x] T011 Presence (FR-050): new `src/GameServer.Core/Commands/AggregatePresence.cs`; default member `ICommandContext.Presence`
  (`src/GameServer.Core/Commands/ICommandHandler.cs:74-135`) throwing `NotSupportedException`. Done when: a test context implementing only
  the required members gets `NotSupportedException` with the FR-050 text; ConsumerFixture (`tests/ConsumerFixture`) still builds. Effort S.
  — `src/GameServer.Core/Commands/AggregatePresence.cs`; `ICommandContext.Presence` default member throws `NotSupportedException("This
  command context cannot report aggregate presence.")` — asserted with a context implementing only the required members; ConsumerFixture
  builds (solution build).
- [x] T012 Startup rules + plan (FR-003..FR-005): `ModuleRegistry.ValidateAggregates` (`src/GameServer.Platform/Registry/
  ModuleRegistry.cs:228-291`) adds the FR-003/FR-004 lines; new internal `src/GameServer.Platform/Aggregates/AggregateSplits.cs` built after
  validation, `ModuleRegistry.Splits`. `SplitProbeModule` gains its two `SplitFrom` declarations. Done when: `AggregateSplitDeclarationTests`
  covers each line (unknown source, source = target, `SourceSchemaVersion` 0 and = source version, `InitialSchemaVersion` 0 and > target
  version, null function, target-is-source chain, source-is-target chain, `profile` as target, `profile` as source) — exactly one line each, text contains the target, the source,
  `Fix:` and `(FG-062)`; a valid declaration gives `Splits` target→source and source→[badges, streak] in registration order; a game without
  `SplitFrom` has an empty plan; `StartupValidationTests` (Platform.Web.Tests) gets one host-level case (host does not start, line printed).
  Effort M. Depends on T010, T003.
  — New partial `Registry/ModuleRegistrySplits.cs` (`ValidateSplits`, called at the end of `ValidateAggregates`; `internal Splits`, reset by
  `Invalidate`) + internal `Aggregates/AggregateSplits.cs`. One chain = one line, on the downstream declaration (`… is chained: m is itself
  split from s. Fix: split from the original aggregate; chained splits are not supported (FG-062).`): "target is a source" and "source is a
  target" are the same chain seen from both ends. `AggregateSplitDeclarationTests` 14 cases;
  `StartupValidationTests.Split_from_an_unregistered_aggregate_fails`. Platform 977/974/3, Platform.Web 1155/1151/4, Architecture 99/89/10
  green.

Checkpoint 1: commit `feat(core): aggregate split declaration and presence (026 phase 1)`; Platform, Platform.Web, Architecture tests green.

## Phase 2 — Split-aware read (US1, US2; FR-010..FR-017, FR-030..FR-032)

- [x] T020 Serializer (FR-010, FR-011, FR-014, FR-015): `src/GameServer.Platform/Aggregates/AggregateDocumentSerializer.cs` — overloads with
  `AggregateSplitInput?` (new small type in the same folder), `LoadedAggregate.FromSplit`, carried entries parsed from the envelope
  (`splits`, next to `:136-137`), the FR-011 algorithm (source upgraders to `SourceSchemaVersion` → `InitialState` → target upgraders),
  `AggregateReadFailureReason.SplitFailed` (`src/GameServer.Platform/Aggregates/AggregateReadFailure.cs:8-20`, `ReasonName` `split_failed`,
  code `AGGREGATE_UNREADABLE`), source `version_ahead` → target `version_ahead`, the FR-015 guard on the old overloads. Done when:
  `tests/GameServer.Platform.Tests/Aggregates/AggregateSplitReadTests.cs` — source absent → default, `FromSplit` false; source v1 (below
  `SourceSchemaVersion` 2) → upgraded to 2 then split; source v2 → split; source v3 with entry → entry (also an entry at target v1 upgraded to
  `streak` v2); source v3 without entry → default; target present → its document, source ignored (even a pre-split source); `InitialState`
  null → default; throws → `split_failed` reported once (log line + `aggregate_read_failures_total{reason="split_failed"}`); source damaged →
  `split_failed`; source ahead → target `version_ahead` 503; compact target stores/reads its entry in compact form; guard throws for an absent
  target without input and does not throw for a present one or an unsplit aggregate. Effort L. Depends on T012.
  — 23f77f7. Serializer partial AggregateDocumentSerializerSplits.cs (ReadSplit per FR-011; SplitFailed/VersionAhead mapping; guard throws
  MissingSource for an absent target without input); `splits` read/written after `state`. AggregateSplitReadTests 17 green.
- [x] T021 `AggregateReadSet` (FR-013): new internal `src/GameServer.Platform/Aggregates/AggregateReadSet.cs` — `Keys(descriptors, playerId)`
  (requested keys in order, then hidden source keys not requested, deduplicated) and `Load` / `TryLoad` of the set (returns requested
  aggregates only, in request order). Done when: unit tests in `AggregateSplitReadTests` — a set without split targets yields exactly the
  requested keys (same order as today); a set with `badges` adds `stats` once at the end; requesting `stats` and `badges` adds nothing; the
  hidden source never appears in the result. Effort M. Depends on T020.
  — 23f77f7. AggregateReadSet.Create(splits, requested, playerId, probeTargetsOf) / ReadAsync(singleRead) / Load / TryLoad / DocumentOf;
  keys = requested, hidden sources, probes.
- [x] T022 `PlayerSnapshotReader` through `AggregateReadSet` (FR-013): every member (`src/GameServer.Platform/Aggregates/
  PlayerSnapshotReader.cs:19-117`), single reads included (`ReadOneAsync` / `ReadClientVisibleAsync` become one `GetManyAsync` of 1–2 keys).
  Done when: T002 pins green (no split → same keys); `PlayerSnapshotReaderTests` gains split cases (section list never contains the hidden
  source; `ReadClientVisibleAsync("badges")` of another player is split; unavailable list gets `badges` with `split_failed`). Effort M.
  Depends on T021.
  — 23f77f7. Every PlayerSnapshotReader member through the read set; single-aggregate reads keep GetAsync for a 1-key set (snapshot read-key
  golden green). SplitReadersTests.
- [x] T023 Other readers (FR-013): replay refresh (`src/GameServer.Platform/Commands/CommandRunner.cs:509-529`), account creation
  (`AccountWriterCreation.cs:54`), `PlayerAggregateWriter` (`src/GameServer.Platform/Aggregates/PlayerAggregateWriter.cs:101`) through
  `AggregateReadSet`; `AccountWriter.cs:233` and `AccountPurgeWriter.cs:79` stay (profile only: FR-003 refuses `profile` as split target or
  source **[DEFAULT]**; T012's tests cover both lines). Done when: an initializer touching `badges` on a new account reads
  the default; `PlayerAggregateWriter.UpdateAsync("badges", …)` of an absent target starts from the split state. Effort M. Depends on T021.
  — 23f77f7. Replay refresh, account creation (anchor + set keys), PlayerAggregateWriter through the read set; initializer test in
  SplitReadersTests.
- [x] T024 Architecture rule (FR-015): `tests/GameServer.Architecture.Tests/ArchitectureTests.cs` — calls to
  `AggregateDocumentSerializer.Load` / `TryLoad` in `src/` only from the allow-list (`AggregateReadSet`, `AccountWriter`, `AccountPurgeWriter`,
  the serializer), each with its reason. Done when: green; a planted call in another Platform file fails it (checked once, reverted). Effort S.
  Depends on T022, T023.
  — 23f77f7. Deviation: own file tests/GameServer.Architecture.Tests/SplitReadPathTests.cs (regex over src/, allow-list with reasons); a
  planted call failed it.
- [x] T025 Read paths end to end (US2, SC-002 first half; FR-030, FR-031): `tests/GameServer.Platform.Web.Tests/AggregateSplitHttpTests.cs`,
  theory over in-memory and File, host with `SplitProbeModule`, a player whose `stats` document is stored at v2 (written raw through the
  store, `BrokenDocuments`-style helper): snapshot (all and `["badges"]`), login sections, the probe query reading `badges` (own and another
  player), GM player view (`GmPlayerEndpoints`) and the response of a command that only reads `badges` all show `badges` at rev 0 with the same
  payload bytes, `stats` without the moved part; a game host **without** splits returns the same bytes as before (T002 + existing
  `SnapshotTests`). Done when: green on both stores. Effort M. Depends on T022, T023.
  — 23f77f7. AggregateSplitHttpTests theory in-memory + File: snapshot (all, [badges]), login, query own/other, GM view, read-only command +
  replay, first target write base 0 → 1; green. Unsplit bytes: T002 + existing snapshot tests green.
- [x] T026 Split read metric (FR-017): `aggregate_split_reads_total{aggregateId}` in `src/GameServer.Platform/Diagnostics/PlatformMetrics.cs`
  (+1 per read whose state came from source or entry). Done when: asserted in `AggregateSplitReadTests` (default-from-absent-source does not
  count). Effort S. Depends on T020.
  — 23f77f7. aggregate_split_reads_total{aggregateId} recorded by the serializer per split read (AggregateSplitReadTests).

Checkpoint 2: commit `feat(platform): split-aware aggregate reads (026 phase 2)`; Platform, Platform.Web, Gm, SampleGame, Architecture tests
green both stores.

## Phase 3 — Split-aware write and presence (US1, US3; FR-020..FR-025, FR-051, FR-052)

- [x] T030 Runner keys (FR-020): `CommandRunner.ExecuteTransactionAsync` (`:228-229`) — hidden source keys for loaded split targets, probe keys
  for split targets of touched sources, receipt key last; `RunAttemptAsync` (`:342-346`) loads the set through `AggregateReadSet` and keeps
  the probe results (exists / absent) outside `loaded`. Done when: `tests/GameServer.Platform.Tests/Commands/CommandRunnerSplitTests.cs` with
  `RecordingStore.ReadKeys` — `badges`-only command reads `[badges, stats, receipt]`; `stats`-only command reads `[stats, badges, streak,
  receipt]`; `stats`+`badges` reads `[stats, badges, streak, receipt]`; T002 + 024 command goldens unchanged; the receipt's `schemaVersions`
  lists only the declared set. Effort M. Depends on T023.
  — 23f77f7. CommandRunnerSplitTests keys theory: badges [badges, stats, receipt]; stats and stats+badges [stats, badges, streak, receipt];
  read-only [split_note, badges, stats, receipt]; receipt schemaVersions = declared set only.
- [x] T031 Carry / prune / materialize (FR-021..FR-025): `AggregateDocumentSerializer.BuildDocument` (`:218-231`) optional `splits`;
  runner commit loop (`CommandRunner.cs:366-383`, staging `:402-412`) applies FR-021 for a written source, the FR-024 failure when a needed
  carry cannot be built, FR-025 insert of a target whose "before" is its split state; counters `aggregate_split_writes_total{kind}`. Done when:
  `CommandRunnerSplitTests` — (1) source v2, `stats`-only command changes `stats` → stored v3 with `splits.badges` and `splits.streak` equal to
  the split states (byte compare after canonicalization), envelope fields `schemaVersion, rev, updatedAtUtc, state, splits`; (2) then a
  `badges` command changes `badges` → `badges` inserted rev 1 from the carried state, `stats` untouched; (3) then a `stats` command → entry
  `badges` pruned, `streak` kept; (4) `stats`+`badges` command on a pre-split source → `badges` written, `stats` carries only `streak`; (5)
  `InitialState` throwing + `stats` write → `AGGREGATE_UNREADABLE`, nothing written; (6) source + carries over `HardBytes` →
  `AGGREGATE_TOO_LARGE`, nothing written; (7) a source with no target needing an entry has no `splits` field. Effort L. Depends on T030.
  — 23f77f7. AggregateWritePlanner.Changes/Carry/Build; cases (1)-(7) in CommandRunnerSplitTests incl. kind=carried/materialized/pruned
  counters; streak entry carries its code version (2).
- [x] T032 Non-probing writers (FR-024): `PlayerAggregateWriter` and `AccountWriter` / account creation pass the carried entries through
  `BuildDocument` (keep existing, add for a pre-split source). Done when: a `PlayerAggregateWriter.UpdateAsync("stats", …)` on a v2 source
  stores v3 with both entries; on a v3 source with entries keeps them unchanged. Effort S. Depends on T031.
  — 23f77f7. PlayerAggregateWriter and account creation use the planner without probes (keep entries, add pre-split ones).
  SplitWriterCarryTests (2).
- [x] T033 Presence (FR-051, FR-052): `CommandContext` (`src/GameServer.Platform/Commands/CommandContext.cs`), `InitializerContext`,
  `IapSelfGrantContext` (`src/GameServer.Modules.Iap/IapSelfGrant.cs`, forward) implement `Presence`. Done when:
  `tests/GameServer.Platform.Tests/Commands/CommandContextPresenceTests.cs` — stored → (true, rev, false); absent unsplit → (false, 0, false);
  absent split with data → (false, 0, true); after `Set` unchanged answer; undeclared id and a hidden source id → DAT-11 message; IAP wrapper
  forwards (one test in `tests/SampleGame.Tests` or the IAP kit tests). Effort S. Depends on T030.
  — 23f77f7. CommandContextPresenceTests (stored/absent/split, Set unchanged, undeclared + hidden source DAT-11). IAP forward test moves to
  phase 5 (needs the double's Presence).
- [x] T034 Never duplicated, never lost (SC-002 second half): `tests/GameServer.Platform.Tests/Commands/AggregateSplitSequenceTests.cs` — for
  every sequence of length ≤ 4 over {`stats`-only change, `badges`-only change, `stats` no-op touch, `stats`+`badges` change,
  `PlayerAggregateWriter` on `stats`} starting from a v2 source (and from a v1 source), after each step the state read for `badges` / `streak`
  equals the model (split state until its first write, then the written state), no step loses a moved member and no read shows a moved member
  in `stats`; both stores. Done when: green; the generator enumerates all sequences (count recorded here). Effort M. Depends on T031, T032.
  — 23f77f7. AggregateSplitSequenceTests: 780 sequences (5 steps, length 1..4) × source v1/v2 × in-memory/File, one player per sequence;
  green (~20 s).
- [x] T035 Insert race (FR-025 edge): two concurrent first writes of `badges` (store fault injection / `DetachedTransaction`) → one commits, the
  other re-runs its round and reads the stored target; no duplicate. Done when: green both stores. Effort S. Depends on T031.
  — 23f77f7. CommandRunnerSplitTests.Two_first_writes_of_a_target_never_duplicate_it (in-memory + File): AfterRead commits a competing
  insert, the round re-runs (BodyRuns 2), badges rev 2 with both items.

Checkpoint 3: commit `feat(platform): split-aware commits, carried split state, presence (026 phase 3)`; full suite both stores.

## Phase 4 — Write-back and metrics (US4; FR-040..FR-045)

- [x] T040 Settings (FR-040): `AggregateSettings` in `src/GameServer.Platform/GameServerOptions.cs` (group next to `:64-104`, section
  `GameServer:Aggregates`): `WriteBackUpgrades` (true), `Maintenance.PageSize` (500, 1..5000), `Maintenance.MaxDocumentsPerSecond` (100,
  1..10000) with range validation lines like `CommandSettings`. Done when: `tests/GameServer.Platform.Web.Tests/CommandSettingsStartupTests.cs`
  (or a new `AggregateSettingsStartupTests.cs`) covers defaults and each out-of-range line. Effort S.
  — 23f77f7. src/GameServer.Platform/AggregateSettings.cs (own file; GameServerOptions.Aggregates; Validate from ModuleRegistry.Validate).
  AggregateSettingsStartupTests: defaults, binding, each out-of-range line.
- [x] T041 Runner write-back (FR-040, FR-041): after the business commit rules (`CommandRunner.cs:357-400` order), add write-back writes for
  unchanged Touches that are old-version / carry-changing sources / split-state targets; drop on `HardBytes`; rebuild the receipt without
  write-backs when only they pass `ReceiptMaxBytes`; skip counter. Done when: `tests/GameServer.Platform.Tests/Commands/
  AggregateWriteBackTests.cs` — (1) v1 document of a v2 aggregate, no-op command → stored v2 rev+1, receipt `aggregates` and `updates` list it
  (payload = upgraded state); (2) setting false → nothing written (old behaviour, receipt equal to a v0.8.0-style run); (3) Reads-only old
  aggregate → not written; (4) rejection → nothing; (5) write-back doc over `HardBytes` → skipped, command `OK`, counter
  `reason=too_large`; (6) a receipt pushed over `ReceiptMaxBytes` only by write-back entries (tight `ReceiptMaxBytes` via `CommandSettings`) →
  write-backs dropped, answer and receipt bytes equal the setting-off run, counter `reason=receipt_limit`; (7) no-op touch of an absent split
  target → materialized; (8) current-version documents → no extra write (024 goldens green). Effort L. Depends on T031, T040.
  — 23f77f7. AggregateWriteBackTests (1)-(8): receipt-limit case measures the limit from receipt_size_bytes of the setting-off run; receipt
  bytes equal.
- [x] T042 Metrics (FR-044, FR-045): rename in `PlatformMetrics.cs:55`, `:115-116` (`AggregateUpgradeRead`), new
  `aggregate_upgrade_writes_total{aggregateId, writer}` recorded by the runner (`command` / `write_back`), `PlayerAggregateWriter` /
  `AccountWriter` (`writer`), bulk (`bulk`, phase 6); `aggregate_upgrade_writes_skipped_total`. Update
  `tests/GameServer.Platform.Tests/Aggregates/AggregateBudgetAndUpgradeTests.cs:69`. Done when: tests assert each label value once per document
  (not per read); `tests/GameServer.Observability.Tests` no-player-label rule green; grep `aggregate_upgrades_total` in `src/`, `tests/`,
  `docs/`, `deploy/`, `tools/` returns only release notes / history. Effort S. Depends on T041.
  — 23f77f7. Rename + aggregate_upgrade_writes_total{writer} (command/write_back/writer; AccountWriter profile + creation writes via
  Record), split/skip counters. Old name left only in the PlatformMetrics description and docs/pcr (T070). AggregateBudgetAndUpgradeTests
  collector scoped to its harness (parallel classes read old counters).

Checkpoint 4: commit `feat(platform): upgrade write-back on touch and split metrics (026 phase 4)`; full suite both stores; golden pins green.

## Phase 5 — Test kit (US6; FR-070..FR-073)

- [x] T050 `CommandContextDouble.SeedDocument` + `Presence` (FR-070, FR-051): `src/GameServer.TestKit/CommandContextDouble.cs` (configure
  phase like `Seed<TState>` `:271-292`; accepts the split source of a loaded target), loaded at freeze through `AggregateReadSet` /
  `AggregateSplits`; decide internals vs public `[EditorBrowsable(Never)]` (FR-073) and record it here. Done when:
  `tests/GameServer.Platform.Tests/TestKit/CommandContextDoubleSplitTests.cs` (or the existing kit test folder) — `Get` of an absent target with
  a seeded v2 source equals the host's state (T025 bytes); `SeedDocument` of a non-loaded, non-source aggregate throws with the declared list;
  read failures throw the host's exceptions; `Presence` answers per FR-051. Effort M. Depends on phase 4.
  — de7a1f1. Decision FR-073: internals, allow-listed (no public [EditorBrowsable(Never)] API). New partial
  src/GameServer.TestKit/CommandContextDoubleDocuments.cs: SeedDocument(id, schemaVersion, state, rev = 1, splits = null) for Touches ∪
  Reads, their split sources and the targets of Touches sources (probes); WithAggregateSettings; Presence. Loading through AggregateReadSet
  replaces the double's own Missing/Existing. CommandContextDoubleSplitTests (Platform.Web.Tests) 5 green. The IAP Presence forward test
  (T033) is IapSelfGrantingHandlerTests.The_resolver_context_forwards_presence.
- [x] T051 Preview parity (FR-043, FR-071): `PreviewCommit` / `CheckCommit` / receipt measure include write-back, materialize and carry
  writes; `ReceiptParityTests` gains a split case (`stats`-only change on a v2 source) and a write-back case: 0 bytes difference host vs
  double. Effort M. Depends on T050.
  — de7a1f1. Preview plans Changes + WithWriteBacks (receipt-limit drop measured with the runner's builder; without the encoder no receipt
  drop); write-backs appear in CommitPreview.Writes; account creation preview uses Changes without probes. ReceiptParityTests split theory
  (split.stats carry, split.stats_noop write-back, split.targets_noop materialize): receipt and document bytes equal.
- [x] T052 `AggregateEvolutionCheck.Split` (FR-072): new `src/GameServer.TestKit/AggregateEvolutionCheck.cs` + `SplitPreview`. Done when:
  tests — `SplitProbe` v2 state → `Source` without `badges` / `streak`, `Targets["badges"]`, `Targets["streak"]` (upgraded to v2); a v1 input
  is upgraded first; an invalid declaration throws with the FR-003 line; a recipe test asserts every member of the input lands once (the
  pattern the guide shows). Effort S. Depends on T050.
  — de7a1f1. src/GameServer.TestKit/AggregateEvolutionCheck.cs + SplitPreview; ModuleRegistry.SplitErrors() (internal) gives the FR-003/004
  lines. AggregateEvolutionCheckTests 4 green incl. the lands-once recipe.
- [x] T053 Kit architecture (FR-073): `tests/GameServer.Architecture.Tests/TestKitArchitectureTests.cs` allow-lists (`AllowedInternalTypes`
  `:30`, `AllowedInternalMembers` `:73`) updated for what T050 uses, or unchanged if the types are public. Done when: green; recorded. Effort S.
  Depends on T050.
  — de7a1f1. AllowedInternalTypes += AggregateReadSet, AggregateSplits, AggregateWriteInput, AggregateWritePlanner, PlannedWrite,
  SkippedWriteBack (CarriedSplit since 23f77f7); members += ModuleRegistry::get_Splits, ::SplitErrors. SplitReadPathTests allow-list +=
  AggregateEvolutionCheck.cs.

Checkpoint 5: commit `feat(testkit): seed stored documents, presence, split preview (026 phase 5)`; Platform, Architecture, SampleGame
tests green.

## Phase 6 — Census and bulk upgrade host modes (US5; FR-060..FR-067) — needs the merged 025 scan

- [x] T060 Command line (FR-060): `src/GameServer.Platform.Web/Hosting/GameServerCommandLine.cs` — `HostMode.AggregateCensus`,
  `HostMode.UpgradeAggregates`, switches `--aggregate-census [ids]` / `--upgrade-aggregates <ids>`, refusal lines (misspelled, repeated,
  combined, missing ids for upgrade) in the existing format; the host run path (`RunGameServerAsync(mode)`) dispatches like `Provision`.
  Done when: `tests/GameServer.Platform.Web.Tests/GameServerCommandLineTests.cs` covers parsing, every refusal, ids split on `,`, unknown id →
  one line exit 1. Effort M. Depends on T001.
  — Done (phase 6 commit). `GameServerCommandLineAggregates.cs` (partial record): switches, ids via `GameServerCommandLine:AggregateIds`,
  refusals `[aggregates] …` citing environments guide §6.2; dispatch through `RunInterruptibleAsync` (Ctrl+C shared with provision). Tests
  in `GameServerCommandLineAggregateTests.cs` (partial `GameServerCommandLineTests`, kept out of the 560-line file).
- [x] T061 Census (FR-061): new `src/GameServer.Platform/Aggregates/Maintenance/AggregateCensus.cs` (scan pages via the 025 API, one
  `GetManyAsync` per page, envelope-only parse incl. `splits` keys, unreadable count) + host wiring and the FR-061 line. Done when:
  `tests/GameServer.Platform.Web.Tests/AggregateMaintenanceHostTests.cs` theory in-memory + File: seeded mix (v1, v2, v3, v3 with entries,
  damaged) → exact counts on the printed lines; no write (store write counter 0); no endpoint mapped; exit 0. Effort M. Depends on T060,
  phase 3.
  — Done. `AggregateDocumentPages` (one streamed scan pass, PageSize keys per `GetManyAsync`, null skipped) + `AggregateCensus` +
  `AggregateMaintenanceRunner` (provision validation extracted to `ProvisioningRunner.ValidateAsync`, store configured via extracted
  `GameServerApplicationExtensions.ConfigureStore`, then `IStoreInitializer`). Envelope parse: new
  `AggregateDocumentSerializer.TryReadEnvelope`. Empty list prints `none`; a trailing line states the snapshot/removal-gate rule. Host tests
  run the mode as a second app on the running host's store.
- [x] T062 Bulk upgrade (FR-062..FR-065): new `src/GameServer.Platform/Aggregates/Maintenance/AggregateUpgrader.cs` — per-document
  transaction through `AggregateReadSet`, materialize absent targets, write the source at code version without `splits`, profile creation
  anchor + `account_deletions` skip (FR-064), conflict rounds, rate limit (`IClock`-based pacing testable with a fake clock), counters
  `writer="bulk"` / `kind="materialized"`, FR-065 line and exit code. Done when: `AggregateMaintenanceHostTests` — after the run the census
  shows all at v3, 0 entries, every target materialized with the split / carried state (byte compare with T025's rev-0 payload); second run
  writes nothing, exit 0; a damaged document → `unreadable 1`, exit 1; a player with a deletion record → `skipped`, nothing materialized; an
  injected CAS conflict on one document is retried; on a target id the "absent targets come from the source" line is printed. Effort L.
  Depends on T061.
  — Done. `AggregateUpgrader` + `AggregateUpgradePacer` + `AggregateUpgradeResult`. Per document: `AggregateReadSet` [doc, targets] +
  deletion record (+ profile when it is a source), plan = `WithWriteBacks(changes: [], receiptFits: true)`, profile rewritten unchanged only
  when a target is inserted. Decisions: ahead-of-code counts `unreadable`; a write-back dropped as too_large counts `skipped`; profile
  missing blocks only inserts. `Record` labels write-backs `write_back` only for writer=command, so bulk ones stay `bulk`. Final line
  `complete` only when a pass wrote nothing (and was clean). Unit tests `AggregateUpgraderTests` (Platform.Tests, both stores) + host tests.
- [x] T063 Live-traffic and purge races (FR-064): host test running a command for the same player between the bulk transaction's read and
  commit (store fault injection) → one of them re-runs, final state equals the model; a purge started during the run → no target document left
  for the purged player. Done when: green both stores. Effort M. Depends on T062.
  — Done in `AggregateUpgraderTests` (both stores): a `split.stats` command commits during the bulk transaction's delayed commit → the
  document re-runs and stores the command's xp, targets from its carried entries; a purge `BeginAsync` during it conflicts on the profile
  rewrite → re-run sees the deletion record → `skipped 1`, no target stored.

Checkpoint 6: commit `feat(hosting): aggregate census and bulk upgrade host modes (026 phase 6)`; Platform.Web, Architecture tests green.

## Phase 7 — Docs (FR-080)

- [x] T070 PCR `docs/pcr/platform.md`: §6 rewritten (split contract FR-011 table, carry and prune, write-back and its never-changes-the-outcome
  rule, metrics, census / upgrade, removal rule FR-067, deploy rule for splits); §4 (split sections at rev 0, FG-031 note), §5 (carry in the
  source budget), §13 metric table (rename + 4 counters), §17 host modes (next to provisioning `:873`), §22 settings, 019 envelope table
  (`:2073`, `splits`); remove the stale `aggregate_upgrades_total` (`:155`). Done when: every FR of groups "Split", "Write-back",
  "Census" has a sentence; grep of the old metric in `docs/pcr` is empty. Effort M. Depends on phase 6.
  — Done (phase 7 commit). §6 rewritten (write-back + never-changes-outcome, split declaration and startup rules, FR-011 table,
  carry/prune/BC-3/BC-4, Presence, metric table, census/upgrade with the snapshot/completeness rule, removal rule FR-067, deploy rule incl.
  write-back and splits); §4 split sections + FG-031 note and write-back exception; §5 carry in the budget; §13 sentence; §17 new "Census và
  nâng hàng loạt" table; §22 settings table; envelope table `splits` row. Old metric name remains only in the two BC-1 rename notes (kept on
  purpose). PCR header version line not touched (conflict risk with improve-r3 edits).
- [x] T071 Consumer guide `docs/guides/consumer-guide.md`: new section "Evolving an aggregate (slice 026, v0.8.1)" at the next free number
  after 025's — bump a version (upgrader, write-back, census, upgrader removal), split recipe (source upgrader drops, `SplitFrom`, kit
  `AggregateEvolutionCheck.Split` "lands once" test, deploy, census, `--upgrade-aggregates <source>`, removal), old clients and the minimum
  client version; §5 kit (`SeedDocument`, `Presence`); §11 bump checklist (metric rename, write-back). Example compiled verbatim as a test
  (`tests/SampleGame.Tests/GuideAggregateSplitTests.cs`, 023 T046 / 024 T060 pattern). `docs/guides/module-authoring.md` §2 (aggregate:
  split, presence). Done when: the guide example test is green; both files name `SplitFrom`, the removal rule and BC-2. Effort M. Depends on
  T052.
  — Done. Consumer guide §19 (19.1 bump a version: write-back, census, upgrade, timing rule; 19.2 split recipe, compiled example, rollout,
  removal rule, old clients via `gm.ops_gate_min_client_version`), §5.1 paragraph (`SeedDocument`, `Presence`, `WithAggregateSettings`), §11
  item 5 slice 026 paragraph (BC-1..BC-4), §13.3 code table `split_failed`. `tests/SampleGame.Tests/GuideAggregateSplitTests.cs` (2 tests
  green; guide blocks verified identical to the test by script). module-authoring §2 (write-back, `SplitFrom`, removal rule, `Presence`).
- [x] T072 HTML and ops guides: `docs/html/01-gioi-thieu.html:625` and `02-them-command.html:1053` — replace "ghi lại ở lần commit kế tiếp"
  with the accurate rule (write-back on touch by default; otherwise at the next write that changes it; bulk upgrade); `02-them-command.html:513`,
  `:583` (load step: split source; Save step: write-back / carry); `docs/html/03-deploy.html` and
  `docs/guides/environments-and-local-run.md` §6 (the two host modes next to `--provision`, exit codes, rate setting). Done when: grep
  "commit kế tiếp" in `docs/html` returns no inaccurate sentence; each page names the two switches where `--provision` is listed. Effort S.
  Depends on T070.
  — Done. 01:625 and 02:1053 sentences replaced (write-back on touch by default, else at the next changing write, bulk upgrade,
  `SplitFrom`); 02:513 / :583 load step (AggregateReadSet, split state) and Save step (write-back, carry/prune); 03 §5.5 paragraph + list
  for both switches (identity, lines, exit codes, timing rule); environments guide §6 exit-code column + new §6.2. grep "commit kế tiếp" in
  docs/html: 0.
- [x] T073 Doc sweep: grep `CreateDefault`, "state mặc định", "aggregate_upgrades", "upgrader", "SeedFrom" in `README.md`, `templates/`,
  `docs/**/*.md`, `docs/html/*.html`; each hit handled or justified here. Done when: list recorded. Effort S. Depends on T072.
  — Done. Hits: `aggregate_upgrades` → only BC-1 rename notes (PCR §6, §13; guide §11); `SeedFrom` → none outside specs/releases; `state mặc
  định` PCR §4:122 → split note added; `CreateDefault`/`upgrader` in guide §13.3 code table → `split_failed` and damaged `splits` added; PCR
  §25 compact row (no bump, no write-back: accurate), html 01:678, 02:662, module-authoring:319 → unrelated, unchanged. README.md,
  templates/: no hit.

Checkpoint 7: commit `docs: aggregate split, write-back, census and bulk upgrade (026)`.

## Phase 8 — Release and verify

- [x] T080 `release-notes-draft.md` final (024 format): shipped names, commits, deviations, test totals, zh-pvp upgrade items re-read against
  the game repository (read-only; record its HEAD; every file:line of spec "zh-pvp upgrade items" checked). Done when: every BC has a row and a
  migration; every checklist item names a game file. Effort S. Depends on T073.
  — Done. `release-notes-draft.md` status implemented: shipped names (`AggregateSplit(source, sourceSchemaVersion, initialState,
  initialSchemaVersion)`, `AggregatePresence`, settings `WriteBackUpgrades` / `Maintenance:PageSize` / `MaxDocumentsPerSecond`, metric
  labels, host-mode lines and exit codes, completeness rule), Implementation (commits, 8 deviations), Verification, defaults += 4
  implementation defaults; BC-1..BC-4 rows with migration; zh-pvp items re-read at `deadgate-server` HEAD `ba381cc` (read-only): every
  file:line checked (ProgressStore `:12` + 10 code-use files listed, ProgressState `:39-48`, GameAggregates `:23-29`, ProgressUpgrades
  `V3ToV4 :82`, Split.cs touch table `:29-49`, GameWireMapping `:13-35`/`:17`, GameModule `:50`, proto `:15`/`:21`/`:22`, the carry test
  files), item 1 says no `SplitFrom` after the reset. VERIFY renumbered V-CB10..15 → V-CB13..18 (025 took V-CB10..12) + V-CB19 (range-scan
  lifetime); tasks.md T082 and risks table follow.
- [x] T081 `--no-incremental` Release build 0 warnings; full suite in-memory and File; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests;
  `SdkPublicApiTests` unchanged (no SDK change); ConsumerFixture build. Done when: totals recorded here (T001 baseline + new tests, 0 failed,
  same skips; a timing flake re-run alone 3× and recorded as 024 did). Effort S.
  — Done. `--no-incremental` Release build 0 warnings / 0 errors; in-memory 4 063 / 3 910 passed / 153 skipped / 0 failed and File 4 063 / 3
  910 / 153 / 0 (T001 3 936 + 127 new, same skips); after the phase 8 Couchbase gate classes (4 tests, skipped without Couchbase) 4 067 / 3
  910 / 157 / 0 on both stores; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100 (99 + `SplitReadPathTests`); `SdkPublicApiTests`
  green, no SDK change; ConsumerFixture built, Fixture.Tests green. No timing flake in any run (the two known telemetry flakes passed).
- [x] T082 Couchbase / gate items (VERIFY table of the draft, V-CB13..V-CB19; renumbered from V-CB10..V-CB15, 025 took V-CB10..V-CB12):
  run on the gate machine if Couchbase is available, else
  "not run" with the reason and the rows go to the round gate list. Done when: each row has a result or the reason. Effort M.
  — Done (EE 7.6.13 local, shared with the 027 agent's runs). V-CB13 full integration suite 192 / 186 passed / 4 skipped / 2 failed: the
  V-CB16 test on a JSON member-order assertion (fixed to compare values, rerun alone passed) and
  `CouchbaseProvisioningTests.A_missing_collection_stops_the_host_…` (serving host does not exit in 120 s after a dropped collection) which
  fails identically on base `5d39850` (temp worktree) → pre-existing, round gate list. V-CB14..V-CB17 automated as
  `CouchbaseAggregateEvolutionTests` / `CouchbaseAggregateMaintenanceTests`: passed. V-CB18 burst 3 runs: 5.9/9.1/12.7 ms, one
  Couchbase-side stall run (KV timeouts after the suite's scope drops), 6.0/9.2/10.7 ms; verify 20/20 → within G9. V-CB19 (opt-in
  `CouchbaseScanPauseTests`): scan paused 90 s continues, 330 s fails loudly (RangeScanContinue 75 s timeout) → rule `PageSize /
  MaxDocumentsPerSecond` ≤ 60 s in PCR §17 and environments §6.2.
- [ ] T083 tech-lead review; fix; re-review until APPROVE. Done when: review sections appended here with every finding fixed or
  owner-deferred. Effort M.
- [ ] T084 After APPROVE: input for `docs/releases/v0.8.1.md` (round close): fixed FG ids (FG-062, FG-063, FG-030), what is new, BC rows
  `026/BC-1..BC-4`, zh-pvp checklist items, gate rows, defaults row 026, test totals. Done when: the draft's sections are ready to paste and
  the round memory names them. Effort S. Depends on T083.
  — T083 / T084 open: the tech-lead review runs outside the implementing agent (coordinator); the draft's sections (Fixed, BC table,
  zh-pvp items, VERIFY, defaults, Verification) are ready to paste once it approves.

## Review r1 (tech-lead, CONDITIONAL; fixed 2026-12-06)

- [x] T085 Step 0: merge `improve-r3` (025 review fixes, 027 economy) into `026-aggregate-evolution`. Done when: conflicts resolved, the
  027 filters still apply on every 026 read path, build and both stores green.
  — `ccdb850`. Two conflicts: `GameServerApplicationExtensions.cs` (kept 026's extracted `ConfigureStore(IServiceProvider,
  ModuleRegistry)` and 027's `ValidateServices(…, configFailed)` with `ClientStateFilters.Check(…, createFilters: !configFailed)`);
  `consumer-guide.md` (027 keeps §19 Economy, 026 becomes **§20** "Evolving an aggregate", 20.1/20.2; §11 bump bullets both kept;
  cross-references renumbered in the guide, `environments-and-local-run.md`, `module-authoring.md`, `02-them-command.html`,
  `GuideAggregateSplitTests`, this draft). Re-grep: `ToPayload` goes through `AggregateWireMapperRegistry.ToPayload(aggregateId, state)`
  (027 filters applied; `SectionWriter`), `new QueryContext(…, hidden, filters)` in `QueryRunner`, split-aware reads through
  `PlayerSnapshotReader`.
- [x] T086 **M1** reads outside a transaction can show a split target's default during a torn commit (Couchbase makes a transaction's
  documents visible one by one: source rewritten without the entry, target still absent).
  — `c8a36ef`. `AggregateReadSet.ReadAsync` reads again, inside a read-only transaction (sources then targets), only the pairs where the
  target is absent and the source is past `SourceSchemaVersion` with no entry for it (`AggregateDocumentSerializer.IsUncarriedSplit`,
  allocation-free); no split → no extra work. Replay reads through the read set too. Tests `SplitTornReadTests` (in-memory interleaved
  read = the torn state; snapshot / GM / single reader show `[a,b,w]` rev 1; an uncarried default is confirmed once; no transaction for a
  pre-split source, a carried entry, a stored target, no source, a game without a split); they fail with the re-read disabled. Couchbase
  gate V-CB24 (`CouchbaseSplitConsistentReadTests`): 8 reader loops over 60 players during `--upgrade-aggregates stats` passes.
- [x] T087 **M2** (docs) rolling-deploy rule for a split: no pre-split instance serves once a split-aware one serves; recreate or
  blue/green; never roll back across the split; `WriteBackUpgrades=false` does not help.
  — Docs commit (T095): PCR `platform.md` §6 "Luật deploy của split", consumer guide §20 "Deploy rule for a split", `03-deploy.html`
  deploy step 4 + rollback row, `module-authoring.md`, release notes "## Deploy".
- [x] T088 **m1** startup check of `PageSize / MaxDocumentsPerSecond` ≤ 30 s.
  — `5f0dece`. `AggregateSettings.Validate` (also for the census rate): one `[deployment] GameServer:Aggregates:Maintenance: …` line with
  its Fix; PCR §17 "Giới hạn" row says checked. Test `AggregateSettingsStartupTests`.
- [x] T089 **m2** exit codes of the maintenance runner; SIGTERM like Ctrl+C.
  — `5f0dece`. `HostExitCodes.UpgradeIncomplete` 3 (a pass wrote documents), `UpgradeDocumentsFailed` 4, `MaintenanceStoreFailed` 5,
  `MaintenanceInterrupted` 6 (line `interrupted (Ctrl+C or SIGTERM); run again …`); `RunInterruptibleAsync` uses
  `PosixSignalRegistration` for SIGINT and SIGTERM (also `--provision`, exit code unchanged). Table in environments guide §6.2, PCR §17,
  `03-deploy.html`. Tests `AggregateMaintenanceHostTests` (3 → 0, 3 → 4, 6, 5). SIGTERM itself not unit-tested (signalling the test
  process is unsafe).
- [x] T090 **m3** a carried entry whose target is no longer declared fails loudly.
  — `638b3ce`. `AggregateWritePlanner.Pruned` throws `UndeclaredCarry` → `split_failed` / `AGGREGATE_UNREADABLE`, nothing committed; a
  write-back of such a source is dropped `split_failed`. Removal procedure (consumer guide §20, module-authoring, PCR §6) says so. Tests
  `SplitCarryReviewTests` (command fails, document unchanged, no receipt, read-failure metric; write-back dropped and counted).
- [x] T091 **m4** per-command allocations without splits.
  — `638b3ce` (+ the read set's lazy probe array in `c8a36ef`). `WithWriteBacks` early exit (`MayWriteBack`: no split and no stale
  touched document) in a separate `Plan` method so the closure is not allocated on the exit path; `Changes` builds no sets without splits;
  `TryReadCarried` → `LoadedAggregate.NoCarriedSplits`; runner `NoProbes`. Measured (`NoSplitAllocationTests`, `GAMESERVER_PERF=1`,
  in-memory, 500 increments after 50): 24 660 → ~22 384 B/command; planner 3 624 → 1 616 B; `WithWriteBacks` 0 B (asserted).
- [x] T092 **m5** planning a carry is not a split read.
  — `638b3ce`. `Carry` → `Serializer.LoadCarry` (no `aggregate_split_reads_total`); readers still count. Test
  `Planning_the_carry_of_a_source_write_is_not_a_split_read`.
- [x] T093 **m6** census rate limit.
  — `5f0dece`. `MaxCensusDocumentsPerSecond` 1..10000 (1000); `AggregateUpgradePacer.WaitAsync(documents)` before each census page.
  Documented in PCR §17 + settings table, consumer guide §20, environments guide, `03-deploy.html`. Test
  `The_census_reads_each_page_only_when_its_documents_are_due`.
- [x] T094 **nit** a write-back dropped because its carry cannot be built records `split_failed`.
  — `638b3ce`. `SkippedWriteBack.SplitFailed`; dropped like an oversize write-back, the rest re-planned. Test
  `A_write_back_whose_carry_cannot_be_built_is_counted_as_split_failed`.
- [x] T095 Docs, release notes, verification.
  — Docs commit. `--no-incremental` Release build 0 warnings; in-memory 4 250 / 4 088 / 162 skipped / 0 failed; File 4 250 / 4 088 /
  162 / 0; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100. Couchbase (`--parallel none`, EE 7.6.13): `CouchbaseAggregateEvolutionTests` + `CouchbaseSplitConsistentReadTests` 4 / 4
  passed (a first run on older binaries timed out in the scan-visibility wait, flusher lag on the shared node; rerun on the final build
  green). V-CB24 alone: 1 094 715 reads over 2 passes (exit 3 wrote 180 documents, then exit 0), 7 read-only transaction attempts (the
  torn window hit 7 times, each read showed `[a,b]` / best 9), 0 defaults.

## Review r2 (tech-lead, CONDITIONAL; fixed 2026-12-06)

- [x] T096 **M1** the read-only re-read ran on every read of a player whose split state is the default (carry writes no entry for it),
  until a command wrote the target; the release note's claim that `--upgrade-aggregates <source>` materializes it was false (the upgrader
  skips such sources, the planner materializes only `FromSplit` targets).
  — `d0cd676`. `AggregateReadSet.ReadAsync(store, now, token)` re-reads an uncarried pair only when the source's `updatedAtUtc` is within
  `AggregateReadSet.TornWindow` (internal constant, 5 minutes: transaction expiration + 60 s lost-transaction cleanup + clock skew, XML doc
  with the derivation) of `now`, or cannot be parsed / is absent (`AggregateDocumentSerializer.TryReadUpdatedAt`). `now` = `IClock.UtcNow`
  from `PlayerSnapshotReader` (constructor gains `IClock`, 026/BC-5) and the runner's replay (the only callers of `ReadAsync`). The no-split
  path returns before any of it (allocation-free). Tests `SplitTornReadTests.An_uncarried_default_is_read_again_only_when_its_source_was_written_within_the_torn_window`
  (long ago 0, exactly the window ago 0, within 1, ahead of the clock 1, unparsable 1, absent 1); they fail with the window check removed.
  V-CB24 reads on the wall clock (`SystemClock`), as production.
- [x] T097 **M2** the re-read replaced a shared source but re-read only the uncarried targets: a carried target stored between the plain read
  and the transaction loaded as its default at rev 0.
  — `d0cd676`. Every requested target of each re-read source is read in the transaction (index loops, no LINQ). Test
  `The_re_read_reads_every_requested_target_of_its_source_so_a_carried_target_stored_meanwhile_is_shown` (`stats` → `badges` uncarried,
  `streak` carried; `split.targets_noop` stores `streak` and `split.stats` prunes its entry between the plain read and the transaction;
  `streak` shows `{current 2, best 7}` rev 1); fails with the old target selection. Deviation: the interleave is a spy hook before the
  transaction (`PlainReadSpy.BeforeNextTransaction`), not `InterleaveNextGetMany` — transactional reads never take an interleave, and the
  transaction's first read has one key (the source), so it cannot be split.
- [x] T098 **m1** cancellation, bound and failure mapping of the re-read.
  — `d0cd676`. The body calls `cancellationToken.ThrowIfCancellationRequested()` first; bound 3 s (KV timeout 2.5 s); a
  `TransactionFailedException` / `TransactionConflictExpiredException` is rethrown as a `TimeoutException` naming player, keys and bound,
  the transaction's exception inside: never a transaction outcome (callers map those to `CONCURRENT_UPDATE`); the error middleware logs it
  once (`Unhandled exception.`, `ExceptionMiddleware`) and answers `INTERNAL`, as a failed plain KV read. Plain reads throw the store's own
  exception, which differs per store, so the shared type is the timeout. Tests `The_re_read_stops_on_the_request_s_cancellation`,
  `A_failed_re_read_is_a_failed_read_not_a_transaction_outcome` (both transaction exceptions).
- [x] T099 **m2** a read-only transaction consumed a queued test fault.
  — `d0cd676`. `InMemoryDocumentStore.RunTransactionAsync` takes a fault only when the attempt staged a write; the File store runs on the
  same in-memory index (no separate fault path). `StoreFaultInjector` doc says so. Test
  `InMemoryDocumentStoreFaultTests.A_read_only_transaction_does_not_take_a_queued_fault`.
- [x] T100 **m3** + docs, release notes, verification.
  — `957e74b`. Environments guide §6.2: a second signal does not force exit; the Kubernetes grace period must cover one transaction
  expiration (+ host dispose). PCR platform §4 (torn window, every target, token / 3 s / failure mapping), consumer guide §20 (cost only in
  the 5 minutes after a source write), release notes (feature bullet, BC-5, decisions, known limitation without the false bulk-upgrade
  claim, commits, verification). `--no-incremental` Release build 0 warnings; in-memory 4 260 / 4 097 / 162 skipped / 1 failed and File
  4 260 / 4 097 / 162 / 1, the failure environmental (`PersistentConfigCacheTests` finds a stray `%TEMP%\x.json` from another worktree's
  run; passes with a clean `TEMP`); `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100. Couchbase EE 7.6.13 `--parallel none`:
  `CouchbaseAggregateEvolutionTests` 3 / 3; V-CB24 timed out once in the scan-visibility wait (shared node flusher lag, before any read),
  passed on the rerun alone.

## Dependency summary

025 merged → T001 → T002, T003 → T010 → T011, T012 → T020 → T021, T026 → T022, T023 → T024, T025 → T030 → T031 → T032, T033, T035 → T034 →
T040 → T041 → T042 → T050 → T051, T052, T053; T060 (after T001; parallel with phase 5 once phase 3 is in) → T061 → T062 → T063 → T070 → T071
(also needs T052) → T072 → T073 → T080 → T081 → T082 → T083 → T084.

## Acceptance test map

| # | Requirement | Task / test |
| --- | --- | --- |
| 1 | Unsplit game byte-for-byte (keys, receipts, sections) | T002, T022, T030, T041 (8), T025 |
| 2 | Split state rules (absent / below / at / past source version, entry, present target) | T020 |
| 3 | Every reader shows the same split state at rev 0 (snapshot, login, query own/other, GM, command, replay) | T022, T023, T025 |
| 4 | Target command needs no source Touch/Read; hidden read only | T030, T025 |
| 5 | Source write carries / prunes / materializes; never lost, never read twice | T031, T032, T034 |
| 6 | Split failures: `split_failed`, `version_ahead`, never drop on a failed carry | T020, T031 (5) |
| 7 | Startup rules and chains | T012 |
| 8 | Guard and architecture rule for forgotten read paths | T020, T024 |
| 9 | `Presence` | T011, T033, T050 |
| 10 | Write-back on touch, off switch, never changes the outcome | T041 |
| 11 | Metric rename and per-document counters | T026, T042 |
| 12 | Census exact counts, read-only | T061 |
| 13 | Bulk upgrade completes splits, idempotent, live traffic and purge safe | T062, T063 |
| 14 | Kit seeds old documents, preview parity, split preview | T050, T051, T052 |
| 15 | Docs accurate (pages 01/02, PCR §6) | T070, T072 |

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| The read/commit change alters games without splits (every read and command of every game) | High | Golden read keys + receipts pinned before the change (T002, 024 goldens); split code paths only when `Splits` is non-empty; full suite both stores (T081); Couchbase suite and burst (V-CB13, V-CB18) |
| A read path forgets the split source and shows the default (silent data "loss" to the client) | High | Guard throws on an absent split target without input (T020); architecture allow-list of serializer callers (T024); end-to-end reader matrix (T025) |
| A source is rewritten after its upgrader dropped the moved part while a target is absent | High | Carry rule FR-021 in every writer (T031, T032); conservative non-probing writers; a carry that cannot be built fails the write (FR-024); sequence test over all paths (T034) |
| Source + carried entries exceed 64 KiB → commands on that player fail `AGGREGATE_TOO_LARGE` | Med | Runner materializes touched targets and prunes existing ones (FR-021/FR-023); bulk upgrade clears carries; documented budget note (PCR §5); test T031 (6) |
| Write-back increases writes and section updates; rolling deploy meets `version_ahead` sooner | Med | Never changes the outcome (T041 (5), (6)); off switch; PCR §6 / 03-deploy deploy rule; burst re-measured (V-CB18) |
| Write-back pushes a receipt over its limit or an aggregate over its budget | Med | Dropped, not refused (FR-041), tested (T041) |
| `SplitFrom` removed before the census is clean → un-materialized split states read as default | Med | Removal rule (FR-067) in PCR and guide; census counts carries; bulk upgrade completes the split; release-notes "Known limitations" |
| Bulk upgrade races live commands or an account purge | Med | CAS rounds, profile creation anchor + deletion-record skip (FR-064), tests T063, V-CB16 |
| 025 scan API differs from the assumed name or is late | Low | Phase 6 isolated; T001 pins the merged API; nothing else depends on it |
| Snapshot interleaving shows a target's default at rev 0 for one response (FG-031 class) | Low | Closed in review r1 M1 (T086): an uncarried pair is read again in a read-only transaction; bounded to the torn window and every target of the source (review r2, T096, T097); PCR §4 |
| Metric rename breaks a dashboard | Low | BC-1 row; no use found in framework or game (research R7) |
| Kit needs Platform internals (`AggregateReadSet`, `AggregateSplits`) | Low | Allow-list or public `[EditorBrowsable(Never)]` (024 precedent), decided in T050/T053 |

## Review r3 (APPROVE; minors fixed by the orchestrator)

- [x] T101 m1 `GameServer:Transactions:ExpirationSeconds` > 60 refused at startup (`TransactionSettings.Validate`, in `ValidateBackgroundWork`); test `ModuleRegistryTests.Transaction_expiration_above_sixty_seconds_is_refused`; 026/BC-6; PCR platform config table.
- [x] T102 m2 `AggregateReadSet.TornWindow` XML doc: expiration (≤ 60 s) + durable overtime (5 s) + cleanup window (60 s) ≈ 125 s, the rest covers skew.

