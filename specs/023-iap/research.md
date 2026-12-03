# Research: 023 iap

Read on `023-iap` @ `716daaf` (2026-12-03; branch made from the approved 022). Paths are relative to the framework root; the IAP
business project is `src/GameServer.Modules.Iap/` (abbreviated `iap/`), the adapter project `src/GameServer.Modules.Iap.Adapters/`
(abbreviated `iapa/`), the SDK package `sdk/unity/com.gameserver.client/` (`pkg/`). Friction log: `D:\mpsworkspace\deadgate-server\
docs\framework-feedback\FRICTION_LOG.md` FG-041 (l. 756), FG-042 (770), FG-043 (784), FG-044 (798), FG-045 (812). zh-pvp server read
at `103a88a` (read-only).

## R1 — A paid purchase whose grant exceeds a cap (FG-042, FR-001..FR-019)

**Facts.**

- Flow: `POST /api/v1/iap/purchase` → `IapModule.VerifyAsync` (`iapa/IapModule.cs:48-65`) calls the store **before** the runner,
  awaited as `toDomainAsync` (`src/GameServer.Platform.Web/Commands/CommandEndpointFactory.cs:197`) after the replay check
  (`:189`, `replayFirst: true` for this overload, `:38-51`) and before `runner.ExecuteAsync` (`:199`). Then
  `IapPurchaseHandler.HandleAsync` (`iap/IapModel.cs:89-119`) runs in the transaction.
- Handler order: invalid verification **or** product missing from `iap.json` → `INVALID_RECEIPT` (`:92-95`, one code for a forged
  receipt and for a real payment of an unconfigured product); claim `extref::iap_{store}::{ref}` (`:97-100`) → `ALREADY_GRANTED`
  when it exists; then one `EconomyOperations.Grant` per catalog grant (`:108-114`), each returning its error as a rejection;
  then the `payment` analytics event (`:117`).
- `EconomyOperations.Apply` (`src/GameServer.Modules.Economy/EconomyOperations.cs:68-111`) writes each grant into the context as
  it goes (`:97-106`) and answers `QUANTITY_LIMIT_EXCEEDED` on overflow (`:84`) or over `maxQuantity` (`:92-95`). A rejection
  rolls back everything: the claim, earlier grants, the ledger entries and the payment event
  (`src/GameServer.Core/Commands/ICommandHandler.cs:64-70`). So a product with two grants where only the second overflows
  needs an **all-or-nothing pre-check**, not a late rejection, if anything is to be committed.
- `iap.json` quantities are capped per grant at the resource's `maxQuantity` (`iap/IapConfigRules.cs:71`, rule `iap.products`),
  so a single grant never exceeds the cap on an empty balance; the cap is reached through the **balance** (Remove Ads bought
  twice, the 101st voucher in zh-pvp).
- A committed outcome may carry a business code: `CommandOutcome.Commit(result, code)` (`ICommandHandler.cs:61-62`); the SDK
  reports it as `CommandResult<T>.Committed` (non-empty receipt id, 022 review r1 M1). No new runner mechanism is needed to
  answer "paid and kept, but not granted".
- PCR `iap` error table (`docs/pcr/iap.md:23-29`) lists `INVALID_RECEIPT`, `ALREADY_GRANTED`, `STORE_UNAVAILABLE` only — the
  economy codes a grant can return are missing (FG-042 docs part). The consumer guide §9 code table has the `STORE_UNAVAILABLE`
  row only (`docs/guides/consumer-guide.md:763`).
- The server never acknowledges or consumes; the client does after a success (`docs/pcr/iap.md:54`; zh-pvp
  `docs/KNOWN_LIMITATIONS.md:17`). Store facts (external, **[VERIFY] V30**): Google Play refunds a purchase not acknowledged within
  3 days (a consumed purchase is acknowledged); the store re-presents unacknowledged purchases to the app. App Store has no
  acknowledgement and no automatic refund: `finish()` only removes the transaction from the queue, an unfinished one is
  re-delivered at each launch.
- Today's outcome of an over-cap paid purchase: Google — refunded after 3 days **only if** the client does not acknowledge a
  rejection; Apple — paid, nothing granted, re-presented forever and rejected each time. zh-pvp pins the rejection
  (`tests/ZhPvp.Tests/Game/IapHttpTests.cs:127-145`: second Remove Ads, claim not kept) and **builds on it** for CASH vouchers:
  redeem, then resend the same request id → granted (`tests/ZhPvp.Tests/Game/CashPackHttpTests.cs:109`,
  `docs/KNOWN_LIMITATIONS.md:18`).
