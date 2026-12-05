# Release notes draft — slice 027 economy

Framework `0.8.0` + slices 025–027 (unreleased; the version is not bumped by this slice). Input of the round note
`docs/releases/v0.8.1.md` (task T074), written like the 024 draft (cross-slice ids `027/BC-n`). Branch `027-economy` from `improve-r3`
@ `c58e9f8` (025 and its review r1 fixes; 026 is not merged in this branch). **Status: implemented** (T070, 2026-12-05): the names below
are the shipped ones; commits, deviations and test totals are in "Implementation" and "Verification". Dead Gate facts were re-read
(read-only) at `deadgate-server` `ba381cc` (2026-12-04, merge of DG-396; HEAD of `develop` when read, its working tree carries
uncommitted DG-488 work that touches none of the files below except `StoreIapPurchaseHttpTests.cs`, whose line was checked at
`ba381cc`): every file and line of the checklist exists as written.

**Fixed:** FG-049 (a lifetime counter is an ordinary resource with `"ledger": false`, credited through `EconomyOperations.GrantUpTo`:
no direct `wallet` write, no ledger line, clamped at its cap), FG-017 visibility and floor (`"clientVisible": false` resources never
reach the client; penalties take what is there with `DebitUpTo`, the floor stays 0; the audit part of FG-017 was done by 019 / DG-396),
FG-056 (a resource is taken out of the game with `"retired": true`: grants refused, balances debitable by a command or GM, then the row
is deleted). **Breaking:** 027/BC-1 to BC-14 (table below; BC-9..BC-12 from review r1, BC-13..BC-14 from the r3 close review); an
account that holds no hidden resource stores the `v0.8.0` state bytes (at `schemaVersion: 2`, BC-13) and sends the `v0.8.0` section
bytes.

**Unchanged:** proto (`economy.proto`; `iap.proto` changes one comment, review r2 n2), the generated SDK code (except that comment
in `Iap.cs`) and the Unity package (`GameServerFrameworkVersion` bumps at round close),
the `ledger` v1 fields (no new field; an unledgered resource just has no record), `payment`, receipts (no new field;
golden receipts and read keys of 016/024 green; r3 close review M2: the IAP receipt goldens now record `schemaVersions` `wallet: 2,
inventory: 2`, nothing else changed), collections and `--provision` (nothing new), command descriptors (no new
Touch: a counter lives in the aggregate of what it counts), `StateFormat.Compact`, the floor (0), `Fits` for visible, unretired
resources. **Changed by the r3 close review:** `wallet` / `inventory` schema 1 → 2 with an identity upgrader (M2, BC-13); the
player receipt lookup sends no outbox payload (M1, BC-14). The economy module descriptor version is `0.3.0` (informational).

## Implementation

Commits on `027-economy`:

