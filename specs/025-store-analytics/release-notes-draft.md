# Release notes draft — slice 025 store-analytics

Framework `0.8.0` + slice 025 (unreleased; target tag `v0.8.1`, the version is not bumped by this slice). Input of the round note
(cross-slice ids `025/BC-n`). Branch `improve-r3` from `v0.8.0` (`c4d5824`). **Status: implemented** (T070, 2026-12-05): the names
below are the shipped ones; commits, deviations and test totals are in "Implementation" and "Verification". Dead Gate facts below were
re-read (read-only) at `deadgate-server` `ba381cc` (HEAD of the game repository on 2026-12-05): every file and line of the checklist
exists as written, with the corrections marked "(corrected)". **Review r1 (CONDITIONAL, 2026-12-05): every finding fixed** (M1, m1–m6,
N1–N4; `tasks.md` "Review r1", T080–T091). **Review r2: m1, m2, n1 fixed** (`tasks.md` "Review r2", T092–T095).

**Fixed:** FG-060 (renew an expiry in one operation: `IKeyValueStore.TouchAsync`), FG-061 (list the documents of a collection with no
field or index: `IMaintenanceScanStore.ScanKeysAsync`, one unordered streamed pass — orchestrator decision 2026-12-05), FG-064 a (the
analytics envelope names the command's `operation` and, for another actor than the player, its `actorId`), FG-064 b (an event type may
omit empty fields), FG-064 d (`RetainLocalDays` cleans the files of every instance of the game). FG-064 e stays a documented decision
(fsync kept, SSD required). FG-064 c (at-least-once analytics outside the runner) is slice 028. **Breaking:** BC-1 to BC-5 (table below).

**Unchanged:** wire contracts, error codes, the SDK, receipts and their goldens (no new field; a `ledger` / `dev_command` payload is
smaller), the `ledger` and `dev_command` lines (same keys and values, plus `operation`; `schemaVersion` 1 — pinned by
`AnalyticsLineParityTests` against lines generated at `v0.8.0`), `login` lines, analytics file names and the lock, every option name and
default, collections and `--provision` (nothing new to provision), `GameServerFrameworkVersion`.

## Implementation

Commits on `improve-r3` (after the spec commits `60006b6`, `7494627`):

| Commit | Phase | Content |
| --- | --- | --- |
| `06002ed` | 0 | line-parity pin of `ledger` and `dev_command` (fixture generated at `60006b6`), goldens checked |
| `148a5ae` | 1 | `IKeyValueStore.TouchAsync` (in-memory, File, Couchbase), implementers, conformance, Couchbase touch tests |
| `10b775f` | 2 | `IMaintenanceScanStore`, `KeyScanQuery`, stores, DI, constructor rule, conformance, lease-job example, Couchbase scan tests |
| `8549683` | 3 | envelope `operation` / `actorId`, per-record collision, `ledger` / `dev_command` payloads without duplicates |
| `0911971` | 4 | `AnalyticsEventType.Omit`, `AnalyticsFields.Omit`, emitted-event pruning, kit test |
| `766a78c` | 5 | retention over every instance (`GamePrefix`, `IsGameDataFile`, per-file failures, logs) |
| `56f151c` | 2 (gate) | Couchbase scan tests wait by polling a plain scan; snapshot-lag wording in spec, research, XML doc |
| `0f9e711` | 6 | PCR platform §10, §16, §17, §18, §27; PCR economy; consumer guide §11 step 7, §18; analytics guide; environments guide; deploy page; module authoring |
| `d3c2b8b` | 7 | Couchbase scan conformance cases skip without Couchbase (found by the T071 full run) |
| `40a16ec` | review r1 | M1 deployment marker guards retention; m1 pass in the background; N3 dead lock files cleaned (`AnalyticsRetention`) |
| `2776a45` | review r1 | m2 `AnalyticsFields.Omit` safe on hand-built non-string values |
| `400a800` | review r1 | m5 bounded Couchbase scan polling; m6 expired-document case waits; N2 server-less scan error mapping test |
| `82be51d` | review r1 | N4 `Lazy<IMaintenanceScanStore>` constructor case |
| `f347895` | review r1 | m4 scan contract headline (on-disk snapshot) and the rule for "complete" jobs |
| `936d848` | review r1 | M1/m1/N3 docs; N1 `actorId` wording |
| `51c5ca5` | review r1 | M1: a failed lock rewrite / marker write releases the lock with its own startup line |