- Receipts expire (slice 019 TTL); after that a resend of the same request id runs the handler again (claim → `ALREADY_GRANTED`).

**Options.**

| Option | For | Against |
| --- | --- | --- |
| A. Grant anyway past `maxQuantity` | player gets what was paid | breaks the economy invariant every reader assumes (ECO-07); overflow still impossible to grant |
| B. Clamp to the cap, commit | simple; fine for a pure entitlement | silently keeps money for nothing (CASH, gold) |
| C. **Park**: commit claim + payment record + a parked entry, answer a committed code; deliver later or discard after a support refund | never loses money silently, never breaks a cap, idempotent, client can acknowledge safely, covers Apple | new aggregate + delivery command + GM discard; zh-pvp's resend-after-redeem flow changes |
| D. Keep rejecting, document "never acknowledge a rejection" | no code | Apple players lose money; relies on every client getting it right; the exact trap FG-042 reports |

**Decision.** C (park), one rule for every product; the "entitlement" clamp (B, the friction log's proposal) is rejected as a
default because a second **distinct** token is a second real payment (the same token is already `ALREADY_GRANTED`), and parking
makes it a visible support case. Details:

1. Before writing anything, the handler checks that **all** of the product's grants fit (sum per resource, overflow-safe). Fit →
   grant as today. Not fit → no grant; a parked entry is added to the new per-player aggregate `iap` with the grants of that moment
   (the price paid), the claim and the `payment` record commit, and the answer is the committed code `PURCHASE_PARKED`.
2. `iap.deliver_parked` (Player): grants every parked entry that fits now, in parked order, all-or-nothing per entry, with the
   ledger source of the original purchase (`iap`, its `transactionID`, order id); an entry that does not fit stays and never blocks
   later ones. Always OK (empty delivery included).
3. `iap.discard_parked` (GM, audited): support removes an entry after refunding it in the store console.
4. Parked list bounded (`IapState.MaxParked` = 20); a purchase that would be the 21st keeps today's rejection
   (`QUANTITY_LIMIT_EXCEEDED`, nothing committed), logged at error level: a deliberate, documented edge.
5. A real payment of a product missing from `iap.json` gets its own rejection code `PRODUCT_NOT_CONFIGURED` (was
   `INVALID_RECEIPT`), logged at error level. Not parked: the fix is a config change, after which the store's re-presentation of
   the unacknowledged purchase grants it (Google within 3 days); parking it would make the client acknowledge and lose that.
6. Client rule, documented once and given as an SDK helper: acknowledge / finish iff the answer is committed (`OK`,
   `PURCHASE_PARKED`) or `ALREADY_GRANTED`; never after a rejection or an unknown outcome (resend the pending command first, 022).

**Traps.** `Apply` writes as it goes: the pre-check must use the same overflow/cap arithmetic (one helper in
`EconomyOperations`, used by both). The parked entry stores the payment `transactionID` (`iap/IapAnalytics.cs:26-36`), never the
purchase token (LOG-05 spirit; the token stays only in the claim key). `pa_iap` is a new collection: Couchbase deployments must run
`--provision` before the new build serves (aggregate collections are `pa_<id>`,
`src/GameServer.Core/Aggregates/PlayerAggregateDescriptor.cs:85-88`; purge removes `pa_*` by key,
`src/GameServer.Platform/Registry/ModuleRegistryDeletion.cs:17-25`). A client-visible aggregate changes the wire contract and the
generated SDK files (`pkg/Runtime/Generated/FrameworkSections.cs:31`, `Iap.cs`): regenerate with WireGen, never hand-edit (014).

## R2 — Verifier selection (FG-044, FR-020..FR-026)

**Facts.**

- `StoreVerifiers` is `internal sealed` (`iapa/IapModule.cs:68-100`), registered as a singleton (`:34`), resolved only by the
  module's endpoint (`:55`). Rule `options.UseFakeVerifier ?? gameServer.AllowsDevelopmentTools` (`:75`); fake outside
  Development/Test throws at construction (`:76-80`). The validator repeats the same rule (`iapa/IapOptionsValidator.cs:22-33`).
- Public already: `IStoreReceiptVerifier`, `VerifiedPurchase`, `StoreUnavailableException` (`iap/IapModel.cs:9-43`),
  `GooglePlayReceiptVerifier`, `AppleJwsReceiptVerifier`, and `FakeStoreReceiptVerifier` **with a public constructor**
  (`iapa/FakeStoreReceiptVerifier.cs:10`): any code can build a fake verifier in any environment today.
- `AllowsDevelopmentTools` = Development or Test, never widened by `GameServer:Staging:AllowCheatModule`
  (`src/GameServer.Platform/GameServerOptions.cs:96-100`); `AllowsDevProfile` is the widened one (`:107-110`). The 021 rule
  ("fake IAP stays off in Staging") holds because IAP uses the former.
- The mapping `StoreUnavailableException` → `GameServerException(STORE_UNAVAILABLE) { RetryAfterMs = 2000 }` is inline in the
  endpoint (`iapa/IapModule.cs:61-64`); a game route that verifies must repeat it.
- Precedent: identity exposes its fake/real rule as `public static bool IdentityProviders.UsesFake(options, gameServer)`
  (`src/GameServer.Modules.Identity.Adapters/Providers/IdentityProviders.cs:215`).
- zh-pvp constructs none of the verifier types (grep at `103a88a`); it only copies the rule (R3).

**Decision.** Public interface `IStoreReceiptVerifiers` (business project, next to `IStoreReceiptVerifier`) registered in DI by
the module: `Find(store)`, `Stores`, `UsesFakeVerifiers`; the internal class implements it and keeps the construction-time refusal.
`FakeStoreReceiptVerifier` keeps its public constants but its constructor becomes `internal`, so the only fake instances are the
module's own, created only where `AllowsDevelopmentTools`. Public helper `IapVerification.VerifyAsync(verifiers, store, productId,
payload, ct)` returns the `VerifiedPurchase` with the same `BAD_REQUEST` / `STORE_UNAVAILABLE` mapping as the endpoint, documented
"call it only before the runner (a `toDomainAsync`)": that keeps 022's `STORE_UNAVAILABLE` = not committed true for game routes.

## R3 — Google service-account configuration (FG-045, FR-030..FR-039)

**Facts.**

- `GoogleOptions` has `PackageName`, `ServiceAccountEmail`, `ServiceAccountPrivateKeyPem`, `TokenUri`, `ApiBaseUri`
  (`iapa/IapOptions.cs:33-45`); no key-file input. The verifier imports the PEM at every assertion (`iapa/
  GooglePlayReceiptVerifier.cs:173-189`).
- Validator: `internal` (`iapa/IapOptionsValidator.cs:14`); "not set" line always names `Iap__Google__…` (`:61-70`), whatever the
  deployment actually uses; RSA check by import + sign (`:76-89`); messages never print values (`:12`).
- OPS-08 file check: `GameServerOptions.SecretKeys` lists `Iap:Google:ServiceAccountPrivateKeyPem` (`GameServerOptions.cs:48-61`),
  checked against every JSON file provider outside Development/Test (`src/GameServer.Platform.Web/Hosting/DeploymentChecks.cs:
  97-105`). The array is replaced, not merged, by binding (`GameServerOptions.cs:46`): a game that set its own list would miss a new
  default key (zh-pvp does not set it, grep).
- zh-pvp workaround (`src/ZhPvp.Host/Iap/GoogleServiceAccountJson.cs`, 256 lines): reads root key
  `IAP_GOOGLE_SERVICEACCOUNTJSONBASE64` (`:26`; single underscores never map to `:`), decodes base64/base64url with whitespace
  (`:200-229`), checks `type = service_account`, `client_email`, `private_key` (`:153-198`), hides parser text that may quote bytes
  (`:190-197`), pushes the two framework keys into an in-memory source (`:105-109`), refuses the old keys and the key in a JSON file
  (`:117-130`, `:246-255`), and copies the fake/real rule with a `FRAMEWORK-GAP: FG-045` marker (`:136-146`). Its tests count "1 host
  line + 2 framework lines" for a missing key (`tests/ZhPvp.Tests/Host/DevToolsHostTests.cs`).
- Test fixtures build the two keys (`tests/Shared/StagingSecrets.cs:32-34`, `tests/SampleGame.Tests/IapStartupValidationTests.cs:
  17-55`); the Google verifier is tested through a stub `HttpMessageHandler` (`tests/SampleGame.Tests/StoreVerifierTests.cs:151-190`).

**Options.**

| Option | For | Against |
| --- | --- | --- |
| A. `Iap:Google:ServiceAccountJson` (JSON text or its base64) + `ServiceAccountJsonFile` (path) + host aliases of the JSON key | one secret as Google issues it; mounted-file secrets work; zh-pvp keeps its variable name | three input ways to validate |
| B. JSON only, drop email + PEM | one way | breaks every deployment for no gain |
| C. Only reword the messages | tiny | zh-pvp keeps 256 lines of workaround |

**Decision.** A, email + PEM kept. Exactly one way may be set (else one error naming the keys that are set). Aliases come from
code: `IapModule` options `GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")`; every message names the keys
the deployment can use, aliases first, each with its environment variable spelling (a root key with single underscores is its own
spelling). The JSON (default key and aliases) gets the OPS-08 file check from the IAP module itself, independent of
`SecretKeys`, and the default key is also added to `SecretKeys`. Rule public: `IapOptions.UsesFakeVerifier(GameServerOptions)`
(the one place both the validator and the verifiers call). `token_uri` of the key file is ignored (`Iap:Google:TokenUri` stays the
only source) **[DEFAULT]**. Real Google OAuth with a real key file is a gate item (**[VERIFY] V31**).

