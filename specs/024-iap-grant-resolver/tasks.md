# Tasks: 024 iap-grant-resolver

Spec: `spec.md`; research with file:line: `research.md`. Owner decisions 2026-12-04 (spec "Owner decisions"). Phases run in order
except where marked: phase 3 (helpers) touches only `EconomyModel.cs` / `EconomyOperations.cs` / `IapOptions.cs` and may run in a
worktree in parallel with phase 2; phases 1, 2 and 4 all touch `CommandRunner.cs`/`CommandContext.cs` or the kit double and must stay
sequential. Each phase ends with a commit and a green run of the projects it touches (checkpoint). Tests:
`DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File (`GAMESERVER_TEST_STORE=File`). Couchbase items: T072 (a local Couchbase EE
7.6.13 was used for the 0.8.0 gate on 2026-12-04; run them if it is still available, else they join the gate list).

## Phase 0 — Baseline and pins (before any production change)

- [x] T001 Record the baseline on `d1b38f5` (+ this spec commit): `--no-incremental` Release build 0 warnings; full suite totals on
  in-memory and File (023 end: 3 700 / 3 567 passed / 133 skipped, then gate fixes `93a2b61`, `0d0fa41`, `24a9374`). Done when:
  numbers written under this task. Effort S.
  — `db90558` (worktree `../gs-024-base`): build 0 warnings / 0 errors; in-memory 3710 / 3577 passed / 133 skipped / 0 failed; File 3710
  / 3576 / 133 / **1 failed** (`TelemetryTests.A_command_is_one_trace_from_http_to_the_runner_with_the_request_id`, a timing test under
  the full parallel run: the class passed 3 of 3 runs alone on File).
- [x] T002 Golden pin of an unscoped command (FR-012, SC-001), `tests/GameServer.Platform.Tests/Commands/CommandReceiptGoldenTests.cs`:
  a test module command with Touches 2, Reads 1, one claim, one analytics entry and a committed business code, run through
  `CommandRunner` on the in-memory store wrapped in `tests/GameServer.Platform.Tests/Infrastructure/RecordingStore.cs`, fixed clock,
  actor, player and request id. Assert (a) the stored `rcpt::` JSON equals the fixture `Fixtures/receipt-golden-unscoped.json`
  byte-for-byte, (b) the ordered keys of the transaction's `GetManyAsync` equal `Fixtures/receipt-golden-unscoped.keys.txt`. Fixtures
  generated **at this commit** (023 runner) with `UPDATE_GOLDEN=1` and committed. Done when: green on unmodified code; the fixture
  files are in the commit; a deliberate one-byte change to the fixture makes the test fail (checked once, reverted). Effort M.
  — `CommandReceiptGoldenTests` + `Infrastructure/GoldenFiles.cs` (`UPDATE_GOLDEN=1` writes, else byte compare from the source tree);
  `RecordingStore` gained `ReadKeys` and `Inserts`. Fixtures generated on `db90558` (023 runner): two transaction reads (bundle read,
  claim read). One-byte change of the fixture (`newRev` 1 → 2) made the test fail; restored.
- [x] T003 Golden pin of the IAP `iap.json` path (SC-003 preparation): same harness with `EconomyModule` + `IapModule()` +
  sample resources/iap config, `iap.purchase` of `google:gems_100` (granted) and of `google:starter_pack` with sword at 10 (parked),
  fake `VerifiedPurchase` with fixed token/order id. Fixtures `receipt-golden-iap-granted.json`, `receipt-golden-iap-parked.json`
  (+ keys). Done when: green on unmodified code, fixtures committed. Effort M. Depends on T002 (harness).
  — `tests/SampleGame.Tests/IapReceiptGoldenTests.cs` (SampleGame.Tests references the Platform.Tests harness and the IAP projects, so
  the T003/T044 harness lives there, not in Platform.Web.Tests). **Deviation (scenario):** the parked purchase is a second `gems_100`
  with the gem cap at 100 (same parked path as `starter_pack` with sword at 10, no seeding through a non-IAP command). Fixtures
  `tests/SampleGame.Tests/Fixtures/receipt-golden-iap-{granted,parked}.json` + `.keys.txt` generated on `db90558`.

Checkpoint 0: commit `test(platform): golden receipts and read keys of unscoped commands (024 T002-T003)`; Platform tests green.

## Phase 1 — Core scope API and runner (US1, FR-001..FR-014)

- [x] T010 Core types (FR-001, FR-002): new `src/GameServer.Core/Commands/CommandScope.cs` (`CommandScope`,
  `ICommandScopeResolver<in TRequest>` with the XML doc of FR-001); `CommandRegistration.ScopeResolverType`, virtual `ResolveScope`
  (base `NotSupportedException`, typed override casts and calls `Resolve`), new 3-argument constructor, `ScopedBy<TScope>()`,
  `WithHandler` copies the type (`CommandRegistration.cs:50-110`); `CommandDescriptor` XML doc "bound" (`CommandDescriptor.cs:5-8`).
  Done when: unit tests (`tests/GameServer.Platform.Tests/Commands/CommandScopeRegistrationTests.cs`) — `ScopedBy` returns a new
  registration with the type and the same descriptor/handler; `WithHandler` keeps it; the 2-argument constructor gives null;
  `ResolveScope` calls the resolver with the typed request; Core still references nothing new (architecture tests green). Effort S.
  — `src/GameServer.Core/Commands/CommandScope.cs`; `CommandRegistration`: `ScopeResolverType`, virtual `ResolveScope`, protected
  5-argument base constructor + public 3-argument typed constructor, `ScopedBy<TScope>()`, `WithHandler` keeps the type;
  `CommandDescriptor` doc names the bound. Tests `CommandScopeRegistrationTests` (6). Core references nothing new (Architecture.Tests
  green).
- [x] T011 Scope rule helper (FR-004, FR-005): internal `CommandScopes.Apply(CommandDescriptor bound, CommandScope scope, Type
  resolverType)` in `src/GameServer.Platform/Commands/CommandScopes.cs` returning the effective descriptor or the violation line (exact
  FR-004 text). Done when: `CommandScopesTests` cover — subset OK; null Touches / Reads; Touches empty; 5 Touches; repeated Touch;
  Touch outside bound Touches (a bound Read id included); Read outside bound; Read also in Touches; repeated Read; canonical order
  (scope `[b, a]` on bound `[a, b, c]` → `[a, b]`; Reads taken from bound Touches-then-Reads order); every line contains the operation,
  the resolver's full name, the offending id, the scope, the bound and `Fix:`. Effort M. Depends on T010.
  — `src/GameServer.Platform/Commands/CommandScopes.cs`: `TryApply(bound, scope, out problem)` → effective descriptor or null + problem
  (offending ids, scope, bound); `Violation(operation, resolverType, problem)` renders the FR-004 line; `LineTemplate` is the runner's
  log template (same text). **Deviation:** the class is **public**, not internal — the IAP startup check (FR-050, adapter project) must
  use the same rule and Platform has no InternalsVisibleTo for module adapters; making it public is the narrowest change (two methods).
  Consequence: FR-018 (kit allow-list entry) is not needed. Tests `CommandScopesTests` (15 incl. theory rows: null lists, empty, 5,
  repeated touch/read, touch = bound read, unknown, read outside, read in touches, null scope, canonical order, bound settings kept).
- [x] T012 Startup validation (FR-009, FR-010): `ModuleRegistry.ValidateCommands` (`ModuleRegistry.cs:294-360`) checks
  `ScopeResolverType` (non-abstract class, implements `ICommandScopeResolver<RequestType>`) and its constructor parameters with the
  query-handler rule — extract the forbidden-parameter walk of `QueryHandlerDependencies` (`src/GameServer.Platform/Queries/
  QueryHandlerDependencies.cs`) into a shared internal helper used by both (no change to query lines; `ModuleRegistryQueries.cs:103`
  tests unchanged). Done when: tests — wrong request type (registration built with the `Type` constructor), abstract type, a
  constructor taking `ITransactionalDocumentStore` → one line each naming module, command and type; a valid one → no line; a
  `ReplaceHandler` of a scoped command keeps the type (registry `Commands[op].ScopeResolverType`); query dependency tests green
  unchanged. Effort M. Depends on T010.
  — `ModuleRegistryScopes.cs` (`ScopeResolverFaults`, called from `ValidateCommands`): not a non-abstract class implementing
  `ICommandScopeResolver<RequestType>` → one line; constructor walk extracted from `QueryHandlerDependencies` into
  `Registry/ConstructorDependencies.cs` (query lines unchanged; the purge-writer architecture rule now names `ConstructorDependencies`).
  Tests `ScopeResolverValidationTests` (5): wrong request type, abstract, `ITransactionalDocumentStore` parameter, valid,
  `ReplaceHandler` keeps the type. Query dependency tests green unchanged.
- [x] T013 Runner (FR-003..FR-008): `CommandRunner.ExecuteCoreAsync` computes the effective descriptor lazily once per execution after
  the fast replay and the guards (`:85-107`), reused across rounds (`:109-122`); `ExecuteTransactionAsync` / `RunAttemptAsync` take the
  effective descriptor (keys `:198-200`, context `:319`, commit `:338`, audit `:356`, Dev record `:357-362`, receipt `:365`, sizes
  `:332`/`:368`); violation → one Error line (category `GameServer.Commands`) + `ReportedFailure.Mark(new GameServerException(
  CoreErrorCodes.Internal, …))`; `CommandContext` gets the optional bound for the FR-007 suffix (`CommandContext.cs:41-59`, `:85-89`,
  `:208-214`). Done when: build green; T002/T003 goldens green **unchanged**; full Platform and Platform.Web suites green. Effort L.
  Depends on T011.
  — `CommandRunner`: `effective` = the registration's descriptor instance when unscoped, else computed by `ResolveScope` at the first
  round past the fast replay check and the guards and reused by every round and attempt; `ExecuteTransactionAsync`/`RunAttemptAsync`
  take it (keys, context, commit, audit, Dev record, receipt, sizes); violation → one Error line on `GameServer.Commands` +
  `ReportedFailure.Mark(GameServerException(INTERNAL))`. `CommandContext` takes the optional bound (FR-007 suffix only when it differs
  from the descriptor). T002/T003 goldens green unchanged; Platform 908/905/3 skipped, Platform.Web 1140/1136, SampleGame 435,
  Architecture 89 green.
- [x] T014 Runner tests (spec US1, proposal §10 tests 2–5), `tests/GameServer.Platform.Tests/Commands/CommandScopeRunnerTests.cs`
  with a test module whose command (bound Touches `a`, `b`, `c`, Reads `r`, `s`) is scoped by a test resolver driven by the request:
  1. scope `[a] / [r]`: `RecordingStore` shows the transaction read exactly `pa_a/<p>`, `pa_r/<p>`, `rcpt::…` in that order;
  2. `Set("b")` → 500 (`InvalidOperationException` DAT-09 with the FR-007 suffix); `Get("s")` → 500 DAT-11 with the suffix;
  3. scope outside the bound / empty / repeated / Read in Touches → `INTERNAL`, **no** transaction call recorded, exactly one Error
     line containing `Fix:` in the captured log (no `Unhandled exception.` line), metric `INTERNAL`;
  4. resolver call counter: 1 after a run forced to 3 attempts (write conflict injected through the in-memory store's conflict hook
     or `StoreFaultInjector`), 1 after a `DocumentExists` round, 0 on `TryReplayAsync`, 0 on the runner fast replay, 0 on an
     in-transaction replay (receipt committed by another runner between the fast check and the attempt);
  5. receipt `SchemaVersions` keys = `{a, r}`; `updates` lists only written client-visible aggregates;
  6. resolver throwing `GameServerException(BadRequest)` → 400 with nothing read; throwing `InvalidOperationException` → 500;
  7. guards still receive the bound descriptor.
  Done when: green on in-memory and File. Effort L. Depends on T013.
  — `CommandScopeRunnerTests` (17 incl. theory rows) with `Infrastructure/ScopeModule.cs` (bound Touches a, b, c, Reads r, s;
  `ScopeCalls` counter in DI). `RecordingStore` gained `AfterGet` (one-shot hook after a non-transactional get: the in-transaction
  replay test commits the same request from another runner after the fast check) and `InsertRaceCollection`. Note on case 2: `Set` of an
  aggregate the scope does not load fails on its load (DAT-11 with the suffix); DAT-09 with the suffix is the `Set` of a scope Read —
  both pinned. Case 4 in-transaction replay: the execution computes its scope once before the transaction and the replay adds no call (2
  calls for 2 executions).
- [x] T015 Docs (FR-013, FR-014): PCR platform §2 (bound vs scope, rule, canonical order, "computed once, never on replay"), §3
  (replay), §10 (extension point `ScopedBy`); module-authoring §3 (scoped command example) and §6 (`ReplaceHandler` keeps the scope
  resolver); record in this task the constitution check (principle I wording holds, no amendment). Done when: each doc names
  `ICommandScopeResolver`, `ScopedBy` and the FR-004 rule; grep "Static description" in `src/` = 0. Effort S. Depends on T013.
  — PCR platform §2 (bound vs scope bullet: rule, canonical order, once per execution, violation line, constitution note), §3 (row: no
  replay computes a scope), §10 (row `ScopedBy`); module-authoring §3 (scoped command example + rules), §6 (`ReplaceHandler` keeps the
  scope resolver, BC-2 example). Constitution check: principle I (`constitution.md:8-10`) holds — writes ⊆ effective Touches ⊆ declared
  Touches ≤ 4; no amendment. `grep "Static description" src/`: only `QueryDescriptor.cs:16` (queries are not scoped, FR-011 — kept).

Checkpoint 1: commit `feat(platform): per-request command scope within the declared bound (024, FG-057 D1-a)`; Platform, Platform.Web,
Architecture tests green; T002/T003 goldens unchanged.

## Phase 2 — Test kit (US5, FR-015..FR-019)

- [x] T020 `CommandContextDouble.WithScope(CommandScope)` and `WithScopeOf<TRequest>(ICommandScopeResolver<TRequest>, TRequest)`
  (configure-phase, `Configure` guard `CommandContextDouble.cs:509-519`); at freeze (`CreateInner` `:464-482`) resolve the scope with
  the double's config, apply `CommandScopes.Apply` (violation → `InvalidOperationException` with the runner's line), rebuild the
  aggregate map to the scope, keep the effective descriptor in `Descriptor` and add `BoundDescriptor`; pass the bound to the inner
  `CommandContext` and to the `DevCommandEntry` scratch context (`:451-459`). `MeasureWrites` (`:403-420`) and `MeasureReceipt`
  (`AccountCreationCheck.cs:140-167`) follow `Descriptor`. `TestKitArchitectureTests` allow-list + `CommandScopes`. Done when: kit
  tests (TestKit test project, a test module with a scoped command) — `Get`/`Set` outside the scope throw the runner's messages;
  `CheckCommit` / `PreviewCommit` list only effective Touches; a scope violation message equals the runner's line; a double without
  `WithScope*` equals 023 behaviour (existing kit tests green unchanged); `WithScopeOf` after `WithConfig` uses that config. Effort M.
  Depends on T013.
  — `CommandContextDouble`: `WithScope(scope)` (applied at once with `CommandScopes.TryApply`; violation → `InvalidOperationException`
  with the runner's line, naming the registration's scope resolver or `CommandScope` for an unscoped one), `WithScopeOf(resolver,
  request)` (resolved in `CreateInner` at freeze with the configured config; `PreviewCommit` freezes first when a scope is pending),
  `Descriptor` = effective, new `BoundDescriptor`; the loaded map is built from the effective Touches ∪ Reads (a seed outside the scope
  is not loaded); the inner context and the `dev_command` scratch context get `bound:`; account-initializer doubles refuse a scope. No
  kit allow-list change: `CommandScopes` is public (T011 deviation). Tests
  `tests/GameServer.Platform.Web.Tests/CommandContextDoubleScopeTests.cs` + `KitScopeModule.cs` (the kit tests of this repository live
  in Platform.Web.Tests): bound without scope, DAT-11/DAT-09 texts, runner line, `WithScopeOf` at freeze + effective Touches in
  preview/check, config set after `WithScopeOf` is the one used, configure after freeze / initializer refused. Existing kit tests green
  unchanged.
- [x] T021 Receipt parity of a scoped command (FR-017): `ReceiptParityTests` gains
  `A_scoped_command_receipt_measures_the_same_in_the_host_and_the_double` (host with the T014 test module, double with the same scope).
  Done when: 0 bytes difference; existing parity tests green. Effort S. Depends on T020.
  — `CommandContextDoubleScopeTests.A_scoped_command_receipt_measures_the_same_in_the_host_and_the_double` (in the scope test class,
  next to the kit tests, not in `ReceiptParityTests`): host loads `kitscope_coins` + `kitscope_level` (schemaVersions), the double with
  `WithScopeOf` measures 0 bytes difference. Existing parity tests green.
- [x] T022 Docs (FR-019): consumer guide §5 (kit: `WithScope` / `WithScopeOf`, `BoundDescriptor`), module-authoring §8. Done when: both
  name the two methods and say "without them the double uses the bound". Effort S. Depends on T020.
  — Consumer guide §5.1 paragraph "A scoped command (slice 024)" (`WithScope`, `WithScopeOf`, `BoundDescriptor`, "without them the
  double runs on the bound"); module-authoring §8 bullet.

Checkpoint 2: commit `feat(testkit): scoped command doubles (024)`; TestKit, Platform.Web, Architecture tests green.

## Phase 3 — Helpers (US6, FR-055..FR-057) — may run in parallel with phase 2

- [x] T030 `EconomyAggregates.For(ResourceCatalog, string)` and `TouchesFor(ResourceCatalog, IEnumerable<string>)`
  (`src/GameServer.Modules.Economy/EconomyModel.cs:62-75`); `EconomyOperations.Apply` and `Balance` (`EconomyOperations.cs:36-42`,
  `:130-139`) use `For`. Done when: tests — currency → `wallet`, item → `inventory`, unknown → null; `TouchesFor` dedupes and orders
  `wallet`, `inventory`, throws `ArgumentException` naming an unknown resource; every Economy test green unchanged. Effort S.
  — `EconomyAggregates.For` / `TouchesFor` in `EconomyModel.cs` (TouchesFor: empty input → empty list; a null or unknown resource →
  `ArgumentException` naming it); `EconomyOperations.Balance` and `Apply` route through `For`. Tests
  `tests/SampleGame.Tests/EconomyAggregatesTests.cs` (6, the economy tests live in SampleGame.Tests); Economy/IAP tests green unchanged
  (SampleGame 441).
- [x] T031 Static `IapOptions.UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer)` (`iapa/IapOptions.cs:20-31`); the
  instance method delegates. Done when: the 023 truth-table test (`StoreVerifierChoiceTests`) also asserts the static form for every
  row; grep `AllowsDevelopmentTools` in `src/GameServer.Modules.Iap.Adapters/` still only in `AllowsFakeVerifier`. Effort S.
  — Static `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)`; the instance method delegates. Two crefs disambiguated
  (`IapModule.cs`, `StoreVerifierChoiceTests.cs`: the name now has two overloads). Truth-table test asserts the static form per row.
  grep `AllowsDevelopmentTools` in the adapter: `IapOptions.AllowsFakeVerifier` and `IapSecretSourcesCheck` (023's OPS-08 secret-file
  rule, a different rule — unchanged).
- [x] T032 Docs (FR-056): PCR economy helper rows; PCR iap "Lựa chọn verifier là public" adds the static form. Done when: both rows
  present. Effort S. Depends on T030, T031.
  — PCR economy "Thao tác" table: `EconomyAggregates.For`, `TouchesFor` rows; PCR iap verifier table: static
  `IapOptions.UsesFakeVerifier(bool?, GameServerOptions)` row.

Checkpoint 3: commit `feat(economy,iap): resource-to-aggregate helper and static verifier rule (024, FG-044/FG-045 rest)`; Economy,
SampleGame (verifier classes) tests green.

## Phase 4 — Self-granting resolver (US2, US3, US4, FR-020..FR-052)

- [x] T040 Public types (FR-020): new `src/GameServer.Modules.Iap/IapSelfGrantingResolver.cs` (`IIapSelfGrantingResolver`,
  `IapProductKey`, `IapGrantPlan`, `IapSelfGrantRequest`, `IapSelfGrantOutcome`) with XML doc (purity, ledger, no claim, no `iap`
  write). Done when: build green; architecture tests (business project → Core + Economy only, ARC-01) green. Effort S.
  — Done: `IapSelfGrantingResolver.cs` (interface, `IapProductKey`, `IapGrantPlan`, `IapSelfGrantRequest`, `IapSelfGrantOutcome` with
  null guards); business project still Core + Economy only (architecture tests green).
- [x] T041 Registration and bound (FR-021, FR-022, FR-024): `IapModuleOptions.UseSelfGrantingResolver<T>(mayTouch, mayRead)` with
  every FR-021 refusal; `IapModule` stores the type and lists; `IapPurchaseHandler.Bound(...)`; `IapModuleDefinition.Describe`
  overload — registration `.ScopedBy<IapPurchaseScope>()` only with a self-granting resolver; module registers `T` transient,
  `IapPurchaseScopeSettings` singleton, the startup check (T045); IAP module version `0.3.0`. Done when: tests — bound composition
  (023 reads + mayRead, Touches `wallet, inventory, iap` + new mayTouch ids in order); without the option the registration has
  `ScopeResolverType == null` and the descriptor equals 023's (`IapPurchaseHandler.Descriptor` / `Reading`); a 5th Touch → the
  existing `touches 5 aggregates` startup line; unknown id → existing line; second call, empty `mayTouch`, `iap` in a list, repeated
  ids, a touched id in `mayRead` → `ArgumentException`; `UseGrantResolver` + `UseSelfGrantingResolver` together accepted; DI holds
  exactly one `IIapSelfGrantingResolver` descriptor. Effort M. Depends on T010, T040.
  — Done: `tests/SampleGame.Tests/IapSelfGrantingRegistrationTests.cs` (7). **Clarification:** `Bound` drops from Reads an id that is
  also touched (a read-only resolver read listed in `mayTouch` is loaded once, as a touch, and stays readable).
  `IapConfigRules.IsValidKey` made public for the adapter's startup check. Version `0.3.0` for both descriptor forms.
- [x] T042 `IapPurchaseScope` (FR-023): invalid purchase → `iap.json` scope without calling `Plan`; `Plan` null → `iap.json` scope =
  023 descriptor lists (order `wallet`, `inventory`, `iap`; read-only reads); plan → plan Touches + `iap`, plan Reads; plan with empty
  Touches, null list, `iap` inside → `InvalidOperationException` naming resolver + product + `Fix:`. Done when: unit tests for each
  case; `Plan` call count 0 for an invalid purchase. Effort S. Depends on T041.
  — Done: `IapPurchaseScope.cs` (+ public `IapPurchaseScopeSettings`); scope tests in `IapSelfGrantingHandlerTests.cs` (plan, null plan,
  invalid purchase without `Plan`, four invalid plans).
- [x] T043 Handler self-granting path (FR-025..FR-029): `IapPurchaseHandler` optional `selfGrantingResolver`; order of FR-025;
  internal `IapSelfGrantContext` wrapper (refuses `Set("iap")`); request with `LedgerSource("iap", transactionId, orderId)` and the
  purchase count before increment; outcome validation (granted ≤ 32, no null, resource non-empty, quantity ≥ 1; reject code HTTP 200
  and not `OK`/`ALREADY_GRANTED`/`PURCHASE_PARKED`); count + `payment` after the resolver's entries; `IIapReporter.SelfGrantRejected`
  (default body) + `IapReporter` Warning + counter `iap_self_grant_rejected_total{code}`. Done when: kit tests
  `tests/SampleGame.Tests/IapSelfGrantingHandlerTests.cs` (double from `new IapModule(o => o.UseSelfGrantingResolver<T>(…))` +
  `WithScopeOf(new IapPurchaseScope(settings, resolver), command)`) — proposal §10 tests 8–11:
  1. plan product: resolver called once with the ledger source (`iap`, `IapAnalytics.TransactionId`, order id), its writes and ledger
     entries commit (`PreviewCommit.Commits`), `granted` = its list, `iap` count +1, `payment` is the last outbox entry;
  2. `Plan` null → 023 path (granted / parked, read-only resolver called, self-granting `GrantAsync` not called);
  3. invalid → `INVALID_RECEIPT`, neither resolver called; neither path → `PRODUCT_NOT_CONFIGURED`;
  4. seeded claim (`SeedClaim(…, playerId)`) → `ALREADY_GRANTED` + `granted_to`, `GrantAsync` not called;
  5. `Reject(QUANTITY_LIMIT_EXCEEDED)` → rejected outcome, `PreviewCommit` = `Rejected` (no claim, no write, no outbox), reporter
     called once; `Reject` with `ALREADY_GRANTED` / `PURCHASE_PARKED` / `OK`-like / a 409 code → `InvalidOperationException`;
  6. resolver throws → exception propagates; resolver `Set("iap")` → `InvalidOperationException`; resolver second claim →
     DAT-04 `InvalidOperationException`; resolver `Set` of an aggregate outside the plan → DAT-09 with the FR-007 suffix;
  7. 33 granted lines / null line / empty resource / quantity 0 → `InvalidOperationException` naming the resolver; empty list → OK;
  8. account binding `IfPresent` mismatch → `PURCHASE_ACCOUNT_MISMATCH` before the claim on the self-granting path.
  Done when: green; 023 handler tests (`IapParkingHandlerTests`, `IapGrantResolverHandlerTests`, `IapAccountBindingTests`) green
  unchanged. Effort L. Depends on T020, T042.
  — Done: `IapSelfGrant.cs` (internal run + `IapSelfGrantContext`), handler order valid → plan → (no plan, not in catalog →
  `PRODUCT_NOT_CONFIGURED`) → binding → claim → path; reporter default + `IapReporter` Warning + counter
  `iap_self_grant_rejected_total{code}`. `IapSelfGrantingHandlerTests.cs` covers cases 1–8 (27 tests incl. the T044 (d) literal key);
  023 handler tests green unchanged.
- [x] T044 Coexistence (FR-040..FR-045, SC-003), runner level in `tests/GameServer.Platform.Web.Tests/` (the T003 harness):
  (a) T003 fixtures reproduced byte-for-byte by a registry whose `IapModule` has a self-granting resolver (granted and parked
  `iap.json` purchases); (b) both kinds registered: an `iap.json` product runs the read-only resolver only, a plan product the
  self-granting one only (call counters); (c) `PurchaseCount` seen by the read-only resolver includes earlier self-granting purchases
  of the same key and the other way round (`IapSelfGrantRequest.PurchaseCount`); (d) a token claimed through one path answers
  `ALREADY_GRANTED` (`this_player`) on the other, and a marker written with Dead Gate's key form `extref::iap_google::{token}` answers
  `ALREADY_GRANTED`; (e) `iap.deliver_parked` / `iap.discard_parked` behave as in 023 with the resolver registered. Done when: green on
  in-memory and File. Effort M. Depends on T043.
  — Done: **Deviation (location):** `tests/SampleGame.Tests/IapSelfGrantingCoexistenceTests.cs` (the T003 harness lives in
  SampleGame.Tests, see T003). (a) goldens matched with `Describe([], [wallet, inventory], [])` + resolver registered; (b)–(c) host
  tests on in-memory and File (a product moved between the paths at run time, both directions); (d) cross-path `ALREADY_GRANTED` over
  HTTP + claim document `extref::iap_google::{token}`, and a literal Dead Gate key seeded on both paths in the handler tests; (e)
  `iap.deliver_parked` over HTTP with both resolvers registered, deliver/discard registrations equal to 023's (unscoped).
- [x] T045 Startup check per product (FR-043, FR-050..FR-052): internal `IapSelfGrantingProductsCheck : IStartupCheck` (adapter).
  Done when: tests (host start) — invalid key, `Plan` null, plan Touches an id outside the bound (registered aggregate not in
  `mayTouch`), plan Reads an id outside the bound, plan Touches `iap`, plan with 4 own Touches (5 with `iap`), a product also in
  `iap.json`, `Products` throwing, resolver constructor throwing → one line each in the FR-050 form; a valid resolver → no line; config
  not loaded → warning "did not run" and no error from this check; `--check-config` unaffected (no `IStartupCheck` runs). Record in
  this task that a plan which **omits** an aggregate its `GrantAsync` later writes is inside the bound and cannot be caught here (DAT-09
  at the first purchase): the mitigation is `EconomyAggregates.TouchesFor` + a kit test per listed product (PCR iap, consumer guide).
  Effort M.
  Depends on T042.
  — Done: `IapSelfGrantingProductsCheck.cs`; `tests/SampleGame.Tests/IapSelfGrantingStartupCheckTests.cs` (12, incl. provision mode →
  "did not run" warning and `--check-config` → no line). The check asks `Plan` twice per product (the "no plan" line, then the request's
  own scope code `IapPurchaseScope`); `Plan` is pure, startup only. **Recorded:** a plan that omits an aggregate its `GrantAsync` writes
  is inside the bound and cannot be caught here (DAT-09 at the first purchase); mitigation `EconomyAggregates.TouchesFor` + a kit test
  per listed product (PCR iap, consumer guide §17.6).
- [x] T046 Determinism across attempts (proposal §10 test 11): host-level test forcing 2 attempts of a self-granting purchase (write
  conflict on `pa_wallet` injected between read and commit): `IapPurchaseScope.Resolve` 1 call, `GrantAsync` 2 calls, committed outbox
  = resolver entries then `payment`, entry ids `{receiptId}:0..n` identical to a single-attempt run of the same request. Done when:
  green on in-memory and File. Effort M. Depends on T043.
  — Done: host test (in-memory and File, inline relay off so the committed receipt keeps its outbox): `ConflictOnce` → `GrantAsync` 2,
  `Plan` 3 (scope 1 + handler per attempt), outbox `{receiptId}:0` ledger then `:1` payment, one grant; harness test: the 2-attempt
  receipt equals the single-attempt receipt byte for byte.

Checkpoint 4: commit `feat(iap): self-granting resolver with per-product scope (024, FG-057)`; Iap (SampleGame.Tests IAP classes),
Platform.Web, TestKit, Gm (IAP classes), Architecture tests green; T002/T003 goldens unchanged.

## Phase 5 — Sample end to end (FR-060, FR-061, SC-002)

- [x] T050 Sample config and resolver: `stage_packs.json` (optional, not client-visible; FR-060 rule; catalog `StagePackCatalog`)
  declared by `SampleGameModule` (`samples/SampleGame/SampleGame/ShopHandler.cs:79-90`); `samples/SampleHost/config/base/
  stage_packs.json` + `manifest.json` `files`; `StagePackResolver` in `samples/SampleGame/SampleGame/` (new `ProjectReference` to
  `src/GameServer.Modules.Iap`); host registration in `samples/SampleHost/Program.cs:16`. Done when: the sample host starts on
  in-memory and File; `--check-config` of the sample config passes; tests that pin the sample file list / config version / config
  report (`ConfigStartupReportTests`, `SampleAccountInitializerTests`, `IapAnalyticsTests` and any other the full run finds) updated
  with the new file only (list each in this task). Effort M. Depends on T045, T030.
  — Done: `StagePackCatalog.cs` (`StagePack`, absent file = empty catalog), rule `sample.stage_packs` in `SampleGameConfigRules` (key as
  in iap.json, `gemPerStage` 1..gem cap, `potion` 0..potion cap), `StagePackResolver.cs`; declared in `SampleGameModuleDefinition`
  (optional file + catalog); `SampleGame.csproj` references `GameServer.Modules.Iap`; `samples/SampleHost/config/base/stage_packs.json`
  (google/apple `stage_pack` 100/stage, `google:stage_bundle` 50/stage + 3 potions) + manifest `files` (not client-visible);
  `Program.cs` registers the resolver. Test helpers `GameHttp.SampleHostIap` / `SampleHostGame` / `StartSampleHostAsync` (SampleHost
  composition on the committed sample config). The test config (`tests/Shared/config`) is unchanged, so config-version pins stay; tests
  updated for the new declaration only: `ConfigCatalogArchitectureTests` (catalog list + `StagePackCatalog`), `ConfigBundleTests` ("5
  catalogs"), `SampleConfigRulesTests` (rule cases; committed configs build the catalog). `ConfigStartupReportTests`,
  `SampleAccountInitializerTests`, `IapAnalyticsTests` needed no change. The sample host starts on in-memory and File (T051) and the
  startup check passes on the sample config.
- [x] T051 HTTP scenarios (`tests/SampleGame.Tests/IapSelfGrantingHttpTests.cs`, theory over in-memory and File): `google:stage_pack`
  at stage 3 → `OK`, gem +300, `granted` = `[gem 300]`, updates `wallet` + `iap` (no `inventory`), ledger record `sourceType = iap`,
  `externalReference` = payment `transactionID`; `google:stage_bundle` → gem + potion, updates `inventory` too; gem at cap →
  `QUANTITY_LIMIT_EXCEEDED`, no receipt, no claim (same token then `OK` after `shop.buy sword` spends gems), Warning line + counter 1;
  same request id → replay (resolver call counter unchanged); new request id → `ALREADY_GRANTED` + `this_player`; one `payment` record
  per committed purchase; `gems_100` and the parked `starter_pack` answer exactly as in 023 on this host. Done when: green on both
  stores. Effort M. Depends on T050.
  — Done: `tests/SampleGame.Tests/IapSelfGrantingHttpTests.cs` (4 theories × in-memory/File) on the committed sample config: stage_pack
  at stage 3, stage_bundle (potion delta: battles drop potions), the gem-cap refusal (no receipt, no claim, Warning line, counter 1,
  then `OK` after `shop.buy sword` ×6), replay / `ALREADY_GRANTED` (counted on the iap ledger and payment records: the real resolver has
  no call counter), `gems_100` and the parked `starter_pack` as in 023.
- [x] T052 Receipt parity (FR-017): `ReceiptParityTests.A_self_granting_purchase_measures_the_same_in_the_host_and_the_double`
  (`WithScopeOf(new IapPurchaseScope(…), command)`). Done when: 0 bytes difference. Effort S. Depends on T050.
  — Done: `ReceiptParityTests.A_self_granting_purchase_measures_the_same_in_the_host_and_the_double` (google:stage_bundle on
  `StartSampleHostAsync`, double from `GameHttp.SampleHostIap()` + `WithScopeOf`): 0 bytes difference.

Checkpoint 5: commit `feat(sample): stage packs sold by a self-granting resolver (024)`; SampleGame, Platform.Web, Architecture
tests green.

## Phase 6 — Docs (FR-062)

- [x] T060 PCR `iap`: "Luồng" (two paths, order FR-025), coexistence table (FR-042), new section "Resolver tự cấp (slice 024 — FG-057)"
  (types, registration, bound, scope, order, rejection rules, wrapper, ledger source, counts, reporter/counter, startup lines, kit
  recipe, test pointers), "Lỗi" (row: resolver rejection → acknowledge no), "Kiểm khi khởi động" (FR-050 lines); PCR platform done in
  T015; consumer guide §17.6 "Selling products from a game table" with an example compiled verbatim as a test (023 T046 pattern:
  `GuideStagePackResolver` run by a test). Done when: the guide example test is green; PCR `iap` names every FR-026 rejection rule
  and every FR-050 line. Effort M. Depends on T051.
  — Done: PCR iap — header (0.3.0, branch 024), "Luồng" (FR-025 order, two paths), "Lỗi" row (resolver rejection: no commit, acknowledge
  no), "Kiểm khi khởi động" pointer, new section "Resolver tự cấp" (types, registration, bound/scope table, coexistence table FR-042,
  order, every FR-026/FR-028 rule with its line, wrapper, rejection reporter/counter, every FR-050 line, kit recipe, test pointers). PCR
  sample-game: section "Gói theo stage" (file, rule lines, resolver, host, tests). Consumer guide §17.6 + §17.1 table row; example
  compiled verbatim in `tests/SampleGame.Tests/GuideStagePackResolverTests.cs` (`GuideStagePackResolver`, plus the guide's per-product
  kit test). Module-authoring §6 points at the self-granting option.
- [x] T061 Doc sweep: `README.md`, `templates/module/README.md`, `docs/html/*.html` — any page that says the descriptor is static or
  that a resolver must be read-only gets one line pointing at the new sections (grep "static", "read-only", "UseGrantResolver" in
  `docs/` and `templates/`). Done when: grep list recorded here, each hit handled or justified. Effort S. Depends on T060.
  — Done: grep `UseGrantResolver`, "read-only resolver", "static" + descriptor/Touches in `README.md`, `templates/module/README.md`,
  `docs/**/*.md`, `docs/html/*.html`. Hits: consumer guide §17.4 (kept: the read-only resolver is still right for `iap.json` products;
  §17.6 follows it and §17.1 names the rejection); module-authoring §6 line 556 (one line added → §17.6 / PCR iap);
  `docs/releases/v0.8.0.md` 023 checklist (023 text, the 024 section is T074). `docs/html/01-gioi-thieu.html`, `02-them-command.html`
  describe the runner reading `Touches ∪ Reads` (diagram + text): still exact for every unscoped command (the default, byte-for-byte
  unchanged) — left as is, the scoped variant is in PCR platform §2 and module-authoring §3. `README.md`, `templates/module/README.md`:
  no statement that the descriptor is static or a resolver read-only.

Checkpoint 6: commit `docs: self-granting IAP resolver and command scope (024)`.

## Phase 7 — Release and verify

- [x] T070 `release-notes-draft.md` final: actual type and file names, deviations, test totals, Dead Gate checklist re-read against the
  game repository (read-only; record its HEAD). Done when: every BC of the spec has a row and a migration line; every checklist step
  names a game file. Effort S.
  — Done: draft status "implemented", section "Implementation" (commit table, deviations), shipped names checked (unchanged from the
  plan), Verification totals, VERIFY rows marked not run. Dead Gate re-read read-only at `deadgate-server` `8fe51a4` (2026-12-04): every
  file of the checklist exists; `ZhPvpModules.cs:43`, `GameCash.cs:64`, `GameModuleDefinition.cs:57`, `GameModule.cs:171-172`,
  `ZhPvpRoutes.cs:35/80/122`, `zhpvp_game.proto:491/502` and the FRAMEWORK-GAP markers (FG-055 ×2, FG-044, FG-045) match. Every BC has a
  row and a fix; every step names a game file.
- [x] T071 `--no-incremental` Release build 0 warnings; full suite in-memory and File; `GAMESERVER_SCRIPT_TESTS=1`
  Architecture.Tests. Done when: totals recorded here (baseline T001 + new tests, 0 failed, same skips). Effort S.
  — Done at `4511bf3`: `--no-incremental` Release build 0 warnings / 0 errors; full suite **3 843 tests: in-memory 3 710 passed / 133
  skipped / 0 failed; File 3 710 / 133 / 0** (baseline T001 3 710 + 133 new; same 133 skips). First File run: 1 failure of
  `TelemetryTests.Obs01_metrics_are_recorded_without_player_or_request_labels` (timing under the full parallel run, same class as the
  T001 baseline flake; 3 of 3 green alone, full File rerun green). `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99.
- [x] T072 Couchbase / gate items (release-notes VERIFY table V-CB4..V-CB9): run on the gate machine if Couchbase is available,
  else record "not run" with the reason. Done when: each row has a result or the reason. Effort M.
  — Not run: this session was told not to run anything against Couchbase nor start SampleHost on Couchbase. V-CB4..V-CB9 stay open as
  round-gate rows G23–G28 in `docs/releases/v0.8.0.md` (also in the draft's VERIFY table).
- [ ] T073 tech-lead review; fix; re-review until APPROVE. Done when: review sections appended here with every finding fixed or
  owner-deferred. Effort M.
  — **Open:** no independent tech-lead review was run in this session. Self-review only (implementer): checked the runner scope path
  (once per execution, never on replay, violation before any read), the self-granting order and rejection rules against FR-025..FR-029,
  the wrapper context, the startup check lines against FR-050, golden byte-equality (T002/T003/T044). The owner should run the tech-lead
  review on `db90558..HEAD` before the tag.
  — **Review r1 (2026-12-04): SHIP WITH FIXES** — S1–S3 and N1–N6 fixed (N3 documented, not changed); details in research R10.
  Fix tasks, all done:
  - [x] T080 S1: startup check plans every `iap.json` key `Products` does not list; a plan there = the overlap line
    (`IapSelfGrantingProductsCheck`; test `An_iap_json_product_that_Plan_answers_for_but_Products_omits_is_the_same_line`).
  - [x] T081 S2: Google 3-day refund caveat + "make room" prompt in consumer guide §17.6, PCR iap, draft, v0.8.0 limitations.
  - [x] T082 S3: HTTP FR-027 case on both stores (`A_throwing_grant_is_internal_commits_nothing_and_the_same_token_is_granted_once_fixed`).
  - [x] T083 N1: per-product `Plan` try/catch (`A_throwing_Plan_is_a_line_on_its_product_and_the_other_products_are_still_checked`).
  - [x] T084 N2: `IapSelfGrantingResolverDependenciesCheck` on the concrete resolver; `ConstructorDependencies` public,
    `[EditorBrowsable(Never)]` (`A_resolver_taking_the_command_runner_is_refused_at_startup`).
  - [x] T085 N3: documented (research R10, PCR iap, draft, v0.8.0): no small fix keeps 023's order without dropping FR-005.
  - [x] T086 N4: Core `ICommandContext.Scope` (default null; runner context, kit double, self-grant wrapper); `IapSelfGrant` refuses a
    plan different from the scope (`A_plan_that_differs_from_the_request_scope_is_a_programming_error_before_the_grant`, HTTP
    `A_resolver_whose_plan_changes_between_the_scope_and_the_handler_is_internal_with_the_purity_line`, `CommandContextScopeTests`).
  - [x] T087 N5: rule `sample.stage_packs` bounds `gemPerStage × maxStage` (`A_stage_pack_that_could_never_be_granted_at_the_highest_stage_is_refused`).
  - [x] T088 N6: `CommandScopes` remark + `[EditorBrowsable(Never)]`.
  - [x] T089 Release build `--no-incremental` 0 warnings; full suite 3 854: in-memory 3 721 / 133 skipped / 0 failed, File the same.
  Re-review: not run in this session (the brief asked for the fixes only).
- [x] T074 After APPROVE: `docs/releases/v0.8.0.md` gets slice 024 — intro list and drafts list, "Fixed FG ids" (FG-057, FG-055 new
  rows; FG-043 row "023 + 024"; FG-045 note), "What is new" summary, BC rows `024/BC-1..BC-3`, zh-pvp checklist steps (from the draft),
  gate rows (V-CB4..V-CB9), "Decisions awaiting owner override" row 024, test totals. Done when: the file names 024 in each of those
  sections. Effort S. Depends on T073.
  — Done ahead of T073 (the session brief asked for the 024 section now): `docs/releases/v0.8.0.md` — intro (017–024, eight drafts,
  branch), drafts list, Fixed FG ids (FG-057, FG-055 rows; FG-043 "023 + 024"; FG-045 note; 27 entries), What is new (024 bullet, new
  metric, sample file), BC rows `024/BC-1..BC-3`, zh-pvp checklist step 14a (+ step 14 and 23 updated), gate rows G23–G28 + gate-run
  line "not run", Known limitations (024), Decisions row 024, Compatibility note, Tests (024 totals), round-close G1–G28 / merge
  019–024. Revisit if the review changes anything.

## Dependency summary

T001 → T002 → T003 → T010 → {T011, T012} → T013 → T014 → T015 → T020 → T021, T022; T030, T031 (parallel with phase 2) → T032;
T040 → T041 → T042 → T043 (also needs T020) → T044, T045, T046 → T050 (also needs T030) → T051, T052 → T060 → T061 → T070 → T071 →
T072 → T073 → T074.

## Acceptance test map (proposal §10, adapted to 023)

| # | Proposal test | Adaptation to 023 | Task / test |
| --- | --- | --- | --- |
| 1 | Unscoped command: receipt byte-for-byte as before, keys unchanged | pinned at 023 HEAD, not `v0.7.0`; also the `iap.json` purchase (granted and parked) | T002, T003, T013 (unchanged), T044 (a) |
| 2 | Valid scope reads only its documents + receipt; `Set` outside scope → DAT-09; `Get` outside → DAT-11 | messages carry the FR-007 suffix | T014 (1, 2) |
| 3 | Scope outside the bound / empty / repeated → 500 before any read or write, one log line with `Fix:` | also "Read in Touches"; line marked reported (no middleware line) | T011, T014 (3) |
| 4 | Scope resolver not run on replay; run once despite several attempts | three replay paths; attempts and insert-race rounds | T014 (4), T046 |
| 5 | `SchemaVersions` = scope; `updates` = written client-visible | also for the IAP self-granting purchase (`wallet` + `iap`, no `inventory`) | T014 (5), T051 |
| 6 | `ReplaceHandler` keeps the scope resolver; wrong request type fails the start | plus abstract type and forbidden constructor parameters | T010, T012 |
| 7 | Kit: double can set a scope; `CheckCommit` follows effective Touches | `WithScope`, `WithScopeOf`, `BoundDescriptor`; receipt parity host vs double | T020, T021, T052 |
| 8 | Resolver with a plan grants; `granted` = its result; ledger carries the given `LedgerSource` | source = `iap` + payment transaction id + order id (019 rule, not the token) | T043 (1), T051 |
| 9 | `Plan` null → `iap.json` path; invalid → `INVALID_RECEIPT` before the claim | the `iap.json` path is 023's (read-only resolver, parking); neither path → `PRODUCT_NOT_CONFIGURED` | T043 (2, 3), T044 (b) |
| 10 | Claim exists → `ALREADY_GRANTED`, resolver not run; `Reject` → claim rolled back (token granted later); throw → 500, no claim | plus `granted_to`; reject-code rules; never parked | T043 (4–6), T051, V-CB6 |
| 11 | `payment` exactly once, after the resolver's outbox, index deterministic across attempts | | T043 (1), T046 |
| 12 | Start: bound > 4 or unknown aggregate → existing lines; plan outside the bound → startup check; `new IapModule(reg)` registers the resolver once | registration through `IapModuleOptions`; plus the Q8 line (product in both) | T041, T045 |
| 13 | HTTP round trip with the fake verifier; kit `Create("iap.purchase", new IapModule(reg), …)` runs | sample `stage_pack` / `stage_bundle` on in-memory and File | T051, T043 |
| — | 024 additions | coexistence of both kinds, shared counts and claim, Dead Gate key form, helpers | T044, T030, T031 |

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| The runner change alters unscoped commands (every command of every game) | High | Golden receipt + read-key pins committed before the change (T002, T003); unscoped path uses the registration's descriptor instance; full suite both stores (T071); Couchbase suite and burst (V-CB4, V-CB9) |
| A game `Plan` that depends on state or differs between the scope and the handler | Med | Interface takes config only; scope resolver constructor rule (FR-009); mismatch fails safe as DAT-09/DAT-11 → `INTERNAL`, nothing committed, not acknowledged; documented |
| A plan omits an aggregate `GrantAsync` writes (inside the bound, so not caught at start) | Med | `EconomyAggregates.TouchesFor`; one kit test per listed product (consumer guide, Dead Gate checklist step 6); follow-up kit dry-run helper |
| Resolver game code not deterministic across attempts (outbox index of `payment`) | Med | Documented purity (CMD-04); T046 pins framework order; Dead Gate code already runs as a handler today |
| Sample config file breaks tests that pin the sample config (file list, version, report) | Low | File optional; T050 lists every updated test; no change to existing files' content |
| Default "product in both places fails the start" contradicts the proposal's suggestion | Low | Marked [DEFAULT]; one startup line to drop if the owner prefers "resolver wins" (run-time rule already is) |
| Self-granting path touches `iap` on every purchase (cost, 3 own Touches max for a plan) | Low | Marked [DEFAULT]; alternative (no counts on that path) is a local change in T043 |
| Dead Gate ledger moves from `store_iap` + token to `iap` + transaction id | Med (data / refunds) | Checklist step 3 (`GameCash.Classification`, queries); framework rule since 019 (LOG-05) |
| `CommandContext` / `CommandRegistration` signature changes ripple into the kit and account writer | Low | Optional constructor arguments only; kit allow-list updated in T020; Architecture tests |