Every commit builds alone (Release, 0 warnings, checked in a throwaway worktree).

Deviations from the spec / tasks (each recorded in `tasks.md`):

- **Key scan contract** = the orchestrator decision 2026-12-05 (one unordered, streamed pass; no `AfterKey`, `Limit`, order), applied to
  spec, research and tasks before the code (`7494627`).
- **Couchbase freshness (implementation finding):** the KV range scan reads each vbucket's on-disk snapshot. "Exists for the whole
  pass" means "in the vbuckets' scan snapshot before the pass starts" on Couchbase; documents written or removed shortly before or
  during the pass may be
  missing / still listed (EE 7.6.13: 55 823 of a fresh 100 000-document burst seen). Recorded in the XML doc, spec FR-012/FR-016,
  research R2 item 6, PCR §27 and consumer guide §18.2 (even a `PersistToMajority` write may lag a moment: 184 → 200 of 200 over
  ~1.2 s); the Couchbase gate tests poll a plain scan until it shows their writes (a `ConsistentWith` scan with 2 500 or 100 000
  mutation tokens never answered: 15 min timeout, SDK 3.10); jobs skip a key whose
  read returns null. No product change: the store API takes no mutation state (a job has no tokens of other writers).
- The lease-job example of the consumer guide is `OrphanSweepJob` in `tests/GameServer.Platform.Web.Tests/KeyScanJobTests.cs` (the T025
  test file), not a separate `ConsumerGuideKeyScanExampleTests.cs`.
- The unprovisioned-collection and expired-document scan cases live in the store-specific test classes (the conformance base has no
  per-store way to make them), not in `StoreConformanceTests`.
- The parity pin (T002) uses one player Dev command for cases (a) and (c) and a GM adjustment for (b); it reads the in-memory sink lines
  (= file bytes) and has its own fixture helper.
- The T042 kit test is a case of `CommandContextDoubleTests`, not a new file. Retention failures are tested through an internal delete
  seam (same on Windows and Linux) instead of an OS file lock.

## Key-value touch (FG-060)

- `Task<bool> IKeyValueStore.TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken)`: new expiry from now, content unchanged;
  `false` when the document is missing or expired; `null` = never expires; `<= 0` → `ArgumentOutOfRangeException` before any store call.
- Changes the CAS; refused where writes are (`receipts`, `pa_*`); Couchbase touch is not durable (documented); File keeps the expiry
  across a restart.

## Key scan for maintenance jobs (FG-061)

- `IMaintenanceScanStore.ScanKeysAsync(KeyScanQuery(Collection, Prefix = ""), ct)` → `IAsyncEnumerable<string>`: one pass over the keys
  **as the store holds them when the pass starts — on Couchbase the vbuckets' on-disk snapshot, so recent writes / removals may be
  missing / still listed**; keys only, order unspecified, each document present for the whole pass (Couchbase: persisted before it)
  exactly once, expired documents skipped where the store knows it, cancellation stops the pass, no cursor.
- Rule for jobs: per-key work idempotent, the job restartable (a new pass after a crash, lost lease or cancellation); a job that must be
  **complete** finishes only after a pass that found no work, or after a pass that started at least a documented delay after the last
  relevant write (review r1 m4).
- In-memory / File: lock snapshot of the live keys. Couchbase: KV range / prefix scan, ids only, streamed; Server 7.6+ (older →
  `NotSupportedException` with `Fix:`), `Data Reader`; unknown collection → `CollectionNotProvisionedException`.
- Registered as the same store instance on every flavor; forbidden in query handlers, scope resolvers and grant resolvers.

## Analytics envelope, omission, retention (FG-064 a, b, d)

- Outbox lines: `receiptId`, `operation`, then `actorId` when actor ≠ player. A type field with either name is dropped only on a record
  whose envelope writes it (one Error per type); best-effort events keep such fields.
