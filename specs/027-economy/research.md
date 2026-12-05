# Research: 027 economy

Read on `improve-r3` @ `c4d5824` (tag `v0.8.0`, 2026-12-05). Paths are relative to the framework root; the economy business project
is `src/GameServer.Modules.Economy/` (`eco/`), its adapter project `src/GameServer.Modules.Economy.Adapters/` (`ecoa/`), the IAP
business project `src/GameServer.Modules.Iap/` (`iap/`). Game repository `D:\mpsworkspace\deadgate-server` read at `ba381cc`
(read-only): friction log `docs/framework-feedback/FRICTION_LOG.md` FG-017 (l. 429), FG-049 (l. 877), FG-052 (l. 919, for the
"ledger is a sink" note), FG-056 (l. 975). Round input: `AgentMemories/features/improve-r3/00_summary.md` (slice 027 = "J" = FG-049 +
FG-017 visibility/floor, plus FG-056); history note `AgentMemories/features/improve-r2/00_summary.md:50` ("FG-052 ↔ J: once the
ledger is a sink, FG-049's 'resource without ledger' becomes a per-resource sink switch").

Slices 025 (store/analytics) and 026 (aggregate evolution) are specified in parallel and land before 027; 028 (identity) after. Line
numbers below are `v0.8.0`; the implementer re-reads them after 025/026 are merged (R12).

## R1 — The economy module today

| # | Place | File:line | Fact |
| --- | --- | --- | --- |
| 1 | Wallet state | `eco/EconomyModel.cs:8-11` | `WalletState.Balances : IReadOnlyDictionary<string,long>` (initializer = empty ordinal dictionary); nothing else |
| 2 | Inventory state | `eco/EconomyModel.cs:14-17` | `InventoryState.Items`, same shape |
| 3 | Resource definition | `eco/EconomyModel.cs:26` | positional `ResourceDefinition(Id, Kind, MaxQuantity, DisplayName)`; no visibility, floor, ledger or retired flag (FG-017, FG-056) |
| 4 | Catalog | `eco/EconomyModel.cs:29-48` | `ResourceCatalog.Load` = `config.GetFile<ResourcesFile>("resources.json")` (platform JSON options: Web defaults → case-insensitive property names); `Find`, `All` |
| 5 | Error codes | `eco/EconomyModel.cs:51-60` | 11001..11005; range 11000–11099; 11006 free (grep `11006` in `src/`, `docs/`: none) |
| 6 | Aggregate descriptors | `eco/EconomyModel.cs:68-73` | `wallet`, `inventory`: schema 1, client-visible, `StateFormat.Compact` |
| 7 | Resource → aggregate | `eco/EconomyModel.cs:80-90` (`For`), `:98-133` (`TouchesFor`) | slice 024 FR-055; currency → wallet, item → inventory |
| 8 | `LedgerSource` | `eco/EconomyModel.cs:137` | `(SourceType, ExternalReference, OrderId)` |
| 9 | Grant / Debit | `eco/EconomyOperations.cs:29-33` | quantity ≤ 0 → `INVALID_QUANTITY`, else `Apply(±quantity)` |
| 10 | Balance | `eco/EconomyOperations.cs:36-42` | reads `Balances` / `Items` by `For`; unknown → 0 |
| 11 | Fits | `eco/EconomyOperations.cs:84-115` | slice 023 FR-001; same `Next` rule; unknown resource → false |
| 12 | Apply | `eco/EconomyOperations.cs:117-144` | unknown → `UNKNOWN_ITEM` (`:120-123`); `Next` (`:125`); writes the aggregate (`:130-139`); **always** one `ledger` analytics event (`:141-142`) |
| 13 | Balance rule | `eco/EconomyOperations.cs:147-165` | checked add (overflow → `QUANTITY_LIMIT_EXCEEDED`), `next < 0` → `INSUFFICIENT_FUNDS` (`:159-162`, the fixed floor of FG-017), `next > MaxQuantity` → `QUANTITY_LIMIT_EXCEEDED` (`:164`) — **also on a debit**: a balance left above a lowered cap cannot be spent down in steps that end above the cap |
| 14 | Zero removal | `eco/EconomyOperations.cs:167-180` | a 0 balance removes the key (the only "cleanup" there is, FG-056) |
| 15 | Config rule | `eco/EconomyConfigRules.cs:15-44` | `economy.resources`: rows, unique id, kind, `maxQuantity ≥ 1`, `displayName`; "property lạ bị bỏ qua" (PCR economy) |
| 16 | Cross-file references | `eco/ResourceReferences.cs:12-102` | lenient read of well-formed rows; `TryGetMaxQuantity`, `CheckLine(line, quantityProperty, at, problems, capAtMaxQuantity, fix, unknownFix)` (`:70-98`) |
| 17 | Ledger event | `eco/EconomyAnalytics.cs:15` (`ledger` v1), `:21-32` (`Fields`), `:36-43` (`LedgerFields`) | one record per change; no per-resource switch |
| 18 | GM adjust | `eco/AdjustResourceHandler.cs:35-69` | Touches wallet+inventory, permission `resource.adjust`; Grant/Debit with `gm_adjust`; audit before/after (`:62-67`) |
| 19 | Cheat | `eco/EconomyModuleDefinition.cs:35-52` | `cheat.grant` (Dev) → `Grant(..., "cheat")` |
| 20 | Module descriptor | `eco/EconomyModuleDefinition.cs:13-27` | version `0.2.0`; config file + catalog declared (015) |
| 21 | GM routes | `eco/EconomyRoutes.cs:12-24`; `ecoa/EconomyModule.cs:33-53` | `economy.adjust`; `economy.resource_options` lists **every** catalog row, `value` = id, `label` = `displayName` (`:45-49`) |
| 22 | Wire mappers | `ecoa/EconomyModule.cs:65-76` | `AddAggregateWireMapper<WalletState, Wire.WalletState>` / `<InventoryState, …>`: the whole dictionary goes to the client; no `Hidden(...)` |
| 23 | Proto | `ecoa/Protos/economy.proto:9-17` | `map<string,int64> balances = 1`, `items = 1` |
| 24 | Ledger requirement | `ecoa/LedgerAnalytics.cs:19-35` | analytics must be active outside Development/Test |
| 25 | Unity SDK | `sdk/unity/com.gameserver.client/Runtime/Generated/Economy.cs`, `FrameworkSections.cs:18-37` | generated by WireGen from `economy.proto` (PCR unity-sdk l. 16, 161-218) |

## R2 — Where balances leave the server (FG-017 visibility)

| Path | File:line | What goes out |
| --- | --- | --- |
| Command `updates` (sections) | `src/GameServer.Platform/Commands/CommandRunner.cs:304-311` | every **written** client-visible aggregate, deserialized and mapped by its wire mapper |
| Login / snapshot sections | `src/GameServer.Platform/Aggregates/PlayerSnapshotReader.cs:51-60`, `:108-110`; `CommandRunner.cs:511` (replay) | same mapper |
| Query of another player (020) | `src/GameServer.Platform/Queries/QueryContext.cs:85` | stored JSON minus the mapper's **hidden members** (`HiddenStateStripper.Strip`, `src/GameServer.Platform/Aggregates/HiddenStateMembers.cs:39-56`), then deserialized for the handler |
| Hidden-member checks | `src/GameServer.Platform.Web/Catalog/WireCatalogRules.cs:189-205` | a hidden path must exist; when a query reads other players it must be strippable (nullable / initializer) |
| Mapper replacement | `src/GameServer.Platform.Web/Hosting/ExtensionRegistry.cs:44-76` | `ReplaceWireMapper` keeps the replaced mapper's hidden members (021 review r2 m1) |
| Wire catalog export | `src/GameServer.Platform.Web/Catalog/WireCatalogBuilder.cs:57`, `WireCatalogExport.cs:85-87` | `hiddenMembers` listed per section |
| GM player view | `src/GameServer.Modules.Gm.Adapters/GmPlayerEndpoints.cs:238-257` | the standard JSON of the whole state (staff, `player.read`) |
| Wire conformance (kit) | `WireConformance` (consumer guide §5.5; `tests/GameServer.Platform.Web.Tests/WireConformanceTests.cs`) | every non-hidden state member must reach the wire |

**Facts.** Hiding is **member-level** (C# member paths, collection elements transparent). A dictionary **key** cannot be hidden: the
stripper, the conformance check and the catalog know member paths only. A wire mapper is a `Func<TState, TWire>` instance registered in
`ConfigureServices(IServiceCollection, ModuleContext)` (`ecoa/EconomyModule.cs:55`); `ModuleContext` is `(GameId, EnvironmentId,
DeploymentEnvironment)` (`src/GameServer.Core/Modules/ModuleDescriptor.cs:136`): the mapper **cannot see `resources.json`** (no config,
no provider at registration; `AggregateWireMapperRegistry.cs:164-175` stores an instance).

**Options.**

| Option | Wire / SDK | Query of other players | GM | Cost |
| --- | --- | --- | --- | --- |
| A. Filter keys in the mapper by catalog | none | **not covered**: the stripper is member-level, a game query of another player's wallet would see hidden keys | full | new platform hook (mapper with provider access) + a key-level strip in `QueryContext` + kit conformance change |
| B. Hidden aggregate per game (today's advice) | none | covered | full | every game adds an aggregate, a Touch, and writes outside `EconomyOperations` (the FG-049 problem) |
| **C. Second state member for hidden resources** (`WalletState.HiddenBalances`, `InventoryState.HiddenItems`), declared `Hidden(...)` on the economy mappers; `EconomyOperations` places each resource by its catalog flag | **none** (proto, generated code, SDK unchanged) | **covered by 020 as is** | full (standard JSON shows both) | economy-local: placement on write, read of both members |

**Decision: C** (FR-010..FR-018). It reuses the 020/021 hidden-member machinery end to end (stripping for other-player queries, startup
checks, `ReplaceWireMapper` carry-over, catalog export, kit conformance) and needs no platform change. The members are **nullable and
null when empty** so compact storage (R9) writes nothing for an account without hidden resources (byte-identical documents, SC-006).

**Flip of `clientVisible` on a resource that players hold.** The placement is decided at write time. [DEFAULT] every economy write of an
aggregate **normalizes the whole aggregate** (each known key moved to the member its current flag names; no balance changes, no ledger
line); until the next economy write of that aggregate the old placement stays — a resource turned hidden stays on the wire for players
whose wallet is not written. Reads (`BalanceOf`, `EconomyOperations.Balance`) look in both members, so a flip never loses a balance.
Rejected: an eager migration (no hook runs when an aggregate is loaded; 026's lazy write-back is for schema upgrades and would turn every
read into a write for this).

**Risk.** A game that reads `WalletState.Balances` directly finds nothing for a hidden resource → new helpers `WalletState.BalanceOf` /
`InventoryState.QuantityOf` (FR-012) and BC-1. zh-pvp reads `Balances` directly in `src/ZhPvp.Game.Adapters/Account/CloudSummaryReader.cs:56-60`
(CASH, GOLD: visible, unaffected).

## R3 — FG-049: lifetime counter without a direct `wallet` write

**Game facts (`ba381cc`).** `src/ZhPvp.Game/Rules/GameCash.cs`: `Classification` (`:56-72`, 14 source types, Earned / Excluded, an
unclassified source throws `:85-90`), `Grant` (`:81-106`: CASH through `EconomyOperations.Grant`, then `CountEarned`), `Credit`
(`:115-125`), `CountEarned` (`:132-146`: reads `wallet`, adds `min(quantity, cap - current)` to `Balances["CASH_EARNED"]`, `Set`
**outside `EconomyOperations`**, no ledger line; FRAMEWORK-GAP markers `:45`, `:134`). Config `src/ZhPvp.Host/config/base/resources.json:15-20`
(`CASH_EARNED`, currency, max 10^15). Repository tests `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Cash.cs:63-71`
(`Cash_earned_is_only_credited_by_GameCash`: "never through EconomyOperations") and `:73-83`
(`Economy_aggregates_are_written_directly_only_by_GameCash`, `EconomyStateReaders` `:40`). The brief's "rule 6 in `CashPackTableChecks.cs`"
is at `ba381cc` in `src/ZhPvp.Game/Catalog/ShopIapTableChecks.cs:117-119` and `:253` (CASH / CASH_EARNED never sold or granted by
`iap.json`); `ShopOfferTableChecks.cs:71-73` refuses CASH_EARNED in offers.

What the counter needs: (1) no ledger record, (2) written through `EconomyOperations` (ECO-01), (3) clamped at its cap instead of
failing the real grant, (4) the game's classification of sources (code, fail-fast on an unclassified source), (5) optionally hidden.

**Options.**

| Option | Game change | Framework surface | Keeps (4) in code | Notes |
| --- | --- | --- | --- | --- |
| A. Automatic `LifetimeCredited[resource]` for every resource, filtered by source groups in `resources.json` | delete `CountEarned` + classification | new state member on every account, source-group config, rule | no (config) | storage on every account (019 footprint work), sourceType strings become config contract |
| B. "On credit" hook (`IEconomyCreditObserver`) | hook implementation | new extension point inside `Apply`, scope (Touches) problems when the hook writes another aggregate | yes | hidden side effects inside a framework operation |
| C. Declarative counter row (`"counts": {"resource": "CASH", "sources": [...]}`) applied by `Apply` | delete `CountEarned` | config schema + rule + same-aggregate rule | no | loses the fail-fast on an unclassified source; a config edit can silently change a statistic |
| **D. Per-resource `ledger: false` + clamped grant `EconomyOperations.GrantUpTo`** | `CountEarned` body = one `GrantUpTo` call; row gets `"ledger": false` | one flag, one operation pair | **yes** | the minimum the friction log names, plus the clamp the game needs |

**Decision: D** [DEFAULT] (FR-020..FR-022). It is the "per-resource sink switch" foreseen at FG-052 (r2 summary l. 50): the ledger is an
analytics event, so `ledger: false` simply skips the event for that resource. The game keeps its classification (an owner rule with
nuance, e.g. a cheat's overflow cash is Excluded) in code and deletes its only direct wallet write. A/B/C are recorded as rejected; the
owner may override (would become a later slice, not 027).

## R4 — FG-017: per-resource floor / clamp; the "ledger line for non-resource changes" helper

**Facts.** The floor is 0 for every resource (`EconomyOperations.cs:159-162`). The friction log's example (trophies clamped at 0 on a
defeat) is, at `ba381cc`, **not an economy resource**: trophies are a per-chapter field of `progress` (`src/ZhPvp.Game/Battle/EndBattleHandler.cs:203-243`).
A game that does keep a clamped currency must today call `Balance` then `Debit(min(...))`.

**Options.** (a) `minQuantity` per resource (negative balances or a positive floor), (b) a per-resource debit mode `clamp`, (c) a
per-call clamped operation.

**Decision: (c)** [DEFAULT] — `EconomyOperations.DebitUpTo` / `GrantUpTo` (FR-021). (b) would make **every** debit of that resource clamp,
including a price payment (a purchase would succeed for less than its price) and GM adjustments; the caller is the only one that knows
whether a shortfall is a refusal (price) or a clamp (penalty). (a) has no use case in either game (no negative balances; a positive floor
contradicts "0 is not stored"). The floor stays 0; `minQuantity` is not added (owner may override).

**Debit above a lowered cap** (row 13): a debit is refused with `QUANTITY_LIMIT_EXCEEDED` when the balance is above a lowered
`maxQuantity` and the result stays above it. A debit never adds value, so the cap check applies to positive deltas only [DEFAULT, FR-024,
BC-3]. This is the FG-056 family (a config change leaves balances the economy can no longer handle).

**Audit helper for non-resource changes.** Out of scope: since DG-396 (2026-12-04) the game records its audit as its own analytics events
(`GameAudit.Record` = `ctx.AddAnalyticsEvent(audit_<group>, …)`, FG-017 row "Workaround", friction log l. 437), which is the framework's
general mechanism (`ICommandContext.AddAnalyticsEvent`, slice 019/012). A framework helper would wrap one call and fix a schema the game
already owns; GM reads none of these (019 removed the GM ledger reader). The game removes its marker
`src/ZhPvp.Game/GameModuleDefinition.cs:20-21` at the bump (spec "zh-pvp upgrade items").

## R5 — FG-056: removing a resource from `resources.json`

**Facts.** A key not in the catalog: `Grant`/`Debit` → `UNKNOWN_ITEM` (`EconomyOperations.cs:120-123`), GM `economy.adjust` the same
(`AdjustResourceHandler.cs:53-54`), `Balance` → 0 (`:41`), the key stays in the state and in the section forever. `iap.deliver_parked`
keeps an entry with an unknown resource and reports it (`iap/IapParkedHandlers.cs:48-53`, `IIapReporter.ParkedResourceUnknown`
`iap/IIapReporter.cs:20`, Warning `src/GameServer.Modules.Iap.Adapters/IapDiagnostics.cs:72-78`). zh-pvp hit it with the four
`CASH_PACK_*` vouchers (DG-392; `docs/KNOWN_LIMITATIONS.md:20`, `docs/COMMANDS.md:543-553`, test
`tests/ZhPvp.Tests/Game/StoreIapPurchaseHttpTests.cs:165`); owner decision DG-392 Q7: **no automatic conversion**.

**Options.** (a) `retired: true` row: no grant, debit allowed, GM can remove; (b) drop unknown keys whenever the aggregate is written;
(c) both.

**Decision: (a)** [DEFAULT] (FR-030..FR-035). (b) destroys player value silently on an unrelated write, contradicts the owner's DG-392 Q7
stance and makes a typo in `resources.json` (a renamed id) wipe balances at the next write. With (a) the lifecycle is: mark the row
`retired: true` → the game converts or support removes balances (GM `economy.adjust` with a negative delta, a game command debiting it)
→ delete the row later. A deleted row's stray balance is cleaned by re-adding the row with `retired: true`. New error code
`RESOURCE_RETIRED` (11006) [DEFAULT] rather than `UNKNOWN_ITEM`, so a client / GM sees why. Retired does not change visibility [DEFAULT]
(orthogonal flags; an author who wants it off the client sets `clientVisible: false` too, which normalizes it into the hidden member at the
next write).

## R6 — Config rules and cross-file references

- `economy.resources` (`eco/EconomyConfigRules.cs:17-44`) gains optional booleans `clientVisible`, `ledger`, `retired`. `ConfigJson`
  (`src/GameServer.Core/Config/ConfigJson.cs`) has no boolean helper (`:17-64`: object, array, string, integer) → new public
  `ConfigJson.OptionalBoolean` (Core, used by the economy rule; the sample game may use it). A non-boolean value would otherwise make the
  catalog load throw at startup without a row/fix line.
- Property names: the rule reads exact camelCase (`TryGetProperty`), the catalog reads case-insensitively (row 4). Same as today for
  `maxQuantity`; documented, not changed.
- `ResourceReferences` (`eco/ResourceReferences.cs`) is the cross-file view used by `iap.json` (`iap/IapConfigRules.cs:33`, `:74`, `:80`,
  `:95`) and the sample (`samples/SampleGame/SampleGame/SampleGameConfigRules.cs:51`, `:123`, `:190-192`, `:251`, `:268`, `:274`). It gains
  `IsRetired(id)` and `CheckLine(..., string? retiredFix = null)`: a **grant** line naming a retired resource is an error when the caller
  passes `retiredFix`; a **price** line (debit) is not.
- `iap.json` grants of a retired resource → startup error (FR-040).

## R7 — IAP grant paths (023 / 024)

| Path | File:line | Effect of 027 |
| --- | --- | --- |
| `iap.json` grants, fit check | `iap/IapPurchaseHandler.cs:155` (`Fits`), `:215-222` (`IapGrants.Apply` → `Grant`; a refusal after `Fits` = framework bug → `InvalidOperationException`) | `Fits` must say false for a retired resource (else `Apply` throws); config rule keeps retired grants out of `iap.json` |
| Read-only resolver output | `iap/IapGrantResolver.cs:128-160` (`Problem`: unknown resource, quantity, over cap) | a retired resource → `INTERNAL` like an unknown one (FR-041) |
| Parked delivery | `iap/IapParkedHandlers.cs:42-79` | an entry with a retired grant is kept and reported (new `ParkedResourceRetired`, default body) instead of being retried silently by `Fits` (FR-042) |
| Over-cap math | `iap/IapGrantLimits.cs:20-48` | unchanged |
| Self-granting resolver (024) | `iap/IapSelfGrantingResolver.cs`; sample `samples/SampleGame/SampleGame/StagePackResolver.cs` | the resolver calls `EconomyOperations`: it gets `RESOURCE_RETIRED` (HTTP 200) and may `Reject` with it (024 FR-026 allows 200 codes other than OK/ALREADY_GRANTED/PURCHASE_PARKED); zh-pvp's resolver credits CASH through `GameCash.Credit`, so CASH_EARNED counting is unchanged in behaviour |
| `ledger` source of IAP | `iap/IapPurchaseHandler.cs:95-96`, `:114` | unchanged; a `ledger: false` resource granted by IAP writes no ledger line (the `payment` record still exists) |

## R8 — GM

- `economy.adjust` (`eco/AdjustResourceHandler.cs`): hidden resources adjustable (staff); retired: positive delta → `RESOURCE_RETIRED`,
  negative allowed; `ledger: false`: no ledger line, the GM **audit** entry (before/after, `:62-67`) still records the staff action.
  Result shape unchanged.
- `economy.resource_options` (`ecoa/EconomyModule.cs:45-49`): still every row (a GM must reach hidden and retired resources); label
  suffixes ` (hidden)`, ` (retired)` [DEFAULT]. Tests: `tests/GameServer.Gm.Tests/GmOptionRoutesTests.cs`, `GmAdjustTests.cs`.
- GM player view (`GmPlayerEndpoints.cs:238-257`): shows `hiddenBalances` / `hiddenItems` (standard JSON of the state). No change.
- GM OpenAPI document: no body change (`AdjustResourceBody` unchanged) → snapshot `tests/GameServer.Platform.Web.Tests/GmOpenApiSnapshotTests.cs`
  unchanged.

## R9 — Compact storage, schema, footprint

`GameServerJson.CompactStorage` = `WhenWritingDefault` (`src/GameServer.Platform/GameServerJson.cs:29-40`; serializer choice
`src/GameServer.Platform/Aggregates/AggregateDocumentSerializer.cs:237`): null is not written, an empty non-null dictionary **is** written
(`{}`). The startup round trip (`src/GameServer.Platform/Aggregates/CompactStateRules.cs:32-80`) and the kit's `StorageConformance.Check`
(`src/GameServer.TestKit/StorageConformance.cs:18`) accept a nullable member whose default is null. Hence `HiddenBalances` /
`HiddenItems` are `IReadOnlyDictionary<string,long>?`, null when empty: an account with no hidden resource stores byte-identical
documents (pin T002). Absent member reads back null → no upgrader, schema stays 1 (zh-pvp resets its databases anyway, round decision).
`HiddenStateStripper.Unstrippable` accepts a nullable member (R2).

## R10 — Ledger analytics

`ledger` v1 fields unchanged (`eco/EconomyAnalytics.cs:36-43`); no new field [DEFAULT] (a clamped change records the **applied** delta;
a no-op clamp writes no record). `ledger: false` skips `AddAnalyticsEvent` for that resource only. `LegacyLedgerOutboxConsumer`
(`ecoa/LedgerAnalytics.cs:45-98`) unchanged. Slice 025 changes the analytics envelope (FG-064 a/b: operation/actor, skip defaults): if it
moves `actorId` out of `LedgerFields`, 027's ledger assertions follow 025 (R12).

## R11 — zh-pvp at `ba381cc` (what the game deletes or changes; read-only)

| Item | File:line | After 027 |
| --- | --- | --- |
| Direct wallet write | `src/ZhPvp.Game/Rules/GameCash.cs:132-146` (`CountEarned`), markers `:45`, `:134`, class doc `:25-46` | `EconomyOperations.GrantUpTo(context, resources, CASH_EARNED, quantity, source)`; markers removed |
| Counter row | `src/ZhPvp.Host/config/base/resources.json:15-20` | add `"ledger": false` (keep `clientVisible` default true while the profile UI reads it from the wallet section) |
| Resource rule | `src/ZhPvp.Game/Catalog/GameConfigDeclarations.cs:55-70`, `GameCatalog.cs:372-382` (`MissingWalletCurrencies`) | optional: CASH_EARNED must be `ledger: false` (reads `ResourceDefinition.Ledger`) |
| Repository tests | `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Cash.cs:40`, `:63-71`, `:73-83` | invert: CASH_EARNED credited only by `GameCash` **through** `EconomyOperations.GrantUpTo`; no file writes wallet/inventory directly; `GameCash` leaves `EconomyStateReaders` |
| Handler tests reading `Balances[CASH_EARNED]` | `tests/ZhPvp.Tests/Game/BattleHandlerTests.cs:184`, `:187`, `:268`; `BattleHttpTests.cs:282-284`; `ChestHandlerTests.cs:109`, `:273`; `FreeRewardHandlerTests.cs:55-56`; `CheatTutorialResetHandlerTests.cs:71`, `:307`; `GameCashTests.cs` | unchanged while CASH_EARNED stays visible; if the game hides it, read `HiddenBalances` / `BalanceOf` |
| FG-017 marker | `src/ZhPvp.Game/GameModuleDefinition.cs:20-21` | remove (visibility/floor delivered; audit = game analytics, R4) |
| FG-056 docs | `docs/KNOWN_LIMITATIONS.md:20`, `docs/COMMANDS.md:543-553` | point at `retired: true` for the next removal; the vouchers are gone with the DB reset |
| Trophies | `src/ZhPvp.Game/Battle/EndBattleHandler.cs:203-243` (progress field) | no change required (not an economy resource) |

## R12 — Cross-slice and constraints

- **025** (analytics envelope) may change `LedgerFields` / the envelope: 027 adds no field; ledger assertions in new tests follow the
  shape on the branch after 025 is merged.
- **026** (aggregate evolution, lazy upgrade write-back): not used. If 026 changes `PlayerAggregateDescriptor` construction or the
  compact check, the wallet/inventory descriptors follow it (no schema bump here).
- **028** (identity): no overlap.
- Constitution principle I (Touches ≤ 4) unaffected: no new aggregate, no new Touch. ECO-01 becomes enforceable in zh-pvp (no direct
  write left).
- Core API only in business projects (ARC-01): `ConfigJson.OptionalBoolean` is Core; nothing new in Platform.
- Wire contract (014): proto unchanged → generated SDK code unchanged; the exported catalog gains `hiddenMembers` for `wallet` and
  `inventory` (export snapshot tests, consumer fixture). SDK additive-only rule (C# 9 / netstandard2.1) is not exercised.
- Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File (`GAMESERVER_TEST_STORE=File`); Release build 0 warnings; Couchbase
  items run on the gate machine (local Couchbase EE 7.6.13 used at the 0.8.0 gate).
- `tests/Shared/config` is shared by many config-version pins; the sample features go to `samples/SampleHost/config` only, and new tests
  that need flags build their own config (`TestGameConfig`), so no shared pin moves.

## R13 — Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| A resource turned hidden stays on the wire until its aggregate is written again (R2 flip) | Med (a statistic leaks, no money) | normalization on every economy write; documented as "hide before players hold it, or accept the lag"; test pins the behaviour |
| `ledger: false` set on a money resource by mistake | High (no audit of money) | PCR + consumer guide warn; a game rule pins which ids may be unledgered (sample and zh-pvp item show it); no startup warning [DEFAULT] — a permanent warning for every legitimate counter would be ignored |
| An account initializer or a game reward grants a resource later retired | High (account creation fails → login `INTERNAL`) | doc "retire = no grant anywhere"; iap.json is checked at startup; game rules use `ResourceReferences.CheckLine(retiredFix)` for their own grant tables (sample shows it); kit test recipe |
| Code reading `Balances` directly misses hidden resources | Med | `BalanceOf` / `QuantityOf`; BC-1; zh-pvp reads only CASH/GOLD |
| Debit above a lowered cap now succeeds (BC-3) | Low (it was a refusal of a legitimate spend) | release note; test |
| 025/026 move the same files (`EconomyAnalytics`, compact check) | Med (rebase churn) | 027 implemented after both; Phase 0 re-baselines line numbers |
| Exported wire catalog changes (`hiddenMembers`) break a snapshot | Low | update the snapshot in the same task (T023) |
