# Research: 026 aggregate-evolution

Read on `improve-r3` @ `f6f35e3` (2026-12-05; tag `v0.8.0` = `c4d5824` plus the round-3 memory note). Paths are relative to the
framework root; `agg/` = `src/GameServer.Platform/Aggregates/`, `cmd/` = `src/GameServer.Platform/Commands/`, `web/` =
`src/GameServer.Platform.Web/`. Game repository `D:\mpsworkspace\deadgate-server` read at `ba381cc` (read-only): friction log
`docs/framework-feedback/FRICTION_LOG.md` FG-030 (l. 611), FG-062 (l. 1017), FG-063 (l. 1031). The friction log cites framework
lines of `v0.6.0` / `v0.7.0`; every reference below is the current code, with the log's stale number in brackets where it differs.
Slice 025 (store-analytics, FG-060 / FG-061 / FG-064 a,b,d) is specified in parallel and implemented **before** 026; its key scan
(`IMaintenanceScanStore.ScanKeysAsync(collection, prefix, after, limit)`, FG-061) is a dependency of R6 and is not re-specified here.

## R1 — How an aggregate is read today (FG-062, FG-063, FG-030)

**Facts (current code).**

| # | Place | File:line | What it does |
| --- | --- | --- | --- |
| 1 | Upgrader contract | `src/GameServer.Core/Aggregates/PlayerAggregateDescriptor.cs:7-12` (`IAggregateUpgrader`), `:15-20` (`DelegateAggregateUpgrader`) | `JsonObject Upgrade(JsonObject state)` — sees **only its own** state |
| 2 | Descriptor | same file `:38-96` (abstract), `:99-118` (typed); init properties `StateFormat` `:76`, `CompactSample` `:83`; `CreateDefault()` `:90` | no member links two aggregates |
| 3 | Loaded aggregate | `agg/AggregateDocumentSerializer.cs:13-55` (`Exists` `:42`, `Rev` `:44`, `StoredSchemaVersion` `:46`, `Upgraded` `:49`, `StateJson` `:54`) | public sealed, internal constructor |
| 4 | Load / TryLoad | same file `:90-91` (`Load` throws the typed failure), `:97-117` (`TryLoad` reports once) | one document in, one aggregate out |
| 5 | Absent document | `:122-127` | `descriptor.CreateDefault()`, rev 0, `StoredSchemaVersion` = code version, `Upgraded` false — **no upgrader and no other document consulted** (FG-062 (1)) |
| 6 | Envelope read | `:136-137` | only `schemaVersion` and `rev` are read; any other envelope field is ignored (slice 019 FR-021) |
| 7 | Version ahead | `:144-147` | `AggregateReadFailureReason.VersionAhead` → `AGGREGATE_VERSION_AHEAD` (503) |
| 8 | Upgrade chain | `:156-174` | deep clone, one upgrader per step, a throw → `UpgradeFailed` (type only kept) |
| 9 | Upgrade metric | `:176-179` → `PlatformMetrics.AggregateUpgraded` (`src/GameServer.Platform/Diagnostics/PlatformMetrics.cs:115-116`), counter created `:55` `aggregate_upgrades_total` "Aggregates lazily upgraded on read" [log: `:46`] | **one per read**, from every reader (row 12–19): snapshot, login, command, replay, GM, query |
| 10 | Canonical state | `:181-195` | re-serialized in the descriptor's `StateFormat`: change detection compares the **upgraded** canonical form |
| 11 | Envelope write | `BuildDocument` `:218-231` | exactly `schemaVersion` (code version), `rev`, `updatedAtUtc`, `state` (019 FR-020; pinned by `tests/GameServer.Platform.Tests/Aggregates/AggregateEnvelopeTests.cs:25`, `:69`) |

Every reader of a player aggregate (grep `serializer.Load|TryLoad` and `PlayerSnapshotReader` in `src/`):

