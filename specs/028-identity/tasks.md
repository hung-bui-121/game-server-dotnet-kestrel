# Tasks: 028 identity (K — take-over, counterparty commands, default display name)

Spec: `spec.md`; research with file:line: `research.md`. Branch `improve-r3`; 028 starts **after** 025, 026 and 027 are merged on it.
Phases run in order except where marked. Phases 1, 2 and 4 touch `CommandRunner.cs` / `CommandContext.cs` / outbox files or the kit
double and stay sequential; phase 5 tasks T050–T052 (Core error detail, middleware, SDK rules) touch no file of phases 3–4 and may run in
a worktree in parallel with phase 4; T053 needs the proto of T040. Each phase ends with a commit and a green run of the projects it
touches (checkpoint). Tests: `DOTNET_ROOT=$HOME/.dotnet10` (bash), in-memory and File (`GAMESERVER_TEST_STORE=File`). Release build
0 warnings. Couchbase items are flagged **[CB]**: run them on the local Couchbase EE 7.6.13 if it is still available, else they join the
round gate list (`docs/releases/v0.8.1.md`).

## Phase 0 — Baseline, re-verification and pins (before any production change)

- [x] T001 Re-verify research on the 027 head: every file:line of `research.md` R2–R11 and of spec FR-003..FR-085 (025–027 moved runner,
  context, outbox and analytics lines; 025 changed the analytics envelope — record its final actor / operation fields for FR-015).
  Done when: `research.md` gains a section "R12 — Re-verification on <sha>" listing every moved reference with its new line, and any
  decision that 025–027 already made obsolete is flagged (expected: none). Effort S.
  — Worktree ../gs-028, branch 028-identity (026 @ a52cad3 + improve-r3 f3a70ba). research.md R12 lists every moved reference; no decision
  obsolete. 025 final envelope recorded (userID = delivery player, operation, actorId when actor ≠ player).
- [x] T002 Baseline: `--no-incremental` Release build 0 warnings; full suite totals on in-memory and File at the 027 head. Done when:
  numbers written under this task. Effort S.
  — --no-incremental Release build 0 warnings / 0 errors. Full suite 4250 tests: in-memory 4088 passed / 162 skipped / 0 failed; File 4088 / 162 / 0.
- [x] T003 Golden pins of logins (SC-001, FR-051, FR-073), `tests/GameServer.Platform.Web.Tests/LoginGoldenTests.cs` with the 024 harness
  (`tests/GameServer.Platform.Tests/Infrastructure/RecordingStore.cs`, `GoldenFiles.cs`): fixed clock / ids; (a) guest first login, (b) guest
  returning login, (c) provider returning login — ordered read keys of every transaction and the stored `pa_profile` JSON. Fixtures
  generated **before** any 028 change with `UPDATE_GOLDEN=1`. Done when: green on unmodified code; a one-byte fixture change fails the
  test (checked once, reverted). Effort M.
  — tests/GameServer.Platform.Web.Tests/LoginGoldenTests.cs + TransactionRecording.cs (decorates the host's ITransactionalDocumentStore;
  the 024 GoldenFiles helper is linked as source). Six fixtures
  Fixtures/login-golden-{guest-first,guest-returning,provider-returning}.{keys.txt,profile.json} generated on unmodified code; player id →
  {player}, receipt id → {receipt}; reads of the Data Protection key ring (its own transaction) are left out. Green in-memory and File; a
  one-byte change (rev 2 → 3) failed the case, reverted.
- [x] T004 Confirm the 024 golden `CommandReceiptGoldenTests` (and IAP goldens in `tests/SampleGame.Tests/IapReceiptGoldenTests.cs`) are
  green at the 027 head; they are the FR-009 guard of phases 1–2. Done when: run recorded under the task. Effort S.
  — CommandReceiptGoldenTests 1/1 and IapReceiptGoldenTests green at the head (and inside the T002 full runs).

Checkpoint 0: commit `test(identity): login golden pins before 028 (T001-T004)`.

## Phase 1 — Counterparty commands, claim reassign, per-entry outbox player (US4; FR-001..FR-016)

