# Feature Specification: Aggregate evolution — split an aggregate, split-aware sections, upgrade write-back and census (slice 026)

**Feature Branch**: `improve-r3` (from `v0.8.0` @ `c4d5824`; round note `f6f35e3`). Slices run sequentially on the branch:
025 → **026** → 027 → 028, then round close `v0.8.1`.

**Created**: 2026-12-05

**Status**: Draft

**Input**: Improvement round 3, owner decisions 2026-12-05 (`AgentMemories/features/improve-r3/00_summary.md`: every outstanding
friction-log item now, breaking changes allowed, the only consumer resets its databases at the bump, target tag `v0.8.1`). Friction log
`D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read-only): **FG-062** (no way to split an
aggregate), **FG-063** (one section = one aggregate, the split forces a client fallback), **FG-030** (lazy upgrade never written back on
read, metric counts reads, docs inaccurate). Research with file:line against the current code: `research.md`.

## Owner decisions (2026-12-05, binding for this slice)

1. Every outstanding item goes into this round; the framework then stays stable for a long period — prefer one complete mechanism over a
   partial one.
2. Breaking changes are acceptable; the game resets its data and takes schema option (a) (aggregates back to `schemaVersion` 1, upgraders
   deleted). The FG-062/063 workaround of the game becomes dead code, **but the framework API is wanted for the next split after launch**.
3. Where a choice is not decided: a documented **[DEFAULT]**, listed under "Defaults applied (owner may override)".
4. Depends on slice 025 (key scan `IMaintenanceScanStore.ScanKeysAsync`, FG-061) for the census and the bulk upgrade (US5); 025 is
   implemented first. This spec references it and does not re-specify it.

## Scope note (verified on `improve-r3` @ `f6f35e3`, research 2026-12-05)

- An absent document reads as `CreateDefault()` and an upgrader sees only its own state
  (`src/GameServer.Platform/Aggregates/AggregateDocumentSerializer.cs:122-127`, `:156-174`): no reader can build a new aggregate from an
  old one (research R1). Every reader funnels through that serializer, `PlayerSnapshotReader` or the `CommandRunner` (R1 rows 12–19):
  making **the read path** split-aware fixes FG-062 and FG-063 together; sections, wire mappers, catalog and the Unity SDK need no change
  (R1, R8).
- The runner writes an aggregate only when the handler set a different canonical state (`src/GameServer.Platform/Commands/
  CommandRunner.cs:366-383`, `CommitRules.cs:83`): an old-version document is never written back by a touch (FG-030). The upgrade counter
  counts reads (`PlatformMetrics.cs:55`, `:115-116`). `docs/html/01-gioi-thieu.html:625` and `02-them-command.html:1053` say "ghi lại ở lần
  commit kế tiếp" (inaccurate); `docs/pcr/platform.md:154-155` is accurate.
- No framework path enumerates `pa_*` documents; 025 adds the key scan (research R6).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A game splits an aggregate without losing or duplicating data (Priority: P1) — FG-062

A module author moves part of aggregate `progress` (v3) into new aggregates `guide` and `matching`. The author bumps `progress` to v4 with
an upgrader that drops the moved part and declares on each target `SplitFrom = new AggregateSplit("progress", sourceSchemaVersion: 3,
initialState: v3 => …)`. Handlers then use `guide` / `matching` like any aggregate.

**Acceptance Scenarios**:

1. **Given** a player whose `progress` document is v3 and who has no `guide` document, **When** a command that touches or reads only
   `guide` runs, **Then** the handler's `Get<GuideState>("guide")` returns the state built by `initialState` from the v3 state, the
   command needs **no** Touch or Read of `progress`, and no `progress` write happens (FR-010, FR-012, FR-020).
2. **Given** that player, **When** a command that touches only `progress` changes it, **Then** `progress` is stored at v4 and carries
   `guide`'s and `matching`'s split states in its envelope (`splits`), and the next read of `guide` returns exactly the state of scenario 1
   (FR-021, FR-022).
3. **Given** a command that touches `guide`, **When** it commits (changed or not, FR-040), **Then** a `guide` document exists, `progress`'s
   carried `guide` entry is never read again, and it is removed at the next write of `progress` by the runner (FR-023).
4. **Given** a player with no `progress` document, **Then** `guide` reads as its default (FR-011).
5. **Given** a split declaration whose source is unknown, equal to the target, not past `sourceSchemaVersion`, or chained, **Then** the host
   does not start; one line per problem with `Fix:` (FR-004).
6. **Given** any read path that loads a split target without its source (a framework bug), **Then** it throws instead of showing the default
   (FR-015; architecture test).

### User Story 2 - The new section has its data from the first login (Priority: P1) — FG-063

1. **Given** the player of US1 (v3 `progress`, no `guide` document), **When** the client logs in, takes a snapshot, runs a query that reads
   `guide` (own or another player's, hidden members removed as usual), or opens the GM player view, **Then** section `guide` is present at
   rev 0 with the split state, `progress` at its stored rev without the moved part, and the two never hold the same data (FR-013, FR-030).
2. **Given** the first command that writes `guide`, **Then** the response's `updates` carry section `guide` at rev 1 with base rev 0, and the
   SDK replaces its rev-0 copy (no client fallback rule, no section alias) (FR-031).
3. **Given** a game without any `SplitFrom`, **Then** every snapshot, login, query and command response is byte-for-byte as at `v0.8.0`
   (FR-016, SC-001).

### User Story 3 - A command knows whether an aggregate is stored (Priority: P3) — FG-062 alternative

1. **Given** a handler, **When** it calls `context.Presence("guide")`, **Then** it gets `Exists` (a stored document), `Rev` and `FromSplit`
   (state built from the split source or a carried entry); an undeclared id throws DAT-11 like `Get` (FR-050..FR-052).

### User Story 4 - Old documents are written at the new version and counted honestly (Priority: P2) — FG-030

1. **Given** `GameServer:Aggregates:WriteBackUpgrades` at its default (true) and an aggregate of the command's Touches stored at an older
   version, **When** the handler leaves it unchanged, **Then** it is written at the code's version in the same transaction (rev + 1, listed
   in the receipt and in `updates`) (FR-040).
2. **Given** a write-back document over `HardBytes`, or a receipt that would pass its limit only because of write-back entries, **Then** the
   write-back is dropped and the command commits exactly as without it; a skip counter records it (FR-041).
3. **Given** a read of an old document, **Then** `aggregate_upgrade_reads_total` +1; **Given** a commit that stores a document at the code
   version whose stored version was older, **Then** `aggregate_upgrade_writes_total{writer}` +1 (FR-045).
4. **Given** the docs, **Then** PCR platform §6 and html pages 01/02 state when a document is written at the new version (FR-080).

### User Story 5 - Operations count documents per version and finish an upgrade on demand (Priority: P2) — FG-030, FG-062

1. **Given** `--aggregate-census progress,guide`, **Then** the host prints per aggregate the number of documents per stored
   `schemaVersion`, the documents carrying a split entry per target and the unreadable ones, opens no endpoint, writes nothing, exits 0
   (FR-060, FR-061).
2. **Given** `--upgrade-aggregates progress`, **Then** every `progress` document older than the code, carrying entries, or with absent split
   targets is rewritten at the code version without carries and its absent targets are inserted with their split state, at most
   `MaxDocumentsPerSecond`, safely next to live traffic (CAS), skipping players being purged; a re-run is a no-op; exit 0 when everything is
   current (FR-062..FR-066).
3. **Given** a census after the bulk upgrade showing no `progress` document at v ≤ 3 and no carried entry, **Then** `SplitFrom` and the old
   upgraders may be removed (documented removal rule, FR-067).

### User Story 6 - Splits and old documents are testable in the kit (Priority: P2)

1. **Given** `CommandContextDouble.Create(...).SeedDocument("progress", 3, v3State)`, **Then** the handler sees what the host would show
   (upgrade, split state of absent targets) and `PreviewCommit` reports the same writes (write-back, materialize, carry) and receipt size
   as the host (FR-070, FR-071).
2. **Given** `AggregateEvolutionCheck.Split("progress", 3, v3State, modules)`, **Then** the result holds the source upgraded to the code
   version and each target's initial state, so a game test asserts every member of the old document lands in exactly one place (FR-072).

### Edge Cases

- Target document exists **and** the source still carries an entry or is pre-split: the document wins; the entry is never read and is
  pruned at the next runner write of the source (FR-012, FR-023).
- Source stored at a version **between** `sourceSchemaVersion` and the code (e.g. the source was split-written by this code): carried
  entry, else default — never `initialState` on a state that already dropped the part (FR-011).
- Source stored at a version **below** `sourceSchemaVersion`: the source's upgraders run up to `sourceSchemaVersion` first (FR-011).
- `initialState` returns null → the target's default; throws → the target is unreadable (`AGGREGATE_UNREADABLE`, reason `split_failed`);
  in a command that writes the **source** in that state, the source write would drop the part → the command answers the same failure and
  writes nothing (never lose) (FR-014, FR-024).
- Source unreadable (`unreadable` / `upgrade_failed`) → the absent target is `split_failed`; source `version_ahead` → the absent target is
  `version_ahead` (503, retryable) (FR-014).
- A command touches the target, the target is absent and unchanged, write-back disabled: nothing is written; the next read rebuilds the same
  split state (deterministic) (FR-012, FR-040).
- Two instances insert the same absent target concurrently: the second gets `DocumentExists` and re-runs the round (existing rule,
  `CommandRunner.cs:117-126`); the re-run reads the stored target (FR-025).
- Source + carried entries over `HardBytes`: the write is `AGGREGATE_TOO_LARGE` (HTTP 200, nothing committed) as any oversize write;
  the bulk upgrade (US5) materializes the targets and clears the entries (FR-022, release-notes "Known limitations").
- A carried entry's target schema later bumps: the entry is stored with its `schemaVersion` and upgraded by the target's upgraders (FR-022).
- Snapshot interleaving (FG-031 class): a snapshot can read "target absent" then a source whose entry was just pruned → the target shows its
  default at rev 0 for that response; the SDK replaces it at the next rev; no stored data changes (documented, PCR §4).
- Single-aggregate writers (`PlayerAggregateWriter`, `AccountWriter`, purge) writing a split source: they keep every carried entry and add
  entries for a pre-split source (they do not know whether targets exist) (FR-024).
- Account creation: an initializer may touch a split target; with no source document the target reads as default (FR-011, FR-017).
- Write-back on a command whose business code is committed (`CommandOutcome.Commit`): applies; on a rejection: nothing is written (FR-040).
- `--upgrade-aggregates` on a target id: upgrades existing target documents only; absent targets are materialized by running it on the
  **source** (documented, FR-063).
- A deployment removes `SplitFrom` too early: un-materialized split states read as default (data loss by configuration) — the census is the
  gate (FR-067); the startup line cannot detect it (documents are not read at startup).

## Requirements *(mandatory)*

### Split declaration (Core) — FG-062

- **FR-001** Core, new file `src/GameServer.Core/Aggregates/AggregateSplit.cs`:
  `public sealed record AggregateSplit(string SourceAggregateId, int SourceSchemaVersion, Func<JsonObject, JsonObject?> InitialState,
  int InitialSchemaVersion = 1)` with XML doc: `SourceSchemaVersion` = the last source version that still holds the moved part (the source's
  upgrader from that version drops it); `InitialState` receives the source state **at** `SourceSchemaVersion` (a deep copy) and returns the
  target state at `InitialSchemaVersion`, null = the target's default; it must be pure (no clock, config, randomness or I/O); the target's own
  upgraders run from `InitialSchemaVersion`.
- **FR-002** `PlayerAggregateDescriptor` gains `public AggregateSplit? SplitFrom { get; init; }` (same init style as `StateFormat`,
  `PlayerAggregateDescriptor.cs:76`). Name **[DEFAULT]** `SplitFrom` / `AggregateSplit` (the log's `SeedFrom` collides with the kit's
  `Seed<TState>` and the context's `NewSeed`).
- **FR-003** Startup rules (`ModuleRegistry.ValidateAggregates`, `src/GameServer.Platform/Registry/ModuleRegistry.cs:228-291`, next to the
  upgrader rule `:253-263`), one line each, `[module {owner}] aggregate '{target}' split from '{source}' {problem}. Fix: {fix} (FG-062).`:
  source not registered; source = target; `SourceSchemaVersion` < 1 or ≥ the source's `SchemaVersion` (the source must have bumped past
  it); `InitialSchemaVersion` < 1 or > the target's `SchemaVersion`; `InitialState` null; `SplitFrom` on the required `profile` aggregate,
  or `profile` as a split source **[DEFAULT]** (its readers — login write, purge — load it alone, research R1 rows 16, 19).
- **FR-004** No chains **[DEFAULT]**: a split target that is also a split source, or a split source that is also a split target → one line
  (`… Fix: split from the original aggregate; chained splits are not supported (FG-062).`). A source may have several targets.
- **FR-005** The resolved plan: internal `AggregateSplits` (`src/GameServer.Platform/Aggregates/AggregateSplits.cs`), built by
  `ModuleRegistry` after validation and exposed as `ModuleRegistry.Splits` (target → source descriptor + split; source → targets in
  registration order). Empty for a game without `SplitFrom`.

### Split-aware read (Platform) — FG-062, FG-063

- **FR-010** `AggregateDocumentSerializer` gains `Load` / `TryLoad` overloads taking `AggregateSplitInput? split` (the source descriptor,
  the split and the source's stored document, `null` when the descriptor has no `SplitFrom`); `LoadedAggregate` gains `bool FromSplit`
  (state built from the source or a carried entry) and internal access to the carried entries of a source document.
- **FR-011** Split state of an absent target (normative, one implementation): source document absent → `CreateDefault()`; source stored
  version ≤ `SourceSchemaVersion` → source state upgraded with the **source's** upgraders to `SourceSchemaVersion`, `InitialState`, then
  the target's upgraders from `InitialSchemaVersion` to its code version (null result → default); source stored version >
  `SourceSchemaVersion` → the source envelope's `splits.<target>` entry (`{schemaVersion, state}`) upgraded by the target's upgraders, or,
  without one, `CreateDefault()`. The result is canonicalized in the target's `StateFormat`; `Rev` 0, `Exists` false, `FromSplit` true unless
  the result is the default because there was nothing to split.
- **FR-012** A target **with** a stored document is read from it only; the source is not consulted (document existence decides; no reader can
  see the data twice).
- **FR-013** Every reader uses the split-aware load through one helper, internal `AggregateReadSet`
  (`src/GameServer.Platform/Aggregates/AggregateReadSet.cs`): keys of the requested descriptors + the source key of each requested split target
  not already requested (hidden: loaded for the split only, never returned as a section or exposed to a handler) in **one** `GetManyAsync`
  **[DEFAULT: also for single reads]**. Callers: `PlayerSnapshotReader` (all members, `:19-117`, so snapshot, login, GM view, profile cache,
  status source and the query runner `QueryRunner.cs:189-192`), the command runner (FR-020), replay refresh (`CommandRunner.cs:509-529`),
  account creation (`AccountWriterCreation.cs:54`), `PlayerAggregateWriter` (`:101`), the kit (FR-070) and the bulk upgrade (FR-062).
- **FR-014** Failures: new `AggregateReadFailureReason.SplitFailed` (`split_failed`, code `AGGREGATE_UNREADABLE`) when `InitialState` or a
  target upgrader on the split state throws, or the source document is unreadable (`unreadable` / `upgrade_failed`); a source `version_ahead`
  makes the absent target `version_ahead` (503, retryable). Reported once like every read failure (`aggregate_read_failures_total{reason}`,
  category `GameServer.Aggregates`); degraded readers list the section as unavailable, commands answer the code (slice 016 rules unchanged).
- **FR-015** Guard: the existing `Load` / `TryLoad` overloads throw `InvalidOperationException("Aggregate '{id}' is split from '{source}':
  read it with its source (AggregateReadSet). …")` when asked for an **absent** split target without a split input. Architecture test:
  `serializer.Load` / `TryLoad` are called only from `AggregateReadSet`, `AccountWriter` (profile), `AccountPurgeWriter` (profile) and the
  serializer itself (allow-list with reasons).
- **FR-016** A game without `SplitFrom` reads exactly the keys and bytes of `v0.8.0`: golden read keys of a snapshot and of the 024 golden
  command (T002) stay green.
- **FR-017** `aggregate_split_reads_total{aggregateId}` +1 per read whose state came from the source or a carried entry (not per default).

### Split-aware write — FG-062

- **FR-020** Runner keys (`CommandRunner.ExecuteTransactionAsync`, `:228-229`): for each split target in the effective Touches ∪ Reads whose
  source is not in that set, the source key (hidden read); for each split source in the effective **Touches**, the keys of its split targets
  not in the set (existence probe). Same single `GetManyAsync`, after the aggregate keys and before the receipt key (the receipt stays last,
  `:332`). Hidden reads and probes are not in `loaded`, so not in the context, not in the receipt's `schemaVersions` (`:490`).
- **FR-021** Carry rule when the runner writes a split source (normative): for each split target T of the source — T's document exists
  (loaded or probed) → no entry; T absent and written in this transaction → no entry; otherwise → `splits.T` = T's split state (FR-011) at
  T's code version, in T's `StateFormat`. When no entry remains, the field is absent.
- **FR-022** `AggregateDocumentSerializer.BuildDocument` gains an optional `IReadOnlyDictionary<string, CarriedSplit>? splits` parameter
  writing the field `splits` after `state` (`{ "<target>": { "schemaVersion": n, "state": {…} } }`, targets in ordinal order); the size measured
  and checked against `HardBytes` includes it (an oversize source is `AGGREGATE_TOO_LARGE` as today).
- **FR-023** Pruning: an entry whose target exists is dropped at the next runner write of the source (counted `aggregate_split_writes_total
  {kind="pruned"}` on the target id).
- **FR-024** Writers that do not probe (`PlayerAggregateWriter`, `AccountWriter`, account creation) writing a split source keep every carried
  entry and add the entries of a pre-split source (conservative); a split state that cannot be built makes that write fail with the target's
  `split_failed` exception (never drop the part). The runner applies the same failure when it writes a source whose carry it cannot build.
- **FR-025** An absent split target written by a command is inserted (`tx.InsertAsync`, `CommandRunner.cs:404-407`), its "before" being the
  split state: change detection compares with the split state, so an unchanged target is written only by FR-040. `aggregate_split_writes_total
  {kind="materialized"}` +1 when a target whose state came from its source is first stored; `{kind="carried"}` +1 per entry written.

### Sections (FG-063)

- **FR-030** `SectionWriter`, wire mappers, the wire catalog, `AggregateChange` and the Unity SDK are **unchanged**: the section of a split
  target is written from the state the reader built (rev 0 with the split state until its first write).
- **FR-031** The first write of a target produces a normal `SectionUpdate` (base rev 0 → 1, full). The SDK accepts it
  (`SectionStore.cs:216`, `:234`); no client fallback, no alias.
- **FR-032** Section alias (one section read from another aggregate) is **not** built **[DEFAULT]** (research R8); an old client reading moved
  fields from the source section is handled by the minimum client version gate (PCR platform §15) — consumer-guide recipe.

### Presence (Core) — FG-062 alternative

- **FR-050** Core, new `public readonly record struct AggregatePresence(bool Exists, long Rev, bool FromSplit)`
  (`src/GameServer.Core/Commands/AggregatePresence.cs`) and default member `AggregatePresence Presence(string aggregateId)` on
  `ICommandContext` (`ICommandHandler.cs:74-135`) whose default body throws `NotSupportedException("This command context cannot report
  aggregate presence.")` **[DEFAULT]**.
- **FR-051** `CommandContext` answers from `LoadedAggregate` (DAT-11 message of `GetLoaded`, `CommandContext.cs:228-243`, for an undeclared
  id; a hidden read or probe is undeclared); `InitializerContext` likewise; `IapSelfGrantContext` (`src/GameServer.Modules.Iap/IapSelfGrant.cs`)
  forwards; the kit double answers from its seeds (`Seed<TState>` = exists, rev 1; `SeedDocument` = exists, stored rev; nothing = absent).
- **FR-052** `Presence` reflects the state before this attempt's writes (a `Set` does not make `Exists` true).

### Write-back and metrics (FG-030)

- **FR-040** New settings group `GameServerOptions.Aggregates` (`AggregateSettings`, section `GameServer:Aggregates`):
  `WriteBackUpgrades` (bool, default **true** **[DEFAULT]**). When true, the runner also writes, in the same transaction, each aggregate of the
  effective Touches that the handler left unchanged and that is (a) stored at a version older than the code, (b) a split source that is
  pre-split or whose carried entries change under FR-021/FR-023, or (c) an absent split target whose state came from its source
  (materialize). Rev + 1, receipt `aggregates` lists it, client-visible ones are in `updates`. Never for Reads (DAT-09), never on a rejection.
- **FR-041** Write-back never changes the outcome: write-back documents are built after every business commit rule
  (`CommandRunner.cs:357-400` order); one over `HardBytes` is skipped; if the receipt passes `ReceiptMaxBytes` only because of write-back
  entries, every write-back is dropped and the receipt rebuilt; `aggregate_upgrade_writes_skipped_total{aggregateId, reason}` (`too_large`,
  `receipt_limit`). A source whose carry is **required** (FR-021, the source is written because the handler changed it) is not a write-back
  and follows the normal rules.
- **FR-042** `PlayerAggregateWriter` and `AccountWriter` keep "write only when the state changes" (FR-024 still applies when they write).
- **FR-043** The kit's `PreviewCommit` / `CheckCommit` apply FR-040/FR-041 with the same helper (receipt parity, FR-071).
- **FR-044** Rename **[DEFAULT, BC-1]** `aggregate_upgrades_total` → `aggregate_upgrade_reads_total{aggregateId}`, description "Reads that ran
  the upgrade chain (one per read, not per document)"; `PlatformMetrics.AggregateUpgraded` → `AggregateUpgradeRead`.
- **FR-045** New counters on meter `GameServer.Platform`: `aggregate_upgrade_writes_total{aggregateId, writer}` (`writer` = `command` |
  `write_back` | `writer` | `bulk`; a document written at the code version whose stored version was older), `aggregate_split_reads_total
  {aggregateId}` (FR-017), `aggregate_split_writes_total{aggregateId, kind}` (`materialized` | `carried` | `pruned`, FR-023/FR-025),
  `aggregate_upgrade_writes_skipped_total{aggregateId, reason}` (FR-041). No player or request label (OBS rule).

### Census and bulk upgrade (FG-030, FG-062) — depends on slice 025

- **FR-060** Host modes **[DEFAULT: CLI, not a lease job or GM route]**: `HostMode.AggregateCensus` (`--aggregate-census [<id>[,<id>…]]`,
  no id = every registered aggregate) and `HostMode.UpgradeAggregates` (`--upgrade-aggregates <id>[,<id>…]`, id required) in
  `GameServerCommandLine` (`src/GameServer.Platform.Web/Hosting/GameServerCommandLine.cs:4-160`): same refusal rules as the existing switches
  (misspelled forms, repeated, combined with another mode → `GameServerStartupException`, exit 1); an unknown aggregate id → one line, exit 1.
  Both validate the registry and open the store like `--provision`, map no endpoint, start no hosted service or job, bind no port.
- **FR-061** Census: for each aggregate, pages of keys from 025's `ScanKeysAsync` over `pa_<id>`
  (`GameServer:Aggregates:Maintenance:PageSize`, default 500, 1..5000) and one `GetManyAsync` per page; prints one line per aggregate
  `census {id}: {n} documents; schemaVersion {v}={count}[, …]; carrying {target}={count}[, …]; unreadable {k}` (envelope fields only, no state
  content, no player id) and exits 0 (1 on a store failure). Read-only.
- **FR-062** Upgrade: for each document of the listed aggregates that is older than the code, carries entries, or is a split source with an
  absent target: one transaction through `AggregateReadSet` (the document, its split targets) that writes it at the code version without
  `splits` and inserts each absent target with its split state (FR-011). Counted `aggregate_upgrade_writes_total{writer="bulk"}` and
  `aggregate_split_writes_total{kind="materialized"}`. No receipt, no outbox, no analytics.
- **FR-063** A target id given to `--upgrade-aggregates` upgrades existing target documents; absent targets are found only from their source
  (documented in the line printed when the id is a split target).
- **FR-064** Live-traffic safety: CAS conflict / `DocumentExists` / `StaleRead` → re-read, at most 3 rounds, then counted `conflict`;
  a materializing transaction rewrites the player's profile document unchanged (creation-anchor pattern, `PlayerAggregateWriter.cs:135-145`)
  and skips a player with an `account_deletions` record or no profile (`skipped`). Rate `GameServer:Aggregates:Maintenance:
  MaxDocumentsPerSecond` (default 100, 1..10000).
- **FR-065** Upgrade output: one line per aggregate `upgrade {id}: scanned {n}; written {w}; materialized {target}={m}[, …]; rewritten {target}={r}[, …] (r3 close review n1); current {c};
  unreadable {u}; conflict {k}; skipped {s}`. Exit codes (`HostExitCodes`, review r1 m2; r3 close verify n3 corrects "0 when
  `unreadable + conflict + skipped = 0`, else 1"): 0 complete (the pass wrote nothing and left no document `unreadable`, in `conflict` or
  `skipped`); 1 invalid configuration or an unknown id; 3 the pass wrote documents, run it again; 4 the pass wrote nothing but left documents
  unreadable, in conflict or skipped; 5 the store failed; 6 interrupted (Ctrl+C or SIGTERM). PCR platform §17, consumer guide §20.1.
  Idempotent (a re-run writes only what is still old).
- **FR-066** Dependency: the exact scan API is 025's; T001 pins its merged name/signature. If 025 is not merged, phase 6 waits (nothing else
  in 026 depends on it).
