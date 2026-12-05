# Feature Specification: Economy resource flags — hidden, unledgered, retired resources and clamped operations (slice 027)

**Feature Branch**: `improve-r3` (sequential slices 025 → 026 → **027** → 028 on one branch, from tag `v0.8.0` @ `c4d5824`)

**Created**: 2026-12-05

**Status**: Draft

**Input**: Improvement round 3 (`AgentMemories/features/improve-r3/00_summary.md`: slice 027 "J" = FG-049 + FG-017 visibility/floor, plus
FG-056; owner 2026-12-05: every outstanding friction item now, breaking changes acceptable, zh-pvp resets its databases at the bump,
target tag `v0.8.1`). Friction log `D:\mpsworkspace\deadgate-server\docs\framework-feedback\FRICTION_LOG.md` at `ba381cc` (read-only):
FG-049 (l. 877), FG-017 (l. 429; the audit part was done by 019 and DG-396), FG-056 (l. 975). Round-2 note
`AgentMemories/features/improve-r2/00_summary.md:50` (FG-052 ↔ J). Research with file:line against `v0.8.0`: `research.md`.

## Scope note (verified on `improve-r3` @ `c4d5824`, research 2026-12-05)

- `ResourceDefinition(Id, Kind, MaxQuantity, DisplayName)` (`src/GameServer.Modules.Economy/EconomyModel.cs:26`) has no visibility,
  ledger or lifecycle flag; the wallet and inventory wire mappers send the whole dictionary (`src/GameServer.Modules.Economy.Adapters/
  EconomyModule.cs:65-76`); every change writes one `ledger` analytics event (`EconomyOperations.cs:141-142`); the floor is 0 and the cap
  also refuses debits (`EconomyOperations.cs:147-165`).
- Hiding on the wire is member-level (020/021 `Hidden(...)`, stripped from other players' state in queries,
  `QueryContext.cs:85`); a wire mapper cannot read `resources.json` (research R2). So hidden resources live in their **own state
  member**, declared hidden — proto, generated code and the Unity SDK stay unchanged.
- zh-pvp writes `CASH_EARNED` straight into `wallet` outside `EconomyOperations` (`src/ZhPvp.Game/Rules/GameCash.cs:132-146`) because
  the economy has neither an unledgered credit nor a clamped one (research R3). After 027 that write is one `EconomyOperations.GrantUpTo`
  call on a `ledger: false` resource.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A game keeps a lifetime counter through the economy (Priority: P1) — FG-049

zh-pvp counts `lifetime_cash_earned` (CASH earned from battles, chests, store, IAP; not starting cash, refunds, cheats). It declares
`CASH_EARNED` with `"ledger": false` and credits it with `EconomyOperations.GrantUpTo` next to each counted CASH grant; it deletes its
direct `wallet` write.

**Acceptance Scenarios**:

1. **Given** a resource `{"id":"CASH_EARNED","kind":"currency","maxQuantity":1000000000000000,"displayName":"…","ledger":false}`,
   **When** a command calls `GrantUpTo(ctx, resources, "CASH_EARNED", 500, source)`, **Then** the balance grows by 500, the command's
   outbox holds **no** `ledger` record for `CASH_EARNED`, and the CASH grant of the same command still has its record (FR-020, FR-021).
2. **Given** the counter 10 below its `maxQuantity`, **When** `GrantUpTo(..., 500, ...)` runs, **Then** it answers `Applied = 10`,
   `Error = null`, the balance equals `maxQuantity`; **Given** the counter at `maxQuantity`, **Then** `Applied = 0` and the aggregate is
   not written by this call (FR-021).
3. **Given** zh-pvp after the upgrade, **When** its repository test scans the game sources, **Then** no file writes `wallet` or
   `inventory` state directly (SC-001).

### User Story 2 - Some resources never reach the client (Priority: P1) — FG-017 visibility

**Acceptance Scenarios**:

1. **Given** a resource with `"clientVisible": false`, **When** a command grants it, **Then** the stored `wallet` state holds it under
   `hiddenBalances` (not `balances`), the `wallet` section of the response (and of login, and of a replay) does not contain it, and
   `EconomyOperations.Balance` / `WalletState.BalanceOf` return it (FR-010..FR-014).
2. **Given** a game query that reads another player's `wallet` (`QueryTarget.AnyPlayer`), **Then** the handler sees
   `HiddenBalances == null`; the player's own query sees it (FR-015).
3. **Given** a GM with `player.read`, **When** they open the player, **Then** the view shows `hiddenBalances` (FR-016).
4. **Given** an account that holds no hidden resource, **Then** its stored `pa_wallet` / `pa_inventory` documents are byte-identical to
   `v0.8.0` except `schemaVersion` (2 since the r3 close review M2; compact storage leaves a null member out) (FR-018, SC-006).
5. **Given** a resource switched from visible to hidden in config while players hold it, **When** any economy operation next writes that
   player's `wallet`, **Then** the balance moves to `hiddenBalances` unchanged and no ledger record is written for the move (FR-013).

### User Story 3 - A penalty takes what is there, a price refuses (Priority: P2) — FG-017 floor

**Acceptance Scenarios**:

1. **Given** a balance of 3, **When** `DebitUpTo(ctx, resources, "trophy", 5, source)` runs, **Then** `Applied = 3`, the balance is 0,
   one `ledger` record with `delta = -3`, `balanceAfter = 0` (FR-021).
2. **Given** a balance of 0, **Then** `DebitUpTo` answers `Applied = 0`, nothing written, no record.
3. **Given** a balance of 3, **When** `Debit(…, 5, …)` runs, **Then** `INSUFFICIENT_FUNDS` as today (FR-023).
4. **Given** `maxQuantity` lowered from 100 to 10 while a player holds 50, **When** `Debit(…, 5, …)` runs, **Then** the balance is 45
   (no `QUANTITY_LIMIT_EXCEEDED`); `Grant(…, 1, …)` still answers `QUANTITY_LIMIT_EXCEEDED` (FR-024).

### User Story 4 - A resource is taken out of the game without stray balances (Priority: P2) — FG-056

**Acceptance Scenarios**:

1. **Given** a row with `"retired": true`, **When** any grant path runs (`Grant`, `GrantUpTo`, `cheat.grant`, GM `economy.adjust` with a
   positive delta, IAP), **Then** `RESOURCE_RETIRED` (11006) and nothing changes; `Fits` answers false (FR-030, FR-031).
2. **Given** a player holding 4 of a retired item, **When** a GM adjusts it by -4 (or a game command debits it), **Then** the balance is
   0 and the key is removed (FR-032).
3. **Given** `iap.json` granting a retired resource, **Then** the host does not start; the line names the product, the grant and the
   resource (FR-040).
4. **Given** a parked purchase whose grants name a resource retired after it was parked, **When** `iap.deliver_parked` runs, **Then** the
   entry is kept and a Warning names it (FR-042).

### User Story 5 - Authors and support see the flags (Priority: P3)

1. **Given** `resources.json` with `"clientVisible": "no"`, **Then** the start fails with `[module economy] config resources.json row
   {n}: 'clientVisible' must be a boolean, found string. Fix: write true or false (FG-017).` (FR-002).
2. **Given** the GM resource option list, **Then** a hidden resource is labelled `{displayName} (hidden)`, a retired one
   `{displayName} (retired)`, both `(hidden, retired)` (FR-045).

### Edge Cases

- A resource missing from the catalog (row deleted): unchanged — `UNKNOWN_ITEM`, its key stays where it is and is never moved by the
  normalization (FR-013, FR-033). The supported way out is to re-add the row with `retired: true` and debit it.