- [x] T010 Core types (FR-001, FR-002, FR-005, FR-010, FR-014): `CommandDescriptor` optional `counterpartyTouches` + property;
  new `src/GameServer.Core/Commands/Counterparty.cs` (`ICounterpartyResolver<in TRequest>`, `ClaimReassignment` enum);
  `CommandRegistration.CounterpartyResolverType`, virtual `ResolveCounterparty`, `WithCounterparty<T>()`, `WithHandler` keeps it;
  `ICommandContext` default members `CounterpartyPlayerId`, `GetCounterparty`, `SetCounterparty`, `ReassignClaimAsync`,
  `AddOutbox(kind, payload, forPlayerId)`; overloads `AnalyticsOutbox.AddAnalyticsEvent(..., forPlayerId)`, `AuditExtensions.AddAudit(...,
  targetPlayerId)`. Done when: `tests/GameServer.Platform.Tests/Commands/CounterpartyRegistrationTests.cs` — `WithCounterparty` keeps
  descriptor / handler, `WithHandler` keeps the type, default members throw `NotSupportedException` (or forward for the actor's own id),
  the 2- and 3-argument registration constructors give null; Core references nothing new (architecture tests green). Effort M.
  — done (checkpoint 1). Deviation: the registration and default-member tests live in
  tests/GameServer.Platform.Tests/Registry/CounterpartyValidationTests.cs beside the T011 lines, not a separate
  CounterpartyRegistrationTests.cs. AnalyticsEvents.Build stays internal (Core already grants GameServer.Platform InternalsVisibleTo) for
  T020.
- [x] T011 Startup rules (FR-001, FR-002): `ModuleRegistry.ValidateCommands` + new `Registry/ModuleRegistryCounterparty.cs`: 0..2 distinct
  known ids, total touches ≤ 4, counterparty touches ⇔ resolver, not scoped + counterparty, no 026 split target, resolver type implements
  `ICounterpartyResolver<RequestType>`, constructor via `ConstructorDependencies`. Done when: `CounterpartyValidationTests` — one line each
  (module, command, type, `Fix:`) for the 8 faults; a valid registration → none; `ReplaceHandler` keeps the type. Effort M. Depends T010.
  — done: ModuleRegistry.Validate calls CounterpartyFaults after the scope-resolver faults; 9 one-line fault tests (count, total, unknown,
  split target, touches without resolver, resolver without touches, scoped + counterparty, wrong type, store dependency), valid
  registration none, ReplaceHandler keeps the resolver.
- [x] T012 `OutboxEntry.PlayerId` + delivery (FR-013, FR-015): optional property (JSON `playerId`, `WhenWritingNull`), `ReceiptDocument`
  round trip, `OutboxRelay` builds `OutboxDelivery.PlayerId = entry ?? receipt`; analytics consumer uses it and omits 025's actor field for
  an overridden entry; projection consumer stores it. Done when: T004 goldens green **unchanged**; tests in
  `tests/GameServer.Platform.Tests/Outbox/OutboxEntryPlayerTests.cs` — receipt JSON without override byte-identical, with override has
  `playerId` on that entry only, delivery player per entry, analytics envelope `userID` = override and no actor field, gm_audit projection
  `playerId` = override. Effort M. Depends T010.
  — done: OutboxDelivery.NamesOwnPlayer; AnalyticsOutboxConsumer drops actorId when the entry names its player; T003/T004 goldens
  unchanged; 5 OutboxEntryPlayerTests.
- [x] T013 Runner + context (FR-003..FR-008, FR-010, FR-014): `CommandRunner` resolves the counterparty once per execution beside the scope
  (`ResolveCounterparty`, one Error line + `ReportedFailure.Mark(INTERNAL)` on actor id / invalid id / non-`GameServerException`), appends
  counterparty keys after the actor's and before the receipt, separate loaded dictionary, stages counterparty writes after the actor's;
  `CommandContext` gets the counterparty view (DAT-09/11 wording, null for a missing document, no create), `ReassignClaimAsync` (owners in
  {actor, counterparty}, counts toward `MaxClaimMarkers`, staged replace keeping fields + `reassignedAtUtc` + new `receiptId`, one
  operation per key), `AddOutbox(..., forPlayerId)` validation. Done when: build green; T003/T004 goldens green unchanged; full Platform and
  Platform.Web suites green. Effort L. Depends T011, T012.
  — done: CommandRunnerCounterparty.cs and CommandContextCounterparty.cs (partials keep CommandRunner/CommandContext readable); staging
  order actor writes, counterparty writes, claim inserts, reassign replaces, receipt; receipt ClaimKeys = inserts then reassigned keys;
  Platform 1103 and Platform.Web 1242 green on both stores.
- [x] T014 Runner tests, `tests/GameServer.Platform.Tests/Commands/CounterpartyRunnerTests.cs` (in-memory; File via the env switch):
  one transaction read contains actor keys + counterparty keys + receipt in that order; counterparty write committed with actor write and
  receipt (all or nothing on a forced failure after staging); missing counterparty document → `GetCounterparty` null, `SetCounterparty`
  → 500 and nothing committed; Set outside `CounterpartyTouches` → 500; resolver runs once across `StaleRead` rounds and attempts, never on
  the fast / in-transaction / `TryReplayAsync` replays; resolver returns actor id / garbage → 500 with one Error line; null → runs without
  counterparty; receipt has no counterparty id and `SchemaVersions` / `updates` equal the actor-only run; reassign `Reassigned` / `Missing`
  / `OtherOwner`, third owner → 500, reassign + insert same key → 500, `MaxClaimMarkers` counted; `AddAnalyticsEvent(forPlayerId: other)`
  → 500; counterparty concurrently written by its own command → one re-run, final state has both changes. New golden
  `Fixtures/receipt-golden-counterparty.json` + keys (FR-009). Effort L. Depends T013.
  — done: 19 runner tests (incl. MaxClaimMarkers counted for a reassign, failure after staging commits nothing, concurrent counterparty
  deposit re-runs with resolver called once); golden receipt-golden-counterparty.json + keys; CommandReceiptGoldenTests unchanged.
- [x] T015 Kit double (FR-016): `CommandContextDouble.WithCounterparty`, `SeedCounterparty`, `WrittenCounterparty`, `ReassignedClaims`,
  `Outbox[i].PlayerId`; `CheckCommit` / `PreviewCommit` include counterparty sizes; same exception texts as the runner (shared helper).
  Done when: `tests/GameServer.Platform.Web.Tests/CommandContextDoubleCounterpartyTests.cs` mirrors T014's context rules and a parity test
  runs one handler on the double and on the host with equal writes, claims and receipt size; public allow-list updated. Effort M.
  Depends T013.
  — done: the double drives the real CommandContext so texts are the runner's by construction; 5 tests in
  CommandContextDoubleCounterpartyTests incl. host parity (receipt bytes equal, counterparty state equal, marker moved). Allow-list:
  CounterpartyView added to TestKitArchitectureTests.

Checkpoint 1: commit `feat(platform): counterparty commands, claim reassign, per-entry outbox player (028 T010-T015)`; Platform,
Platform.Web, SampleGame, Architecture green on in-memory and File.

## Phase 2 — Adapter outbox (US5; FR-060..FR-064)

- [x] T020 `src/GameServer.Platform/Outbox/AdapterOutbox.cs` (+ `AdapterOutboxBatch`), DI registration: carrier id, insert-if-absent inside
  the given transaction, rules of FR-061 (operation pattern, not a command, 1..16 entries, registered kinds, size, batch player only),
  `RelayAsync` best effort. Done when: `tests/GameServer.Platform.Tests/Outbox/AdapterOutboxTests.cs` — staged + committed → delivered
  once inline (consumer idempotent by entry id); inline relay off → sweeper delivers; transaction rolled back → nothing; attempt re-run
  and retried batch id → one carrier; each rule violation throws before any write; carrier purged with the player (purge targets
  receipts by `playerId`). Effort M. Depends phase 1.
  — done (checkpoint 2): AdapterOutbox + AdapterOutboxBatch (separate files), singleton in GameServerBuilder; carrier actorId 'adapter',
  actorType system, requestId = batchId, config version of the host; the forPlayerId rule throws at Add (earlier than StageAsync). 12
  tests in AdapterOutboxTests; purge test added to AccountPurgeTests (both stores): the carrier is anonymized with the player. Kinds =
  module projections + IOutboxConsumer kinds (IOutboxRelay unchanged).
- [x] T021 Ambiguous-commit test: `StoreFaultInjector` ambiguous-after-commit on the adapter transaction → the sweeper delivers;
  ambiguous-before-commit → nothing delivered. Done when: green in-memory and File. **[CB]** carrier is returned by
  `QueryPendingOutboxAsync` on Couchbase (receipts index) — VERIFY row V-CB32. Effort S. Depends T020.
  — done: AdapterOutboxHostTests, after-commit delivered by the sweeper, before-commit nothing; green in-memory and File. [CB] V-CB32 row: run
  in phase 8 (Couchbase gate).
- [x] T022 Architecture: `AdapterOutbox` is the only public path that writes a `receipts` document outside the runner / account writer
  (rule in `tests/GameServer.Architecture.Tests/ArchitectureTests.cs`); public allow-list entry. Done when: rule green, a deliberate
  violation in a test assembly fails it (checked once). Effort S. Depends T020.
  — done: rule Only_the_runner_the_account_writer_the_stores_and_the_adapter_outbox_write_receipts (types depending on ReceiptDocument and
  ITransactionContext); the deliberate violator DeliberateReceiptWriter stays in the architecture test assembly so the negative check runs
  every time; the namespace rule names AdapterOutbox. No public allow-list exists for Platform types (TestKit list unchanged).

Checkpoint 2: commit `feat(platform): at-least-once outbox for transaction adapters (028 T020-T022, FG-064 c)`.

## Phase 3 — Identity foundations (FR-012, FR-050..FR-053, FR-070..FR-074, FR-083, FR-084)

- [x] T030 `IdentityMapping` + `IdentityMappings.GetAsync` (FR-012) in `src/GameServer.Modules.Identity.Adapters/IdentityMappings.cs`;
  `ProviderLoginService.PlayerOf` uses it. Done when: tests read the login shape, the claim shape and a reassigned claim; missing → null;
  existing provider login tests green. Effort S.
  — done (checkpoint 3): IdentityMappings (singleton) + IdentityMapping; LinkedAtUtc = reassignedAtUtc ?? linkedAtUtc;
  ProviderLoginService reads through IdentityMappings.From (constructor unchanged); IdentityMappingsTests (Web.Tests: the adapters are not
  referenced by Platform.Tests).
- [x] T031 `ProviderCredentials.FromWire` public (FR-083), `IdentityModule` uses it. Done when: `ProviderAdapterTests` /
  `ProviderIdentityTests` cover every oneof case and the 400 cases unchanged; allow-list updated. Effort S.
  — done: Providers/ProviderCredentials.cs, IdentityModule's private ToDomain removed; ProviderCredentialsTests covers the three cases and
  the 400 cases; no identity public allow-list exists.
- [x] T032 Login anchor check (FR-050, FR-051): `AccountLoginWrite.VerifyAnchorOnUpdate`, `AccountWriter` returning path bundle-reads the
  anchor, `AggregateAnchorMovedException`; `LoginCompletion` provider path sets it, maps to `CONCURRENT_UPDATE` `reason=identity_moved`,
  metric. Done when: T003 goldens (a)(b) unchanged, (c) updated in this commit with the extra key only (fixture diff = one key);
  `tests/GameServer.Platform.Tests/Commands/AccountWriterAnchorTests.cs` — anchor moved / missing → exception, nothing staged; guest path
  never reads it. Effort M.
  — done: AccountLoginWrite.VerifyAnchorOnUpdate (init property, positional constructor unchanged); Mutate runs before the anchor check so
  a deletion or ban committed meanwhile keeps its own code; AggregateAnchorMovedException in Platform.Commands;
  LoginCompletion.CompleteAsync gains optional verifyMapping (provider login passes true). Golden (c) gains exactly
  identities/golden:golden-subject-0028; (a)(b) and all profiles unchanged. AccountWriterAnchorTests (5) + IdentityTestSeamsTests HTTP
  case (409 CONCURRENT_UPDATE reason=identity_moved).
- [x] T033 Default display name (FR-070..FR-074): `IDefaultDisplayName`, `NoDefaultDisplayName`, `TryAddSingleton`; `LoginCompletion`
  `Mutate` fill + validation + Error-once + counter. Done when: `tests/GameServer.Platform.Web.Tests/DefaultDisplayNameTests.cs` — new
  account snapshot has the name; existing empty name filled at next login; non-empty name untouched; invalid / throwing / policy-refused
  default → empty name, login OK, one Error line for two logins, counter 2; no registration → T003 goldens unchanged. Effort M.
  — done: IDefaultDisplayName / NoDefaultDisplayName (identity business), DefaultDisplayNames checker (adapters) asked at most once per
  login via Lazy; an empty string means no default (not counted); Error line once per process names the provider type only.
  DefaultDisplayNameTests 6, both stores; initializer Touches doc points to IDefaultDisplayName (FR-074).
- [x] T034 Kit seams (FR-084): IVT identity adapters → `GameServer.TestKit`; `src/GameServer.TestKit/IdentityTestSeams.cs`. Done when:
  `tests/GameServer.Platform.Web.Tests/IdentityTestSeamsTests.cs` pauses a login after the mapping read and after the profile write via the
  kit, dispose clears the seam; `AccountCreationTests.cs:172` moved to the kit API; TestKit architecture test allows the new type. Effort S.
  — done: IVT identity adapters -> GameServer.TestKit; IdentityTestSeams (one pause of each kind per host, dispose clears);
  AccountCreationTests moved to the kit API; TestKit architecture rule lists the four LoginCompletion seam accessors.
- [x] T035 Error codes + options: `LINK_NOT_CONFLICTED` 14007, `LINK_HOLDER_SUSPENDED` 14008, `LINK_HOLDER_PURGING` 14009 in
  `IdentityErrors.All`; `IdentityOptions.LinkConflict.TicketSeconds` (60..1800, default 300) and `LinkTakeOver.FormerHolder`
  (`RequestDeletion` | `Keep`) with validator; module version `0.10.0`. Done when: `ErrorCodeBandTests`, options validation tests (bad values
  → one startup line each) green. Effort S.
  — done: codes 14007-14009 (HTTP 200), FormerHolderPolicy enum in identity business LinkTakeOver.cs, IdentityOptions.LinkConflict /
  LinkTakeOver + validator lines, module 0.10.0; IdentityLinkOptionsTests (defaults + 3 bad values, one line each); ErrorCodeBandTests
  green.

Checkpoint 3: commit `feat(identity): mapping reader, login anchor check, default display name, kit seams (028 T030-T035)`.

## Phase 4 — Conflict ticket, summary, take-over (US1, US2, US3; FR-020..FR-049)

- [x] T040 Wire: `identity.proto` gains `LinkConflictRequest/Result`, `TakeOverLinkRequest/Result` and the `conflict_ticket` comment;
  `IdentityRoutes.LinkConflict` (`RouteDeclaration.Query`) and `IdentityRoutes.TakeOverLink` (`RouteDeclaration.Command`) in `All`;
  wire-contract export, WireGen fixtures, SDK `Runtime/Generated` and sample outputs regenerated (as 020 T012/T021). Done when: wire /
  route catalog tests (`WireCatalogTests`, `RouteDeclarationTests`, `WireContractExportTests`, WireGen tests) green with the regenerated
  fixtures in the commit. Effort M. Depends phase 3.
  — 4 messages + conflict_ticket comment in identity.proto; IdentityRoutes.LinkConflict is RouteDeclaration.Post (declared endpoint,
  FR-034 fallback - see T045) and TakeOverLink is RouteDeclaration.Command, both in All after Link; SDK Runtime/Generated
  (FrameworkRoutes.cs, Identity.cs) regenerated with WireGen, sample generation 0 files changed; catalog / route / export / WireGen tests
  green.
- [x] T041 `LinkConflictTickets` (FR-020): seal / open, payload fields, expiry from `IClock`, 1024-character cap. Done when:
  `tests/GameServer.Platform.Web.Tests/LinkConflictTicketTests.cs` — round trip; edited byte, other purpose, other caller, other key → null;
  expired detected with the fake clock; a ticket from instance 1 opens on instance 2 of the same deployment (shared key ring, two hosts on
  one store) and not on another environment id. Effort M. Depends T035.
  — LinkConflictTickets (internal, purpose gameserver.identity.link-conflict.v1, app name gameserver:{GameId}:{EnvironmentId}, base64url,
  expiry in the payload from IClock, 1024 cap on seal and open); LinkConflictTicketTests 3 tests green: round trip, edited / other purpose
  / other caller / other key -> null, expired, instance 2 opens and another environment does not.
- [x] T042 `identity.link` ticket (FR-021, FR-022): endpoint filter (or wrapper) adds `conflict_ticket` to the 409 details; holder profile
  missing → epoch 0; read failure → 409 without ticket + Warning. Done when: `ProviderIdentityTests` (or new `LinkConflictHttpTests`) —
  409 has `provider` + ticket; the success path and `PROVIDER_ALREADY_LINKED` unchanged; no holder id in the envelope bytes. Effort M.
  Depends T041.
  — LinkConflictTicketFilter on the identity.link endpoint (AddEndpointFilter): key remembered in HttpContext.Items by VerifyLinkAsync,
  holder read fresh, epoch 0 without profile, read failure -> 409 without ticket + Warning (FR-021); LinkConflictHttpTests 4 green, no
  holder id in the envelope bytes.
- [x] T043 `LinkTakeOverRules` (FR-042, FR-043, FR-045, FR-046) public pure decision in `src/GameServer.Modules.Identity/LinkTakeOver.cs`
  (+ `LinkTakeOverFacts`, `ILinkTakeOverRule`, policy enum). Done when: `tests/GameServer.Platform.Tests/Identity/LinkTakeOverRulesTests.cs`
  covers each rule in order (US2 1–8), both policies (earlier `Deleted` kept / `Keep` leaves it), epoch + 1, self-heal, game rule code,
  game rule returning a non-200 code → `InvalidOperationException`. Effort M. Depends T035.
  — LinkTakeOverRules.Decide public pure in LinkTakeOver.cs with LinkTakeOverFacts, ILinkTakeOverRule, FormerHolderPolicy,
  LinkClaimHolder; LinkTakeOverRulesTests 22 green (US2 order, both policies, epoch + 1, self-heal, game rule code, non-200 ->
  InvalidOperationException -> INTERNAL). Deviation: only the HTTP 200 half of 'registered HTTP 200 code' is enforced; the pure handler
  cannot see the error catalog and the runner checks the catalog for commits only (CommitRules.CheckCode), so an uncatalogued rule code
  reaches the client by name like any CommandOutcome.Reject (consumer guide says to list it in the module's ErrorCodeSet).
- [x] T044 Take-over command (FR-040, FR-041, FR-044, FR-047..FR-049): `TakeOverLinkHandler` (counterparty profile, `ReassignClaimAsync`,
  two `identity_link` events), `TakeOverCounterparty` resolver, mapper (ticket open, no credential), after hook (cache refresh of both),
  log + metric, registration in `IdentityModule.Describe`. Done when: `tests/GameServer.Platform.Web.Tests/LinkTakeOverHttpTests.cs` (fake
  provider, fake clock) — US1 3–5 (claim, both profiles, B `ACCOUNT_DELETED` with `purgeAfter` on this instance, provider login enters A,
  replay, new id → `already_linked`, self-heal), US2 1–8 each with nothing written and no receipt, policy `Keep` (B logs in by guest, no G),
  analytics: two records, own `userID`s, same `linkChangeId`, no subject, no actor id in B's record; ticket > 1024 → 400; banned caller's
  `identity` command group → guard refusal. Effort L. Depends T043, T042, phase 1.
  — TakeOverLinkHandler + TakeOverCounterparty + two identity_link events; new MapPlayerCommand overload (sync mapper with HttpContext +
  after hook). Deviations: (1) ClaimReassignment.AlreadyNewOwner added (FR-010 listed three values) so the handler tells 'already the
  caller's' from 'a third holder'; (2) the mapper runs before replay lookup so the holder id is in Items for the cache refresh - replay
  outcome unchanged; (3) metric identity_link_take_over_total results moved / already_linked only (refusals are business codes already
  counted by the runner). LinkTakeOverHttpTests green (move, replay / heal, 11 refusal cases with nothing written and no receipt, Keep,
  analytics, 1025 chars -> 400, ban guard).
- [x] T045 Summary query (FR-030..FR-034): `ILinkConflictSummaryProvider`, `LinkConflictHolder`, `LinkConflictReader`, query registration
  (or declared endpoint per FR-034 `[VERIFY]`), startup check of `Reads`, 4 KiB cap. Done when: `LinkConflictQueryTests` — every FR-031 branch,
  fresh ticket with current epoch, summary bytes from a test provider reading a hidden + a visible aggregate of B pending deletion, no
  provider → empty bytes, provider throws / oversize → 500 once-logged, unknown read id → startup line, no receipt written, no holder id /
  name / ban in the response. Effort M. Depends T041.
  — [VERIFY] FR-034 result: refused as a 020 query (query context answers Unavailable for a player pending deletion and
  QueryRouteValidator needs a registered query), fallback taken: declared Post endpoint mapped with MapDeclared().AsPlayerEndpoint()
  answering a QueryResponse, no receipt. LinkConflictReader + ILinkConflictSummaryProvider + LinkConflictHolder + startup check + 4 KiB
  cap; other player's aggregates go through OtherPlayerStates (027 client-state filter, hidden members stripped; a server-only aggregate
  is passed whole as an explicit game opt-in). LinkConflictQueryTests 8 green.
- [x] T046 Race tests (US3; FR-045, FR-050..FR-053), `tests/GameServer.Platform.Web.Tests/LinkTakeOverRaceTests.cs` with `IdentityTestSeams`
  and a commit gate (store fault injector / recording store hook): B login paused after mapping read + take-over commits → `ACCOUNT_DELETED`
  (RequestDeletion) / `CONCURRENT_UPDATE identity_moved` (Keep), B never regains G; B login commits during take-over → `changed`; A1 / A2
  same ticket in parallel → one move, loser not deleted; same request id twice in parallel → one move, one receipt; purge begin vs
  take-over and GM ban vs take-over serialize; ambiguous commit → SDK-style resend same id → replay or run, never `IDENTITY_PROOF_INVALID`;
  later real purge job of B keeps A's claim (FG-047 h). Done when: green in-memory and File, 20 consecutive runs without a flake (loop
  recorded). **[CB]** login ↔ take-over write conflict and parallel take-overs on Couchbase — VERIFY rows V-CB30, V-CB31. Effort L. Depends T044.
  — LinkTakeOverRaceTests 10 green with IdentityTestSeams + CountingStore.BeforeNextCommit commit gate; loop: the race / HTTP / query /
  conflict / ticket classes (42 tests) 20 consecutive runs in-memory and 20 on File, 0 failures. [CB] V-CB30 / V-CB31 run in phase 8
  (T081).