## R4 — Game grant rules (FG-043, FR-040..FR-049)

**Facts.**

- `IapPurchaseHandler.Descriptor` is static: Touches `wallet`, `inventory`, no Reads, 1 claim (`iap/IapModel.cs:86-87`); the
  module descriptor is built by `IapModuleDefinition.Describe()` (`:122-136`) and `IapModule` has only the implicit constructor
  (`iapa/IapModule.cs:20-24`), so a host cannot add Reads.
- The runner takes the descriptor from the registry, not from the handler's static property
  (`src/GameServer.Platform/Commands/CommandRunner.cs:66-67`, `ModuleRegistry.GetCommand`, `src/GameServer.Platform/Registry/
  ModuleRegistry.cs:122`); the route declaration carries only the operation (`CommandEndpointFactory.cs:150-165`). A descriptor built
  per module instance is therefore honoured. Startup checks: Touches 1..4 and distinct, every Touches/Reads id registered
  (`ModuleRegistry.cs:318-328`); Reads have no count limit.
- `ConfigureExtensions(x => x.ReplaceHandler(...))` replaces the handler type but keeps the descriptor (`src/GameServer.Platform.
  Web/Hosting/ExtensionRegistry.cs:30-36`, `ModuleRegistry.cs:98-117`): a replacement handler still cannot read game aggregates.
