# Changelog

All notable changes of the framework, one section per tag. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow SemVer before 1.0 (a minor version may break, every
break is listed with its id). Each section is the short list; the release note linked under it is the full record (every
breaking change with impact and migration, configuration keys, gate results, upgrade checklist for zh-pvp).

The framework version is declared once in `Directory.Build.props` (`GameServerFrameworkVersion`); the Unity package
`com.gameserver.client` and the `gm-console` packages carry the same version, and the tag is `vX.Y.Z`.

## [Unreleased]

## [0.9.0] — 2026-12-10

Full note: [`docs/releases/v0.9.0.md`](docs/releases/v0.9.0.md). The round after `v0.8.1`: fixes from the review of `v0.8.0` and
`v0.8.1`, the environment-variable naming rule, and FG-065 and FG-068 of the zh-pvp friction log. No stored document changes
shape; one Couchbase index is replaced (see Upgrade first).

### Upgrade first (read before deploying)

- **Environment variables are renamed; nothing has to change on the day of the upgrade.** Every variable the framework reads is
  now the configuration key in upper case with `:` written as one `_` (`Couchbase:Password` → `COUCHBASE_PASSWORD`,
  `Identity:Providers:PlayGames:ClientSecret` → `IDENTITY_PROVIDERS_PLAYGAMES_CLIENTSECRET`). The old .NET names (segments joined
  by a double underscore, any letter case) keep working. At startup the host prints one warning per old variable with the name to
  use instead (names only, never values): rename them at your own pace, manifest by manifest, until the warnings are gone. When
  both names are set the new one wins, and the warning of the old one says it is ignored (and whether the two values differ).
- **Forced at bump time: a root configuration key that is read by an upper-case name with single underscores.** A host that reads
  `configuration["MY_SECRET_JSON"]` (a root key named like an environment variable) now also gets that variable as the
  hierarchical key `My:Secret:Json`, from the framework's own provider (`UppercaseEnvironmentVariablesProvider`). Where that
  hierarchical key means something else, call `gameServer.ExcludeFromEnvironmentVariableMapping("MY_SECRET_JSON")` (or
  `builder.Configuration.ExcludeFromEnvironmentVariableMapping(...)`, before or after `AddGameServer`) before anything reads or
  checks the key: the variable then means only the root key. Aliases given to
  `IapModuleOptions.GoogleServiceAccountJsonKeys(...)` are excluded by `AddModule` itself; a key the host reads on its own is not.
  **zh-pvp needs no change here** (checked on its `develop` after DG-488): its host names `IAP_GOOGLE_SERVICEACCOUNTJSONBASE64`
  through the alias API (`GoogleServiceAccountJsonKeys(...)` in `ZhPvpModules.cs`), so `AddModule` excludes it. A host that
  still has its own reader of such a root key, with a check that refuses the hierarchical key, exits 1 at startup until it calls
  the exclusion before that check.
- **An image built from the new `templates/container/host.Dockerfile` overrides the old names of two keys.** The template now
  bakes `OBSERVABILITY_LOGGING_DIRECTORY` and `GAMESERVER_ANALYTICS_DIRECTORY` (before: the old double-underscore names of
  `Observability:Logging:Directory` and `GameServer:Analytics:Directory`). A deployment manifest that still sets one of the old
  names no longer overrides the image: the new name baked in the image wins, and the host writes its logs or analytics files to
  the image's directory. The startup
  warning names it (`… is IGNORED: OBSERVABILITY_LOGGING_DIRECTORY is set too and wins, and the two variables hold different
  values`). Rename these two variables in the manifest in the same change that rebuilds the image.