- [x] T047 Kit test of the take-over handler with the double (counterparty seeded, claim seeded with `playerId`), as module-authoring
  example. Done when: green; listed in the consumer guide snippet. Effort S. Depends T044, T015.
  — LinkTakeOverKitTests 2 green (CommandContextDouble: counterparty + claim seeded, written state of both players, ReassignedClaims,
  per-player outbox, CheckCommit); consumer guide snippet in T072.

Checkpoint 4: commit `feat(identity): link conflict ticket, summary query and identity.take_over_link (028 T040-T047, FG-047)`.

## Phase 5 — Errors and Unity SDK (US7; FR-080..FR-085) — T050–T052 may run in parallel with phase 4

- [x] T050 Core `ErrorDetails` constants and `GameServerException.RetryWithNewRequestId`; `ExceptionMiddleware` merges `retry=new_request`;
  identity sets it on `IDENTITY_PROOF_INVALID` of link and provider login. Done when: `ErrorContractTests` / `ExceptionMiddlewareTests` —
  details merged with existing ones, absent otherwise; command responses unchanged; identity tests assert the detail. Effort S.
  — Core ErrorDetails (subject/target, retry/new_request) + GameServerException.RetryWithNewRequestId; ExceptionMiddleware merges
  retry=new_request into the exception's details (absent otherwise; command responses untouched); identity rethrows IDENTITY_PROOF_INVALID
  of identity.link and provider login with the flag (ProofFailures). ExceptionMiddlewareTests + ProviderIdentityTests assert it;
  PROVIDER_UNAVAILABLE has no retry detail.
