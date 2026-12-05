# Release notes draft — slice 026 aggregate-evolution

Framework `0.8.0` + slices 025–028 (round 3, unreleased; the version is bumped to `0.8.1` at round close). Input of the round note
`docs/releases/v0.8.1.md` (task T084), written like the 024 draft (cross-slice ids `026/BC-n`). Branch `026-aggregate-evolution` (worktree
`gs-026`, from `improve-r3` @ `5d39850`, 025 merged). **Status: implemented** (2026-12-05): names below are the shipped ones; zh-pvp items
re-read against `deadgate-server` `ba381cc` (read-only, HEAD `ba381cc`).

**Fixed:** FG-062 (a game splits an aggregate: `SplitFrom` builds a new aggregate's state from its source, the moved part is carried in the
source document until the target is stored — never duplicated, never lost), FG-063 (the new section has its data from the first login at rev
0 in every read path; no client fallback, no section alias), FG-030 (write-back of upgraded documents on touch, per-document upgrade counter,
census of documents per `schemaVersion`, bulk upgrade host mode, accurate docs). **Breaking:** BC-1 to BC-5 (table below).

**Unchanged:** wire, catalog, sections and `SectionWriter`, error codes (no new code; new read-failure reason `split_failed` maps to
`AGGREGATE_UNREADABLE`), receipts (no new field), GM API, Unity SDK and package, `--provision` and collections, every read and commit of a game
without `SplitFrom` and with current-version documents (byte-for-byte: golden read keys and receipts).

## Aggregate split (FG-062, FG-063)

