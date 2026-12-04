# Research: 024 iap-grant-resolver

Read on `024-iap-grant-resolver` @ `d1b38f5` (2026-12-04; the branch is `023-iap` @ `f252b9a` plus the owner-decision note). Paths are
relative to the framework root; the IAP business project is `src/GameServer.Modules.Iap/` (`iap/`), the adapter project
`src/GameServer.Modules.Iap.Adapters/` (`iapa/`), the runner folder `src/GameServer.Platform/Commands/` (`cmd/`). Game repository
`D:\mpsworkspace\deadgate-server` read at `8fe51a4` (read-only): proposal `docs/framework-feedback/FG-057-iap-grant-resolver.md`
(308 lines), friction log FG-043 (l. 793), FG-044 (807), FG-045 (821), FG-055 (961), FG-057 (1045). **The proposal's file:line
references are `v0.7.0`; every reference below is the current code**, with the proposal's stale number in brackets where it differs.

## R1 — Where the aggregate set of a command is fixed (D1-a, FR-001..FR-014)

**Facts (current code).**

| # | Place | Current file:line [v0.7.0 in proposal] | What it does with the descriptor |
| --- | --- | --- | --- |
| 1 | `CommandDescriptor` | `src/GameServer.Core/Commands/CommandDescriptor.cs:5-46` (`MaxTouches` `:11`, `MaxClaimMarkersLimit` `:12`) | immutable; doc "Static description … loads Touches ∪ Reads once per attempt" |
| 2 | Registration | `src/GameServer.Core/Commands/CommandRegistration.cs:50-73` (abstract), `:76-97` (typed), `WithHandler` `:95-96` [`:49-50`], fluent `:100-110` | descriptor + request/result/handler types; no scope member |
| 3 | Module add | `src/GameServer.Platform/Registry/ModuleRegistry.cs:90-95` [`:72-77`] | `module.Describe()` once, before DI |
| 4 | `ReplaceHandler` | `ModuleRegistry.cs:98-120` [`:80-101`] | `current.WithHandler(type)` → keeps the descriptor; `ArgumentException` → registration error line |
| 5 | Startup rules | `ModuleRegistry.cs:294-360` (Touches 1..4 distinct `:318-323`, unknown aggregate `:325-328`, claims 0..2 `:330-335`) [`:294-311`] | checks `module.Descriptor.Commands`, not the overrides |
| 6 | Runner entry | `cmd/CommandRunner.cs:64-124`: descriptor `:66-67`; fast replay `:87-96`; guards `:101-107` (get the descriptor); rounds on `DocumentExists`/`StaleRead` `:109-122` (max 3, `:126`) | descriptor taken from the registry |
| 7 | Keys | `CommandRunner.cs:198-200` [`:197-199`] | `Touches ∪ Reads` distinct → aggregate descriptors → keys + receipt key, once per execution |
| 8 | Attempt | `CommandRunner.cs:287-401`: one `GetManyAsync` `:301`; in-transaction replay `:303-311`; load `:313-317`; context `:319` [`:310`]; handler created `:320` [`:311`] | |
| 9 | Context rules | `cmd/CommandContext.cs`: DAT-09 `Set` `:81-92`; DAT-11 `GetLoaded` `:208-223` [`:188-194`]; DAT-04 claims `:131-135` [`:121-125`]; claim read in the transaction `:137-146` [`:127-136`] | message names "Touches" / "Touches or Reads" |
| 10 | Commit | `CommandRunner.cs:337-354` [`:328-345`] loop over `descriptor.Touches`; `CommitRules.ChangesState` `cmd/CommitRules.cs:83` [`:76`] | only changed touched aggregates are written |
| 11 | Audit | `CommandRunner.cs:356`, `CommitRules.CheckAudit` `CommitRules.cs:69-77` [`:62-70`] | by profile only |
| 12 | Receipt | `CommandRunner.cs:365`, `:439-466` (`loaded.Values` → `SchemaVersions`, `:461`) [`:447`]; `cmd/ReceiptBuilder.cs:57` [`:62`] | SchemaVersions = loaded set; nothing else reads it (grep `SchemaVersions` in `src/`: `ReceiptBuilder.cs`, `ReceiptDocument.cs` only) |
| 13 | `updates` | `CommandRunner.cs:275-282` [`:266-273`] | written + client-visible; descriptor-free |
| 14 | Replay | `CommandRunner.cs:471-523` [`:457-509`] | uses `receipt.Aggregates` + `registry.Aggregates`, never the descriptor |
| 15 | Kit double | `src/GameServer.TestKit/CommandContextDouble.cs:76-108` (aggregates from Touches ∪ Reads `:97`) [`:73-105`], `Descriptor` `:111`, `MeasureWrites` over `Descriptor.Touches` `:403-420` [`:319`], `CreateInner` `:464-482`; receipt measure `AccountCreationCheck.cs:140-167` (SchemaAggregates `:160`) | everything reads `Descriptor` |
| 16 | Handler creation | `ActivatorUtilities.CreateInstance(services, registration.HandlerType)` `CommandRunner.cs:320` | per attempt, from DI |
| 17 | Internal-error log | `src/GameServer.Platform.Web/Middleware/ExceptionMiddleware.cs:44-72`: a `GameServerException` ≥ 500 not marked `ReportedFailure` → one Error line; any other exception → `Unhandled exception.` | `ReportedFailure.Mark` (`src/GameServer.Platform/Diagnostics/ReportedFailure.cs:14-20`) suppresses the middleware line |

