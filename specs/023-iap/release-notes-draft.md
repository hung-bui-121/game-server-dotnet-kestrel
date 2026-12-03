# Release notes draft — slice 023 iap

Framework `0.7.0` + slice 023 (unreleased; the version is not bumped by this slice). Input of the next round note
(`docs/releases/v0.X.Y.md`), written like the 022 draft (cross-slice ids `023/BC-n`). Branch `023-iap`, commits `29d9e1e`
(FG-042) … phase 6; on top of `7c1406d` (023 spec and tasks, 2026-12-03; the branch also carries slices 019–022, not yet on `main`). The tag, the date and the restamp of pages are a round-close step, not part
of this slice. zh-pvp facts below were read (read-only) at `deadgate-server` `103a88a`.

**Fixed:** FG-042 (a paid purchase whose goods do not fit is **parked** and committed instead of refused after payment; the player
gets it with `iap.deliver_parked`, support removes it with GM `iap.discard_parked`; a product missing from `iap.json` has its own
code), FG-044 (the fake/real verifier choice and receipt verification are public: `IStoreReceiptVerifiers`,
`IapVerification.VerifyAsync`, `iapOptions.UsesFakeVerifier`), FG-045 (the Google service account is set as the key file Google
issues — JSON text, base64 or a mounted file — with host aliases of the key and one startup line naming the keys the deployment
uses), FG-043 (a game decides what a purchase grants with a read-only `IIapGrantResolver`, with per-product purchase counts kept
by the framework), FG-041 (`ALREADY_GRANTED` says whether this player or another account holds the claim; optional account
binding refuses a leaked token before the claim). **Breaking:** BC-1 to BC-6 (table below). Owner defaults applied: over-cap
purchases are parked only (no per-product clamp), `Iap:AccountBinding` defaults to `Off`, the resolver is read-only and gets the
framework purchase counts.