- [x] T051 SDK rules (FR-080, FR-082): `Notify` early return on `subject=target`; `GameServerError.RetryWithNewRequest`; retry loop never
  resends it; `IsFinalAnswer` true for it. Done when: `tests/GameServer.Client.Tests` — `ACCOUNT_DELETED` + `subject=target` on a command
  route keeps the session and raises nothing; same without the detail clears as before; `retry=new_request` after a `COMMIT_UNKNOWN_RETRY`
  attempt → no resend, pending entry removed; old behaviour for every other code unchanged. Effort M.
  — SDK: Notify returns false first on subject=target (no session clear, no event, every route); GameServerError.RetryWithNewRequest; the
  retry loop never resends it (even a retryable code); IsFinalAnswer true for it even after an earlier attempt that may have committed
  (EarlierAttemptMayHaveCommitted stays true on the error). ErrorDetailsClientTests 8 green; old behaviour pinned by the existing pending
  / client tests.
- [x] T052 SDK pins and package hygiene: `SdkPublicApiTests` updated for every new member, `.meta` files (`UnityPackageMetaTests`), C# 9 /
  netstandard2.1 build of the package sources. Done when: those tests green. Effort S. Depends T051 (and T053 for the final pin).
  — SdkPublicApiTests: baseline untouched (no removal), new test The_slice_028_additions_are_public pins the 11 added members line by
  line; LinkConflicts.cs.meta added (UnityPackageMetaTests green); package sources build as C# 9 / netstandard2.1 (sdk/GameServer.Client,
  0 warnings).
