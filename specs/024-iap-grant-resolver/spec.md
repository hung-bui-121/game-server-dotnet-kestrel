# Feature Specification: IAP self-granting resolver and per-request command scope (slice 024)

**Feature Branch**: `024-iap-grant-resolver` (from `023-iap` @ `f252b9a`; first commit on the branch `d1b38f5`, owner decisions)

**Created**: 2026-12-04

**Status**: Draft

**Input**: Improvement round 2, owner decisions 2026-12-04 (`AgentMemories/features/improve-r2/00_summary.md`, section "Slice 024"),
game proposal `D:\mpsworkspace\deadgate-server\docs\framework-feedback\FG-057-iap-grant-resolver.md` (written against `v0.7.0`, read
at `deadgate-server` `8fe51a4`, read-only) and friction log entries FG-057, FG-055, FG-043, FG-044, FG-045 of the same repository.
Research with file:line against the **current** code (023 HEAD): `research.md`.

## Owner decisions (2026-12-04, binding)

1. **Add a self-granting resolver mode; keep 023's read-only resolver and parking.** The game sells products that `iap.json` does not
   list; the framework verifies, chooses the path by product (`Plan`), claims the token once (shared `extref::iap_<store>::<token>`
   namespace), calls the game's `GrantAsync` with a writable context; the game grants itself; a game `Reject` rolls back claim + state
   + outbox (no parking on that path); a throw is 500; the framework writes `payment` after the resolver's outbox; wire unchanged.
2. **Scope D1-a**: general Core API `CommandScope` + `ICommandScopeResolver<TRequest>` + `.ScopedBy<T>()`; the runner computes the
   scope once per execution after the replay and guard paths and before the transaction, checks it against the descriptor (the
   **bound**), and the effective descriptor drives everything after. Commands without `ScopedBy` behave byte-for-byte as before.
3. **Ledger source always `iap`**: the framework hands the resolver `LedgerSource("iap", <payment transaction id>, <order id>)`.
4. **Included**: startup check per product, public resource → aggregate helper, public `UsesFakeVerifier` (only what 023 lacks).
   **Deferred**: resolver claim markers (proposal Q6). Product in both places (Q8): this spec takes a default (FR-043).

## Scope note (verified on `024-iap-grant-resolver` @ `d1b38f5`, research 2026-12-04)

- 023 already ships a **read-only** `IIapGrantResolver` (`src/GameServer.Modules.Iap/IapGrantResolver.cs:15-24`), registered with
  `new IapModule(o => o.UseGrantResolver<T>(reads))` (`src/GameServer.Modules.Iap.Adapters/IapModuleOptions.cs:36-70`): it returns
  grants the **framework** applies; the product must be in `iap.json` (`IapPurchaseHandler.cs:72-78`), a grant that does not fit is
  parked (`:108-137`). The descriptor of `iap.purchase` is built per module instance (`IapModel.cs:125-144`; Touches `wallet`,
  `inventory`, `iap`, Reads = declared reads, 1 claim, `IapPurchaseHandler.cs:56-60`).
- Dead Gate needs what 023 cannot do: products from a game table (`ConfigShopIap`), CASH credited through **game code**
  (`GameCash.Credit`, lifetime counter FG-049), over cap = **refuse and roll back the claim**. Today it runs a parallel command
  `store.iap_purchase` that copies the IAP pipeline (`deadgate-server` `src/ZhPvp.Game/Store/StoreIapPurchaseHandler.cs`, 77 lines;
  `IapClaims.cs`, `GameStoreVerifiers.cs`, `IapPurchaseMapping.cs`).
- The set of aggregates of a command is fixed by its registration: the runner takes `registration.Descriptor`
  (`src/GameServer.Platform/Commands/CommandRunner.cs:66-67`, `:198-200`, `:298`), builds the keys once (`:199-200`), passes the
  descriptor to `CommandContext` (`:319`; DAT-09 `CommandContext.cs:85-89`, DAT-11 `:208-214`), commits over its Touches (`:338`),
  checks audit with it (`:356`) and records the loaded set as `SchemaVersions` (`:461`, `ReceiptBuilder.cs:57`). Replay uses the
  receipt only (`:471-523`). `ReplaceHandler` keeps the descriptor (`CommandRegistration.cs:95-96`, `ModuleRegistry.cs:98-120`).
- The IAP ledger reference is the payment transaction id, never the token (`IapPurchaseHandler.cs:95-96`, `:114`; slice 019).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A command loads and writes only what one request needs (Priority: P1) — Core D1-a

A module author declares the widest set of aggregates a command may use (the bound) and a pure scope resolver that narrows it per
request from the request and the game config. The runner loads, checks and commits only the narrowed set.

**Acceptance Scenarios**:

1. **Given** a command without `ScopedBy`, **When** it runs, **Then** the stored receipt and the keys read in the transaction are
   byte-for-byte those of 023 (golden test) (FR-001, FR-012).
