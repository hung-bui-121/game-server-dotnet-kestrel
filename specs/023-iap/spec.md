# Feature Specification: IAP — paid purchases over a cap are parked, public verifier choice, Google service-account key file, game grant resolver, claim owner and optional account binding (slice 023)

**Feature Branch**: `023-iap` (from `022-sdk-testkit` @ `716daaf`)

**Created**: 2026-12-03

**Status**: Draft

**Input**: Improvement round 2 (owner, 2026-12-03), friction log of `D:\mpsworkspace\deadgate-server` (zh-pvp): FG-042, FG-044,
FG-045, FG-043, FG-041 — in that priority order (owner). Research with file:line: `research.md`.

## Scope note (verified on `023-iap` @ `716daaf`, research 2026-12-03)

- Purchase flow: the receipt is verified **before** the runner (`IapModule.cs:48-65`, `CommandEndpointFactory.cs:189-199`), then
  `iap.purchase` claims `extref::iap_{store}::{ref}` and grants the `iap.json` items one by one (`IapModel.cs:89-119`). A grant over
  `maxQuantity` answers economy's `QUANTITY_LIMIT_EXCEEDED` and rolls everything back, after the store took the money; PCR `iap`
  does not list the code (`docs/pcr/iap.md:23-29`). The server never acknowledges; the client does (`docs/pcr/iap.md:54`).
- Verifier choice `UseFakeVerifier ?? AllowsDevelopmentTools` lives in two `internal` places (`IapModule.cs:68-100`,
  `IapOptionsValidator.cs:14-33`); `FakeStoreReceiptVerifier` has a public constructor (`FakeStoreReceiptVerifier.cs:10`).
- Google credentials: email + multi-line PEM only (`IapOptions.cs:33-45`); the "not set" line always names `Iap__Google__…`
  (`IapOptionsValidator.cs:61-70`). zh-pvp converts a base64 key file in 256 lines of host code (`GoogleServiceAccountJson.cs`).
- Grants are fixed per product; the descriptor is static (Touches `wallet`, `inventory`, no Reads; `IapModel.cs:86-87`) and
  `ReplaceHandler` keeps it (`ExtensionRegistry.cs:30-36`). The runner uses the registry's descriptor (`CommandRunner.cs:66-67`).
- `ALREADY_GRANTED` does not say whose claim it is, although the marker stores `playerId` (`CommandContext.cs:143-149`); no
  verifier reads an account binding (Google `obfuscatedExternalAccountId`, Apple `appAccountToken`).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A paid purchase that does not fit is kept, never lost (Priority: P1) — FG-042

A player pays for a product whose grant would exceed a resource's `maxQuantity` (Remove Ads bought a second time with a new token,
a 101st voucher). The server keeps the payment, tells the client it may acknowledge, and delivers the goods once they fit.

**Acceptance Scenarios**:

1. **Given** a player at the cap of a resource, **When** a verified purchase of a product granting it arrives, **Then** the answer
   is `PURCHASE_PARKED` with a receipt (committed), no balance changes, the claim and the `payment` record are committed, and the
   `iap` section lists one parked entry with the product's grants (FR-001, FR-002, FR-004).
2. **Given** a product with two grants where only the second does not fit, **Then** neither is granted and the whole product is
   parked (FR-001).
3. **Given** a parked entry and room for it, **When** the player calls `iap.deliver_parked`, **Then** its grants are added with an
   `iap` ledger entry per grant (same `transactionID` as the purchase), the entry is removed, and an entry that still does not fit
   stays without blocking later ones (FR-006, FR-007).
4. **Given** a parked purchase, **When** the client resends it with the same request id, **Then** it is a replay of
   `PURCHASE_PARKED`; with a new request id it is `ALREADY_GRANTED` (`granted_to = this_player`) (FR-003, FR-052).
5. **Given** a verified purchase of a product missing from `iap.json`, **Then** the answer is `PRODUCT_NOT_CONFIGURED` (not
   `INVALID_RECEIPT`), nothing is committed and an error is logged; after the config is fixed the same token is granted (FR-009).
6. **Given** the docs and the SDK, **Then** PCR `iap` lists every code `iap.purchase` can answer (economy codes included) with
   "acknowledge or not", and `IapPurchases.ShouldAcknowledge(result)` is true exactly for committed answers and `ALREADY_GRANTED`
   (FR-010, FR-011).

