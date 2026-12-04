# Release notes draft — slice 019 storage-footprint

Framework `0.7.0` + `main` (017 + 018, untagged) + branch `019-storage-footprint` (unreleased). First slice of the "Đợt tối ưu
DB" round (019 storage-footprint → 020 query-route → 021 ops-devtools → 022 sdk-testkit → 023 iap); one tag at the end of the
round, so this draft is an input of that round note. Written in T042 (2026-12-03, framework `679f593`), after the measurement
T040 and the docs T041; updated after the round-1 tech-lead review (M1..M7, m1..m6, section "Review r1") and the round-2
review (M1, m1..m5, section "Review r2"). Source of the
friction entries: zh-pvp-server's `docs/framework-feedback/FRICTION_LOG.md`.

**Fixed:** FG-051 (receipts hold only what replay needs and expire), FG-052 (the money ledger is an analytics stream, not a
growing collection), FG-050 (aggregate documents carry no envelope field nobody reads; an aggregate can opt in to a compact
state format), FG-053 (one session document per player), FG-040 (the receipt size rule holds at run time). **Guidance only:**
FG-017 audit part (game audit trails move from projections to analytics events; the framework documents the path, the game
moves). **Breaking:** BC-1 to BC-15 (table below); every player logs in once more after the upgrade.

**Measured (research R7 results, in-memory and File):** one sample account (guest login, 8 SampleGame commands, 5 logins)
goes from 30 documents / 17 988 B on `v0.7.0` to 17 / 6 276 B right after the commands and 8 / 1 182 B once its receipts
expired (−93.4 %). SC-001 to SC-004 are met; SC-005 (full suite on Couchbase) is open: no Couchbase on the implementing
machines (section "Couchbase verification pending").

**Unchanged:** no proto change, no route added, no new error code (`SESSION_REPLACED` = 18 is reused for a replaced token);
non-compact aggregates keep their `v0.7.0` state bytes (golden test); readers accept every `v0.7.0` document shape (receipt,
aggregate envelope, session lookup aside, claim marker, identity mapping); the Unity SDK has no code change.

## FG-051 / FG-040 — replay-only receipts that expire

- **Every receipt is committed pending** (`outboxPending = true`, also with no outbox entry). The relay (inline after the
  commit, or the sweeper) delivers the entries and then, in one CAS sub-document mutation of the committed receipt, removes
  `outbox`, `outboxPending`, `outboxAttempts`, `outboxNextAttemptAtUtc`, `outboxDeadLetter` and sets the document expiry to
  `committedAt + ReceiptRetentionHours`. A receipt finished after its retention (sweeper after an outage) gets a 1 s expiry,
  never "no expiry". Couchbase transactions cannot set an expiry, so the expiry is set outside the transaction (research R1).
- **Every relay mark is guarded** (review r1 M1, m2): the store reads the committed receipt and applies a mark with the CAS of
  that read only when the receipt is still the one the relay worked on (same `committedAtUtc`). A failure mark applies only
  while `outboxPending` is true, so a late failure after the finish (or after a superseding commit) changes nothing; a finish
  skips a receipt committed again since. The store answers `ReceiptMarkOutcome` (`Applied`, `Missing`, `Skipped`, `Conflict`
  after five CAS losses in a row); the relay logs and counts each.
- **"No expiry" is explicit** (review r1 M2): the failure mark and the dead-letter mark write the document with no expiry
  (Couchbase: expiry 0 and `PreserveTtl(false)` on the `MutateIn`); a receipt committed over a finished one under the same key
  (a resend after the replay window) may keep the old document's expiry through the transactional replace, so the runner clears
  it right after the commit (`IOutboxRelay.KeepPendingAsync`, CAS on the new receipt) and before the inline relay. A crash
  between the commit and that clear leaves the window open: the receipt can expire before its relay (logged as Error when the
  clear fails; the outbox entries are then lost). Without a crash the same race shows as a receipt already gone at the clear:
  logged at Warning (`Receipt {ReceiptId} was gone when the expiry it may have kept … was cleared; it most likely expired before
  its relay, and its outbox entries were not delivered.`, review r2 m3). Accepted: it needs a resend after the window, a crash in a few milliseconds,
  and an old receipt whose expiry had not passed.
- **Durability** (review r1 M5): finishing a pending receipt uses `DurabilityLevel.None`: a lost write leaves it pending, the
  sweeper relays it again and consumers dedupe, and the expiry travels in the same mutation, so nothing is lost but a retry.
  Re-finishing a finished receipt (purge) and the failure and clear marks keep `Majority`: nothing would repeat them.
- **Dead letters keep their outbox and never expire** until an operator re-drives them (`docs/guides/environments-and-local-run.md`
  §7.3, which also matches `v0.7.0` dead letters holding only `ledger` entries); a re-driven receipt is then finished like any
  other.
- **New setting `GameServer:Commands:ReceiptRetentionHours`** (default `ReplayWindowHours + 1` = 25, allowed
  `ReplayWindowHours + 1`..8760). Outside that range startup stops: `[deployment] GameServer:Commands:ReceiptRetentionHours is
  {n}; allowed {w+1}..8760: a receipt must outlive the replay window by a margin for clock skew between instances, and it is no
  history (FR-001). Fix: set it in that range or leave it unset (ReplayWindowHours + 1).`
- **Stored shape (relayed):** `requestId`, `bodyHash`, `operation`, `actorId`, `actorType`, `playerId`, `resultCode`,
  `resultCompact`, `configVersion`, `schemaVersions`, `aggregates`, `claimKeys`, `committedAtUtc`, and `correlationId` only
  when it differs from `requestId`; no `gameId`, `environmentId`, `receiptId` (= the key) and no null members. Readers accept
  both shapes (`ReceiptDocument.FromJson(DocumentKey, JsonObject)`).
- **Result encoding (FG-040):** `resultCompact` is unpadded base64url, which JSON never escapes, so its stored length is exactly
  `⌈4R/3⌉`. Before, a standard-base64 result could hold `+` written as the six-byte `\u002B` and overflow `ReceiptMaxBytes`
  at run time although the startup rule passed. The cross rule is now `⌈4·ResultCompactMaxBytes/3⌉ + 1024 ≤ ReceiptMaxBytes`;
  the smallest accepted `ReceiptMaxBytes` is 1110 (was 1112). Old receipts (standard base64) still replay. The startup line
  says `(base64url + 1024)`.