| Commit | Phase | Content |
| --- | --- | --- |
| `f35e0c3` | 0 | pins: stored compact `wallet` / `inventory` state and section bytes before 027 (`EconomyStatePinTests`) |
| `f3d7841` | 1 | `ResourceDefinition.ClientVisible` / `Ledger` / `Retired`, rule lines, `ConfigJson.OptionalBoolean`, `ResourceReferences.IsRetired` / `CheckLine(… retiredFix)`, module 0.3.0 |
| `1230130` | 2 | `HiddenBalances` / `HiddenItems`, `BalanceOf` / `QuantityOf`, `EconomyStates.With` (placement + normalization), mappers `Hidden(...)`, query strip, GM view |
| `f9bca57` | 3 | ledger flag, `GrantUpTo` / `DebitUpTo` / `EconomyChange`, `RESOURCE_RETIRED` 11006, debit above a lowered cap, GM labels |
| `ed9e4cd` | 4 | IAP: retired rule line, resolver problem text, parked entries kept + `IIapReporter.ParkedResourceRetired` |
| `21516ae` | 5 | sample `gold_earned` / `trophy` / `old_key`, `battle.json` `trophies`, `EndBattleHandler`, sample rules; HTTP, parity, Couchbase tests |
| `3602a12` | 6 | PCR economy / iap / sample-game, module-authoring, consumer guide §19 (example compiled as a test), analytics guide |
| `0b3963b` | review r1 | M1 flag names written exactly (`'Retired' must be written 'retired'`), m2 `iap.json` grant of a `"ledger": false` resource refused, `ResourceReferences.IsUnledgered` |
| `03bd7ce` | review r1 | M2 client state filters (platform) + economy / IAP views; IAP results and section `iap` drop hidden grants; n2 parked reason `resource_retired` |
| `c75b05f` | review r1 | m3 `GrantUpTo` / `DebitUpTo` refuse a negative stored balance (checked arithmetic); n1 writer takes the definition |
| `980ae43` | review r1 | m1 sample rules refuse a retired `trophy` / `gold_earned`; n4 retired initializer grant (host `INTERNAL`, kit double `RESOURCE_RETIRED`) |
| (docs) | review r1 | M2(c)/(d), m1, m2, m4, n3: consumer guide §19, PCR economy / iap / sample-game / platform, module-authoring, this draft, `tasks.md` T080+ |
| `21836b0` | review r2 | m1 client state filters created and checked at startup (unknown id, wrong state type, throwing factory); a failing filter stays scoped to its aggregate; `IClientStateFilter.StateType` |
| `31bd07b` | review r2 | m1 a failed config phase skips creating the filters (a throwing host catalog registration keeps its single line) |
| `0a38c1e` | review r2 | n2 `iap.proto` parked `reason` comment names `resource_retired`; SDK `Iap.cs` regenerated (doc comment only) |
| (docs) | review r2 | m1, n1, n3: consumer guide §19.1, PCR platform / economy / iap, module-authoring, this draft, `tasks.md` T094+ |

Deviations from the spec / tasks (each recorded in `tasks.md`):

- Pins (T002) are hex text fixtures (`economy-section-v080.*.hex`) instead of `.bin`: the golden harness compares text.
- `ConfigJson.OptionalBoolean` is the only Core change (FR-002 named it); no platform aggregate, runner or `CommandContext` file was
  touched.
- The sample's `gold_earned` counts every granted `gold` line of a won battle, rewards **and** drops (FR-050 says "each gold reward";
  the sample has no gold drop today, so the totals are the same).
- The sample battle handler tests are a new `EndBattleEconomyFlagsTests.cs` (the existing `BattleTests.cs` is HTTP-only); the HTTP
  scenarios (T051) live in `tests/GameServer.Gm.Tests/EconomyFlagsHttpTests.cs` because the GM client helpers are in that project
  (`GmTestHost.StartAsync` gained a `storeKind` parameter).
- The consumer guide section is **§19**, not §18: slice 025 already added §18 ("Stores and analytics for jobs"). 026's section
  became §20 at its merge (`ccdb850`).
- Couchbase V-CB21 compares JSON-equal + length instead of exact text (Couchbase reorders object keys on its side).
- `docs/guides/analytics.md` (not in the T063 list) said every resource change has a ledger record and the ledger sums to the balance;
  both now name `"ledger": false` resources as the exception.

## Resource flags (FR-001..FR-005)

- `resources.json` rows take optional booleans `clientVisible` (default `true`), `ledger` (default `true`), `retired` (default
  `false`); in code `new ResourceDefinition(id, kind, max, name) { ClientVisible = false, Ledger = false, Retired = true }` (init-only;
  the positional constructor is unchanged). Any combination is valid; absent flags keep today's meaning.
- Flag names are exact: a flag written in another case (`"Retired"`) → `… row {n}: 'Retired' must be written 'retired'. Fix: rename it
  'retired' (FG-056).` (review r1 M1; the catalog reads names case-insensitively, the config rules and `ResourceReferences` do not).
- Rule `economy.resources`: a non-boolean value (`null` included) → `[module economy] config resources.json row {n}: '{flag}' must be a
  boolean, found {kind}. Fix: write true or false (FG-017).` (`FG-056` for `retired`).
- `ResourceReferences.IsRetired(id)`; `CheckLine(…, retiredFix)` adds `resource '{id}' is retired in resources.json. Fix: {retiredFix}.`
  for grant lines (the unknown-resource line wins). `ConfigJson.OptionalBoolean(owner, property, at, problems, fix?) → bool?`.

## Hidden resources (FR-010..FR-018)