- [x] T053 SDK API (FR-085): `GetLinkConflictAsync`, `TakeOverLinkAsync`, `LinkConflicts.TicketOf`, three code constants with the
  committed / retryable notes of `ErrorCodes`. Done when: `ProviderClientTests` — conflict → ticket → summary → take-over against the test
  host; take-over resent after a dropped response replays; pins updated. Effort M. Depends T040, T044, T045.
  — GetLinkConflictAsync -> QueryResult<LinkConflictResult> (deviation: QueryResult wrapper so business codes reach the game, as
  SendQueryAsync), TakeOverLinkAsync(ticket, requestId?, ct) -> CommandResult<TakeOverLinkResult>, LinkConflicts.TicketOf / TicketDetail,
  ErrorCodes.LinkNotConflicted / LinkHolderSuspended / LinkHolderPurging (business, not committed). ProviderClientTests: conflict ->
  ticket -> summary -> take-over against the test host, first answer dropped -> resend with the same X-Request-Id replays.

Checkpoint 5: commit `feat(sdk): link conflict and take-over calls, subject/retry details (028 T050-T053)`.

## Phase 6 — Sample game (FR-090, SC-002)

- [x] T060 `samples/SampleGame`: `SampleLinkConflictSummary` (wallet + progression → `SampleLinkSummary` proto message), `SampleDefaultDisplayName`
  (`HERO_` + 6 digits), registrations; `SampleHost` appsettings show both identity options commented. Done when: host starts in every flavor;
  wire export regenerated. Effort S. Depends phase 4.
  — SampleLinkConflictSummary (SampleGame.Adapters; Reads progression + wallet -> samplegame.v1.SampleLinkSummary {level, stage, gold,
  gem}; SampleGame.Adapters now references the identity adapters) and SampleDefaultDisplayName (HERO_ + 6 digits of SHA-256) registered in
  SampleGameModule.ConfigureServices; appsettings.json shows Identity:LinkConflict:TicketSeconds and Identity:LinkTakeOver:FormerHolder
  commented with their defaults; KestrelDemo Generated/SampleGame.cs regenerated (WireGen); host flavor tests green.