- Declare on the target: `new PlayerAggregateDescriptor<GuideState>("guide", 1, true, () => new()) { SplitFrom = new AggregateSplit("progress",
  sourceSchemaVersion: 3, initialState: v3 => …, initialSchemaVersion: 1) }` (`initialState`: `Func<JsonObject, JsonObject?>`, pure, null =
  the target's default); the source bumps past `sourceSchemaVersion` with an upgrader that drops the moved part.
- Split state of a target without a document: source absent → default; source ≤ `sourceSchemaVersion` → source upgraded to it,
  `initialState`, target upgraders; source newer → the carried entry `splits.<target>` of the source envelope, else default. A stored target
  never looks at its source.
- Every reader (snapshot, login, query, GM view, command, replay) loads the source key with the target (one `GetManyAsync`); a command on the
  target needs no Touch or Read of the source.
- Writing the source: target stored → no entry (pruned); target written in the same transaction → no entry; otherwise the target's split
  state is carried in the source envelope. Writers that cannot know (single-aggregate writers) keep entries.
- Startup lines `[module …] aggregate '…' split from '…' … (FG-062)`; no chains; not on `profile`.
- `ICommandContext.Presence(id)` → `AggregatePresence(Exists, Rev, FromSplit)` (default interface member throws `NotSupportedException`;
  the runner's context and the kit double implement it).
- A split failure (an `initialState` that throws, a damaged `splits` entry) is read-failure reason `split_failed` →
  `AGGREGATE_UNREADABLE`; a carry that cannot be built fails the source write (never drops the moved data). A carried entry whose target
  is no longer a split target of the source (its `SplitFrom` removed too early) also fails the write `split_failed`, nothing committed: the
  entry is the only copy of the part (review r1 m3; removal procedure in consumer guide §20).
- Reads outside a transaction (snapshot, login, query, GM view, replay) never show a split target's default while the commit that inserted
  it is half visible (Couchbase makes a transaction's documents visible one by one): a source past `sourceSchemaVersion` without an entry
  for an absent target, written less than `TornWindow` (5 minutes) before the read, is read again with every requested target of it inside
  a read-only transaction (review r1 M1, r2 M1, r2 M2). Cost: none without a split or when nothing is uncarried; for a player whose target
  is absent with its default state, one read-only transaction per read only in the 5 minutes after a write of the source (its
  `updatedAtUtc`; unparsable = re-read). The re-read honours the request's token, is bounded at 3 s, and fails as a failed read
  (`TimeoutException` → `INTERNAL`), never as a transaction outcome (review r2 m1).

## Upgrade write-back, metrics, census, bulk upgrade (FG-030)

- `GameServer:Aggregates:WriteBackUpgrades` (default true): a touched, unchanged aggregate stored at an older version (or a split source /
  target to settle) is written at the code version in the same transaction; dropped when it would exceed the aggregate budget or the receipt
  limit — the command's outcome never changes.
- Metrics: `aggregate_upgrade_reads_total` (renamed), `aggregate_upgrade_writes_total{writer}`, `aggregate_split_reads_total`,
  `aggregate_split_writes_total{kind}`, `aggregate_upgrade_writes_skipped_total{reason}`.
  Labels: `writer` = `command` | `write_back` | `writer` | `bulk`; `kind` = `materialized` | `carried` | `pruned`; `reason` = `too_large` |
  `receipt_limit` | `split_failed` (a write-back whose carry cannot be built, review r1 nit). `aggregate_split_reads_total` counts reads that
  show a split state, not the carry a writer plans (review r1 m5).
- Host modes (`GameServerCommandLine` → `HostMode.AggregateCensus` / `HostMode.UpgradeAggregates`, `AggregateMaintenanceRunner`, guide
  `environments-and-local-run.md` §6.2): `--aggregate-census [ids]` (no ids = every aggregate; one line per aggregate
  `census <id>: N documents; schemaVersion v=n, …; carrying <target>=n, …; unreadable n`; read-only, no hosted service, no endpoint;
  paced at `GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond` 1..10000 (1000) documents read per second, review r1 m6) and
  `--upgrade-aggregates <ids>` (one transaction per document: rewrites old documents at the code version, materializes absent split targets
  next to the profile creation anchor, prunes carries; skips players with an `account_deletions` record or without a profile; 3 rounds on a
  conflict; `GameServer:Aggregates:Maintenance:PageSize` 1..5000 (500) keys per `GetManyAsync`, `MaxDocumentsPerSecond` 1..10000 (100) on
  `IClock`). Last line `upgrade: complete: this pass wrote nothing (…)` (exit 0), or `upgrade: not complete: this pass wrote N documents;
  run it again …` (exit 3), or `upgrade: not complete: N documents unreadable, in conflict or skipped; …` (exit 4); a store failure (e.g. a
  scan that timed out) is one `stopped, the store failed: …` line, exit 5; Ctrl+C or SIGTERM prints `interrupted (Ctrl+C or SIGTERM); run
  again …`, exit 6 (review r1 m2: new `HostExitCodes` `UpgradeIncomplete` 3, `UpgradeDocumentsFailed` 4, `MaintenanceStoreFailed` 5,
  `MaintenanceInterrupted` 6; a script loops while the exit is 3). Unknown id, mode combinations, misspellings, invalid settings: one line
  each, exit 1. `--provision` also handles SIGTERM like Ctrl+C now (its line reads `interrupted (Ctrl+C or SIGTERM)`, exit code
  unchanged). Startup refuses `PageSize / MaxDocumentsPerSecond` or `PageSize / MaxCensusDocumentsPerSecond` above 30 s (one `[deployment]`
  line with its Fix, review r1 m1). Built on 025's
  `IMaintenanceScanStore.ScanKeysAsync` (one unordered streamed pass; Couchbase reads the on-disk snapshot).
- Completeness rule (environments guide §6.2, PCR §6, consumer guide §20.1): a pass proves the upgrade done only when it wrote nothing and
  started after every server ran the new code and the store had persisted its writes (Couchbase: the scan reads the on-disk snapshot).
- Removal rule: remove `SplitFrom` / an upgrader only after the census shows nothing left for it.
- Kit: `CommandContextDouble.SeedDocument(id, schemaVersion, state)`, `.Presence(id)`, `.WithAggregateSettings(…)`, `PreviewCommit` parity
  with the runner (write-back, carry), `AggregateEvolutionCheck.Split(source, storedVersion, state, modules…)` → `Source` / `Targets`.

## Deploy (review r1 M2)

- Rule for the first release with a `SplitFrom`: no instance of the code before the split may serve once any split-aware instance
  serves. Ship it by **recreate** (stop every old instance, then start the new ones) or **blue/green** (all traffic switched at once), not by
  a rolling deploy, and never roll back across the split once the new code has served (roll forward). Why: a new instance stores the target
  (a command touching only the target) while the source is still at the pre-split version; an old instance then changes the moved part
  inside the old source; every reader from then on reads the stored target only, so that change is lost silently.
  `WriteBackUpgrades=false` does not help: storing the target is the handler's write, not a write-back. PCR `platform.md` §6 "Luật deploy
  của split", consumer guide §20 "Deploy rule for a split", `docs/html/03-deploy.html` deploy step 4 and rollback row. Releases without a new
  `SplitFrom` keep the existing rule (new `schemaVersion` readable everywhere before anything writes it).

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| 026/BC-1 | `aggregate_upgrades_total` renamed `aggregate_upgrade_reads_total` | dashboards / alerts | series disappears | rename; use `aggregate_upgrade_writes_total` for documents |
| 026/BC-2 | Write-back on touch (default on) | tests asserting no write on old-version documents; clients | extra rev, receipt `aggregates` entry, section update with same payload | expect it, or `WriteBackUpgrades=false` |
| 026/BC-3 | `AggregateDocumentSerializer.Load` / `TryLoad` throw for an absent split target without its source | direct serializer callers (tests) | `InvalidOperationException` | read through host readers / kit |
| 026/BC-4 | Optional fifth envelope field `splits` on a split source | raw `pa_*` readers | unknown field | ignore unknown envelope fields |
| 026/BC-5 | `PlayerSnapshotReader` constructor takes an `IClock` (fourth parameter; review r2 M1) | code that constructs it directly (tests); DI resolution is unchanged | CS7036 | pass the host's clock (`IClock`), or resolve it from DI |
| 026/BC-6 | `GameServer:Transactions:ExpirationSeconds` above 60 fails the start (review r3 m1; PERF-02, torn-read window of split reads) | deployments that raised it | `[deployment] GameServer:Transactions:ExpirationSeconds is {n}; it must be at most 60 …`, exit 1 | set it to 60 or less (default 10) |

## Dead Gate (zh-pvp) upgrade items — after the `v0.8.1` tag

Re-read at `deadgate-server` `ba381cc` (read-only, T080): every file:line below checked.

1. Delete `src/ZhPvp.Game/State/ProgressStore.cs` (FG-062 marker `:12`) and its use in 10 `src/` files (`ZhPvp.Game.Adapters/Ghosts/
   GhostFinder.cs`, `ZhPvp.Game/Battle/EndBattleHandler.cs`, `Battle/StartBattleHandler.cs`, `Cheat/CheatOnboardingSetHandler.cs`,
   `Cheat/CheatTutorialFinishHandler.cs`, `Cheat/CheatTutorialResetHandler.cs`, `Guide/GuideCommand.cs`, `Matching/FindGhostHandler.cs`,
   `State/MatchingState.cs`, `State/PlayerProgress.cs`): handlers `Get` / `Set` `guide` / `matching` directly; carry members
   `src/ZhPvp.Game/State/ProgressState.cs:39-48` (`GuideCarry`, `MatchingCarry`); the game resets its data, so with schema option (a)
   `src/ZhPvp.Game/State/ProgressUpgrades.cs` (whole, `V3ToV4` `:82`) goes and `src/ZhPvp.Game/State/GameAggregates.cs:23-29` returns to
   `schemaVersion: 1` without upgraders (doc comments `:6-10`, `:22`, `:31`, `:35`) — no `SplitFrom` needed after a reset. Tests:
   `tests/ZhPvp.Tests/Game/ProgressStoreTests.cs`, `ProgressUpgradeTests.cs`, carry cases `MatchingStateTests.cs:14-29`,
   `GameSectionsTests.cs:78-108`, `:369`, `:408-428`, `GuideHandlerTests.cs:176-191`, `CheatTutorialResetHandlerTests.cs:134-140`.
2. Delete `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Split.cs`; drop `progress` from commands that touched it only for the carry
   (touch table `:29-49`; e.g. `guide.mark_seen`, `tutorial.*`, `cheat.onboarding_set` touch `progress` only for the carry).
3. Delete the FG-063 carry emission `src/ZhPvp.Game.Adapters/GameWireMapping.cs:13-35` (marker `:17`), hidden path
   `src/ZhPvp.Game.Adapters/GameModule.cs:50`, fallback proto fields `zhpvp_game.proto:15`, `:22`, recent_* of `:21`; client reads sections
   `guide` / `matching` only.
4. Metric rename (no game dashboard at `ba381cc`).
5. Write-back: no effect after the data reset.
6. Next split after launch: consumer guide "Evolving an aggregate".
7. Friction log: FG-062, FG-063, FG-030 → `fixed-in-v0.8.1` → `workaround-removed` after 1–3.

## Implementation

Commits on `026-aggregate-evolution` (from `improve-r3` @ `5d39850`; not pushed):

| Commit | Content |
| --- | --- |
| `4daff8f` | T001–T003: baseline, golden read-key pins of reads without splits, split fixture module (`tests/Shared/SplitProbeModule.cs`) |
| `63edf19` | T010–T012: `AggregateSplit`, `SplitFrom`, `AggregatePresence`, `ICommandContext.Presence`, registry split rules and startup lines |
| `23f77f7` | Phases 2–4 (T020–T042): `AggregateReadSet` split-aware reads in every reader, carry / prune / materialize in every writer, `Presence`, upgrade write-back, metrics |
| `de7a1f1` | Phase 5 (T050–T053): kit `SeedDocument`, `Presence`, preview parity, `AggregateEvolutionCheck.Split`; kit architecture allow-list |
| `c379663` | Phase 6 (T060–T063): `--aggregate-census` / `--upgrade-aggregates` host modes, `AggregateCensus`, `AggregateUpgrader`, pacer |
| `c21569b` | Phase 7 (T070–T073): PCR platform §4/5/6/13/17/22, consumer guide §5.1/§11/§19 (§20 after the merge; + `GuideAggregateSplitTests`), module-authoring §2, html 01/02/03, environments guide §6.2 |
| `4f7b216` | Phase 8 (T080–T082): this draft, `CouchbaseAggregateEvolutionTests` (V-CB14..V-CB17), scan pause rule, tasks ticks |
| `ccdb850` | T085: merge `improve-r3` (025 review fixes, 027 economy); 027 keeps consumer guide §19 (Economy), 026's section is now **§20** "Evolving an aggregate" (cross-references renumbered) |
| `c8a36ef` | T086 review r1 M1: consistent re-read of an uncarried split pair (`AggregateReadSet`, `IsUncarriedSplit`), replay through the read set |
| `638b3ce` | T090–T092, T094 review r1 m3, m4, m5, nit: undeclared carry fails `split_failed`; no-split planner early exit and shared empties; `LoadCarry` not counted; write-back dropped `split_failed` |
| `5f0dece` | T088, T089, T093 review r1 m1, m2, m6: pause rule checked at startup, exit codes 3–6 and SIGTERM, census pacer |
| `d0cd676` | T096–T099 review r2 M1, M2, m1, m2: re-read bounded to the torn window, every requested target of a re-read source, token / 3 s / read failure, read-only transactions take no queued fault |
| `957e74b` | T100 review r2 m3 + docs: PCR §4, consumer guide §20, environments guide §6.2 signals, this draft |

Deviations from the plan (no design change unless stated):

- Phase 6 does not page by cursor: 025 shipped one unordered streamed pass (`ScanKeysAsync(KeyScanQuery)`), so census and upgrade batch the
  yielded keys `PageSize` at a time into one `GetManyAsync`; "complete" only after a pass that wrote nothing (T001 note, 025 review input).
- Phases 2–4 landed in one commit (`23f77f7`) instead of one per phase: the read set, the writers and write-back were built and tested
  together (they share `AggregateWritePlanner`).
- T024 (forgotten read paths) is its own file `tests/GameServer.Architecture.Tests/SplitReadPathTests.cs` (regex over `src/`, allow-list with
  reasons) instead of a case in an existing architecture test.
- The IAP presence test planned in phase 3 moved to phase 5 (needs the kit's `Presence`).
- FR-073: the kit uses Platform internals through the allow-list (`TestKitArchitectureTests.AllowedInternalTypes`), no public
  `[EditorBrowsable(Never)]` API.
- T063 races are runner-level tests in `tests/GameServer.Platform.Tests/Aggregates/AggregateUpgraderTests.cs` (both stores, store fault
  injection) rather than host tests; the host tests (`AggregateMaintenanceHostTests`) cover the modes end to end.
- Extracted helpers for the new host modes: `ProvisioningRunner.ValidateAsync` and `GameServerApplicationExtensions.ConfigureStore` (shared
  with `--provision` / the serving path; behaviour unchanged, covered by their existing tests). `RunInterruptibleAsync` replaces the
  provision-only Ctrl+C wrapper.
- Docs: the PCR header version line is not touched (round close edits it); `MaintenanceScans.cs`, `AnalyticsFileSink`, `AnalyticsFileNames`
  and their docs are not touched (merge-conflict avoidance with 025/027 work on `improve-r3`).

## Verification

- `--no-incremental` Release build: 0 warnings, 0 errors.
- Full suite in-memory: 4 067 tests, 3 910 passed, 157 skipped, 0 failed; File (`GAMESERVER_TEST_STORE=File`): 4 067 / 3 910 / 157 / 0.
  Baseline T001 3 936 / 3 783 / 153 / 0: +127 tests passing, +4 skipped = the phase 8 Couchbase gate tests (skipped without Couchbase).
- After the `improve-r3` merge and review r1 (2026-12-06): `--no-incremental` Release build 0 warnings; in-memory 4 250 / 4 088 passed /
  162 skipped / 0 failed; File the same 4 250 / 4 088 / 162 / 0; `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100.
- After review r2 (2026-12-06, `d0cd676`): `--no-incremental` Release build 0 warnings; in-memory 4 260 / 4 097 passed / 162 skipped /
  1 failed, File the same 4 260 / 4 097 / 162 / 1: the one failure is `PersistentConfigCacheTests.Path_like_names_stay_data_…`, an
  environmental leftover (`%TEMP%\x.json` written at 01:52 by another worktree's run; the test asserts it is absent); it passes with a
  clean `TEMP` (30 / 30 + 1 skipped). `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100. Couchbase (`--parallel none`, EE
  7.6.13, shared node): `CouchbaseAggregateEvolutionTests` 3 / 3 passed; V-CB24 failed once in the scan-visibility wait before any read
  (flusher lag, as in r1), passed on the rerun alone (reader on the wall clock).
- Allocation (review r1 m4, opt-in `GAMESERVER_PERF=1` `NoSplitAllocationTests`, in-memory, counter increment, 500 commands after 50
  warm-up): 24 660 → ~22 384 B per no-split command (−9 %); planner `Changes` + `WithWriteBacks` 3 624 → 1 616 B (−55 %);
  `WithWriteBacks` on current documents without a split 0 B (asserted).
- `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 100 / 100 (99 + `SplitReadPathTests`); `SdkPublicApiTests` unchanged (no SDK change);
  ConsumerFixture builds, Fixture.Tests green.
- Golden: 024 command receipts and the T002 snapshot read keys unchanged (byte-identical, no `UPDATE_GOLDEN` after T002).
- Known flakes (`TelemetryTests` trace / version tests): passed in every run of this slice.
- Couchbase: VERIFY below.

## Decisions taken without the owner ([DEFAULT])

- Carried split state in the source envelope instead of "every command touching the source touches its targets".
- Name `SplitFrom` / `AggregateSplit` (not `SeedFrom`).
- `initialState` reads the source at `sourceSchemaVersion`; output at target version 1 unless given.
- No chained splits; `profile` never split.
- Source key batched into every read of a split target (single reads included); runner probes targets of a touched source.
- Write-back on by default with an off switch; never changes the outcome.
- Metric renamed (break) rather than re-described.
- Census and bulk upgrade as host modes (CLI); bulk upgrade completes splits with the profile as creation anchor.
- No section alias; old clients via the minimum client version.
- `Presence` default body throws `NotSupportedException`.
- No split in the sample game; GM view and `QueryContextDouble` unchanged.
- Bulk upgrade counts a document stored at a version ahead of the code as `unreadable` (rolling deploy: run the upgrade after every server
  runs the new code), and a write that would exceed the aggregate budget as `skipped`; either makes the pass "not complete" (exit 4).
- "Complete" = a pass that wrote nothing; valid only when it started after every server ran the new code and the store persisted its writes.
- Host-mode exit codes (review r1 m2): 0 complete, 1 invalid command line / settings, 3 a pass that wrote documents, 4 documents failed
  with nothing written, 5 store failure, 6 interrupted (additive `HostExitCodes`); the census returns 0, 5 or 6.
- Census rate default 1 000 documents/s (10 × the upgrade's 100: it only reads); the pause limit checked at startup is 30 s (half the 60 s
  documented after V-CB19, the rest for latency and conflict rounds).
- An uncarried split pair is confirmed in a read-only transaction (3 s bound, near the 2.5 s KV timeout; review r2 m1) rather than by a
  second plain read (a second plain read can tear the same way).
- The torn window (review r2 M1) is an internal constant, `AggregateReadSet.TornWindow` = 5 minutes (transaction expiration + 60 s
  lost-transaction cleanup + clock skew; holds for `Transactions:ExpirationSeconds` up to 60 s, which startup now enforces: 026/BC-6, review r3 m1), not an option: no operator needs to tune
  it, and a wrong value would show defaults; reads compare it with the source's `updatedAtUtc` on the reader's `IClock`.
- A failed or expired read-only re-read is a `TimeoutException` (the transaction exception inside) rather than the store's own read
  exception: the local stores and Couchbase throw different read exceptions, and `TransactionFailedException` /
  `TransactionConflictExpiredException` are command outcomes some callers map to `CONCURRENT_UPDATE` (review r2 m1). Both surface as
  `INTERNAL` with one `Unhandled exception.` line from the error middleware, as a failed plain read does.
- The bulk upgrade reads the profile (creation anchor) only when the aggregate has split targets; the census never reads it.

## VERIFY (T082; Couchbase EE 7.6.13 local node of the 0.8.0 gate)

Renumbered from the plan's V-CB10..V-CB15 (025 took V-CB10..V-CB12). V-CB14..V-CB17 are automated in phase 8:
`tests/GameServer.Platform.Couchbase.IntegrationTests/CouchbaseAggregateEvolutionTests.cs` (classes `CouchbaseAggregateEvolutionTests`
and `CouchbaseAggregateMaintenanceTests`, the latter on its own scope because the census counts a whole collection), split fixture
`SplitProbe`, run inside V-CB13.

| # | What | Command / procedure | Expected | Result |
| --- | --- | --- | --- | --- |
| V-CB13 | Couchbase integration suite with split-aware reads and commits | `& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none` (environment of `docs/guides/local-real-env-testing.md` §2) | 0 failed | **passed with one pre-existing failure** (2026-12-05/06, EE 7.6.13, 1 h 13 min): 192 tests, 186 passed, 4 skipped (TLS / perf opt-ins), 2 failed: (1) the V-CB16 test on a member-order assertion (`{"best":4,"current":4}` read back for `{"current":4,"best":4}`; fixed to compare JSON values, rerun alone **passed**); (2) `CouchbaseProvisioningTests.A_missing_collection_stops_the_host_…`: the serving sample host does not exit within 120 s after a collection is dropped — **fails identically on the base `5d39850`** (temporary worktree, rerun alone), so not caused by 026; goes to the round gate list |
| V-CB14 | Split read and carry on Couchbase | `A_split_target_reads_its_source_and_the_source_carries_then_prunes(false)`: raw v2 `stats`; snapshot → `badges` rev 0 split state `[a,b]`, `streak` 5/9; `split.stats` → `stats` v3 rev 7 with `splits.badges` + `splits.streak`; `split.badges` → `badges` rev 1 `[a,b,c]`; next `split.stats` → rev 8, only `splits.streak` | as listed; bodies read back from the bucket | **passed** (in V-CB13 and alone) |
| V-CB15 | Read mode | same test with `UseGetMulti=true` (own connection) next to the default sequential reads | same answers and documents | **passed** (same answers and bodies with `UseGetMulti=true`) |
| V-CB16 | Census and bulk upgrade on Couchbase (025 KV range scan) | `CouchbaseAggregateMaintenanceTests`: 6 players (2 × v2, 2 × v1, v3 carrying `streak`, v3 clean); `--aggregate-census stats` through `GameServerCommandLine.Parse` + `RunGameServerAsync`; `--upgrade-aggregates stats` passes until `complete` while a `split.badges` and 10 `split.stats` commands run on the same players; census of the three ids after | `census stats: 6 documents; schemaVersion 1=2, 2=2, 3=2; carrying streak=1`; final pass `complete` exit 0; `stats` 3=6 carrying none, `badges` 2, `streak` 5; live writes kept (`[a,b,live]`, xp 11) | **passed** (rerun alone after the assertion fix: exact census before, passes until `complete` exit 0 next to the live commands, exact census after) |
| V-CB17 | Write-back on Couchbase | `A_touched_old_document_is_written_back_at_the_code_version`: raw v1 `stats`, `split.stats_noop` | stored v3, rev + 1, state unchanged | **passed** |
| V-CB18 | No performance change for unsplit commands | `tools/local/start-hosts.ps1 -Count 2` + LoadTest `burst` as gate G9 / G28, analytics on SSD | p50/p95/p99 within the G9 numbers (6.1 / 9.3 / 11.2 ms) ± noise | **passed** (3 runs, `start-hosts.ps1 -Count 2`, analytics on `%TEMP%`): run 1 burst commands p50 / p95 / p99 **5.9 / 9.1 / 12.7 ms**, 9 000 OK, verify 20 / 20; run 2 collapsed (p95 14.5 s, client saturated, KV `Add` timeouts at 2.5 s with 12 retries in the host logs, a Couchbase-side stall right after the 1 h integration suite dropped its scopes, as in G28 run 1); run 3 **6.0 / 9.2 / 10.7 ms**, 9 001 OK, verify 20 / 20 — within G9 (6.1 / 9.3 / 11.2) and G28 (6.0 / 9.4 / 11.7) |
| V-CB19 | Range-scan lifetime under a slow upgrade pass | opt-in `GAMESERVER_PERF=1` `CouchbaseScanPauseTests`: 120 000 keys (~117 per vbucket), the 025 key scan paused after 1 000 keys for 90 s, then for 330 s (a page of the upgrade pauses the scan `PageSize / MaxDocumentsPerSecond` s) | a paused scan either continues or fails loudly (never ends early) | **measured**: 90 s → 120 000 / 120 000 keys, completed; 330 s → `UnambiguousTimeoutException` (`RangeScanContinue` timed out after the 75 s KV timeout) after 51 200 keys — loud, the upgrade prints `stopped, the store failed` (exit 1 then; exit 5 since review r1 m2); rule documented: `PageSize / MaxDocumentsPerSecond` ≤ 60 s (defaults 5 s), since review r1 m1 checked at startup at ≤ 30 s for both rates |
| V-CB24 | No read shows a split target's default during a torn commit (review r1 M1) | `CouchbaseSplitConsistentReadTests` (own scope): 60 players with `profile` and `stats` v2; 8 reader loops (`ReadAvailableAsync` / `ReadAllAvailableAsync`) while `--upgrade-aggregates stats` passes run until exit 0 | every read shows `badges` `[a,b]` and `streak` best 9; final pass exit 0; badges stored | **passed** (2026-12-06, EE 7.6.13, alone): 1 094 715 reads during 2 passes (exit 3 wrote 180 documents, exit 0 wrote nothing), 7 read-only transaction attempts = the torn window seen 7 times and resolved; with `CouchbaseAggregateEvolutionTests` 4 / 4 passed |

## Known limitations and follow-ups

- A page of the bulk upgrade holds the KV range scan open for up to `PageSize / MaxDocumentsPerSecond` seconds (defaults 500 / 100 = 5 s).
  Measured (V-CB19): a scan paused 90 s continues; paused 330 s it fails (`RangeScanContinue` timed out after the 75 s KV timeout) and
  the pass stops with exit 5 (rerun continues). Startup refuses `PageSize / rate` above 30 s for the upgrade and the census (review r1 m1).
- On Couchbase a stored state's member order can differ from the in-memory store's for the same write (seen on a materialized target:
  `{"best":4,"current":4}`); readers deserialize by name, golden files are in-memory only.
- Removing `SplitFrom` before the census is clean loses un-materialized split states (configuration error; the census is the gate).
- A source document plus its carried entries counts against the 64 KiB budget; run `--upgrade-aggregates <source>` early after a split.
- In a game with a split, a read of a player whose source is past the split without an entry and whose target is absent (the target's
  default) pays one read-only transaction per read during the 5 minutes after each write of the source (review r1 M1, r2 M1); later reads
  trust the default. Nothing materializes a default target (the bulk upgrade skips such sources, a command stores a target only when it
  changes it or its state came from the source); no cost without a split or when nothing is uncarried.
- The SIGTERM path of the host modes is not unit-tested (signalling the test process is unsafe); Ctrl+C / cancellation is.
- Section alias, chained splits, aggregate merge: not built.