- `WalletState.HiddenBalances` / `InventoryState.HiddenItems` (nullable, null when empty) hold the `clientVisible: false` resources;
  compact storage writes no null member, so accounts without hidden resources store the `v0.8.0` state bytes (pins T002, Couchbase
  V-CB21); the document differs only in `schemaVersion` (r3 close review M2).
- Schema version 2 (r3 close review M2, BC-13): `EconomyAggregates.SchemaVersion = 2`, upgrader 1 → 2 is the identity. Without the
  bump a `v0.8.0` pod (System.Text.Json ignores unknown members) loaded a 027 wallet as current and its next write erased
  `hiddenBalances` silently, past the `AGGREGATE_VERSION_AHEAD` guard; now it answers `AGGREGATE_VERSION_AHEAD`. 026 write-back stores
  old documents at version 2 lazily; `--upgrade-aggregates wallet,inventory` does the rest. With version 2 a `SplitFrom` of `wallet`
  / `inventory` at `sourceSchemaVersion: 1` would pass the split rules and copy the hidden members into a target no client state
  filter covers: a split from any source with a client state filter is refused at startup in every host mode (PCR platform §6,
  consumer guide §20.2).
- Read with `WalletState.BalanceOf` / `InventoryState.QuantityOf` / `EconomyOperations.Balance` (both members, checked).
- Every write through `EconomyOperations` places the changed resource by its flag and normalizes the aggregate: a key in the wrong
  member moves (merged, checked; an overflow throws naming the resource), an empty hidden member becomes null. No balance change, no
  ledger record; a state that needs no move is written as before. Keys not in the catalog never move.
- Wire: the mappers declare `Hidden(HiddenBalances)` / `Hidden(HiddenItems)`; no section, `updates`, replay, login or snapshot carries
  them; the section is still sent when only a hidden resource changed. Another player's query (020) gets the state without the hidden
  member; the player's own query and the GM player view see it. The exported wire catalog lists `hiddenMembers` for both sections.
- Client state filters (review r1 M2): the economy registers `AddClientStateFilter<WalletState>` / `<InventoryState>`
  (`EconomyClientViews`), which drop every key the catalog marks hidden, whatever member holds it, and the hidden member. The platform
  applies them before every wire mapper (a `ReplaceWireMapper` override included) and to another player's state in a query, so a
  `clientVisible` flip takes effect on the wire at the next start, before the key moves. Stored bytes and goldens are unchanged; the
  mapper API, the 020 hidden-member checks and the export are unchanged. IAP: `iap.purchase` (`granted`, `parked`) and
  `iap.deliver_parked` results and section `iap` (filter `<IapState>`, `IapClientViews`) leave out hidden grants; stored parked
  entries keep them. `cheat.grant` (Development/Test only) still returns the hidden `BalanceAfter` (kept, documented).
- Client state filters (review r2 m1): created and checked at startup, after the config phase, on hosts that map the player API. A
  filter of an id that is not a client-visible aggregate, of another state type than the aggregate's, or whose factory throws stops
  the host with one `[aggregate {id}] … Fix: …` line each (no line when the config or catalog it needs is unavailable: already
  reported). A failing filter can no longer fail other aggregates' sections or queries.

## Unledgered resources and clamped operations (FR-020..FR-024)

- `"ledger": false` → no `ledger` analytics record from any economy write (game commands, GM `economy.adjust` — the audit stays —,
  `cheat.grant`, IAP, initializers).
- `EconomyOperations.GrantUpTo` (grants `min(quantity, maxQuantity - balance)`) and `DebitUpTo` (debits `min(quantity, balance)`)
  return `EconomyChange(Error, Applied, BalanceAfter)`; applying 0 writes nothing and no ledger record; errors (nothing written):
  `INVALID_QUANTITY`, `UNKNOWN_ITEM`, `RESOURCE_RETIRED` (grant). A negative stored balance (hand-edited data) throws
  `InvalidOperationException("negative stored balance of '{id}' …")` → `INTERNAL`, nothing committed (review r1 m3; checked arithmetic).
- The `maxQuantity` check applies to positive deltas only: a balance above a lowered cap can be spent down. The floor stays 0.
- Lifetime counter recipe: same kind as what it counts, `"ledger": false` (+ `"clientVisible": false` when hidden), `GrantUpTo` right
  after the counted grant, in the same command; classification stays game code. A counter is never retired while code counts into it
  (the count would be refused with `RESOURCE_RETIRED`): delete the `GrantUpTo` call first (review r1 m1; the sample rules enforce it
  for `gold_earned` and `trophy`).