2. **Given** a scoped command whose scope is a strict subset of its bound, **When** it runs, **Then** the transaction reads only the
   scope's documents and the receipt; `Set` of a bound aggregate outside the scope answers 500 (DAT-09) and `Get` of one answers
   500 (DAT-11); the receipt's `SchemaVersions` is the scope set (FR-005..FR-008).
3. **Given** a scope outside the bound (an id not in the bound, Touches empty, more than 4, repeated, a Read also in Touches), **Then**
   the answer is 500 `INTERNAL` before any document is read or written, and the log has exactly one Error line with `Fix:` (FR-004).
4. **Given** a committed request, **When** it is resent, **Then** the scope resolver does not run (every replay path); **Given** a
   transaction that runs several attempts or insert-race rounds, **Then** the scope resolver ran once (FR-003).
5. **Given** a registration whose `ScopedBy` type does not resolve scopes for the command's request type, or `ReplaceHandler` on a
   scoped command, **Then** the start fails with one line, resp. the replacement keeps the scope resolver (FR-009, FR-010).

### User Story 2 - A game sells a product from its own table and grants it with game code (Priority: P1) — FG-057

Dead Gate sells CASH packs listed in `ConfigShopIap` through the framework's `iap.purchase`, valued by the player's chapter, credited
with `GameCash.Credit`, refused and rolled back when over a cap.

**Acceptance Scenarios**:

