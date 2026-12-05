# Release notes draft — slice 026 aggregate-evolution

Framework `0.8.0` + slices 025–028 (round 3, unreleased; the version is bumped to `0.8.1` at round close). Input of the round note
`docs/releases/v0.8.1.md` (task T084), written like the 024 draft (cross-slice ids `026/BC-n`). Branch `improve-r3`. **Status: planned**
(spec written 2026-12-05): names are the planned ones; T080 replaces them with the shipped names, adds "Implementation" (commits,
deviations) and "Verification" (test totals), and re-reads the zh-pvp items against the game repository (planned against
`deadgate-server` `ba381cc`).

**Fixed:** FG-062 (a game splits an aggregate: `SplitFrom` builds a new aggregate's state from its source, the moved part is carried in the
source document until the target is stored — never duplicated, never lost), FG-063 (the new section has its data from the first login at rev
0 in every read path; no client fallback, no section alias), FG-030 (write-back of upgraded documents on touch, per-document upgrade counter,
census of documents per `schemaVersion`, bulk upgrade host mode, accurate docs). **Breaking:** BC-1 to BC-4 (table below).

**Unchanged:** wire, catalog, sections and `SectionWriter`, error codes (no new code; new read-failure reason `split_failed` maps to
`AGGREGATE_UNREADABLE`), receipts (no new field), GM API, Unity SDK and package, `--provision` and collections, every read and commit of a game
without `SplitFrom` and with current-version documents (byte-for-byte: golden read keys and receipts).

## Aggregate split (FG-062, FG-063)

- Declare on the target: `new PlayerAggregateDescriptor<GuideState>("guide", 1, true, () => new()) { SplitFrom = new AggregateSplit("progress",
  sourceSchemaVersion: 3, initialState: v3 => …) }`; the source bumps past `sourceSchemaVersion` with an upgrader that drops the moved part.
- Split state of a target without a document: source absent → default; source ≤ `sourceSchemaVersion` → source upgraded to it,
  `initialState`, target upgraders; source newer → the carried entry `splits.<target>` of the source envelope, else default. A stored target
  never looks at its source.
- Every reader (snapshot, login, query, GM view, command, replay) loads the source key with the target (one `GetManyAsync`); a command on the
  target needs no Touch or Read of the source.
- Writing the source: target stored → no entry (pruned); target written in the same transaction → no entry; otherwise the target's split
  state is carried in the source envelope. Writers that cannot know (single-aggregate writers) keep entries.
- Startup lines `[module …] aggregate '…' split from '…' … (FG-062)`; no chains; not on `profile`.
- `ICommandContext.Presence(id)` → `AggregatePresence(Exists, Rev, FromSplit)` (default member).

## Upgrade write-back, metrics, census, bulk upgrade (FG-030)

- `GameServer:Aggregates:WriteBackUpgrades` (default true): a touched, unchanged aggregate stored at an older version (or a split source /
  target to settle) is written at the code version in the same transaction; dropped when it would exceed the aggregate budget or the receipt
  limit — the command's outcome never changes.
- Metrics: `aggregate_upgrade_reads_total` (renamed), `aggregate_upgrade_writes_total{writer}`, `aggregate_split_reads_total`,
  `aggregate_split_writes_total{kind}`, `aggregate_upgrade_writes_skipped_total{reason}`.
- Host modes: `--aggregate-census [ids]` (counts per `schemaVersion`, carried entries, unreadable; read-only) and
  `--upgrade-aggregates <ids>` (rewrites old documents, completes splits, rate-limited, CAS-safe next to live traffic, skips players being
  purged; idempotent; exit 1 if anything stayed). Built on 025's key scan.
