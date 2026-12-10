using System.Diagnostics;
using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Commands;

/// <summary>
/// Runs every state-changing command in exactly one transaction: bundle-read the aggregates and the receipt,
/// run the handler, write changed aggregates + claim markers + receipt, commit; replay committed receipts
/// (DAT-04, DAT-09, DAT-11, CMD-01..07). This is the only writer of <c>pa_*</c> and <c>receipts</c>.
/// </summary>
public sealed partial class CommandRunner(
    ModuleRegistry registry,
    ITransactionalDocumentStore store,
    AggregateDocumentSerializer serializer,
    IGameConfig config,
    IClock clock,
    GameServerOptions options,
    PerPlayerCommandLimiter limiter,
    IOutboxRelay relay,
    ReceiptFinisher finisher,
    PlatformMetrics metrics,
    IEnumerable<ICommandGuard> guards,
    IServiceProvider services,
    ILoggerFactory loggers) : ICommandRunner
{
    /// <summary>Log category of the output-limit line (errors-and-report-lines §2).</summary>
    internal const string LogCategory = "GameServer.Commands";

    private readonly ILogger _logger = loggers.CreateLogger<CommandRunner>();
    private readonly ILogger _commandLog = loggers.CreateLogger(LogCategory);

    public async Task<CommandExecution> ExecuteAsync(CommandInvocation invocation, CancellationToken requestAborted)
    {
        try
        {
            var execution = await ExecuteCoreAsync(invocation, requestAborted);
            metrics.CommandCompleted(invocation.Operation, execution.Code.Name, execution.Replayed);
            return execution;
        }
        catch (GameServerException ex)
        {
            metrics.CommandCompleted(invocation.Operation, ex.Code.Name, replayed: false);
            throw;
        }
        catch (TransientStoreException)
        {
            // A read outside the transaction the store did not answer (the replay read of the receipt): the client gets the
            // retryable REQUEST_TIMEOUT from the error middleware, and the command is counted under the same code.
            metrics.CommandCompleted(invocation.Operation, CoreErrorCodes.RequestTimeout.Name, replayed: false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            metrics.CommandCompleted(invocation.Operation, CoreErrorCodes.Internal.Name, replayed: false);
            throw;
        }
    }

    private async Task<CommandExecution> ExecuteCoreAsync(CommandInvocation invocation, CancellationToken requestAborted)
    {
        var registration = registry.GetCommand(invocation.Operation);
        var descriptor = registration.Descriptor;
        var actor = invocation.Actor;

        // The profile decision first: outside development a Dev command is FORBIDDEN whatever else is wrong with it (FG-010).
        EnsureActorAllowed(descriptor, actor);
        var playerId = actor.PlayerId
            ?? throw new GameServerException(CoreErrorCodes.BadRequest, "Command has no target player.");

        using var activity = PlatformMetrics.ActivitySource.StartActivity("command " + descriptor.Operation);
        activity?.SetTag("gs.operation", descriptor.Operation);
        activity?.SetTag("gs.request_id", invocation.RequestId);
        activity?.SetTag("gs.player_id", playerId);

        using var lease = await limiter.AcquireAsync(playerId, requestAborted);

        var receiptId = ReceiptIds.Compute(actor.ActorId, playerId, descriptor.Operation, invocation.RequestId);
        var receiptKey = ReceiptDocument.KeyFor(receiptId);

        // Slice 024 FR-003: an unscoped command runs on its registration's descriptor (same instance); a scoped one gets its effective
        // descriptor once per execution, at the first round past the replay check and the guards, reused by every later round and attempt.
        var effective = registration.ScopeResolverType is null ? descriptor : null;

        // Slice 028 FR-003: the counterparty is resolved at the same place and as rarely as the scope (never on a replay path).
        var counterparty = registration.CounterpartyResolverType is null ? ResolvedCounterparty.None : null;
        for (var round = 1; ; round++)
        {
            // Fast replay path outside the transaction (Read Committed is valid here, DAT-09).
            var existing = await store.GetAsync(receiptKey, requestAborted);
            if (existing is not null)
            {
                var committed = ReceiptDocument.FromStored(existing);
                if (IsInReplayWindow(committed, clock.UtcNow))
                {
                    return await ReplayAsync(committed, invocation, requestAborted);
                }
            }

            requestAborted.ThrowIfCancellationRequested();

            // Guards (e.g. command-scope bans) apply to new executions only; a committed retry still replays (CMD-04).
            foreach (var guard in guards)
            {
                if (await guard.CheckAsync(actor, descriptor, requestAborted) is { } rejection)
                {
                    throw new GameServerException(rejection, $"Command {descriptor.Operation} rejected by {guard.GetType().Name}.");
                }
            }

            effective ??= ResolveScope(registration, invocation);
            counterparty ??= ResolveCounterparty(registration, invocation, playerId);
            try
            {
                return await ExecuteTransactionAsync(registration, effective, invocation, playerId, counterparty.PlayerId, receiptId, receiptKey, requestAborted);
            }
            catch (Exception ex) when (ex is DocumentExistsException or StaleReadException)
            {
                // Another instance committed the same receipt/claim between our read and insert (Couchbase reports
                // "document exists" instead of retrying), or a document changed after the bundle read.
                // Re-run: the receipt check above replays a committed duplicate.
                if (round >= MaxInsertRaceRounds)
                {
                    throw new GameServerException(CoreErrorCodes.ConcurrentUpdate, $"Write race for {descriptor.Operation}.", ex) { RetryAfterMs = 200 };
                }
            }
        }
    }

    private const int MaxInsertRaceRounds = 3;

    /// <summary>The probes of a read set without split targets to probe (slice 026 FR-020).</summary>
    private static readonly IReadOnlyDictionary<string, bool> NoProbes = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>
    /// The effective descriptor of a scoped command for this execution (slice 024 FR-003, FR-004): the scope resolver is created from DI
    /// and called with the request and the game config, outside any transaction. A scope outside the bound is a module bug: one Error
    /// line here and <c>INTERNAL</c> marked as reported (the error middleware adds no second line), before anything is read or written.
    /// An exception of the resolver propagates (a <see cref="GameServerException"/> is answered as is, any other is <c>INTERNAL</c>).
    /// </summary>
    private GameServer.Commands.CommandDescriptor ResolveScope(GameServer.Commands.CommandRegistration registration, CommandInvocation invocation)
    {
        var resolverType = registration.ScopeResolverType!;
        var resolver = ActivatorUtilities.CreateInstance(services, resolverType);
        var scope = registration.ResolveScope(resolver, invocation.Request, config);
        if (CommandScopes.TryApply(registration.Descriptor, scope, out var problem) is { } effective)
        {
            return effective;
        }

        var operation = registration.Descriptor.Operation;
        _commandLog.LogError(CommandScopes.LineTemplate, operation, resolverType.FullName, problem);
        throw ReportedFailure.Mark(new GameServerException(CoreErrorCodes.Internal, CommandScopes.Violation(operation, resolverType, problem!)));
    }

    public async Task<CommandExecution?> TryReplayAsync(string operation, ActorContext actor, string requestId, string bodyHash, CancellationToken requestAborted)
    {
        string playerId;
        try
        {
            var descriptor = registry.GetCommand(operation).Descriptor;
            EnsureActorAllowed(descriptor, actor);
            playerId = actor.PlayerId
                ?? throw new GameServerException(CoreErrorCodes.BadRequest, "Command has no target player.");
        }
        catch (GameServerException ex)
        {
            // Counted like a refusal on the execute path (FR-005): the caller does not run ExecuteAsync after it.
            metrics.CommandCompleted(operation, ex.Code.Name, replayed: false);
            throw;
        }

        var receiptId = ReceiptIds.Compute(actor.ActorId, playerId, operation, requestId);
        var existing = await store.GetAsync(ReceiptDocument.KeyFor(receiptId), requestAborted);
        if (existing is null)
        {
            return null;
        }

        var committed = ReceiptDocument.FromStored(existing);
        if (!IsInReplayWindow(committed, clock.UtcNow))
        {
            return null;
        }

        var execution = await ReplayAsync(committed, bodyHash, requestId, requestAborted);
        metrics.CommandCompleted(operation, execution.Code.Name, replayed: true);
        return execution;
    }

    /// <summary>
    /// Defense in depth behind endpoint metadata (SEC-07, SEC-08): Player commands run for players only, GM commands
    /// for GM actors holding the command's permission; Dev commands only where the Dev profile is allowed
    /// (<see cref="GameServerOptions.AllowsDevProfile"/>: Development/Test, Staging with the switch; OPS-09, FG-010, FG-039), for any actor there. Runs before the limiter,
    /// the receipt read, the guards and the transaction, so a refused command reads and writes nothing.
    /// </summary>
    private void EnsureActorAllowed(GameServer.Commands.CommandDescriptor descriptor, ActorContext actor)
    {
        var allowed = descriptor.Profile switch
        {
            SecurityProfile.Player => actor.ActorType == ActorType.Player,
            SecurityProfile.Gm => actor.ActorType == ActorType.Gm && descriptor.Permission is not null && actor.HasPermission(descriptor.Permission),
            SecurityProfile.Dev => options.AllowsDevProfile,
            _ => false,
        };
        if (allowed)
        {
            return;
        }

        throw new GameServerException(
            CoreErrorCodes.Forbidden,
            descriptor.Profile == SecurityProfile.Dev
                ? $"Dev command '{descriptor.Operation}' refused in deployment environment '{options.DeploymentEnvironment}' (environment id '{options.EnvironmentId}')."
                : $"Actor {actor.ActorType} may not run {descriptor.Operation} ({descriptor.Profile}).");
    }

    /// <param name="descriptor">
    /// The effective descriptor (slice 024 FR-006): the registration's own for an unscoped command, the request's scope otherwise. It drives
    /// the keys read, the context, the commit, the audit rule and the receipt.
    /// </param>
    private async Task<CommandExecution> ExecuteTransactionAsync(
        GameServer.Commands.CommandRegistration registration,
        GameServer.Commands.CommandDescriptor descriptor,
        CommandInvocation invocation,
        string playerId,
        string? counterpartyId,
        string receiptId,
        DocumentKey receiptKey,
        CancellationToken requestAborted)
    {
        var descriptors = descriptor.Touches.Concat(descriptor.Reads).Distinct(StringComparer.Ordinal).Select(registry.GetAggregate).ToArray();

        // Slice 026 FR-020: the hidden source of a split target and the probes of a touched source's targets join the same read, before
        // the receipt key (last). A game without a split reads exactly Touches ∪ Reads + receipt.
        var set = AggregateReadSet.Create(registry.Splits, descriptors, playerId, descriptor.Touches);

        // Slice 028 FR-004: the counterparty's documents (with the probes of its split sources) after the actor's, before the receipt. A
        // command without a counterparty reads exactly the keys it read before 028.
        var counterpartySet = counterpartyId is null ? null : CounterpartySet(registration.Descriptor, counterpartyId);
        var keys = counterpartySet is null ? set.Keys.Append(receiptKey).ToArray() : [.. set.Keys, .. counterpartySet.Keys, receiptKey];
        var attempts = 0;
        var stopwatch = Stopwatch.StartNew();

        AttemptResult result;
        try
        {
            // No request token below this line: a client disconnect must not abort the commit (PERF-02).
            result = await store.RunTransactionAsync(
                tx => RunAttemptAsync(tx, attempts++, registration, descriptor, invocation, playerId, receiptId, receiptKey, set, counterpartySet, keys),
                new TransactionRunOptions(TimeSpan.FromSeconds(options.Transactions.ExpirationSeconds)));
        }
        catch (CommandRejectedException rejected)
        {
            // Only business codes travel in a command response (HTTP 200); e.g. IDENTITY_CONFLICT is a 409 envelope.
            if (rejected.Code.HttpStatus != 200)
            {
                throw new GameServerException(rejected.Code, $"Command {descriptor.Operation} rejected with {rejected.Code.Name}.") { Details = rejected.Details };
            }

            if (rejected.Violation is { } violation)
            {
                // Once per request, outside the attempt: a re-run attempt must not log or count twice (research R8).
                ReportOutputTooLarge(descriptor.Operation, violation);
            }

            return new CommandExecution(rejected.Code, null, [], [], false, config.ConfigVersion)
            {
                Details = rejected.Details ?? CommandExecution.EmptyDetails,
            };
        }
        catch (TransactionCommitAmbiguousException ex)
        {
            metrics.TransactionAmbiguous(descriptor.Operation);
            throw new GameServerException(CoreErrorCodes.CommitUnknownRetry, $"Commit ambiguous for {descriptor.Operation}.", ex) { RetryAfterMs = 1000 };
        }
        catch (TransactionConflictExpiredException ex)
        {
            metrics.TransactionExpired(descriptor.Operation);
            throw new GameServerException(CoreErrorCodes.ConcurrentUpdate, $"Transaction expired for {descriptor.Operation}.", ex) { RetryAfterMs = 200 };
        }
        catch (TransactionFailedException ex)
        {
            throw new GameServerException(CoreErrorCodes.Internal, $"Transaction failed for {descriptor.Operation}.", ex);
        }
        finally
        {
            metrics.TransactionDuration(descriptor.Operation, stopwatch.Elapsed);
        }

        if (result.AlreadyCommitted is { } raced)
        {
            return await ReplayAsync(raced, invocation, requestAborted);
        }

        var receipt = result.Receipt!;
        metrics.ReceiptWritten(result.ReceiptSize);
        foreach (var write in result.Writes)
        {
            AggregateWritePlanner.Record(metrics, write, AggregateMetricLabels.Command);
        }

        // Slice 028: a one-player command enumerates nothing more than before (review r1 nit: no Concat iterator per execution).
        if (result.CounterpartyWrites.Count > 0)
        {
            foreach (var write in result.CounterpartyWrites)
            {
                AggregateWritePlanner.Record(metrics, write, AggregateMetricLabels.Command);
            }
        }

        foreach (var skipped in result.Skipped)
        {
            metrics.AggregateUpgradeWriteSkipped(skipped.AggregateId, skipped.Reason);
        }

        if (result.Superseded)
        {
            // The replaced receipt was finished and expiring; the transaction cannot say whether its replace kept that expiry,
            // and the new receipt must stay until its relay finishes it (slice 019 review r1 M2).
            await relay.KeepPendingAsync(receiptKey, receipt, CancellationToken.None);
        }

        // Every receipt goes through the relay, also one without entries: it sets the expiry (slice 019 FR-004). Entries are
        // delivered before the answer; a receipt without entries has nothing a client could wait for, so the finisher may set its
        // expiry after the answer (GameServer:Outbox:FinishQueueCapacity; 0 = before the answer).
        if (options.Outbox.InlineRelayEnabled)
        {
            if (receipt.Outbox.Count > 0)
            {
                await relay.TryRelayAsync(receiptKey, receipt, CancellationToken.None);
            }
            else
            {
                await finisher.FinishAsync(receiptKey, receipt);
            }
        }

        var updates = result.Writes
            .Where(w => w.Before.Descriptor.ClientVisible)
            .Select(w => new AggregateChange(
                w.Before.Descriptor.AggregateId,
                w.Before.Rev,
                w.NewRev,
                AggregateDocumentSerializer.DeserializeState(w.NewStateJson, w.Before.Descriptor)))
            .ToArray();
        var code = registry.Errors.FindByName(receipt.ResultCode) ?? CoreErrorCodes.Ok;
        return new CommandExecution(code, receiptId, updates, result.ResultBytes, false, config.ConfigVersion);
    }

    private async Task<AttemptResult> RunAttemptAsync(
        ITransactionContext tx,
        int attempt,
        GameServer.Commands.CommandRegistration registration,
        GameServer.Commands.CommandDescriptor descriptor,
        CommandInvocation invocation,
        string playerId,
        string receiptId,
        DocumentKey receiptKey,
        AggregateReadSet set,
        AggregateReadSet? counterpartySet,
        DocumentKey[] keys)
    {
        metrics.TransactionAttempt(descriptor.Operation, attempt > 0);

        var documents = await tx.GetManyAsync(keys);
        var now = clock.UtcNow;
        var receiptDocument = documents[^1];
        if (receiptDocument is not null)
        {
            var committed = ReceiptDocument.FromStored(receiptDocument);
            if (IsInReplayWindow(committed, now))
            {
                return AttemptResult.Replay(committed);
            }
        }

        var loaded = new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal);
        foreach (var aggregate in set.Load(serializer, documents))
        {
            loaded[aggregate.Descriptor.AggregateId] = aggregate;
        }

        // Probes (FR-020) are not in the context: existence only, for the carry rule of a written source.
        // A game without a split has no probe: no dictionary per attempt (026 review r1 m4).
        var probed = set.Probes.Count == 0
            ? NoProbes
            : set.Probes.ToDictionary(p => p.AggregateId, p => set.DocumentOf(p.AggregateId, documents) is not null, StringComparer.Ordinal);

        var counterparty = counterpartySet is null ? null : LoadCounterparty(registration.Descriptor, set, counterpartySet, documents);
        var context = new CommandContext(
            invocation.Actor, now, config, loaded, descriptor, tx, receiptId, registry.ProvisionedCollections, registration.Descriptor, counterparty?.View);
        var handler = ActivatorUtilities.CreateInstance(services, registration.HandlerType);
        var outcome = await registration.InvokeAsync(handler, invocation.Request, context);
        if (!outcome.IsOk)
        {
            // Throwing rolls back claim markers and anything staged (research R5: no receipt for rejections).
            throw new CommandRejectedException(outcome.Error ?? CoreErrorCodes.Internal, outcome.Details);
        }

        // Every commit rule runs before the first staged write, so a refusal never depends on the store's rollback of staged writes
        // (research R8 "Order"): code, result size, aggregate sizes, audit, receipt size; only then stage.
        EnsureCommittableCode(registration, outcome.Error);
        var resultBytes = invocation.EncodeResult(outcome.Result!);
        if (CommitRules.CheckResultSize(descriptor.Operation, resultBytes.Length, options.Commands) is { } resultTooLarge)
        {
            throw new CommandRejectedException(resultTooLarge);
        }

        // The handler's changes with the carry rule of split sources (FR-021..FR-025); a carry that cannot be built throws the target's
        // read failure (FR-024), nothing staged.
        var input = new AggregateWriteInput(
            descriptor.Touches,
            loaded,
            probed,
            id => context.TryGetNewState(id, out var json) ? json : null,
            registry.Splits,
            serializer,
            now);
        var changes = AggregateWritePlanner.Changes(input);

        // FR-006: the counterparty's changes pass the same rules (no write-back of its unchanged documents).
        var counterpartyWrites = counterparty is null ? [] : AggregateWritePlanner.Changes(counterparty.WriteInput(context, registry.Splits, serializer, now));
        if (changes.Any(ExceedsHardBytes) || (counterpartyWrites.Count > 0 && counterpartyWrites.Any(ExceedsHardBytes)))
        {
            throw new CommandRejectedException(CoreErrorCodes.AggregateTooLarge);
        }

        EnsureAudit(descriptor, context);
        if (descriptor.Profile == SecurityProfile.Dev)
        {
            // FR-006 (FG-039): every committed Dev command leaves an audit record, committed with it (at least once).
            context.AddAnalyticsEvent(DevCommandAnalytics.DevCommand, DevCommandAnalytics.Fields(invocation.Actor.ActorType));
        }

        var resultCode = outcome.Error ?? CoreErrorCodes.Ok;
        ReceiptDocument Receipt(IReadOnlyList<PlannedWrite> planned) =>
            BuildReceipt(invocation, descriptor.Operation, playerId, receiptId, resultCode, resultBytes, loaded, planned, context, now);

        (ReceiptDocument Document, JsonObject Json, int Size) Serialized(IReadOnlyList<PlannedWrite> planned)
        {
            var document = Receipt(planned);
            var json = document.ToJson();
            return (document, json, ReceiptDocument.SizeOf(json));
        }

        var (receipt, receiptJson, receiptSize) = Serialized(changes);
        if (CommitRules.CheckReceiptSize(descriptor.Operation, receiptSize, options.Commands) is { } receiptTooLarge)
        {
            throw new CommandRejectedException(receiptTooLarge);
        }

        // FR-040, FR-041: write-backs come after every business rule and never change the outcome. The planner returns either the
        // changes or the set it last checked with receiptFits: that check's receipt is committed as is, not built again (r3 close review n2).
        IReadOnlyList<PlannedWrite>? checkedSet = null;
        (ReceiptDocument Document, JsonObject Json, int Size) checkedReceipt = default;
        var (writes, skipped) = AggregateWritePlanner.WithWriteBacks(
            input,
            changes,
            options.Aggregates.WriteBackUpgrades,
            planned =>
            {
                (checkedSet, checkedReceipt) = (planned, Serialized(planned));
                return CommitRules.CheckReceiptSize(descriptor.Operation, checkedReceipt.Size, options.Commands) is null;
            });
        if (!ReferenceEquals(writes, changes))
        {
            (receipt, receiptJson, receiptSize) = ReferenceEquals(writes, checkedSet) ? checkedReceipt : Serialized(writes);
        }

        foreach (var write in writes)
        {
            if (write.Before.Document is null)
            {
                await tx.InsertAsync(AggregateDocumentSerializer.KeyFor(write.Before.Descriptor, playerId), write.Document);
            }
            else
            {
                await tx.ReplaceAsync(write.Before.Document, write.Document);
            }
        }

        // FR-006: the counterparty's documents right after the actor's (they exist: SetCounterparty refuses a missing one).
        foreach (var write in counterpartyWrites)
        {
            await tx.ReplaceAsync(write.Before.Document!, write.Document);
        }

        foreach (var (claimKey, claim) in context.Claims)
        {
            await tx.InsertAsync(claimKey, claim);
        }

        foreach (var reassignment in context.Reassignments)
        {
            await tx.ReplaceAsync(reassignment.Existing, reassignment.Replacement);
        }

        // Review r2 C1: after the move is staged, never before (see the method for the order argument).
        if (counterparty is not null && context.Reassignments.Count > 0)
        {
            await EnsureMissingCounterpartyDocumentsAsync(tx, counterparty);
        }

        if (receiptDocument is null)
        {
            await tx.InsertAsync(receiptKey, receiptJson);
        }
        else
        {
            // An expired receipt (outside the replay window) is superseded by the new execution (CMD-07).
            await tx.ReplaceAsync(receiptDocument, receiptJson);
        }

        return AttemptResult.Commit(receipt, receiptSize, writes, skipped, resultBytes, superseded: receiptDocument is not null, counterpartyWrites);
    }

    /// <summary>
    /// The Error line and <c>command_output_too_large_total</c> of a result or receipt over its limit (errors-and-report-lines §2,
    /// §3). The line carries sizes only, never the result or the receipt (API-04).
    /// </summary>
    private void ReportOutputTooLarge(string operation, CommitViolation violation)
    {
        var part = violation.Details[CommitViolation.PartDetail];
        metrics.CommandOutputTooLarge(operation, part);
        _commandLog.LogError(
            "Command {Operation} refused with {Code}: {Part} is {Bytes} bytes, limit {Limit}. Fix: return less or raise GameServer:Commands:{SettingName} (PCR platform §22).",
            operation,
            violation.Code.Name,
            part,
            violation.Details[CommitViolation.BytesDetail],
            violation.Details[CommitViolation.LimitDetail],
            CommitRules.OutputLimitSetting(part));
    }

    /// <summary>The planned document exceeds its aggregate's hard size (<c>AGGREGATE_TOO_LARGE</c>).</summary>
    private static bool ExceedsHardBytes(PlannedWrite write) => CommitRules.ExceedsHardBytes(write.Before.Descriptor, write.SizeBytes);

    /// <summary>SEC-14 (<see cref="CommitRules.CheckAudit"/>): a violation is a module bug (INTERNAL, nothing commits).</summary>
    private static void EnsureAudit(GameServer.Commands.CommandDescriptor descriptor, CommandContext context)
    {
        if (CommitRules.CheckAudit(descriptor, context.Outbox) is { } violation)
        {
            throw new InvalidOperationException(violation);
        }
    }

    /// <summary>API-11 (<see cref="CommitRules.CheckCode"/>): a violation is a module bug (INTERNAL, nothing commits).</summary>
    private void EnsureCommittableCode(GameServer.Commands.CommandRegistration registration, ErrorCode? code)
    {
        if (CommitRules.CheckCode(registration, registry, code) is { } violation)
        {
            throw new InvalidOperationException(violation);
        }
    }

    private ReceiptDocument BuildReceipt(
        CommandInvocation invocation,
        string operation,
        string playerId,
        string receiptId,
        GameServer.Errors.ErrorCode resultCode,
        byte[] resultBytes,
        Dictionary<string, LoadedAggregate> loaded,
        IReadOnlyList<PlannedWrite> writes,
        CommandContext context,
        DateTimeOffset now) =>
        ReceiptBuilder.Build(new ReceiptInputs(
            receiptId,
            invocation.Actor.ActorId,
            invocation.Actor.ActorType,
            playerId,
            operation,
            invocation.RequestId,
            invocation.BodyHash,
            resultCode,
            resultBytes,
            config.ConfigVersion,
            loaded.Values.Select(l => l.Descriptor),
            writes.Select(w => new ReceiptAggregate(w.Before.Descriptor.AggregateId, w.NewRev)),
            context.ReceiptClaimKeys,
            context.Outbox,
            invocation.Actor.CorrelationId,
            now));

    private Task<CommandExecution> ReplayAsync(ReceiptDocument receipt, CommandInvocation invocation, CancellationToken cancellationToken) =>
        ReplayAsync(receipt, invocation.BodyHash, invocation.RequestId, cancellationToken);

    private async Task<CommandExecution> ReplayAsync(ReceiptDocument receipt, string bodyHash, string requestId, CancellationToken cancellationToken)
    {
        if (!string.Equals(receipt.BodyHash, bodyHash, StringComparison.Ordinal))
        {
            throw new GameServerException(
                CoreErrorCodes.IdempotencyPayloadMismatch,
                $"requestId {requestId} reused with a different body for {receipt.Operation}.");
        }

        var visible = receipt.Aggregates
            .Select(a => (Committed: a, Descriptor: registry.Aggregates.GetValueOrDefault(a.AggregateId)))
            .Where(x => x.Descriptor is { ClientVisible: true })
            .ToArray();
        var set = AggregateReadSet.Create(registry.Splits, visible.Select(x => x.Descriptor!).ToArray(), receipt.PlayerId);
        var documents = await set.ReadAsync(store, clock.UtcNow, cancellationToken);

        // Current state with rev >= committed newRev, full = true (CMD-04). An aggregate that cannot be read now is listed instead
        // (FG-029): the committed result is still the answer.
        var updates = new List<AggregateChange>(visible.Length);
        var unavailable = new List<AggregateReadFailure>();
        for (var i = 0; i < visible.Length; i++)
        {
            var committed = visible[i].Committed;
            if (set.TryLoad(serializer, documents, i, out var current, out var failure))
            {
                updates.Add(new AggregateChange(committed.AggregateId, committed.NewRev - 1, current.Rev, current.State));
            }
            else
            {
                unavailable.Add(failure);
            }
        }

        var code = registry.Errors.FindByName(receipt.ResultCode);
        if (code is null)
        {
            // A receipt committed before the catalog check (or a code since removed from its module): the commit stands, so
            // the replay still answers, with OK as before.
            _logger.LogWarning(
                "Replay of {Operation} receipt {ReceiptId}: committed error code '{ResultCode}' is not in the error-code catalog; replying OK. " +
                "Fix: keep the code in its module's ErrorCodeSet (API-11).",
                receipt.Operation,
                receipt.ReceiptId,
                receipt.ResultCode);
            code = CoreErrorCodes.Ok;
        }

        return new CommandExecution(code, receipt.ReceiptId, updates, ReceiptResultEncoding.Decode(receipt.ResultCompact), true, config.ConfigVersion)
        {
            Unavailable = unavailable.OrderBy(f => f.AggregateId, StringComparer.Ordinal).ToArray(),
        };
    }

    private bool IsInReplayWindow(ReceiptDocument receipt, DateTimeOffset now) =>
        receipt.CommittedAt + TimeSpan.FromHours(options.Commands.ReplayWindowHours) > now;

    private sealed class AttemptResult
    {
        public ReceiptDocument? AlreadyCommitted { get; private init; }

        public ReceiptDocument? Receipt { get; private init; }

        public int ReceiptSize { get; private init; }

        public IReadOnlyList<PlannedWrite> Writes { get; private init; } = [];

        /// <summary>The counterparty's documents of the commit (slice 028): metrics only, never in the receipt or the updates.</summary>
        public IReadOnlyList<PlannedWrite> CounterpartyWrites { get; private init; } = [];

        public IReadOnlyList<SkippedWriteBack> Skipped { get; private init; } = [];

        public byte[] ResultBytes { get; private init; } = [];

        /// <summary>The commit replaced an existing receipt (outside the replay window) instead of inserting one.</summary>
        public bool Superseded { get; private init; }

        public static AttemptResult Replay(ReceiptDocument committed) => new() { AlreadyCommitted = committed };

        public static AttemptResult Commit(
            ReceiptDocument receipt,
            int size,
            IReadOnlyList<PlannedWrite> writes,
            IReadOnlyList<SkippedWriteBack> skipped,
            byte[] result,
            bool superseded,
            IReadOnlyList<PlannedWrite> counterpartyWrites) =>
            new()
            {
                Receipt = receipt,
                ReceiptSize = size,
                Writes = writes,
                Skipped = skipped,
                ResultBytes = result,
                Superseded = superseded,
                CounterpartyWrites = counterpartyWrites,
            };
    }

    /// <summary>
    /// Business rejection: thrown inside the attempt so the transaction rolls back (the stores rethrow it unchanged, VERIFY V2). A
    /// result or receipt over its limit carries its <see cref="CommitViolation"/>, reported once in the runner's catch.
    /// </summary>
    private sealed class CommandRejectedException : Exception
    {
        public CommandRejectedException(ErrorCode code, IReadOnlyDictionary<string, string>? details = null)
            : base(code.Name)
        {
            Code = code;
            Details = details;
        }

        public CommandRejectedException(CommitViolation violation)
            : this(violation.Code, violation.Details)
        {
            Violation = violation;
        }

        public ErrorCode Code { get; }

        public IReadOnlyDictionary<string, string>? Details { get; }

        public CommitViolation? Violation { get; }
    }
}