- Paid goods keep their ledger: an `iap.json` grant of a `"ledger": false` resource fails the start (`… has "ledger": false in
  resources.json, and a paid grant keeps its ledger record. Fix: grant a resource that keeps its ledger, or remove "ledger": false
  (ECO-06, IAP-01, FG-049).`, review r1 m2); a self-granting resolver is told to grant only ledgered resources for paid goods (docs).

## Retired resources (FR-030..FR-035, FR-040..FR-046)

- `EconomyErrors.ResourceRetired` = 11006 `RESOURCE_RETIRED` (HTTP 200, not retryable): `Grant`, `GrantUpTo`, `cheat.grant`, GM
  `economy.adjust` with a positive delta; `Fits` → false. Debits, `Balance`, GM negative deltas work. Nothing removes balances
  automatically.
- IAP: `iap.products` rule line for a retired grant (`… (ECO-07, IAP-01, FG-056)`); the read-only resolver's output with a retired
  resource → the existing `INTERNAL` path (`the retired resource '{id}'`); `iap.deliver_parked` keeps an entry granting a retired
  resource and calls `IIapReporter.ParkedResourceRetired` (empty default body) → Warning `iap.deliver_parked kept parked purchase
  {ParkedId} of player {PlayerId}: resource '{Resource}' is retired in resources.json. Fix: support un-retires it to deliver, or
  refunds and discards it (GM iap.discard_parked) (PCR iap).`; an `iap.json` purchase of a retired grant (rule bypassed) parks with
  `reason` = `resource_retired` (`IapState.RetiredResourceReason`, review r1 n2; over-cap entries keep `quantity_limit`).
- GM `economy.resource_options` labels gain ` (hidden)` / ` (retired)` / ` (hidden, retired)`.
- Lifecycle: mark retired → convert / remove balances (game command or GM) → delete the row; a stray balance of a deleted row:
  re-add it retired with the same `clientVisible`, then debit.

## Sample game (FR-050, FR-051)