- [x] T061 `tests/SampleGame.Tests/LinkTakeOverSampleTests.cs`: HTTP flow with the test provider — guest A, guest B linked to G, A links G
  → 409 ticket → summary shows B's gems / level → take-over → provider login with G enters A; new accounts get `HERO_…` names. Done when:
  green in-memory and File (SC-002). Effort M. Depends T060.
  — LinkTakeOverSampleTests 2 green in-memory and File: B links G, gems + battle win, A's link -> 409 ticket -> summary = B's level /
  stage / gold / gem -> take-over OK -> provider login with G enters A; a new account's name is HERO_dddddd. Full SampleGame 632, Web
  1306, Client 412, Gm 353 green with the default name on every FullGame host.
- [x] T062 KestrelDemo / client demo (if it scripts identity flows) gains the conflict path; else a note in the sample PCR. Done when:
  `docs/pcr/sample-game.md` lists the new hooks and test. Effort S. Depends T061.
  — KestrelDemo scripts no identity flow (no LinkProviderAsync): unchanged; docs/pcr/sample-game.md gains the slice 028 section (hooks,
  appsettings, test, SDK flow in ProviderClientTests).

Checkpoint 6: commit `feat(sample): link take-over and default display name in the sample game (028 T060-T062)`.

## Phase 7 — Docs (FR-053, FR-064, FR-091)

- [x] T070 PCR identity (`docs/pcr/identity.md`): new section "Chuyển liên kết (slice 028)" — flow, ticket, query, command, codes
  14007-14009 with details, policy, analytics `identity_link`, races and the invariant "a move always writes the former holder's profile",
  purge contract (FG-047 h), login `identity_moved`, default display name, `retry=new_request` on proof errors; endpoint table rows. Done
  when: every FR-0xx of identity is cited in the section; no game name. Effort M.
  — docs/pcr/identity.md: endpoint rows for link-conflict and link-take-over + section 'Chuyển liên kết (slice 028)' (ticket, summary as
  declared endpoint with the FR-034 result, take-over table, codes 14007-14009, policy, game rule, identity_link, races and the invariant,
  purge contract, identity_moved, default display name, retry=new_request); cites FR-020..022, 030..034, 040..053, 070..074, 081..082; no
  game name.
- [x] T071 PCR platform + module-authoring: counterparty (rules, receipt contents, limiter / guards not applied), `ReassignClaimAsync`,
  per-entry outbox player, `AdapterOutbox`, `subject` / `retry` details, constitution principle I note (counterparty touches count in the
  4). Done when: sections link each other; module-authoring has the kit example of T047. Effort M.
  — docs/pcr/platform.md: §27 gains the 028 actorId rule (FR-015, 028/BC-7) and new §28 (counterparty, reassign incl. AlreadyNewOwner,
  per-entry outbox player, AdapterOutbox, subject / retry details, breaking BC-3/5/7; constitution principle I note: counterparty touches
  count in the 4); docs/guides/module-authoring.md §3.2 with the T047 kit example; sections link each other.