- `AnalyticsEventType.Omit = AnalyticsFieldOmission.Empty`: recursive pruning of `null`, `""`, `false`, empty arrays and objects; numbers
  kept; array items keep their positions. Default `Null` = `v0.8.0` behaviour.
- `RetainLocalDays`: every instance of the game in the directory; per-file failures skipped with one Warning per pass; one Information
  line per pass that deleted files; foreign files kept. The pass runs in the background (never under the write lock; one at a time;
  `StoppedAsync` waits for it; the host's stop ends it at the next file, and a stop timeout during one slow deletion logs a Warning
  instead of failing the stop — review r2 m1). Unheld lock files of other instances last started before the horizon are deleted (review r1 N3).
- **Deployment marker (review r1 M1):** every sink writes `.{gameId}.{environmentId}.deployment` at start (sanitized name, raw ids as
  content; never overwrites one, except an empty one left by an earlier build). Written atomically through
  `.{gameId}.{environmentId}.deployment.{instanceId}.tmp` (a moment at start; a leftover is deleted by a pass once older than the horizon
  — review r2 m2). A pass skips entirely, with one Error (`Fix: one analytics directory per deployment …`), while the
  directory holds another deployment's marker: file names cannot tell game `x` (instance `y-pod1`) from game `x-y` (instance `pod1`),
  nor beta from uat — pinned by `Two_games_sharing_a_directory_delete_nothing_of_each_other`. A marker that cannot be written fails
  startup.

## Breaking changes

| # | Change | Who sees it | Migration |
| --- | --- | --- | --- |
| 025/BC-1 | `IKeyValueStore` gains abstract `TouchAsync` | every custom implementation / decorator: CS0535 (zh-pvp `tests/ZhPvp.Tests/Support/CountingKeyValueStore.cs:22`) | implement it (forward to the inner store; count it) |
| 025/BC-2 | `AnalyticsEnvelope` gains two positional parameters | code that deconstructs it or is not recompiled (custom sinks / tests) | recompile; a 6-argument construction still compiles |
| 025/BC-3 | Outbox analytics lines gain `operation` (always) and `actorId` (actor ≠ player); a game outbox event field with either name is dropped (envelope wins, one Error per type) | data-team ingestion (new columns on every event of a command, e.g. `payment`); a game event with such a field | accept the columns; rename the game field (zh-pvp: drop `op`) |
| 025/BC-4 | `EconomyAnalytics.Fields` and `DevCommandAnalytics.Fields` lose player / actor (and operation) parameters; `LedgerFields.ActorId`, `DevCommandFields.Operation` / `ActorId` removed; their receipt payloads no longer hold those keys | callers of these helpers (none in zh-pvp at `ba381cc`); tests that read `actorId` / `operation` from an outbox payload | call the new signatures; read the record line |
| 025/BC-5 | `RetainLocalDays` deletes old files of **every** instance of the game in the directory (and unheld lock files of dead instances); with another deployment's marker in the directory it deletes nothing (one Error per pass) | operators sharing one directory between deployments of one game id, or between games `x` and `x-y` | one analytics directory per deployment |

## Deploy: no mixed fleet (review r1 m3)

Stop **every** `v0.8.0` pod before starting `v0.8.1`; never run both versions against one database. A `v0.8.1` receipt no longer holds
`operation` / `actorId` in its outbox payload (025/BC-4): delivered by a `v0.8.0` pod, its analytics line loses both keys (a `v0.8.0`
envelope does not write them). zh-pvp bumps from `v0.7.0` directly and follows the same rule: stop all `v0.7.0` pods, then start
`v0.8.1` (it resets its databases at the bump anyway).

## Dead Gate (zh-pvp) upgrade items — part of the combined `v0.7.0` → `v0.8.1` checklist

Read against `deadgate-server` `ba381cc` (no edit there).