| # | Reader | File:line | Inside a transaction? | Notes |
| --- | --- | --- | --- | --- |
| 12 | Command attempt | `cmd/CommandRunner.cs:228-229` (keys = Touches ∪ Reads + receipt), `:330` (one `GetManyAsync`), `:342-346` (load) [log: `:272`, `:296`] | yes | the only multi-aggregate transactional read |
| 13 | Replay refresh | `cmd/CommandRunner.cs:509-529` (`TryLoad` `:524`) | no | reads the receipt's written client-visible aggregates |
| 14 | Snapshot / login / GM | `agg/PlayerSnapshotReader.cs:19-24` (`ReadAsync`), `:27-32` (`ReadAllAsync`), `:39-44` (`ReadOneAsync`, single `GetAsync`), `:51-61` (`ReadClientVisibleAsync`), `:72-76` / `:79-83` (`Read*AvailableAsync`), `:85-103` (`Load`), `:116-117` (one `GetManyAsync`) | no | callers: `web/Endpoints/CoreEndpoints.cs:43` (snapshot), `src/GameServer.Modules.Identity.Adapters/LoginCompletion.cs:124` (login sections), `src/GameServer.Modules.Gm.Adapters/GmPlayerEndpoints.cs:213` (GM view), `ProfileCache.cs:15`, `src/GameServer.Platform/Queries/IPlayerStatusSource.cs:25` |
| 15 | Query runner (slice 020) | `src/GameServer.Platform/Queries/QueryRunner.cs:113-121` (context, Reads map `:118`), `:189-192` (`ReadOneAsync` / `ReadClientVisibleAsync`) | no | every query read goes through row 14 |
| 16 | Account writer (login write) | `cmd/AccountWriter.cs:224-241` (`Load` `:233`) | yes | profile only |
| 17 | Account creation | `cmd/AccountWriterCreation.cs:54` (initializer Touches), `:64` (profile, `document: null`) | yes | initializer aggregates may be split targets |
| 18 | Single-aggregate writer | `agg/PlayerAggregateWriter.cs:89-132` (`Load` `:101`, `BuildDocument` `:109`, creation anchor `:115-120`, `RewriteAnchorAsync` `:135-145`) | yes | session epoch etc. |
| 19 | Purge | `src/GameServer.Platform/Privacy/AccountPurgeWriter.cs:79` | yes | profile only; `pa_*` are removed by key (`:136-137`), profile last (`:276-281`) |
| 20 | Kit doubles | `src/GameServer.TestKit/CommandContextDouble.cs:271-292` (`Seed<TState>` = typed state, rev 1), `QueryContextDouble.cs:242` | — | no way to seed a **stored document at an older version** |

Sections: `web/Aggregates/SectionWriter.cs:20-45` (`WriteSections`, from `LoadedAggregate`), `:52-84` (`WriteUpdates`, from
`AggregateChange`), `:86-107` (`TryMap`); one mapper per aggregate id (`web/Aggregates/AggregateWireMapperRegistry.cs:129-134`
first wins, `ToPayload` `:148-151`, `AddAggregateWireMapper<TState,TWire>` `:164-176`). Callers:
`web/Endpoints/CoreEndpoints.cs:53`, `src/GameServer.Modules.Identity.Adapters/IdentityModule.cs:328` (login),
`web/Commands/CommandEndpointFactory.cs:253` (command response). The mapper receives `LoadedAggregate.State` only — whatever state the
reader built is what the client gets. The Unity SDK stores a section when `section.Rev >= current.Rev`
(`sdk/unity/com.gameserver.client/Runtime/Core/SectionStore.cs:216`, `:323`) and an update when `NewRev >= current.Rev` (`:234`):
a section at rev 0 with a non-default payload is accepted and replaced by any later rev.

**Conclusion.** FG-062 and FG-063 have **one root**: the reader of an aggregate cannot build its state from another aggregate's
document. If the read path itself builds a split target's state from its source (rows 12–19 all funnel through
`AggregateDocumentSerializer` + `PlayerSnapshotReader` + the runner), every section, query, replay and command sees the same state,
and FG-063 needs **no section change**: the new section has its data from the first login, at rev 0 (SDK row above accepts it).

## R2 — How the game worked around the split (FG-062 / FG-063 at `ba381cc`)

