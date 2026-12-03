# Tasks: 023 iap

Spec: `spec.md`; research with file:line: `research.md`. Owner order: FG-042, FG-044, FG-045, FG-043, FG-041.
Phases run in order: phases 1, 2 and 4 all edit `src/GameServer.Modules.Iap.Adapters/IapModule.cs`, phases 1, 4 and 5 edit
`IapPurchaseHandler` (`src/GameServer.Modules.Iap/IapModel.cs`), and phase 3 needs phase 2's public rule. Phase 3 touches no
handler code: it may run in a worktree in parallel with phase 1 if `IapModule.cs` and `docs/pcr/iap.md` are merged by hand. Each
phase ends with a commit and a green run of the projects it touches (checkpoint). Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash),
in-memory and File (`GAMESERVER_TEST_STORE=File`). No Couchbase, no network to Google/Apple: those items go to T062.

## Phase 0 — Baseline

- [x] T001 Record the baseline: `--no-incremental` Release build 0 warnings; full suite totals on in-memory and File (022 end:
  3539 / 3406 passed / 133 skipped). Done when: numbers written under this task.
  — `7c1406d`: build 0 warnings / 0 errors; in-memory 3539 / 3406 passed / 133 skipped; File 3539 / 3406 / 133 (first run each).

## Phase 1 — Over-cap purchases are parked (US1, US2, FG-042)

- [x] T010 Economy fit helper (FR-001): public `EconomyOperations.Fits(context, catalog, grants)` (sum per resource, overflow →
  false, unknown resource → false) sharing the arithmetic of `Apply` (`EconomyOperations.cs:68-111`; one private check used by
  both). Unit tests: at cap, cap − 1 + 1, two grants of one resource summing over the cap, `long.MaxValue` overflow, currency and
  item. Also record what `ModuleDescriptor.Version` drives (grep) and decide the IAP module version bump (spec Assumptions).
  Done when: Economy tests green; existing grant/debit tests unchanged.
  — `Fits(ICommandContext, ResourceCatalog, IEnumerable<(string Resource, long Quantity)>)`: the economy project cannot name
  `IapGrant`, so the grants are tuples. Private `Next(current, delta, definition, out next)` is the one balance rule of `Apply` and
  `Fits`; a quantity ≤ 0 also answers false (`Grant` refuses it). `tests/SampleGame.Tests/EconomyFitsTests.cs` (12 cases, incl.
  "Fits agrees with Grant at the cap" and "writes nothing"). `ModuleDescriptor.Version` is read by nothing in `src/` or `tools/`
  (informational only): the IAP module goes to `0.2.0`.
- [x] T011 Aggregate `iap` (FR-002): `IapState` (parked entries, `purchaseCounts`), `PlayerAggregateDescriptor<IapState>`
  registered by `IapModuleDefinition`, proto `IapState` / `ParkedPurchase` in `iap.proto`, wire mapper in `IapModule`
  (client-visible); `IapPurchaseResult` gains `parked` + `parked_id` (FR-003). Regenerate with WireGen (proto C#, SDK
  `Generated/Iap.cs`, `FrameworkSections` with `Iap`, wire-contract golden) (FR-012). Done when: `WireContractExportTests`,
  WireGen tests, `UnityPackageMetaTests`, `DeletionPlanTests` (pa_iap purged by key) and provisioning tests green; no hand edit in
  `Generated/` (diff = tool output).
  — `src/GameServer.Modules.Iap/IapState.cs` (`IapState`, `ParkedPurchase`, `IapAggregates.IapDescriptor`, compact format; the
  startup compact round trip and `WireConformance` pass without a `CompactSample`). Proto `IapState`, `ParkedPurchase`,
  `IapDeliverParkedRequest/Result`, `DeliveredPurchase`; `IapPurchaseResult.parked` (2) + `parked_id` (3). Mapper
  `IapWireMapping.State` (every member on the wire, `purchase_counts` included). `dotnet run --project tools/GameServer.WireGen -c
  Release -- generate --config sdk/GameServer.Client/wiregen.json` rewrote `FrameworkRoutes.cs`, `FrameworkSections.cs` (`Iap`),
  `Iap.cs` (3 written). The wire-contract export test computes its expectation from the host, so it needed no golden edit; GM
  OpenAPI golden rewritten with `UPDATE_OPENAPI=1` (T015). Section lists updated in `SdkRouteTests`, `WireConformanceTests`
  (module list now includes `IapModule`), `WireMapperRegistrationTests`, `WireCatalogTests`. `DeletionPlanTests` and provisioning
  green unchanged (`pa_*` purge and provisioning are generic).
- [x] T012 Handler (FR-001..FR-004, FR-009): `iap.purchase` Touches `wallet`, `inventory`, `iap`; product missing →
  `PRODUCT_NOT_CONFIGURED` (12004) before the claim with an error log (no token); after the claim: fit → grant (unchanged), else
  park entry + `Commit(result, PURCHASE_PARKED)` (12003); purchase count incremented in both cases; `payment` record in both cases;
  `IapErrors.All` updated. Done when: existing `IapTests`, `IapAnalyticsTests` green (paying-user count exact), and new unit tests
  (kit) for park/grant/unconfigured pass.
  — handler moved to `IapPurchaseHandler.cs`; `IapPurchaseResult` gains init-only `Parked` / `ParkedId` (source compatible).
  Deviation (no logger in a business project, ARC-01): public `IIapReporter` (business project; `ProductNotConfigured`,
  `ParkingFull`, `ParkedResourceUnknown`) injected as an optional constructor argument, implemented by internal `IapReporter`
  (adapter, `ILogger` + `IapMetrics`); a handler built without one reports nothing. BC-2 test changes: `IapTests` theory split
  (forged → `INVALID_RECEIPT`; unconfigured google/apple → `PRODUCT_NOT_CONFIGURED`, claim free), `IapAnalyticsTests` paying-user
  case (`not_in_catalog` → `PRODUCT_NOT_CONFIGURED`, counts unchanged). Kit tests `IapParkingHandlerTests` (14): grant, park
  single, multi-grant parked whole, unconfigured then configured (same token), invalid, claimed, parking full, counts, deliver
  (partial / empty / unknown resource), discard (found / unknown).