1. **Touch (025/BC-1, FG-060).** `tests/ZhPvp.Tests/Support/CountingKeyValueStore.cs:8-14` add `KvOperation.Touch`, `:22` implement
   `TouchAsync` (count, run `Before`, forward; record the expiry in `WriteExpiries` like a write). In
   `src/ZhPvp.Game.Adapters/Ghosts/GhostStore.cs:157-179` (`RenewDirectoryAsync`, method at `:162`) replace the Get + CAS Replace with
   `return await store.TouchAsync(DirectoryKey(pool), expiry, cancellationToken);`, delete the FG-060 marker (`:172`) and the doc lines
   about the lost CAS (`:158-160`). `GhostOutboxConsumer.cs:147-155` keeps its fallback (`false` → `SetDirectoryCountAsync`);
   `GhostDirectoryKeepAlive` may stay (game choice). Tests (corrected): `tests/ZhPvp.Tests/Game/GhostConsumerTests.cs:167` and `:291`
   expect one `Touch` on `gdir` instead of `Get` + `Replace`; `:358`, `:364`, `:376` exercise `RenewDirectoryAsync` and the keep-alive.
   `docs/pcr/game.md:139-142`, `:557`, `:577`: "gia hạn = Touch".
2. **Key scan (FG-061).** No workaround to remove. Optional (owner decided no job, DG-395 Q1): a lease job over the ghost index /
   record keys with `IMaintenanceScanStore` could clean orphans (`docs/KNOWN_LIMITATIONS.md:64-65`); `RecordTtlDays ≥ 1` stays.
   Couchbase environments need Server 7.6+.
3. **Envelope operation / actor (025/BC-3, FG-064 a).** `src/ZhPvp.Game/GameAudit.cs`: delete `OperationField` (`:24-25`) and the `op`
   member of `Fields` (`:89`); `Record` (`:50-55`) passes the detail as is; the marker `:16` goes. The best-effort take-over events
   (`src/ZhPvp.Game.Adapters/Account/LinkTakeOverWriter.cs:229-231`, `TryEmit`) get no envelope operation: pass `operation` as a field
   there (kept on emitted events) until slice 028 turns the take-over into a command. Tests: `tests/ZhPvp.Tests/Game/GameAuditTests.cs:36-39`
   (reserved names: `operation`, `actorId`, no `op`), `:62-63`, `:98`, `:143`, `:157`; `tests/ZhPvp.Tests/Support/AuditEvents.cs:59-60`,
   `:79` read `operation` from the line.
4. **Omit empty (FG-064 b).** `GameAudit.cs:27-39`: each type `new(...) { Omit = AnalyticsFieldOmission.Empty }`; delete `Prune`
   (`:101-137`) and the prune loop of `Fields` (`:90-96`). Keep serializing the detail with `DetailOptions` (`:44-47`, enums as camelCase
   names) and pass the `JsonObject` (the framework serializes a POCO with web defaults: enums as numbers). Difference: empty items
   **inside arrays** are kept now (`GameAuditTests.cs:62` case: check the expected JSON).
5. **Retention (025/BC-5, FG-064 d).** `docs/DEVOPS_CONTAINER.md:285` (O2): a Deployment with a changing `HOSTNAME` is cleaned by
   `RetainLocalDays`; a fixed `OBSERVABILITY__INSTANCEID` / StatefulSet is still needed for distinct concurrent writers (`:148`, `:248`),
   not for cleanup; one directory per deployment (another deployment's `.{gameId}.{environmentId}.deployment` marker in the directory
   stops retention with an Error). `docs/pcr/game.md:1111`, `:1442` if they describe the old rule. Deploy: stop every `v0.7.0` pod
   before starting `v0.8.1` (no mixed fleet, section above).
6. **Ledger payload (025/BC-4).** (corrected) `tests/ZhPvp.Tests/Support/LedgerEvents.cs` is not in `ba381cc` (only in a working copy):
   if it lands reading ledger fields from the outbox payload, a GM-run case reads `actorId` from the line. `git grep '"actorId"' ba381cc
   -- tests` finds nothing.
7. **Friction log** (`docs/framework-feedback/FRICTION_LOG.md:989`, `:1003`, `:1059`). FG-060, FG-061, FG-064 a/b/d → `fixed-in-v0.8.1`,
   then `workaround-removed` after steps 1, 3, 4, 5; FG-064 c stays open for slice 028; FG-064 e stays "decided: keep fsync, SSD".

## Decisions taken without the owner ([DEFAULT])

- Touch refused where writes are; `null` expiry = permanent; no durability option on Couchbase (documented).
- Scan: separate interface, keys only, empty prefix = whole collection, any provisioned collection (`pa_*`, `receipts` read only), no
  startup check of the Couchbase server version.