### User Story 2 - Support closes a parked purchase it refunded (Priority: P2) — FG-042

1. **Given** a parked entry, **When** a GM with `purchase.discard` calls `iap.discard_parked` with a reason, **Then** the entry is
   removed, an audit entry holds the removed entry, and nothing is granted (FR-008).
2. **Given** an unknown parked id, **Then** the answer is `PARKED_PURCHASE_NOT_FOUND` and nothing is written (FR-008).

### User Story 3 - A game route reuses the framework's verifier choice (Priority: P1) — FG-044

1. **Given** a host, **When** game code resolves `IStoreReceiptVerifiers`, **Then** it gets the verifiers the module selected
   (fake only in Development/Test) and `UsesFakeVerifiers` (FR-020, FR-021).
2. **Given** Staging with `GameServer:Staging:AllowCheatModule=true`, **Then** the verifiers are real and
   `Iap:UseFakeVerifier=true` still fails the start (FR-022; 021 rule).
3. **Given** game code, **Then** it cannot construct `FakeStoreReceiptVerifier` (constructor internal) (FR-023).
4. **Given** a game `toDomainAsync` that calls `IapVerification.VerifyAsync`, **When** the store is down, **Then** the client gets
   503 `STORE_UNAVAILABLE` with `retry_after_ms`, exactly as from `iap.purchase` (FR-024).

### User Story 4 - DevOps sets the Google key file as one secret (Priority: P2) — FG-045

1. **Given** `Iap:Google:ServiceAccountJson` set to the key file text or its base64, or `Iap:Google:ServiceAccountJsonFile` set
   to a readable key file, **Then** the host starts and the Google verifier signs with that account (FR-030, FR-031).
2. **Given** a host that declared `GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")`, **When** that variable is
   missing while the real verifier serves, **Then** the one IAP line names that variable first, then the other accepted ways, and
   no line names keys the deployment cannot use alone (FR-032, FR-034).
3. **Given** two ways set at once, or a value that is not a service-account key file, **Then** one startup line names the keys
   and the problem, and no output (violation, log, exception message) contains any part of the value (FR-033, FR-035).
4. **Given** the JSON in an `appsettings*.json` outside Development/Test, **Then** the start fails (OPS-08) (FR-036).
5. **Given** game code, **Then** `IapOptions.UsesFakeVerifier(gameServerOptions)` is the public rule both the validator and the
   verifiers use (FR-037).

### User Story 5 - A game decides what a purchase grants (Priority: P2) — FG-043

1. **Given** `new IapModule(o => o.UseGrantResolver<CashPackResolver>(reads: ["progress"]))`, **When** a CASH pack is bought,
   **Then** the resolver reads `progress` in the purchase transaction and its grants are committed with the claim, receipt, ledger
   and `payment` record (FR-040..FR-043).
2. **Given** a resolver, **Then** it never runs for `ALREADY_GRANTED`, a replay or a rejection before the claim, and its result is
   what the receipt replays (FR-042).
3. **Given** a resolver grant that does not fit, **Then** the purchase is parked with the resolver's grants (FR-044).
4. **Given** a first-time bonus rule, **When** the resolver reads the purchase count of the product, **Then** it is the number of
   earlier claimed purchases of that product by this player (granted or parked) (FR-045).
5. **Given** a resolver returning an empty list or an unknown resource, **Then** the purchase fails with `INTERNAL`, nothing is
   committed, and the log names the resolver (FR-046).
6. **Given** a handler test, **Then** the kit runs `iap.purchase` with the resolver and seeded game aggregates (FR-047).

### User Story 6 - The client knows whose claim a token is, and a leaked token cannot be claimed (Priority: P3) — FG-041

1. **Given** a token already claimed, **When** it is sent again, **Then** `ALREADY_GRANTED` carries `details.granted_to` =
   `this_player` or `other_player` (FR-050, FR-051).
2. **Given** `Iap:AccountBinding=IfPresent` and a purchase whose store account token differs from
   `IapAccountToken.For(requesting player)`, **Then** the answer is `PURCHASE_ACCOUNT_MISMATCH` and the token stays unclaimed; a
   purchase without a token is checked as today (FR-053, FR-054).
