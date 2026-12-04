using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;

namespace GameServer.TestKit;

/// <summary>
/// ICommandContext for handler unit tests without host, store or DI (FR-020..FR-026). Wraps the runner's own context, so
/// every access rule, exception type and message is the runner's. Configure first; the first ICommandContext call freezes
/// the configuration. Not simulated: transactions, retries, stored receipts and the outbox relay; what commits and the sizes the
/// runner stores (result, receipt with the runner's receipt builder, aggregate documents) come from
/// <see cref="PreviewCommit(ICommandOutcome, Func{object, byte[]})"/>, whose violations are
/// <see cref="CheckCommit(ICommandOutcome, Func{object, byte[]})"/>. The double of an account initializer
/// (<see cref="ForAccountInitializer"/>), <see cref="Seed{TState}(string, TState, long)"/> and the receipt measure are in
/// AccountCreationCheck.cs.
/// </summary>
public sealed partial class CommandContextDouble : ICommandContext
{
    /// <summary>Request id of the receipt id when none is configured (and correlation id of the default actors).</summary>
    private const string DefaultRequestId = "00000000-0000-4000-8000-000000000001";
    private const string DefaultPlayerId = "p_test";
    private const string DefaultStaffId = "staff_test";
    private const string TestScope = "test";

    private static readonly DateTimeOffset DefaultNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ModuleRegistry _registry;

    /// <summary>The registration's descriptor (the command's bound, slice 024); for an account initializer the creation's descriptor.</summary>
    private readonly CommandDescriptor _descriptor;

    /// <summary>The command of <see cref="Create"/>; null for an account initializer.</summary>
    private readonly CommandRegistration? _registration;

    /// <summary>The initializer of <see cref="ForAccountInitializer"/>; null for a command.</summary>
    private readonly RegisteredAccountInitializer? _initializer;
    private readonly Dictionary<string, PlayerAggregateDescriptor> _aggregates;
    private readonly Dictionary<string, (object State, long Rev)> _seeds = new(StringComparer.Ordinal);
    private readonly Dictionary<DocumentKey, string?> _seededClaims = [];
    private readonly List<RecordedWrite> _writes = [];
    private readonly List<RecordedClaim> _claims = [];
    private ActorContext _actor;
    private DateTimeOffset _now = DefaultNow;
    private IGameConfig _config = TestGameConfig.Empty;
    private string _requestId = DefaultRequestId;
    private string? _receiptId;
    private CommandSettings _commands = new();
    private Dictionary<string, LoadedAggregate>? _loaded;

    /// <summary>The request scope's effective descriptor (<see cref="WithScope"/>, or <see cref="WithScopeOf"/> at freeze); null = the bound.</summary>
    private CommandDescriptor? _effective;

    /// <summary>A scope resolver and request of <see cref="WithScopeOf"/>, resolved with the configured config when the double freezes.</summary>
    private (Func<IGameConfig, CommandScope> Resolve, Type ResolverType)? _pendingScope;
    private CommandContext? _inner;
    private InitializerContext? _view;

    private CommandContextDouble(ModuleRegistry registry, CommandRegistration registration, Dictionary<string, PlayerAggregateDescriptor> aggregates)
    {
        _registry = registry;
        _registration = registration;
        _descriptor = registration.Descriptor;
        _aggregates = aggregates;
        _actor = _descriptor.Profile == SecurityProfile.Gm
            ? GmActor(DefaultStaffId, DefaultPlayerId, _descriptor.Permission is null ? [] : [_descriptor.Permission])
            : PlayerActor(DefaultPlayerId);
    }