- `operation` / `actorId` count as envelope names only on records whose envelope writes them.
- `Omit` is not stored in the outbox payload; framework types keep `Null`.
- Retention stays in the sink (no job), option name kept. Review r1: the deployment marker guard (M1), the background pass (m1) and the
  cleanup of unheld dead locks (N3) are fixes chosen in this session within the reviewer's proposals.

## Verification

- Release build `--no-incremental` at `d3c2b8b`: 0 warnings / 0 errors (T071). Full suite **3 936 tests: in-memory 3 783 passed /
  153 skipped / 0 failed; File 3 783 / 153 / 0**; no flaky rerun needed. Baseline `60006b6`: 3 860 tests (3 727 / 133 / 0); 025 adds
  76 tests: 56 run everywhere, 20 are Couchbase cases (touch, scan, perf opt-in) that skip without `COUCHBASE_CONNSTR`.
  `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99.
- The first full run found the Couchbase scan conformance cases failing (NullReferenceException) instead of skipping without
  Couchbase; fixed in `d3c2b8b` (the overrides call `RequireCouchbase` first).
- After review r1 (`51c5ca5`): build `--no-incremental` 0 warnings; **3 944 tests: in-memory 3 791 / 153 / 0; File 3 791 / 153 / 0**.
  Couchbase (EE 7.6.13, `--parallel none`; Touch, Conformance, KeyScan, ScanErrorMapping classes): 53 passed + 1 perf opt-in skipped.

### VERIFY (T072; Couchbase EE 7.6.13 local node, `--parallel none`)

Run 2026-12-05 on the local EE 7.6.13 node (`COUCHBASE_PW` from User scope), `GAMESERVER_PERF=1`, classes `CouchbaseTouchTests`,
`CouchbaseStoreConformanceTests`, `CouchbaseKeyScanTests`: **53 / 53 passed**.

| # | What | Command / procedure | Result |
| --- | --- | --- | --- |
| V-CB10 | Touch on Couchbase | `dotnet test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none --filter-class "*CouchbaseTouchTests" --filter-class "*CouchbaseStoreConformanceTests"` | **passed**: expiry read back = touched one (90 days via the absolute path), `null` clears it, missing key → `false`, CAS changes; touch conformance cases green |
| V-CB11 | Key scan rate | same project, `GAMESERVER_PERF=1`, `--filter-class "*CouchbaseKeyScanTests"` (`keyscan-perf.txt`) | **passed**: 100 000 keys under one prefix, 3 passes 823–840 ms = **~120 000 keys/s**, first key after 1–2 ms; insert + wait until visible 127 s |
| V-CB12 | Expired document not yielded; scan conformance; data-only identity | same classes | **passed** (expiry 2 s, read missing, then not yielded; 7 conformance scan cases; the runtime data-only user scans) |

Earlier runs on the same node failed on the test setup only (recorded in `tasks.md` T026): `PersistToMajority` writes still lagged
the scan (5 failures), and a `ConsistentWith` wait hung for 15 min.

## Known limitations and follow-ups

- Couchbase scan freshness: a pass reflects the persisted snapshot only; jobs needing writes of the last seconds wait for the next
  pass. The SDK's `ConsistentWith` is no ready follow-up: with 100 000 mutation tokens its `RangeScanCreate` never answered
  (SDK 3.10, EE 7.6.13); investigate before offering it.
- No scan cursor: an interrupted pass over a large collection starts again from scratch (by decision).
- Couchbase touch is not durable (SDK limit).
- `AnalyticsFileNames.IsOwnDataFile` is no longer used by the sink (public, kept for compatibility).
- The deployment marker protects only deployments on `v0.8.1`+ (an older one writes no marker); a marker left by a removed deployment
  stops retention (one Error per day) until an operator deletes it. A pod restarting with a dead instance's id in the very instant its
  lock file is being deleted fails its start once and is restarted by its orchestrator (on Linux, a lock file unlinked between the
  pod's open and its lock is taken again — review r2 n1).
- A UTC day change while the previous pass still runs starts no second pass (one Information line); the next day's pass covers it.