`samples/SampleHost/config/base/resources.json` gains `gold_earned` (hidden, unledgered, cap 10^15), `trophy` (cap 1 000 000) and
`old_key` (item, retired); `battle.json` gains `"trophies": {"win": 30, "loss": 20}`. `battle.end`: a win counts gold into
`gold_earned` and grants trophies (both `GrantUpTo`), a loss takes trophies with `DebitUpTo` (at 0: no `wallet` write). Rules:
`sample.battle` checks `trophies` and refuses retired rewards/drops, `sample.shop` refuses a retired grant (a retired price is fine),
`sample.account` refuses a retired gold; review r1 m1: `sample.battle` also refuses a retired `trophy` when `trophies.win` > 0 and a
retired `gold_earned`. The SampleHost config version changes; `tests/Shared/config` is unchanged.

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| 027/BC-1 | A `clientVisible: false` resource is stored in `HiddenBalances` / `HiddenItems`, not `Balances` / `Items` | code reading `Balances[id]` / `Items[id]` of a resource it hides | the value reads 0 / absent | read `BalanceOf` / `QuantityOf` or `EconomyOperations.Balance` |
| 027/BC-2 | Every economy write normalizes the aggregate | code writing `wallet` / `inventory` outside `EconomyOperations` and relying on where a key sits | a key moves at the next economy write | write only through `EconomyOperations` (ECO-01) |
| 027/BC-3 | A debit is no longer refused for `maxQuantity` | tests asserting `QUANTITY_LIMIT_EXCEEDED` on a debit above a lowered cap | the debit succeeds | expect success |
| 027/BC-4 | `ResourceReferences.CheckLine` gains a last optional parameter `retiredFix` | binaries compiled against `v0.8.0` calling it without recompiling | `MissingMethodException` | recompile (source compatible) |
| 027/BC-5 | New code `RESOURCE_RETIRED` (11006) on grant paths of a retired resource | clients and GM tools switching on economy codes | an unknown business code | handle like `UNKNOWN_ITEM` (not retryable) |
| 027/BC-6 | A non-boolean `clientVisible` / `ledger` / `retired` in `resources.json` fails the start (was ignored) | configs using those names with other meanings | one `[module economy] config resources.json row …` line, exit 1 | write booleans |
| 027/BC-7 | `economy.resource_options` labels gain ` (hidden)` / ` (retired)` | GM tools matching labels | label mismatch | match `value` (the id) |
| 027/BC-8 | The exported wire catalog lists `hiddenMembers` for `wallet` and `inventory` | snapshot tests of the export | snapshot diff | refresh the snapshot |
| 027/BC-9 | A flag written in another case (`"Retired"`, `"ClientVisible"`) fails the start (the catalog read it, the rules did not) | configs with such names | `… row {n}: 'Retired' must be written 'retired'`, exit 1 | write the exact name |
| 027/BC-10 | An `iap.json` grant of a `"ledger": false` resource fails the start | configs selling an unledgered resource | `[module iap] config iap.json at … has "ledger": false …`, exit 1 | sell a ledgered resource |
| 027/BC-11 | `iap.purchase` / `iap.deliver_parked` results and section `iap` leave out grants of hidden resources | clients or tests reading those grants | the grant is absent | read the wallet / inventory server-side; show nothing for hidden resources |
| 027/BC-12 | `QueryRunner` constructor gains a `ClientStateFilters` parameter | code constructing `QueryRunner` by hand (DI builds it) | compile error | resolve it from DI, or pass `ClientStateFilters.None` |
| 027/BC-13 | `wallet` / `inventory` are stored at `schemaVersion: 2` (identity upgrader 1 → 2; r3 close review M2) | rolling deploys and rollbacks between `v0.8.0` and `v0.8.1`; tests pinning a wallet / inventory document's `schemaVersion` or a receipt's `schemaVersions` | a `v0.8.0` instance answers `AGGREGATE_VERSION_AHEAD` (503, retried) for a version 2 document; pins read 2 | deploy every instance before serving (consumer guide §20.1), never roll back to `v0.8.0` once `v0.8.1` served; update pins to 2 |
| 027/BC-14 | The player receipt lookup `GET /api/v1/player/receipts/{id}` leaves `OutboxEntryView.payload_json` empty (r3 close review M1) | clients reading outbox payloads from the player receipt (the Unity SDK never does) | `payload_json` is `""` (entry id and kind still sent) | read payloads from the GM receipt view (`GET /gm/v1/receipts/{id}`) |

Additive (no break): `ResourceDefinition.ClientVisible` / `Ledger` / `Retired`, `ConfigJson.OptionalBoolean`,
`ResourceReferences.IsRetired`, `WalletState.HiddenBalances` / `BalanceOf`, `InventoryState.HiddenItems` / `QuantityOf`,
`EconomyOperations.GrantUpTo` / `DebitUpTo`, `EconomyChange`, `EconomyErrors.ResourceRetired`, `IIapReporter.ParkedResourceRetired`
(empty default body); test seam `GmTestHost.StartAsync(storeKind:)` (tests only). Review r1: `IClientStateFilter` (`StateType` since
review r2),
`ClientStateFilter<TState>`, `ClientStateFilters` (`None`), `AddClientStateFilter<TState>`, `AggregateWireMapperRegistry(mappers,
filters)`, `EconomyClientViews`, `IapClientViews`, `ResourceReferences.IsUnledgered`, `IapState.RetiredResourceReason` (new parked
`reason` value `resource_retired`, additive on the wire: the field is a string).

## Dead Gate (zh-pvp) migration checklist — after the `v0.8.1` tag

Read against `deadgate-server` `ba381cc` (no edit there). zh-pvp resets its databases at the bump, so no data migration.

1. **FG-049** `src/ZhPvp.Host/config/base/resources.json:15-20`: add `"ledger": false` to `CASH_EARNED`. Keep `clientVisible` at its
   default `true` while the profile UI reads it from the `wallet` section; set `false` only if the client gets it elsewhere — then
   tests read `BalanceOf` / `HiddenBalances`.