Other readers of `Touches`/`Reads` (grep `\.Touches\b|\.Reads\b` in `src/`): account creation and initializers (own descriptors,
`AccountWriterCreation.cs:40-54`, `ModuleRegistryAccounts.cs:52`, `:124`), queries (`QueryRunner.cs:118`), the wire catalog (query
Reads only, `WireCatalogBuilder.cs:44`) and `IapModuleOptions.cs:17` (023 touched list). None needs the per-request scope.

Constitution principle I (`.specify/memory/constitution.md:8-10`): "một Couchbase transaction gồm các aggregate khai trong
`CommandDescriptor.Touches` (≤ 4)". With D1-a the writes of a request ⊆ the effective Touches ⊆ the declared Touches ≤ 4: the letter
holds. No amendment (FR-013).

**Options** (proposal §4–5, re-checked against the current runner).

| Option | Core change | Runner change | Start checks | Owner |
| --- | --- | --- | --- | --- |
| D0 static union | none | none | as today | not chosen |
| **D1-a** scope before the transaction, explicit bound | `CommandScope`, `ICommandScopeResolver<T>`, registration member | one computation point in `ExecuteCoreAsync`, effective descriptor passed down | bound as today + per-product check | **chosen 2026-12-04** |
| D1-b bound as a count | as D1-a + constitution | as D1-a + existence at run time | count only | not chosen |
| D2 lazy load in the transaction | `ICommandContext` async load | context, commit, receipt dynamic | bound only | not chosen |

**Decision.** D1-a as a general Core/Platform feature (FR-001..FR-014). Details settled here:

1. **Once per execution, lazily.** The loop of `ExecuteCoreAsync` re-checks the fast replay and the guards each round (`:85-123`);
   the scope is computed the first time a round passes both, kept in a local, and reused by later rounds and by every attempt
   (`RunTransactionAsync` re-runs the lambda; the keys are computed once already, `:199-200`). Neither `TryReplayAsync` nor any replay
   path computes it (FR-003).
2. **Violation = module bug = INTERNAL, reported once.** The runner logs its own Error line (category `GameServer.Commands`, the
   output-limit precedent `CommandRunner.cs:407-419`) and throws `GameServerException(Internal)` marked with `ReportedFailure`, so the
   middleware adds no second line (row 17). A resolver that throws a non-`GameServerException` gets the middleware's standard
   `Unhandled exception.` line (one line, with the stack), like a handler bug.
3. **Canonical order.** Effective lists keep the bound's order (FR-005): the receipt (`SchemaVersions` is a dictionary built in load
   order, `ReceiptBuilder.cs:57`) and the key order do not depend on the resolver's list order.