- **New names bind from this version on**: an upper-case variable that already exists in your environment and spells a
  configuration key now sets it (for example `COUCHBASE_USERNAME`, `COUCHBASE_PASSWORD`). Check the pod environment once; on
  Kubernetes set `enableServiceLinks: false` (the injected `<SERVICE>_PORT` / `<SERVICE>_SERVICE_HOST` variables collide with no
  framework key, but may with a game's own options).
- A key segment that contains `_` or another non-alphanumeric character (a log category of
  `Observability:Logging:LevelOverrides` such as `GameServer.Requests`; a job name of `GameServer:Jobs:Settings` with `.` or `-`,
  so the built-in `identity.account-purge` still has none; an id of `DataProtection:PreviousMasterKeys` with such a character)
  has no new-style name: set it on the command line (`--Section:Key=value`) or in a file. Ids and job names made of letters and
  digits do have one (`DATAPROTECTION_PREVIOUSMASTERKEYS_K1`, `GAMESERVER_JOBS_SETTINGS_<JOB>_ENABLED`): both dictionaries match
  their keys ignoring case.
- **Rebuild the host image on a .NET runtime of 10.0.16 or later (CVE-2026-128145).** The package fix of this release (see
  Fixed) does not cover the runtime in the image: `templates/container/host.Dockerfile` takes `mcr.microsoft.com/dotnet/aspnet:10.0`,
  so build with `--pull` and check `dotnet --list-runtimes` in the image. This holds for any framework version.
- **Error-level alerts on request events no longer see 503 answers**: their request event is a Warning now (see Changed). Alert on
  the per-code metrics for `REQUEST_TIMEOUT`, `COMMIT_UNKNOWN_RETRY`, `STORE_UNAVAILABLE` and the other 503 codes.
- **`DataProtection:MasterKeyId` that differs from an id of `DataProtection:PreviousMasterKeys` only by case now fails the start**
  (`k1` beside a previous `K1`): ids are compared ignoring case. Give the retired key another id. Two registered jobs whose names
  differ only by case fail the start too (a valid job name is lower case, so that was refused already).
- **An invalid `GameServer:Outbox:*` value now fails the start** with one line per key
  (`[deployment] GameServer:Outbox:<Key> is <v>; allowed <min>..<max> (OPS-05).`). Ranges: `SweepIntervalSeconds` 1..3600,
  `MinAgeSeconds` 0..3600, `BatchSize` 1..1000, `SweepBudgetSeconds` 1..600, `MaxRelayAttempts` 1..100, `RetryDelaySeconds` 1..3600,
  `MaxRetryDelaySeconds` `RetryDelaySeconds`..86400, `FinishQueueCapacity` 0..65536. Every default is inside its range; run
  `--check-config` on each flavor before deploying.
- **An `AnyPlayer` query that reads more than 20 distinct other players in one request now answers `BAD_REQUEST`.** Raise the
  limit on its descriptor: `new QueryDescriptor(…, target: QueryTarget.AnyPlayer, maxOtherPlayers: 50)` (allowed 1..100; a value
  outside fails the start). The caller and malformed ids are not counted.
- **On Couchbase, a command whose receipt has no outbox entries is answered before the receipt is finished** (its expiry is set a
  moment later by a background queue of the instance). Clients see no difference. A game's own Couchbase test host that reads the
  receipt document right after the response sees it still pending (`outboxPending`, no expiry): set
  `GameServer:Outbox:FinishQueueCapacity` to `0` in that host, or wait for `ReceiptFinisher.FlushAsync`. Do not combine
  `GameServer:Outbox:SweeperEnabled=false` with a non-zero queue outside tests: a receipt the queue drops is finished by the
  sweeper only. `GameServer:Outbox:FinishQueueCapacity=0` is the rollback switch (the `v0.8.1` behaviour).
- **Couchbase: run `--provision`, check the plan, and only then drop one index by hand.** `--provision` creates
  `ix_receipts_outbox_due` (the outbox sweeper's index, now without dead-lettered receipts) and waits until it is online. It never
  drops the earlier index `ix_receipts_outbox_pending`; while that one exists the run prints
  `provision: index ix_receipts_outbox_pending on receipts unused (…): left in place`. **The new index was verified on one local
  single-node cluster only, Couchbase Server Enterprise 7.6.13 on Windows** (`CouchbaseOutboxIndexTests`: the planner picks it for the sweeper's query, also while the earlier
  index exists, and dead letters are not fetched); another server version can plan differently, and a sweeper without a
  matching index fails every sweep. So, once per environment after the provision run:
  1. Run EXPLAIN on the sweeper's statement (the exact text of `CouchbaseDocumentStore.PendingOutboxStatement`), with the query
     context `<bucket>`.`g_<gameId>` and the named parameters `$before` and `$now` (strings such as
     `"2026-12-08T00:00:00.000Z"`) and `$limit` (an integer, `100`):
     ```
     EXPLAIN SELECT META(r).id AS id, r AS doc FROM receipts AS r WHERE r.outboxPending = true AND r.committedAtUtc < $before AND IFMISSINGORNULL(r.outboxDeadLetter, false) = false AND (r.outboxNextAttemptAtUtc IS MISSING OR r.outboxNextAttemptAtUtc IS NULL OR r.outboxNextAttemptAtUtc <= $now) ORDER BY r.committedAtUtc LIMIT $limit
     ```
  2. Only if the plan's index scan names `ix_receipts_outbox_due`: run
     ``DROP INDEX `ix_receipts_outbox_pending` ON `<bucket>`.`g_<gameId>`.`receipts`;``.
  3. If it names `ix_receipts_outbox_pending` or a primary scan: **keep both indexes** and report the plan to the framework
     owner (add the plan of the same statement with `FROM receipts AS r USE INDEX (ix_receipts_outbox_due)`). The sweeper then
     works as it did before the upgrade (the query is unchanged and correct with either index), without the benefit. Where the
     earlier index does not exist (a scope first provisioned by this release), there is nothing to keep: create it by hand, as
     `v0.8.1` defined it, then run step 1 again and check that the plan names it:
     ``CREATE INDEX `ix_receipts_outbox_pending` ON `<bucket>`.`g_<gameId>`.`receipts`(committedAtUtc) WHERE outboxPending = true;``.

  A host that provisions at startup (Development) creates the new index by itself; a new scope never has the earlier one (run
  step 1 there too before relying on the sweeper: without the earlier index there is no fallback until step 3 creates it).
- **`iap.purchase` and a game's own purchase route can answer 429 `RATE_LIMITED`** where the real store verifiers serve (never
  with the fake verifiers): more than `Iap:VerifyPerPlayerPerMinute` (default 30, per instance) Google verifications of one player
  in a minute are refused before the store is called. The limit is inside `IapVerification.VerifyAsync`, so a game route that
  verifies with that helper and the module's `IStoreReceiptVerifiers` is limited too, on the same budget as `iap.purchase`, with no
  change in the game (**zh-pvp sells through the framework's `iap.purchase` since DG-488, which can now answer `RATE_LIMITED`
  with `retry_after_ms`**: nothing committed, the client resends the same request id). The limit is enforced in 30-second windows of half of it (rounded up, at least 1: 15 per 30 s by default), so
  `retry_after_ms` is at most 30 000 and the SDK waits and resends by itself (its `MaxRetryAfter` is 30 s by default). Nothing is
  committed and the SDK keeps the pending entry. Apple purchases are never refused (their verification is a local signature check,
  no store call), so an iOS restore of many purchases is not limited. A client that restores many Google purchases at once should
  send them one after another; raise the key if the game's restore needs more. A game's own test `IStoreReceiptVerifier` that
  does not override `CallsStore` has the default `true` and is rate limited: override it to `false` in test fakes, or raise
  `Iap:VerifyPerPlayerPerMinute` in the test host. **A decorator is a verifier of its own**: one that wraps another verifier (a
  counting or recording wrapper around the fake one, say) has the default `true` whatever the inner verifier says, and is rate
  limited without any sign; forward the member (`public bool CallsStore => inner.CallsStore;`).
- **Forced at bump time: a host's own `IOutboxRelay` implementation must add `TryFinishAsync(receiptKey, receiptId, committedAt,
  cancellationToken)`** (no default implementation; the build fails with CS0535 until it does). The finish queue calls it with
  these three values instead of the receipt document. A host that only uses the framework's `OutboxRelay` (zh-pvp) is not
  affected.
- **Tests that compare startup lines naming an environment variable must be updated.** Every such line now names the new form,
  for example `Iap:Google:ServiceAccountEmail is not set. Fix: set the environment variable
  IAP_GOOGLE_SERVICEACCOUNTEMAIL (IAP-01).` (before: the same key with its segments joined by a double underscore). The text around the name is unchanged (zh-pvp: two tests of the IAP-01 lines).
- **Forced at bump time: an IAP resolver that grants a `"ledger": false` resource.** A grant resolver (`UseGrantResolver`) that
  returns such a resource, or a self-granting resolver (`UseSelfGrantingResolver`) that reports one in its granted lines, now
  answers `INTERNAL` on that purchase with nothing committed (the claim stays free), as `iap.json` already refused the same grant
  at startup. Check the resolvers against `resources.json` before deploying: a paid grant keeps its ledger record.
- **`identity.link_conflict` and `identity.take_over_link` answer OK for an identity whose first login never created its
  account** (both answered `LINK_HOLDER_PURGING` before, see Fixed). A client that showed a dead end for that code now gets the
  normal confirmation flow, with the game's summary over default states. `ILinkTakeOverRule` is not called for such an identity
  (there is no holder to give it): a game rule that must refuse every take-over cannot refuse this one.
- **`Identity:LinkTakeOver:FormerHolder = Keep` no longer keeps every former holder**: one left without any identity gets the
  deletion request, and `former_holder_purge_after_utc_ms` is then not 0 (see Changed). A client that reads 0 as "the other
  account stays" under `Keep` must read the field. Deployments on the default (`RequestDeletion`) see no change.

### Added

- `EnvironmentVariableNames` (`GameServer.Platform.Config`): the naming rule in one place (`ForKey`, `TryGetKey`,
  `TryGetReplacement`); every startup message that names a variable uses it.
- `UppercaseEnvironmentVariablesSource` and `AddUppercaseEnvironmentVariables()`: the configuration source of the new names.
  `AddGameServer` inserts it directly after the .NET environment-variables source before binding anything, so the order is
  settings files < old names < new names < command line. A host that reads configuration before `AddGameServer` calls
  `builder.Configuration.AddUppercaseEnvironmentVariables()` first.
- `ExcludeFromEnvironmentVariableMapping(params string[] names)` on `GameServerBuilder` and on the configuration builder
  (`UppercaseEnvironmentVariablesSource.Exclude`, `ExcludedNames`): the named variables are not mapped to hierarchical keys and
  keep meaning only the root key of their own name. It takes effect at once, also after the configuration loaded (the provider
  reloads). `UppercaseEnvironmentVariablesProvider` is public, so a host's per-provider checks can recognise it.
  `IRootConfigurationKeysModule`: a module names the root keys it reads and `AddModule` excludes them; the IAP module does so for
  every alias of `GoogleServiceAccountJsonKeys`, so an alias named like a variable of `Iap:Google:*` (for example
  `IAP_GOOGLE_SERVICEACCOUNTJSON`) is one way of setting the service account, not two. `GameServer:SecretKeys` entries are not
  excluded automatically.
- `EnvironmentVariableNames.OldNameWarnings` overload that takes the variables with their values (compared, never printed).
- `TransactionFailedException.IsTransient`: set by the store when the transaction failed for a reason that passes on its own.
- Startup warning `[outbox] GameServer:Outbox:SweeperEnabled=false with a finish queue of <n> receipts …` (serve mode) when the
  sweeper is off and the effective `FinishQueueCapacity` is not 0.
- Startup warning `[configuration] environment variable <old> uses the old name form …` in serve mode (log category
  `GameServer.Startup`) and on stderr in `--check-config`, `--provision`, `--aggregate-census` and `--upgrade-aggregates`.
- **Outbox: finish queue.** `ReceiptFinisher` (`GameServer.Platform.Outbox`) finishes receipts without outbox entries after their
  command answered, through a bounded queue per instance. `GameServer:Outbox:FinishQueueCapacity` (unset = 2048 on Couchbase, 0 on
  the InMemory and File stores; 0 = finish before answering). A receipt that finds the queue full, or is still queued when the
  instance stops, stays pending and the sweeper finishes it. Metric `outbox_finish_queue_dropped_total{reason}` (`full`,
  `stopping`).
- **Outbox: sweep budget.** `GameServer:Outbox:SweepBudgetSeconds` (default 20, 1..600): one sweep run keeps fetching batches while
  the last one came back full and relayed at least one receipt, so a backlog no longer drains one batch per sweep interval.
- Metric `outbox_unreadable_receipts_total`: pending receipts the sweeper could not read.
- **Queries: other-player limit.** `QueryDescriptor` parameter `maxOtherPlayers` (`QueryDescriptor.DefaultMaxOtherPlayers` 20,
  `QueryDescriptor.MaxOtherPlayersLimit` 100) and startup line `[module X] query 'op' may read {n} other players per request. Fix:
  set maxOtherPlayers on the QueryDescriptor to 1..100.`
- `TransientStoreException` (`GameServer.Platform.Persistence`): a read outside a transaction the store did not answer for a
  passing reason. `StoreFaultInjector.TransientReads` makes the local store throw it in tests, from `GetAsync` and `GetManyAsync`
  only (transactions are not affected, as on Couchbase).
- `OutboundHttpTelemetry.RedactedUrl` (`GameServer.Platform.Diagnostics`): an `HttpRequestMessage` option holding the URL that
  HttpClient tracing records in place of the real one, for a request whose URL carries a secret.
- **IAP: per-player verification limit.** `Iap:VerifyPerPlayerPerMinute` (default 30, allowed 1..1000, `IAP_VERIFYPERPLAYERPERMINUTE`;
  a value outside fails the start with one line): `IapVerification.VerifyAsync` answers `RATE_LIMITED` (429, `retry_after_ms`)
  before the store is called and before any transaction, so one player cannot spend the deployment's store API quota. It is
  enforced in the helper, for the player of the current request: `POST /api/v1/iap/purchase` and every game route that calls the
  helper with the module's `IStoreReceiptVerifiers` share one budget per player (a registry the game built itself is counted on
  the framework's route only; a call outside a player's request is not counted). Counted per
  instance (budget = limit × instances), in 30-second windows of half the limit (rounded up, at least 1), so `retry_after_ms`
  never exceeds 30 000 (held to 1 000..30 000 also when the clock steps backwards). Only a store whose verification calls out is
  counted (`IStoreReceiptVerifier.CallsStore`, new, default true: Google; false for Apple's local signature check and for the fake
  verifiers), and only a request that passed the helper's checks (a `BAD_REQUEST` is not counted). A request id whose purchase
  already committed is not counted, on a game's command route too (the replay runs before `toDomainAsync`; a duplicate sent while
  the first is still in flight is counted). The IAP module registers `IHttpContextAccessor` for this. The limit is per player: it does not bound what many guest accounts
  spend together. The identity module's per-IP login limits are the only other bound, and they refuse failed logins only
  (`Identity:FailedLoginPerIpPerMinute`; login volume per IP raises a warning metric and is not blocked), so watch the store's
  quota and limit account creation at the ingress if that is a risk.
- `CouchbaseProvisioner.OutboxDueIndex` (`ix_receipts_outbox_due`): the name of the sweeper's index. `PendingOutboxIndex` keeps
  naming the earlier index, which is no longer created.

### Changed

- Startup messages, `templates/container/host.Dockerfile`, `tools/local/start-hosts.ps1`, the guides and the PCRs name variables
  in the new form. `tools/GameServer.LocalRun` (the resolver of `run-local`) reads both forms with the host's precedence.
- Rule and details: `docs/guides/environments-and-local-run.md` §2.1.
- **A transient store failure on a read answers 503 `REQUEST_TIMEOUT`** (retryable, `retry_after_ms` 1000, one Warning) instead of
  500 `INTERNAL` with an Error: a Couchbase key-value timeout, temporary failure or a request the SDK cancelled, on a query, a
  snapshot, section reads, authentication or the replay read of a command (the read of its receipt before the transaction; such a
  command is counted in `command_results_total` with code `REQUEST_TIMEOUT`). The commit path is unchanged
  (`COMMIT_UNKNOWN_RETRY`). The read-only re-read of split aggregates answers it only when its transaction ran out of time or the
  store marked the failure transient; any other failure of it (permissions, an unknown collection) stays 500 `INTERNAL` with an
  Error. The store health check names the cause (`Store unreachable (UnambiguousTimeoutException).`), not `TransientStoreException`.
- A receipt with outbox entries is still relayed before its command answers; only receipts without entries go through the finish
  queue. `IOutboxRelay` gains `TryFinishAsync(receiptKey, receiptId, committedAt, …)`: the queue keeps these three values per
  receipt, not the receipt document (a host's own `IOutboxRelay` implementation must add the method).
- `--upgrade-aggregates` paces its reads too: at most `GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond` documents
  read per second (default 1000), as the census. Before, a pass that wrote nothing (the confirming pass) read the collection as
  fast as the store answered. Writes keep `MaxDocumentsPerSecond`. No new key.
- **`Identity:LinkTakeOver:FormerHolder = Keep`: a former holder left without any identity gets the deletion request**
  (`former_holder_purge_after_utc_ms` is then set). Nobody could log in to that account again. A holder that keeps another
  identity (a guest credential) is untouched, as before; so is a holder whose profile did not list the moved identity (an
  incomplete list is no proof that it has no other identity).
- **Request events of 503 answers are Warning, not Error** (every 503 of the framework is retryable: `REQUEST_TIMEOUT`,
  `MAINTENANCE`, `COMMIT_UNKNOWN_RETRY`, `AGGREGATE_VERSION_AHEAD`, `STORE_UNAVAILABLE`, `PROVIDER_UNAVAILABLE`; during maintenance
  every request was logged at Error). Other 5xx stay Error, an aborted request stays Warning. Metrics are unchanged.
- A replaced or ended session token is answered from memory for `Identity:CacheSeconds` after its first store read (only a token
  this deployment issued: its MAC verifies; such a token can never become valid again). A client that keeps sending an old token
  costs one store read per cache window instead of one per request. A forged token still costs one read per request and is never
  remembered; `Identity:CacheSeconds = 0` turns it off. Nothing changes on the wire.
- **An IAP resolver that grants a `"ledger": false` resource answers `INTERNAL`**, as `iap.json` already refused it at startup:
  `IAP grant resolver <type> returned the unledgered resource '<id>' …`, or `IAP self-granting resolver <type> returned the
  unledgered resource '<id>' …` for a reported granted line that names such a catalog resource. Nothing commits and the claim
  stays free. A reported line that names no catalog resource (a label of the game) is still allowed, and a `"ledger": false`
  counter a self-granting resolver adds to without reporting it is not checked.
- **Couchbase: the outbox sweeper's index is `ix_receipts_outbox_due`** on `receipts(committedAtUtc) WHERE outboxPending = true AND
  IFMISSINGORNULL(outboxDeadLetter, false) = false`, in place of `ix_receipts_outbox_pending` (`WHERE outboxPending = true`). The
  sweeper's query, the local stores and the re-drive statement are unchanged; a re-driven receipt re-enters the new index. The
  provisioner creates the new index, leaves the earlier one in place and reports it as `unused` while it exists (see Upgrade
  first: the earlier index is dropped only after EXPLAIN names the new one; verified on one local single-node cluster).
- `identity.proto`: the comment of `TakeOverLinkResult.former_holder_purge_after_utc_ms` says when it is 0 (nothing moved, an
  identity without an account, or a kept holder that still has another identity); the SDK's generated `Identity.cs` carries the
  same comment. No wire change.

### Fixed

- `DATAPROTECTION_PREVIOUSMASTERKEYS_<ID>` and `GAMESERVER_JOBS_SETTINGS_<JOB>_*` bind: ids of `DataProtection:PreviousMasterKeys`
  and job names of `GameServer:Jobs:Settings` are matched ignoring case (the upper-case variable used to add a key `K1` that no
  key ring written under `k1` found, and an override that named no registered job).
- Rate counters and caches no longer scan every entry on each call above 100 000 live keys (`FixedWindowCounter`: login, link and
  other per-key limits; `ExpiringCache`: session, profile and permission caches). The sweep of ended entries runs at most once per
  sweep interval (a quarter of the window or TTL, 1..15 s), one caller at a time. Limits and TTLs are unchanged.
- A session token whose secret part is 43 base64url characters that decode to no 32-byte value answers 401 `UNAUTHENTICATED`
  (was 500 `INTERNAL` when the player had a session).
- `identity.link_conflict` answers `self` / `unlinked` before `expired`, as `identity.take_over_link` does: a summary read after
  the caller's own take-over, or of an identity nobody holds any more, no longer answers `expired` once the ticket is old.
- **An identity whose first login never created its account can be taken over** (was `LINK_HOLDER_PURGING` forever). A provider
  login that reserved the identity and then failed to create the account left a mapping without a profile. `identity.link_conflict`
  now answers OK for it (the game's summary over default states, no pending date) and `identity.take_over_link` moves it: no former
  holder is written, `former_holder_purge_after_utc_ms` is 0, one `identity_link` record (`receiver`), no `ILinkTakeOverRule` call.
  A first login with that identity that races the take-over ends on one holder either way: when the take-over commits first, that
  login answers `ACCOUNT_DELETED` once and the next login enters the new holder; when the login commits first, the account exists
  and the take-over answers `LINK_NOT_CONFLICTED` (`changed`). The mapping document alone orders the two only from the take-over's
  claim read on, so a command that moves a claim now re-reads, after it staged the move, the counterparty documents its first read
  found missing and re-runs when one exists (one more read, only for a counterparty with a missing document; a normal take-over
  reads what it read before). A holder whose profile is gone although the ticket was sealed on one, and a holder whose purge
  started, still answer `LINK_HOLDER_PURGING`.
- The outbox sweeper no longer stops at a pending receipt it cannot read: the receipt is recorded as a failed attempt (backoff,
  dead letter at `MaxRelayAttempts`, one Error line with the key and the exception type) and the receipts behind it are relayed.
- A relay cancelled by shutdown is no longer counted as a relay failure (no `outbox_relay_inline_failures_total`, no attempt, no
  log line).
- **Couchbase: dead-lettered receipts no longer cost every outbox sweep a document fetch each.** A dead letter keeps
  `outboxPending` and has no expiry, and dead letters are the oldest rows of the sweeper's scan, so with the earlier index every
  sweep of every instance fetched each of them before it reached a live receipt (after a long consumer outage: many). The new
  index does not hold them. Takes effect after `--provision` once the plan of the sweeper's query names the new index (the check
  of Upgrade first); measured on one local single-node cluster: the query fetched 1 document with 3 and with 23 dead letters.
- `docs/html/03-deploy.html`: the bootstrap-manager variables are `GM_OIDC_BOOTSTRAPMANAGERS_0_<PROPERTY>` (`STAFFID`, `EMAIL`,
  `ISSUER`, `SUBJECT`); the page showed a name with a double underscore that neither name form binds. The page now also has
  `ExcludeFromEnvironmentVariableMapping` (§3.2) and the image note for the two directory variables (§2.3).
- **The Google purchase token no longer appears in logs or traces.** It is a path segment of the `purchases.products.get` URL:
  the `iap-google` HttpClient is registered without HttpClient logging (its handlers logged the request URL at Information), and
  the HttpClient span of `AddObservability` records the URL with the token replaced (`…/tokens/REDACTED`).
- **A config error no longer gets a second startup line from the IAP per-product check (FG-065).** With
  `UseSelfGrantingResolver`, a game config that loaded with errors (a rule, required-file or catalog line) made the check create
  the resolver anyway; a resolver that takes a declared catalog which was not built then added `[module iap] self-granting
  resolver …: the products could not be checked: GameServerStartupException: … [catalog X] was not built …`, pointing at the
  resolver. The check now skips when `GameConfigStatus.DeclarationsPassed` is false: the report has the config lines only, and one
  warning says `the per-product startup check did not run: the game config has errors (reported above) … (FG-065)`. The product
  lines (and the line of a resolver whose constructor throws for its own reasons) come on the start after the config is corrected;
  the host stops in both cases. A test that pins the second line must drop it.
- **Couchbase: provisioning no longer fails when the index catalog answers late.** With the query or index service busy (seen
  with many scopes provisioned at once on a one-node cluster), the read of `system:indexes` ran into the 20 s query timeout and
  the run stopped with `provision: FAILED index catalog of g_<id>: UnambiguousTimeoutException: The request has timed out.`
  (startup provisioning: the host did not start), although `CREATE INDEX` in the same run waits up to
  `Couchbase:ProvisioningTimeoutSeconds`. The read now has 60 s per attempt and is read again after a timeout or another passing
  failure (up to 8 attempts, backoff 0.5 s doubling to 5 s, one Warning each), in the first catalog read and in the wait for an
  index to be `online`; in total within `Couchbase:ProvisioningTimeoutSeconds` (plus at most one attempt of 1 s). Wrong
  credentials, a statement error and Ctrl+C still stop at once. A query service that accepts the request and never answers now
  fails the run after about 8 minutes instead of 20 s.
- **A config error no longer gets a second startup line from the identity module's link conflict summary check** (same defect
  class as FG-065). The check of `ILinkConflictSummaryProvider.Reads` took the providers in its constructor, so a provider that
  takes a declared catalog which was not built added `[LinkConflictSummaryReadsCheck] the startup check did not run: catalog X was
  not built … Fix: take GameConfigStatus …`, a fix the game cannot apply. The check now creates the providers itself and does not
  create them when the game config did not load or has errors: the report has the config lines only, and one warning says
  `[module identity] link conflict summary provider: the Reads startup check did not run: … (FG-065)` (no warning without a
  registered provider). The `reads unknown aggregate` lines come on the start after the config is corrected. In provision mode
  the providers are checked only when all of them can be created without the config; when one needs a catalog, one warning with
  `Fix: none in provision mode` and none is checked until the host starts. A provider whose
  constructor throws for its own reasons is now `[LinkConflictSummaryReadsCheck] the startup check failed: …` (was `could not be
  created`).
- **Security: `Microsoft.Bcl.Cryptography` 10.0.2 → 10.0.16 (CVE-2026-128145, GHSA-jhxf-6qff-p2jg, high: crafted JSON or CBOR
  input can use excessive CPU).** The package came in through `Microsoft.AspNetCore.Authentication.OpenIdConnect` (the GM module's
  OIDC sign-in); the GM adapters project now references the fixed version directly. Since the advisory was published
  (2026-12-10) a build that restores with NuGet audit and warnings as errors fails with NU1903 on every project that
  references the GM module, `v0.8.1` included. The same advisory covers the .NET runtime itself (`System.Text.Json` of the shared
  framework, 10.0.0 to 10.0.15, fixed in 10.0.16): see Upgrade first.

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
