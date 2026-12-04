# Release notes draft — slice 024 iap-grant-resolver

Framework `0.7.0` + slices 019–024 (unreleased; the version is not bumped by this slice). Input of the round note
`docs/releases/v0.8.0.md` (task T074), written like the 023 draft (cross-slice ids `024/BC-n`). Branch `024-iap-grant-resolver` from
`023-iap` @ `f252b9a`. **Status: implemented** (T070, 2026-12-04): the names below are the shipped ones; commits, deviations and
test totals are in the sections "Implementation" and "Verification". Dead Gate facts below were re-read (read-only) at
`deadgate-server` `8fe51a4` (2026-12-04, merge of DG-488): every file and line of the checklist exists as written.

**Fixed:** FG-057 (a game sells products from its own table through the framework's `iap.purchase` and grants them with its own code:
self-granting resolver, per-product aggregate scope), FG-055 (Dead Gate no longer needs a copy of the IAP pipeline: claim, request
checks, 503 mapping and `payment` stay in `iap.purchase`), FG-043 completed (023 gave a read-only resolver; the game's need — grant by
chapter **with game code** such as `GameCash.Credit` — is met now). FG-044 / FG-045 were fixed by 023; 024 adds the static form of the
verifier rule for host code that runs before options are bound. **Breaking:** BC-1 to BC-3 (table below), none for a deployment that
does not register the new resolver.