    /// <summary>
    /// Builds the double for <paramref name="operation"/> from the modules' descriptors (only <c>Describe()</c> runs). Throws
    /// <see cref="ArgumentException"/> when no given module registers the operation or an aggregate of its Touches ∪ Reads.
    /// </summary>
    public static CommandContextDouble Create(string operation, params IGameModule[] modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(modules);
        var registry = new ModuleRegistry();
        foreach (var module in modules)
        {
            ArgumentNullException.ThrowIfNull(module, nameof(modules));
            registry.Add(module, serviceOnly: false);
        }

        if (!registry.Commands.TryGetValue(operation, out var registration))
        {
            var registered = registry.Commands.Count == 0 ? "none" : string.Join(", ", registry.Commands.Keys.Order(StringComparer.Ordinal));
            throw new ArgumentException(
                $"Operation '{operation}' is not registered by the given modules. Registered operations: {registered}. " +
                "Fix: pass the module that registers the command.",
                nameof(operation));
        }

        var aggregates = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        foreach (var aggregateId in registration.Descriptor.Touches.Concat(registration.Descriptor.Reads))
        {
            aggregates[aggregateId] = registry.Aggregates.TryGetValue(aggregateId, out var aggregate)
                ? aggregate
                : throw new ArgumentException(
                    $"Command '{operation}' declares aggregate '{aggregateId}' in Touches or Reads, but no given module registers it. " +
                    "Fix: pass the module that registers it.",
                    nameof(modules));
        }

        return new CommandContextDouble(registry, registration, aggregates);
    }

    /// <summary>
    /// The descriptor the runner would run this request on: the request scope's effective descriptor after <see cref="WithScope"/> (or
    /// <see cref="WithScopeOf"/>, once the double froze), otherwise the command's descriptor (its bound, <see cref="BoundDescriptor"/>). For
    /// an account initializer, operation <c>identity.create_account</c> over its touches. <see cref="CheckCommit(ICommandOutcome)"/>,
    /// <see cref="PreviewCommit(ICommandOutcome)"/>, the receipt measure and <see cref="ReceiptId"/> follow it.
    /// </summary>
    public CommandDescriptor Descriptor => _effective ?? _descriptor;

    /// <summary>
    /// The registration's descriptor: the command's bound (slice 024). Equals <see cref="Descriptor"/> unless a scope was set. A double of
    /// a scoped command without <see cref="WithScope"/> / <see cref="WithScopeOf"/> runs on the bound (the runner would narrow it).
    /// </summary>
    public CommandDescriptor BoundDescriptor => _descriptor;

    /// <summary>The configured receipt id, else <c>ReceiptIds.Compute(actorId, playerId, operation, requestId)</c> like the runner.</summary>
    public string ReceiptId =>
        _receiptId ?? ReceiptIds.Compute(_actor.ActorId, _actor.PlayerId ?? string.Empty, Descriptor.Operation, _requestId);

    /// <summary>
    /// The handler's write buffer for this attempt, in first-<c>Set</c> order, each with its latest state. Like the runner, a
    /// <c>Set</c> whose state equals the loaded (seeded or default) state is no write: setting it unchanged, or changing it back,
    /// removes the entry. The runner commits it only for an OK outcome without violations — a handler that writes and then rejects
    /// keeps its writes here; assert what commits with <see cref="PreviewCommit(ICommandOutcome)"/> (slice 022, FG-036).
    /// </summary>
    public IReadOnlyList<RecordedWrite> Writes => _writes;

    /// <summary>
    /// The handler's outbox buffer for this attempt, in call order (audit and analytics entries included; never the runner's
    /// <c>dev_command</c> entry). The runner commits it only for an OK outcome without violations — use
    /// <see cref="PreviewCommit(ICommandOutcome)"/>.
    /// </summary>
    public IReadOnlyList<OutboxEntry> Outbox => _inner?.Outbox ?? [];

    /// <summary>
    /// The claim markers the handler reserved in this attempt, in call order. The runner commits them only for an OK outcome without
    /// violations — use <see cref="PreviewCommit(ICommandOutcome)"/>.
    /// </summary>
    public IReadOnlyList<RecordedClaim> Claims => _claims;

    public ActorContext Actor => Inner.Actor;

    public DateTimeOffset Now => Inner.Now;

    public string ConfigVersion => Inner.ConfigVersion;

    public IGameConfig Config => Inner.Config;

    /// <summary>
    /// The runner's <see cref="ICommandContext.Scope"/>: the effective scope after <see cref="WithScope"/> / <see cref="WithScopeOf"/>, else
    /// null. Reading it does not freeze the double (024 review r2), except while a <see cref="WithScopeOf"/> is not resolved yet: reading it
    /// then resolves that scope, which freezes the double like its first context call (the resolver runs once, with the config set so far).
    /// </summary>
    public CommandScope? Scope
    {
        get
        {
            if (_inner is not null || _pendingScope is not null)
            {
                return Inner.Scope;
            }

            // Before the freeze: what the runner's context will expose, the effective descriptor's lists (null on the bound).
            return _effective is { } effective ? new CommandScope(effective.Touches, effective.Reads) : null;
        }
    }