- **FR-067** Removal rule (documented, PCR §6 and consumer guide): remove `SplitFrom` and the source's old upgraders only after a census shows
  no source document at version ≤ `SourceSchemaVersion` and no carried entry for the target (run `--upgrade-aggregates <source>` first);
  remove an upgrader from version v only after the census shows no document at v.

### Test kit

- **FR-070** `CommandContextDouble.SeedDocument(string aggregateId, int schemaVersion, JsonObject state)` (configure phase; allowed for the load
  set and for the split source of a loaded split target; optional `rev` (default 1) and `splits` overload for a carried source): loaded
  through the real serializer and `AggregateSplits` at freeze, so `Get`, `Presence` and the read failures equal the host's. `Seed<TState>`
  unchanged.
- **FR-071** `PreviewCommit` / `CheckCommit` / the receipt measure include write-back, materialize and carry writes (FR-021..FR-025, FR-040,
  FR-041); `ReceiptParityTests` gains a split case and a write-back case (0 bytes difference host vs double).
- **FR-072** `AggregateEvolutionCheck.Split(string sourceAggregateId, int storedSchemaVersion, JsonObject storedState, params IGameModule[]
  modules)` → `SplitPreview(JsonObject Source, IReadOnlyDictionary<string, JsonObject?> Targets)` (source upgraded to its code version; each
  target's initial state at its code version, null = default) — the game's "lands exactly once" test. Throws `InvalidOperationException` with
  the FR-003/FR-004 line for an invalid declaration.
- **FR-073** `TestKitArchitectureTests` allow-list gains the Platform internals the kit uses (`AggregateReadSet`, `AggregateSplits`) or they are
  made public `[EditorBrowsable(Never)]` (024 `CommandScopes` precedent) — decided in T050, recorded.

### Docs

- **FR-080** `docs/pcr/platform.md` §6 rewritten (split contract, carry, write-back, metrics, census/upgrade, removal rule, deploy rule for
  splits), §4 (split sections at rev 0, FG-031 note), §5 (carry counts in the source budget), §13 metric table (rename + 4 counters), §17
  host modes, §22 settings, 019 envelope table (`splits`). `docs/html/01-gioi-thieu.html:625` and `02-them-command.html:1053` — the sentence
  "ghi lại ở lần commit kế tiếp" replaced by the accurate rule; `02-them-command.html:513`, `:583` gain the split / write-back steps;
  `03-deploy.html` the two host modes. Consumer guide: new section "Evolving an aggregate" (the next free number after 025's) with the split
  recipe compiled as a test, §5 kit, §11 bump checklist; module-authoring §2; `docs/guides/environments-and-local-run.md` §6 host modes.
- **FR-081** `release-notes-draft.md` in the 024 format: fixed FG list, BC table, unchanged list, zh-pvp upgrade items, VERIFY table, defaults.

## Breaking Changes

| Id | Change | Who notices | Migration |
| --- | --- | --- | --- |
| 026/BC-1 | Counter `aggregate_upgrades_total` renamed `aggregate_upgrade_reads_total` (FR-044) | dashboards / alerts on the old name | rename the series; for "documents written at the new version" use `aggregate_upgrade_writes_total` |
| 026/BC-2 | Write-back on touch (default on, FR-040): a command that touches an aggregate stored at an older version (or an absent split target) writes it even when the state does not change — rev + 1, receipt `aggregates` entry, section in `updates` | tests asserting no write / unchanged rev on old-version documents; clients see a section update with an unchanged payload | expect the write, or `GameServer:Aggregates:WriteBackUpgrades=false` |
| 026/BC-3 | `AggregateDocumentSerializer.Load` / `TryLoad` (public) throw for an **absent split target** without its source (FR-015) | code that calls the serializer directly on a split target (tests) | read through the host readers / kit; only with `SplitFrom` |
| 026/BC-4 | A split source document may carry a fifth envelope field `splits` during a migration (FR-022) | tools reading `pa_*` documents raw | ignore unknown envelope fields (only `schemaVersion`, `rev`, `updatedAtUtc`, `state` are the contract) |

Additive (no break): `AggregateSplit`, `PlayerAggregateDescriptor.SplitFrom`, `AggregatePresence`, `ICommandContext.Presence` (default
member), `LoadedAggregate.FromSplit`, `AggregateReadFailureReason.SplitFailed`, `AggregateSettings` (`WriteBackUpgrades`, `Maintenance`),
host modes `--aggregate-census` / `--upgrade-aggregates`, four counters, kit `SeedDocument`, `AggregateEvolutionCheck`, `SplitPreview`.
Wire, catalog, error codes (no new code), receipts, sections, GM API and the Unity SDK: unchanged.

## zh-pvp upgrade items (game `ba381cc`, read-only; the game resets its data and deletes the workaround)

1. **Delete the FG-062 workaround**: `src/ZhPvp.Game/State/ProgressStore.cs` (whole file, marker `:12`) and its use in the 10 `src/` files
   listed in research R2 (handlers `Get`/`Set` `guide` / `matching` directly); carry members `src/ZhPvp.Game/State/ProgressState.cs:39-48`
   (`GuideCarry`, `MatchingCarry`); with schema option (a) `src/ZhPvp.Game/State/ProgressUpgrades.cs` (whole, `V3ToV4` `:82`) and
   `GameAggregates.cs:23-29` back to `schemaVersion: 1` without upgraders (also the doc comment `:6-10`, `:22`, `:31`, `:35`). Tests:
   `tests/ZhPvp.Tests/Game/ProgressStoreTests.cs`, `ProgressUpgradeTests.cs`, carry cases in `MatchingStateTests.cs:14-29`,
   `GameSectionsTests.cs:78-108`, `:369`, `:408-428`, `GuideHandlerTests.cs:176-191`, `CheatTutorialResetHandlerTests.cs:134-140`.
2. **Touches**: delete `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Split.cs` (touch table `:29-49`, scans `:51-128`); drop
   `progress` from every command that touched it only to clear a carry (candidates from the table: `match.find`, `tutorial.*`, `guide.*`,
   `cheat.tutorial_finish`, `cheat.onboarding_set`; `battle.end` 4 → 3 if it does not write `progress` for its own logic) — game decision per
   command.
3. **Delete the FG-063 workaround**: carry emission `src/ZhPvp.Game.Adapters/GameWireMapping.cs:13-35` (marker `:17`), hidden path
   `src/ZhPvp.Game.Adapters/GameModule.cs:50`; the fallback wire fields `src/ZhPvp.Game.Adapters/Protos/zhpvp_game.proto:15`
   (`init_version`), `:22` (`guide`), the `recent_*` fallback of `:21` (field 7 keeps the ratings) — WireGen `generate`; client: read sections
   `guide` / `matching` only, delete the "rev > 0 else `progress`" rule (client repository, owner reviews first).
4. **Metric**: `aggregate_upgrades_total` → `aggregate_upgrade_reads_total` (no game dashboard found at `ba381cc`).
5. **Write-back**: after the reset every document is at the code version — no visible effect; game tests that seed old documents and assert
   "no write" expect the write (BC-2).
6. **Next split after launch**: consumer-guide recipe (`SplitFrom`, the source's dropping upgrader, `AggregateEvolutionCheck.Split` test,
   census, `--upgrade-aggregates <source>`, removal rule).
7. **Friction log**: FG-062, FG-063, FG-030 → `fixed-in-v0.8.1` → `workaround-removed` after items 1–3.

## Success Criteria

- **SC-001** A game without `SplitFrom` reads and commits byte-for-byte as at `v0.8.0` (024 golden receipts + read keys, new snapshot
  read-key pin), full suite green on in-memory and File.
- **SC-002** A split fixture (test module: `stats` v2 → `stats` v3 + `badges` split from `stats` v2) shows the same `badges` state in snapshot,
  login, query, GM view, command `Get` and replay before its first write; after any sequence of commands touching only the source, only the
  target, or both (property-style test over the sequences), the union of the stored and carried data equals the original once — never
  duplicated in a read, never lost.
- **SC-003** Write-back: a command touching a v1 document of a v2 aggregate without changing it stores v2; `aggregate_upgrade_writes_total
  {writer="write_back"}` = 1; a write-back over the receipt limit is dropped and the command's answer and receipt equal the run with the
  setting off.
- **SC-004** Census and bulk upgrade on in-memory and File: the census counts are exact; after `--upgrade-aggregates <source>` the census shows
  every document at the code version, no carried entry, every target materialized; a second run writes nothing (exit 0).
- **SC-005** The game can delete `ProgressStore.cs`, the carry members, the carry wire emission, the split scans and both FRAMEWORK-GAP
  markers (FG-062, FG-063) with no framework rule copied (checklist above).
- **SC-006** Release build 0 warnings; Couchbase items of the VERIFY table run on the gate machine.

## Defaults applied (owner may override)

- [DEFAULT] Split state carried in the **source** envelope (`splits`) instead of forcing every command that touches the source to touch its
  targets (research R3 option D vs B).
- [DEFAULT] API name `SplitFrom` / `AggregateSplit` (not `SeedFrom`) (FR-002).
- [DEFAULT] `InitialState` reads the source **at** `SourceSchemaVersion`; output at `InitialSchemaVersion` = 1 unless given (FR-001).
- [DEFAULT] No chained splits (FR-004); `profile` is never a split target or source (FR-003).
- [DEFAULT] The source key is batched into every read of a split target, single reads included (FR-013).
- [DEFAULT] The runner probes target keys when a source is touched, to prune carries (FR-020, FR-023).
- [DEFAULT] Write-back on touch on by default, with an off switch; it never changes the outcome (FR-040, FR-041).
- [DEFAULT] Metric renamed rather than kept with a new description (FR-044, BC-1).
- [DEFAULT] Census and bulk upgrade are host modes (CLI), not a lease job or GM route (FR-060).
- [DEFAULT] The bulk upgrade completes splits (materializes targets, clears carries) and uses the profile as creation anchor (FR-062, FR-064).
- [DEFAULT] No section alias; old clients handled by the minimum client version (FR-032).
- [DEFAULT] `ICommandContext.Presence` default body throws `NotSupportedException` (FR-050).
- [DEFAULT] No split in the sample game; test modules and a consumer-guide example compiled as a test (T060).
- [DEFAULT] GM player view and `QueryContextDouble` unchanged (a split target shows at rev 0 like any absent aggregate).

## Questions blocking implementation

None. (Non-blocking: the exact name of 025's scan API is pinned in T001.)

## Assumptions

- Slice 025 is merged on `improve-r3` before phase 6 starts and provides a paged key scan over a collection on in-memory, File and Couchbase.
- `GameServerFrameworkVersion` and the Unity package version are bumped at round close (`v0.8.1`), not by this slice.
- Constitution unchanged: every write stays within the declared Touches (a carried entry is part of the touched source document).

## Out of Scope

Section alias and composite sections (FR-032); chained splits; merging two aggregates into one (inverse of a split); splitting a non-player
collection; a lease job or GM page for the census / upgrade; a split in the sample game; changing `--provision`; Unity SDK, wire, GM API or
error-code changes; scheduled automatic bulk upgrades; FG-031 (cross-collection snapshot consistency) beyond the documented note.