- **Replay:** inside the retention a resend replays byte-identical (after the strip too); after the expiry it runs as a new
  command (the replay window, 24 h, never promised more).
- **GM:** `gm.player_receipts` and `gm.receipt` cover the last `ReceiptRetentionHours` only (route descriptions and GM OpenAPI
  say so); `gm.receipt` returns the stored JSON, so a slim receipt shows no outbox.
- **Purge:** a purge rewrite of a finished receipt (anonymization) replaces the document, which drops its expiry; the purge
  re-finishes it through the new `IOutboxRelay.TryRefinishAsync`, so a rewritten receipt still expires. The re-finish rewrites
  `committedAtUtc` with its own value in a CAS mutation (no CAS-less touch that could give the expiry to a receipt committed
  over it since, review r1 m3); a receipt removed or superseded in between is fine, a CAS conflict is logged as Error.
- **Measured:** the 9 receipts of the sample account are 5 094 B before expiry against 10 514 B on `v0.7.0` (−51.5 %, SC-002)
  and 0 after it.

## FG-052 — the ledger is an analytics stream

- **Event `ledger`**, schema version 1, time field `changeTime` (`EconomyAnalytics.Ledger`), written by
  `EconomyOperations.Apply` through `ctx.AddAnalyticsEvent` in the command's transaction and delivered at least once by the
  outbox. Fields: `sourceType`, `resource`, `delta`, `balanceAfter`, `externalReference?`, `orderId?`, and `actorId` only when
  the actor is not the player. Downstream dedupes by `eventId` (stable across retries).
- **IAP:** `externalReference` is the payment record's transaction id (`IapAnalytics.TransactionId`), never the store purchase
  token (analytics carries no token, LOG-05); `orderId` is left out when the store gave none. The claim marker keeps the store
  reference.
- **Removed:** outbox kind `ledger` (new writes), the economy `OutboxProjection`, collection `ledger`, index `ix_ledger_player`,
  the GM route `economy.ledger` (`GET /gm/v1/players/{playerId}/ledger`) and the GM console's Ledger tab.
- **The purge still anonymizes the `v0.7.0` `ledger` collection** (review r1 M4): a database provisioned by `v0.7.0` keeps
  ledger documents with the player id until the operator drops the collection, so the purge keeps a retired deletion entry
  `(ledger, Anonymize)` with its verify step (`RetiredCollections.All`, `ModuleRegistry.RetiredDeletionPlan()`). It is not a
  required collection: provisioning creates neither the collection nor an index for it (and still reports an existing one
  unused). On a database without it (new, or dropped), the reference query fails with the new
  `CollectionNotProvisionedException` (Couchbase N1QL 12003) and the purge skips the step. The in-memory and File stores know
  the retired collections (`ModuleRegistry.KnownCollections()`, review r2 m5): a File store folder written by `v0.7.0` has its
  `ledger` files loaded and anonymized by the purge (before, the loader ignored the undeclared folder and the step was skipped);
  without such files the step finds nothing.
- **Compatibility consumer:** `LegacyLedgerOutboxConsumer` delivers `ledger` outbox entries of `v0.7.0` receipts still pending
  across the upgrade as the `ledger` event (same entry id, so the same event id on retry); a `v0.7.0` external reference
  becomes its digest `h:{first 32 hex of SHA-256}`. Remove it once no such receipt can be pending.
- **Startup fault (FR-012):** a host with the economy module whose analytics is not active outside Development/Test stops with
  `[economy] the ledger is written to analytics, which is not active in '{deployment}' (deployment {environmentId}): every
  resource change would commit without a ledger record. Fix: call AddAnalyticsFiles() on the game server builder (or register
  an IAnalyticsSink) and keep GameServer:Analytics:Enabled=true.` It is an options validator next to the analytics one, so it
  joins the serve startup report; provision mode does not validate analytics and is not affected.
- **Provisioning (FR-014):** no `ledger` collection or index is created; an existing `ledger` collection is reported, never
  dropped: `collection {scope}.ledger unused (since slice 019 the economy ledger is the analytics event 'ledger'): left in
  place, drop it once its data is no longer needed`, and the summary line counts it (`…, 1 unused`). New enum value
  `ProvisioningOutcome.Unused` and optional `ProvisioningItem.Note`.
- **Account deletion:** analytics files are outside the purge (FR-015). `docs/guides/analytics.md` §8 says how operators
  handle a deletion request for them (short local retention after the shipper pushed, deletion in the data warehouse).
- **GM audit (FR-013):** `economy.adjust` audits `before` and `after` as `{resource, balance}` (`ResourceBalance`), so the entry
  stands alone now that receipts expire and the ledger left the database. `gm_audit` stays in the database (owner decision).

## FG-050 — slim aggregate envelope and opt-in compact state

- **Envelope** `{schemaVersion, rev, updatedAtUtc, state}`: `gameId`, `environmentId`, `playerId`, `aggregateId` and
  `createdAtUtc` are no longer written (the key and the scope already say them; research R3 found no reader besides the GM
  display-name search, changed below). `Load` ignores unknown envelope fields: `v0.7.0` documents load unchanged and lose the
  fields at their next write. Saving: 146 B per document with game `test`, environment `dev` (`AggregateEnvelopeTests`).
- **GM display-name search** ordered by the envelope `playerId`; it now orders by `state.displayName`, then the key, on the
  new index `ix_profile_display_name_key` (`--provision` creates it). The `v0.7.0` index `ix_profile_display_name` is no
  longer used and is left in place (operator step below).
- **Compact state (opt-in):** `PlayerAggregateDescriptor.StateFormat = StateFormat.Compact` stores the state with
  `WhenWritingDefault` and `DateTimeOffset` as Unix milliseconds (`GameServerJson.CompactStorage`). The reader accepts numbers
  and ISO strings, so switching an aggregate needs no schema bump and no upgrader. Test kit:
  `StorageConformance.Check<TState>()` returns a `StorageConformanceReport` (`Passed`, `Findings`, `ThrowIfFailed()`) listing
  every member that reads back different after a compact round-trip (initializer or constructor default) and every `required`
  member. Run it before opting in.