- [x] T013 Parking full (FR-005): `IapState.MaxParked` = 20; 21st over-cap purchase → `QUANTITY_LIMIT_EXCEEDED`, nothing
  committed, error log + counter `gameserver_iap_parking_full_total`. Done when: test with 20 seeded entries green; counter visible
  in the metrics test helper.
  — kit test with 20 seeded entries; HTTP test (`IapParkingHttpTests`, 20 real parked purchases, then a 21st with a `noorder:`
  token) asserts no claim, no receipt, 20 payments, one Error line without the token, counter 1 (a `MeterListener` on meter
  `GameServer.Iap`). Deviation: instrument name `iap_parking_full_total` on meter `GameServer.Iap`; no framework instrument has a
  `gameserver_` prefix (identity `login_total`, platform `txn_retries_total`), the exporter adds none.
- [x] T014 `iap.deliver_parked` (FR-006, FR-007): descriptor, handler, route declaration `POST /api/v1/iap/parked/deliver`
  (naming rule PCR platform §20), empty request message, result (delivered entries, remaining); ledger source = purchase's
  `transactionID` + order id; entry with an unknown resource kept + logged. Done when: tests — deliver after room (one ledger
  entry per grant, `externalReference` equals the purchase's `payment.transactionID`, no second `payment`), partial (second entry
  fits, first does not), empty (OK, receipt), replay of the same request id, parallel delivers never double-grant.
  — `IapDeliverParkedHandler` (`IapParkedHandlers.cs`); writes `iap` only when something was delivered. Kit: partial (blocked
  entry first, a later one fits, a third no longer fits after it), empty, unknown resource kept + reported. HTTP: deliver after
  room (two `shop.buy sword` at 50 gem), ledger `externalReference` = payment `transactionID`, one payment, replay, empty OK with a
  receipt; race of two deliveries → delivered once (the loser answers OK empty or 409).
- [x] T015 `iap.discard_parked` (FR-008): GM descriptor (permission `purchase.discard` declared in `Permissions`), GM route
  `/gm/v1/players/{playerId}/iap/parked/discard` (JSON body `parkedId`, `reason`), audit before = entry, `PARKED_PURCHASE_NOT_FOUND`
  (12005). `IapModule` implements `IGmApiModule`. Done when: GM tests (permission refused without it, audit entry, unknown id writes
  nothing) green; GM OpenAPI/contract golden updated by its tool; permission catalog test green.
  — `IapModule : IGmApiModule`, body `DiscardParkedBody(parkedId [Required], reason)`, confirm typed. `tests/GameServer.Gm.Tests/
  IapDiscardGmTests.cs` (6): admin discards with audit (`before` = entry), econ 403, unknown id → code + no receipt + no audit,
  missing id / reason → 400. `docs/api/gm-openapi.json` rewritten by `UPDATE_OPENAPI=1` (+86 lines, the new path and body only).
  `GmDocumentShapeTests` (new command row, typed list, `iap` area, body list) and `GmAuthTests` (Administrator now has
  `purchase.discard`) updated. Role templates unchanged (EconomyOperator does not get the permission).
- [x] T016 SDK (FR-011): new `pkg/Runtime/Core/IapPurchases.cs` + `.meta` (`ShouldAcknowledge` for a result and for a
  `GameServerException`); `ErrorCodes` constants `PurchaseParked`, `ProductNotConfigured`, `PurchaseAccountMismatch`,
  `AlreadyGranted` with XML doc. C# 9 / netstandard2.1, no record/`init`. Done when: Client.Tests unit tests (OK, PURCHASE_PARKED,
  ALREADY_GRANTED → true; INVALID_RECEIPT, PRODUCT_NOT_CONFIGURED, QUANTITY_LIMIT_EXCEEDED, any exception → false),
  `SdkPublicApiTests` (new members only), `UnityPackageMetaTests`, the 022 `ErrorCodes` source test and
  `LoginCommitSemanticsTests` green.
  — `ShouldAcknowledge(result)` = `Committed || Code == ALREADY_GRANTED`; exception overload false. Constants `PurchaseParked`,
  `ProductNotConfigured`, `AlreadyGranted` in `GameServerError.cs` (the 022 source test reads that file). Deviation:
  `ErrorCodes.PurchaseAccountMismatch` is added in phase 5 with its server code (`Every_constant_names_a_server_code_and_is_documented`
  refuses a constant without one). `tests/GameServer.Client.Tests/IapPurchasesTests.cs` (14 cases). Guard and allow-list unchanged:
  every new code is HTTP 200, so the guard does not require it in a list.
- [x] T017 HTTP scenarios (SC-001, SC-002), SampleGame.Tests on in-memory and File: `gems_100` with `gem` at its cap, and
  `starter_pack` with `sword` at 10 (gold fits, sword does not: whole product parked) → `PURCHASE_PARKED`, balances unchanged,
  section `iap` in the command updates; same request id →
  replay; new request id → `ALREADY_GRANTED`; debit room (cheat/GM) then deliver → granted; GM discard after "refund". Done when:
  green on both stores; `ReceiptParityTests` extended with a parked purchase and a delivery (sizes from `PreviewCommit`).
  — `tests/SampleGame.Tests/IapParkingHttpTests.cs` (4) on both stores; room is made with `shop.buy sword` (50 gem each, the
  sample has no gem debit otherwise); the GM discard "after refund" runs in Gm.Tests (`starter_pack` with sword at 10).
  `ReceiptParityTests.A_parked_purchase_and_its_delivery_measure_the_same_in_the_host_and_the_double` (helper takes the expected code).