3. **Given** the docs, **Then** PCR `iap` states that transfer between accounts is not supported (slice K) and what support does
   (FR-057).

### Edge Cases

- Parked list full (`IapState.MaxParked` = 20): the 21st purchase over a cap is rejected `QUANTITY_LIMIT_EXCEEDED` as today
  (nothing committed, client must not acknowledge), logged at error level.
- Two grants of the same resource in one product: the fit check sums them; overflow of `long` counts as "does not fit".
- `iap.deliver_parked` with nothing parked or nothing that fits: OK, empty delivery, receipt written (idempotent per request id).
- Two `iap.deliver_parked` in parallel: one commits; the other's transaction re-runs on the new state and delivers nothing (OK,
  empty), or answers `CONCURRENT_UPDATE` (409) after its attempts are exhausted. Never delivered twice.
- A parked entry of a resource later removed from `resources.json`: `iap.deliver_parked` skips it (logged), support discards it.
- Receipt expired (019 TTL) then the same request id is resent: the handler runs again → `ALREADY_GRANTED` (`this_player`).
- A player deleted after parking: `pa_iap` is purged with the account; the claim marker is anonymized (`granted_to` =
  `other_player` for any later sender).
- `granted_to` for a marker without `playerId` (none known) or from a context that cannot tell (kit default): detail absent.
- Account binding `IfPresent` with a fake purchase: the fake verifier reports a token only for payload `bound:{token}:{ref}`.
- A resolver that reads an aggregate not in its declared reads: `InvalidOperationException` (as for any handler).
- `Iap:UseFakeVerifier=false` in Development: real verifiers, all key checks (existing rule), aliases honoured.

## Requirements *(mandatory)*

### Over-cap purchases: park, deliver, discard (FG-042)

- **FR-001** `iap.purchase` checks, before writing anything, that every grant of the purchase fits (per resource: current balance
  + sum of its grants ≤ `maxQuantity`, no `long` overflow), with the same arithmetic as `EconomyOperations.Apply` (one public helper
  in `EconomyOperations`, e.g. `Fits(context, catalog, grants)`, used by both). All fit → grant as today. Otherwise nothing is
  granted and the purchase is parked (FR-002).
- **FR-002** New player aggregate `iap` (module `iap`, collection `pa_iap`, client-visible, wire message `gameserver.iap.v1.IapState`):
  `parked` entries (`id` from `NewId("iap.parked")`, `store`, `productId`, `transactionId` = `IapAnalytics.TransactionId`, `orderId`
  when known, `grants`, `parkedAtUtc`, `reason` = `quantity_limit`) and `purchaseCounts` (FR-045). No purchase token in it.
  `iap.purchase` Touches become `wallet`, `inventory`, `iap`.
- **FR-003** A parked purchase commits with `CommandOutcome.Commit(result, PURCHASE_PARKED)`: the claim, the parked entry, the
  purchase count and the unchanged `payment` record (money was taken); no ledger entry. Result: `granted` empty, new
  `parked` (grants) and `parked_id` fields on `IapPurchaseResult` (proto, additive). Replay and `ALREADY_GRANTED` rules unchanged.
- **FR-004** New code `PURCHASE_PARKED` (12003, HTTP 200, committed, not retryable). SDK: `CommandResult<T>.Committed` true.
- **FR-005** At most `IapState.MaxParked` = 20 entries **[DEFAULT]**; a purchase that would exceed it is rejected with
  `QUANTITY_LIMIT_EXCEEDED` (nothing committed), error log `iap purchase over cap and parking full` with player, product and
  `transactionID` (no token), and counter `gameserver_iap_parking_full_total`.
- **FR-006** New Player command `iap.deliver_parked` (route `iap.deliver_parked`, `POST /api/v1/iap/parked/deliver`, empty request;
  Touches `wallet`, `inventory`, `iap`): for each parked entry in order, if all its grants fit (FR-001 helper) grant them with
  `LedgerSource("iap", transactionId, orderId)` and remove the entry; else keep it. Result: delivered entries (id, product,
  grants) and the number still parked. Always OK. An entry naming a resource missing from the catalog is kept and logged.