**Unchanged:** the `iap.purchase` wire request and result (`IapPurchaseResult.granted` carries the resolver's list), every error code
(no new code), the SDK (`IapPurchases.ShouldAcknowledge`: a resolver rejection is not committed → false), the `payment` record and the
`ledger` record (`sourceType = iap`, `externalReference` = payment transaction id, never a token), receipts (no new field), every
command without `ScopedBy` (byte-for-byte: golden receipt and read-key tests), the `iap.json` path of `iap.purchase` — also on a host
with the new resolver (byte-for-byte receipts) —, parking, `iap.deliver_parked`, `iap.discard_parked`, the read-only resolver, account
binding, `granted_to`, collections and `--provision` (nothing new to provision), Unity package and `GameServerFrameworkVersion`
(`0.7.0`). The IAP module descriptor version is `0.3.0` (informational).

## Implementation

Commits on `024-iap-grant-resolver` (after the spec commit `db90558`):

| Commit | Phase | Content |
| --- | --- | --- |
| `d7b5f05` | 0 | golden receipts and read keys of an unscoped command and of the `iap.json` purchase (granted, parked), pinned before the runner changed |
| `60cdcce` | 1 | `CommandScope`, `ICommandScopeResolver<T>`, `ScopedBy`, runner scope once per execution, `CommandScopes` rule, startup lines |
| `7840a81` | 2 | kit `WithScope`, `WithScopeOf`, `BoundDescriptor` |
| `2a98c4a` | 3 | `EconomyAggregates.For` / `TouchesFor`, static `IapOptions.UsesFakeVerifier` |
| `3f5804c` | 4 | self-granting resolver, `IapPurchaseScope`, handler path, startup check |
| `55dc9cc` | 5 | sample `stage_packs.json`, `StagePackResolver`, SampleHost registration |
| `4511bf3` | 6 | PCR iap / sample-game, consumer guide §17.6 (example compiled as a test) |

Deviations from the spec / tasks (each recorded in `tasks.md`):

- `CommandScopes` (`GameServer.Platform.Commands`) is **public**, not internal: the IAP adapter's startup check applies the runner's
  exact rule and adapters have no `InternalsVisibleTo` to Platform (T011). No kit allow-list change was needed.
- `IapPurchaseHandler.Bound` drops from Reads an id that is also touched (a read-only resolver read listed in `mayTouch` is loaded
  once, as a touch, and stays readable); FR-022 did not say (T041 clarification). `IapConfigRules.IsValidKey` became public (startup
  check).
- The T003 / T044 harness lives in `tests/SampleGame.Tests` (the IAP module and the sample game are referenced there), and the parked
  golden scenario is a second `gems_100` with a gem cap of 100 (T003, T044).
- The startup check asks `Plan` twice per listed product (the "no plan" line, then the request's own scope code), startup only.
- The sample's HTTP tests run on the committed `samples/SampleHost/config` (`GameHttp.StartSampleHostAsync`); `tests/Shared/config`
  is unchanged, so no config-version pin moved.

## Per-request command scope (Core, D1-a)

- New Core API: `CommandScope(Touches, Reads)`, `ICommandScopeResolver<TRequest>.Resolve(request, config)`,
  `Command.Define<TReq, TRes>(descriptor).HandledBy<H>().ScopedBy<S>()`, `CommandRegistration.ScopeResolverType`. The descriptor is now
  the command's **bound**; a scope resolver narrows it per request.
- The runner computes the scope **once per execution**, after the replay paths and the guards and before the transaction, and reuses
  it for every attempt and insert-race round; a replay never runs it. Rule: Touches 1..4, distinct, within the bound's Touches; Reads
  distinct, not in Touches, within the bound's Touches ∪ Reads; effective lists in the bound's order. A violation is a module bug:
  500 `INTERNAL` before anything is read or written, one Error line `Command {op} scope from {type} is outside its declared bound: … Fix:
  …` (category `GameServer.Commands`).
- The effective descriptor drives the keys read, `CommandContext` (DAT-09/DAT-11 messages name the scope and the bound), the commit,
  the audit rule and the receipt (`SchemaVersions` = loaded set).
- Startup: a `ScopedBy` type that does not implement `ICommandScopeResolver<RequestType>`, is abstract, or takes a store / runner /
  provider in its constructor (query-handler rule) → one line. `ReplaceHandler` keeps the scope resolver.
- Kit: `CommandContextDouble.WithScope(scope)`, `WithScopeOf(resolver, request)`, `BoundDescriptor`; `Descriptor`, `CheckCommit`,
  `PreviewCommit` follow the effective scope.
- Constitution principle I unchanged: writes stay within the declared Touches (≤ 4).

## Self-granting resolver (FG-057)

- `new IapModule(o => o.UseSelfGrantingResolver<TResolver>(mayTouch: [...], mayRead: [...]))`, `TResolver : IIapSelfGrantingResolver`:
  `Plan(store, productId, config)` (null = not sold by the game), `Products(config)` (what it sells, for the startup check),
  `GrantAsync(IapSelfGrantRequest, ICommandContext)` → `IapSelfGrantOutcome.Ok(granted)` or `.Reject(code, details)`.
- Bound of `iap.purchase`: Touches `wallet`, `inventory`, `iap` + `mayTouch`; Reads = read-only resolver reads + `mayRead`; 1 claim.
  Scope of a self-granting product: plan Touches + `iap`, plan Reads (a CASH-only pack reads `wallet`, `iap`, `progress` and the
  receipt, not `inventory`). Scope of an `iap.json` product: the 023 set.
- Order: verified → `Plan` → (no plan and not in `iap.json` → `PRODUCT_NOT_CONFIGURED`) → account binding → claim
  (`ALREADY_GRANTED` + `granted_to`, resolver not called) → `GrantAsync` with `LedgerSource("iap", <payment transaction id>,
  <order id>)` and the purchase count → purchase count + 1 → `payment` (after the resolver's entries) → `OK`, `granted` = the
  resolver's list.
- `Reject(code)` → that code, nothing committed (claim, state, outbox), never parked; the client does not acknowledge (the store
  presents the purchase again or Google refunds it after 3 days); Warning `iap purchase refused by the self-granting resolver: …`,
  counter `iap_self_grant_rejected_total{code}`. A player who stays at the cap for 3 days loses a Google purchase to the refund: show
  a "make room" prompt on a resolver rejection (review r1 S2). A reject with `OK`, `ALREADY_GRANTED`, `PURCHASE_PARKED` or a non-200
  code, more than 32 `granted` lines, a null line, an empty resource or a quantity below 1, a write of `iap`, a second claim, a
  handler plan different from the request's scope or no handler plan for a scope that came from one (`Plan` not pure,
  `ICommandContext.Scope`), or an exception → 500 `INTERNAL`,
  nothing committed.
- Startup check per product: invalid key, `Plan` null, plan outside the bound, plan touching `iap`, product also in `iap.json`
  (also an `iap.json` key `Plan` answers for that `Products` does not list), a `Plan` that throws (that product only) → one line each
  `[module iap] self-granting resolver {type}: product '{store}:{id}' … Fix: … (FG-057)`. A resolver constructor taking a store,
  runner, writer or the provider → one startup line per parameter (review r1 N2). A plan that omits an aggregate
  its `GrantAsync` writes is inside the bound and fails at the first purchase (DAT-09 → `INTERNAL`): build plans with
  `EconomyAggregates.TouchesFor` and test each product in the kit.

## The two resolver kinds together

None, either or both may be registered. Per product `Plan` decides: non-null → self-granting path, else the `iap.json` path of 023
(read-only resolver and parking when registered). Shared: verification, binding, the claim key (also Dead Gate's old
`store.iap_purchase` claims), `PurchaseCounts`, `payment`. The self-granting path never parks; `iap.deliver_parked` and
`iap.discard_parked` concern `iap.json` purchases only. Full table: PCR iap and spec FR-042.

## Helpers

- `EconomyAggregates.For(resources, id)` (`wallet` / `inventory` / null) and `TouchesFor(resources, ids)` (the economy's own rule).
- `IapOptions.UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer)` (static; the 023 instance method calls it).

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | `IapPurchaseHandler` constructor gains a last optional parameter `selfGrantingResolver` (FR-024) | code compiled against 023 calling the constructor (tests), not recompiled | `MissingMethodException` | recompile (source compatible) |
| BC-2 | `ReplaceHandler` keeps the scope resolver of a scoped command (FR-010) | a game replacing `iap.purchase` while registering a self-granting resolver | the replacement handler gets DAT-09/DAT-11 (500) outside the request's scope | declare the aggregates in `mayTouch` / `mayRead`, or do not replace |
| BC-3 | A product listed by the self-granting resolver (or one its `Plan` answers for, review r1 S1) must not be in `iap.json` (FR-043) | deployments that opt into the resolver | the host does not start: one `[module iap] self-granting resolver …` line | remove the product from `iap.json` in the same config change |

Additive (no break): `CommandScope`, `ICommandScopeResolver<T>`, `CommandRegistration.ScopeResolverType` / `ResolveScope` /
`ScopedBy` / 3-argument constructor, kit `WithScope` / `WithScopeOf` / `BoundDescriptor`, `IIapSelfGrantingResolver`,
`IapProductKey`, `IapGrantPlan`, `IapSelfGrantRequest`, `IapSelfGrantOutcome`, `IapModuleOptions.UseSelfGrantingResolver`,
`IapPurchaseHandler.Bound`, `IapPurchaseScope`, `IapPurchaseScopeSettings`, `IapModuleDefinition.Describe` overload,
`IIapReporter.SelfGrantRejected` (empty default body), counter `iap_self_grant_rejected_total`, `EconomyAggregates.For` / `TouchesFor`,
static `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)`, `ICommandContext.Scope` (default member, null), and — framework
helpers made public for the IAP adapter, `[EditorBrowsable(Never)]`, not extension points — `CommandScopes` and
`ConstructorDependencies` (review r1 N2, N6).

## Dead Gate (zh-pvp) migration checklist — after the `v0.8.0` tag

Read against `deadgate-server` `8fe51a4` (no edit there; game ticket DG-488). Do the 023 checklist first (it is part of the same
bump: `pa_iap` provisioning, client acknowledge rule, Google key alias).

1. **Resolver instead of the game command.** Turn `src/ZhPvp.Game/Store/StoreIapPurchaseHandler.cs` into
   `GameIapGrantResolver : IIapSelfGrantingResolver`:
   - `Products(config)`: every `{store}:{productId}` of `ConfigShopIap` (`GameCatalog.ShopIap`).
   - `Plan(store, productId, config)`: null when the table does not sell the product; else Touches =
     `EconomyAggregates.TouchesFor(resources, <row resources>)` (CASH-only packs → `wallet`; with items → `wallet`, `inventory`) and
     Reads `[GameAggregates.Progress]`. Plan from config only (not from the chapter: the chapter changes amounts, not aggregates).
   - `GrantAsync`: chapter from `progress` (`ShopAmounts.PlayerChapter`), each row with `GameCash.Credit(context, resources, …,
     request.Ledger)`, a refusal → `IapSelfGrantOutcome.Reject(error)` (e.g. `QUANTITY_LIMIT_EXCEEDED`: rolled back with the claim, as
     the owner decided on 2026-12-03), keep `GameAudit.Record`, return `Ok(granted)` in `ConfigShopIap` row order.
   - Drop: the claim (`TryClaimExternalAsync`), the `payment` event, the `INVALID_RECEIPT` for an unknown product (the framework
     answers `PRODUCT_NOT_CONFIGURED`), `LedgerSourceType = "store_iap"`.
2. **Host.** `src/ZhPvp.Host/ZhPvpModules.cs:43` `.AddModule<IapModule>()` → `.AddModule(new IapModule(o => o
   .GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")                 // 023 step 6
   .UseSelfGrantingResolver<GameIapGrantResolver>(mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
                                                  mayRead: [GameAggregates.Progress])))`.
3. **Ledger source and CASH counter.** `src/ZhPvp.Game/Rules/GameCash.cs:64`: replace the `StoreIapPurchaseHandler.LedgerSourceType`
   (`store_iap`) entry of `Classification` by `IapPurchaseHandler.LedgerSourceType` (`iap`) → `Earned`, or `GameCash.Credit` throws
   for the new source. IAP ledger lines now carry `sourceType = iap` and `externalReference` = the payment transaction id (was the
   purchase token under `store_iap`): a refund lookup or a data query on `store_iap` moves to `iap` + transaction id.
4. **Delete the copies** (each with its FRAMEWORK-GAP marker): `src/ZhPvp.Game/Store/IapClaims.cs` (FG-055),
   `src/ZhPvp.Game.Adapters/Iap/IapPurchaseMapping.cs` (FG-055), `src/ZhPvp.Game.Adapters/Iap/GameStoreVerifiers.cs` (FG-044) + its DI
   registration in `src/ZhPvp.Game.Adapters/GameModule.cs`; the route: `GameModuleDefinition.cs:57` (command), `GameModule.cs:171-172`
   (map), `ZhPvpRoutes.cs:35`, `:80`, `:122` (template, declaration, list), `zhpvp_game.proto:491`, `:502` (messages; WireGen
   `generate`); tests `StoreIapPurchaseHandlerTests.cs` (→ resolver kit tests), `StoreIapPurchaseHttpTests.cs` (incl. the cross-route
   test), `tests/ZhPvp.Tests/Host/GameStoreVerifiersTests.cs`, the scan `The_store_purchase_claim_namespace_is_built_only_by_IapClaims`
   (`tests/ZhPvp.Tests/Repository/RepositoryConsistencyTests.Cash.cs`). `src/ZhPvp.Host/Iap/GoogleServiceAccountJson.cs` (FG-045
   marker) goes with 023 step 6; a host check that must stay before options are bound calls
   `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)`.
5. **One product, one place (BC-3).** No `ConfigShopIap` product may stay in `iap.json` (startup line otherwise). Moving GOLD or Remove
   Ads to the table later = add the row and remove the `iap.json` key in the same config change.
6. **Tests.** Kit: `CommandContextDouble.Create("iap.purchase", new EconomyModule(), <game module>, new IapModule(o =>
   o.UseSelfGrantingResolver<GameIapGrantResolver>(…)))` + `.WithScopeOf(new IapPurchaseScope(new IapPurchaseScopeSettings([]), resolver), command)` +
   `new IapPurchaseHandler(iapCatalog, resources, selfGrantingResolver: resolver)`; one test per `ConfigShopIap` product (catches a plan
   that omits `inventory`). A kit test that also has a read-only resolver with reads passes the same `IapPurchaseScopeSettings` to
   the scope and to the handler (`scopeSettings:`); Dead Gate has none. HTTP: a CASH pack at chapter N, over cap → `QUANTITY_LIMIT_EXCEEDED` and the same token granted after room,
   `ALREADY_GRANTED` + `this_player`, a token claimed by the old route → `ALREADY_GRANTED`.
7. **Client.** `IAPManager_Order.cs:351` (client repo) always sends `FrameworkRoutes.IapPurchase`; delete
   `OnlineCommands.StoreIapPurchaseAsync` and `GameRoutes.StoreIapPurchase` (also from `PendingCommandReplayer`); WireGen `generate`;
   acknowledge with `IapPurchases.ShouldAcknowledge` (a resolver rejection → false). Client changes follow the client repository's
   server-call rules (owner reviews first).
8. **Builds that still send `store.iap_purchase`** (DG-392 builds, internal only): after the route is removed they get 404, do not
   acknowledge, and the store refunds or re-presents; the claim key is the same, so a purchase already granted by the old route is
   `ALREADY_GRANTED` when re-sent through `iap.purchase`.
9. **First-purchase rules.** `IapSelfGrantRequest.PurchaseCount` counts committed `iap.purchase` runs from the upgrade on; purchases
   through `store.iap_purchase` are not counted.
10. **Friction log.** FG-057 and FG-055 → `fixed-in-v0.8.0` → `workaround-removed` after steps 1–4; FG-043 and FG-044 (fixed by 023)
    → `workaround-removed` with step 4; FG-045 per the 023 checklist.

## Decisions taken without the owner ([DEFAULT])

- Both resolver kinds may be registered together; per product `Plan` decides.
- A product in both `iap.json` and the self-granting resolver fails the start (proposal Q8 suggested "resolver wins"; kept only as the
  run-time rule).
- The `iap.json` path keeps its full 023 scope (proposal Q9).
- The self-granting path always touches `iap` to count purchases (first-purchase bonus without game state; a plan has ≤ 3 Touches of
  its own).
- Effective Touches/Reads in the bound's order.
- `iap.purchase` is scoped only when a self-granting resolver is registered.
- Resolver rejection codes: HTTP 200, not `OK` / `ALREADY_GRANTED` / `PURCHASE_PARKED`.
- `granted` lines are not checked against `resources.json`; an empty list is allowed.
- Scope resolver constructors follow the query-handler dependency rule.
- Sample `stage_packs.json` optional and not client-visible.
- No new API for FG-044 beyond the static `UsesFakeVerifier` overload.

## Verification

- After review r1 (2026-12-04): Release build `--no-incremental` 0 warnings / 0 errors; full suite **3 854 tests: in-memory 3 721
  passed / 133 skipped / 0 failed; File 3 721 / 133 / 0** (+11 tests: S1, S3 ×2, N1, N2, N4 kit + HTTP, N4 `ICommandContext.Scope` ×3,
  N5); no flaky rerun needed.
- Release build `--no-incremental` at `4511bf3`: 0 warnings / 0 errors (T071). Full suite **3 843 tests: in-memory 3 710 passed / 133 skipped / 0 failed; File 3 710 / 133 / 0** (first File run: one timing failure of `TelemetryTests.Obs01_…`, green alone 3 of 3 and on the File rerun; the same class flaked at the baseline). Baseline `db90558`: 3 710 tests; 024 adds 133. `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99.

### VERIFY (T072; Couchbase EE 7.6.13 local node of the 0.8.0 gate, or the round gate)

**Not run in this slice** (2026-12-04): the implementing session was told not to run anything against Couchbase and not to start
SampleHost hosts on Couchbase. Every row below stays open for the round gate (`docs/releases/v0.8.0.md` rows G23–G28).

| # | What | Command / procedure | Expected |
| --- | --- | --- | --- |
| V-CB4 | Couchbase integration suite with the scoped runner | `& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release -- --parallel none` (environment of `docs/guides/local-real-env-testing.md` §2) | 0 failed (as gate G1) |
| V-CB5 | Self-granting purchase on Couchbase | `samples/SampleHost` launch profile `dev-couchbase` (`--launch-profile dev-couchbase`), fake verifier: guest at stage 3, `iap.purchase` `google` `stage_pack` `valid:cb-self-1` → `OK`, gem +300; same token, new request id → `ALREADY_GRANTED` + `this_player`; same request id → replay | as listed; one `payment` record; ledger `sourceType = iap`, `externalReference` = transaction id; `pa_iap` count 1 |
| V-CB6 | Rejection rolls back on Couchbase | gem near its cap, `stage_pack` → `QUANTITY_LIMIT_EXCEEDED`; check `extref_claims` has no marker for the token, no `rcpt::` for the request, `pa_wallet` / `pa_iap` revisions unchanged; spend gems (`shop.buy sword`), resend the token → `OK` | as listed |
| V-CB7 | `iap.json` path on a scoped host | same host: `gems_100` and a parked `starter_pack` (sword at 10) → `OK` / `PURCHASE_PARKED`, deliver after room | as in gate G19 |
| V-CB8 | Read mode | V-CB5 with `Couchbase:UseGetMulti=true` and with the default sequential reads | same answers |
| V-CB9 | No performance change for unscoped commands | `tools/local/start-hosts.ps1 -Count 2` + LoadTest burst as gate G9, analytics folder on SSD | commands p50/p95/p99 within the G9 numbers (6.1 / 9.3 / 11.2 ms) ± noise |

## Known limitations and follow-ups

- A plan that omits an aggregate `GrantAsync` writes is not caught at startup (inside the bound); follow-up: a kit helper that runs every
  listed product against default state.
- A resolver rejection is not acknowledged: Google refunds the purchase after 3 days if the player never makes room (the game shows a
  "make room" prompt); Apple presents it again and never refunds by itself.
- FR-044 corner (review r1 N3, documented): a read-only resolver read that `mayTouch` also names is loaded as a touch, so an `iap.json`
  receipt lists it first in `schemaVersions` (e.g. `b, a` instead of 023's `a, b`); same set, keys, answer, state and outbox.
- A scope planned by the resolver followed by a null `Plan` in the handler is `INTERNAL` with a "no plan although the request's
  scope came from one" line (review r2), except when that plan's scope equals the `iap.json` path's (Touches `wallet` + `inventory`,
  Reads exactly the read-only resolver's): indistinguishable, the purchase takes the `iap.json` path on those aggregates.
- Resolver claim markers (proposal Q6) deferred: `iap.purchase` keeps one claim.
- Scope from player state (proposal D2) and a count-based bound (D1-b) not built.
- 023 follow-ups unchanged: per-product `whenFull` for `iap.json` products, refund re-check at delivery, GM console page for parked.