- A key present in both `balances` and `hiddenBalances` (cannot happen through `EconomyOperations`; possible after a hand edit):
  `BalanceOf` returns the checked sum; the next economy write of that aggregate merges them into the member the flag names; a sum past
  `long.MaxValue` makes the write throw `InvalidOperationException` (→ `INTERNAL`, nothing committed) naming the resource.
- `GrantUpTo` on a resource whose balance is already above a lowered cap: `Applied = 0`, no write.
- `GrantUpTo` / `DebitUpTo` with quantity ≤ 0: `INVALID_QUANTITY`; unknown resource: `UNKNOWN_ITEM`; `GrantUpTo` of a retired resource:
  `RESOURCE_RETIRED`. `DebitUpTo` of a retired resource works.
- A command whose only economy write is a hidden resource: the `wallet` section is still in `updates` (its payload equals the previous
  one) — no runner change [DEFAULT].
- `ledger: false` on a resource changed by GM: no ledger record; the GM audit entry (before/after) is written as today.
- An account initializer granting a retired resource: account creation fails (`INTERNAL`, login fails) — documented; the kit's
  initializer double (`CommandContextDouble`, `AccountCreationCheck.cs`) reproduces it; games check their own starting tables with `ResourceReferences.CheckLine(…, retiredFix)`.
- A retired resource that is also hidden: normalization keeps it hidden; retired alone does not hide (FR-034).
- The self-granting IAP resolver granting a retired resource gets `RESOURCE_RETIRED` from `EconomyOperations` and may `Reject` with it
  (HTTP 200, allowed by 024 FR-026): the purchase is not acknowledged.
- `ReplaceWireMapper` of `wallet` / `inventory` by a game: the hidden members are carried over (021 review r2 m1).
- Config property case: the rule checks `clientVisible` / `ledger` / `retired` exactly; the catalog reads names case-insensitively
  (same as `maxQuantity` today; documented).

## Requirements *(mandatory)*

### Resource definition and `resources.json` (FG-017, FG-049, FG-056)

- **FR-001** `ResourceDefinition` (`EconomyModel.cs:26`) keeps its positional parameters and gains init-only properties with XML doc:
  `bool ClientVisible { get; init; } = true;` `bool Ledger { get; init; } = true;` `bool Retired { get; init; }`. JSON names
  `clientVisible`, `ledger`, `retired` (absent = the defaults; existing `resources.json` files mean exactly what they meant). Existing
  `new ResourceDefinition(id, kind, max, name)` calls compile unchanged.
- **FR-002** Rule `economy.resources` (`EconomyConfigRules.cs:17-44`): each of the three properties, when present, must be a JSON
  boolean; else one line per property `'{name}' must be a boolean, found {kind}` with fix `write true or false (FG-017)` (`clientVisible`,
  `ledger`) / `(FG-056)` (`retired`). New public Core helper `ConfigJson.OptionalBoolean(JsonElement owner, string property,
  ConfigLocation at, ConfigProblems problems, string? fix = null) → bool?` (absent or null → null without a problem — null is
  reported like a wrong kind **[DEFAULT: null = wrong kind]**, consistent with `OptionalInteger`), in `src/GameServer.Core/Config/ConfigJson.cs`.
- **FR-003** No cross-flag rule: any combination is valid **[DEFAULT]** (a retired visible resource, an unledgered visible counter, a
  hidden ledgered resource). No startup warning for `ledger: false` **[DEFAULT]** (research R13).
- **FR-004** `ResourceReferences` (`ResourceReferences.cs`): new `public bool IsRetired(string resource)` (true only for a well-formed row
  with `"retired": true`); `CheckLine` gains a last optional parameter `string? retiredFix = null` — when non-null and the line's resource
  is retired, one error `resource '{id}' is retired in resources.json` with that fix. Price / debit lines pass nothing.
- **FR-005** Economy module descriptor version `0.3.0` (informational).

### Hidden resources (FG-017 visibility)