- [x] T072 Consumer guide (`docs/guides/consumer-guide.md`): "Google account conflict (USE LOCAL / USE CLOUD)" end to end for a game (server
  hooks, client calls, retry contract), "Default display name", "Durable analytics outside a command"; analytics guide event
  `identity_link`. Done when: snippets compile against the sample (copied from it). Effort M.
  — docs/guides/consumer-guide.md §18.3 (no actorId on another player's record) and new §21 (flow USE LOCAL / USE CLOUD, server hooks
  copied from the sample, client calls + retry contract, AdapterOutbox, counterparty pointer, default display name copied from the
  sample); analytics guide: actorId row, identity_link v1, durable analytics outside a command (FR-064).
- [x] T073 PCR unity-sdk: new calls, codes, `subject=target`, `RetryWithNewRequest` and pending-store rule. Done when: table rows for every
  new SDK member pinned in T052. Effort S.
  — docs/pcr/unity-sdk.md section 'Chuyển liên kết danh tính và details lỗi': one row per member pinned in T052 (QueryResult wrapper
  noted), subject=target and retry=new_request rules, pending-store rule, old-SDK note, tests.
- [x] T074 PCR iap: FG-041 closed as support procedure (`granted_to`, GM `economy.adjust`), building blocks named (D-L). Done when: section
  present, `v0.8.0` "planned with K" note superseded. Effort S.
  — docs/pcr/iap.md: 'slice K' note replaced; new 'FG-041: quy trình support' (granted_to, GM extref_claims, economy.adjust grant with
  audit, refunds in the store console) and the 028 building blocks of a future iap.transfer (D-L).

Checkpoint 7: commit `docs(identity): take-over, counterparty, adapter outbox, default name (028 T070-T074)`.

## Phase 8 — Release and verify

- [x] T080 Full verification: `--no-incremental` Release build 0 warnings; full suite in-memory and File; T003/T004 goldens unchanged
  except the intended T032 key; totals vs T002 recorded. Done when: numbers under the task. Effort S.
  — At 620c7ba (improve-r3 401c716 merged): --no-incremental Release build 0 warnings / 0 errors. Full suite 4445 tests: in-memory 4283
  passed / 162 skipped / 0 failed; File 4283 / 162 / 0 (T002: 4250, 4088 / 162; +195 tests, same skips). Goldens green in both runs:
  CommandReceiptGoldenTests, IapReceiptGoldenTests, LoginGoldenTests (a)/(b) unchanged, (c) differs only by the T032 anchor key read.
- [x] T081 **[CB]** Couchbase VERIFY rows: V-CB30 login ↔ take-over write conflict on B's profile (T046 scenario 1 on Couchbase), V-CB31 parallel
  take-overs, V-CB32 adapter carrier picked by the sweeper, V-CB33 take-over transaction (4 documents) commit + replay, V-CB34 provider returning login
  with the anchor key in one bundle read. Done when: each row PASS with date, or listed for the round gate. Effort M.
  — 2026-12-06, local EE 7.6.13, serial: CouchbaseLinkTakeOverTests 8/8 pass (V-CB30..V-CB34); full project 205 tests, 198 passed / 5
  skipped / 2 failed — SampleHostFlavorTests Dev + Beta (key ring master key k1, pre-existing: same failure on improve-r3 e9a6654 with the
  class alone; release-notes Known limitations)
- [x] T082 zh-pvp checklist re-read (read only) at the game's then-current commit: every file:line of spec "zh-pvp upgrade items" still
  exists as written, corrections applied to `release-notes-draft.md`. Done when: commit sha of the game recorded. Effort S.
  — Game HEAD ba381cc (unchanged since the spec), read with git show only. Every cited file exists. Corrections applied in
  release-notes-draft.md: item 1 route mappings GameModule.cs:181-184 (spec :178-180); item 2 route declarations ZhPvpRoutes.cs:90-94,
  templates :40-41, All list :123; item 5 proto :273-306 (section comment :270); item 9 LoginPause :284-311 (spec :286-310). Confirmed as
  written: markers LinkTakeOverWriter :23 / :220, CloudSummaryReader :19 and :56-62, AccountLinkMapping :21, GameModule DI :134-136,
  AccountLinkHandlers :14 / :50, GameModuleDefinition :64-65, GameErrors :111-125 / :213-215, PersonaInitHandler :34-44 marker :41,
  GhostOwnerIdentity :21, docs/pcr/game.md lines, docs/KNOWN_LIMITATIONS.md:111 (empty-name row), FRICTION_LOG FG-047 :849, FG-054 :947,
  FG-064 :1059.