| What | Game file:line | Becomes |
| --- | --- | --- |
| Source upgrader moves the old blocks into two hidden members of the source state | `src/ZhPvp.Game/State/ProgressUpgrades.cs:82` (`V3ToV4`, file 310 lines), carry members `src/ZhPvp.Game/State/ProgressState.cs:39-48` (`GuideCarry`, `MatchingCarry`) | `V3ToV4` only drops the blocks; the targets declare `SplitFrom` |
| Every read/write of `guide` / `matching` goes through a carry-aware store; writing a target clears its carry in the same transaction | `src/ZhPvp.Game/State/ProgressStore.cs:1-77` (marker `:12`); call sites in 10 `src/` files (`EndBattleHandler`, `StartBattleHandler`, `CheatOnboardingSetHandler`, `CheatTutorialFinishHandler`, `CheatTutorialResetHandler`, `GuideCommand`, `FindGhostHandler`, `MatchingState`, `PlayerProgress`, `Ghosts/GhostFinder`) | gone: handlers `Get`/`Set` the targets directly |
| Commands touching a target must touch the source (to clear the carry) — `match.find` 1 → 3 touches, `battle.end` 3 → 4 | touch table `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Split.cs:29-49`, scans `:51-128` | the framework needs the source **read**, never a source **write** for a target (R3) |
| The source's section emits the carries in the old wire fields; the client reads "section `guide` rev > 0 ⇒ section, else the block in `progress`" | `src/ZhPvp.Game.Adapters/GameWireMapping.cs:13-35` (marker `:17`), hidden path `src/ZhPvp.Game.Adapters/GameModule.cs:50`, proto `src/ZhPvp.Game.Adapters/Protos/zhpvp_game.proto:15` (`init_version`), `:21` (`matching` recent_* fallback), `:22` (`guide`) | the target section has the data at rev 0; no client fallback |

The game resets its databases at the bump and takes option (a) (aggregates back to `schemaVersion` 1, upgraders deleted; round
memory 2026-12-05): all of the above becomes dead code. The owner still wants the framework API for the **next** split after launch.

## R3 — Split contract: options and the "never duplicated, never lost" rule (FG-062)

**The hazard.** After a split, the moved part of a player's data lives either in the source's pre-split document (stored version ≤ the
last version that holds it) or in the target's own document. Data is **duplicated** when both are read as truth, and **lost** when the
source is rewritten at the post-split version (its upgrader dropped the part) while the target still has no document. The second is the
real danger: any command that writes the source (most commands for a `progress`-like aggregate) would destroy the moved part of a player
who has not yet written the target.

**Options.**

| Option | How the moved part survives a source write | Constraint on the game | Constitution principle I (writes ⊆ declared Touches ≤ 4) | Verdict |
| --- | --- | --- | --- | --- |
| A — `ICommandContext.Exists` / `Rev` only (log alternative) | the game keeps carries (today's workaround) | the game's own carry store and touch rules | holds | not enough alone: it is what the game already does by hand; kept as a small additive API (R5) |
| B — "touch both": every command whose Touches contain the source must also touch every target; the runner materializes absent targets when it writes the source | the target is inserted in the same transaction | **the touch budget pressure the game reported** (`battle.end` would hit 4+) | holds | rejected: recreates the FG-062 cost |
| C — implicit framework write: the runner inserts absent targets when it writes the source, even outside Touches | same | none | **broken** (writes outside Touches, transaction size unbounded by the descriptor) | rejected |
| **D — carried split state in the source envelope** | when the source is written while a target is absent and not written by the same transaction, the target's split state is stored in an optional envelope field `splits` of the **source** document; the target reads from it until its own document exists | none (a target command only needs the source **read**, done by the framework) | holds: the carry is part of the source document, which is in Touches | **chosen [DEFAULT]** |

**Decision (D), the contract (spec FR-001..FR-030).**

1. **Declaration on the target.** `PlayerAggregateDescriptor.SplitFrom = new AggregateSplit(sourceAggregateId, sourceSchemaVersion,
   initialState, initialSchemaVersion = 1)`. `sourceSchemaVersion` is the **last source version that still holds the moved part**; the
   source must be registered with `SchemaVersion > sourceSchemaVersion` (its upgrader from `sourceSchemaVersion` drops the part).
   `initialState(JsonObject sourceStateAtThatVersion)` returns the target's state JSON at `initialSchemaVersion` (null = the target's
   default). Name `SplitFrom` instead of the log's `SeedFrom` **[DEFAULT]**: the kit already has `Seed<TState>` (stored state) and the
   context `NewSeed` (randomness).
