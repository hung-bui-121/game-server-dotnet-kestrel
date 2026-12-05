using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Commands;

/// <summary>
/// <see cref="ICommandContext"/> of one transaction attempt. Buffers state changes, claim markers and
/// outbox entries; the runner writes them only if the handler succeeds.
/// </summary>
internal sealed partial class CommandContext : ICommandContext
{
    /// <summary>
    /// <see cref="Exception.Data"/> key set on an exception of a transaction call this context made on behalf of the handler or
    /// initializer: it is the store's failure, so a catch around module code lets it reach the store unchanged (T082 M1).
    /// </summary>
    internal const string StoreFailureKey = "GameServer.StoreFailure";

    private readonly IReadOnlyDictionary<string, LoadedAggregate> _loaded;
    private readonly CommandDescriptor _descriptor;

    /// <summary>The command's bound when <see cref="_descriptor"/> is a narrower request scope (slice 024 FR-007); null when unscoped.</summary>
    private readonly CommandDescriptor? _bound;
    private readonly ITransactionContext _transaction;
    private readonly string _receiptId;
    private readonly IReadOnlySet<string>? _collections;
    private readonly Dictionary<string, byte[]> _newStates = new(StringComparer.Ordinal);
    private readonly Dictionary<DocumentKey, JsonObject> _claims = [];
    private readonly List<OutboxEntry> _outbox = [];

    /// <param name="collections">
    /// The host's provisioned collections (<see cref="Registry.ModuleRegistry.ProvisionedCollections"/>): a claim outside them fails
    /// before the transaction read. Null skips that check (the test kit's double, which has no registry).
    /// </param>
    /// <param name="bound">
    /// The command's bound when <paramref name="descriptor"/> is the effective scope of a scoped command (slice 024 FR-007): the DAT-09 and
    /// DAT-11 messages then name the scope and the bound. Null (or the descriptor itself) keeps the messages of an unscoped command.
    /// </param>
    /// <param name="counterparty">The counterparty of this execution as loaded for the attempt (slice 028); null = none.</param>
    public CommandContext(
        ActorContext actor,
        DateTimeOffset now,
        IGameConfig config,
        IReadOnlyDictionary<string, LoadedAggregate> loaded,
        CommandDescriptor descriptor,
        ITransactionContext transaction,
        string receiptId,
        IReadOnlySet<string>? collections = null,
        CommandDescriptor? bound = null,
        CounterpartyView? counterparty = null)
    {
        _counterparty = counterparty;
        Actor = actor;
        Now = now;
        Config = config;
        _loaded = loaded;
        _descriptor = descriptor;
        _transaction = transaction;
        _receiptId = receiptId;
        _collections = collections;
        _bound = ReferenceEquals(bound, descriptor) ? null : bound;
        Scope = _bound is null ? null : new CommandScope(descriptor.Touches, descriptor.Reads);
    }

    public ActorContext Actor { get; }

    public DateTimeOffset Now { get; }

    public string ConfigVersion => Config.ConfigVersion;

    public IGameConfig Config { get; }

    /// <summary>The effective scope of a scoped command (the descriptor this context runs on); null when unscoped (024 review N4).</summary>
    public CommandScope? Scope { get; }

    public IReadOnlyDictionary<DocumentKey, JsonObject> Claims => _claims;

    public IReadOnlyList<OutboxEntry> Outbox => _outbox;

    public TState Get<TState>(string aggregateId)
        where TState : class
    {
        var loaded = GetLoaded<TState>(aggregateId);
        var json = _newStates.TryGetValue(aggregateId, out var changed) ? changed : loaded.StateJson;
        return (TState)AggregateDocumentSerializer.DeserializeState(json, loaded.Descriptor);
    }