4. **Unscoped = same instance.** `effective = registration.Descriptor` when `ScopeResolverType` is null: no allocation, no new branch in
   the transaction body; the golden test (FR-012) pins it. There is no receipt golden today (grep "golden" in `tests/`: wire and
   compact-state goldens only; `ReceiptParityTests` compares host vs kit sizes, `tests/GameServer.Platform.Web.Tests/
   ReceiptParityTests.cs`); the pin must be committed **before** the runner change (tasks T002).
5. **Startup validation.** The generic constraint of `ScopedBy<T>` makes a wrong request type a compile error; the registry still
   checks `ScopeResolverType` (a registration built with the `Type` constructor, or by reflection) and, for purity, refuses constructor
   parameters with the query-handler rule (`src/GameServer.Platform/Queries/QueryHandlerDependencies.cs:20-60`, used at
   `ModuleRegistryQueries.cs:103`) **[DEFAULT]**: a scope resolver that takes a store could make the scope depend on state.

**Traps.** `ModuleRegistry.ValidateCommands` iterates the modules' commands, not `_commandOverrides` (`:300-303`): the scope-type check
must also run on overrides (a `WithHandler` copy keeps the type, so checking the module's registration suffices — but say so in a
test). `CommandContextDouble` keeps its own `_descriptor` and `_aggregates` built at `Create` (`:61-108`): the kit must rebuild both at
freeze for a scope (FR-015..FR-017). `CommandContext` is also built by the kit's `DevCommandEntry` scratch context (`:451-459`) — pass
the effective descriptor there too.

## R2 — 023's read-only resolver vs. what Dead Gate needs (FR-020..FR-029, FR-040..FR-045)

**Facts.**

- 023 resolver: `IIapGrantResolver.ResolveAsync(IapGrantRequest, IIapGrantContext)` (`iap/IapGrantResolver.cs:15-24`), read-only
  context (`:40-61`, `IapGrantContext` `:64-90`), output checked (`:93-162`: empty, > 32, null, unknown resource, quantity, total over
  cap → `INTERNAL`). Product must be in `iap.json` (`iap/IapPurchaseHandler.cs:72-78`, 023 FR-043). Grants applied by the framework
  (`IapGrants.Apply`, `:162-180`) or parked (`:117-137`). Registration `IapModuleOptions.UseGrantResolver<T>(reads)`
  (`iapa/IapModuleOptions.cs:36-70`; refuses reads that are touched, empty or repeated), module registers the type transient
  (`iapa/IapModule.cs:73-78`), descriptor per instance (`IapModule.cs:56`, `iap/IapModel.cs:125-144`, `IapPurchaseHandler.Reading`
  `:56-60`).
- Dead Gate's command (`deadgate-server` `src/ZhPvp.Game/Store/StoreIapPurchaseHandler.cs:36-76`): product from `ConfigShopIap` at the
  player's chapter (`progress`), else `INVALID_RECEIPT`; claim `IapClaims.SourceType(store)` = `"iap_" + store` (`IapClaims.cs:9-19`,
  the framework's key); each row credited with `GameCash.Credit` (counts `CASH_EARNED` for an `Earned` source,
  `src/ZhPvp.Game/Rules/GameCash.cs:56-71`); a refusal → `Reject(error)` (rolls back the claim); `GameAudit.Record`; `payment` last.
  Descriptor Touches `wallet`, `inventory`, Reads `progress`, 1 claim (`:42-43`). Ledger `LedgerSource("store_iap", token, orderId)`
  (`:61`): the **token** in analytics (the framework moved to the payment transaction id in 019, LOG-05).
- 023 cannot express this: grants are applied by the framework (no `GameCash.Credit`, no game aggregate writes); the product must be
  in `iap.json`; over cap parks instead of refusing.

**Options.**

| Option | For | Against |
| --- | --- | --- |
| A. Replace 023's resolver by a self-granting one | one hook | breaks 023 users and parking for `iap.json` products; owner said keep |
| **B. Second, optional kind; per product exactly one path** | 023 unchanged byte-for-byte; Dead Gate moves product by product | two hooks to document |
| C. One interface with both modes | fewer types | a read-only implementation would carry write semantics; harder to keep 023 receipts identical |