- **Startup runs the same round trip** for every compact aggregate (review r1 M6; the check moved from the kit to
  `GameServer.Platform`, the kit delegates; results are cached per state type). Each problem is one line of the startup report,
  with its fix: `[module {m}] aggregate '{id}' is stored compact but {Type} has required member(s) {list}: …`,
  `… but {Type}.{Member} does not survive it: set to its default ({json}), the member is left out of the compact document and
  reads back as {json}. Fix: remove the member initializer or constructor default (the type's default must be the member's
  default), or keep StateFormat.Standard (FR-032).`, and for a state type the check cannot build a sample of (a value-type
  member without a sample value, e.g. `Half`): `… but the startup check cannot build a sample of {Type} ({reason}), so its
  compact round trip is unverified. Fix: set CompactSample on the descriptor (a state with every member set), keep
  StateFormat.Standard, or use member types StorageConformance.Check<TState>() can fill (FR-032).` It never throws: an
  unverifiable type is a line, not a crash. **Way out** (review r2 m2): `PlayerAggregateDescriptor.CompactSample`
  (`Func<object>?`, init-only) gives the state with every member set; startup runs the round trip from it (initializer
  defaults are still caught). A factory that throws or returns another type is a line of its own. Built-in sample values now
  also cover `DateOnly`, `TimeOnly`, `char`, `Int128`, `UInt128` and `Uri`.
- **Due queries on compact state** (review r1 M7): `DueTimeFormat.UnixMilliseconds` compares the numbers a compact aggregate
  writes, then the ISO strings documents written before the switch still hold (numbers first, each oldest first; Couchbase runs
  separate range scans). The strings get `DueQuery.LegacyStringShare` = `max(1, Limit / 10)` rows **before** the numbers, the
  numbers the rest, and strings fill any room the numbers leave (review r2 m4): a backlog of due numbers at or above the limit no
  longer starves the legacy strings, which are finite (compact writes only numbers) and drain at least one per batch. At startup the maintenance store learns the state type and format of every `pa_*` collection
  (`IStateFormatAwareStore.UseAggregateStates`, `AggregateStateStorage`) and refuses a due field that names a
  `DateTimeOffset`/`DateTimeOffset?` member of the state (JSON names) queried in another format (`DueQuery.StateTimeFormat(format)`
  gives the right one); a `string` member, a time the module formats itself, takes any format (review r2 m1): `Due query on '{collection}'.{field} uses DueTimeFormat.{f}, but the aggregate's state is stored {s} and
  writes its times as {expected}: the compare would never match. Fix: …` (`ArgumentException` on the job's first run; jobs build
  their queries at run time, so nothing declares them earlier). Before, such a query silently never found a document (the
  type test excludes the other JSON type).
- **GM player view** (review r1 m4) shows every aggregate's state in the standard format (all members, ISO times), also for a
  compact one.
- **Framework aggregates:** `wallet` and `inventory` are compact. `profile` passes the check but stays standard (its purge due
  query uses `DueTimeFormat.Json`; switching it would need `DueQuery.StateTimeFormat`). The SampleGame aggregates stay
  standard.
- **Measured:** every aggregate document of the sample account is 146–151 B smaller than on `v0.7.0` (SC-003).

## FG-053 — one session document per player

- **Key = player id**, document `{playerId, tokenHash, epoch, createdAtUtc, lastTouchAtUtc}`, expiry
  `min(lastTouch + 30 d, created + 90 d)`. `playerId` stays: the purge finds sessions by it (also the old documents keyed by
  token hash).
- **Token** `{playerId}.{secret}`: the 28-character player id, a `.`, 43 base64url characters (32 bytes) = 72 characters;
  the server stores only its SHA-256. The 32 bytes are 16 random bytes (nonce) and the first 16 bytes of
  `HMAC-SHA256(key, playerId + "." + base64url(nonce))` (review r2 M1): a token proves this deployment issued it for that
  player. The key is derived (HKDF-SHA256, info `GameServer.Identity.SessionToken.v1`) from `DataProtection:MasterKey`, no new
  secret: signed with the current master key, verified against it and every `DataProtection:PreviousMasterKeys` entry; in
  Development/Test without a master key it comes from fixed development material (local flavors and the TestKit need no
  setting). **Operators:** when rotating the master key, keep the old one in `PreviousMasterKeys` for at least
  `Identity:SessionAbsoluteDays` (90 days); a replaced token signed with a dropped key answers `UNAUTHENTICATED`.
  Rotate in **two steps** on a rolling deploy: (1) deploy the new key in `PreviousMasterKeys` only, everywhere; (2) make it
  `MasterKey` and move the old one to `PreviousMasterKeys` (one step lets not-yet-updated instances answer `UNAUTHENTICATED`
  for replaced tokens signed with the new key, review r3 m2).
- **Login** reads the player's session and writes it with Insert or CAS Replace, keeping a session with a higher epoch (two
  racing logins never let the older one win). **Check order:** malformed token, no session or expired → `UNAUTHENTICATED`;
  a token the session does not hold whose MAC verifies (any older login, however many logins ago, or one whose login lost a
  race) → `SESSION_REPLACED` (401) + `session_replaced_total`, as on `v0.7.0`, **before** the ban and deletion checks (the
  holder of an old token learns nothing about a ban); a MAC that does not verify → `UNAUTHENTICATED`, so a forged
  `{playerId}.{random}` cannot tell whether the player has a session (review r1 M3, r2 M1; constant-time compares); then the
  profile checks as before (deleted, suspended, epoch). The touch is a CAS; logout removes the document with a CAS remove
  (`IKeyValueStore.RemoveAsync(StoredDocument)`) only while it still holds the token sent.
- **Old tokens** (no `.`) answer `UNAUTHENTICATED`. The SDK has no code change: it keeps the token in memory
  (`InMemorySessionStore`) and hands `UNAUTHENTICATED` to the game like an expired session; the game logs in again with its
  stored credential (a game that logs in at every start, like KestrelDemo, never sends an old token). Old `sessions/{hash}`
  documents expire on their own TTL (no cleanup job); the purge still removes them by `playerId`.
- **Measured:** 5 logins leave 1 session document (218 B) against 5 (890 B) on `v0.7.0` (SC-004).

## FR-023 — claim markers and identity mappings