- **FR-007** Ledger analytics of a delivery equal those of a direct grant of the same purchase (`sourceType = iap`, same
  `externalReference`); no second `payment` record.
- **FR-008** New GM command `iap.discard_parked` (permission `purchase.discard`, declared by module `iap`; route under
  `/gm/v1/players/{playerId}/iap/parked/discard`, JSON body `parkedId`, `reason` required; Touches `iap`): removes the entry, audit
  entry with the removed entry as `before`; unknown id → `PARKED_PURCHASE_NOT_FOUND` (12005, 200), nothing written. GM console page
  out of scope (API + OpenAPI only).
- **FR-009** A verified purchase of a product missing from `iap.json` → new code `PRODUCT_NOT_CONFIGURED` (12004, 200, not
  retryable), before the claim; error log with store and product id (no token). `INVALID_RECEIPT` keeps only "the store refused".
- **FR-010** Docs: PCR `iap` error table lists every code of `iap.purchase` (`INVALID_RECEIPT`, `PRODUCT_NOT_CONFIGURED`,
  `PURCHASE_ACCOUNT_MISMATCH`, `ALREADY_GRANTED` + `granted_to`, `PURCHASE_PARKED`, `QUANTITY_LIMIT_EXCEEDED` (parking full only),
  `STORE_UNAVAILABLE`, core codes) with an "acknowledge / finish?" column, the store facts (Google 3-day refund of unacknowledged
  purchases, Apple re-delivery, [VERIFY] V30), the parked lifecycle and the support procedure; PCR economy the fit helper; consumer
  guide §9 rows; KNOWN-style "what the client must do" list.
- **FR-011** SDK: `IapPurchases.ShouldAcknowledge(CommandResult<IapPurchaseResult>)` and an overload for a `GameServerException`
  (always false), in one new package file with its `.meta`; constants `ErrorCodes.PurchaseParked`, `ProductNotConfigured`,
  `PurchaseAccountMismatch`, `AlreadyGranted` with XML doc (commit meaning, acknowledge rule). `IsDefinitelyNotCommitted` lists
  unchanged (all new codes are HTTP 200).
- **FR-012** Generated files regenerated with WireGen (proto, `FrameworkRoutes`, `FrameworkSections` with `Iap`, wire-contract
  golden); none hand-edited.

### Public verifier choice (FG-044)

- **FR-020** Public `IStoreReceiptVerifiers` (business project): `IStoreReceiptVerifier? Find(string store)`,
  `IReadOnlyCollection<string> Stores`, `bool UsesFakeVerifiers`; registered as a singleton by `IapModule`; the module's endpoint
  uses it. The implementation stays internal.
- **FR-021** The fake/real decision is made once, by `IapOptions.UsesFakeVerifier(GameServerOptions)` (FR-037); the
  implementation refuses fake outside `AllowsDevelopmentTools` at construction (unchanged) and the validator at startup (unchanged).
- **FR-022** Test: Staging + `GameServer:Staging:AllowCheatModule=true` + `Iap:UseFakeVerifier` unset → real verifiers;
  `=true` → startup line (021 rule kept).
- **FR-023** `FakeStoreReceiptVerifier` constructor `internal` (constants stay public); framework tests use `InternalsVisibleTo`.
- **FR-024** Public `IapVerification.VerifyAsync(IStoreReceiptVerifiers, string store, string productId, string receiptPayload,
  CancellationToken)`: same argument checks (`BAD_REQUEST`) and `StoreUnavailableException` → `STORE_UNAVAILABLE` 503 with
  `RetryAfterMs = 2000` as the endpoint, which calls it. XML doc: call only before the runner (a `toDomainAsync` of
  `MapPlayerCommand`), so `STORE_UNAVAILABLE` keeps meaning "not committed" (022).
- **FR-025** 022 guard: `STORE_UNAVAILABLE` throw sites are the helper and nothing inside a handler (source test or grep task);
  `LoginCommitSemanticsTests` green unchanged.
- **FR-026** Docs: PCR `iap` "Verifier" (public pieces, game route recipe), consumer guide IAP section.

### Google service-account key file and messages (FG-045)