2. **Split state of a target with no document** (one rule, every reader): source document absent → default; source stored version
   ≤ `sourceSchemaVersion` → upgrade the source state with the **source's** upgraders up to `sourceSchemaVersion`, run `initialState`,
   then the **target's** upgraders from `initialSchemaVersion`; source stored version > `sourceSchemaVersion` → the carried entry
   `splits.<target>` of the source envelope (`{schemaVersion, state}`, upgraded by the target's upgraders) or, without one, the default.
   A target **with** a document never looks at the source (document existence decides: no duplication can be read).
3. **Write rule** (any writer of the source; spec FR-020..FR-024): when the source is written and its stored document is pre-split or
   carries entries, for each split target: target document exists (known to the writer) → no entry (carry pruned); target absent and
   written in the same transaction → no entry; otherwise → the entry is (re)written with the target's split state. A writer that does
   not know whether the target exists keeps every entry (conservative: duplication in storage is never read, loss is impossible).
4. **The runner knows.** When a split source is in a command's Touches, the runner adds the keys of its split targets that are not in the
   load set to the same `GetManyAsync` (existence probe, not readable by the handler); when a split target is in the load set, it adds the
   source key (hidden read). No probe or hidden read for a command that names no split aggregate: unsplit games are byte-for-byte unchanged.
5. **Removal of `SplitFrom`.** Allowed once the census (R6) reports, for the source, no document at version ≤ `sourceSchemaVersion` and
   no carried entry for the target — the bulk upgrade (R6) gets there on demand. Removing it earlier loses the un-materialized split
   states (documented, release-notes "Known limitations").
6. **Startup rules**: source registered and ≠ target; `1 ≤ sourceSchemaVersion < source.SchemaVersion`; `1 ≤ initialSchemaVersion ≤
   target.SchemaVersion`; no chains — a split target is not a split source and a split source is not a split target **[DEFAULT]**
   (keeps the read at one hop); `initialState` non-null. One line each, `[module {owner}] aggregate '{target}' split from '{source}' …
   Fix: … (FG-062)`.

**Risks.** (a) A source document that carries entries grows: source + carries over `HardBytes` (64 KiB) makes the write
`AGGREGATE_TOO_LARGE` — the runner avoids most carries (materializes when the target is touched, prunes when it exists); the
bulk upgrade clears the rest; budget warning documented. (b) Rolling deploy: an old-code instance still writing the source's
pre-split part while a new instance already wrote the target diverges — the existing §6 rule ("deploy code that reads the new version to
every instance before any instance writes it") covers the source's new version; documented explicitly for splits. (c) Snapshot reads
are per-aggregate consistent only (API-10, FG-031): a snapshot can read "target absent" then a source whose carry was just pruned → the
target shows its default at rev 0 for that one response; the SDK replaces it with any later rev (`SectionStore.cs:216`), no stored data is
affected. Documented in PCR platform §4 with the FG-031 note.

## R4 — Where the split rule plugs in (implementation map)

| Place | Change | Why there |
| --- | --- | --- |
| `AggregateSplits` (new, `agg/`), built by `ModuleRegistry` after validation | target → (source descriptor, versions, function); source → targets | one resolved plan; the serializer stays registry-free |
| `AggregateDocumentSerializer` (`agg/…:90-199`) | new `Load` / `TryLoad` overloads taking the source document; `LoadedAggregate.FromSplit`; carried entries parsed from the envelope (`:136-137` reads two fields today); new failure reason `SplitFailed` (`split_failed`, `AGGREGATE_UNREADABLE`) for a throwing `initialState` or an unreadable source; a source `version_ahead` makes the target `version_ahead` too (503, retryable) | the one place that builds state |
| Guard | the existing overloads **throw** `InvalidOperationException` when asked to load an absent split target without its source | a read path that forgets the source fails loudly in any test with a split, never silently shows the default |
| `AggregateReadSet` (new, `agg/`) | keys of a set of descriptors + hidden source keys + probe keys; load of the set | shared by the runner (row 12), `PlayerSnapshotReader` (row 14), account creation (row 17), `PlayerAggregateWriter` (row 18), the kit and the bulk tool |
| `BuildDocument` (`:218-231`) | takes the carried entries to write (computed by the writer from R3.3) | single writer of the envelope |
| `CommandRunner` (`:228-229`, `:342-346`, `:366-383`, `:402-412`) | hidden reads and probes in the same `GetManyAsync`; carry / prune / materialize decisions; write-back (R7) | the only transactional multi-aggregate writer |
| `ReplayAsync` (`:509-529`) | through `AggregateReadSet` (a written aggregate exists, so only consistency) | one rule |
| `SectionWriter`, wire mappers, catalog, SDK | **none** | they consume `LoadedAggregate.State` (R1) |

Insert of a never-written target (rev 0 → 1) already goes through `tx.InsertAsync` (`cmd/CommandRunner.cs:404-407`); a concurrent
insert of the same target by another instance surfaces as `DocumentExistsException` and re-runs the round (`:117-126`). The source read is
transactional because it is in the same `GetManyAsync`; it is only needed for the target's initial state, which is deterministic for a
given source document (R3.2), so a concurrent source write cannot make two different split states commit.

## R5 — `ICommandContext.Exists` / `Rev` (FG-062 alternative)

`ICommandContext` (`src/GameServer.Core/Commands/ICommandHandler.cs:74-135`) has `Get` / `Set` / claims / outbox / ids and, since 024, the
default member `Scope => null` (`:91`). The runner's context knows `LoadedAggregate.Exists` / `Rev` (`cmd/CommandContext.cs:28`, `:228-243`).
Implementations: `cmd/CommandContext.cs`, `cmd/InitializerContext.cs`, `src/GameServer.Modules.Iap/IapSelfGrant.cs` (wrapper),
`src/GameServer.TestKit/CommandContextDouble.cs`.

**Decision.** Additive default member `AggregatePresence Presence(string aggregateId)` (Core record struct `AggregatePresence(bool
Exists, long Rev, bool FromSplit)`), DAT-11 for an undeclared id, default body throws `NotSupportedException` (024 `TryClaimAsync`
attributes precedent) **[DEFAULT]**; the four implementations override / forward it. With R3 the game does not need it for a split, but it
answers "never stored" vs "stored and empty" for first-time logic and costs nothing.

## R6 — Counting documents per schema version and bulk upgrade (FG-030)

**Facts.** No framework path enumerates `pa_*` documents: `IMaintenanceQueryStore` (`src/GameServer.Platform/Persistence/
MaintenanceQueries.cs:133`) has due / reference queries only (FG-061); slice 025 adds `IMaintenanceScanStore.ScanKeysAsync(collection,
prefix, after, limit)` (paged keys; Couchbase KV range scan, local stores list keys). Host modes exist and are parsed in one place:
`web/Hosting/GameServerCommandLine.cs:4-20` (`HostMode`: Serve, Provision, ExportWireContract, CheckConfig), switches `:30-35`, `Parse`
`:77-160` (misspelled / repeated / combined switches refused). Lease jobs (`src/GameServer.Core/Jobs/ILeaseJob.cs`,
`src/GameServer.Platform/Jobs/LeaseJobRunner.cs`; PCR platform §16) run periodically on one instance and keep progress in their own store.
The 001 requirement already asked for "bộ đếm số document được nâng" (`specs/001-platform-core/spec.md:330`): the shipped counter counts
reads (R1 row 9).

**Options.**

| Option | Census | Bulk upgrade | Cost |
| --- | --- | --- | --- |
| Lease job | periodic metric gauge | job with persisted cursor | a cursor document (new collection or a squatter key in `leases`), job settings, always-on code path |
| GM endpoint | on demand | long request — wrong shape | GM contract (017) + OpenAPI snapshot change |
| **Host mode (CLI)** | `--aggregate-census [<id>[,<id>…]]`: read-only, prints counts, exit 0 | `--upgrade-aggregates <id>[,<id>…]`: runs to completion, idempotent (re-run = resume), rate-limited | one parse branch + one runner each; same deployment shape as `--provision` (03-deploy) |

**Decision.** Host modes **[DEFAULT]**. Both validate the registry, open the store (credentials like `--provision`), map no endpoint,
start no hosted service or job, and use 025's `ScanKeysAsync` page by page (`GameServer:Aggregates:Maintenance:PageSize`, default 500)
plus one `GetManyAsync` per page. Census line per aggregate: total, count per stored `schemaVersion`, documents carrying a split entry per
target, unreadable count. Upgrade: per document whose stored version is older than the code, or that carries split entries, or that is a
split source with absent targets, one transaction through `AggregateReadSet` that writes the source at the code version without carries
and inserts every absent target with its split state (completes a split: the condition of R3.5). Guard against an account purge (purge
marks the profile, removes `pa_*` by key, removes the profile last — `AccountPurgeWriter.cs:32-94`, `:136-137`, `:276-281`): a
materializing transaction uses the profile document as creation anchor (rewritten unchanged, the `PlayerAggregateWriter` R9 pattern,
`agg/PlayerAggregateWriter.cs:135-145`) and skips a player with an `account_deletions` record. CAS conflict with live traffic → re-read,
up to 3 rounds, then counted as `conflict` and left for the next run. Rate: `GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond`
(default 100). Exit 0 when every scanned document is current; exit 1 when some stayed (unreadable, conflict, skipped) — the line says how
many. **Risk:** 025 may name the scan differently — T001 re-reads the merged 025 API and adjusts the names here (no design impact).

## R7 — Write-back when a command already holds the aggregate (FG-030)

**Facts.** The runner writes an aggregate of Touches only when the handler called `Set` **and** the canonical bytes differ
(`cmd/CommandRunner.cs:366-383`, `CommitRules.ChangesState` `cmd/CommitRules.cs:83`) [log: `:296`]; the canonical "before" is the
**upgraded** state (R1 row 10), so a command that touches an old-version aggregate without changing it never writes the new version, and
neither does one that sets an equal state. `docs/pcr/platform.md:154-155` (§6) says "ghi lại ở commit kế tiếp làm aggregate đổi"
(correct); `docs/html/01-gioi-thieu.html:625` ("Nâng schema lười … ghi lại ở lần commit kế tiếp") and `docs/html/02-them-command.html:1053`
("Document cũ được nâng khi đọc và ghi lại ở lần commit kế tiếp") are inaccurate; `02-them-command.html:513`, `:583` describe the load
and Save steps (accurate, gain the split / write-back sentences).

**Decision.** `GameServer:Aggregates:WriteBackUpgrades` (bool, default **true** **[DEFAULT]**): an aggregate of the effective Touches whose
stored version is older than the code (or that is a split source with a carry to prune / add, or an absent split target whose state came
from its source) and that the handler left unchanged is written in the same transaction (rev + 1, `updates` carries its section, receipt
`aggregates` lists it). **It never changes the command's outcome**: write-back documents are added after every business commit rule; a
write-back document over `HardBytes`, or a receipt that would pass `ReceiptMaxBytes` only because of write-back entries, drops the
write-back (counted `aggregate_upgrade_writes_skipped_total{aggregateId, reason}`), the command commits as it would have. Only Touches
(never Reads, DAT-09). `PlayerAggregateWriter` / `AccountWriter` keep "write only on change" (they still carry split entries, R3.3).

**Metrics [DEFAULT: rename, BC].** `aggregate_upgrades_total` → `aggregate_upgrade_reads_total{aggregateId}` ("reads that ran the upgrade
chain; one per read, not per document"); new `aggregate_upgrade_writes_total{aggregateId, writer}` (`writer` = `command`, `write_back`,
`writer`, `bulk`: documents written at the code version whose stored version was older), `aggregate_split_reads_total{aggregateId}`
(target state built from its source or carry), `aggregate_split_writes_total{aggregateId, kind}` (`materialized`, `carried`, `pruned`),
`aggregate_upgrade_writes_skipped_total{aggregateId, reason}` (`too_large`, `receipt_limit`). Grep of dashboards and alerts: no use of
`aggregate_upgrades_total` outside `PlatformMetrics.cs`, `tests/GameServer.Platform.Tests/Aggregates/AggregateBudgetAndUpgradeTests.cs:69`,
`docs/pcr/platform.md:155`, `specs/001-platform-core/tasks.md:57`; the game has no dashboard on it (`ba381cc`, log FG-030 "chưa kiểm").

**Risk.** Write-back writes the new version on **every** touch, so a rolling deploy that breaks the §6 rule meets `AGGREGATE_VERSION_AHEAD`
on old instances sooner than before (today: only when the state changes, which is most touches anyway). Setting `false` restores the old
behaviour; documented in §6 and 03-deploy.

## R8 — FG-063 section alias

With R3/R4 every reader shows the target's split state, so the log's second proposal ("snapshot uses `SeedFrom` so the new section has
data from the first login") is met by construction, for snapshot, login, query (own and other player, hidden members applied to the
target's state as usual), GM view, replay and command updates. A **section alias** (one section mapped from another aggregate while its own
is absent) is not built **[DEFAULT]**: it would need a second state in `SectionWriter`/`AggregateChange` and still could not keep an old
client's moved fields fresh after the target is written (a command that writes the target does not update the source's section). An old
client that reads moved fields from the source section is a wire-versioning concern: ship the split with the minimum client version gate
(PCR platform §15) — documented in the consumer guide recipe. No wire, catalog, SDK or Unity change.

## R9 — Kit (FG-062 testing)

`CommandContextDouble` holds typed states only (`:271-292`, rev 1); there is no way to put an **old-version stored document** in front of a
handler or to see what a split produces. Decision: `SeedDocument(aggregateId, schemaVersion, JsonObject state)` (configure phase; allowed
for the load set and for the split source of a loaded target, like the runner's hidden read) loaded through the real serializer and
`AggregateSplits`; `Presence`; `PreviewCommit` / `CheckCommit` include write-back, materialize and carry writes (receipt parity with the
host); `AggregateEvolutionCheck.Split(sourceAggregateId, storedSchemaVersion, JsonObject storedState, params IGameModule[] modules)` →
`SplitPreview(JsonObject Source, IReadOnlyDictionary<string, JsonObject?> Targets)` so a game test asserts that every member of an old
document lands in exactly one place (the "never duplicated, never lost" check the framework cannot do generically). `QueryContextDouble`
unchanged **[DEFAULT]** (a query test seeds the target's state directly).

## R10 — Cross-cutting constraints

- **Constitution** (`.specify/memory/constitution.md:8-10`, principle I): writes stay within the declared Touches; a carried entry is part of
  the source document, which is touched; probes and hidden reads are reads. No amendment.
- **Unsplit games byte-for-byte**: no hidden key, no probe, no `splits` field, no extra write for current-version documents — pinned by the
  024 golden receipts + read keys (`tests/GameServer.Platform.Tests/Commands/CommandReceiptGoldenTests.cs`, fixtures `Commands/Fixtures/`)
  and a new snapshot read-key pin (T002).
- **Envelope**: `splits` is a fifth, optional field present only on a split source during migration (019 FR-020 table, PCR platform
  line 2073, `AggregateEnvelopeTests.cs:69` stays green for documents without it). Old code reading it → `version_ahead` already (the source's
  version is newer).
- **Compact state (019)**: the carried state is stored in the **target's** `StateFormat`; reads accept both forms (`StateFormat` XML doc,
  `PlayerAggregateDescriptor.cs:28-34`); `CompactStateRules.CheckRegistration` (`agg/CompactStateRules.cs:32`) unchanged.
- **Deletion**: `pa_*` are always `Remove` (`src/GameServer.Platform/Registry/ModuleRegistryDeletion.cs:110-113`): a carry goes with its source.
- **Performance**: unsplit commands: one null check. Split commands: +1 key per hidden read / probe in the existing `GetManyAsync`; a split
  state computation only when the target is absent. Census / upgrade: offline-rate-limited. Gate re-runs the LoadTest burst (v0.8.0 G9:
  6.1 / 9.3 / 11.2 ms p50/p95/p99).
- **Couchbase**: no new collection, no `--provision` change; KV range scan comes with 025 (Couchbase 7.6+, gate node 7.6.13).
- **Unity SDK**: no change (R1, R8). `SdkPublicApiTests` stays green unchanged.
- **Docs to update**: PCR platform §4 (split sections, rev 0, FG-031 note), §5 (carry size), §6 (rewritten: split, write-back, metrics,
  removal rule, deploy rule), §13 metric table, §17 host modes, §22 settings, 019 envelope table; consumer guide new section "Evolving an
  aggregate" (next free number after 025) + §5 kit + §11 bump checklist; module-authoring §2; `docs/html/01-gioi-thieu.html:625`,
  `02-them-command.html:513`, `:583`, `:1053`, `03-deploy.html` (host modes); `docs/guides/environments-and-local-run.md` §6 (host modes).