- Precedent for a game hook inside a framework transaction: `IAccountInitializer` + `AccountInitializerRegistration` (name, type,
  Touches, claims; created per run from DI; pure like a handler) (`src/GameServer.Core/Accounts/AccountInitializers.cs:6-49`,
  `src/GameServer.Core/Modules/ModuleDescriptor.cs:73-77`).
- zh-pvp design without a hook: `iap.json` grants a voucher (`CASH_PACK_*`), `store.cash_pack_redeem` values it by chapter read from
  `progress` in a second transaction (`src/ZhPvp.Game/Store/StoreCashPackRedeemHandler.cs:25-30`); the game also declares its own
  rule on `iap.json` (`src/ZhPvp.Game/Catalog/GameConfigDeclarations.cs:35`). First-time bonus deferred (FG-043 "B-D").

**Options.**

| Option | For | Against |
| --- | --- | --- |
| A. `IIapGrantResolver` registered through `new IapModule(o => o.UseGrantResolver<T>(reads))`, read-only view, runs after the claim | claim-once, receipt, ledger and payment stay framework code; one transaction | read-only: a rule that must remember something needs data the framework keeps |
| B. Let `ReplaceHandler` also extend Reads/Touches | maximal freedom | the game re-implements claim, ledger, payment, parking: the FG-044 drift FG-043 wants to avoid |
| C. Game route verifying itself (FG-044 helper) | already possible after R2 | duplicates the purchase path; two IAP paths |

**Decision.** A, read-only **[DEFAULT]**, plus per-product purchase counts kept by the framework in the `iap` aggregate so a
first-time bonus needs no write. The resolver runs after the claim (never for `ALREADY_GRANTED`), receives the verified purchase and
the catalog grants, returns null (= catalog) or a non-empty grant list; its grants then go through the R1 fit check (park when they
do not fit). The product must still exist in `iap.json` (the allow-list of products). Invalid output (empty, unknown resource,
quantity outside 1..`maxQuantity`) is a programming error → `INTERNAL`, nothing committed, logged with the resolver's name.