1. **Given** `new IapModule(o => o.UseSelfGrantingResolver<T>(mayTouch: [wallet, inventory], mayRead: [progress]))` and a verified
   purchase of a product `T.Plan` answers for, **When** `iap.purchase` runs, **Then** the framework claims the token, calls
   `T.GrantAsync` with the ledger source `iap` / payment transaction id / order id, commits what the resolver wrote with the claim,
   the purchase count, the receipt and the `payment` record (after the resolver's outbox entries), and `granted` is the list the
   resolver returned (FR-020..FR-028).
2. **Given** that purchase, **When** the transaction runs, **Then** only the plan's aggregates (plus `iap`) are loaded: a CASH-only
   pack does not read `inventory` (FR-024).
3. **Given** a resolver `Reject(QUANTITY_LIMIT_EXCEEDED)`, **Then** the answer is that code with nothing committed — claim, state,
   outbox — and `IapPurchases.ShouldAcknowledge` is false; once the player has room, the same token is granted `OK` (FR-026).
4. **Given** a resolver that throws, **Then** 500 `INTERNAL`, nothing committed, claim free (FR-027).
5. **Given** a token already claimed (by either path or by Dead Gate's old `store.iap_purchase`), **Then** `ALREADY_GRANTED` with
   `granted_to`, and the resolver is not called (FR-025, FR-041).
6. **Given** a resend with the same request id, **Then** replay of the committed answer; neither the scope nor `GrantAsync` runs
   (FR-003, FR-025).

### User Story 3 - Read-only and self-granting resolvers live together (Priority: P1) — FG-057, FG-043

1. **Given** a deployment with none, the read-only one, the self-granting one or both, **Then** each product goes exactly one way:
   the self-granting path when its `Plan` answers, else the `iap.json` path of 023 (with the read-only resolver and parking when
   registered); a product on neither → `PRODUCT_NOT_CONFIGURED` (FR-040, FR-042).
2. **Given** a host with the self-granting resolver, **When** an `iap.json` product is bought, **Then** the receipt, keys read,
   answers and parking are byte-for-byte those of the same host without it (FR-044, SC-003).
3. **Given** purchases on both paths, **Then** `PurchaseCount` counts both (FR-045).

### User Story 4 - A misconfigured self-granting product never reaches a paying player (Priority: P2)

1. **Given** a product the resolver lists whose plan names an aggregate outside the bound (an aggregate not in `mayTouch` /
   `mayRead`, `iap`, or more than 3 Touches of its own), **Then** the host does not start; one line names the product, the plan and
   the bound (FR-050, FR-051). A plan that **omits** an aggregate its `GrantAsync` then writes (an item pack whose plan forgot
   `inventory`) is inside the bound and is caught only at the first purchase (DAT-09 → `INTERNAL`, not acknowledged): plans are built
   with `EconomyAggregates.TouchesFor` (FR-055) and covered by a kit test per product (documented, FR-062).
2. **Given** a product listed by the resolver and also present in `iap.json`, **Then** the host does not start (FR-043, [DEFAULT]).
3. **Given** a listed product whose `Plan` is null, **Then** the host does not start (FR-051).

### User Story 5 - Tests of scoped commands run in the kit (Priority: P2)

1. **Given** `CommandContextDouble.Create(...).WithScope(scope)` or `.WithScopeOf(resolver, request)`, **Then** `Get`/`Set` outside
   the scope throw the runner's DAT-09/DAT-11 exceptions, and `CheckCommit` / `PreviewCommit` follow the effective Touches; the
   receipt size equals the host's for the same run (FR-015..FR-018).

### User Story 6 - Plans are built from config without copying framework rules (Priority: P3)

1. **Given** a game resource id, **Then** `EconomyAggregates.For(resources, id)` answers `wallet` for a currency and `inventory` for an
   item, with the same rule `EconomyOperations.Grant` uses (FR-055).
2. **Given** host code that must know the verifier choice before options are bound, **Then** the public static
   `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)` is the one rule (FR-057).

### Edge Cases

- `Plan` answers differently for the scope and for the handler (impure resolver): the handler sees a context of the scope's plan, a
  write outside it is DAT-09 → `INTERNAL`, nothing committed (documented "Plan must be pure").
- A verified purchase whose verification is invalid: the scope is the `iap.json` scope without calling `Plan`; the handler answers
  `INVALID_RECEIPT` first.
- Resolver tries a second claim marker: `MaxClaimMarkers` stays 1 → `InvalidOperationException` (DAT-04) → `INTERNAL` (Q6 deferred).
- Resolver writes `iap`: refused by the context wrapper (`InvalidOperationException`) → `INTERNAL`.
- Resolver rejects with `ALREADY_GRANTED`, `PURCHASE_PARKED`, `OK` or a non-200 code: `INTERNAL` (FR-026): those codes would make the
  client acknowledge a purchase nothing was committed for, or would leave the command-response contract.
- Resolver returns more than `IapGrantRequest.MaxGrants` (32) granted lines, a null line, an empty resource or a quantity below 1:
  `INTERNAL`, nothing committed (FR-028).
- Scope resolver throws `GameServerException`: that code is answered (nothing read or written); any other exception: `INTERNAL`.
- Config changes between instances during a deploy can give two instances two scopes for one product: harmless (each execution is
  independent; the claim decides the winner).
- A transaction re-run after an insert race (`DocumentExists`/`StaleRead` rounds, `CommandRunner.cs:85-123`) reuses the computed scope.
- A `ReplaceHandler("iap.purchase", …)` with the self-granting resolver registered: the replacement runs under the effective scope.
- A store purchase claimed earlier by Dead Gate's `store.iap_purchase` (`extref::iap_google::{token}`): `ALREADY_GRANTED` (same key).

## Requirements *(mandatory)*

### Per-request command scope (Core + Platform, D1-a)

- **FR-001** Core (`src/GameServer.Core/Commands/`), new file `CommandScope.cs`:
  `public sealed record CommandScope(IReadOnlyList<string> Touches, IReadOnlyList<string> Reads)` and
  `public interface ICommandScopeResolver<in TRequest> { CommandScope Resolve(TRequest request, IGameConfig config); }` with XML doc:
  runs once per execution, outside the transaction, after the replay and guard paths; must be pure over `request` and `config` (no
  store, no clock, no randomness, no I/O); a `GameServerException` it throws is answered as is, any other exception is `INTERNAL`.
  `CommandDescriptor` XML doc: "the bound of the command: the scope of a request is the bound itself, or the narrower set its scope
  resolver returns" (`CommandDescriptor.cs:5-8`); no member of `CommandDescriptor` changes.
- **FR-002** `CommandRegistration`: public `Type? ScopeResolverType` (null = unscoped, the 023 behaviour); public virtual
  `CommandScope ResolveScope(object scopeResolver, object request, IGameConfig config)` (base throws `NotSupportedException`; the typed
  registration casts and calls `Resolve`); `WithHandler` copies `ScopeResolverType`; new public constructor
  `CommandRegistration<TRequest, TResult>(CommandDescriptor, Type handlerType, Type? scopeResolverType)` (the 2-argument one stays);
  fluent `CommandRegistration<TRequest, TResult>.ScopedBy<TScope>() where TScope : class, ICommandScopeResolver<TRequest>` returning a
  new registration (`Command.Define<TReq, TRes>(d).HandledBy<H>().ScopedBy<S>()`). The constructor does not validate the scope type
  (FR-009 does, as a startup line).
- **FR-003** Runner (`CommandRunner.ExecuteCoreAsync`, `CommandRunner.cs:64-124`): for a scoped registration the effective descriptor
  is computed **once per execution**, lazily at the first round that passes the fast replay check (`:87-96`) and the guards
  (`:101-107`), and reused by every later round (`DocumentExists` / `StaleRead`, `:109-122`) and every transaction attempt. The scope
  resolver is created with `ActivatorUtilities.CreateInstance(services, ScopeResolverType)` and called with `invocation.Request` and the
  runner's `IGameConfig`. `TryReplayAsync` (`:128-161`), the fast replay path and the in-transaction replay (`:303-311`) never run it.
  Guards keep receiving the bound descriptor.
- **FR-004** Scope rule (one internal Platform helper, `CommandScopes.Apply(bound, scope, resolverType)` in
  `GameServer.Platform.Commands`, used by the runner and the kit): scope Touches non-null, 1..`CommandDescriptor.MaxTouches`, distinct,
  each in the bound's Touches; scope Reads non-null, distinct, none in the scope's Touches, each in the bound's Touches ∪ Reads.
  Violation → the runner logs **exactly one** Error line on category `GameServer.Commands`:
  `Command {Operation} scope from {ResolverType} is outside its declared bound: {problem}. Fix: return only aggregates the command
  declares, or declare the aggregate in the command's Touches/Reads (DAT-09).` (`{problem}` names the offending id(s), the scope and
  the bound) and throws `GameServerException(CoreErrorCodes.Internal)` marked with `ReportedFailure.Mark` (so `ExceptionMiddleware`
  adds no second Error line, `ExceptionMiddleware.cs:47-52`). Nothing is read in the transaction, nothing written; the metric records
  `INTERNAL` (`CommandRunner.cs:52-56`).
- **FR-005** The effective descriptor = `new CommandDescriptor(bound.Operation, touches, reads, bound.MaxClaimMarkers, bound.Profile,
  bound.Permission)` where `touches` = the bound's Touches **in bound order** filtered to the scope, `reads` = the bound's
  Touches-then-Reads **in that order** filtered to the scope's Reads **[DEFAULT]** (canonical order: the receipt and the key order do
  not depend on the order the resolver returns). For an unscoped registration the effective descriptor **is** `registration.Descriptor`
  (same instance).
- **FR-006** The effective descriptor replaces `registration.Descriptor` in `ExecuteTransactionAsync` / `RunAttemptAsync`: aggregate
  set and keys (`:198-200`), `CommandContext` (`:319`, DAT-09/DAT-11/DAT-04 checks), the commit loop (`:338`), `EnsureAudit` (`:356`),
  the Dev record (`:357-362`), the receipt (`:365`, `SchemaVersions` = loaded set, `:461`), the size checks (`:332`, `:368`) and the
  operation name of metrics (unchanged value). `EnsureCommittableCode` keeps the registration (`:330`).
- **FR-007** `CommandContext` DAT-09 / DAT-11 messages (`CommandContext.cs:87-88`, `:212-213`) gain, only when the effective
  descriptor is not the bound one, the suffix ` It is outside this request's scope (Touches [..], Reads [..]); the command's bound is
  Touches [..], Reads [..].` The context receives the bound as an optional constructor argument (null = unscoped, message unchanged).
- **FR-008** `updates` stay "written aggregates that are client-visible" (`CommandRunner.cs:275-282`): no change, a subset of the scope's
  Touches by construction.
- **FR-009** Startup (`ModuleRegistry.ValidateCommands`, `ModuleRegistry.cs:294-360`, and the `ReplaceHandler` overrides): a registration
  with `ScopeResolverType` must name a non-abstract class implementing `ICommandScopeResolver<RequestType>`; else one line
  `[module {owner}] command '{op}' is scoped by {type}, which does not implement ICommandScopeResolver<{RequestType}>. Fix: …`. Its
  constructor parameters follow the query-handler rule (`QueryHandlerDependencies.Forbidden`, `src/GameServer.Platform/Queries/
  QueryHandlerDependencies.cs:28-50`: no store, runner, writer, provider) **[DEFAULT]** — one line per refused parameter.
- **FR-010** `ReplaceHandler` on a scoped command keeps `ScopeResolverType` (via `WithHandler`); the replacement handler runs under the
  effective descriptor. Documented in module-authoring §6.
- **FR-011** Account creation, initializers and queries are unchanged (they never read `ScopeResolverType`).
- **FR-012** Golden pin: a Platform test stores, **before** the runner change, the exact receipt JSON and the ordered list of
  transaction read keys of a representative unscoped command (Touches 2, Reads 1, one claim, one analytics entry, a committed business
  code) run through `CommandRunner` with a fixed clock, actor and request id; the test stays green after the change.
- **FR-013** Constitution: principle I ("aggregate khai trong `CommandDescriptor.Touches` (≤ 4)", `constitution.md:8-10`) holds
  unchanged — every write is in the declared Touches; no amendment. PCR platform §2 states the scope rule.
- **FR-014** Docs: PCR platform §2 (transaction boundary: bound vs scope, the rule, the order), §3 (replay never computes a scope),
  §10 (extension point `ScopedBy`); module-authoring §3 (declare a scoped command), §6 (`ReplaceHandler` keeps the scope resolver).

### Test kit (Core D1-a)

- **FR-015** `CommandContextDouble.WithScope(CommandScope scope)` (configure-phase, like `WithConfig`): applies FR-004/FR-005 with the
  same helper; a violation throws `InvalidOperationException` whose message is the runner's FR-004 line. The double then holds only the
  scope's aggregates (`Get`/`Set` outside → the runner's DAT-11/DAT-09 exceptions, FR-007 text).