2. **FG-049** `src/ZhPvp.Game/Rules/GameCash.cs:132-146`: `CountEarned` becomes `EconomyOperations.GrantUpTo(context, resources,
   GameResources.CashEarned, quantity, source)` (throw `InvalidOperationException` on a non-null `Error`, like the missing-row case
   `:102-103`; the cap lookup goes); delete the FRAMEWORK-GAP markers `:45`, `:134` and the "bypasses ECO-01" sentence `:32-37`;
   `Grant` (`:81-106`) and `Credit` (`:115-125`) keep the classification.
3. **FG-049** `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Cash.cs`: `:40` drop `GameCash` from `EconomyStateReaders`;
   `:63-71` invert the second assertion (CASH_EARNED is credited through `EconomyOperations.GrantUpTo` in `GameCash` only); `:73-83`
   becomes `Economy_aggregates_are_never_written_directly` (`DirectEconomyAggregateWrite` matches no file).
   `src/ZhPvp.Game/Catalog/GameResources.cs:9-15` doc: "an unledgered wallet currency credited by `GameCash` through
   `EconomyOperations.GrantUpTo`".
4. **FG-049 (optional)** `src/ZhPvp.Game/Catalog/GameConfigDeclarations.cs:55-70` rule `zhpvp.resources`: CASH_EARNED must have
   `ledger: false`, CASH and GOLD `ledger: true` (`ResourceDefinition.Ledger` on the catalog row).
5. **FG-017** `src/ZhPvp.Game/GameModuleDefinition.cs:20-21`: remove the FRAMEWORK-GAP marker (visibility and floor are in the economy;
   trophies, guns and chests stay game state audited by `GameAudit`). Trophies (`src/ZhPvp.Game/Battle/EndBattleHandler.cs:201-243`)
   need no change.
6. **FG-056** `docs/KNOWN_LIMITATIONS.md:20`, `docs/COMMANDS.md:543-553`: the voucher rows go with the DB reset; future removals use
   `"retired": true` then GM `economy.adjust` (negative delta) or a game command, then delete the row. Test
   `tests/ZhPvp.Tests/Game/StoreIapPurchaseHttpTests.cs:165` can stay (unknown keys are still harmless) or go with the vouchers.
7. **Other uses.** A game config rule that checks a grant line passes `retiredFix` to `ResourceReferences.CheckLine`; a client or
   GM tool that switches on economy codes handles `RESOURCE_RETIRED`; tests that pin `economy.resource_options` labels or the wire
   catalog export refresh them (BC-7, BC-8).
8. **BC-13 (schema 2)** nothing in the game hard-codes the `wallet` / `inventory` schemaVersion at `ba381cc` (grep `schemaVersion`,
   `pa_wallet`, `pa_inventory`, `WalletDescriptor`, `InventoryDescriptor` in `src/` and `tests/`). The only stored-document helper,
   `tests/ZhPvp.Tests/Game/StoreIapPurchaseHttpTests.cs:184-189` (`PutInventoryAsync`), builds the envelope with
   `AggregateDocumentSerializer.BuildDocument` from the descriptor, so it writes version 2 by itself (its instance call becomes the
   static one anyway, 019/BC-7). After the DB reset every document
   is written at version 2; do not roll a pod back to `v0.8.0` once `v0.8.1` served (it answers `AGGREGATE_VERSION_AHEAD`).
9. **BC-14 (receipt payload)** the server repo reads no `ReceiptView.Outbox` / `PayloadJson` at `ba381cc`; check the Unity client
   (outside this repo) for `OutboxEntryView.PayloadJson` reads — the value is now empty.
10. **Friction log.** FG-049, FG-017, FG-056 → `fixed-in-v0.8.1` → `workaround-removed` after items 1–6.

## Decisions taken without the owner ([DEFAULT])

- Hidden resources live in a second, hidden state member; wire, proto and SDK unchanged.
- A visibility flip moves the key at the next economy write of that aggregate (whole-aggregate normalization), not eagerly.
- Lifetime counters = `ledger: false` resource + `GrantUpTo` called by the game; no automatic or declarative counter, no "on credit"
  hook.