- **FR-030** `GoogleOptions.ServiceAccountJson` (key file text, or base64 / base64url of it, whitespace ignored, UTF-8 BOM
  accepted) and `GoogleOptions.ServiceAccountJsonFile` (path; read once at startup). Accepted file: JSON object, `type` =
  `service_account` when present, non-empty `client_email` and `private_key` (PEM RSA private key, same check as today).
- **FR-031** Exactly one of: `ServiceAccountJson` (or an alias, FR-032), `ServiceAccountJsonFile`, the pair `ServiceAccountEmail`
  + `ServiceAccountPrivateKeyPem`. The verifier receives the resolved email and key; `token_uri` of the file is ignored
  **[DEFAULT]**.
- **FR-032** `IapModule` options: `GoogleServiceAccountJsonKeys(params string[] configurationKeys)`: extra configuration keys read
  for the JSON, in order, before `Iap:Google:ServiceAccountJson`; any value set counts as "the JSON way".
- **FR-033** Startup lines (prefix `[module iap]`): none set while real verifiers serve → **one** line naming every accepted way,
  aliases first, each key with its environment-variable spelling (`:` → `__`; a root key is its own spelling); more than one set →
  one line naming the keys that are set; unreadable/invalid file → one line naming the key (and, for the file way, the path) and
  the reason class (not base64, not JSON object, not a service account, missing field, key not an RSA private key, file unreadable).
- **FR-034** The other "not set" lines keep naming their own keys (`PackageName`, Apple keys) as today.
- **FR-035** No secret in any output: a test sets a sentinel inside every field of a broken and a valid key file and asserts the
  sentinel appears in no startup violation, exception message or captured log line (parser messages are never surfaced).