**Traps.** Purchases made before 023 are not counted (counts start at 0): a first-time bonus would be granted once more to old
buyers — migration note. `CommandContextDouble.Create(operation, modules)` must build the variant descriptor from the module
instance (kit test). `iap.purchase` Touches become `wallet`, `inventory`, `iap` (3 of 4); resolver Reads add documents loaded per
attempt (cost is the game's choice).

## R5 — Claim ownership, restore and transfer (FG-041, FR-050..FR-057)

**Facts.**

- The claim key has no player id (`EconomyOperations.cs:57-66`), so one token is granted once per deployment, to whoever claims it
  first. The marker document stores `receiptId` and `playerId` (`src/GameServer.Platform/Commands/CommandContext.cs:143-149`); the
  context already reads the existing marker inside the transaction (`:126-141`) but only returns `false`. Markers are anonymized at
  account deletion (`src/GameServer.Modules.Economy/EconomyModuleDefinition.cs:24`, `DeletionTreatment.Anonymize`).
- `ALREADY_GRANTED` is the same answer for "this player already has it" and "another account took it" (`iap/IapModel.cs:97-100`;
  `tests/SampleGame.Tests/IapTests.cs:49-57`). A same-player resend under a new request id (store re-presentation, Unity restore)
  already gets `ALREADY_GRANTED` and the client acknowledges: "restore to the same player" is in effect already there, the client
  just cannot tell the two cases apart.
- No verifier reads an account binding: Google `obfuscatedExternalAccountId` (`GooglePlayReceiptVerifier.cs:79-97`), Apple
  `appAccountToken` (`AppleJwsReceiptVerifier.cs:103-125`) (**[VERIFY] V32**: field names and presence in `purchases.products.get`
  v3 and `JWSTransactionDecodedPayload`). Only one-time products are verified (`purchases.products`); no subscription support.
- `ICommandContext` implementers: `CommandContext`, `InitializerContext`, the kit's `CommandContextDouble`
  (`src/GameServer.TestKit/CommandContextDouble.cs:28`, `SeedClaim` `:220-221`). A new Core member must be a default interface
  member to keep game doubles compiling.
- Moving an entitlement between accounts needs proof that both accounts are the same person: identity take-over (slice K,
  deferred). zh-pvp moved the acceptance item to P8 (`docs/KNOWN_LIMITATIONS.md:15`).

**Decision.** This round: (1) `ALREADY_GRANTED` from `iap.purchase` carries `details.granted_to` = `this_player` / `other_player`
(absent when unknown), read from the existing marker through a new default Core member; (2) optional account binding,
`Iap:AccountBinding` = `Off` **[DEFAULT]** / `IfPresent`: the verifiers report the purchase's account token, and with `IfPresent` a
token that differs from the requesting player's (`IapAccountToken.For(playerId)`, one documented derivation shared by server and
SDK) is refused **before** the claim with `PURCHASE_ACCOUNT_MISMATCH`, so a leaked token cannot be claimed by another account.
No `iap.restore` route (nothing to restore for the same player; the detail answers the question). Transfer across players,
subscriptions and server-side acknowledgement are out of scope.

## R6 — Cross-cutting constraints

- **022 SDK classification.** `STORE_UNAVAILABLE` stays thrown only before the runner (R2 helper documented the same way); the
  new codes are HTTP 200 business codes, outside the 022 guard (core codes + non-200 module codes,
  `tests/GameServer.Client.Tests/LoginCommitSemanticsTests.cs`); `PURCHASE_PARKED` is committed (receipt id), the rejections are
  not. `IsDefinitelyNotCommitted` lists stay unchanged; a task re-runs the guard and re-checks the throw site.
- **Error codes** (IAP range 12000–12099, `iap/IapModel.cs:64-71`): 12003 `PURCHASE_PARKED` (200, committed), 12004
  `PRODUCT_NOT_CONFIGURED`, 12005 `PARKED_PURCHASE_NOT_FOUND` (GM), 12006 `PURCHASE_ACCOUNT_MISMATCH` (all 200, not retryable).
- **Analytics.** The `payment` record contract is unchanged (`tests/SampleGame.Tests/IapAnalyticsTests.cs:101`, "exactly the
  documented fields"): a parked purchase emits it (money was taken); delivery emits ledger entries only; the paying-user count test
  (`:43`) must stay exact.
- **Receipt budget.** The purchase result gains the parked grants; the 3-grant / long-product receipt test (`:200`) and
  `ReceiptParityTests` bound it.
- **Docs to update:** `docs/pcr/iap.md` (flow, errors, verifier, startup table, aggregate, routes), `docs/pcr/economy.md` (grant
  pre-check helper), `docs/guides/consumer-guide.md` §9 code table, IAP section, kit section; `docs/guides/environments-and-local-run.md`
  (`:56-62`, `:93`, `:103-109`), `docs/guides/container.md:109`, `docs/pcr/unity-sdk.md` (acknowledge helper, account token).
- **Baseline** (022 review r4): 3539 tests / 3406 passed / 133 skipped on in-memory and File; build 0 warnings.