- Floor stays 0; clamping is per call (`GrantUpTo` / `DebitUpTo`); no `minQuantity`, no per-resource clamp mode.
- A debit is never refused for `maxQuantity`.
- Retired: new code `RESOURCE_RETIRED` 11006 (not `UNKNOWN_ITEM`); debits allowed; visibility and ledger unchanged.
- No automatic removal of unknown or retired balances.
- Any flag combination is valid; no startup warning for `ledger: false`; `null` for a flag is reported like a wrong kind.
- A clamped call that applies 0 writes nothing and no ledger record; `ledger` v1 gets no new field.
- `updates` unchanged: a write of only a hidden resource still sends the (unchanged) section.
- GM option labels gain ` (hidden)` / ` (retired)`.
- Parked entries with a retired grant are kept and reported (new reporter member, Warning each delivery).
- Sample: `gold_earned` counts gold rewards and drops; `trophies` without a `trophy` row has no cap and changes nothing.
- Review r1: hidden resources are removed from client payloads by a separate client state filter registration, not by a
  services-aware mapper overload (survives `ReplaceWireMapper`, created lazily, mapper API unchanged).
- Review r1 n2: a purchase whose grant is retired parks with reason `resource_retired` (FR-043 intent: park), not rejected.
- Review r1 m1: a counter must not be retired while counted; stop counting first (no "retired counter skips the count" mode).
- Review r1 M2(c): `cheat.grant` keeps returning the hidden `BalanceAfter` (Development/Test tool).
- Review r2 m1: client state filters are created at startup (no longer on the first payload); a filter of an unknown id, a wrong state
  type or a throwing factory stops the host instead of failing responses.
- **r3 close review M2 (round orchestrator, for the owner):** `wallet` / `inventory` bumped to `schemaVersion: 2` with identity
  upgraders 1 → 2 so `v0.8.0` pods refuse 027 documents with `AGGREGATE_VERSION_AHEAD` and 026 write-back rewrites them lazily
  (alternatives not taken: no bump, documenting "no rollback"; a new envelope flag). A split from a source with a client state filter
  is refused in every host mode (strict: also when the target has its own filter).
- r3 close review M1: the player receipt lookup keeps `OutboxEntryView` and its `payload_json` field (no proto / SDK change) and leaves
  it empty, rather than removing the field.

## Verification

