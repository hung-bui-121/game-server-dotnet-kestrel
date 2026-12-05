# Changelog

All notable changes of the framework, one section per tag. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow SemVer before 1.0 (a minor version may break, every
break is listed with its id). Each section is the short list; the release note linked under it is the full record (every
breaking change with impact and migration, configuration keys, gate results, upgrade checklist for zh-pvp).

The framework version is declared once in `Directory.Build.props` (`GameServerFrameworkVersion`); the Unity package
`com.gameserver.client` and the `gm-console` packages carry the same version, and the tag is `vX.Y.Z`.

## [0.8.1] — 2026-12-06

Full note: [`docs/releases/v0.8.1.md`](docs/releases/v0.8.1.md). Slices 025–028: improvement round 3 from the zh-pvp friction log
("clear every outstanding item", 11 FG entries; FG-017, FG-047 and FG-064 complete earlier parts). `0.8.0` had no consumer; a game on `v0.7.0`
upgrades straight to `0.8.1` with the combined checklist in the full note.

### Upgrade first (read before deploying)

- Everything under `0.8.0` below still applies when coming from `v0.7.0`.
- **No mixed fleet and no rollback below `0.8.1` once it has served**: `wallet` and `inventory` are stored at `schemaVersion: 2`
  (027/BC-13); an older pod answers `AGGREGATE_VERSION_AHEAD` for them.
- **`GameServer:Transactions:ExpirationSeconds` above 60 fails the start** (026/BC-6; default 10).
- **The first release that declares a `SplitFrom` deploys with recreate or blue/green**, never rolling (026, consumer guide §20).
- Metric `aggregate_upgrades_total` is renamed `aggregate_upgrade_reads_total` (026/BC-1).

### Added

- **Stores and analytics for jobs (025).** `IKeyValueStore.TouchAsync`; `IMaintenanceScanStore.ScanKeysAsync` (one unordered
  streamed pass of a collection's keys; on Couchbase the on-disk snapshot, so jobs are idempotent and finish after a pass that found
  no work); analytics envelope `operation` / `actorId`; `AnalyticsEventType.Omit = AnalyticsFieldOmission.Empty`; `RetainLocalDays`
  cleans every instance of the game, guarded by a `.{gameId}.{environmentId}.deployment` marker.
- **Aggregate evolution (026).** `SplitFrom` seeds a new aggregate from part of another, carried in the source until the target is
  stored, in every read path (FG-062, FG-063); `ICommandContext.Presence`; write-back of upgraded documents on touch
  (`GameServer:Aggregates:WriteBackUpgrades`, default on); host modes `--aggregate-census` / `--upgrade-aggregates` with exit codes
  0/1/3/4/5/6 and SIGTERM handling; split and upgrade metrics; consumer guide §20.
- **Economy (027).** `resources.json` flags `clientVisible`, `ledger`, `retired`; hidden balances and items never reach a client
  (platform client state filters `AddClientStateFilter<TState>`); `EconomyOperations.GrantUpTo` / `DebitUpTo` (lifetime counters,
  penalties with floor 0); `RESOURCE_RETIRED` 11006; consumer guide §19.
- **Identity (028).** Commands with one counterparty, claim reassign, per-entry outbox player; framework account-link take-over
  (`identity.link_conflict`, `identity.take_over_link`, sealed `conflict_ticket` of 300 s that is never extended, codes 14007–14009,
  `Identity:LinkConflict:TicketSeconds`, `Identity:LinkTakeOver:FormerHolder`); `AdapterOutbox` (at-least-once entries from an adapter's
  own transaction, FG-064 c); `IDefaultDisplayName` (FG-054); error details `subject=target` and `retry=new_request` honoured by the
  SDK; kit `IdentityTestSeams`; consumer guide §21.

### Changed