- **FR-010** State members (nullable, null when empty, XML doc "resources whose definition has `ClientVisible = false`; never sent to
  the client; null when there are none"): `WalletState.HiddenBalances : IReadOnlyDictionary<string,long>?`,
  `InventoryState.HiddenItems : IReadOnlyDictionary<string,long>?`. Ordinal comparers as `Balances` / `Items`.
- **FR-011** Placement: a resource whose definition says `ClientVisible = false` is held in the hidden member, every other catalog
  resource in `Balances` / `Items`. A key not in the catalog is never moved.
- **FR-012** Reads: new `public long WalletState.BalanceOf(string resource)` and `InventoryState.QuantityOf(string resource)` = value in
  the visible member + value in the hidden member (checked; 0 when absent). `EconomyOperations.Balance` and `Fits` use them.
- **FR-013** Writes: every state written by `EconomyOperations` (`Grant`, `Debit`, `GrantUpTo`, `DebitUpTo`) goes through one internal
  helper (`EconomyStates.With`, business project) that sets the new value of the changed resource in its placement (0 removes the key from
  both members) **and normalizes the aggregate**: each catalog key found in the wrong member is moved (merged, checked) to the member its
  flag names; an empty hidden member becomes null. Normalization never changes a balance and writes no ledger record. An aggregate that
  needs no move is written exactly as before (same dictionaries, same order of operations).
- **FR-014** Wire: `AddAggregateWireMapper<WalletState, Wire.WalletState>(…, o => o.Hidden(nameof(WalletState.HiddenBalances)))` and
  `<InventoryState, …>(…, o => o.Hidden(nameof(InventoryState.HiddenItems)))` (`EconomyModule.cs:65-76`); the mapping still copies
  `Balances` / `Items` only. `economy.proto`, `Runtime/Generated/Economy.cs`, `FrameworkSections.cs` and the Unity package are unchanged
  **[DEFAULT: no proto comment change, so no SDK regeneration]**. The exported wire catalog lists `hiddenMembers` for both sections.
- **FR-015** Queries (020): another player's `wallet` / `inventory` reaches a query handler with the hidden member stripped (null); the
  player's own read keeps it. No platform change (the declared hidden members drive `QueryContext.cs:85`).
- **FR-016** GM player view: unchanged code; the standard JSON shows `hiddenBalances` / `hiddenItems`.
- **FR-017** Command `updates`: unchanged (`CommandRunner.cs:304-311`) **[DEFAULT]**.
- **FR-018** Storage: `StateFormat.Compact`; r3 close review M2: both descriptors at schema 2 with an identity upgrader 1 → 2 (was: stay schema 1, no upgrader); the startup compact round trip and
  `StorageConformance.Check<WalletState>()` / `<InventoryState>()` pass; a state with a null hidden member serializes byte-identically to
  `v0.8.0`.

### Unledgered resources, clamped operations, floor (FG-049, FG-017 floor)

- **FR-020** A resource with `Ledger = false` gets no `ledger` analytics event from any economy write (`Apply` skips
  `AddAnalyticsEvent`, `EconomyOperations.cs:141-142`): grants, debits, clamped operations, GM `economy.adjust`, `cheat.grant`, IAP grants,
  account-initializer grants. Normalization moves (FR-013) never write one either.
- **FR-021** New operations in `EconomyOperations`:

  ```csharp
  /// Grants min(quantity, maxQuantity - balance); 0 applied = no write, no ledger record.
  public static EconomyChange GrantUpTo(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source);
  /// Debits min(quantity, balance); 0 applied = no write, no ledger record.
  public static EconomyChange DebitUpTo(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source);

  public readonly record struct EconomyChange(ErrorCode? Error, long Applied, long BalanceAfter)
  {
      public bool IsOk => Error is null;
  }
  ```

  Errors (nothing written): quantity ≤ 0 → `INVALID_QUANTITY`; unknown → `UNKNOWN_ITEM`; `GrantUpTo` of a retired resource →
  `RESOURCE_RETIRED`. A non-zero applied amount writes exactly like `Grant` / `Debit` of that amount (placement FR-013, ledger FR-020).
  `BalanceAfter` is the balance after the call (equal to before when `Applied = 0`). The arithmetic cannot overflow (clamped against
  `maxQuantity` and the balance).
- **FR-022** Lifetime counter recipe (PCR economy, consumer guide §18): a counter is an ordinary resource of the **same kind** as the
  counted one (same aggregate, no extra Touch) with `"ledger": false` (and `"clientVisible": false` when the client must not see it); the
  game calls `GrantUpTo` on it right after a successful grant it counts, in the same command. No automatic counter, source-group config
  or "on credit" hook **[DEFAULT]** (research R3).
- **FR-023** The floor stays 0 for every resource: `Debit` below 0 → `INSUFFICIENT_FUNDS`; no `minQuantity` and no per-resource clamp
  mode **[DEFAULT]** (research R4).
- **FR-024** The `maxQuantity` check applies to positive deltas only: a debit is never refused with `QUANTITY_LIMIT_EXCEEDED`
  (`EconomyOperations.Next`, `:164`) **[DEFAULT]**. `Fits` is unchanged (grants only).

### Retired resources (FG-056)

- **FR-030** New `EconomyErrors.ResourceRetired = new(11006, "RESOURCE_RETIRED", 200, false, "The resource is retired and can no longer
  be granted.")`, added to `EconomyErrors.All`.
- **FR-031** A resource with `Retired = true`: `Grant` and `GrantUpTo` → `RESOURCE_RETIRED` (checked after `INVALID_QUANTITY` and
  `UNKNOWN_ITEM`); `Fits` → false; `cheat.grant` → `RESOURCE_RETIRED`; GM `economy.adjust` with a positive delta → `RESOURCE_RETIRED`.
- **FR-032** `Debit`, `DebitUpTo`, `Balance`, `BalanceOf`, GM `economy.adjust` with a negative delta work on a retired resource as on any
  other.
- **FR-033** Nothing removes a balance automatically (no cleanup of unknown or retired keys on write) **[DEFAULT]**, following the owner's
  DG-392 Q7 stance. A key not in the catalog keeps today's behaviour (`UNKNOWN_ITEM`, untouched by normalization).
- **FR-034** `Retired` does not change visibility or ledger behaviour **[DEFAULT]**.
- **FR-035** PCR economy documents the lifecycle: mark retired → convert / remove balances (game command or GM) → delete the row; a
  deleted row's stray balance: re-add it retired, then debit.

### IAP and GM

- **FR-040** `iap.products` rule (`src/GameServer.Modules.Iap/IapConfigRules.cs:74`): grant lines call `CheckLine` with `retiredFix =
  "grant a resource that is not retired, or set \"retired\": false (ECO-07, IAP-01, FG-056)"`.
- **FR-041** Read-only resolver output (`IapGrantResolver.cs:128-160`): a grant of a retired resource → the existing `INTERNAL` path with
  problem text `the retired resource '{id}'`.
- **FR-042** `iap.deliver_parked` (`IapParkedHandlers.cs:42-79`): an entry with a grant of a retired resource is kept (checked right after
  the unknown-resource check) and reported through new `IIapReporter.ParkedResourceRetired(string playerId, string parkedId, string
  resource)` (empty default body, 023 r1 pattern); `IapReporter` logs Warning `iap.deliver_parked kept parked purchase {ParkedId} of player
  {PlayerId}: resource '{Resource}' is retired in resources.json. Fix: support un-retires it to deliver, or refunds and discards it (GM
  iap.discard_parked) (PCR iap).`
- **FR-043** `iap.purchase` `iap.json` path: unchanged code. With a validated config `iap.json` never grants a retired resource; if it
  does (rule bypassed, e.g. a hand-built test catalog), `Fits` answers false and the purchase parks like an over-cap one (never
  `IapGrants.Apply`'s "framework bug" exception), and delivery keeps it (FR-042). Covered by a handler test.
- **FR-044** Self-granting path (024): unchanged; documented that a resolver gets `RESOURCE_RETIRED` from `EconomyOperations` and may
  `Reject` with it.
- **FR-045** `economy.resource_options` (`EconomyModule.cs:45-49`): still every row, sorted by id; label = `displayName`, plus ` (hidden)`
  / ` (retired)` / ` (hidden, retired)` **[DEFAULT]**.
- **FR-046** `economy.adjust`: FR-020 (no ledger for `Ledger = false`, audit kept), FR-024 (debit above a lowered cap), FR-031/FR-032
  (retired). Body, result, permission, confirm mode unchanged.

### Sample game and tests

- **FR-050** `samples/SampleHost/config/base/resources.json` gains `gold_earned` (currency, `maxQuantity` 10^15, `clientVisible: false`,
  `ledger: false`), `trophy` (currency, `maxQuantity` 1 000 000) and `old_key` (item, `maxQuantity` 10, `retired: true`).
  `samples/SampleHost/config/base/battle.json` gains optional `trophies: {win, loss}` (sample rule: integers ≥ 0, `win` ≤ `trophy`
  maxQuantity); `EndBattleHandler`: on a win, each `gold` reward also `GrantUpTo("gold_earned")` when the catalog has it; `trophies.win`
  through `GrantUpTo("trophy")`; on a loss `DebitUpTo("trophy", trophies.loss)`. Absent keys / resources → today's behaviour (so
  `tests/Shared/config` and its pins do not move). Sample rules use `CheckLine(…, retiredFix)` for battle rewards and shop grants (prices pass
  none), and `ResourceReferences.IsRetired` for the `account.json` starting grant.
- **FR-051** End-to-end over HTTP (in-memory and File): sections never carry `gold_earned`; GM view does; the analytics ledger file has
  no `gold_earned` line; a loss at 0 trophies writes nothing; `cheat.grant old_key` → `RESOURCE_RETIRED`; GM `economy.adjust old_key -n`
  after a seeded balance → 0.
- **FR-052** Tests on in-memory and File; Couchbase gate items (release-notes VERIFY): hidden member round trip and other-player query
  strip on Couchbase; full Couchbase IT project serial.

### Docs

- **FR-055** PCR economy (`docs/pcr/economy.md`): aggregate table (hidden members), `resources.json` schema with the three flags,
  operations table (`GrantUpTo`, `DebitUpTo`, `BalanceOf`/`QuantityOf`, debit-above-cap rule), error table (11006), config lines, GM
  labels, section table (Hidden column), lifecycle of a retired resource, lifetime-counter recipe, breaking list; PCR iap (FR-040..FR-042,
  FR-044); PCR sample-game (FR-050); consumer guide new §18 "Economy resources: hidden, unledgered, retired, clamped" with a compiled example
  (023 T046 pattern) and a zh-pvp-shaped counter recipe; module-authoring l. 234 (`ResourceReferences` gains `retiredFix`). `docs/html/*`
  only quote config error lines (`01-gioi-thieu.html:606`, `02-them-command.html:1127`): verified unchanged.

### Release

- **FR-060** `release-notes-draft.md` (024 format): fixed FG list, BC table with migration, "unchanged" list, zh-pvp checklist with
  file:line at `ba381cc`, VERIFY table, defaults.

## Breaking Changes

| Id | Change | Who notices | Migration |
| --- | --- | --- | --- |
| 027/BC-1 | A `clientVisible: false` resource is stored in `WalletState.HiddenBalances` / `InventoryState.HiddenItems`, not `Balances` / `Items` | code that reads `Balances[id]` / `Items[id]` directly for a resource it then hides | read `BalanceOf` / `QuantityOf` or `EconomyOperations.Balance` |
| 027/BC-2 | Every economy write normalizes the aggregate (moves keys to their placement) | code that writes wallet/inventory outside `EconomyOperations` and relies on where a key sits | write only through `EconomyOperations` (ECO-01) |
| 027/BC-3 | A debit is no longer refused for `maxQuantity` (a balance above a lowered cap can be spent) | tests asserting `QUANTITY_LIMIT_EXCEEDED` on a debit | expect success |
| 027/BC-4 | `ResourceReferences.CheckLine` gains a last optional parameter `retiredFix` | binaries compiled against `v0.8.0` calling it (game config rules) without recompiling | recompile (source compatible) |
| 027/BC-5 | New error code `RESOURCE_RETIRED` (11006) on grant paths of a retired resource | clients and GM tools that switch on economy codes | handle it like `UNKNOWN_ITEM` (not retryable) |
| 027/BC-6 | `resources.json` with a non-boolean `clientVisible` / `ledger` / `retired` fails the start (was ignored) | configs that used those names with other meanings | write booleans |
| 027/BC-7 | `economy.resource_options` labels gain ` (hidden)` / ` (retired)` | GM tools matching labels | match `value` (the id) |
| 027/BC-8 | Exported wire catalog lists `hiddenMembers` for `wallet` and `inventory` | snapshot tests of the export | refresh the snapshot |

Additive (no break): `ResourceDefinition.ClientVisible` / `Ledger` / `Retired`, `ConfigJson.OptionalBoolean`,
`ResourceReferences.IsRetired`, `WalletState.HiddenBalances` / `BalanceOf`, `InventoryState.HiddenItems` / `QuantityOf`,
`EconomyOperations.GrantUpTo` / `DebitUpTo`, `EconomyChange`, `EconomyErrors.ResourceRetired`, `IIapReporter.ParkedResourceRetired` (empty
default body). Unchanged: proto, generated SDK code, Unity package, `ledger` v1 fields, `payment`, receipts, collections, provisioning,
command descriptors (no new Touch), the floor (0).

## zh-pvp upgrade items (read-only, `deadgate-server` @ `ba381cc`)

1. **FG-049** `src/ZhPvp.Host/config/base/resources.json:15-20`: add `"ledger": false` to `CASH_EARNED` (keep `clientVisible` default
   `true` while the profile UI reads it from the `wallet` section; set `false` only if the client gets it elsewhere — then read
   `HiddenBalances` / `BalanceOf` in tests).
2. **FG-049** `src/ZhPvp.Game/Rules/GameCash.cs:132-146`: `CountEarned` becomes `EconomyOperations.GrantUpTo(context, resources,
   GameResources.CashEarned, quantity, source)` (throw `InvalidOperationException` on a non-null `Error`, like the missing-row case
   `:102-103`; the cap lookup goes); delete the markers `:45`, `:134` and the "bypasses ECO-01" paragraph `:32-37`; `Grant` (`:81-106`) and
   `Credit` (`:115-125`) keep the classification.
3. **FG-049** `tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Cash.cs`: `:40` drop `GameCash` from `EconomyStateReaders`; `:63-71`
   second assertion inverted (CASH_EARNED is credited through `EconomyOperations.GrantUpTo` in `GameCash` only); `:73-83` becomes
   `Economy_aggregates_are_never_written_directly` (`DirectEconomyAggregateWrite` matches no file). `GameResources.cs:9-15` doc: "an
   unledgered wallet currency credited by `GameCash` through `EconomyOperations.GrantUpTo`".
4. **FG-049 (optional)** `src/ZhPvp.Game/Catalog/GameConfigDeclarations.cs:55-70` rule `zhpvp.resources`: CASH_EARNED must have
   `ledger: false`, CASH and GOLD `ledger: true` (`ResourceDefinition.Ledger`).
5. **FG-017** `src/ZhPvp.Game/GameModuleDefinition.cs:20-21`: remove the FRAMEWORK-GAP marker (visibility/floor in the economy; trophies,
   guns, chests stay game state audited by `GameAudit`, research R4). Trophies (`EndBattleHandler.cs:203-243`) need no change.
6. **FG-056** `docs/KNOWN_LIMITATIONS.md:20`, `docs/COMMANDS.md:543-553`: the voucher rows go with the DB reset; future removals use
   `"retired": true` then GM `economy.adjust` / a game command; test `StoreIapPurchaseHttpTests.cs:165` can stay (unknown keys still
   harmless) or be deleted with the vouchers.
7. Friction log: FG-049, FG-017, FG-056 → `fixed-in-v0.8.1` with the workaround removals above.

## Success Criteria

- **SC-001** zh-pvp can delete its only direct `wallet` write (item 2) and pin "no direct economy write" (item 3) with no loss of
  behaviour (counter clamped, unledgered, same totals).
- **SC-002** A `clientVisible: false` resource appears in no section payload (login, command, replay) and in no other-player query state;
  tests over in-memory and File.
- **SC-003** Every `v0.8.0` golden receipt and read-key pin (`tests/GameServer.Platform.Tests/Commands/CommandReceiptGoldenTests.cs`,
  `tests/SampleGame.Tests/IapReceiptGoldenTests.cs`) stays green unchanged.
- **SC-004** A retired resource is refused by every grant path (runtime) and in `iap.json` (startup); it can be debited by a command and
  by GM.
- **SC-005** Release build 0 warnings; full suite green on in-memory and File; Couchbase VERIFY items run on the gate machine.
- **SC-006** `pa_wallet` / `pa_inventory` documents of an account without hidden resources are identical to `v0.8.0` except `schemaVersion` (2, r3 close review M2): state bytes pinned by T002.

## Assumptions / Defaults applied (owner may override)

- [DEFAULT] Hidden resources live in a second, hidden state member; wire, proto and SDK unchanged (FR-010, FR-014; research R2).
- [DEFAULT] A visibility flip migrates at the next economy write of that aggregate (whole-aggregate normalization), not eagerly (FR-013).
- [DEFAULT] Lifetime counters = `ledger: false` resource + `GrantUpTo` called by the game; no automatic / declarative counter, no "on
  credit" hook (FR-022; research R3).
- [DEFAULT] Floor stays 0; clamping is per call (`GrantUpTo` / `DebitUpTo`), no `minQuantity`, no per-resource clamp mode (FR-023).
- [DEFAULT] A debit is never refused for `maxQuantity` (FR-024).
- [DEFAULT] Retired: new code `RESOURCE_RETIRED` 11006 (not `UNKNOWN_ITEM`); debits allowed; visibility unchanged (FR-030..FR-034).
- [DEFAULT] No automatic removal of unknown or retired balances (FR-033).
- [DEFAULT] Any flag combination valid; no startup warning for `ledger: false` (FR-003).
- [DEFAULT] `null` for a flag is reported like a wrong kind (FR-002).
- [DEFAULT] A clamped call that applies 0 writes nothing and no ledger record; `ledger` v1 gets no new field (FR-021).
- [DEFAULT] `updates` unchanged: a write of only a hidden resource still sends the (unchanged) section (FR-017).
- [DEFAULT] GM option labels gain ` (hidden)` / ` (retired)` (FR-045).
- [DEFAULT] Parked entries with a retired grant are kept and reported (new reporter member) (FR-042).
- [DEFAULT] No helper for "ledger lines of non-resource changes": game audit is its own analytics event since DG-396 (research R4).
- Unity package and `GameServerFrameworkVersion` bump to `0.8.1` at round close (not this slice).

## Questions blocking implementation

None. (Whether zh-pvp's client reads `CASH_EARNED` from the `wallet` section decides only the game's `clientVisible` value at the bump,
item 1; not a framework decision.)

## Out of Scope

Automatic or config-declared counters, source groups, an "on credit" hook (R3 options A–C); negative balances / `minQuantity`; automatic
cleanup of unknown keys; instanced items (ECO-07 P1); a framework audit helper for non-resource changes; eager migration of a visibility
flip; any proto, SDK or GM console change; moving zh-pvp trophies into the economy.