- **Claim marker** (`ctx.Claim`, e.g. `extref_claims`): `{receiptId, playerId}` (a provider link adds `attributes` when the
  adapter gives some). `playerId`: the purge finds and anonymizes markers by it (reference index); `receiptId`: links the
  marker to the command's analytics records and GM audit. Key, game, environment and time are no longer stored. 220 → 90 B for
  the sample IAP claim.
- **Identity mapping** (`identities/{mappingKey}`): guest `{playerId, linkedAtUtc, providerAttributes{secretHash}}`, provider
  `{playerId, linkedAtUtc, attributes}`. `linkedAtUtc` stays: no framework code reads it, but it is the only stored record of
  when a credential was linked outside a command (support questions). `mappingKey`, `gameId` and `environmentId` are gone.
  268 → 187 B for the sample guest.
- `v0.7.0` markers and mappings read the same (a `v0.7.0` marker still blocks a second grant; a `v0.7.0` mapping still logs in:
  `ClaimDocumentShapeTests`, `ExternalClaimKeyTests`).
- **Not changed:** the projection wrapper of `gm_audit` (`ProjectionOutboxConsumer`) still writes `gameId`/`environmentId`
  (the GM audit view returns the whole document), GM sessions keep theirs (`GmSessionService` checks them), and the job lease
  and staff audit documents are unchanged (follow-up below).

## FG-017 (audit part) — game audit trails as analytics events (guidance)

