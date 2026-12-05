using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Registry;

namespace GameServer.TestKit;

/// <summary>
/// The double of an account initializer (FG-015, FR-017): the account writer's view and rules, without host or store; and the
/// receipt measure of both doubles with the seeded revisions it depends on (FG-016, FR-034, research R14).
/// </summary>
public sealed partial class CommandContextDouble
{
    /// <summary>Revision of a state seeded without one.</summary>
    private const long SeededRev = 1;

    /// <summary>Body hash of the creation receipt (SHA-256 of the empty body), exactly as the account writer stores it.</summary>
    private static readonly string EmptyBodyHash = ReceiptIds.BodyHash([]);

    /// <summary>
    /// Stand-in for the request body hash of a command receipt: the double has no request bytes, and the runner's hash is always
    /// 64 lowercase hex characters, so the measure does not depend on its value.
    /// </summary>
    private static readonly string BodyHashPlaceholder = new('0', 64);

    private CommandContextDouble(
        ModuleRegistry registry,
        RegisteredAccountInitializer initializer,
        CommandDescriptor descriptor,
        Dictionary<string, PlayerAggregateDescriptor> aggregates)
    {
        _registry = registry;
        _initializer = initializer;
        _descriptor = descriptor;
        _aggregates = aggregates;
        _actor = SystemActor(DefaultPlayerId);
    }

    /// <summary>
    /// The double for an account initializer: the initializer's touches at their default state (rev 0) unless seeded, the
    /// creation's system actor for the default player (<c>p_test</c>), operation <c>identity.create_account</c> (FR-017). Reads and
    /// writes go through the account writer's view, so an undeclared aggregate throws the writer's message. Throws
    /// <see cref="ArgumentException"/> when no given module registers the initializer or one of its aggregates.
    /// </summary>
    public static CommandContextDouble ForAccountInitializer(string initializerName, params IGameModule[] modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initializerName);
        ArgumentNullException.ThrowIfNull(modules);
        var registry = new ModuleRegistry();
        foreach (var module in modules)
        {
            ArgumentNullException.ThrowIfNull(module, nameof(modules));
            registry.Add(module, serviceOnly: false);
        }

        var initializers = registry.AccountInitializers;
        var initializer = initializers.FirstOrDefault(i => string.Equals(i.Registration.Name, initializerName, StringComparison.Ordinal))
            ?? throw new ArgumentException(
                $"Account initializer '{initializerName}' is not registered by the given modules. Registered initializers: " +
                $"{(initializers.Count == 0 ? "none" : string.Join(", ", initializers.Select(i => i.Registration.Name)))}. " +
                "Fix: pass the module that registers the initializer.",
                nameof(initializerName));

        var aggregates = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        foreach (var aggregateId in initializer.Registration.Touches)
        {
            aggregates[aggregateId] = registry.Aggregates.TryGetValue(aggregateId, out var aggregate)
                ? aggregate
                : throw new ArgumentException(
                    $"Account initializer '{initializerName}' declares aggregate '{aggregateId}' in Touches, but no given module registers it. " +
                    "Fix: pass the module that registers it.",
                    nameof(modules));
        }