    public void Set<TState>(string aggregateId, TState state)
        where TState : class
    {
        var loaded = GetLoaded<TState>(aggregateId);
        if (!_descriptor.Touches.Contains(aggregateId, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' wrote aggregate '{aggregateId}' which is not declared in Touches (DAT-09).{ScopeSuffix()}");
        }

        _newStates[aggregateId] = AggregateDocumentSerializer.SerializeState(state, loaded.Descriptor);
    }

    /// <summary>
    /// Slice 026 FR-051, FR-052: from the aggregate as loaded for this attempt (a <see cref="Set{TState}"/> does not change it); a hidden
    /// source or a probe is not declared, so it throws the DAT-11 line like <see cref="Get{TState}"/>.
    /// </summary>
    public AggregatePresence Presence(string aggregateId)
    {
        var loaded = GetLoaded<object>(aggregateId);
        return new AggregatePresence(loaded.Exists, loaded.Rev, loaded.FromSplit);
    }

    public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => TryClaimAsync(collection, claimKey, null);

    public async ValueTask<bool> TryClaimAsync(string collection, string claimKey, IReadOnlyDictionary<string, string>? attributes) =>
        await ClaimAsync(collection, claimKey, attributes) == ClaimOwner.Claimed;

    public ValueTask<ClaimOwner> TryClaimWithOwnerAsync(string collection, string claimKey) => ClaimAsync(collection, claimKey, null);

    /// <summary>
    /// Reserves the marker, or reports who holds it (FR-050): the <c>playerId</c> the marker was written with (a purge rewrites it to the
    /// anonymous id, so a deleted account's marker reads as another player's); a marker without one is <see cref="ClaimOwner.Unknown"/>.
    /// </summary>
    internal async ValueTask<ClaimOwner> ClaimAsync(string collection, string claimKey, IReadOnlyDictionary<string, string>? attributes)
    {
        var key = ClaimKeyFor(collection, claimKey);
        if (_claims.ContainsKey(key))
        {
            // Reserved earlier by this command, for this actor's player.
            return ClaimOwner.ThisPlayer;
        }

        EnsureOneOperation(key);
        EnsureMarkerBudget();
        if (await ReadMarkerAsync(key) is { } marker)
        {
            return OwnerOf(marker);
        }

        // Slice 019 FR-023: only what a reader uses. playerId: the account purge finds and anonymizes markers by it (reference
        // index); receiptId: links the marker to the command's analytics records and audit. The key, game, environment and time
        // are not stored (the key and the scope already say them; markers of v0.7.0 keep theirs and read the same).
        _claims[key] = new JsonObject
        {
            ["receiptId"] = _receiptId,
            ["playerId"] = Actor.PlayerId,
        };
        if (attributes is { Count: > 0 })
        {
            var node = new JsonObject();
            foreach (var (name, value) in attributes)
            {
                node[name] = value;
            }

            _claims[key]["attributes"] = node;
        }

        return ClaimOwner.Claimed;
    }

    public void AddOutbox(string kind, object payload)
    {
        var node = JsonSerializer.SerializeToNode(payload, payload.GetType(), GameServerJson.Options);
        _outbox.Add(new OutboxEntry($"{_receiptId}:{_outbox.Count}", kind, node));
    }

    public string NewId(string purpose)
    {
        var hash = Hash(purpose);
        return Convert.ToHexStringLower(hash.AsSpan(0, 10));
    }

    public long NewSeed(string purpose) => BinaryPrimitives.ReadInt64LittleEndian(Hash("seed|" + purpose));

    private byte[] Hash(string purpose) => SHA256.HashData(Encoding.UTF8.GetBytes(_receiptId + "|" + purpose));

    private ClaimOwner OwnerOf(StoredDocument marker)
    {
        var owner = marker.Content["playerId"] is JsonValue value && value.TryGetValue<string>(out var playerId) ? playerId : null;
        if (string.IsNullOrEmpty(owner))
        {
            return ClaimOwner.Unknown;
        }

        return string.Equals(owner, Actor.PlayerId, StringComparison.Ordinal) ? ClaimOwner.ThisPlayer : ClaimOwner.OtherPlayer;
    }

    /// <summary>
    /// The key of a claim marker, after the collection rules (no receipt or <c>pa_*</c> collection, a declared collection, a non-empty key).
    /// Module bugs fail here, before the transaction read, so they are never mistaken for the store's failure (T082 round 2, m1).
    /// </summary>
    private DocumentKey ClaimKeyFor(string collection, string claimKey)
    {
        if (collection == ReceiptDocument.Collection || collection.StartsWith("pa_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Claim markers cannot live in collection '{collection}'.");
        }

        if (_collections is not null && !_collections.Contains(collection))
        {
            throw new InvalidOperationException(
                $"Claim markers cannot live in collection '{collection}': no module declares it (DAT-07). Fix: declare it in ModuleDescriptor.Collections.");
        }

        if (string.IsNullOrEmpty(claimKey))
        {
            throw new InvalidOperationException($"Claim key in collection '{collection}' is empty. Fix: pass a non-empty claim key.");
        }

        return new DocumentKey(collection, claimKey);
    }

    /// <summary>Inserted and reassigned markers share <see cref="CommandDescriptor.MaxClaimMarkers"/> (DAT-04, slice 028 FR-010).</summary>
    private void EnsureMarkerBudget()
    {
        if (_claims.Count + (_reassigned?.Count ?? 0) >= _descriptor.MaxClaimMarkers)
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' exceeded MaxClaimMarkers = {_descriptor.MaxClaimMarkers} (DAT-04).");
        }
    }

    /// <summary>The marker under <paramref name="key"/> read in the transaction; a store failure is marked as such.</summary>
    private async ValueTask<StoredDocument?> ReadMarkerAsync(DocumentKey key)
    {
        try
        {
            return (await _transaction.GetManyAsync([key]))[0];
        }
        catch (Exception ex)
        {
            ex.Data[StoreFailureKey] = true;
            throw;
        }
    }

    /// <summary>True for an exception of a transaction call made through a context (<see cref="StoreFailureKey"/>).</summary>
    internal static bool IsStoreFailure(Exception exception) => exception.Data[StoreFailureKey] is true;

    /// <summary>New serialized state of an aggregate if the handler called <see cref="Set{TState}"/>.</summary>
    public bool TryGetNewState(string aggregateId, out byte[] json) => _newStates.TryGetValue(aggregateId, out json!);

    /// <summary>Slice 024 FR-007: what a scoped command's request may use and what the command declares; empty when unscoped.</summary>
    private string ScopeSuffix() =>
        _bound is null
            ? string.Empty
            : $" It is outside this request's scope ({CommandScopes.Describe(_descriptor.Touches, _descriptor.Reads)}); the command's bound is " +
              $"{CommandScopes.Describe(_bound.Touches, _bound.Reads)}.";

    private LoadedAggregate GetLoaded<TState>(string aggregateId)
    {
        if (!_loaded.TryGetValue(aggregateId, out var loaded))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' accessed aggregate '{aggregateId}' which is not declared in Touches or Reads (DAT-11).{ScopeSuffix()}");
        }

        if (!typeof(TState).IsAssignableFrom(loaded.Descriptor.StateType))
        {
            throw new InvalidOperationException(
                $"Aggregate '{aggregateId}' has state type {loaded.Descriptor.StateType.Name}, not {typeof(TState).Name}.");
        }

        return loaded;
    }
}