- Baseline `c58e9f8`: in-memory 3 944 tests / 3 791 passed / 153 skipped / 0 failed; File the same.
- Final (T071, at `3602a12` + this draft): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 059 tests: in-memory
  3 904 passed / 155 skipped / 0 failed; File 3 904 / 155 / 0** (+115 tests over the baseline, +2 skipped = the Couchbase tests
  without Couchbase); no flaky rerun needed. `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99. SDK public API pin
  (`tests/GameServer.Client.Tests/TestData/sdk-public-api.txt`) unchanged and green. 016 / 024 golden receipts and read keys green
  unchanged; `EconomyStatePinTests` (T002) green unchanged.
- After review r1 (T093, code at `980ae43`): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 088 tests:
  in-memory 3 933 passed / 155 skipped / 0 failed; File 3 933 / 155 / 0** (+29 tests); T002 pins and goldens unchanged.
- After review r2 (T098, code at `31bd07b`): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 092 tests:
  in-memory 3 937 passed / 155 skipped / 0 failed; File 3 937 / 155 / 0** (+4 tests).

### VERIFY (T072; local Couchbase EE 7.6.13, `docs/guides/local-real-env-testing.md` §2)

| # | What | Command / procedure | Expected | Result |
| --- | --- | --- | --- | --- |
| V-CB20 | Hidden balance round trip and other-player strip on Couchbase | `CouchbaseEconomyTests.A_hidden_balance_round_trips_in_the_hidden_member_and_another_players_query_does_not_see_it` | stored state `{"balances":{"gold":12},"hiddenBalances":{"stat":10}}`; other player `hidden:null`, self `hidden:stat=10` | **pass** (2026-12-05, full serial run and rerun) |
| V-CB21 | An account without hidden resources stores the `v0.8.0` state | `CouchbaseEconomyTests.An_account_without_hidden_resources_stores_the_v080_bytes` | JSON-equal to `{"balances":{"gold":5,"gem":2}}` (pin T002), same length, no `hiddenBalances` | **pass** after a test fix: the first run asserted the exact text and failed because Couchbase hands the object back as `{"gem":2,"gold":5}` (its own key order; in-memory and File keep the writer's order, checked). The serializer bytes are pinned by T002; the test now compares JSON-equal + length |
| V-CB22 | Couchbase integration project, serial (incl. `CouchbaseStoreConformanceTests`, `SampleHostFlavorTests`) | `dotnet test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none` | 0 failed | 191 tests: 185 passed / 4 skipped (TLS, Production TLS, 2 perf opt-ins) / 2 failed (1 h 00 min): V-CB21 (above, fixed) and `CouchbaseProvisioningTests.A_missing_collection_stops_the_host_and_only_an_administrative_provision_restores_it` — "the sample host did not exit in 120 s"; rerun alone: fails again, `provision: FAILED index ix_sessions_player_ref on sessions: UnambiguousTimeoutException: The query was timed out via the Token` (the out-of-process host's index creation timed out; node healthy, 76 indexes). 027 adds no collection, index or provisioning code: **open for the round gate** (environmental-looking, not resolved here) |
| V-CB23 | Storage footprint of the sample account | `StorageFootprintMeasurement.Sample_account_footprint` (same run) | passes; the sample account now holds `gold_earned` and `trophy` (won battles), so `pa_wallet` grows by those keys — an account without hidden resources is covered by V-CB21 | **pass** (assertions only). Review r1 n3, measured in-memory at baseline `c58e9f8` vs `980ae43`: 18 documents / 6 447 → 6 496 bytes, after receipt expiry 9 / 1 312 → 1 361; only `pa_wallet` differs (112 → 161, `gold_earned` + `trophy`), every other collection byte-identical |

## Known limitations and follow-ups

- Flip lag (storage only since review r1): after `clientVisible` changes, a key moves only at the next economy write of that aggregate;
  the client state filter keeps a newly hidden key off every payload meanwhile, but a newly **visible** key still sits in the hidden
  member and reaches the client only after that write. There is no eager migration.
- `QueryContextDouble` (TestKit) and `WireConformance` apply no client state filter; a game tests its filters over a host.
- No automatic cleanup: unknown and retired balances stay until a command or GM debits them.
- An account initializer that grants a retired resource makes account creation fail (`INTERNAL` at login); the sample rule catches it
  for `account.json`, a game's own initializer needs its own rule.
- Code that writes `wallet` / `inventory` with `context.Set` is not normalized (BC-2).
- A replay returns the stored result bytes: an `iap.purchase` / `iap.deliver_parked` result committed before a `clientVisible` flip can
  still name the now hidden grant for up to `ReplayWindowHours` (review r2 n1, documented).
- `clientVisible: false` hides the balance only; the resource row ships with GetConfig when `resources.json` is client-visible
  (review r2 n3, documented).
- The consumer guide's §19.4 `DebitUpTo` fragment is illustrative, not compiled (the §19.3 class and the §19.6 test are).

## Hand-off to round close (T074)

**`docs/releases/v0.8.1.md` — 027 section (proposal):**

> **Economy resources (slice 027).** Resources gain three optional flags in `resources.json`: `clientVisible` (hidden resources are
> kept in a hidden state member and never reach the client), `ledger` (no `ledger` analytics record), `retired` (no more grants,
> `RESOURCE_RETIRED` 11006; balances can still be debited). New `EconomyOperations.GrantUpTo` / `DebitUpTo` clamp at the cap / the
> balance; a debit is no longer refused above a lowered cap. Fixed: FG-049, FG-017 (visibility, floor), FG-056. Breaking: 027/BC-1..BC-12
> (read hidden balances with `BalanceOf` / `QuantityOf`; write only through `EconomyOperations`; new code 11006; GM labels; wire catalog
> `hiddenMembers`; flag names exact; no `"ledger": false` grant in `iap.json`; IAP results leave out hidden grants; `QueryRunner`
> constructor). zh-pvp: `CASH_EARNED` gets `"ledger": false` and `GameCash` credits it with `GrantUpTo` (items 1–8 above).

**Round summary row (`AgentMemories/features/improve-r3/00_summary.md`, proposal; not written by this slice to avoid merge conflicts):**

> | 027 economy (J) | FG-049, FG-017 visibility/floor, FG-056 | implemented on `027-economy` (7 commits + 5 review r1), review r1 fixed | BC-1..BC-12; consumer guide §19; Couchbase V-CB20..23 |