- [x] T018 Docs (FR-010): PCR `iap` (flow, error table with "acknowledge / finish?", parked lifecycle, support procedure, store
  facts [VERIFY] V30, aggregate, routes), PCR economy (fit helper), consumer guide §9 rows + IAP section ("what the client must
  do"), PCR unity-sdk (`IapPurchases.ShouldAcknowledge`). Done when: every code `iap.purchase` can answer appears in the PCR table;
  grep "QUANTITY_LIMIT_EXCEEDED" in PCR `iap` hits the parking-full row.
  — PCR iap: order of checks, error table (5 columns), store facts [VERIFY] V30, section "Purchase không vừa: parked" (aggregate,
  lifecycle, support, unconfigured product, logs/metric), routes + section; PCR economy `Fits` row; consumer guide §9 rows and new
  §17 "In-app purchases" (17.1 client rules); PCR unity-sdk "Purchase của store".

Checkpoint 1 result: full suite in-memory 3590 / 3457 / 133 skipped, File 3590 / 3457 / 133 (0 failed).

Checkpoint 1: commit `feat(iap): park paid purchases that do not fit, deliver and discard (FG-042)`; Economy, Iap, Gm,
SampleGame, Client and Architecture tests green.

## Phase 2 — Public verifier choice (US3, FG-044)

- [x] T020 `IapOptions.UsesFakeVerifier(GameServerOptions)` public static (FR-037); `StoreVerifiers` and `IapOptionsValidator`
  call it (no other copy of the rule; grep `AllowsDevelopmentTools` in `GameServer.Modules.Iap.Adapters` = the method only).
  Done when: `IapStartupValidationTests` green unchanged.
  — Deviation: `UsesFakeVerifier(GameServerOptions)` is an **instance** method of `IapOptions` (the rule reads this instance's
  `UseFakeVerifier`; a static one-argument method cannot), plus public static `IapOptions.AllowsFakeVerifier(GameServerOptions)`
  (= `AllowsDevelopmentTools`) for the construction-time and validator refusals. grep `AllowsDevelopmentTools` in the adapter: the
  body of `AllowsFakeVerifier` and its XML doc only. `IapStartupValidationTests` green unchanged.
- [x] T021 `IStoreReceiptVerifiers` public (business project) + internal implementation registered as singleton; endpoint uses
  it (FR-020, FR-021). Done when: a test resolves it from a Development host (`UsesFakeVerifiers` true, `Stores` = google, apple)
  and from a Staging host with secrets (`StagingSecrets`) (false).
  — `src/GameServer.Modules.Iap/IapVerification.cs`; `StoreVerifiers : IStoreReceiptVerifiers` registered with
  `AddSingleton<IStoreReceiptVerifiers, StoreVerifiers>()` (the container disposes it). `Stores` is ordinal (`apple`, `google`).
  Tests `StoreVerifierChoiceTests` (Development: fakes; Staging with and without the cheat switch: `GooglePlayReceiptVerifier`,
  `AppleJwsReceiptVerifier`).
- [x] T022 Staging rule test (FR-022): Staging + `GameServer:Staging:AllowCheatModule=true`: unset → real; `=true` → the existing
  startup line. Done when: green (extends `StagingCheatSwitchTests` or `IapStartupValidationTests`).
  — in `StoreVerifierChoiceTests` (new file next to both): switch on + unset → real verifiers and `AllowsDevProfile` true; switch on
  + `Iap:UseFakeVerifier=true` → exactly the existing `[module iap] Iap:UseFakeVerifier is true in 'Staging'. …` line; a truth table
  of the rule (Development/Test/Staging/Production × unset/true/false).
- [x] T023 `FakeStoreReceiptVerifier` constructor internal (FR-023); `InternalsVisibleTo` for the framework test projects that
  build it. Done when: build green; `StoreVerifierTests.Fake_verifier_…` green.
  — `InternalsVisibleTo SampleGame.Tests` (the only test project that builds one); constants stay public.
- [x] T024 `IapVerification.VerifyAsync` (FR-024): argument checks and 503 mapping moved from `IapModule.VerifyAsync`
  (`IapModule.cs:48-65`) into it; the endpoint calls it. Test: a test-only game route mapped with `MapPlayerCommand(…,
  toDomainAsync)` using the helper answers 503 `STORE_UNAVAILABLE` with `retry_after_ms` 2000 on payload `unavailable`, and
  `BAD_REQUEST` for an unknown store. Done when: green; `IapTests.Store_outage_…` and `Unknown_store_is_400` unchanged.
  — business project (it needs Core only); `IapVerification.StoreRetryAfterMs` = 2000; the module's `toDomainAsync` is one call
  to it. Test module `VerifyProbeModule` (`probe.verify`, `POST /api/v1/probe/verify`, reuses the IAP wire messages): 503 with
  `retry_after_ms` 2000 equal to the purchase route's, 400 for an unknown store, an empty and a 129-character product id, OK for a
  valid payload. `IapTests` unchanged and green.
- [x] T025 022 classification re-check (FR-025): `STORE_UNAVAILABLE` is thrown only in `IapVerification` (grep in `src/`), which
  only `toDomainAsync` paths call; record the throw site here. Done when: `LoginCommitSemanticsTests` green unchanged.
  — grep `IapErrors.StoreUnavailable` in `src/`: the declaration (`IapModel.cs:70`) and the one throw
  `src/GameServer.Modules.Iap/IapVerification.cs:58`; its only caller in `src/` is `IapModule.VerifyAsync`, the purchase route's
  `toDomainAsync`. `LoginCommitSemanticsTests` green unchanged.
- [x] T026 Docs (FR-026): PCR `iap` "Verifier" (public pieces, game route recipe, "before the runner" rule), consumer guide IAP
  section. Done when: both name `IStoreReceiptVerifiers` and the rule method.
  — PCR iap "Lựa chọn verifier là public" (table + recipe + the throw-site rule); consumer guide §17.2.

Checkpoint 2 result: in-memory 3601 / 3467 / 133 skipped with 1 failure not related to IAP (see "Flaky tests seen"), File 3601 /
3468 / 133 / 0 failed; SampleGame.Tests alone 3 × green.

Checkpoint 2: commit `feat(iap): public verifier choice and verification helper (FG-044)`; SampleGame, Platform.Web, Client tests green.

## Flaky tests seen during the slice (outside the slice; fixed in review r1)

- `SampleGame.Tests.AnalyticsContractTests.The_guides_rules_give_ul_per_local_month_and_active_days_per_player` — failed once in a
  full in-memory run at checkpoint 2 (message not captured) and once in the full File run at checkpoint 5:
  `Shouldly.ShouldAssertException : payments.Count(p => p.GetProperty("transactionID").GetString() == "google:GPA.real-a2") should be 1
  but was 2` (`AnalyticsContractTests.cs:104`). Timing test (`DeliveryTimeoutMs` 50, sink `WriteDelay` 400 ms): it expects the slow
  write to hold only the purchase's ledger record, so the sweeper re-delivers that one; under load the payment record is held too and
  is written twice. Green in every other run (3 × alone on File).
- `SampleGame.Tests.ShopTests.Two_concurrent_purchases_on_two_instances_with_funds_for_one` — failed 2 of 3 repeated full in-memory
  runs at checkpoint 2: `Shouldly.ShouldAssertException : first.LedgerSum(player.PlayerId, "gold") should be 0L but was 60L`
  (`ShopTests.cs:104`). Cause: the test sums the ledger of the `first` host only, but the purchase that wins the race may run on
  `other`, whose analytics sink then holds the −60 record; the assertion holds only when `first` wins.

Both are test bugs, fixed in review r1 (m1, m2; see "Review r1").

## Phase 3 — Google service-account key file (US4, FG-045)

- [x] T030 Options (FR-030, FR-031): `GoogleOptions.ServiceAccountJson`, `ServiceAccountJsonFile`; internal resolver of the
  credentials (JSON text / base64 / base64url, whitespace, BOM; file read once) returning email + PEM or a problem class; the
  Google verifier takes the resolved credentials. Done when: unit tests per input form and per problem class green.
  — `GoogleServiceAccountKeyFile` (parse, problem classes `GoogleKeyFileProblem`) and `GoogleServiceAccountSource` (ways, lines,
  result kept per options instance so the validator and the verifier share one read of the file). The module builds the verifier
  through a new internal constructor with the resolved account; the public constructor stays and resolves from the options alone
  (no alias), throwing `InvalidOperationException` with the same line when there is no usable account. The file content may also
  be base64 (same decoder). Tests `GoogleServiceAccountTests` (5 ways, BOM/whitespace, every problem class, read once).
  Decision: two keys of the JSON way set together (alias + `Iap:Google:ServiceAccountJson`) count as two ways (conflict line),
  not "first wins".
- [x] T031 Module options (FR-032): `new IapModule(Action<IapModuleOptions>)` (parameterless constructor kept) with
  `GoogleServiceAccountJsonKeys(params string[])`; keys read from `IConfiguration` in order before `Iap:Google:ServiceAccountJson`.
  Done when: a host with alias `IAP_GOOGLE_SERVICEACCOUNTJSONBASE64` set as an environment variable (single underscores) starts
  with the real verifier (test pattern of zh-pvp `GoogleServiceAccountJsonEnvironmentVariableTests`, framework-side).
  — `IapModuleOptions.GoogleServiceAccountJsonKeys` (appends; empty, repeated (ignoring case) or a module `Iap:Google` key →
  `ArgumentException`). `GoogleServiceAccountAliasTests` (non-parallel collection `Process environment variables`): the variable
  set on the process → real verifier, a purchase verifies and the assertion is signed by the key file; variable missing → the
  not-set line names it first.
- [x] T032 Validator lines (FR-033, FR-034): none set → one line naming every accepted way (aliases first, env spelling); two ways
  → one line naming the set keys; invalid → one line with key (+ path) and problem class. Done when: `IapStartupValidationTests`
  rewritten for the new "not set" line (Development opt-in and Staging/Production theories), other lines unchanged.
  — `IapStartupValidationTests` now expects 4 lines (PackageName, the Google line, the two Apple keys). Half of the pair alone
  keeps the old per-key line for the missing key; the pair's PEM line is unchanged.
- [x] T033 OPS-08 (FR-036): IAP module's own file check for the JSON (default key + aliases) outside Development/Test;
  `Iap:Google:ServiceAccountJson` in the default `SecretKeys`. Done when: test with the JSON in an `appsettings.Staging.json` →
  start fails naming the file; Development → no line.
  — `IapSecretSourcesCheck` (startup check, serve and `--provision`) skips the keys already in `SecretKeys` so a file gives one
  line, not two; the wording is shared through the new public `DeploymentChecks.AddSecretFileErrors(root, keys, errors)`
  (`ValidateSecretSources` calls it). Tests: Staging with the default key or the alias in `appsettings.Staging.json` → exactly one
  `[deployment] secret '<key>' is present in appsettings.Staging.json. …` line; Development → starts.
  `SampleHostConfigurationFileTests.No_file_holds_a_secret` covers the new default key.
- [x] T034 Secret hygiene (FR-035, SC-005): sentinel test over broken and valid key files (every field, base64 and file ways):
  sentinel absent from violations, exception messages and captured logs. Done when: green.
  — `GoogleServiceAccountSecretHygieneTests`: 13 broken cases (not a service account, no client_email, key not RSA, truncated
  JSON × JSON/base64/file; not base64 as JSON text) and a valid file with the sentinel in every non-key field (base64 and file):
  violations, `ex.ToString()`, host logs and an extra `ILoggerProvider` hold neither the sentinel, the encoded value nor the key body.
- [x] T035 End to end (FR-038): `StoreVerifierTests` stub HTTP: for JSON text, base64, file and email + PEM, the OAuth assertion's
  `iss` = `client_email` and the signature verifies with the file's public key; a purchase verifies. `StagingSecrets` keeps the pair
  (one test host per way). Done when: green.
  — `StoreVerifierTests.Google_signs_the_oauth_assertion_with_the_service_account_of_each_way` (json, base64, wrapped base64url,
  file, pair; also `aud` = `Iap:Google:TokenUri`, not the file's `token_uri`) and
  `GoogleServiceAccountTests.A_host_verifies_a_google_purchase_with_the_service_account_of_each_way` (a Development host with
  `Iap:UseFakeVerifier=false`, stubbed Google, one host per way). `StagingSecrets` unchanged (pair).
- [x] T036 Docs (FR-039): PCR `iap` startup table, environments guide (`:56-62`, `:93`, `:103-109`), container guide (`:109`),
  consumer guide. Done when: each names the three ways and the alias option; no doc says the PEM pair is the only way.
  — also `docs/html/03-deploy.html` (beta/uat row, env sample now uses `Iap__Google__ServiceAccountJson`, secret table, startup
  list) and PCR platform (`SecretKeys` default now 7 keys, `AddSecretFileErrors`). Release notes: phase 6.

Checkpoint 3 result: in-memory 3650 / 3517 / 133 skipped / 0 failed; File 3650 / 3517 / 133 / 0 failed.

Checkpoint 3: commit `feat(iap): google service-account key file, aliases and startup messages (FG-045)`; SampleGame,
Platform.Web tests green.

## Phase 4 — Game grant resolver (US5, FG-043)

- [x] T040 Public types (FR-040): `IIapGrantResolver`, `IapGrantRequest`, `IIapGrantContext` (business project); the context
  wraps the command context read-only (no `Set`, claim, outbox). Done when: architecture test — the business project still
  references Core only (ARC-01); API compiles with XML doc.
  — `src/GameServer.Modules.Iap/IapGrantResolver.cs` (internal `IapGrantContext`, `IapGrantResolution`). `NewSeed` is namespaced
  with `iap.grant_resolver:`. Architecture tests green.
- [x] T041 Registration (FR-041): `IapModuleOptions.UseGrantResolver<T>(reads)`; `IapModule.Describe()` builds the `iap.purchase`
  descriptor per instance (Reads = declared reads); resolver registered transient. VERIFY the startup endpoint check (PCR platform
  §20) and the wire-contract export accept a descriptor that differs from `IapPurchaseHandler.Descriptor` only by Reads; record
  the finding here. Done when: unknown read aggregate → existing startup line; a second `UseGrantResolver` → `ArgumentException`.
  — `IapPurchaseHandler.Reading(reads)` + `IapModuleDefinition.Describe(purchaseReads)`; reads that are empty, repeated or touched
  (`wallet`, `inventory`, `iap`) → `ArgumentException` too. The module registers the resolver transient (only through the option).
  **Finding:** neither the startup endpoint check nor the wire-contract export reads a command's Reads: `RouteDeclaration.Command`
  keeps operation, profile and permission only, and `WireCatalogBuilder` reads the Reads of queries only — so a descriptor that
  differs from `IapPurchaseHandler.Descriptor` only by Reads is accepted (`IapGrantResolverHttpTests` starts such a host and buys).
- [x] T042 Handler integration (FR-042..FR-045): order verified → configured → binding (phase 5 slot) → claim → resolver → fit →
  grant or park → count → `payment`; `PurchaseCount` reads `IapState.purchaseCounts`. Done when: tests — resolver grants by a
  seeded aggregate; resolver over cap → parked with its grants; not called for `ALREADY_GRANTED` and replay (call counter); first
  purchase count 0, second 1.
  — `IapPurchaseHandler(catalog, resources, reporter = null, grantResolver = null)`; `IapGrantResolverHandlerTests` (kit) and
  `IapGrantResolverHttpTests` (HTTP).
- [x] T043 Invalid output (FR-046): empty, unknown resource, quantity 0 or over `maxQuantity` → `InvalidOperationException`
  naming the resolver → `INTERNAL`, nothing committed (claim free: the same token then succeeds after the fix). Done when: green.
  — also a null element and a negative quantity. HTTP: 500 `INTERNAL`, the host log holds the message with the resolver's full
  name, the wallet is unchanged, and after the "fix" the same token is granted `OK`.
- [x] T044 Kit (FR-047): `CommandContextDouble.Create("iap.purchase", …, new IapModule(o => o.UseGrantResolver<T>(…)))` with
  `SeedAggregate`; `PreviewCommit` of granted and parked outcomes. Done when: TestKit tests green; `TestKitArchitectureTests`
  allow-list changed only if a new internal is used (record which).
  — no TestKit change was needed (`Create` already runs the given module instance's `Describe()`; the seeding method is `Seed`).
  The tests live in `tests/SampleGame.Tests/IapGrantResolverHandlerTests.cs` (the TestKit test project does not reference the IAP
  or sample modules). Allow-list unchanged.
- [x] T045 Sample tests (FR-048, SC-004): test-only resolver (chapter-like value from a sample aggregate, first-time bonus) over
  HTTP on in-memory and File. Done when: green; the sample host itself registers no resolver.
  — `StageGrantResolver` (100 gems per unlocked stage of `progression`, 500 gold the first time); theory over
  `TestStoreKind.InMemory` and `File`; replay returns the same result bytes and `ALREADY_GRANTED` does not call the resolver.
  `samples/SampleHost/Program.cs` unchanged (`AddModule<IapModule>()`).
- [x] T046 Docs (FR-049): PCR `iap` "Resolver", consumer guide IAP section (register, read, test, first-time bonus, pre-023
  counts), module-authoring note on `ReplaceHandler`. Done when: the guide example compiles as a fixture or test.
  — consumer guide §17.4; its example is compiled verbatim as `GuideStageGrantResolver` and run by
  `The_consumer_guide_example_grants_by_stage_with_a_first_time_bonus`; module-authoring §6 note.

Checkpoint 4 result: in-memory 3668 / 3535 / 133 skipped / 0 failed; File 3668 / 3535 / 133 / 0 failed.

Checkpoint 4: commit `feat(iap): game grant resolver with read access and purchase counts (FG-043)`; Iap, TestKit,
SampleGame, Architecture tests green.

## Phase 5 — Claim owner and account binding (US6, FG-041)

- [x] T050 Core claim owner (FR-050): default interface member on `ICommandContext` (owner unknown by default);
  `CommandContext` reads `playerId` of the marker it already loads (`CommandContext.cs:126-141`); `InitializerContext` forwards;
  `CommandContextDouble.SeedClaim(collection, key, playerId)`; `EconomyOperations.ClaimExternalAsync`. Done when: Platform tests
  (own marker, other's marker, anonymized marker → other, fresh claim) and kit tests green; a hand-written `ICommandContext`
  double still compiles (default member).
  — `ICommandContext.TryClaimWithOwnerAsync(collection, key)` → `ClaimOwner` (`Claimed`, `ThisPlayer`, `OtherPlayer`, `Unknown`; new
  file `src/GameServer.Core/Commands/ClaimOwner.cs`). A key already held by this command answers `ThisPlayer`; a marker without
  `playerId` answers `Unknown`. `CommandContext.ClaimAsync` (internal) is the one implementation; `InitializerContext` forwards it
  under its own limit; the kit's `DetachedTransaction` stores the seeded `playerId`. `tests/GameServer.Platform.Tests/Commands/
  ClaimOwnerTests.cs` (fresh, own, other, anonymized → other, legacy → unknown, initializer view, a hand-written context).
- [x] T051 `granted_to` (FR-051, FR-052): `ALREADY_GRANTED` details from `iap.purchase`. Done when: `IapTests.Receipt_used_by_
  another_player_is_already_granted` asserts `other_player`; a same-player resend asserts `this_player`; details reach
  `CommandResponse.details` (BC-11).
  — constants `IapGrantedTo` (business); `IapTests` assert `CommandResponse.Details`; kit test of the three seeded owners
  (`IapAccountBindingTests.The_kit_reports_the_seeded_claim_owner_in_already_granted`). SDK `IapPurchases.GrantedTo(result)` and
  constants `GrantedToDetail` / `GrantedToThisPlayer` / `GrantedToOtherPlayer` (Client tests compare them with the server's).
- [x] T052 Account token (FR-055, FR-056): `IapAccountToken.For(playerId)` (business project) and SDK
  `IapPurchases.AccountToken(playerId)` (same file as T016); one shared test vector asserted in Platform/SampleGame tests and
  Client.Tests; length ≤ 64, UUID format. Done when: both suites green with the same vector.
  — `src/GameServer.Modules.Iap/IapAccountBinding.cs`. Vectors computed independently (Python `hashlib`) and pinned in both suites:
  `p_vector` → `ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2`, `p_7Kq2mZ` → `97e9fbd6-9902-8cf1-a03d-21615a7fcf0b`, `người chơi` →
  `83920d01-92c8-86c4-8fc7-bbd60c46a278`; the Client test also compares the SDK with the server function. Version nibble 8 (RFC 9562
  custom UUID) — Apple's acceptance of a version-8 UUID as `appAccountToken` is part of [VERIFY] V32.
- [x] T053 Verifiers (FR-054): `VerifiedPurchase.AccountToken`; Google `obfuscatedExternalAccountId`, Apple `appAccountToken`;
  fake `bound:{token}:{ref}`. Done when: `StoreVerifierTests` cover present/absent for both stores and the fake; payment record
  unchanged (`A_payment_record_has_exactly_the_documented_fields` green).
  — empty string = no token. Fake: `bound:{token}:{reference}` (the reference may hold colons; an empty part is invalid).
  `StoreVerifierTests.Each_store_reports_the_account_token_of_the_purchase_when_present`.
- [x] T054 Binding check (FR-053): `Iap:AccountBinding` (`Off` | `IfPresent`, invalid value → startup line); mismatch →
  `PURCHASE_ACCOUNT_MISMATCH` (12006) before the claim. Done when: tests — `IfPresent` mismatch (token stays unclaimed: the right
  player then gets OK), match → OK, absent → OK, `Off` → mismatch ignored.
  — Deviation: `IapOptions.AccountBinding` is a **string** (case ignored), parsed by the validator, not the enum: the platform does
  not turn a binder conversion error of a module's options into a report line (it escapes as `InvalidOperationException`, seen with
  `Required`), and an enum also binds any number. Public enum `IapAccountBinding` and `IapPurchaseSettings` (business, registered by
  the module) carry the parsed mode to the handler. Token compared without case. `IapAccountBindingTests` (HTTP + kit).
- [x] T055 Docs (FR-057): PCR `iap` (granted_to, binding, restore = resend, transfer out of scope → slice K, support path), PCR
  unity-sdk (`AccountToken` with Unity IAP), consumer guide. Done when: each out-of-scope item of FR-057 is stated once in PCR `iap`.
  — PCR iap "Chủ của claim, restore và account binding" (+ error table rows); PCR unity-sdk; consumer guide §9 rows, §17.1 table,
  §17.5; PCR platform claim line.

Checkpoint 5 result: in-memory 3690 / 3557 / 133 skipped / 0 failed; File 3690 / 3556 / 133 / 1 failed — the known timing test
`AnalyticsContractTests.The_guides_rules_…` (message now captured, see "Flaky tests seen"); green 3 × alone on File.

Checkpoint 5: commit `feat(iap): claim owner in ALREADY_GRANTED and optional account binding (FG-041)`; Platform, TestKit,
SampleGame, Client tests green.

## Phase 6 — Release and verify

- [x] T060 `release-notes-draft.md` (like 022): fixed list, BC-1..BC-6 with zh-pvp migration (`IapHttpTests` Remove Ads,
  `CashPackHttpTests` 101st voucher → deliver, client acknowledge rule, `--provision` for `pa_iap`, replace
  `GoogleServiceAccountJson.cs` / `ServiceAccountJsonCheck.cs` / FG-045 marker by the alias option, `DevToolsHostTests` line count,
  `DEVOPS_CONTAINER.md` §4.1, optional resolver for CASH packs with the pre-023 count caveat), "unchanged" list (`payment` schema,
  `IsDefinitelyNotCommitted`, versions `0.7.0`), VERIFY table. zh-pvp list read against the game repo (read-only). Done when:
  every BC of the spec has a row and a migration line.
  — `specs/023-iap/release-notes-draft.md`: six BC rows (BC-5 also covers the old two "not set" lines of the pair, replaced by one
  line naming every way) and a nine-step zh-pvp checklist read at `deadgate-server` `103a88a` (file:line references). Found while
  reading: the host's in-memory push of the pair and the alias must go **together** (both set = "set more than one way");
  `GoogleServiceAccountJsonEnvironmentVariableTests` reads `IapOptions.Google.ServiceAccountEmail`, which the alias does not fill;
  `IapHttpTests.cs:98` rows `df.shop.gold.not_in_catalog` / `df.shop.skipads.pack005usd` move to `PRODUCT_NOT_CONFIGURED` (BC-2).
  VERIFY table: V-CB1..V-CB3 (Couchbase), V30..V32 (stores).
- [x] T061 `--no-incremental` Release build 0 warnings; full suite in-memory and File; `GAMESERVER_SCRIPT_TESTS=1`
  Architecture.Tests. Done when: totals recorded here (expected: baseline + new tests, 0 failed, same skips).
  — Build 0 warnings / 0 errors. In-memory 3690 / 3557 passed / 133 skipped / 0 failed; File 3690 / 3557 / 133 / 0 failed (first
  run each); `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests 99 / 99 / 0 skipped. Baseline (T001) 3539 / 3406 / 133: +151 tests,
  same skips. The two flaky tests above passed in both runs.
- [ ] T062 Round gate (not runnable here): Couchbase integration suite incl. `--provision` creating `pa_iap` and a parked
  purchase + delivery on Couchbase; real stores — V30 store acknowledge/refund facts, V31 OAuth with a real key file (JSON, base64,
  file ways) against Google, V32 `obfuscatedExternalAccountId` / `appAccountToken` names and presence on a real purchase. Done
  when: listed in the release notes "VERIFY" table with the command or procedure to run.
  — Open: no Couchbase, Docker or network to Google / Apple on this machine. The table in `release-notes-draft.md` lists what must
  run: V-CB1 Couchbase integration suite; V-CB2 `--provision` creates `pa_iap` on a pre-023 scope (idempotent); V-CB3 parked
  purchase + delivery on two Couchbase instances (+ account-delete purge); V30 store acknowledge / refund facts; V31 real Google
  OAuth with each key way (JSON text, base64, file, zh-pvp alias); V32 account token field names / presence and Apple accepting a
  version-8 UUID.
- [x] T063 tech-lead review; fix; re-review until APPROVE. Done when: review sections appended here with every finding fixed or
  owner-deferred.
  — r1 CONDITIONAL (0 Critical, 2 Major, 6 minor): all fixed except m6, kept with the reason recorded ("Review r1"). r2 APPROVE with
  two nits, both fixed ("Review r2").

## Review r1 (2026-12-03: CONDITIONAL — 0 Critical, 2 Major, 6 minor)

- [x] M1 A purchase that can never fit is no longer parked (`db29ea2`). Shared internal `IapGrantLimits.OverCap(grants, resources)`
  (total per resource > `maxQuantity`, saturating sum). (1) Rule `iap.products` sums the valid lines of each resource of a product
  (new public `ResourceReferences.TryGetMaxQuantity`): one line on the product key, `the grants of '{resource}' add up to {total},
  more than its maxQuantity {max}: the purchase could never be delivered. Fix: merge or lower the grants of that resource, or raise
  its maxQuantity (IAP-01).`; a line over the cap stays its own line and is left out of the total. `IapGrantResolution.Problem`
  reports `grants of '{resource}' adding up to {total} (maxQuantity {max})` → `INTERNAL`, nothing committed. (2) `iap.purchase`,
  after the resolver and before the fit check: `QUANTITY_LIMIT_EXCEEDED`, nothing committed (`ShouldAcknowledge` false), Error log
  `iap purchase can never fit: …` + counter `iap_purchase_never_fits_total` (`IIapReporter.PurchaseNeverFits`). Unreachable with a
  validated `iap.json` and resolver; kept for handlers built from other catalogs. (3) `iap.deliver_parked` keeps an entry over the
  current cap (after the unknown-resource check), never discards it, Warning `iap.deliver_parked kept parked purchase {id} …` + counter
  `iap_parked_never_fits_total` per entry per run (`IIapReporter.ParkedNeverFits`). The two new `IIapReporter` members have empty
  default bodies (an implementation written before r1 still compiles). Tests: `IapConfigRulesTests.Grants_of_one_resource_adding_up_
  past_its_max_quantity_are_one_line_on_the_product` (over, at the cap, a line over the cap); `IapGrantResolverHandlerTests` rows
  `grants of 'gem' adding up to 1200`; `IapParkingHandlerTests.A_purchase_that_could_never_fit_is_rejected_not_parked_and_reported`
  and `An_entry_over_a_lowered_cap_is_kept_and_reported_in_every_run_and_does_not_block_later_ones`;
  `IapParkingHttpTests.An_entry_over_a_cap_lowered_after_parking_is_kept_warned_and_counted_in_every_delivery` (park on one host,
  deliver twice from a second host on the same store with `resources.json` sword cap 4: kept, 2 warnings, counter 2). No per-product
  `whenFull` flag (follow-up in the release notes).
- [x] M2 Rollout order and refund limitation (`2aa60b4`). Mechanism checked in code: the framework gate — GM
  `PUT /gm/v1/ops/gate/min-client-version` (`gm.ops_gate_min_client_version`, permission `ops.maintenance`, audited
  `ops.gate.min_client_version`) writes `gate/gate` `minClientVersions[platform]`; `StoreGateEvaluator` answers 426
  `UPDATE_REQUIRED` from `X-Platform` + `X-Client-Version` on every Player API and login (PCR platform §15). Release notes: zh-pvp
  checklist step 0 (ship the client using `IapPurchases.ShouldAcknowledge` + deliver, raise the minimum version, then deploy the
  server); noted that at `103a88a` stage 2 has not shipped (`KNOWN_LIMITATIONS.md:13`), so step 0.2 matters only if an old-rule
  stage-2 build reached players; BC-1 fix column; "Known limitation: parked entries are not re-checked against refunds" (support
  matches by `orderId`); follow-ups `whenFull` and refund re-check. PCR iap: "Giới hạn đã biết" paragraph.
- [x] m1 `ShopTests.Two_concurrent_purchases_on_two_instances_with_funds_for_one` sums the ledger of both hosts (each host's sink
  holds the records of the commands it committed), as `SampleGameEndToEndTests` does.
- [x] m2 `AnalyticsContractTests.The_guides_rules_give_ul_per_local_month_and_active_days_per_player`: every copy of the payment and
  of the ledger record of `google:GPA.real-a2` is the same line, one after dedupe by `transactionID` / `eventId`, and at least one
  record was written again (payment + ledger copies > 2), instead of exact counts 1 and 2.
- [x] m3 `IapGrantRequest.MaxGrants` = 32: more → `INTERNAL` (`{n} grants (at most 32)`); 32 grants with a gem total at the cap pass
  (`The_most_grants_and_a_total_at_the_cap_are_accepted`). Committed with M1 (same `Problem` method and message).
- [x] m4 `IapParkingHttpTests.Deliveries_on_two_instances_deliver_the_parked_purchase_once` (two sample hosts on one
  `InMemoryDocumentStore`, each delivery retried with its request id on `CONCURRENT_UPDATE`: delivered counts {0, 1}, one iap ledger
  entry over both sinks) and `IapDiscardGmTests.A_delivery_racing_a_discard_ends_with_exactly_one_of_them` (delivered + discard
  `PARKED_PURCHASE_NOT_FOUND`, or discarded with one audit + empty delivery; list empty; gem balance matches).
- [x] m5 The binding check requires `PlayerId is { Length: > 0 }` before `IapAccountToken.Matches`: an empty id is a mismatch, not
  `ArgumentException` → `INTERNAL`. Test `IapAccountBindingTests.An_actor_with_an_empty_player_id_matches_no_token`. A null id is
  not testable: the context refuses a player-aggregate command whose actor has no target player.
- [x] m6 Not changed, documented (`IIapReporter` XML, PCR iap, release notes deviations): the command context has no after-commit
  callback, and the route's after-execute hook sees only the serialized wire result, runs only over HTTP and also for replays.
  `iap.deliver_parked` always commits, so a report repeats only when an attempt is retried after a write conflict.

Review r1 result: `--no-incremental` Release build 0 warnings / 0 errors; in-memory 3700 / 3567 passed / 133 skipped / 0 failed;
File 3700 / 3567 / 133 / 0 failed (+10 tests, same skips). m1 and m2 tests 10 × each on in-memory and 10 × each on File: 40 / 40
green (both failed only under full-suite load before; both full runs above were green). Commits: `db29ea2` (M1 + m3), `2aa60b4`
(M2 docs), then the minors commit (m1, m2, m4, m5, m6 + this section).

## Review r2 (2026-12-03: APPROVE — 2 nits)

- [x] n1 A total past `long.MaxValue` is over the cap, also for a cap of `long.MaxValue` (it saturated before, so the over-cap check
  passed while `EconomyOperations.Fits` said it did not fit). `IapGrantLimits.OverCap` checks `grant.Quantity > long.MaxValue - sum`
  before adding and reports `Total = long.MaxValue`; the `iap.json` rule sums in `Int128`, so its line shows the exact total.
  Tests: `IapParkingHandlerTests.A_total_past_long_max_value_could_never_fit_even_under_a_cap_of_long_max_value` (rejected, not
  parked, reported) and `IapConfigRulesTests.A_total_past_long_max_value_is_over_a_max_quantity_of_long_max_value` (one line with
  9223372036854775808; a single line at the cap passes).
- [x] n2 Release notes step 0.2: confirm the zh-pvp stage-2 client sends `X-Platform` and `X-Client-Version` (SDK
  `GameServerClientOptions.Platform` / `ClientVersion`); without `X-Platform` no minimum applies (`GateMiddleware.cs:92`); the GM
  `platform` and `minVersion` must match what the client sends.

Review r2 result: Release build 0 warnings / 0 errors; SampleGame IAP, Google service account and store verifier classes 163 / 163
(in-memory), SampleGame IAP classes 83 / 83 (File), Platform.Web config-rule classes 39 / 39, Gm IAP classes 7 / 7. Full suite not
re-run: the change touches only `IapGrantLimits`, the `iap.json` rule, their tests and docs.