- **FR-036** OPS-08: the JSON (default key and every alias) in a JSON settings file outside Development/Test fails the start (the
  IAP module's own check, same wording as `DeploymentChecks`); `Iap:Google:ServiceAccountJson` added to the default `SecretKeys`.
- **FR-037** Public static `IapOptions.UsesFakeVerifier(GameServerOptions)` = `UseFakeVerifier ?? AllowsDevelopmentTools`; the
  validator and `IStoreReceiptVerifiers` call it; `IapOptionsValidator` stays internal.
- **FR-038** Tests: each way verifies a stubbed Google purchase end to end (`StoreVerifierTests` stub HTTP: the assertion's `iss`
  is the file's `client_email` and its signature verifies with the file's key); the existing email + PEM tests stay green.
- **FR-039** Docs: PCR `iap` startup table, environments guide (`:56-62`, `:93`, `:103-109`), container guide (`:109`), consumer
  guide; release notes give zh-pvp the replacement of `GoogleServiceAccountJson.cs`.

### Game grant resolver (FG-043)

- **FR-040** Public `IIapGrantResolver` (business project): `ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest
  request, IIapGrantContext context)`; `IapGrantRequest(VerifiedPurchase Purchase, IReadOnlyList<IapGrant> CatalogGrants)`;
  `IIapGrantContext`: `Actor`, `Now`, `Config`, `Get<T>(aggregateId)` (declared reads + `wallet`, `inventory`, `iap`),
  `PurchaseCount(store, productId)`, `NewSeed(purpose)`. No write, claim or outbox member. Pure like a handler (CMD-04).
- **FR-041** Registration: `new IapModule(o => o.UseGrantResolver<TResolver>(reads: [...]))` (new constructor; the parameterless
  one stays); one resolver per deployment; resolver created per run from DI; `iap.purchase` Reads = the declared reads (startup
  checks of unknown aggregates apply). The module descriptor is built per instance; `IapPurchaseHandler.Descriptor` stays the
  default (no resolver).
- **FR-042** Order in `iap.purchase`: verified → product configured (FR-009) → account binding (FR-053) → claim → resolver (null =
  catalog grants) → fit check → grant or park → purchase count → `payment`. The result (granted or parked grants) is what the
  receipt replays.
- **FR-043** The product must exist in `iap.json` even with a resolver (the product allow-list) **[DEFAULT]**.
- **FR-044** Resolver grants that do not fit are parked (FR-002) with the resolver's grants.
- **FR-045** `IapState.purchaseCounts["{store}:{productId}"]` incremented by every committed `iap.purchase` (granted or parked);
  read by `PurchaseCount`. Purchases before 023 are not counted (migration note).
- **FR-046** Invalid resolver output (empty list, unknown resource, quantity outside 1..`maxQuantity`) →
  `InvalidOperationException` naming the resolver → `INTERNAL`, nothing committed; the client must not acknowledge.
- **FR-047** Kit: `CommandContextDouble.Create("iap.purchase", …, new IapModule(o => o.UseGrantResolver<T>(…)))` runs the resolver
  with seeded aggregates; `PreviewCommit` works for granted and parked outcomes (test in TestKit tests).
- **FR-048** Sample game: a resolver test double in tests (not in the sample host) proving a chapter-based grant and a first-time
  bonus (in-memory and File).
- **FR-049** Docs: PCR `iap` "Resolver", consumer guide IAP section (register, read, test, first-time bonus), module-authoring
  note that `ReplaceHandler` keeps the descriptor.

### Claim owner and account binding (FG-041)

- **FR-050** Core: a default interface member on `ICommandContext` that claims and reports the existing marker's owner
  (claimed / held by this actor's player / held by another / unknown); default implementation = `TryClaimAsync` + unknown.
  `CommandContext` reads `playerId` from the marker it already loads; `InitializerContext` forwards; `CommandContextDouble` reports
  the owner seeded by a new `SeedClaim(collection, key, playerId)` overload. `EconomyOperations.ClaimExternalAsync` exposes it.
- **FR-051** `iap.purchase` → `ALREADY_GRANTED` with `details.granted_to` = `this_player` / `other_player`; absent when unknown.
  No other answer changes; no new route.
- **FR-052** Docs: same-player restore = resend → `ALREADY_GRANTED` + `this_player` → acknowledge; `other_player` → acknowledge,
  show the support path.
- **FR-053** `Iap:AccountBinding` = `Off` (default) **[DEFAULT]** | `IfPresent` (startup check of the value). With `IfPresent`, a
  verified purchase carrying an account token different from `IapAccountToken.For(actor.PlayerId)` → `PURCHASE_ACCOUNT_MISMATCH`
  (12006, 200), before the claim; no token → no check.
- **FR-054** `VerifiedPurchase.AccountToken` (init-only, `string?`): Google `obfuscatedExternalAccountId`, Apple `appAccountToken`
  ([VERIFY] V32); fake verifier payload `bound:{token}:{ref}`.
- **FR-055** `IapAccountToken.For(playerId)`: a lowercase UUID string derived only from the player id (documented algorithm,
  SHA-256 based, RFC 4122 variant bits), ≤ 64 characters (Google limit), same in server (business project) and SDK
  (`IapPurchases.AccountToken(playerId)`), pinned by one shared test vector in both test suites.
- **FR-056** SDK: `GameServerClient`-independent static helper (FR-055) so the game passes it to Unity IAP
  (`SetObfuscatedAccountId` / `appAccountToken`); docs in PCR unity-sdk.
- **FR-057** Out of scope, stated in PCR `iap`: moving a claim or entitlement to another account (needs identity take-over,
  slice K), subscriptions, a server-side acknowledge, `Required` binding mode.

### Release

- **FR-060** Release-notes draft: fixed list, BC-1..BC-6 with zh-pvp migration (below), VERIFY table (Couchbase + real stores),
  "unchanged" list (`payment` schema, `IsDefinitelyNotCommitted`, versions `0.7.0`).

## Breaking Changes

| Id | Change | Who notices | zh-pvp migration |
| --- | --- | --- | --- |
| BC-1 | A paid purchase that does not fit answers `PURCHASE_PARKED` (committed) instead of `QUANTITY_LIMIT_EXCEEDED`; the claim is kept, so a resend is a replay / `ALREADY_GRANTED` | clients and tests expecting the rejection; flows that resend after making room | `IapHttpTests.A_second_remove_ads_…`: expect `PURCHASE_PARKED`, then `ALREADY_GRANTED` (`this_player`). `CashPackHttpTests.The_101st_voucher_…`: after `store.cash_pack_redeem` call `iap.deliver_parked` instead of resending the same request id. Client stage 2: acknowledge on `PURCHASE_PARKED`, show "waiting for space", call deliver after a redeem; keep "block buying Remove Ads when owned" (UX). Remove Ads duplicates become support cases (GM discard after refund) |
| BC-2 | Product missing from `iap.json` answers `PRODUCT_NOT_CONFIGURED` (was `INVALID_RECEIPT`) | clients matching `INVALID_RECEIPT` | client: same handling (no acknowledge); `KNOWN_LIMITATIONS.md` row "product id chờ Play Console" now has its own code |
| BC-3 | `iap.purchase` Touches `iap`; new collection `pa_iap`; new section `iap` in snapshots and command updates | Couchbase deployments; clients that list sections | run `--provision` (Beta/Uat/Prod) before the new build serves; regenerate the client's framework protos/sections (WireGen) |
| BC-4 | `FakeStoreReceiptVerifier` constructor internal | code that built a fake verifier | none (zh-pvp builds none) |
| BC-5 | One Google key way at a time: setting the JSON and the email + PEM pair together fails the start | deployments that set both | zh-pvp: replace `GoogleServiceAccountJson.cs`, `ServiceAccountJsonCheck.cs` and the `FRAMEWORK-GAP: FG-045` marker by `new IapModule(o => o.GoogleServiceAccountJsonKeys("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64"))`; keep its "removed ways" refusal only if still wanted; `DevToolsHostTests` count 1 IAP line (was 1 host + 2 framework); `DEVOPS_CONTAINER.md` §4.1 drop the "ignore 2 lines" note |
| BC-6 | `ALREADY_GRANTED` of `iap.purchase` carries `details.granted_to` | clients that assert empty details | none expected |

Additive (no break): `IStoreReceiptVerifiers`, `IapVerification.VerifyAsync`, `IapOptions.UsesFakeVerifier`, the JSON ways,
`IIapGrantResolver` (zh-pvp may later grant CASH by chapter directly and drop the voucher round trip; first-time bonus via
`PurchaseCount`, note pre-023 buyers count 0), `Iap:AccountBinding`, `IapAccountToken`, SDK `IapPurchases`, new `ErrorCodes`
constants, `iap.deliver_parked`, `iap.discard_parked`.

## Success Criteria

- **SC-001** No path of `iap.purchase` with a verified, configured product commits a claim without either a grant or a parked
  entry, and none rejects after the claim except parking-full (FR-005); a resolver programming error fails as `INTERNAL` with
  nothing committed (tests: over-cap single and multi-grant, resolver over-cap, deliver).
- **SC-002** Remove Ads twice and 101st voucher scenarios (sample-game equivalents) end with the money accounted: one `payment`
  record each, goods granted or parked, deliverable after room is made.
- **SC-003** zh-pvp's FG-045 workaround is replaceable by one module option (test with its variable name and messages).
- **SC-004** A resolver test grants by a read aggregate and a first-time bonus, in-memory and File, and in the kit.
- **SC-005** No secret value or decoded part appears in any startup/log output (sentinel test).
- **SC-006** Build 0 warnings; full suite green on in-memory and File; 022 guard green unchanged; Couchbase and real-store items
  in the round gate.

## Assumptions

- [DEFAULT] Park for every product, no per-product clamp ("entitlement") option (research R1).
- [DEFAULT] `MaxParked` = 20; parking-full keeps today's rejection.
- [DEFAULT] Resolver read-only + framework purchase counts; product must exist in `iap.json`.
- [DEFAULT] `Iap:AccountBinding` default `Off`.
- [DEFAULT] `token_uri` of the key file ignored.
- `payment` analytics schema unchanged; Unity package and `GameServerFrameworkVersion` stay `0.7.0` (round-close step); IAP
  module descriptor version → `0.2.0` [VERIFY what it drives, T010].
- No Couchbase, no network to Google/Apple here: `pa_iap` provisioning, real OAuth with a key file, real purchases, store field
  names (V30–V32) join the round gate.

## Out of Scope

Moving a claim/entitlement between accounts (identity take-over, slice K); subscriptions; server-side acknowledge/consume;
refund / RTDN / voided purchases (IAP-03); multi-quantity purchases (Google `quantity`); `Required` account binding; a GM console
page for parked purchases; automatic delivery of parked entries (at login or purchase); game writes from the resolver; parking of
unconfigured products.