- **FR-016** `CommandContextDouble.WithScopeOf<TRequest>(ICommandScopeResolver<TRequest> resolver, TRequest request)`: stores both and
  resolves when the double freezes (first context call), with the double's config at that time; then as FR-015.
- **FR-017** `Descriptor` returns the effective descriptor (the bound when no scope is set); new `BoundDescriptor` returns the
  registration's. `CheckCommit`, `PreviewCommit`, the receipt measure and `ReceiptId` follow `Descriptor` (`CommandContextDouble.cs:111-
  115`, `:377-420`, `AccountCreationCheck.cs:160`), so they follow the effective Touches. A double without `WithScope*` behaves as in
  023 (bound), also for a scoped registration (documented: the runner would narrow).
- **FR-018** `TestKitArchitectureTests` allow-list gains `CommandScopes` (the one new Platform internal the kit uses).
- **FR-019** Docs: consumer guide §5 (kit: scoped command), module-authoring §8.

### Self-granting resolver (FG-057)

- **FR-020** Public types, business project `src/GameServer.Modules.Iap/`, new file `IapSelfGrantingResolver.cs`:

  ```csharp
  public interface IIapSelfGrantingResolver
  {
      IapGrantPlan? Plan(string store, string productId, IGameConfig config);          // pure; null = not sold by the resolver
      IEnumerable<IapProductKey> Products(IGameConfig config);                           // every product Plan answers for
      ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context);
  }
  public sealed record IapProductKey(string Store, string ProductId);
  public sealed record IapGrantPlan(IReadOnlyList<string> Touches, IReadOnlyList<string>? Reads = null);
  public sealed record IapSelfGrantRequest(VerifiedPurchase Purchase, IapGrantPlan Plan, LedgerSource Ledger, long PurchaseCount);
  public readonly record struct IapSelfGrantOutcome   // IsOk, Granted, Error, Details
  {
      public static IapSelfGrantOutcome Ok(IReadOnlyList<IapGrant> granted);
      public static IapSelfGrantOutcome Reject(ErrorCode code, IReadOnlyDictionary<string, string>? details = null);
  }
  ```

  XML doc: `Plan` and `Products` read config only (same answer every call in a process); `GrantAsync` is pure like a handler (CMD-04:
  runs once per attempt), writes only through the context (e.g. `EconomyOperations.Grant`, game code such as `GameCash.Credit`) with
  `request.Ledger`, must not claim, must not write `iap`.
- **FR-021** Registration (adapter project): `IapModuleOptions.UseSelfGrantingResolver<TResolver>(IEnumerable<string> mayTouch,
  IEnumerable<string>? mayRead = null) where TResolver : class, IIapSelfGrantingResolver`; read-back properties
  `SelfGrantingResolverType`, `SelfGrantingMayTouch`, `SelfGrantingMayRead`. `ArgumentException` when: called twice; `mayTouch` empty;
  an id empty or repeated (within or across the two lists); `iap` in either list (the framework's aggregate); a `mayRead` id that
  `iap.purchase` touches (`wallet`, `inventory`, `iap`, or one in `mayTouch`). Combinable with `UseGrantResolver` and
  `GoogleServiceAccountJsonKeys` in one `configure` lambda.
- **FR-022** Bound of `iap.purchase` when a self-granting resolver is registered: Touches = `wallet`, `inventory`, `iap` followed by the
  `mayTouch` ids not already listed; Reads = the read-only resolver's reads followed by the `mayRead` ids not already listed; 1 claim.
  Public static `IapPurchaseHandler.Bound(IReadOnlyList<string> readOnlyResolverReads, IReadOnlyList<string> mayTouch,
  IReadOnlyList<string> mayRead)`. More than 4 Touches or an unknown id → the existing startup lines (`ModuleRegistry.cs:318-328`).
  The registration is `.ScopedBy<IapPurchaseScope>()` **only** when a self-granting resolver is registered **[DEFAULT]**; without one the
  descriptor and registration are exactly 023's (`IapModuleDefinition.Describe(purchaseReads)`). `IapModuleDefinition.Describe` gains an
  overload with the self-granting bound; the route keeps `IapPurchaseHandler.Descriptor` (`IapRoutes.cs:15`). IAP module version
  `0.3.0` (informational).
- **FR-023** `IapPurchaseScope : ICommandScopeResolver<IapPurchaseCommand>` (public sealed, business project), constructor
  `(IapPurchaseScopeSettings settings, IIapSelfGrantingResolver? selfGranting = null)`; `IapPurchaseScopeSettings(IReadOnlyList<string>
  ReadOnlyResolverReads)` (public sealed record) registered as a singleton by the module. `Resolve`: an invalid purchase, or `Plan`
  null → the `iap.json` scope = Touches `wallet`, `inventory`, `iap`, Reads = the read-only reads (exactly the 023 descriptor);
  `Plan` non-null → Touches = plan Touches + `iap`, Reads = plan Reads. A plan with no Touches, a null list, or `iap` in its Touches or
  Reads → `InvalidOperationException` naming the resolver's full type and the product, with `Fix:` (→ `INTERNAL`, nothing read). The
  rest (subset of the bound, counts) is FR-004.
- **FR-024** The module registers `TResolver` transient (only through the option, like 023's read-only resolver,
  `IapModule.cs:73-78`), `IapPurchaseScopeSettings`, and the startup check of FR-050. `IapPurchaseHandler` gains a last optional
  constructor parameter `IIapSelfGrantingResolver? selfGrantingResolver = null`.
- **FR-025** Order of `iap.purchase` (both paths): verified (`INVALID_RECEIPT`) → `plan = selfGranting?.Plan(store, productId, config)`
  → if `plan` is null and the product is missing from `iap.json` → `PRODUCT_NOT_CONFIGURED` → account binding
  (`PURCHASE_ACCOUNT_MISMATCH`, unchanged rule) → claim `extref::iap_{store}::{reference}` (`ALREADY_GRANTED` + `granted_to`) →
  `plan` non-null: self-granting path (FR-026); null: the 023 `iap.json` path unchanged (read-only resolver, never-fits check, fit
  check, grant or park, count, `payment`).
- **FR-026** Self-granting path: `count = IapState.PurchaseCounts[CountKey]` (before this purchase); `ledger = new LedgerSource("iap",
  IapAnalytics.TransactionId(purchase), orderId-or-null)` (the 023 `iap.json` path's source, `IapPurchaseHandler.cs:95-96`, `:114`);
  `outcome = await resolver.GrantAsync(new IapSelfGrantRequest(purchase, plan, ledger, count), wrapper)`.
  `Reject(code, details)` → `CommandOutcome.Reject(code, details)` (rollback of claim, state, outbox; no receipt; no parking) and
  `IIapReporter.SelfGrantRejected(...)`; the code must be HTTP 200 and none of `OK`, `ALREADY_GRANTED`, `PURCHASE_PARKED`
  **[DEFAULT]** — else `InvalidOperationException` naming the resolver → `INTERNAL`. `Ok(granted)` → increment the purchase count
  (`Set("iap")`), then `AddAnalyticsEvent(IapAnalytics.Payment, …)` (after every outbox entry of the resolver), then
  `CommandOutcome.Ok(new IapPurchaseResult(granted))` (`Parked` empty, `ParkedId` null).
- **FR-027** A resolver exception propagates (the runner answers 500 `INTERNAL`, nothing committed, claim free). The wrapper context
  (internal `IapSelfGrantContext : ICommandContext`) delegates every member to the command context except `Set` of `iap`, which
  throws `InvalidOperationException("… the iap aggregate belongs to the framework …")`. A second claim by the resolver fails on
  `MaxClaimMarkers = 1` (DAT-04, `CommandContext.cs:131-135`) → `INTERNAL`.
- **FR-028** `granted` validation: at most `IapGrantRequest.MaxGrants` (32) lines, no null line, `Resource` non-empty, `Quantity` ≥ 1;
  else `InvalidOperationException` naming the resolver → `INTERNAL`. Not checked against `resources.json` **[DEFAULT]** (the list
  reports what the game granted, which may be a game unlock; the wire type `GrantedResource` is a label + quantity). An empty list is
  allowed (a product that grants only game state).
- **FR-029** Reporter: new `IIapReporter.SelfGrantRejected(string playerId, string store, string productId, string transactionId,
  string code)` with an empty default body (023 r1 pattern); `IapReporter` logs Warning
  `iap purchase refused by the self-granting resolver: …` (no token) and counts `iap_self_grant_rejected_total{code}` on meter
  `GameServer.Iap`. Reported per attempt like 023 review r1 m6 (documented).

### How the two resolver kinds coexist (FG-057 decision 1)

- **FR-040** A deployment registers **zero or one of each kind**: none (023 without resolver), read-only only (023), self-granting
  only, or both **[DEFAULT: both allowed]** — they answer different questions (read-only: "how much does this `iap.json` product
  give"; self-granting: "which products does the game sell itself, and how"), and Dead Gate moves GOLD / Remove Ads to its table
  product by product.
- **FR-041** Per product exactly one path, decided by `Plan` only: non-null → self-granting path; null → `iap.json` path. The read-only
  resolver never runs for a self-granting product; the self-granting resolver's `GrantAsync` never runs for an `iap.json` product.
  Shared by both paths: verification, `INVALID_RECEIPT`, account binding, the claim key (so `ALREADY_GRANTED` / `granted_to` work
  across paths and across Dead Gate's old `store.iap_purchase` key), `PurchaseCounts`, the `payment` record, `ShouldAcknowledge`.
- **FR-042** Interplay table (normative):

  | Topic | `iap.json` path (023, unchanged) | Self-granting path (024) |
  | --- | --- | --- |
  | Product allow-list | key in `iap.json` | `Plan` non-null (and listed by `Products`, FR-050) |
  | Neither | `PRODUCT_NOT_CONFIGURED` (12004), before the claim | same |
  | Who writes resources | framework (`IapGrants.Apply`) | the resolver, through the context |
  | Over a cap | parked (`PURCHASE_PARKED`), never-fits / parking-full → `QUANTITY_LIMIT_EXCEEDED` | the resolver's `Reject(code)`; never parked |
  | `iap.deliver_parked`, `iap.discard_parked` | deliver / discard its parked entries | not involved (never parks) |
  | `PurchaseCounts` / `PurchaseCount` | incremented on commit | incremented on commit; given to the resolver as `IapSelfGrantRequest.PurchaseCount` |
  | `ALREADY_GRANTED` + `granted_to` | from the claim | same claim, same answer; resolver not called |
  | Account binding | before the claim | same |
  | `ShouldAcknowledge` | `OK`, `PURCHASE_PARKED`, `ALREADY_GRANTED` → true | `OK`, `ALREADY_GRANTED` → true; a resolver rejection → false |
  | Ledger source | `iap`, transaction id, order id | the same `LedgerSource`, handed to the resolver |
  | `MaxGrants` (32) | read-only resolver output | `granted` list |
  | Scope (when the self-granting resolver is registered) | `wallet`, `inventory`, `iap` + read-only reads (023 descriptor, Q9) | plan Touches + `iap`, plan Reads |
  | `iap.json` config rules | unchanged | not involved (`iap.json` may hold none of these products) |

- **FR-043** A product listed by the self-granting resolver **and** present in `iap.json` fails the start (FR-050 line)
  **[DEFAULT, proposal Q8]**: two price sources for one product cannot both be right, and the failure is caught at deploy, not at a
  purchase. At run time (kit, or a `Plan` answering for an unlisted product) `Plan` wins (FR-041), deterministically.
- **FR-044** With a self-granting resolver registered, an `iap.json` purchase is byte-for-byte the 023 purchase of the same host
  without it: scope = 023 descriptor (Touches order `wallet`, `inventory`, `iap`; Reads = read-only reads), same keys, receipt, answer,
  parking, outbox (proposal Q9: no narrowing of the `iap.json` path **[DEFAULT]**).
- **FR-045** `PurchaseCounts` counts committed purchases of both paths under the same key `{store}:{productId}`; the self-granting path
  therefore always touches `iap` (one more small document per purchase) **[DEFAULT]** — a first-purchase bonus needs no game state.
  Purchases made through Dead Gate's `store.iap_purchase` are not counted (migration note).

### Startup check per product

- **FR-050** When a self-granting resolver is registered, the module registers an `IStartupCheck` (internal
  `IapSelfGrantingProductsCheck`, adapter project) that skips with a warning when `GameConfigStatus` is not `Loaded` (and in provision
  mode, as every config-reading check, `StartupChecks.cs:17-21`), creates the resolver from the provider, and for each distinct entry of
  `Products(config)` adds one error line per problem:
  - the key is not `google`/`apple` + a product id of 1..128 characters (`IapConfigRules.cs:104-114` rule);
  - `Plan` returns null;
  - the plan is invalid (FR-023) or its scope breaks FR-004 against the bound (same helper as the runner, FR-004 text);
  - the product is also in `iap.json` (FR-043).
  Line form: `[module iap] self-granting resolver {FullName}: product '{store}:{productId}' {problem}. Fix: {fix} (FG-057).`
  A throwing `Products`, `Plan` or resolver constructor → one line naming the resolver (the check never throws, `StartupChecks.cs:17`).
- **FR-051** The runtime check (FR-004) stays as the safety net for products `Products` does not list.
- **FR-052** The check runs in serve mode; `--check-config` runs no `IStartupCheck` (021) — documented in PCR iap.

### Helpers (FG-044, FG-045 remainder; proposal Q4, Q7)

- **FR-055** Public `EconomyAggregates.For(ResourceCatalog catalog, string resource)` → `wallet` (currency), `inventory` (item),
  null (unknown); public `EconomyAggregates.TouchesFor(ResourceCatalog catalog, IEnumerable<string> resources)` → the distinct
  aggregates in the order `wallet`, `inventory` (`ArgumentException` naming an unknown resource). `EconomyOperations.Apply` and
  `Balance` (`EconomyOperations.cs:36-42`, `:130-139`) use `For` (one rule).
- **FR-056** PCR economy lists both helpers.
- **FR-057** Public static `IapOptions.UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer)` =
  `useFakeVerifier ?? AllowsFakeVerifier(gameServer)`; the 023 instance method `UsesFakeVerifier(GameServerOptions)`
  (`IapOptions.cs:31`) calls it. Nothing else of FG-044 / FG-045 is missing at 023 (research R6). The 023 truth-table test covers both.

### Sample and docs

- **FR-060** Sample game: optional config file `stage_packs.json` (not client-visible **[DEFAULT]**; Dead Gate's `ConfigShopIap` is)
  declared by `SampleGameModule` with a rule (keys `google:`/`apple:` + product id, `gemPerStage` 1..`gem.maxQuantity`, `potion`
  0..`potion.maxQuantity`) and a catalog; `samples/SampleHost/config/base/stage_packs.json` with `google:stage_pack` and
  `apple:stage_pack` (gem only) and `google:stage_bundle` (gem + potion); `StagePackResolver : IIapSelfGrantingResolver` in the
  business project `samples/SampleGame/SampleGame/` (new project reference to `GameServer.Modules.Iap`): plan Touches =
  `EconomyAggregates.TouchesFor(resources, pack resources)`, Reads `progression`; grant gem = `gemPerStage × stage` (+ potion) with
  `EconomyOperations.Grant(..., request.Ledger)`, a refusal → `Reject(code)`. `samples/SampleHost/Program.cs`:
  `.AddModule(new IapModule(o => o.UseSelfGrantingResolver<StagePackResolver>(mayTouch: [Wallet, Inventory], mayRead: [Progression])))`.
- **FR-061** End-to-end over HTTP with the fake verifier, in-memory and File (SC-002).
- **FR-062** Docs: PCR `iap` (flow with two paths, coexistence table FR-042, section "Resolver tự cấp" with types, order, codes,
  startup lines, kit recipe, test pointers; error table: resolver rejection row "acknowledge: no"), PCR platform (FR-014), PCR
  economy (FR-056), consumer guide §17.6 "Selling products from a game table" with an example compiled as a test (023 T046 pattern),
  §5 kit, module-authoring §3/§6/§8. `docs/releases/v0.8.0.md` gets a 024 section after review (T074).

### Release

- **FR-070** `release-notes-draft.md`: fixed FG list, BC table with migration, "unchanged" list, Dead Gate migration checklist
  (proposal §11 adapted to 023 + 024), VERIFY table, defaults.

## Breaking Changes

| Id | Change | Who notices | Migration |
| --- | --- | --- | --- |
| BC-1 | `IapPurchaseHandler` constructor gains a last optional parameter (`selfGrantingResolver`) | code compiled against 023 that calls the constructor without recompiling (binary) | recompile; source compatible |
| BC-2 | `ReplaceHandler` on a scoped command keeps the scope resolver: the replacement handler sees only the request's scope | a game that replaces `iap.purchase` **and** registers a self-granting resolver | declare what the replacement reads in the bound (`mayTouch` / `mayRead`) or do not replace |
| BC-3 | A product sold by the self-granting resolver must not be in `iap.json` (startup failure) | deployments opting into the resolver | remove the product from `iap.json` in the same deploy |

Additive (no break): `CommandScope`, `ICommandScopeResolver<T>`, `CommandRegistration.ScopeResolverType` / `ResolveScope` /
`ScopedBy` / new constructor, kit `WithScope` / `WithScopeOf` / `BoundDescriptor`, `IIapSelfGrantingResolver` and its records,
`IapModuleOptions.UseSelfGrantingResolver`, `IapPurchaseHandler.Bound`, `IapPurchaseScope`, `IapPurchaseScopeSettings`,
`IapModuleDefinition.Describe` overload, `IIapReporter.SelfGrantRejected` (default body), counter `iap_self_grant_rejected_total`,
`EconomyAggregates.For` / `TouchesFor`, static `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)`. Wire, SDK, error codes,
`payment` and `ledger` records: unchanged.

## Success Criteria

- **SC-001** Every unscoped command commits byte-for-byte as at 023 (golden receipt + read keys, FR-012) and the full suite is green
  on in-memory and File.
- **SC-002** The sample `stage_pack` purchase grants by stage over HTTP (in-memory and File), reads only `wallet`, `iap`,
  `progression` and the receipt, and its rejection over the gem cap leaves no claim, no receipt and no state change.
- **SC-003** With the self-granting resolver registered, `iap.json` purchases (granted and parked) store the same receipt bytes as
  without it.
- **SC-004** A product listed with a plan outside the bound, or listed in both places, stops the host before traffic with one line.
- **SC-005** Dead Gate can delete `store.iap_purchase`, `IapClaims.cs`, `GameStoreVerifiers.cs`, `IapPurchaseMapping.cs` and their
  FRAMEWORK-GAP markers (FG-044, FG-055) with no copy of a framework rule left (release-notes checklist, read against the game repo).
- **SC-006** Build 0 warnings; Couchbase items of the VERIFY table run on the gate machine.

## Assumptions

- [DEFAULT] Both resolver kinds may be registered together; per product `Plan` decides (FR-040, FR-041).
- [DEFAULT] Product in both `iap.json` and the self-granting resolver fails the start (FR-043, proposal Q8; the proposal suggested
  "resolver wins" — kept as the run-time rule only).
- [DEFAULT] The `iap.json` path keeps its full 023 set (no narrowing, proposal Q9).
- [DEFAULT] The self-granting path always touches `iap` for the purchase count (FR-045).
- [DEFAULT] Canonical bound order for effective Touches/Reads (FR-005).
- [DEFAULT] `ScopedBy` is applied to `iap.purchase` only when a self-granting resolver is registered (FR-022).
- [DEFAULT] Resolver rejection codes: HTTP 200 and not `OK` / `ALREADY_GRANTED` / `PURCHASE_PARKED` (FR-026).
- [DEFAULT] `granted` lines are not checked against `resources.json`; empty list allowed (FR-028).
- [DEFAULT] Scope resolver constructors follow the query-handler dependency rule (FR-009).
- [DEFAULT] Sample `stage_packs.json` is optional and not client-visible (FR-060).
- Owner decision: resolver claim markers deferred (Q6): `iap.purchase` keeps `MaxClaimMarkers = 1`.
- Unity package and `GameServerFrameworkVersion` stay `0.7.0` (round close); IAP module descriptor version `0.3.0` (informational).

## Out of Scope

Scope that depends on player state (proposal D2: loading inside the transaction); a bound given as a count (D1-b, constitution
change); resolver claim markers (Q6); per-product `whenFull` for the `iap.json` path (023 follow-up); refund / RTDN (IAP-03); any wire,
SDK or GM console change; scope resolvers for queries or account initializers; deleting Dead Gate's route (game ticket DG-488).