- The player receipt lookup sends outbox entries without their payload (027/BC-14); the GM receipt view keeps it.
- An analytics record of an outbox entry that names its own player has that player as `userID` and no `actorId` (028/BC-7, changes
  the 025 rule).
- A split from an aggregate that has a client state filter is refused at startup in every host mode.

### Breaking changes

32 entries, each with impact and migration in the full note: 025/BC-1…5, 026/BC-1…6, 027/BC-1…14, 028/BC-1…7.

### Fixed

- The write-back planner ran for every command once any `SplitFrom` existed (+1.8 KB per command); it now runs only when a touched
  aggregate can need a write-back.
- The bulk upgrade did not see SIGTERM inside a page when transactions were slower than its pace.
- Couchbase integration tests that depended on test order (collection drop lag; one shared Data Protection key ring written with
  another flavor's master key).

## [0.8.0] — 2026-12-05

Full note: [`docs/releases/v0.8.0.md`](docs/releases/v0.8.0.md). Slices 017–024: the GM tool track (GM-1, GM-2) and the
improvement round 2 from the zh-pvp friction log (27 FG entries, 2 of them in part).

### Upgrade first (read before deploying)

- **Ship the client before the server** if the game sells IAP: an over-cap purchase now answers `PURCHASE_PARKED`, which an
  old client never acknowledges (023/BC-1, checklist step 0).
- **Every player logs in once again**: session tokens change format (019/BC-1).
- **Run `--provision` before the new build serves** Beta/Uat/Live: new collection `pa_iap` and index
  `ix_profile_display_name_key` (023/BC-3, 019).
- **Mixed `v0.7.0` / `0.8.0` instances are not supported** (019): stop all old instances before the new ones serve.
- **Economy needs active analytics** outside Development/Test: the money ledger is now an analytics event (019/BC-2).
- **The analytics folder must be on SSD or block storage**: guaranteed events are flushed to disk before the command answers.
- **Sign in to the GM console again** once per browser: GM cookie names change (018/BC-1).

### Added

- **GM API contract (017).** A GM OpenAPI document that describes every GM operation for a generic console (operation ids,
  tags per area, bodies, `x-gm-*` keys), served at `GET /gm/v1/console/openapi.json`; GM body rules declared once with
  DataAnnotations and validated on the server (400 with `errors` per JSON path); routes `gm.auth_methods`,
  `gm.console_catalog`, `economy.resource_options`, `identity.ban_scopes`; `/me` returns `frameworkVersion` / `gameVersion`;
  kit `GmOpenApiSnapshot`.
- **GM console (018).** The `gm-console/` npm workspace: shell `@gameserver/gm-shell` (React + Vite + Mantine, typed client,
  read pages for players, receipts, staff, ops) and the default app `@gameserver/gm-console-default`; hosting on its own
  origin of the same site (CORS, `__Host-` cookies, SSO return to `Gm:Console:BaseUrl`); static-host reference `deploy/`.
- **Read-only queries (020).** `MapPlayerQuery`, `QueryDescriptor` (`Self` / `AnyPlayer`), `IQueryHandler`: a read costs no
  transaction and no receipt; another player is read through client-visible members only; per-player query limiter
  (`GameServer:Queries:*`); SDK `SendQueryAsync`; kit `QueryContextDouble`.
- **Ops and dev tools (021).** `--check-config [<path>]` checks the game config without a store, secrets or ports; Staging
  cheat switch `GameServer:Staging:AllowCheatModule` (audited `dev_command`); hosting helpers `GameServer.Hosting`
  (`GameServerHost`, `AddGameServerStore`, `AddDevelopmentTools`); `build/GameServer.Consumer.props` and the analyzer
  configs; container template and guide.
- **SDK and test kit (022).** SDK section events for removals and `SectionsReset`; `IsDefinitelyNotCommitted`,
  `EarlierAttemptMayHaveCommitted`, `CommandResult<T>.Committed`; guest login retries `CONCURRENT_UPDATE` (at most 2); kit
  `PreviewCommit` / `PreviewAccountCreation` (what the runner would commit, receipt and result sizes);
  `StoreFaultInjector.InterleaveNextGetMany`.
- **IAP parked purchases (023).** A paid purchase that does not fit is committed as `PURCHASE_PARKED` and delivered later
  (`iap.deliver_parked`); GM `iap.discard_parked`; new codes `PURCHASE_PARKED` (12003), `PRODUCT_NOT_CONFIGURED` (12004),
  `PARKED_PURCHASE_NOT_FOUND` (12005), `PURCHASE_ACCOUNT_MISMATCH` (12006); read-only grant resolver `IIapGrantResolver` with
  purchase counts; `ALREADY_GRANTED` carries `granted_to`; optional `Iap:AccountBinding`; public receipt verification
  (`IStoreReceiptVerifiers`, `IapVerification.VerifyAsync`); Google key file as JSON, base64 or file; SDK `IapPurchases`.
- **Self-granting IAP resolver and per-request scope (024).** Core: `CommandScope`, `ICommandScopeResolver<TRequest>`,
  `.ScopedBy<T>()`, `ICommandContext.Scope` — a command loads only the aggregates its request needs, within the declared bound.
  IAP: `UseSelfGrantingResolver<T>(mayTouch, mayRead)` lets a game sell products from its own table and grant them with its own
  code inside `iap.purchase` (verify, claim, purchase counts, `payment`, ledger source `iap` stay in the framework; a
  rejection commits nothing); per-product startup checks. Helpers `EconomyAggregates.For` / `TouchesFor`, static
  `IapOptions.UsesFakeVerifier`. Metric `iap_self_grant_rejected_total`. Sample `stage_packs.json` + `StagePackResolver`.
- New configuration keys: `Gm:Cookies:SameSite`, `Gm:Console:BaseUrl`, `GameServer:Commands:ReceiptRetentionHours`,
  `GameServer:Queries:PerPlayerConcurrency`, `GameServer:Queries:PerPlayerQueueLimit`, `GameServer:Staging:AllowCheatModule`,
  `Iap:Google:ServiceAccountJson`, `Iap:Google:ServiceAccountJsonFile`, `Iap:AccountBinding` (defaults in the full note).

### Changed

- **Storage footprint (019).** Receipts keep only what replay needs and expire `ReceiptRetentionHours` (default 25 h) after
  commit; the outbox is stripped once relayed; aggregate envelope `{schemaVersion, rev, updatedAtUtc, state}` with an opt-in
  compact state format (`wallet`, `inventory`); one session document per player; slimmer claim markers and identity mappings.
  One sample account: 30 documents / 17 988 B on `v0.7.0` → 8 documents / 1 182 B after expiry (−93.4 %).
- **Money ledger (019).** Written as the analytics event `ledger` v1 instead of a growing collection.
- **Session tokens (019).** `{playerId}.{secret}` with an HMAC derived from `DataProtection:MasterKey`; an older token of the
  deployment answers `SESSION_REPLACED`, a forged one `UNAUTHENTICATED`.
- **In-memory and File stores (021)** moved to `GameServer.Platform.LocalStore`; a host no longer ships
  `GameServer.Platform.Testing`.
- **Dev endpoints (021)** get the Player envelope in every environment (gate, timeout, limiter).
- **Outbox relay** delivers all entries of a receipt to their consumer at once (one `DeliveryTimeoutMs` per receipt); the
  analytics file sink flushes to disk only files holding a guaranteed record.
- **SDK (023):** `CommandResult<T>.Result` is parsed for every committed answer (`PURCHASE_PARKED`, `BATTLE_EXPIRED`, …), not
  only `OK`.
- A verified product missing from `iap.json` answers `PRODUCT_NOT_CONFIGURED` instead of `INVALID_RECEIPT` (023/BC-2).

### Removed

- The `ledger` collection, its index, the GM route `economy.ledger` and the console Ledger tab (019/BC-3).
- `GmCookieAuthenticationHandler.CookieName`, `GmCookies.CsrfCookieName` (018/BC-2); `GmSso.DefaultReturnUrl`,
  `DeniedRedirect`, `SafeReturnUrl` (018/BC-7).
- `/gm/v1/ui` outside environments with development tools (018/BC-6).
- Public `FakeStoreReceiptVerifier` constructor (023/BC-4).

### Breaking changes

63 entries, each with impact and migration in the full note: 017/BC-1…9 (GM document shape, body validation), 018/BC-1…9
(cookies, CORS, SSO), 019/BC-1…15 (tokens, receipts, envelope, store and relay API, ledger), 020/BC-1…6 (shared operation
namespace, hidden members), 021/BC-1…8 (LocalStore namespace, analyzer configs, `HostMode.CheckConfig`, Dev envelope),
022/BC-1…6 (SDK section events, login retries, pending entries), 023/BC-1…7 (parked purchases, `pa_iap`, Google key ways,
SDK result parsing), 024/BC-1…3 (`IapPurchaseHandler` constructor, `ReplaceHandler` keeps the scope, one product in one
place). The 0.7.0 note's row 016/BC-10 is corrected: a login answered `INTERNAL`, `REQUEST_TIMEOUT` or
`COMMIT_UNKNOWN_RETRY` may have committed.

### Fixed

- Couchbase integration tests left stale by 019 (JSON key order, analytics entries).
- A command answered only after `DeliveryTimeoutMs` per analytics entry when the analytics disk was slow (burst p50 962 ms on
  an HDD before the fix, 6.1 ms on SSD after it).
- The Unity SDK dropped the result of committed non-`OK` answers (parked grants and id were lost).
- Error log lines from the exception path had no correlation id.

### Not verified at this tag

G12 (container image, no Docker), G14 (real beta and warehouse), G17 (Unity Editor with the zh-pvp client), G20–G22 (real
Google / Apple purchases). All other gate rows passed on Couchbase Enterprise 7.6.13 (one node).

## [0.7.0] — 2026-11-04

Full note: [`docs/releases/v0.7.0.md`](docs/releases/v0.7.0.md). Slices 013–016 (23 FG entries of the zh-pvp friction log).

- **Consumer readiness (013).** Dev-profile endpoints and commands refused wherever development tools are off; `GameServer.TestKit`
  and `CommandContextDouble`; sealed build files; `run-local` for any host; one request event per HTTP request; version
  stamping (`GameServerVersion`, startup line, GM `ops/version`); game error band 50000–89999; consumer guide.
- **Wire contract (014).** One route catalog (declarations, startup check of every mapped endpoint); `--export-wire-contract`
  and `tools/GameServer.WireGen` for the game's Unity code; `WireConformance`; typed `AddAggregateWireMapper<TState, TWire>`.
- **Config (015).** Declared config files and catalogs checked before traffic; isolated startup checks; client config version;
  compressed `GetConfig`; persistent config cache in the SDK.
- **Login and commands (016).** `is_new_player` from the creating transaction; account initializers; degraded reads
  (`AGGREGATE_VERSION_AHEAD`, `AGGREGATE_UNREADABLE`); `COMMAND_OUTPUT_TOO_LARGE`; caller request ids and a persistent
  pending-command store in the SDK.
- Breaking changes 013–016 and the first-consumer checklist: see the full note.

## [0.6.0] — 2026-10-31

No changelog entry; see the git history up to `v0.6.0`.

[0.8.1]: https://github.com/hung-bui-121/game-server-dotnet-kestrel/compare/v0.8.0...v0.8.1
[0.8.0]: https://github.com/hung-bui-121/game-server-dotnet-kestrel/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/hung-bui-121/game-server-dotnet-kestrel/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/hung-bui-121/game-server-dotnet-kestrel/releases/tag/v0.6.0