A game that keeps an audit trail as an outbox projection (zh-pvp: `zhpvp_audit` through `GameAudit.Record`) grows a
collection without retention, as the ledger did. Move it to `ctx.AddAnalyticsEvent(new AnalyticsEventType(name, version,
timeField), fields)` and drop its `CollectionSpec` / projection; the collection then shows as unused only if a framework
version provisioned it (game collections are the game's to drop). Staff actions stay in `gm_audit` (`ctx.AddAudit`).
`docs/guides/module-authoring.md` (projection vs analytics) and `docs/guides/analytics.md` §5 describe the path.

## Samples, tools and docs (US6)

- **Measurement (T040):** `tests/Shared/StorageFootprint.cs` + `StorageFootprintMeasurement` in `tests/SampleGame.Tests`
  (default test store, fake clock) and in `tests/GameServer.Platform.Couchbase.IntegrationTests` (skipped without a cluster);
  results in `research.md` "R7 results".
- **SampleGame:** reads no ledger; its aggregates stay standard. `samples/SampleHost` writes the `ledger` event to its
  analytics files.
- **Load test** (`tools/GameServer.LoadTest`): the post-run verify compares the receipt revisions of `wallet`/`inventory` with
  the stored `rev` (1..rev, one receipt per write) instead of the ledger; run it right after the load (receipts expire after
  25 h). The contention scenario accepts a starting gold below twice the price (topped up to the price when below it) and
  expects `start − price` at the end; a start of twice the price or more stops at setup.
- **Docs (T041):** PCR platform §3, §7, §16, §19, §22, new §25 (receipt, envelope, compact state, store API, FR-023,
  measurement, breaking table); PCR identity (session section), economy (ledger as analytics), gm (routes, display-name index,
  storage table), iap, sample-game; README; guides analytics (§5 `ledger` v1, §8 deletion), consumer guide (13.1 tokens, 13.2,
  13.4 limits and the FG-040 fix, bump checklist), module authoring, environments and local run (§7), gm-console,
  local-real-env-testing; HTML pages 01, 02, 03.

## Review r1 (tech-lead, 2026-12-03)

Every finding was fixed; commits on the branch after `bd49458`. Two findings were corrected while checking them against the
code (the fix stands):

- **M7** said a number field compared with an ISO string makes "everything due" (numbers sort before strings). The Couchbase
  statement has `IS_STRING(due)` and the in-memory store reads strings only, so the effect was the opposite and as silent: such
  a query **never** finds a document.
- **m3** asked `TouchAsync` to catch not-found. The CAS-less touch is gone (it could give the expiry to a receipt committed over
  the one it re-finished); the re-finish is a CAS `MutateIn` that answers `Missing` when the receipt is gone.

| Finding | Fix |
| --- | --- |
| M1 | failure mark only while `outboxPending` (both stores); `ReceiptMarkOutcome` |
| M2 | explicit no-expiry on the failure/pending paths; `KeepPendingAsync` after a commit over a finished receipt; Couchbase expiry tests assert |
| M3 | `previousTokenHash`; `SESSION_REPLACED` only for that token, anything else `UNAUTHENTICATED` |
| M4 | retired `(ledger, Anonymize)` entry and verify step in the purge, never provisioned; missing collection handled |
| M5 | `DurabilityLevel.None` for the finish of a pending receipt (reasoning checked for the expiry and `TryRefinishAsync`, which keeps `Majority`); Couchbase p99 measurement before the tag |
| M6 | compact round trip at startup for every compact aggregate, one line per member |
| M7 | `DueTimeFormat.UnixMilliseconds`; the store refuses a state field in the wrong format |
| m1 | retention > `ReplayWindowHours`, ≤ 8760 |
| m2 | a finish skips a receipt with another `committedAtUtc` |
| m3 | see above; `TryRefinishAsync` logs each outcome accurately |
| m4 | GM view in the standard format |
| m5 | this note and the guide (§7.3 re-drive, batched statement, summary item removed) |
| m6 | `InMemoryDocumentStore` removes expired entries (at most once a minute of store time, on a write; File persists the removal) |

## Review r2 (tech-lead, 2026-12-03)

Every finding was checked against the code first (each claim held) and fixed; commits on the branch after `cdecf03`.

| Finding | Fix |
| --- | --- |
| M1 | Self-authenticating session tokens: secret = 16 random bytes + first 16 bytes of `HMAC-SHA256(key, playerId + "." + base64url(nonce))`; a token the session does not hold answers `SESSION_REPLACED` when its MAC verifies (any older login, the loser of concurrent logins), `UNAUTHENTICATED` otherwise. Key derived from `DataProtection:MasterKey` (HKDF, purpose `GameServer.Identity.SessionToken.v1`; verified against `PreviousMasterKeys` too; development material in Development/Test). `previousTokenHash` gone (ignored when read). r1 tokens never shipped |
| m1 | The due-query format rule applies only when the path names a `DateTimeOffset`/`DateTimeOffset?` member of the state type (`IStateFormatAwareStore.UseAggregateStates`, `AggregateStateStorage`) |
| m2 | `PlayerAggregateDescriptor.CompactSample` for the startup round trip, named in the fault's Fix; built-in samples for `DateOnly`, `TimeOnly`, `char`, `Int128`, `UInt128`, `Uri` |
| m3 | `KeepPendingAsync` logs `Missing` at Warning |
| m4 | Unix-ms due queries give the legacy strings `max(1, Limit / 10)` rows before the numbers (both stores); bound in PCR platform §25 |
| m5 | `ModuleRegistry.KnownCollections()` (required + retired) for the in-memory and File stores: `v0.7.0` `ledger` files are loaded and anonymized by the purge |

Found while fixing m4: the Couchbase test fixture had no index on `msDueAt`, so the r1 Unix-ms conformance test could not have run
on a cluster (N1QL needs an index; the fixture provisions no primary index). The fixture now declares `ix_conf_docs_ms_due` and
`ix_conf_docs_share_due`.

## Review r3 (tech-lead, 2026-12-03)

Verdict CONDITIONAL (Couchbase gate only), 0 blocker, 0 major, 2 minor:

| # | Fix |
| --- | --- |
| m1 | Due query string pass gets a literal lower bound `>= ""` so its index span skips the numeric entries (LIMIT pushed down); EXPLAIN of the string branch joins the Couchbase gate |
| m2 | Two-step master-key rotation documented (PCR identity, operator section above) |

## Breaking changes

"How it surfaces" quotes the real lines and codes. None of these was run against zh-pvp-server in this slice (no temp-clone
check like 016 T078); the first-consumer checklist below is written from the spec and the code.

| Id | Change | Who is affected | How it surfaces | Fix |
| --- | --- | --- | --- | --- |
| BC-1 | Session token `{playerId}.{secret}` and one session document per player (FG-053) | Every player once; code or tests that store, parse or pin tokens; code reading `sessions` by token hash | A `v0.7.0` token answers 401 `UNAUTHENTICATED`; the token the player's last login replaced 401 `SESSION_REPLACED` (now before ban/deletion checks), any older one 401 `UNAUTHENTICATED`; tokens are 72 characters with a `.` | Log in again (the SDK hands `UNAUTHENTICATED` to the game); treat the token as opaque; keep only the last one |
| BC-2 | The economy module needs active analytics outside Development/Test (FR-012) | Hosts with economy and `GameServer:Analytics:Enabled=false` or no sink in beta/uat/live | Startup exit 1: `[economy] the ledger is written to analytics, which is not active in '{deployment}' …` | `AddAnalyticsFiles()` (or an `IAnalyticsSink`) and `GameServer:Analytics:Enabled=true` |
| BC-3 | No `ledger` collection: the ledger is the analytics event `ledger` v1 (FG-052); GM route `economy.ledger` and the console Ledger tab removed; `EconomyOperations.LedgerKind`/`LedgerCollection`, `EconomyRoutes.Ledger`/`LedgerTemplate` and `EconomyModule.LedgerRoute` removed | Readers of the `ledger` collection or the GM ledger route; code using the constants; route lists pinned in tests | `GET /gm/v1/players/{playerId}/ledger` 404; `CS0117` on the constants; no `economy.ledger` in the GM OpenAPI; provisioning reports an existing `ledger` collection unused | Read the analytics `ledger` stream; drop the route from pinned lists; drop the old collection and `ix_ledger_player` once their data is exported or no longer needed |
| BC-4 | Receipts expire `ReceiptRetentionHours` (default 25 h) after commit and lose their outbox once relayed (FG-051) | GM users reading old receipts; tools that read receipts later (audits, reconciliations); tests that read stored receipts | GM receipt lists cover the retention only; a stored receipt has no `outbox`/`outboxPending`/`gameId`/`environmentId` after relay; a resend after the retention runs as a new command | Use `gm_audit` and analytics for history; verify against receipts right after a run; set `ReceiptRetentionHours` if 25 h is too short (`ReplayWindowHours + 1`..8760) |
| BC-5 | New setting `GameServer:Commands:ReceiptRetentionHours` validated at startup (`ReplayWindowHours + 1`..8760); cross rule on base64url, minimum `ReceiptMaxBytes` 1110 (was 1112) | Deployments that set it to `ReplayWindowHours` or less, or above 8760 | Startup exit 1: `[deployment] GameServer:Commands:ReceiptRetentionHours is {n}; allowed {w+1}..8760: …`; cross-rule line now says `(base64url + 1024)` | Leave it unset or set it in the range |
| BC-6 | Receipt document API: `ReceiptDocument` members are no longer `required`, `GameId`/`EnvironmentId` removed, `CorrelationId` nullable (`EffectiveCorrelationId`), `FromJson(DocumentKey, JsonObject)` (+ `FromStored`); result stored as base64url (`ReceiptResultEncoding`) | Code or tests that build or parse receipts | `CS0117`/`CS7036` at compile time; tests decoding `resultCompact` with `Convert.FromBase64String` fail on `-`/`_` | Use `ReceiptDocument.FromStored` and `ReceiptResultEncoding.Decode` (accepts both alphabets) |
| BC-7 | Aggregate envelope `{schemaVersion, rev, updatedAtUtc, state}` (FG-050); `LoadedAggregate.CreatedAtUtc` removed; `AggregateDocumentSerializer` constructors take no `GameServerOptions`, `BuildDocument` is static, `SerializeState`/`DeserializeState` take the `PlayerAggregateDescriptor` instead of the state `Type` | Code that constructs the serializer or calls these members; N1QL that filters `pa_*` by envelope `playerId`/`gameId`; tests that read `createdAtUtc` | `CS1729`/`CS1503` (constructor, descriptor argument), `CS0176` (static `BuildDocument` through an instance), `CS1061` (`CreatedAtUtc`); queries on the envelope fields find only not-yet-rewritten documents | `new AggregateDocumentSerializer(metrics[, failures])`, `AggregateDocumentSerializer.BuildDocument(…)`, pass the descriptor; filter by key or `state.*`; account creation time is in the `login` analytics record |
| BC-8 | `IKeyValueStore.RemoveAsync(StoredDocument existing, CancellationToken)` (CAS remove, `true` when removed); `ITransactionalDocumentStore.MarkOutboxRelayedAsync(DocumentKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken)`, `MarkOutboxFailedAsync(DocumentKey, DateTimeOffset committedAt, int attempts, DateTimeOffset nextAttemptAt, bool deadLetter, CancellationToken)` and the new `ClearPendingReceiptExpiryAsync(DocumentKey, DateTimeOffset committedAt, CancellationToken)` return `ReceiptMarkOutcome`; a missing collection is `CollectionNotProvisionedException` (an `InvalidOperationException`) | Custom store implementations (none outside this repository known) | `CS0535` (interface member not implemented), `CS1503`/`CS0029` on the changed signatures | Implement them as the two stores do: CAS on a fresh read, apply only to the receipt committed at `committedAt`, a failure mark only while `outboxPending`, explicit no expiry on the failure and clear marks |
| BC-9 | `IOutboxRelay.TryRefinishAsync(DocumentKey, ReceiptDocument, CancellationToken)` and `KeepPendingAsync(DocumentKey, ReceiptDocument, CancellationToken)` | Custom `IOutboxRelay` implementations and test doubles | `CS0535` | Re-finish a rewritten finished receipt (strip + expiry); clear the expiry of a receipt committed over a finished one; a double may return `true` / do nothing |
| BC-10 | `SessionService`: constructor without `GameServerOptions`; `KeyOf(playerId)` returns a `DocumentKey`; `ValidateAsync` returns `SessionValidation` (`Valid`/`Replaced`/`Unknown`); `RemoveAsync(playerId, tokenHash)` returns `bool`; `SessionRecord.Key` → `TokenHash`; new `SessionTokens` | Code and tests that use the session service directly | `CS1729`, `CS1503`, `CS1061` | Use the new members |
| BC-11 | Claim markers `{receiptId, playerId}` and identity mappings without `mappingKey`/`gameId`/`environmentId`/`createdAtUtc` (FR-023) | Tools or tests that read those fields from stored documents | The fields are missing on new documents; old documents keep them | Read the key and the scope instead |
| BC-12 | `economy.adjust` audit `before`/`after` = `{resource, balance}` (FR-013) | GM frontends and tools that parse `gm_audit` payloads | Non-null `before`/`after` where they were null | Show or parse the new members |
| BC-14 | Startup runs the compact round trip of `StorageConformance` for every compact aggregate (review r1 M6) | Games with a compact aggregate whose state has an initializer or constructor default, or a member type the check cannot fill | Startup exit 1, one line per member (`… {Type}.{Member} does not survive it: …`) or `… the startup check cannot build a sample of {Type} …` | Remove the default or keep `StateFormat.Standard`; for an unsampleable member type set `CompactSample` (review r2 m2) |
| BC-15 | `DueQuery` on a `DateTimeOffset` member of the state of a `pa_*` collection must use the format the aggregate writes; new `DueTimeFormat.UnixMilliseconds`, `IStateFormatAwareStore.UseAggregateStates` (review r1 M7, r2 m1) | Jobs querying aggregate state with `DueQuery`; custom maintenance stores | `ArgumentException` `Due query on '{collection}'.{field} uses DueTimeFormat.{f}, but …` on the job's run (before: the query silently found nothing) | `DueQuery.StateTimeFormat(descriptor.StateFormat)` |
| BC-13 | Test kit and pinned sizes: receipts, envelopes and claim documents are smaller; `CheckCommit`/`CheckAccountCreation` measure the new shapes; ledger events in `context.Outbox` are kind `analytics` with payload `{event, schemaVersion, timeField, fields}` | Tests that pin byte counts or assert the ledger outbox payload | Assertion failures on byte counts and on `Payload["sourceType"]` | Re-measure; assert `Payload["fields"]["sourceType"]` |

## Operator steps

1. **Before the deploy:** turn analytics on wherever economy runs (BC-2). Stop every `v0.7.0` instance before the first 019
   instance starts (see "Rolling deploy").
2. **Provision** (`--provision`): creates `ix_profile_display_name_key`; reports `ledger` unused.
3. **After the deploy (optional):**
   - Drop the unused `v0.7.0` index: ``DROP INDEX `ix_profile_display_name` ON `{bucket}`.`{scope}`.`pa_profile`;``
   - Export what you need from `ledger`, then ``DROP COLLECTION `{bucket}`.`{scope}`.`ledger`;`` (drops `ix_ledger_player`
     with it).
   - Give an expiry to the receipts relayed before the upgrade (below).

**Optional statement — receipts relayed before the upgrade** (verified on Couchbase EE 7.6.13 in gate G10, 2026-12-04).
A `v0.7.0` receipt the relay had already finished has `outboxPending = false` and no expiry; 019 never touches it again, so it
stays until the purge of its player. Pending `v0.7.0` receipts need nothing: the 019 relay finishes them and sets their expiry.
The statement below sets `committedAt + 25 h` (or 60 s from now when that is already past) on finished, non-dead-letter
receipts without an expiry; it filters on `playerId` so it can use a player index (the planner picks `ix_receipts_player_ref`). It works in batches of 10 000 so one
statement never holds the whole collection: run it again until its `mutationCount` is 0 (a receipt it changed no longer has
`expiration = 0`, so every run takes the next batch). Try it on a copy first, check the count with the `SELECT` form, and
adjust `90000` (seconds) when `ReceiptRetentionHours` is not 25:

```sql
UPDATE `{bucket}`.`{scope}`.`receipts` AS r
SET META(r).expiration = GREATEST(
        CEIL(STR_TO_MILLIS(r.committedAtUtc) / 1000) + 90000,
        CEIL(NOW_MILLIS() / 1000) + 60)
WHERE r.playerId IS NOT MISSING
  AND r.outboxPending = false
  AND IFMISSINGORNULL(r.outboxDeadLetter, false) = false
  AND META(r).expiration = 0
LIMIT 10000;
-- Repeat until the result's metrics.mutationCount is 0.

-- Count first:
SELECT COUNT(*) AS receipts FROM `{bucket}`.`{scope}`.`receipts` AS r
WHERE r.playerId IS NOT MISSING AND r.outboxPending = false
  AND IFMISSINGORNULL(r.outboxDeadLetter, false) = false AND META(r).expiration = 0;
```

The expiration is an absolute Unix time in seconds (any value above 30 days in seconds is read as absolute). Gate G10
(EE 7.6.13, 17 098 `v0.7.0` receipts): accepted; two batches (10 000 + 7 066), then `mutationCount` 0; the expiry is
`committedAt + 25 h`. On error 5600 "Query node has run out of memory" lower the `LIMIT` (e.g. 1 000) or raise the query node
quota (`queryNodeQuota`), then run it again: the statement is safe to repeat.

## zh-pvp-server migration checklist (after the round tag)

Written from the spec and the framework code; not run in a temp clone in this slice. In this order:

1. **Analytics wherever economy runs** (BC-2): beta/uat/live already call `AddAnalyticsFiles()` with analytics on; check the
   Dev deployment and any test host outside Development/Test.
2. **Bump the framework, build** (0 warnings expected unless the game calls the members of BC-6/7/8/9/10 directly).
3. **Move `zhpvp_audit` to analytics** (FG-017, FG-052): replace `GameAudit.Record`'s outbox projection with
   `ctx.AddAnalyticsEvent(new AnalyticsEventType("zhpvp_audit", 1, "<time field>"), fields)` (the event name is the game's
   choice), drop its `CollectionSpec` and projection, and update the game tests that read the collection. The old collection
   is the game's to drop.
4. **Re-measure `CommitSizes`** and update the numbers in `docs/pcr/game.md` (`CheckCommit` / `CheckAccountCreation`):
   receipts, envelopes and the ledger entry are smaller (BC-13).
5. **Optional compact state** for `progress`, `armory`, `chests`: run `StorageConformance.Check<TState>()` for each state type
   in a game test; opt in (`StateFormat = StateFormat.Compact`) only where it passes (DG-393..395 work). No schema bump.
6. **Clients:** expect one `UNAUTHENTICATED` per player after the upgrade (BC-1); a client that logs in at every start is
   unaffected.
7. **Operator steps** above (provision, optional drops and the receipt statement).

## Rolling deploy

Do not mix `v0.7.0` and 019 instances; stop the old ones first (read from the code, not run):

- A `v0.7.0` instance cannot read a 019 receipt: its `ReceiptDocument` declares `receiptId`, `gameId`, `environmentId`,
  `outbox`, `outboxPending` and `correlationId` `required`, and its replay (`CommandRunner`), sweeper, purge and GM receipt
  list all read receipts through `ReceiptDocument.FromJson`, which throws on the missing members.
- Sessions differ: a `v0.7.0` instance looks a token up by its hash, a 019 instance by the player id, so a player sent to the
  other kind of instance gets `UNAUTHENTICATED` and logs in again, possibly in a loop.
- The other direction is safe: 019 reads `v0.7.0` aggregates, receipts (pending ones are finished, their `ledger` entries
  delivered as events), claim markers and mappings.

## Defaults applied (spec [DEFAULT], owner confirmation of the round)

| # | Default | Status |
| --- | --- | --- |
| 1 | `ReceiptRetentionHours` = `ReplayWindowHours + 1` | applied |
| 2 | Receipts relayed before the upgrade keep no expiry; optional operator statement | applied (statement untested) |
| 3 | Ledger event `ledger`, time field `changeTime` | applied |
| 4 | Economy + inactive analytics outside Development/Test = startup fault | applied (options validator) |
| 5 | Envelope drops `createdAtUtc` | applied |
| 6 | Compact state is opt-in per aggregate | applied (`wallet`, `inventory`) |
| 7 | No cleanup job for old session documents | applied |

## Spec deltas (the code is the truth; the docs describe the code)

| Spec | As built | Why |
| --- | --- | --- |
| FR-040: the session document holds `tokenHash`, `epoch`, `createdAtUtc`, `lastTouchAtUtc`; login upserts it; 256 random bits | It also keeps `playerId`; login reads, then Inserts or CAS-Replaces, and keeps a session with a higher epoch (T020: no store upsert added; a CAS `IKeyValueStore.RemoveAsync(StoredDocument)` instead, for FR-043); the secret is 128 random bits + a 128-bit MAC (spec updated, review r2 M1) | The purge finds sessions by `playerId` (old hash-keyed ones too); a blind upsert would let an older racing login win; the MAC closes the presence oracle without remembering old tokens |
| FR-041: replaced → `SESSION_REPLACED` | Only when the token's MAC verifies (spec updated); forged tokens answer `UNAUTHENTICATED`; checked before the ban and deletion checks | Answering `SESSION_REPLACED` for any other hash told a forged `{playerId}.{random}` that the player has a session (review r1 M3); r1's `previousTokenHash` made a token two logins old `UNAUTHENTICATED`, and the client's re-login took the session from the active device (review r2 M1); the old token's holder learns nothing about a ban |
| FR-001: retention ≥ `ReplayWindowHours` | Retention > `ReplayWindowHours` and ≤ 8760 | Equal to the window leaves no margin for clock skew; receipts are no history (review r1 m1) |
| FR-015 / breaking list: the purge's ledger step goes with the collection | The purge keeps anonymizing a `v0.7.0` `ledger` collection (retired entry, never provisioned, skipped when absent) | Ledger documents of a database provisioned by `v0.7.0` still hold player ids until the operator drops the collection (review r1 M4) |
| FR-032: startup refuses `required` members; the kit checks the round trip | Startup runs the kit's round trip too, one line per member; a type it cannot sample fails startup | An initializer default corrupted compact state silently when the game skipped the kit test (review r1 M6) |
| FR-030 (compact times as Unix ms) and maintenance queries | `DueTimeFormat.UnixMilliseconds`; the store refuses a state field queried in another format | A due query on compact state compared across JSON types and never matched (review r1 M7) |
| FR-006 / GM-02: the GM view shows the state | In the standard format for every aggregate | A compact aggregate's stored JSON leaves members out and holds Unix milliseconds (review r1 m4) |
| Breaking changes list (spec): ledger collection only | The GM route `economy.ledger` and the console Ledger tab are removed with it | The route read the collection |
| FR-010: `externalReference?` | For IAP it is the payment transaction id, not the purchase token | Analytics never carries a token (LOG-05) |
| FR-003/FR-004: the relay sets the expiry | Also `IOutboxRelay.TryRefinishAsync`, used by the purge after it rewrites a finished receipt | A replace drops the document expiry |
| FR-012: startup reports one fault | An `IValidateOptions<AnalyticsOptions>` next to the analytics validator: serve startup report only, provision mode unaffected | Provision never validates analytics |
| FR-005: overhead re-measured for the new shape | `ReceiptOverheadBytes` stays 1024; `MinReceiptMaxBytes` 1110 | The relayed receipt is smaller, but the receipt at commit (with its outbox) is what the rule bounds; keeping 1024 keeps the margin |
| FR-006: GM receipt views show what is stored | `gm.receipt` returns the stored JSON as is (no typed view) | Both shapes, no mapping to maintain |
| FR-020/R3: no reader of envelope fields | The GM display-name search ordered by the envelope `playerId`; it now orders by `state.displayName` then the key on the new index `ix_profile_display_name_key` | R3 missed one reader |
| T036: framework aggregates opt in where the check passes | `profile` passes but stays standard | The purge due query compares `state.deleted.purgeAfterUtc` as an ISO string (`DueTimeFormat.Json`); switching needs the query to follow (`DueQuery.StateTimeFormat`) |
| FR-023: drop fields no reader uses | `linkedAtUtc` kept on mappings, `receiptId` kept on claim markers; the `gm_audit` projection wrapper unchanged | Only stored record of link time (no code reader); marker ↔ command link; the GM audit view returns the whole document |
| FR-004 "verified on Couchbase EE 7.6" | Not verified: the Couchbase tests are written, not run | No Couchbase on the implementing machines |
| FR-050 / T040: one Couchbase-only test run on a `v0.7.0` worktree | One helper, two tests (default store and Couchbase); the creation receipt id read from the account-creation log line; `v0.7.0` measured in-memory with a throwaway adapted copy in a `git archive` export | The default-store test runs everywhere; the creation receipt id is not on the wire |
| T025 / FR-044: re-login path | SDK unchanged and does not re-login by itself: the game does on `UNAUTHENTICATED` | `InMemorySessionStore`; the login is the game's call |

## Couchbase verification pending

- EXPLAIN of the `UnixMilliseconds` due query, both branches: numeric (`IS_NUMBER`) and string with the `>= ""` lower bound (review r3 m1) — span bounded, LIMIT pushed down.

No Couchbase on the implementing machines (2026-12-03). Written and skipped without `COUCHBASE_CONNSTR`; run them on a
cluster (EE 7.6) before the round tag:

| Task | Test | Proves |
| --- | --- | --- |
| T006, r1 M2 | `CouchbaseReceiptExpiryTests` (5 tests) | A transaction-committed receipt is stripped and given an expiry by a sub-document mutation and is gone after it; a dead letter keeps outbox and no expiry (asserted); a failure mark clears an expiry the pending receipt carries (`MutateIn` with expiry 0 and `PreserveTtl(false)`); a receipt committed over an expiring one keeps no expiry after `KeepPendingAsync` (whether the transactional replace keeps the old expiry is what this run shows); a transactionally rewritten finished receipt gets its expiry back and a late failure mark is `Skipped` |
| r1 M1, m2, M7; r2 m4 | `CouchbaseStoreConformanceTests` (the shared `StoreConformanceTests`: receipt marks on missing, finished and superseded receipts; due query in Unix milliseconds, mixed numbers and strings; the legacy-string share `Due_query_in_unix_milliseconds_gives_legacy_strings_their_share_of_the_limit`; format refusal) | The guards and the string-share / number / string-fill due statements on N1QL, on the fixture's new `ix_conf_docs_ms_due` / `ix_conf_docs_share_due` |
| r1 M4 | `CouchbaseStoreConformanceTests.A_reference_query_on_a_missing_collection_throws_collection_not_provisioned` | N1QL error 12003 maps to `CollectionNotProvisionedException` (the code reads `IQueryErrorContext.Errors[].Code`; the error shape is from the SDK 3.10 types, not from a cluster) |
| T015 | `CouchbaseProvisioningTests.An_existing_ledger_collection_is_reported_unused_and_left_in_place` | FR-014 report on a real cluster |
| T024, r2 M1 | `CouchbaseSessionTests.Five_logins_leave_one_document_and_logout_removes_it` | SC-004, the CAS logout and the MAC classification (every older token `SESSION_REPLACED`, a forged one `UNAUTHENTICATED`) on Couchbase |
| T030 | `CouchbaseLeaseAndPurgeTests.The_gm_display_name_search_reads_its_index_in_order` | EXPLAIN uses `ix_profile_display_name_key`, no sort |
| T021 | `CouchbaseLeaseAndPurgeTests.Reference_queries_of_every_anonymized_or_removed_collection_use_a_player_index` (existing test, not changed in 019) | EXPLAIN of the purge's session lookup by `playerId` on the new player-keyed documents (and the other reference queries) |
| T040 | `StorageFootprintMeasurement` (Couchbase project) | The R7 table on Couchbase (stored sizes) |
| SC-005 | full suite with `COUCHBASE_CONNSTR` | — |
| r1 M5 | `tools/GameServer.LoadTest` against Couchbase (EE 7.6, the replica count of the deployment), p99 of the command routes with the relay finish at `DurabilityLevel.None`, compared with the `v0.7.0` run | The finish no longer waits for replication on the request path; required before the tag |

Also unverified: the optional operator statement above (now batched), the numeric due-query EXPLAIN (`IS_NUMBER(due)` range
on the due index; no Couchbase test pins its plan yet).

## Known before the tag / follow-ups

- **Couchbase runs** (above) gate the round tag.
- **`gm_audit` projection wrapper** still writes `gameId`/`environmentId` (and the job lease and staff audit documents keep
  theirs). A later slice can slim the wrapper together with the GM audit view.
- **`v0.7.0` receipts without expiry** stay until the purge unless the operator runs the statement above.
- **`LegacyLedgerOutboxConsumer`** can be removed one release after no `v0.7.0` receipt can still be pending; the retired
  `ledger` purge entry once no deployment keeps the `v0.7.0` collection.
- **Residual window of `KeepPendingAsync`** (review r1 M2): a crash between the commit of a receipt over a finished one and the
  expiry clear may let that receipt expire before its relay. Removing it would need the transaction to set "no expiry", which
  Couchbase transactions cannot do.
- **Couchbase p99 with `DurabilityLevel.None` on the finish** (review r1 M5): measure with `tools/GameServer.LoadTest` before the
  tag (above).