    public CommandContextDouble AsPlayer(string playerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        return Configure(() => _actor = PlayerActor(playerId));
    }

    public CommandContextDouble AsGm(string staffId, string targetPlayerId, params string[] permissions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPlayerId);
        ArgumentNullException.ThrowIfNull(permissions);
        return Configure(() => _actor = GmActor(staffId, targetPlayerId, permissions));
    }

    public CommandContextDouble WithActor(ActorContext actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return Configure(() => _actor = actor);
    }

    public CommandContextDouble At(DateTimeOffset now) => Configure(() => _now = now);

    public CommandContextDouble WithConfig(IGameConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Configure(() => _config = config);
    }

    public CommandContextDouble WithRequestId(string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        return Configure(() => _requestId = requestId);
    }

    public CommandContextDouble WithReceiptId(string receiptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        return Configure(() => _receiptId = receiptId);
    }

    /// <summary>
    /// The host's <c>GameServer:Commands</c> limits for <see cref="CheckCommit(ICommandOutcome, Func{object, byte[]})"/> (default:
    /// the framework defaults).
    /// </summary>
    public CommandContextDouble WithCommandSettings(CommandSettings commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return Configure(() => _commands = commands);
    }

    /// <summary>
    /// The request scope of a scoped command (slice 024 FR-015), checked with the runner's rule against the command's bound: the double
    /// then loads only the scope's aggregates, so <c>Get</c>/<c>Set</c> outside it throw the runner's DAT-11/DAT-09 messages (naming the
    /// scope and the bound), and <see cref="Descriptor"/>, <c>CheckCommit</c> and <c>PreviewCommit</c> follow the scope's Touches.
    /// Throws <see cref="InvalidOperationException"/> with the runner's line for a scope outside the bound (the line names the command's
    /// scope resolver, or <see cref="CommandScope"/> for an unscoped registration). Replaces an earlier scope.
    /// </summary>
    public CommandContextDouble WithScope(CommandScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Configure(() =>
        {
            _effective = ApplyScope(scope, _registration?.ScopeResolverType ?? typeof(CommandScope));
            _pendingScope = null;
        });
    }

    /// <summary>
    /// <see cref="WithScope"/> with the scope <paramref name="resolver"/> returns for <paramref name="request"/> (slice 024 FR-016),
    /// resolved when the double freezes (its first context call) with the double's config at that time, as the runner calls it once
    /// per execution. An exception of the resolver is thrown by that first call. Replaces an earlier scope.
    /// </summary>
    public CommandContextDouble WithScopeOf<TRequest>(ICommandScopeResolver<TRequest> resolver, TRequest request)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _ = RegistrationForScope();
        return Configure(() =>
        {
            _pendingScope = (config => resolver.Resolve(request, config), resolver.GetType());
            _effective = null;
        });
    }

    /// <summary>
    /// Existing state of an aggregate of Touches ∪ Reads (rev 1); the state must be of the aggregate's state type. With a request scope,
    /// a seeded aggregate outside the scope is not loaded (the runner would not read it).
    /// </summary>
    public CommandContextDouble Seed<TState>(string aggregateId, TState state)
        where TState : class => Seed(aggregateId, state, SeededRev, nameof(state));

    private CommandContextDouble Seed(string aggregateId, object? state, long rev, string stateParameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentNullException.ThrowIfNull(state, stateParameter);
        if (!_aggregates.TryGetValue(aggregateId, out var aggregate))
        {
            throw new ArgumentException(
                $"Aggregate '{aggregateId}' is not declared in Touches or Reads of '{Descriptor.Operation}' ({string.Join(", ", _aggregates.Keys)}).",
                nameof(aggregateId));
        }

        if (!aggregate.StateType.IsInstanceOfType(state))
        {
            throw new ArgumentException(
                $"Aggregate '{aggregateId}' has state type {aggregate.StateType.Name}, not {state.GetType().Name}.", stateParameter);
        }

        return Configure(() => _seeds[aggregateId] = (state, rev));
    }

    /// <summary>
    /// A claim marker that already exists in the store: <c>TryClaimAsync</c> on it returns false and <c>TryClaimWithOwnerAsync</c>
    /// answers <see cref="ClaimOwner.Unknown"/> (no player recorded).
    /// </summary>
    public CommandContextDouble SeedClaim(string collection, string claimKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimKey);
        return Configure(() => _seededClaims[new DocumentKey(collection, claimKey)] = null);
    }

    /// <summary>
    /// A claim marker that already exists in the store, written for <paramref name="playerId"/> (slice 023 FR-050):
    /// <c>TryClaimWithOwnerAsync</c> answers <see cref="ClaimOwner.ThisPlayer"/> when it is the actor's player, otherwise
    /// <see cref="ClaimOwner.OtherPlayer"/>.
    /// </summary>
    public CommandContextDouble SeedClaim(string collection, string claimKey, string playerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        return Configure(() => _seededClaims[new DocumentKey(collection, claimKey)] = playerId);
    }

    public TState Get<TState>(string aggregateId)
        where TState : class => Surface.Get<TState>(aggregateId);

    public void Set<TState>(string aggregateId, TState state)
        where TState : class
    {
        var inner = Inner;
        Surface.Set(aggregateId, state);
        inner.TryGetNewState(aggregateId, out var json);
        var index = _writes.FindIndex(w => w.AggregateId == aggregateId);
        if (!CommitRules.ChangesState(_loaded![aggregateId], json))
        {
            // The runner compares the final state with the loaded one and skips the write (no revision bump).
            if (index >= 0)
            {
                _writes.RemoveAt(index);
            }

            return;
        }

        var write = new RecordedWrite(aggregateId, AggregateDocumentSerializer.DeserializeState(json, _aggregates[aggregateId]));
        if (index < 0)
        {
            _writes.Add(write);
        }
        else
        {
            _writes[index] = write;
        }
    }

    /// <summary>
    /// The latest state the handler set for <paramref name="aggregateId"/> in its buffer (<see cref="Writes"/>), or null when it never
    /// set it. The runner commits it only for an OK outcome without violations — use <see cref="PreviewCommit(ICommandOutcome)"/>.
    /// </summary>
    public TState? Written<TState>(string aggregateId)
        where TState : class => (TState?)_writes.Find(w => w.AggregateId == aggregateId)?.State;

    public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => TryClaimAsync(collection, claimKey, null);

    public async ValueTask<ClaimOwner> TryClaimWithOwnerAsync(string collection, string claimKey)
    {
        var owner = await Surface.TryClaimWithOwnerAsync(collection, claimKey);
        if (owner == ClaimOwner.Claimed)
        {
            _claims.Add(new RecordedClaim(collection, claimKey, new Dictionary<string, string>(StringComparer.Ordinal)));
        }

        return owner;
    }

    public async ValueTask<bool> TryClaimAsync(string collection, string claimKey, IReadOnlyDictionary<string, string>? attributes)
    {
        var claimed = await Surface.TryClaimAsync(collection, claimKey, attributes);
        if (claimed)
        {
            _claims.Add(new RecordedClaim(collection, claimKey, new Dictionary<string, string>(attributes ?? new Dictionary<string, string>(), StringComparer.Ordinal)));
        }

        return claimed;
    }

    public void AddOutbox(string kind, object payload) => Surface.AddOutbox(kind, payload);

    /// <summary>The runner's value; for an account initializer the writer's, scoped to the initializer's name.</summary>
    public string NewId(string purpose) => Surface.NewId(purpose);

    /// <summary>The runner's value; for an account initializer the writer's, scoped to the initializer's name.</summary>
    public long NewSeed(string purpose) => Surface.NewSeed(purpose);

    /// <summary>
    /// What the runner would refuse at commit (FR-026), checked with the runner's rules: uncatalogued or non-200 commit code; a
    /// written aggregate whose stored document would exceed its <c>HardBytes</c> (the runner rejects with
    /// <c>AGGREGATE_TOO_LARGE</c>; the runner's envelope and the aggregate's state format are measured); GM command without exactly
    /// one audit entry, non-GM command with one. Empty for a rejection or a committable outcome. Messages = runner messages. The
    /// result size and the receipt size are checked only by the overload that takes the result encoder: without the encoded result
    /// there is no receipt to measure.
    /// </summary>
    public IReadOnlyList<string> CheckCommit(ICommandOutcome outcome) => PreviewCommit(outcome).Violations;

    /// <summary>
    /// <see cref="CheckCommit(ICommandOutcome)"/> plus the resultCompact limit (<c>ResultCompactMaxBytes</c>, CMD-03) on the bytes
    /// <paramref name="encodeResult"/> returns for the outcome's result (pass the endpoint's mapping, e.g.
    /// <c>r =&gt; ToWire((MyResult)r).ToByteArray()</c> for the <c>toWire</c> given to <c>MapPlayerCommand</c>), and the receipt limit
    /// (<c>ReceiptMaxBytes</c>) on the receipt the runner would store, built with the runner's receipt builder (FR-034). Taken from
    /// the configuration: actor (id, type, player, game, environment, correlation id), request id, receipt id, config version,
    /// <c>At</c>, seeded revisions (<see cref="Seed{TState}(string, TState, long)"/>), claims and outbox. Placeholder: the request
    /// body hash (64 characters, as the runner's SHA-256 hex). Same configured values as the host give the same receipt size.
    /// </summary>
    public IReadOnlyList<string> CheckCommit(ICommandOutcome outcome, Func<object, byte[]> encodeResult) =>
        PreviewCommit(outcome, encodeResult).Violations;

    /// <summary>
    /// What the runner would commit for <paramref name="outcome"/> (slice 022, FG-036): <see cref="CommitPreview.Commits"/> is true for an
    /// OK outcome without a <see cref="CheckCommit(ICommandOutcome)"/> violation, and only then are <see cref="CommitPreview.Writes"/>,
    /// <see cref="CommitPreview.Outbox"/> (with the <c>dev_command</c> entry of a Dev command) and <see cref="CommitPreview.Claims"/>
    /// filled. A rejection commits nothing even when the handler wrote before rejecting (<see cref="Writes"/> still shows that buffer).
    /// Reports the stored document size of every written aggregate; result and receipt sizes need the overload with the encoder.
    /// Without the encoder the result and receipt limits are not checked: <see cref="CommitPreview.OutputLimitsChecked"/> is false and
    /// <see cref="CommitPreview.Commits"/> can be true for a command the runner refuses with <c>COMMAND_OUTPUT_TOO_LARGE</c>.
    /// The double's own <see cref="Outbox"/> is never changed.
    /// </summary>
    public CommitPreview PreviewCommit(ICommandOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return Preview(outcome, resultBytes: null);
    }

    /// <summary>
    /// <see cref="PreviewCommit(ICommandOutcome)"/> with the result encoder of <see cref="CheckCommit(ICommandOutcome, Func{object, byte[]})"/>
    /// (slice 022, FG-035): also reports <see cref="CommitPreview.ResultBytes"/> and <see cref="CommitPreview.ReceiptBytes"/>, measured with
    /// the runner's receipt builder from the same inputs, so they equal what the host stores for the same configured values; the
    /// violations are those of that <c>CheckCommit</c> overload. Sizes are reported even when a rule is broken.
    /// </summary>
    public CommitPreview PreviewCommit(ICommandOutcome outcome, Func<object, byte[]> encodeResult)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(encodeResult);
        return Preview(outcome, outcome.IsOk ? encodeResult(outcome.Result!) : null);
    }

    /// <summary>The one measuring path of <c>CheckCommit</c> and <c>PreviewCommit</c> (FR-032).</summary>
    private CommitPreview Preview(ICommandOutcome outcome, byte[]? resultBytes)
    {
        var registration = _registration ?? throw new InvalidOperationException(
            $"The double of account initializer '{_initializer!.Registration.Name}' previews with PreviewAccountCreation() and checks with " +
            "CheckAccountCreation(), not PreviewCommit or CheckCommit.");
        if (_pendingScope is not null)
        {
            // A scope of WithScopeOf is resolved when the double freezes: measure on it even if the handler made no context call.
            _ = Inner;
        }

        if (!outcome.IsOk)
        {
            return CommitPreview.Rejected;
        }

        // The runner's order: code, result size, aggregate sizes (Touches order), audit, receipt size.
        var violations = new List<string?>
        {
            CommitRules.CheckCode(registration, _registry, outcome.Error),
            resultBytes is { } bytes ? CommitRules.CheckResultSize(Descriptor.Operation, bytes.Length, _commands)?.Line : null,
        };
        var (writes, sizes) = MeasureWrites((loaded, size) => violations.Add(CommitRules.CheckAggregateSize(Descriptor.Operation, loaded.Descriptor, size)));
        violations.Add(CommitRules.CheckAudit(Descriptor, Outbox));

        // The runner adds the dev_command record of a Dev command after the audit check and before the receipt (slice 021 FR-006):
        // a copy holds it, so Outbox keeps what the handler added (021 review r1 m2, r2 m2).
        IReadOnlyList<OutboxEntry> outbox = Descriptor.Profile == SecurityProfile.Dev ? [.. Outbox, DevCommandEntry()] : [.. Outbox];
        int? receiptBytes = null;
        if (resultBytes is not null)
        {
            receiptBytes = MeasureReceipt(Descriptor.Operation, BodyHashPlaceholder, outcome.Error ?? CoreErrorCodes.Ok, resultBytes, writes, outbox);
            violations.Add(CommitRules.CheckReceiptSize(Descriptor.Operation, receiptBytes.Value, _commands)?.Line);
        }

        return Previewed(violations, outbox, resultBytes?.Length, receiptBytes, sizes, outputLimitsChecked: resultBytes is not null);
    }

    /// <summary>
    /// The aggregates the runner would write (Touches order) with their receipt revision and stored document size; calls
    /// <paramref name="check"/> with each measured size.
    /// </summary>
    private (List<ReceiptAggregate> Writes, List<AggregateSizePreview> Sizes) MeasureWrites(Action<LoadedAggregate, int> check)
    {
        var writes = new List<ReceiptAggregate>();
        var sizes = new List<AggregateSizePreview>();
        foreach (var aggregateId in Descriptor.Touches)
        {
            if (_inner is not null && _inner.TryGetNewState(aggregateId, out var json) && CommitRules.ChangesState(_loaded![aggregateId], json))
            {
                var loaded = _loaded[aggregateId];
                var size = CommitRules.AggregateDocumentBytes(loaded, json, _now);
                check(loaded, size);
                sizes.Add(new AggregateSizePreview(aggregateId, size, loaded.Descriptor.WarnBytes, loaded.Descriptor.HardBytes));
                writes.Add(new ReceiptAggregate(aggregateId, loaded.Rev + 1));
            }
        }

        return (writes, sizes);
    }

    /// <summary>The preview of an OK run: the committed lists only when no rule line was found; sizes always.</summary>
    private CommitPreview Previewed(
        List<string?> violations,
        IReadOnlyList<OutboxEntry> outbox,
        int? resultBytes,
        int? receiptBytes,
        List<AggregateSizePreview> sizes,
        bool outputLimitsChecked)
    {
        string[] lines = [.. violations.OfType<string>()];
        var commits = lines.Length == 0;
        return new CommitPreview(
            commits,
            lines,
            commits ? [.. _writes] : [],
            commits ? outbox : [],
            commits ? [.. _claims] : [],
            resultBytes,
            receiptBytes,
            sizes,
            outputLimitsChecked);
    }

    private CommandContext Inner => _inner ??= CreateInner();

    /// <summary>
    /// The runner's <c>dev_command</c> entry, serialized by the runner's own context code: a scratch context takes the event and the
    /// entry gets the next index of this double's outbox.
    /// </summary>
    private OutboxEntry DevCommandEntry()
    {
        var scratch = new CommandContext(
            _actor,
            _now,
            _config,
            new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal),
            Descriptor,
            new DetachedTransaction(_seededClaims),
            ReceiptId,
            bound: _descriptor);
        scratch.AddAnalyticsEvent(
            DevCommandAnalytics.DevCommand,
            DevCommandAnalytics.Fields(Descriptor.Operation, _actor.ActorType, _actor.ActorId, _actor.PlayerId ?? string.Empty));
        return scratch.Outbox[0] with { EntryId = $"{ReceiptId}:{Outbox.Count}" };
    }

    /// <summary>What the code under test calls: the runner's context, or for an initializer the writer's view over it.</summary>
    private ICommandContext Surface => (ICommandContext?)View ?? Inner;

    private CommandContext CreateInner()
    {
        var playerId = _actor.PlayerId
            ?? throw new InvalidOperationException($"The actor {_actor.ActorId} of '{Descriptor.Operation}' has no target player.");
        if (_pendingScope is { } pending)
        {
            // Slice 024 FR-016: resolved once, at freeze, with the configured config (the runner resolves once per execution).
            _effective = ApplyScope(pending.Resolve(_config), pending.ResolverType);
            _pendingScope = null;
        }

        // The runner loads Touches ∪ Reads of the effective descriptor in that order (the bound's order for a scope).
        var loaded = new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal);
        foreach (var aggregateId in Descriptor.Touches.Concat(Descriptor.Reads).Distinct(StringComparer.Ordinal))
        {
            var aggregate = _aggregates[aggregateId];
            loaded[aggregateId] = _seeds.TryGetValue(aggregateId, out var seeded) ? Existing(aggregate, playerId, seeded.State, seeded.Rev) : Missing(aggregate, playerId);
        }

        _loaded = loaded;
        var inner = new CommandContext(_actor, _now, _config, loaded, Descriptor, new DetachedTransaction(_seededClaims), ReceiptId, bound: _descriptor);
        if (_initializer is not null)
        {
            _view = new InitializerContext(inner, _initializer.Registration, new Dictionary<string, string>(StringComparer.Ordinal));
        }

        return inner;
    }

    /// <summary>Like the runner's load of a missing document: the descriptor's default state at rev 0.</summary>
    private static LoadedAggregate Missing(PlayerAggregateDescriptor aggregate, string playerId)
    {
        var state = aggregate.CreateDefault();
        return new LoadedAggregate(aggregate, playerId, null, 0, aggregate.SchemaVersion, false, state, AggregateDocumentSerializer.SerializeState(state, aggregate));
    }

    /// <summary>A stored document at the seeded revision holding the canonical JSON of the seeded state.</summary>
    private LoadedAggregate Existing(PlayerAggregateDescriptor aggregate, string playerId, object seeded, long rev)
    {
        var json = AggregateDocumentSerializer.SerializeState(seeded, aggregate);
        var document = new StoredDocument(
            AggregateDocumentSerializer.KeyFor(aggregate, playerId),
            new JsonObject
            {
                ["schemaVersion"] = aggregate.SchemaVersion,
                ["rev"] = rev,
                ["updatedAtUtc"] = AggregateDocumentSerializer.FormatTime(_now),
                ["state"] = JsonNode.Parse(json),
            },
            handle: null);
        var state = AggregateDocumentSerializer.DeserializeState(json, aggregate);
        return new LoadedAggregate(aggregate, playerId, document, rev, aggregate.SchemaVersion, false, state, json);
    }

    /// <summary>The runner's scope rule (slice 024 FR-004): the effective descriptor, or the runner's line as an exception.</summary>
    private CommandDescriptor ApplyScope(CommandScope? scope, Type resolverType)
    {
        _ = RegistrationForScope();
        return CommandScopes.TryApply(_descriptor, scope, out var problem)
            ?? throw new InvalidOperationException(CommandScopes.Violation(_descriptor.Operation, resolverType, problem!));
    }

    /// <summary>Only a command has a request scope; an account initializer runs on its touches.</summary>
    private CommandRegistration RegistrationForScope() =>
        _registration ?? throw new InvalidOperationException(
            $"The double of account initializer '{_initializer!.Registration.Name}' has no request scope: WithScope and WithScopeOf are for commands.");

    private CommandContextDouble Configure(Action change)
    {
        if (_inner is not null)
        {
            throw new InvalidOperationException(
                $"CommandContextDouble for '{Descriptor.Operation}' is already in use: configure the double before running the handler.");
        }

        change();
        return this;
    }

    private static ActorContext PlayerActor(string playerId) =>
        new(playerId, ActorType.Player, playerId, TestScope, TestScope, new HashSet<string>(StringComparer.Ordinal), DefaultRequestId);

    private static ActorContext GmActor(string staffId, string targetPlayerId, IEnumerable<string> permissions) =>
        new(staffId, ActorType.Gm, targetPlayerId, TestScope, TestScope, new HashSet<string>(permissions, StringComparer.Ordinal), DefaultRequestId);
}
