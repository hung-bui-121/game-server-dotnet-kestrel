# Research: 019 storage-footprint

## R1 — How a receipt gets its expiry (FR-001, FR-003, FR-004)

**Facts.** The receipt is inserted inside the Couchbase transaction; Couchbase transactions cannot set a document expiry.
Collection `maxTTL` would apply to every mutation without explicit expiry, but it also caps any explicit expiry, so a
dead-lettered receipt could not be kept past it. The relay already updates every receipt that has an outbox with a CAS
sub-document mutation after commit (`MutateCommittedReceiptAsync`), and `MutateInOptions.Expiry` sets the document expiry
in the same mutation. The in-memory/File store already keeps an expiry per entry.

**Decision.** Every receipt is committed with `outboxPending = true`, including receipts with no outbox entry. The relay
(in-process right after commit, then the sweeper) is the single place that finishes a receipt: with all entries delivered it
removes `outbox` + relay fields, sets `outboxPending` absent and the expiry `committedAt + ReceiptRetentionHours` (remaining
time; at least 1 s) in one CAS mutation. Dead letters get no expiry. No collection `maxTTL`.

**Cost.** One sub-document mutation for commands without outbox (they had none before). Accepted: it is the only way to get a
bounded collection without capping dead letters. A crash between commit and relay is covered by the sweeper (index
`ix_receipts_pending` unchanged).