**Unchanged:** the `payment` analytics record (fields and order; the account token is never written), the `ledger` record of a
grant (`externalReference` = the payment's transaction id, never a store token — also for parked purchases delivered later),
the SDK's `IsDefinitelyNotCommitted` list (every new code is HTTP 200; `PURCHASE_PARKED` commits and is not listed),
`CommitRules.CheckCode` (still refuses committing with `AGGREGATE_TOO_LARGE` / `COMMAND_OUTPUT_TOO_LARGE`), `STORE_UNAVAILABLE`
still thrown before the runner only (one throw site, `IapVerification`), the email + PEM Google keys (still a way), the Unity
package and `GameServerFrameworkVersion` (`0.7.0`), the SDK's C# 9 / netstandard2.1 and additive public API only
(`SdkPublicApiTests` baseline unchanged). The IAP module descriptor version is `0.2.0` (informational: read by nothing).

## FG-042 — parked purchases (US1, US2)

- `iap.purchase` order: verified → product in `iap.json` (`PRODUCT_NOT_CONFIGURED`, 12004, before the claim, Error log without
  token) → account binding (FG-041) → claim (`ALREADY_GRANTED` + `granted_to`) → resolver (FG-043) → **all-or-nothing fit check**
  (`EconomyOperations.Fits`, before any write) → grant, or park the whole purchase → purchase count → `payment` record.
- Park = the claim, the parked entry (aggregate `iap`, collection `pa_iap`, section `iap`), the purchase count and the `payment`
  record commit together with `CommandOutcome.Commit(result, PURCHASE_PARKED)` (12003, HTTP 200, has a receipt): the money was
  taken. `IapPurchaseResult.granted` empty, `parked` = the grants, `parked_id`. No ledger entry until delivery. A resend with the
  same request id replays `PURCHASE_PARKED`; a new request id gets `ALREADY_GRANTED`.
- A purchase that could **never** fit (the grants of one resource add up to more than its `maxQuantity`, even from a zero balance)
  is not parked (review r1 M1): `QUANTITY_LIMIT_EXCEEDED`, nothing committed (the client does not acknowledge; the store presents it
  again or refunds it), Error log `iap purchase can never fit: …` and counter `iap_purchase_never_fits_total`. `iap.json` refuses such
  a product at start (new line of rule `iap.products`, the total per resource) and resolver output with such totals is `INTERNAL`,
  so the handler branch only guards handlers built from other catalogs.
- At most `IapState.MaxParked` = 20 entries per player: the 21st over-cap purchase keeps today's `QUANTITY_LIMIT_EXCEEDED`
  (nothing committed, the store presents it again), Error log `iap purchase over cap and parking full: …` and counter
  `iap_parking_full_total` (meter `GameServer.Iap`).
- `iap.deliver_parked` (Player, `POST /api/v1/iap/parked/deliver`, empty body): delivers every entry that fits now, in order, with
  the purchase's ledger source (`sourceType = iap`, `externalReference` = transaction id, `orderId`); an entry that does not fit
  stays and does not block later ones; an entry naming a resource removed from `resources.json` stays (Warning). An entry whose
  grants of one resource exceed its `maxQuantity` **now** (cap lowered after parking) stays too, never discarded automatically:
  Warning `iap.deliver_parked kept parked purchase {id} …` and counter `iap_parked_never_fits_total` in every delivery run, per entry
  (review r1 M1). Always `OK`, with a receipt (replayable); no second `payment` record. The reports of a delivery come from every
  attempt: one retried after a write conflict reports again (review r1 m6, kept — no after-commit callback on the command context).
- `iap.discard_parked` (GM, `POST /gm/v1/players/{playerId}/iap/parked/discard`, body `{parkedId, reason}`, typed confirm,
  permission `purchase.discard` — Administrator template yes, EconomyOperator no): removes the entry after a refund in the store
  console, grants nothing, audited with `before` = the entry. Unknown id → `PARKED_PURCHASE_NOT_FOUND` (12005). No GM console page.
- No automatic delivery (login, purchase), no per-product clamp **[DEFAULT]**. Account deletion purges `pa_iap` with the player's
  other aggregates (generic `pa_*` purge); the claim marker is anonymized.
- SDK: `IapPurchases.ShouldAcknowledge(result)` (= `Committed || ALREADY_GRANTED`), `ShouldAcknowledge(exception)` (false),
  `ErrorCodes.PurchaseParked`, `ProductNotConfigured`, `AlreadyGranted`; generated `FrameworkSections.Iap`,
  `FrameworkRoutes.IapDeliverParked`. GM OpenAPI golden regenerated.

## FG-044 — public verifier choice (US3)

- `IStoreReceiptVerifiers` (business project, singleton registered by `IapModule`): `Find(store)`, `Stores`, `UsesFakeVerifiers`.
- One rule: `iapOptions.UsesFakeVerifier(gameServerOptions)` = `UseFakeVerifier ?? IapOptions.AllowsFakeVerifier(gameServer)`
  (= Development/Test). Staging with `GameServer:Staging:AllowCheatModule` (slice 021) still uses the real verifiers, and
  `Iap:UseFakeVerifier=true` there still fails the start (test `StoreVerifierChoiceTests`).
- `IapVerification.VerifyAsync(verifiers, store, productId, receiptPayload, ct)`: the purchase route's `BAD_REQUEST` and
  `STORE_UNAVAILABLE` (503, `retry_after_ms` 2000) for a game route; call it only in `toDomainAsync` (before the runner).
- `FakeStoreReceiptVerifier` constructor internal (BC-4).

## FG-045 — Google service account key file (US4)

- Exactly one way: `Iap:Google:ServiceAccountJson` (key file JSON, or base64 / base64url; whitespace ignored; UTF-8 BOM accepted)
  or a host alias, `Iap:Google:ServiceAccountJsonFile` (path, read once), or the pair `ServiceAccountEmail` +
  `ServiceAccountPrivateKeyPem`. `client_email` and `private_key` are used; `token_uri` is ignored (`Iap:Google:TokenUri` stays the
  only source) **[DEFAULT]**.
- Aliases are code: `new IapModule(o => o.GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64"))`, read before
  `Iap:Google:ServiceAccountJson`; a root key with single underscores is its own environment variable.
- Startup (`[module iap]`): none set → **one** line naming every way, aliases first, in environment-variable spelling; more than
  one set → one line naming the set keys; a broken value → one line with the key (and path) and the reason class (neither JSON nor
  base64, not a JSON object, not a service account, missing `client_email` / `private_key`, key not an RSA private key, file
  unreadable). No line, exception message or log contains any part of the value (sentinel test `GoogleServiceAccountSecretHygieneTests`).
- OPS-08: `Iap:Google:ServiceAccountJson` joins the default `GameServer:SecretKeys` (now 7 keys); the module checks its aliases (and
  the default key when a game replaced `SecretKeys`) against JSON settings files outside Development/Test with the deployment
  check's wording (new public `DeploymentChecks.AddSecretFileErrors`). Runs in serve and `--provision`.

## FG-043 — game grant resolver (US5)

- `new IapModule(o => o.UseGrantResolver<T>(reads: [...]))`: `IIapGrantResolver.ResolveAsync(IapGrantRequest, IIapGrantContext)`
  returns null (= `iap.json` grants) or a non-empty grant list. Read-only context: `Actor`, `Now`, `Config`, `Get<T>` (`wallet`,
  `inventory`, `iap` + the declared reads, state before the purchase), `PurchaseCount(store, productId)` (counted from slice 023 on),
  `NewSeed` (own namespace). Runs after the claim; never for `ALREADY_GRANTED` or a replay. Its grants are granted or parked.
- The `iap.purchase` descriptor is built per module instance (Reads = declared reads). Unknown read → the usual startup line.
  Invalid output (empty, more than `IapGrantRequest.MaxGrants` = 32 grants, null element, unknown resource, quantity below 1, or the
  quantities of one resource adding up to more than its `maxQuantity`) → `InvalidOperationException` naming the resolver →
  `INTERNAL`, nothing committed, claim free (review r1 M1, m3).

## FG-041 — claim owner and account binding (US6)

- Core: `ICommandContext.TryClaimWithOwnerAsync` (default interface member; hand-written contexts still compile) → `ClaimOwner`;
  kit `SeedClaim(collection, key, playerId)`; `EconomyOperations.ClaimExternalAsync`.
- `ALREADY_GRANTED` from `iap.purchase` carries `details.granted_to` = `this_player` / `other_player` (absent when unknown). Restore =
  resend: no new route. SDK `IapPurchases.GrantedTo(result)`.
- `Iap:AccountBinding` = `Off` (default) | `IfPresent` (case ignored; anything else → one startup line). With `IfPresent`, a
  purchase whose store account token (Google `obfuscatedExternalAccountId`, Apple `appAccountToken`, fake `bound:{token}:{ref}`)
  differs from `IapAccountToken.For(player)` → `PURCHASE_ACCOUNT_MISMATCH` (12006, HTTP 200) before the claim; an actor with an empty
  player id matches no token (mismatch, not `INTERNAL`; review r1 m5). SDK
  `IapPurchases.AccountToken(playerId)`: same UUID (vector `p_vector` → `ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2`).
- Out of scope (PCR iap): moving a claim between accounts (slice K), subscriptions, server acknowledge, `Required` binding.

## Breaking changes

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | A paid purchase that does not fit answers `PURCHASE_PARKED` (committed, receipt) instead of `QUANTITY_LIMIT_EXCEEDED`; the claim is kept, so a resend is a replay / `ALREADY_GRANTED` (FR-001..FR-005) | Clients and tests expecting the rejection; flows that resend the same request id after making room | `PURCHASE_PARKED` instead of `QUANTITY_LIMIT_EXCEEDED`; a resend after making room replays `PURCHASE_PARKED` (same request id) or answers `ALREADY_GRANTED` (new id) instead of granting | Ship the client that acknowledges on `PURCHASE_PARKED` (`IapPurchases.ShouldAcknowledge`), shows "waiting for space" from section `iap` and calls `iap.deliver_parked` after room is made, and raise the minimum client version to it **before** the 023 server serves (checklist step 0) |
| BC-2 | A verified product missing from `iap.json` answers `PRODUCT_NOT_CONFIGURED` (12004) instead of `INVALID_RECEIPT` (FR-009) | Clients and tests matching `INVALID_RECEIPT` for that case | New code; same "not committed, do not acknowledge" | Match the new code (same handling) |
| BC-3 | `iap.purchase` Touches `iap`; new aggregate/collection `pa_iap`; new section `iap` in snapshots and command updates (FR-002, FR-012) | Couchbase deployments; clients that list sections | A Beta/Uat/Live instance without `pa_iap` exits 1 before listening; a client sees section `iap` | Run `--provision` before the new build serves; regenerate the client's framework code (WireGen) |
| BC-4 | `FakeStoreReceiptVerifier` constructor internal (FR-023) | Code that built a fake verifier | Compile error | Resolve `IStoreReceiptVerifiers` |
| BC-5 | One Google key way at a time: the JSON (or an alias), the file and the email + PEM pair are exclusive; the "not set" lines of the pair are replaced by one line naming every way (FR-031, FR-033) | Deployments that set two ways (zh-pvp's host pushes the pair while its variable is also read once the alias is declared); tests asserting the two old "not set" lines | Start fails with `[module iap] the Google service account is set more than one way: …`; a missing key shows one Google line instead of two | Set one way; update the expected lines |
| BC-6 | `ALREADY_GRANTED` of `iap.purchase` carries `details.granted_to` (FR-051) | Clients or tests asserting empty details | A non-empty `details` map | None expected |

Additive (no break): `IStoreReceiptVerifiers`, `IapVerification`, `IapOptions.UsesFakeVerifier` / `AllowsFakeVerifier`,
`GoogleOptions.ServiceAccountJson` / `ServiceAccountJsonFile`, `IapModule(Action<IapModuleOptions>)`, `IapModuleOptions`,
`IIapGrantResolver` / `IapGrantRequest` / `IIapGrantContext`, `IapPurchaseHandler.Reading`, `IapModuleDefinition.Describe(reads)`,
`IapAccountBinding`, `IapPurchaseSettings`, `IapAccountToken`, `IapGrantedTo`, `VerifiedPurchase.AccountToken`,
`ClaimOwner` / `TryClaimWithOwnerAsync`, kit `SeedClaim(…, playerId)`, `EconomyOperations.Fits` / `ClaimExternalAsync`,
`DeploymentChecks.AddSecretFileErrors`, `ResourceReferences.TryGetMaxQuantity`, `IapGrantRequest.MaxGrants`, `IIapReporter` (its
r1 members `PurchaseNeverFits` / `ParkedNeverFits` have empty default bodies), `IapMetrics` (counters `iap_parking_full_total`,
`iap_purchase_never_fits_total`, `iap_parked_never_fits_total`), routes `iap.deliver_parked` / `iap.discard_parked`, permission
`purchase.discard`, codes 12003–12006, SDK `IapPurchases` and four `ErrorCodes` constants.

## zh-pvp migration checklist

Read against `deadgate-server` `103a88a` (no edit there).

0. **Rollout order: the client first (BC-1, review r1 M2).** A client that acknowledges only on `OK` / `ALREADY_GRANTED` (the
   stage-2 rule written in zh-pvp `docs/KNOWN_LIMITATIONS.md:17`) does not acknowledge `PURCHASE_PARKED`: Google refunds the purchase
   after 3 days, the parked entry stays (delivery does not check refunds, see "Known limitation" below), and a later client delivers
   goods that were refunded. So, **before the 023 server serves** Beta / Uat / Live:
   1. Ship the client build that acknowledges exactly when `IapPurchases.ShouldAcknowledge(result)` and calls `iap.deliver_parked`
      after a redeem or when section `iap` has parked entries. It can ship ahead of the server: a pre-023 server never sends section
      `iap` and never answers `PURCHASE_PARKED`, so the deliver route is not called against it.
   2. Raise the minimum client version to that build for every platform with the framework gate: GM
      `PUT /gm/v1/ops/gate/min-client-version` (`gm.ops_gate_min_client_version`, permission `ops.maintenance`, body
      `{platform, minVersion, updateUrl, reason}`, audited `ops.gate.min_client_version`; document `gate/gate`
      `minClientVersions[platform]`). The gate middleware then answers older clients 426 `UPDATE_REQUIRED` on every Player API and
      login, from their `X-Platform` + `X-Client-Version` headers (PCR platform §15; a request without `X-Platform` is not checked —
      the SDK always sends it). An old client blocked by the gate never sends the purchase, so its unacknowledged purchases stay in
      the store queue until the player updates (or Google refunds them after 3 days with nothing granted or parked).
      **Confirm first** that the zh-pvp stage-2 client sends `X-Platform` and `X-Client-Version` on every request: the framework SDK
      sends them from `GameServerClientOptions.Platform` / `ClientVersion` (its constructor refuses empty values); a request
      without `X-Platform` gets no minimum version at all (`GateMiddleware.cs:92`). The `platform` of the GM call must be the value
      the client sends (compared lower case, e.g. `android`, `ios`), and `minVersion` must compare with its `ClientVersion` (numbers
      `a.b[.c[.d]]`).
   3. Then deploy the 023 server (after `--provision`, step 1).

   Today (`103a88a`) stage 2 has not shipped (`KNOWN_LIMITATIONS.md:13`: the client still grants locally and never calls
   `iap.purchase`): build stage 2 on the 023 rule from the start; step 0.2 is needed only if a stage-2 build with the old rule
   reached players.
1. **Provision `pa_iap` (BC-3).** Each Beta / Uat / Live deploy already runs the provisioning job with the new image before the
   container swap (`docs/DEVOPS_CONTAINER.md` §5, `--provision`, exit 0 = schema complete). Nothing to add to the command: the
   new collection comes from the module registry. Dev creates it at start (`Couchbase:ProvisionOnStartup`). Do it **before** the new
   build serves, or Beta/Uat/Live exits 1 on the missing collection.
2. **Remove Ads twice (BC-1, BC-6).** `tests/ZhPvp.Tests/Game/IapHttpTests.cs:127`
   `A_second_remove_ads_is_quantity_limit_exceeded_keeps_one_and_does_not_keep_the_claim_of_its_token`: the second purchase now
   answers `PURCHASE_PARKED` (`REMOVE_ADS` max 1 still holds 1; the entry is in section `iap`), and the resend of `valid:remove-ads-2`
   with a new request id answers `ALREADY_GRANTED` with `details["granted_to"] == "this_player"` (it no longer refuses for the cap:
   the claim is kept). Ledger count stays 1; a second `payment` record is written (the money was taken). Rename the test. Keep the
   client rule "block buying Remove Ads when owned" (stage 2, fail closed): a duplicate now parks and becomes a support case (refund
   in Play Console by `orderId`, then GM `iap.discard_parked` with the ticket number).
3. **CASH voucher flow (BC-1).** `tests/ZhPvp.Tests/Game/CashPackHttpTests.cs:109`
   `The_101st_voucher_is_refused_and_after_a_redeem_the_resend_of_the_same_request_id_is_granted`: the 101st `CASH_PACK_*` purchase
   now answers `PURCHASE_PARKED` (committed). After `store.cash_pack_redeem`, the resend of the **same request id** replays
   `PURCHASE_PARKED` (it no longer grants); call `iap.deliver_parked` (`FrameworkRoutes.IapDeliverParked`) instead, which grants the
   voucher (ledger `sourceType = iap`, same transaction id). Client stage 2: acknowledge on `PURCHASE_PARKED`, call deliver after a
   redeem. `docs/KNOWN_LIMITATIONS.md` row "IAP: `QUANTITY_LIMIT_EXCEEDED` sau thanh toán": (a) and (b) become "parked, deliver after
   room"; the refusal stays only for a full parked list (20).
4. **Optional: CASH by chapter without the voucher (FG-043).** `StoreCashPackRedeemHandler` values vouchers by the highest chapter
   (`progress`) in a second command. A resolver can grant CASH directly:
   `new IapModule(o => o.UseGrantResolver<CashPackResolver>(reads: [GameAggregates.Progress]))`, reading the chapter and
   `GameCatalog.CashPackFor`, returning `null` for every other product. CASH over its cap would then park (deliver after spending).
   Not required; the voucher flow keeps working. A first-time bonus through `PurchaseCount` would count only purchases made after the
   upgrade (pre-023 buyers count 0 and would get the bonus once more).
5. **Product missing from `iap.json` (BC-2).** `IapHttpTests.cs:98` theory rows `df.shop.gold.not_in_catalog` and
   `df.shop.skipads.pack005usd` (`valid:` payloads) now answer `PRODUCT_NOT_CONFIGURED`; the `invalid` row stays `INVALID_RECEIPT`.
   `docs/KNOWN_LIMITATIONS.md` row "IAP: product id chờ Play Console": the case has its own code (and an Error log).
6. **Google service account (BC-5, FG-045).** Replace the host workaround by the module option:
   - `src/ZhPvp.Host/ZhPvpModules.cs:43` `.AddModule<IapModule>()` →
     `.AddModule(new IapModule(o => o.GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")))`.
   - Delete `src/ZhPvp.Host/Iap/GoogleServiceAccountJson.cs` (decode, the in-memory push of the pair, the
     `FRAMEWORK-GAP: FG-045` copy of the fake/real rule at `:138`) and `ServiceAccountJsonCheck.cs`. **Both at once:** with the alias
     declared and the host still pushing the derived pair, the start fails with "set more than one way". Where the host still needs
     the fake/real rule, call `iapOptions.UsesFakeVerifier(gameServerOptions)`.
   - Keep the "removed ways" refusal (`IAP__GOOGLE__SERVICEACCOUNTEMAIL`, `…PRIVATEKEYPEM`, `IAP__GOOGLE__SERVICEACCOUNTJSONBASE64`)
     only if still wanted: the framework accepts the pair, so without the refusal an old secret left in a store would make "set more
     than one way" (exit 1) — still safe.
   - The framework decodes what the host decoded (base64 / base64url, whitespace, BOM, `type`, `client_email`, `private_key`) and
     adds `Iap:Google:ServiceAccountJson` (text) and `ServiceAccountJsonFile` (mounted file) as further ways.
   - Tests: `tests/ZhPvp.Tests/Host/DevToolsHostTests.cs:102-108` expects 1 host line + 2 framework lines for a missing key; after
     the change it is **one** line: `[module iap] the Google service account is not set. Fix: set exactly one of these environment
     variables: IAP_GOOGLE_SERVICEACCOUNTJSONBASE64 or Iap__Google__ServiceAccountJson (the JSON key file of the service account, or
     its base64), Iap__Google__ServiceAccountJsonFile (the path of that file), or the pair Iap__Google__ServiceAccountEmail and
     Iap__Google__ServiceAccountPrivateKeyPem (IAP-01).` (Upgrading the framework **without** the host change gives 1 host line + this
     one framework line.) `GoogleServiceAccountJsonEnvironmentVariableTests` reads `IapOptions.Google.ServiceAccountEmail`, which the
     alias does not fill: assert on `IStoreReceiptVerifiers` (`UsesFakeVerifiers` false) or a stubbed purchase instead (framework
     pattern `GoogleServiceAccountAliasTests`). `HostConfigurationFileTests:51` may drop its own keys from the list (the module checks
     the alias outside Development/Test; `Iap:Google:ServiceAccountJson` is in the default `SecretKeys`).
   - `docs/DEVOPS_CONTAINER.md` §4.1 (`:187`): drop the note "bỏ qua hai dòng `[module iap]`"; the variable stays the same
     (`IAP_GOOGLE_SERVICEACCOUNTJSONBASE64`, one line, base64 of `sa.json`). The error lines now start `[module iap]`, not
     `[zhpvp.iap]`, and name the reason class (e.g. `… is not a usable service account key file: its "type" is not "service_account"`).
   - `docs/KNOWN_LIMITATIONS.md` row "IAP: Dev dùng verifier Google thật (TEMP RDG-195)": the variable is now a framework feature.
7. **Client acknowledge rule.** Acknowledge / finish exactly when `IapPurchases.ShouldAcknowledge(result)`: `OK`, `PURCHASE_PARKED`,
   `ALREADY_GRANTED`; never for `INVALID_RECEIPT`, `PRODUCT_NOT_CONFIGURED`, `QUANTITY_LIMIT_EXCEEDED`, `PURCHASE_ACCOUNT_MISMATCH`
   or a thrown error. Regenerate the client's framework code (WireGen) for section `iap` and the deliver route.
8. **Optional: account binding (FG-041).** Client passes `IapPurchases.AccountToken(playerId)` to Google
   `SetObfuscatedAccountId` / Apple `appAccountToken`; server `Iap__AccountBinding=IfPresent` once every client build sets it.
   Default `Off`: nothing to do.
9. **Unchanged for zh-pvp:** `payment` records, analytics files, `IsDefinitelyNotCommitted`, `STORE_UNAVAILABLE` handling, the
   framework version `0.7.0`; zh-pvp builds no `FakeStoreReceiptVerifier` (BC-4) and does not replace `SecretKeys`.

## Deviations and decisions

- `EconomyOperations.Fits` takes `(Resource, Quantity)` tuples (the economy project cannot name `IapGrant`).
- `IIapReporter` (public, business) carries the handler's logs and counter, because a business project has no logger (ARC-01).
- The parking-full counter is `iap_parking_full_total` (meter `GameServer.Iap`), without a `gameserver_` prefix.
- `UsesFakeVerifier(GameServerOptions)` is an instance method of `IapOptions` (it reads this instance's `UseFakeVerifier`), plus
  public static `AllowsFakeVerifier`.
- Two keys of the JSON way (alias + `Iap:Google:ServiceAccountJson`) count as two ways (conflict), not "first wins".
- `GooglePlayReceiptVerifier`'s public constructor resolves the account from the options alone and throws
  `InvalidOperationException` (keys, never values) without one; the module uses an internal constructor with the account its
  validation resolved (one read of the key file).
- `Iap:AccountBinding` is text, parsed by the validator: the platform does not turn a binder conversion error of module options
  into a report line, and an enum would bind any number.
- The account token is a version-8 UUID (RFC 9562); Apple's acceptance is part of V32.
- `IapModuleOptions.UseGrantResolver` also refuses reads that `iap.purchase` touches, empty and repeated ids.
- Resolver tests live in `SampleGame.Tests` (the TestKit test project references no IAP or sample module); no TestKit change.
- Review r1 m6 not changed: `iap.deliver_parked` reports a kept entry in every attempt (a write-conflict retry reports twice). The
  command context has no after-commit callback, and the route's after-execute hook sees only the wire result, runs only over HTTP and
  also for replays; moving the report there would need a platform hook (out of scope).
- Review r1 M1 delivery reports: one Warning and one counter increment per never-fitting entry per delivery run (the log names the
  entry), not one per run for all entries.

## Verification

- Release build `--no-incremental`: 0 warnings, 0 errors (T061).
- Full suite in-memory and `GAMESERVER_TEST_STORE=File`, and `GAMESERVER_SCRIPT_TESTS=1` Architecture.Tests: totals in
  `tasks.md` T061.
- Flaky tests seen (outside the slice, not changed): `ShopTests.Two_concurrent_purchases_on_two_instances_with_funds_for_one`,
  `AnalyticsContractTests.The_guides_rules_give_ul_per_local_month_and_active_days_per_player` (exact messages in `tasks.md`).

### VERIFY (round gate, T062 — not run here: no Couchbase, no Docker, no network to Google or Apple)

| # | What | Command / procedure | Expected |
| --- | --- | --- | --- |
| V-CB1 | Couchbase integration suite with the slice | `& "$HOME\.dotnet10\dotnet.exe" test --project tests/GameServer.Platform.Couchbase.IntegrationTests -c Release --output Detailed` (environment of `docs/guides/local-real-env-testing.md` §2) | 0 failed |
| V-CB2 | `--provision` creates `pa_iap` | SampleHost flavor `Dev` (`ASPNETCORE_ENVIRONMENT=Dev`) with a Couchbase admin identity on a scope created before 023 (no `pa_iap`): `dotnet run --project samples/SampleHost -c Release -- --provision` (container: `docs/guides/container.md`) | exit 0; `pa_iap` exists in the scope; a second run exit 0 (idempotent) |
| V-CB3 | Parked purchase + delivery on Couchbase | `tools/local/start-hosts.ps1 -Count 2` (flavor `Dev`, Couchbase, fake verifier): guest; `shop.buy` `sword` to its cap (10); `iap.purchase` `google` `starter_pack` `valid:cb-park-1` → `PURCHASE_PARKED`; `iap.deliver_parked` → nothing delivered; GM `resource.adjust` sword −1; deliver on the **other** instance → delivered; resend the purchase with a new request id → `ALREADY_GRANTED` + `this_player`; account delete → `pa_iap/<playerId>` purged, marker anonymized | as listed; one `payment` record; ledger entries at delivery with `externalReference` = transaction id |
| V30 | Store facts behind the acknowledge rule | Google Play Billing / StoreKit documentation and a sandbox purchase left unacknowledged / unfinished | Google refunds after 3 days and re-delivers until acknowledged; Apple re-delivers unfinished transactions and never refunds by itself |
| V31 | Real Google OAuth with a real key file | Staging-like host with `Iap:UseFakeVerifier=false`, the real `PackageName`, then in turn `Iap__Google__ServiceAccountJson` = `sa.json` text, = `base64 -w0 sa.json`, `Iap__Google__ServiceAccountJsonFile` = mounted path, and zh-pvp's alias; buy a license-test product | each way: host starts, the purchase verifies (`OK`), no `STORE_UNAVAILABLE` |
| V32 | Account token field names and presence | A real Google purchase started with `SetObfuscatedAccountId(IapPurchases.AccountToken(id))`; a real Apple purchase with `appAccountToken`; read `purchases.products.get` v3 and `JWSTransactionDecodedPayload` | `obfuscatedExternalAccountId` / `appAccountToken` present with the token (Apple accepts the version-8 UUID); `Iap__AccountBinding=IfPresent` → `OK` for the owner, `PURCHASE_ACCOUNT_MISMATCH` for another account |

## Known limitation: parked entries are not re-checked against refunds

`iap.deliver_parked` does not ask the store whether a parked purchase is still valid: a purchase refunded after it was parked
(Google's automatic refund of an unacknowledged purchase after 3 days, or a manual refund) is still delivered once the player makes
room. There is no RTDN / Voided Purchases yet (IAP-03). Support matches parked entries with refunds by `orderId` (each entry keeps the
`orderId` and the `transactionId` of its `payment` record) and removes them with GM `iap.discard_parked`. The rollout order above
(step 0) keeps old clients from creating unacknowledged parked purchases. Also in PCR iap ("Giới hạn đã biết").

## Known before the tag / follow-ups

- T063 tech-lead review (owner).
- A per-product `whenFull` choice (park / reject / clamp) for products that should not be parked (Remove Ads); today every over-cap
  purchase is parked [DEFAULT] and a purchase that could never fit is rejected (review r1 M1). Not built: no owner decision yet.
- Re-checking parked entries against store refunds at delivery (needs IAP-03 notifications).
- A GM console page for parked purchases (API + OpenAPI only).
- A platform report line for binder conversion errors of module options (today an `InvalidOperationException` escapes; IAP works
  around it for `Iap:AccountBinding` only).
