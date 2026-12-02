# Implementation Plan: 019 storage-footprint

**Branch**: `019-storage-footprint` | **Spec**: `spec.md` | **Research**: `research.md`

## Technical context

.NET 10, C# (repo `Directory.Build.props`), Couchbase .NET SDK + transactions, in-memory/File store, xUnit v3 + Shouldly,
TestKit (no test-framework dependency). Build `"$HOME/.dotnet10/dotnet.exe" build GameServer.slnx -c Release`; tests
`test --solution GameServer.slnx -c Release --no-build` with Couchbase env (resume `p05-speckit/00_summary.md` §Environment).

## Work streams (files)

### A — Receipts (US1) + ledger (US2)

- `src/GameServer.Platform/GameServerOptions.cs` — `CommandSettings.ReceiptRetentionHours` (default `ReplayWindowHours + 1`,
  validated ≥ window); cross rule uses unpadded base64url length.
- `src/GameServer.Platform/Commands/ReceiptDocument.cs` — `[JsonIgnore]` on `CommittedAt`; `GameId`/`EnvironmentId`
  optional and not written; `CorrelationId` written only when ≠ `RequestId` (read: missing ⇒ `RequestId`); outbox and relay
  fields nullable/omitted; serializer options with `WhenWritingNull` for receipts.
- `ReceiptBuilder.cs` — base64url result, `OutboxPending = true` always; replay decode accepts both alphabets
  (`ReceiptResults.Decode`).
- `ITransactionalDocumentStore.MarkOutboxRelayedAsync(key, expiresAt, ct)` — Couchbase: MutateIn remove `outbox`,
  `outboxPending`, `outboxAttempts`, `outboxNextAttemptAtUtc`, `outboxDeadLetter` (+ legacy `gameId`, `environmentId`,
  `committedAt`) with `Expiry`; in-memory: same on the JSON + entry expiry. Pending query keeps working (`outboxPending = true`).
- `OutboxRelay` — compute expiry from `CommittedAtUtc` + retention; zero-entry receipts finish immediately.
- `CommitRules.CheckReceiptSize` / TestKit `CommandContextDouble.CheckCommit`, `AccountCreationCheck` — new shape.
- Economy: `EconomyAnalytics.Ledger` event type, `EconomyOperations.Apply` → `AddAnalyticsEvent`; remove `LedgerKind`
  projection, `ledger` CollectionSpec + index, purge treatment (`EconomyModuleDefinition`, `ModuleRegistryDeletion`,
  `PurgeTargets`); `LegacyLedgerOutboxConsumer` (kind `ledger` → analytics); startup fault FR-012 (economy module adapter
  startup check reading `AnalyticsActivation`); `AdjustResourceHandler` audit before/after; `Audit.cs` doc.
- Provisioning: report existing `ledger` as unused (`CouchbaseProvisioner`).
- GM: receipt route summaries/descriptions (FR-007); `GmReceiptSummary` tolerant of the slim shape.

### B — Sessions (US5) — independent files

- `src/GameServer.Modules.Identity.Adapters/SessionService.cs` — token `{playerId}.{secret}`, key = player id, upsert,
  `tokenHash`, validate returns `Replaced` vs missing; `RemoveAsync` only on hash match.
- `PlayerBearerAuthenticationHandler.cs` — `SESSION_REPLACED` for hash mismatch (metric), old format ⇒ `UNAUTHENTICATED`.
- Logout endpoint (`IdentityModule.cs`) — pass token hash.
- IKeyValueStore needs an upsert-with-expiry (check existing API; add `UpsertAsync` to in-memory/Couchbase if missing).
- Session cache: entry keyed by token hash, value carries the session doc.

### C — Envelope (US3) + compact state (US4)

- `AggregateDocumentSerializer.BuildDocument` — `schemaVersion`, `rev`, `updatedAtUtc`, `state`; drop `CreatedAtUtc` from
  `LoadedAggregate` and callers (`CommandContext`, account writer, TestKit `CommandContextDouble`).
- `PlayerAggregateDescriptor` — `StateFormat` (`Standard`, `Compact`); `GameServerJson.CompactStorage` options
  (`WhenWritingDefault`, `UnixMillisecondsDateTimeOffsetConverter` writing ms, reading number or ISO; same for
  `DateTimeOffset?`); `SerializeState`/`DeserializeState` choose by descriptor; canonical compare uses the same format.
- Startup check: compact aggregate with a `required` member ⇒ fault.
- TestKit `StorageConformance.Check<TState>(descriptor?)` returning violations (like `WireConformance`).

### D — Measurement + docs (US6)

- `tests/GameServer.Platform.Couchbase.Tests/StorageFootprintMeasurement.cs` (or the closest Couchbase test project);
  numbers in `research.md` §R7 results.
- Docs: `docs/pcr/platform.md`, `identity.md`, `economy.md`, `docs/guides/consumer-guide.md`, analytics/deletion guide,
  `docs/html/*` pages that mention ledger/receipt/session shape, `specs/019-storage-footprint/release-notes-draft.md`.

## Order

A and B in parallel (disjoint files), then C (touches serializer + kit used by A's tests), then D, then review.

## Constitution / round rules

Proto changes additive only (none planned). Error codes: no new code (FR-012 is a startup fault). One aggregated startup
report. TestKit has no unit-test-framework dependency. Commits conventional, no Claude signature lines (owner rule).