- Removal rule: remove `SplitFrom` / an upgrader only after the census shows nothing left for it.
- Kit: `CommandContextDouble.SeedDocument`, `Presence`, preview parity, `AggregateEvolutionCheck.Split`.

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| 026/BC-1 | `aggregate_upgrades_total` renamed `aggregate_upgrade_reads_total` | dashboards / alerts | series disappears | rename; use `aggregate_upgrade_writes_total` for documents |
| 026/BC-2 | Write-back on touch (default on) | tests asserting no write on old-version documents; clients | extra rev, receipt `aggregates` entry, section update with same payload | expect it, or `WriteBackUpgrades=false` |
| 026/BC-3 | `AggregateDocumentSerializer.Load` / `TryLoad` throw for an absent split target without its source | direct serializer callers (tests) | `InvalidOperationException` | read through host readers / kit |
| 026/BC-4 | Optional fifth envelope field `splits` on a split source | raw `pa_*` readers | unknown field | ignore unknown envelope fields |

## Dead Gate (zh-pvp) upgrade items — after the `v0.8.1` tag

Planned against `deadgate-server` `ba381cc` (read-only); T080 re-reads every file:line.

1. Delete `src/ZhPvp.Game/State/ProgressStore.cs` (FG-062 marker `:12`) and its use in 10 `src/` files; carry members
   `src/ZhPvp.Game/State/ProgressState.cs:39-48`; with schema option (a) `src/ZhPvp.Game/State/ProgressUpgrades.cs` and
   `src/ZhPvp.Game/State/GameAggregates.cs:23-29` back to `schemaVersion: 1`; the carry tests (spec "zh-pvp upgrade items" 1).
2. Delete `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Split.cs`; drop `progress` from commands that touched it only for the carry
   (touch table `:29-49`).
3. Delete the FG-063 carry emission `src/ZhPvp.Game.Adapters/GameWireMapping.cs:13-35` (marker `:17`), hidden path
   `src/ZhPvp.Game.Adapters/GameModule.cs:50`, fallback proto fields `zhpvp_game.proto:15`, `:22`, recent_* of `:21`; client reads sections
   `guide` / `matching` only.
4. Metric rename (no game dashboard at `ba381cc`).
5. Write-back: no effect after the data reset.
6. Next split after launch: consumer guide "Evolving an aggregate".
7. Friction log: FG-062, FG-063, FG-030 → `fixed-in-v0.8.1` → `workaround-removed` after 1–3.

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

## VERIFY (T082; Couchbase EE 7.6.13 local node of the 0.8.0 gate, or the round gate)

| # | What | Command / procedure | Expected |
| --- | --- | --- | --- |
| V-CB10 | Couchbase integration suite with split-aware reads and commits | `& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none` (environment of `docs/guides/local-real-env-testing.md` §2) | 0 failed |
| V-CB11 | Split read and carry on Couchbase | host with the split fixture module on `dev-couchbase`; raw-insert a v2 `stats`; snapshot → `badges` rev 0 split state; `stats`-only command → `stats` v3 with `splits`; `badges` command → `badges` rev 1, next `stats` write prunes | as listed; document bodies checked in the bucket |
| V-CB12 | Read mode | V-CB11 with `Couchbase:UseGetMulti=true` and the default sequential reads | same answers and documents |
| V-CB13 | Census and bulk upgrade on Couchbase (025 KV range scan) | `--aggregate-census stats,badges`, `--upgrade-aggregates stats` with a SampleHost serving traffic on the same bucket | exact counts; after upgrade all v3, 0 entries, targets materialized; re-run writes nothing, exit 0 |
| V-CB14 | Write-back on Couchbase | raw v1 document of a v2 aggregate, no-op command | stored v2, rev + 1 |
| V-CB15 | No performance change for unsplit commands | `tools/local/start-hosts.ps1 -Count 2` + LoadTest burst as gate G9 | p50/p95/p99 within the G9 numbers (6.1 / 9.3 / 11.2 ms) ± noise |

## Known limitations and follow-ups

- Removing `SplitFrom` before the census is clean loses un-materialized split states (configuration error; the census is the gate).
- A source document plus its carried entries counts against the 64 KiB budget; run `--upgrade-aggregates <source>` early after a split.
- A snapshot can show a target's default at rev 0 for one response when it interleaves with a prune (FG-031 class); the SDK replaces it.
- Section alias, chained splits, aggregate merge: not built.