        var descriptor = new CommandDescriptor(
            AccountCreation.Operation,
            initializer.Registration.Touches,
            maxClaimMarkers: initializer.Registration.MaxClaimMarkers,
            profile: SecurityProfile.Player);
        return new CommandContextDouble(registry, initializer, descriptor, aggregates);
    }

    /// <summary>
    /// Existing state of an aggregate of Touches ∪ Reads stored at <paramref name="rev"/> (at least 1): a write of it gets revision
    /// <paramref name="rev"/> + 1, as the receipt records it (research R14). The state must be of the aggregate's state type.
    /// </summary>
    public CommandContextDouble Seed<TState>(string aggregateId, TState state, long rev)
        where TState : class
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rev, SeededRev);
        return Seed(aggregateId, state, rev, nameof(state));
    }

    /// <summary>
    /// What the account writer would refuse for the initializer's run so far, as its rule lines (errors-and-report-lines §5):
    /// undeclared reads and writes and claims over the limit were already thrown; aggregate sizes (Touches order), audit entries
    /// (0 expected), then the receipt size (<c>ReceiptMaxBytes</c>) measured with the writer's receipt builder from the creation's
    /// inputs: empty result, SHA-256 of the empty body, the configured actor, player, request id, config version and <c>At</c>.
    /// The receipt is measured only when the run wrote an aggregate, reserved a claim or added an outbox entry (no receipt
    /// otherwise). Empty when the creation would commit. The violations of <see cref="PreviewAccountCreation"/>.
    /// </summary>
    public IReadOnlyList<string> CheckAccountCreation() => PreviewAccountCreation().Violations;

    /// <summary>
    /// What the account writer would commit for the initializer's run so far (slice 022, FG-035, FG-036): the shape of
    /// <see cref="PreviewCommit(ICommandOutcome, Func{object, byte[]})"/> with an empty result (<see cref="CommitPreview.ResultBytes"/>
    /// 0), <see cref="CommitPreview.ReceiptBytes"/> null when the run creates no receipt, and the violations of
    /// <see cref="CheckAccountCreation"/>. Writes, outbox and claims are filled only when the creation would commit.
    /// </summary>
    public CommitPreview PreviewAccountCreation()
    {
        var initializer = _initializer ?? throw new InvalidOperationException(
            $"The double of command '{Descriptor.Operation}' previews with PreviewCommit and checks with CheckCommit, not " +
            "PreviewAccountCreation() or CheckAccountCreation().");
        var view = View!;
        var inner = _inner!;
        var operation = AccountCreation.InitializerOperation(initializer.Registration.Name);
        var violations = new List<string?>();
        // The account writer's plan: the initializers' changes; it does not probe split targets and writes back nothing (slice 026).
        var (writes, sizes) = MeasureWrites(
            AggregateWritePlanner.Changes(WriteInput(probes: false)),
            (loaded, size) => violations.Add(CommitRules.CheckCreationAggregateSize(operation, loaded.Descriptor, size)));
        violations.Add(CommitRules.CheckAudit(new CommandDescriptor(operation, [], profile: SecurityProfile.Player), view.Outbox));
        int? receiptBytes = null;
        if (writes.Count > 0 || inner.Claims.Count > 0 || inner.Outbox.Count > 0)
        {
            receiptBytes = MeasureReceipt(AccountCreation.Operation, EmptyBodyHash, CoreErrorCodes.Ok, [], writes);
            violations.Add(CommitRules.CheckCreationReceiptSize(operation, receiptBytes.Value, _commands)?.Line);
        }

        return Previewed(violations, [.. inner.Outbox], resultBytes: 0, receiptBytes, sizes, outputLimitsChecked: true);
    }

    /// <summary>
    /// Size of the receipt the runner (or the account writer) would store for the run so far, built with its receipt builder from
    /// the configured actor, request id, receipt id, config version and <c>At</c>, the declared aggregates (Touches ∪ Reads), the
    /// written aggregates with their new revisions, the claims and the outbox.
    /// </summary>
    private int MeasureReceipt(
        string operation,
        string bodyHash,
        ErrorCode resultCode,
        byte[] resultBytes,
        IReadOnlyList<ReceiptAggregate> writes,
        IReadOnlyList<OutboxEntry>? outbox = null)
    {
        var inner = Inner;
        var receipt = ReceiptBuilder.Build(new ReceiptInputs(
            ReceiptId,
            _actor.ActorId,
            _actor.ActorType,
            _actor.PlayerId ?? string.Empty,
            operation,
            _requestId,
            bodyHash,
            resultCode,
            resultBytes,
            _config.ConfigVersion,
            Descriptor.Touches.Concat(Descriptor.Reads).Distinct(StringComparer.Ordinal).Select(id => _aggregates[id]),
            writes,
            inner.ReceiptClaimKeys,
            outbox ?? inner.Outbox,
            _actor.CorrelationId,
            _now));
        return ReceiptDocument.SizeOf(receipt.ToJson());
    }

    /// <summary>The account writer's view of an initializer double (created with the inner context); null for a command.</summary>
    private InitializerContext? View
    {
        get
        {
            _ = Inner;
            return _view;
        }
    }

    /// <summary>The creation's actor (research R2): the player as a System actor, no permissions, correlation = default request id.</summary>
    private static ActorContext SystemActor(string playerId) =>
        new(playerId, ActorType.System, playerId, TestScope, TestScope, new HashSet<string>(StringComparer.Ordinal), DefaultRequestId);
}