**Decision.** B (owner decision 1). Both kinds may be registered (FR-040) **[DEFAULT]**: the read-only kind tunes `iap.json`
products, the self-granting kind owns products of a game table. Per product, `Plan` decides (FR-041). The self-granting path
shares verification, binding, claim, counts and `payment` with the `iap.json` path; it never parks (owner) and its rejection is a
normal rejection (client does not acknowledge; store re-presents or refunds). Interplay table: spec FR-042.

**Defaults taken here.**

- Purchase counts on both paths (FR-045): `IapState.PurchaseCounts` is the framework's per-product counter (023 FR-045); counting
  self-granting purchases costs one `pa_iap` read + write per purchase and keeps a first-purchase bonus game-state-free (the
  proposal's Q2 example "first purchase x2" would otherwise need a `rewards` write). Consequence: the self-granting scope always
  contains `iap`, so a plan has at most 3 Touches of its own; `iap` is refused in `mayTouch` / `mayRead` / plans (the framework owns
  it) and the wrapper context refuses `Set("iap")` (FR-027).
- Reject codes (FR-026): `ALREADY_GRANTED` would make `IapPurchases.ShouldAcknowledge` true for a rolled-back purchase
  (`ShouldAcknowledge = Committed || ALREADY_GRANTED`, 023 T016); `PURCHASE_PARKED` means "committed"; `OK` is no rejection; a
  non-200 code leaves the command-response contract — all four → `INTERNAL`.
- `granted` lines (FR-028) are not checked against `resources.json`: the wire `GrantedResource` is a label and a quantity, and a game
  may grant a non-resource (an unlock). Bounded (32) because it is stored in the receipt result.
- `ScopedBy` only with a self-granting resolver (FR-022): a deployment without one keeps the 023 registration object; nothing to scope.

**Trap.** `Plan` runs twice per execution (scope, then handler). Both must agree; the handler cannot see the scope. A resolver that
answers differently gets DAT-09/DAT-11 → `INTERNAL` (fail-safe). Documented as "Plan reads config only".

## R3 — Claim, ledger, payment and rejection on the self-granting path (FR-025..FR-029)

**Facts.**

- Claim: `EconomyOperations.ClaimExternalAsync(context, "iap_" + store, reference)` (`IapPurchaseHandler.cs:89-93`,
  `src/GameServer.Modules.Economy/EconomyOperations.cs:55-59`); key `extref::iap_{store}::{ref}` or hashed form
  (`EconomyOperations.cs:67-76`). Same key as Dead Gate's `IapClaims` (`"iap_" + store`): tokens granted by `store.iap_purchase` are
  `ALREADY_GRANTED` for `iap.purchase` after the migration.
- Ledger source of 023: `new LedgerSource("iap", IapAnalytics.TransactionId(purchase), orderId)` (`IapPurchaseHandler.cs:95-96`,
  `:114`; `IapAnalytics.cs:26-36`: `apple:{transactionId}`, `google:{orderId}` or `google:h:{sha256 of token}`). `LedgerSource` record:
  `src/GameServer.Modules.Economy/EconomyModel.cs:77`. Owner decision 3 = hand exactly this source to the resolver.
- `payment` last: "Entry index = number of grants (ledger entries come first): deterministic across transaction attempts"
  (`IapPurchaseHandler.cs:141-142`); outbox entry ids are `{receiptId}:{index}` (`CommandContext.cs:175-179`). On the self-granting path
  the resolver's entries come first, then `payment`: deterministic as long as the resolver is (CMD-04).
- Rejection: `CommandOutcome.Reject(code, details)` → runner throws inside the attempt → rollback incl. claim markers and outbox
  (`CommandRunner.cs:321-326`, `ICommandHandler.cs:64-70`); a non-200 code becomes an error envelope (`CommandRunner.cs:215-218`).
- Claims are capped by `MaxClaimMarkers` (`CommandContext.cs:131-135`); a key reserved earlier by the same command answers
  `ThisPlayer` (`:125-129`). With `iap.purchase` at 1, any second claim by the resolver fails (Q6 deferred, no code needed).
- Reporter: `IIapReporter` (`iap/IIapReporter.cs`, default bodies for r1 members), metrics on meter `GameServer.Iap` (023 T013).

**Decision.** FR-025..FR-029 as written in the spec. The handler keeps one claim and one `payment` per purchase for both paths; the
resolver sees a wrapper context (internal `IapSelfGrantContext`) that only refuses `Set("iap")`; the rest (DAT-09/11 against the
scope, DAT-04 claims, audit count for a Player command = 0) is enforced by the runner's own context.

## R4 — Startup check per product and the "both places" question (FR-043, FR-050..FR-052)

**Facts.**

- `IStartupCheck` (`src/GameServer.Platform/StartupChecks.cs:23-26`): created per start, fault-isolated; config through
  `GameConfigStatus` (skip when not `Loaded`), catalogs through `TryGetCatalog` (`:17-21`); provision mode skips config-reading checks
  with a warning; `--check-config` runs none (021, `GameServer.Platform.Web/Hosting/ConfigCheckRunner.cs:15`). The IAP module
  already registers one (`IapSecretSourcesCheck`, `iapa/IapModule.cs:65-68`).
- The `iap.json` key rule: `IapConfigRules.IsValidKey` (`iap/IapConfigRules.cs:104-114`; store `google`/`apple`, id 1..128).
- Proposal Q5 example: a `ConfigShopIap` row granting an item whose plan forgot `inventory` → without the check, 500 at the first
  purchase (paid, not acknowledged, refunded by Google after 3 days). **Correction:** under D1-a the bound of `iap.purchase` always
  contains `inventory` (023 Touches), so a plan that *omits* it is still inside the bound; the startup check catches plans that name
  something *outside* the bound, not omissions. Omissions are prevented by building the plan from the product's resources with the
  public helper (proposal Q7, FR-055) and by a kit test per product; a dry run of `GrantAsync` at startup is impossible (it needs
  player state) — follow-up candidate: a kit helper that runs every listed product against default state.

**Options for Q8 (product in `iap.json` and in the resolver).**

| Option | For | Against |
| --- | --- | --- |
| Resolver wins (proposal) | gradual move needs no `iap.json` edit | two prices for one product, the `iap.json` one silently dead; a typo in the table moves a live product without notice |
| **Startup error** | one source of truth per product, caught at deploy | the deploy that moves a product must also remove it from `iap.json` (same config change) |
| `iap.json` wins | `iap.json` stays authoritative | the resolver's product is silently ignored |

**Decision.** Startup error **[DEFAULT]** (FR-043); `Plan` still wins at run time (kit, unlisted product), so the behaviour is
deterministic where the check cannot run. The check (FR-050) reuses the runner's scope helper, so a startup line and a run-time
violation read the same.

## R5 — Test kit (FR-015..FR-019)

**Facts.** `CommandContextDouble` (526 lines) builds the aggregate map once at `Create` (`:96-107`), keeps `_descriptor` readonly
(`:39`), freezes at the first context call (`Configure` guard `:509-519`, `Inner` `:445`), measures writes over `Descriptor.Touches`
(`:403-420`) and the receipt over `Descriptor.Touches ∪ Reads` (`AccountCreationCheck.cs:160`). TestKit may use only allow-listed
Platform internals (`tests/GameServer.Architecture.Tests/TestKitArchitectureTests.cs`). 023 found that `Create` already runs the given
module instance's `Describe()` (023 T044), so `new IapModule(o => …)` gives the bound.

**Decision.** `WithScope(CommandScope)` and `WithScopeOf(resolver, request)` (resolved at freeze with the double's config),
`Descriptor` = effective, `BoundDescriptor` = registration's, aggregates restricted at freeze; violations reuse `CommandScopes.Apply`
(allow-list +1). No automatic scope for a scoped registration without `WithScope*` (the kit has no DI to build the resolver)
**[DEFAULT]**; the IAP scope resolver is public (`IapPurchaseScope`) so tests build it directly.

## R6 — FG-044 / FG-045 remainder and the resource → aggregate helper (FR-055..FR-057)

**Facts.**

- Public after 023: `IStoreReceiptVerifiers` (`Find`, `Stores`, `UsesFakeVerifiers`; `iap/IapVerification.cs`),
  `IapVerification.VerifyAsync`, instance `IapOptions.UsesFakeVerifier(GameServerOptions)` and static `AllowsFakeVerifier`
  (`iapa/IapOptions.cs:20-31`), the JSON key ways and aliases (`IapModuleOptions.GoogleServiceAccountJsonKeys`, `:79-105`).
- Dead Gate still copies the rule as `GameStoreVerifiers.UsesFakeVerifier(bool? useFakeVerifier, bool allowsDevelopmentTools)`
  (`src/ZhPvp.Game.Adapters/Iap/GameStoreVerifiers.cs:40`) and calls it **before options are bound** on the raw key
  (`src/ZhPvp.Host/Iap/GoogleServiceAccountJson.cs:134-146`). The 023 migration (step 6) deletes that host file; an instance method
  needs a bound `IapOptions`, so a host that keeps a pre-binding check still has no public rule. The proposal's signature (§7):
  `UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer)`.
- Resource → aggregate: private branch in `EconomyOperations.Apply` (`EconomyOperations.cs:130-139`) and `Balance` (`:36-42`);
  `ResourceKind` (`EconomyModel.cs:19`), `EconomyAggregates.Wallet/Inventory` (`EconomyModel.cs:62-65`).

**Decision.** Add only the static overload (FR-057; the instance method delegates) and `EconomyAggregates.For` / `TouchesFor`
(FR-055), used by `Apply` and `Balance`. Nothing else of FG-044 / FG-045 is missing.

## R7 — FG ids and the Dead Gate migration (FR-070)

| FG | State at 023 (`docs/releases/v0.8.0.md` "Fixed FG ids") | After 024 |
| --- | --- | --- |
| FG-057 | open | **fixed** (self-granting resolver + D1-a scope) |
| FG-055 | open (proposal (1) verifier choice and (3) request check / 503 mapping already public in 023: `IStoreReceiptVerifiers`, `IapVerification.VerifyAsync`) | **fixed**: (4) resolver in `iap.purchase` removes the need for (2) public claim / payment helpers (proposal §13: "nếu resolver vào framework, đề xuất (1)–(3) của FG-055 không còn người dùng") |
| FG-043 | listed fixed by 023 (read-only resolver) | its stated need (grant by chapter **with game code**, FG-043 workaround text) is met only now: the row says "023 + 024" |
| FG-044 | fixed by 023 | unchanged; Dead Gate can delete `GameStoreVerifiers.cs` once `store.iap_purchase` goes |
| FG-045 | fixed by 023 (all three parts: JSON key, public rule, message names) | + static rule overload for pre-binding host code (FR-057) |

Dead Gate files to delete after the tag (proposal §11, checked at `8fe51a4`): `StoreIapPurchaseHandler.cs` (→ resolver),
`IapClaims.cs`, `GameStoreVerifiers.cs`, `IapPurchaseMapping.cs`, the `store.iap_purchase` descriptor / map / route constant / proto
messages, the cross-route test and the claim-namespace scan test, the FG-044 / FG-055 markers; `GameCash.Classification` entry
`store_iap` → `iap` (`GameCash.cs:64`). Checklist: `release-notes-draft.md`.

## R8 — Cross-cutting constraints

- **Wire / SDK:** unchanged (`IapPurchaseResult.granted` already carries the list, proposal §0). New codes: none. `ShouldAcknowledge`
  needs no change: a resolver rejection is not committed.
- **Receipts:** no new field; the scope is not stored (FG-051 wants smaller receipts); replay needs only `receipt.Aggregates`.
- **Performance:** unscoped commands: one null check per execution. Scoped: one resolver creation + `Resolve` outside the transaction,
  one small `CommandDescriptor` per execution. Gate re-measures the burst (LoadTest) against 023 (gate G9 numbers in
  `docs/releases/v0.8.0.md` "Gate run 2026-12-04": NVMe 6.1/9.3/11.2 ms p50/p95/p99).
- **Couchbase:** no new collection, no `--provision` change; scoped keys go through the same `GetManyAsync`, including
  `Couchbase:UseGetMulti` mode (PCR platform §2): a VERIFY row runs both.
- **Baseline:** 023 end 3 700 tests (in-memory 3 567 / 133 skipped; File same), gate fixes since (`93a2b61`, `0d0fa41`, `24a9374`) —
  T001 records the current numbers.
- **Docs to update:** `docs/pcr/platform.md` §2, §3, §10; `docs/pcr/iap.md` (Luồng, Lỗi, new section, Kiểm khi khởi động);
  `docs/pcr/economy.md`; `docs/guides/consumer-guide.md` §5, §17; `docs/guides/module-authoring.md` §3, §6, §8; constitution: no
  change (R1); `docs/releases/v0.8.0.md` after review.

## R9 — Implementation notes (2026-12-04, recorded after the code)

Where the shipped code differs from the text above (each also in `tasks.md`):

- **`CommandScopes` is public** (`GameServer.Platform.Commands`), not internal (T011): the IAP adapter's per-product startup check
  (FR-050) applies the runner's exact rule and the adapter has no `InternalsVisibleTo` to Platform. One rule, three callers (runner,
  kit, startup check); the planned kit allow-list change (FR-018) became unnecessary.
- **`IapPurchaseHandler.Bound` drops touched ids from Reads** (T041): a read-only resolver read that `mayTouch` also names is
  loaded once, as a touch (still readable); FR-022 was silent and the runner refuses an id in both lists.
- **`IapConfigRules.IsValidKey` is public** (the adapter's startup check and the sample's `stage_packs.json` rule use the same key rule).
- **Startup check plans twice per product**: once for the "no plan" line, once through `IapPurchaseScope` (so a plan problem reads
  like the run-time failure). `Plan` is pure by contract and this runs at startup only.
- **Golden / coexistence harness in `tests/SampleGame.Tests`** (T003, T044) instead of `Platform.Web.Tests`: that project references
  the IAP module and the sample; the parked scenario is a second `gems_100` with a gem cap of 100.
- **Sample HTTP tests use the committed `samples/SampleHost/config`** (`GameHttp.StartSampleHostAsync`): `tests/Shared/config` stays
  without `stage_packs.json`, so no config-version pin changed; only the catalog count (`ConfigBundleTests`, "5 catalogs") and the
  declared-catalog list (`ConfigCatalogArchitectureTests`) moved.

## R10 — Review r1 (2026-12-04, tech-lead review "ship with fixes")

| Finding | What changed |
| --- | --- |
| S1 — a product `Plan` answers for but `Products` omits could also sit in `iap.json` (startup passed, `Plan` wins at run time, the `iap.json` row silently dead: FR-043 / BC-3) | `IapSelfGrantingProductsCheck` also plans every `iap.json` key `Products` does not list; a non-null plan is the overlap line with `(Plan answers for it although Products does not list it)` appended. Startup now plans each `iap.json` key once (pure `Plan`, startup only). |
| S2 — guide said a rejected self-grant is granted "once the player has room" | Caveat in consumer guide §17.6, PCR iap (error table row, "Từ chối") and the draft: Google refunds a purchase left unacknowledged for 3 days, so a player who stays at the cap loses it; the game shows a "make room" prompt on a resolver rejection. Consistent with the reporter line ("presents the purchase again or refunds it"). |
| S3 — FR-027 tested only on the kit | HTTP test on both stores: the resolver writes `wallet` and a `payment` outbox entry, then throws → 500 `INTERNAL`, no claim marker, wallet / `purchaseCounts` / analytics unchanged; the same token with a working grant → `OK`. |
| N1 — a throwing `Plan` skipped every remaining product | Each `Plan` call of the check is wrapped: one line on that product (`could not be planned: Plan threw …`), the rest is still checked. `Products` or the constructor throwing keeps the one "could not be checked" line. |
| N2 — the scope-resolver constructor rule could not see the concrete self-granting resolver (`IapPurchaseScope` takes the interface) | New startup check `IapSelfGrantingResolverDependenciesCheck` (module, runs in provision mode too) applies `ConstructorDependencies.Refused` to the concrete type, one line per refused parameter. `ConstructorDependencies` became public with `[EditorBrowsable(Never)]` for that (same reason as `CommandScopes`, R9: the adapter has no access to Platform internals). |
| N3 — FR-044 byte identity when a read-only resolver read is also in `mayTouch` | **Documented, not changed.** With read-only reads `[a, b]` and `b` in `mayTouch`, the bound has `b` in Touches and `a` in Reads, and the runner keeps the bound's order (Touches, then Reads), so an `iap.json` purchase loads `[…, b, a]` and its receipt's `schemaVersions` lists `b` before `a` where 023 had `a, b`. Same set, same keys read, same answer, state, outbox and parking; only the key order inside `schemaVersions` differs (receipts are read by key, replay is unaffected). No small fix keeps 023's order: a touched id always precedes every read in the bound's order, and making the effective order follow the resolver's order would drop the FR-005 rule for every scoped command. Byte identity holds whenever no read-only read is in `mayTouch`, or the touched ones come first. Also in PCR iap ("Bound và scope theo request"). |
| N4 — `Plan` disagreeing between the scope and the handler surfaced as a misleading DAT-09 / DAT-11 | Core `ICommandContext.Scope` (default member: null) — the effective scope of a scoped command, null when unscoped; the runner's context and the kit double expose it, the self-grant wrapper forwards it. `IapSelfGrant.RunAsync` compares plan Touches + `iap` and plan Reads with it (as sets) before `GrantAsync`: `IAP self-granting resolver <T> returned a plan different from the request's scope (plan …; scope …) for '<store>:<id>'. Fix: Plan must be pure: … (FG-057).` → `INTERNAL`. The other direction (scope planned, handler `Plan` null) was left open here and closed in review r2 (R11). |
| N5 — `gemPerStage` bounded by the gem cap, not `gemPerStage × maxStage` | Rule `sample.stage_packs` refuses `gemPerStage × battle.json maxStage > gem maxQuantity` (division, no overflow); the sample config (100 × 3 ≤ 1 000 000) stays valid. |
| N6 — `CommandScopes` public | XML remark (framework helper shared by runner, kit and startup checks, not a module extension point) and `[EditorBrowsable(EditorBrowsableState.Never)]`; `LineTemplate` / `Describe` stay internal. |

## R11 — Review r2 (2026-12-04, tech-lead re-review "ship", two nits)

| Finding | What changed |
| --- | --- |
| A scope planned by the resolver, then a null `Plan` in the handler: an unknown product answered 200 `PRODUCT_NOT_CONFIGURED` with a misleading "missing from iap.json" line (an `iap.json` product would take the `iap.json` path on the plan's scope) | The handler takes `IapPurchaseScopeSettings` (optional, last parameter; the module registers it with the self-granting resolver; null = no read-only reads, the kit pattern of 17.6). When its `Plan` answers null and `ICommandContext.Scope` is not the `iap.json` path's scope (`IapPurchaseScope.CatalogScope(settings)`, the one builder of that scope; compared as sets), it throws `IAP self-granting resolver <T> returned no plan although the request's scope came from one (scope …; the iap.json path's scope is …) for '<store>:<id>'. Fix: Plan must be pure: … (FG-057).` → `INTERNAL`, nothing committed, before the account binding and the claim, whether or not `iap.json` lists the product. No cleaner signal exists: the context exposes only the effective lists (rebuilt by the runner), and a scope origin flag would be a Core change. Corner: a plan whose scope equals the `iap.json` path's (Touches `wallet` + `inventory`, Reads exactly the read-only resolver's) cannot be told apart; that purchase takes the `iap.json` path on exactly the aggregates that path loads. |
| Kit: `CommandContextDouble.Scope` built the inner context, so reading it before `WithConfig` / `Seed` made the next configure call throw "already in use" | `Scope` no longer freezes the double: before the freeze it returns the effective scope of `WithScope` (null on the bound). With a pending `WithScopeOf` it still resolves the scope, which freezes the double like its first context call (the resolver runs once, with the config set so far) — documented in the XML doc; resolving without freezing would run the resolver twice or with a config that may still change. |