**Alternative rejected.** Collection `maxTTL` (caps dead letters; changes behaviour of every write to `receipts`), a periodic
purge job (N1QL scan on the write path's collection; owner forbids scans on hot paths, and it needs an index on time).

**VERIFY (Couchbase test, T0xx).** MutateIn with `Remove` specs + `Expiry` on a document committed by a transaction succeeds
and the document disappears after the expiry; `Get` with expiry shows the value.

## R2 — Result encoding and the cross rule (FR-005, FG-040)

Base64url unpadded has no character the default `JavaScriptEncoder` escapes (`A–Z a–z 0–9 - _`), so its JSON length is exactly
`⌈4R/3⌉`. Readers: `ReceiptReplay` decodes with a helper that accepts `+ /` and `=` (old receipts) and `- _` (new).
Overhead constant re-measured from the largest framework receipt shape with empty outbox after relay is irrelevant — the cross
rule must hold at **insert** time, when the outbox is still present, so the existing rule "result + overhead + outbox ≤ max"
stays in `CommitRules.CheckReceiptSize`; only the base64 length term changes.

## R3 — Who reads envelope fields and `createdAtUtc` (FR-020)

`grep` on `main` `0a4fb52`: envelope `gameId`/`environmentId`/`playerId`/`aggregateId` — no reader (purge uses the key;
GM uses the key and `updatedAtUtc`). `createdAtUtc` — only `LoadedAggregate.CreatedAtUtc`, copied into the next write
(`BuildDocument`). Decision: drop both; `LoadedAggregate.CreatedAtUtc` removed.

## R4 — Session token format (FR-040, FR-041)

Player ids are `p_` + 26 Crockford base32 characters (`PlayerIds.New`). Token = `{playerId}.{base64url(32 random bytes)}`
= 72 characters (bearer handler limit 128). Session key = player id (collection `sessions`), `tokenHash` = hex SHA-256 of the
whole token. Validation: split at the last `.`, reject anything not matching the player id pattern → `UNAUTHENTICATED`
(also every `v0.7.0` token, which has no `.`). Cache key stays the token hash. Login = upsert (no CAS: the profile epoch
transaction already serialized logins; last write wins and the epoch decides).

`SESSION_REPLACED` vs `UNAUTHENTICATED` for a random guess with a valid player id: the guesser learns the player exists.
Player ids are not secret (they are shown to other players and GM); accepted.

## R5 — Ledger as analytics (FR-010..FR-012)

`AddAnalyticsEvent` drops null fields and the platform consumer adds `userID`, time (`changeTimeUtc` from the time field),
event id and receipt id. The ledger record is therefore smaller than the projection (no game/env/receipt/player/actor/
operation duplication). `AnalyticsOutboxConsumer` acknowledges without writing when analytics is inactive — hence FR-012.
Old receipts pending across the upgrade may hold kind `ledger` entries: a small `LegacyLedgerOutboxConsumer` maps the
`LedgerEntry` payload to the analytics event (removed in a later round).

## R6 — Compact state format (FR-030..FR-032)

`WhenWritingDefault` is safe only when "member absent" reads back as the written default. It is not when a member has an
initializer (`= 1`) or a constructor default, or is `required` (STJ throws on a missing required member). The kit check
detects the first two by round-trip and the third by contract metadata (`JsonPropertyInfo.IsRequired`). Startup refuses a
compact aggregate with a required member (cheap, metadata only); the round-trip check is a kit check because it needs to
build instances.

Unix-ms `DateTimeOffset`: a converter registered only in the compact options writes `long` ms (offset dropped: state times
are UTC in the framework), reads number or ISO string.

## R7 — Measurement (FR-050, SC-001..003)

A Couchbase-only test (`StorageFootprintMeasurement`, skipped without Couchbase) drives SampleHost through the kit: guest
login, the SampleGame command list, 5 logins, then sums `ENCODED_SIZE` per collection for the player via KV gets by key
(no N1QL scan) and prints a table. Run on the `v0.7.0` tag (worktree) and on this branch; numbers go into this file.

## R7 results (T040, 2026-12-03)

**As built (differs from the plan above):** the measurement is one helper (`tests/Shared/StorageFootprint.cs`) and two tests
of the same name: `tests/SampleGame.Tests/StorageFootprintMeasurement.cs` runs on the default test store (in-memory, or File
with `GAMESERVER_TEST_STORE=File`, with a fake clock) and `tests/GameServer.Platform.Couchbase.IntegrationTests/
StorageFootprintMeasurement.cs` runs on Couchbase (skipped without a cluster). Both print the table through the test output
helper (`dotnet SampleGame.Tests.dll -class SampleGame.Tests.StorageFootprintMeasurement -showLiveOutput`).

**Account:** SampleHost config (`samples/SampleHost/config`, starting gold 100), guest login (creation receipt
`identity.create_account` of the `sample.starting_gold` grant), `SetDisplayName`, stage 1 and 2 each `StartBattle` +
`EndBattle` won, `Buy potion_pack 1`, IAP `google gems_100`, `Buy sword 1`, then 4 more logins of the same guest (5 logins in
all): 9 receipts.

**Method:** KV gets of known keys only (`ITransactionalDocumentStore.GetManyAsync`, no N1QL): every registered aggregate, the
9 receipts (the creation receipt id comes from the Information line `Account {PlayerId} created: … receipt {ReceiptId}.`; it is
not on the wire), the session(s), the identity mapping, the claim keys the receipts name, and 16 probe keys per outbox
projection and receipt. In-memory and File bytes = length of the stored UTF-8 JSON (`GameServerJson.Options`, uncompressed, no
store metadata); Couchbase would report the stored document size. "After retention" moves the fake clock by
`EffectiveReceiptRetentionHours` (25 h) + 1 h and reads the same keys again (claims included: their keys come from the earlier
receipt read). Receipt bytes vary by ±2 B between runs (generated ids and times).

**Before (`v0.7.0` = `eeb8e83`, in-memory):** a throwaway copy of the test, adapted to the `v0.7.0` API (session keys from the
login tokens, `ledger` read by the entries' keys), ran in a `git archive` export of the tag outside the worktree; it was never
committed. In `v0.7.0` nothing in this account expires within 25 h (receipts and ledger have no expiry, sessions slide 30 days),
so the same table holds after 24 h + retention.

| Collection | Documents | Bytes |
| --- | ---: | ---: |
| `extref_claims` | 1 | 220 |
| `identities` | 1 | 268 |
| `ledger` | 9 | 4670 |
| `pa_battle` | 1 | 310 |
| `pa_inventory` | 1 | 259 |
| `pa_profile` | 1 | 340 |
| `pa_progression` | 1 | 259 |
| `pa_wallet` | 1 | 258 |
| `receipts` | 9 | 10514 |
| `sessions` | 5 | 890 |
| **total** | **30** | **17988** |

**After (this branch at `679f593`, in-memory and File):** right after the command list and 5 logins (File run; in-memory gave
`receipts` 5092 B, total 6274 B):

| Collection | Documents | Bytes |
| --- | ---: | ---: |
| `extref_claims` | 1 | 90 |
| `identities` | 1 | 187 |
| `pa_battle` | 1 | 164 |
| `pa_inventory` | 1 | 110 |
| `pa_profile` | 1 | 193 |
| `pa_progression` | 1 | 108 |
| `pa_wallet` | 1 | 112 |
| `receipts` | 9 | 5094 |
| `sessions` | 1 | 218 |
| **total** | **17** | **6276** |

After 25 h + 1 h (every receipt relayed and expired; in-memory and File identical):

| Collection | Documents | Bytes |
| --- | ---: | ---: |
| `extref_claims` | 1 | 90 |
| `identities` | 1 | 187 |
| `pa_battle` | 1 | 164 |
| `pa_inventory` | 1 | 110 |
| `pa_profile` | 1 | 193 |
| `pa_progression` | 1 | 108 |
| `pa_wallet` | 1 | 112 |
| `sessions` | 1 | 218 |
| **total** | **8** | **1182** |

**Couchbase:** pending — no Couchbase on this machine (2026-12-03). The test is written and skips without a cluster; its
"after retention" table is computed from the first read without the finished receipts (Couchbase expiry cannot be driven by a
fake clock).

**Success criteria:**

| SC | Target | Measured (in-memory/File) | Status |
| --- | --- | --- | --- |
| SC-001 | bytes after 24 h + retention ≥ 50 % below `v0.7.0` | 1182 B vs 17988 B: −93.4 % (receipts count 0 after retention; no ledger) | met |
| SC-002 | receipt bytes right after the commands ≥ 40 % below | 5094 B vs 10514 B: −51.5 % | met |
| SC-003 | each aggregate document ≥ 90 B smaller | battle −146, inventory −149 (compact), profile −147, progression −151, wallet −146 | met |
| SC-004 | N logins leave exactly 1 session document | 5 logins: 1 document (218 B) vs 5 (890 B) | met |
| SC-005 | full suite green on in-memory, File and Couchbase | in-memory and File green; Couchbase not run | open (Couchbase) |

Right after the commands the whole account is 65 % smaller (6276 B vs 17988 B). FR-023 (claim marker and identity mapping
without game, environment and time) accounts for `extref_claims` 220 → 90 B and `identities` 268 → 187 B. The numbers are for
in-memory/File JSON; Couchbase adds its own per-document metadata and may compress, so its table will differ in absolute
bytes, not in which documents exist.