- [x] T083 `specs/028-identity/release-notes-draft.md` in the format of `specs/024-iap-grant-resolver/release-notes-draft.md`: header
  (status, fixed FG-047 a/b/d/e/f/g/h/i/j/k, FG-064 c, FG-054, FG-041 closed by D-L), "Unchanged", "Implementation" (commits per phase),
  sections per feature, "Breaking changes" (028/BC-1..6 with migration), "zh-pvp migration checklist — after the `v0.8.1` tag" (spec items
  1–13), "Decisions taken without the owner ([DEFAULT])", "Verification" (totals, VERIFY table V-CB30–V-CB34), "Known limitations and follow-ups"
  (counterparty not leased, B's pending giver event after purge, FG-041 future slice). Done when: file complete; every BC and default of
  the spec appears once. Effort M. Depends T080–T082.
  — specs/028-identity/release-notes-draft.md (027 format; BC-1..BC-7, zh-pvp items 1-13 re-read at ba381cc, VERIFY table, Known
  limitations)
- [x] T084 Round bookkeeping: `AgentMemories/features/improve-r3/00_summary.md` slice map row 028 → done with commits; input for the round
  note `docs/releases/v0.8.1.md` (combined checklist) handed to the round-close task. Done when: summary updated. Effort S.
  — 00_summary.md row 028 (code done, awaiting review); v0.8.1.md 028 section proposed in the draft's hand-off (not edited here)

## Dependency summary

Phase 0 → 1 → 2 → 3 → 4 → 6 → 7 → 8. Phase 5: T050–T052 in parallel with phase 4 (Core errors, middleware, SDK rules only); T053 after
T040/T044/T045. Inside phase 4: T040 → T041 → {T042, T043, T045} → T044 → {T046, T047}.

## Acceptance test map

| Story / scenario | Tests |
| --- | --- |
| US1 1–6 | T042, T044, T045, T046 (ambiguous), T053, T061 |
| US2 1–8 | T043 (pure order), T044 (HTTP, nothing written) |
| US3 1–6 | T046 (+ [CB] T081 V-CB30, V-CB31) |
| US4 1–6 | T014, T015, T012, T047 |
| US5 | T020, T021 (+ [CB] V-CB32) |
| US6 1–4 | T033, T003 golden |
| US7 1–4 | T051, T050, T031, T034 |
| SC-001 | T003, T004, T080 |

## Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| Counterparty plumbing changes receipts or read keys of existing commands | high | goldens pinned before (T003/T004), separate loaded dictionary, receipt never stores counterparty data (FR-006) |
| Login ↔ take-over race leaves G in B's profile under policy `Keep` | high | FR-050 anchor check + invariant "move writes B's profile"; race tests T046 in-memory, File and Couchbase (V-CB30) |
| Couchbase reads not conflict-detected → a race visible only on Couchbase | high | serialization relies on a write-write conflict on B's profile, not on reads; [CB] V-CB30/V-CB31 at the gate |
| 025 envelope puts A's id (actor) in B's analytics record | med | FR-015 + T012 assertion; T001 reads 025's final envelope |
| Conflict ticket replay / theft | med | bound to caller id + key + holder epoch, 5 min TTL, authenticated encryption; take-over still needs A's bearer session |
| Summary needs B's data while B is pending deletion (query pipeline refuses unavailable players) | med | dedicated reader (FR-033/034) with the declared-endpoint fallback `[VERIFY]` at T045 |
| SDK behaviour change on `retry=new_request` drops a pending command that a replay could still answer | low | the mapper verifies the proof before the replay check, so an earlier committed attempt is possible: `EarlierAttemptMayHaveCommitted` stays true and the docs tell games to refresh state before reporting failure (review r1 m3); documented in PCR unity-sdk |
| Default display name repairs old accounts at login and changes snapshots unexpectedly | low | opt-in registration; zh-pvp upgrade item 7 covers `persona.init`'s legacy-name rule |
| Adapter outbox misused as a receipt writer | low | architecture rule T022, carrier has no aggregates and an id namespace of its own |
| Flaky race tests on the full parallel run | med | commit gates instead of delays, 20-run loop in T046, File run separate |

## Review r1 (tech-lead, CONDITIONAL → fixed 2026-12-06)

| Finding | Fix | Commit |
| --- | --- | --- |
| M1 security: the ticket chain never expired (each summary re-sealed a new expiry) | `LinkConflictTickets.Refresh` keeps `ExpiresAtUtc`, only the holder epoch is re-bound; purpose `gameserver.identity.link-conflict.v2`; FR-020/FR-032, D-C, proto, SDK doc, guide §21.1, PCR identity / unity-sdk; tests: summary polls near expiry do not extend it, the expired chain answers `expired` on summary and take-over | `f203417` |
| M2 phase 8 uncommitted | draft, `CouchbaseLinkTakeOverTests`, csproj link, T080–T084 committed; placeholders replaced (Couchbase full run below) | `b690b5f` |
| m1 `subject=target` had no producer | `GameServerException.AboutTarget` → `ExceptionMiddleware.DetailsOf` merges `subject=target` (with `retry` when both); test `A_failure_about_the_target_player_merges_subject_target_into_its_details`. The framework sets it nowhere: the take-over's holder codes are HTTP 200 business answers; guide §21.3 tells games how to mark their own errors | `d360064` |
| m2 no audit trail of the former holder | SEC-14 (`CommitRules.CheckAudit`) allows audit in GM commands only and the take-over is a Player command: documented gap + lasting trail in PCR identity, Known limitations | `5ae8579` |
| m3 `retry=new_request` wording | "this attempt committed nothing"; guide / SDK docs: refresh state before reporting failure when `EarlierAttemptMayHaveCommitted`; risk row corrected | `f97065e` |
| m4 BC-5 incomplete | `LoginCompletion` constructor (`DefaultDisplayNames`) and `CompleteAsync(..., verifyMapping)` in spec BC-5, PCR platform, draft | `2b26455` |
| m5 unfiltered `GetCounterparty` | module-authoring §3.2, consumer guide §21.5, PCR platform §28: never return it to the actor; filter like `OtherPlayerStates` | `03f99d6` |
| m6 purged holder id in pending receipts | not cheap: the purge finds receipts by their own `playerId`; finding other players' receipts by entry needs a new index → Known limitation (PCR platform §28, draft) | `e5c3679` |
| m7 adapter batch player not validated | `CounterpartyIds.IsPlayerId` in the `AdapterOutboxBatch` constructor → `ArgumentException`; Theory test (64 chars OK, 65 / space / `/` / `:` / non-ASCII throw); PCR platform | `2efe92a` |
| nits | lazy counterparty dictionaries, no `Concat` iterators in the runner and `ReceiptClaimKeys` without a counterparty. Allocation probe (`NoSplitAllocationTests`, `GAMESERVER_PERF=1`, 3 runs): improve-r3 `e9a6654` 22 416 B/command, 028 before 22 737, after 22 464–22 472 (+≈50 B: three context fields, one closure field and one state-machine field are wider; no new object). zh-pvp item 2 → `GameModuleDefinition.cs:63-65`. Double mapping read on a provider's first login left as is (noted in the draft) | `0d31350` |
| merge | improve-r3 @ `e9a6654` merged | `9fda4d9` |

Verification after review r1 (at `9fda4d9`): Release build `--no-incremental` 0 warnings / 0 errors; full suite **4 459 tests: in-memory 4 289 passed / 170 skipped / 0 failed**; **File 4 289 / 170 / 0** (+14 tests since T080: 8 Couchbase-only, skipped here, and 6 review tests). Couchbase:
`CouchbaseLinkTakeOverTests` (V-CB30..V-CB34) 8 / 8 pass (2026-12-06, 170 s, after the merge); the full Couchbase project was not re-run (its one run, before review r1, is in the VERIFY table).
