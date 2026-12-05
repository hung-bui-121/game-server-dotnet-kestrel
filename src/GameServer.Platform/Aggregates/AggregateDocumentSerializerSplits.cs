using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Aggregates;

/// <summary>The split state of a target without a document (slice 026 FR-011) and the carried entries of a source (FR-022).</summary>
public sealed partial class AggregateDocumentSerializer
{
    private const string SplitsField = "splits";
    private const string EntryVersionField = "schemaVersion";
    private const string EntryStateField = "state";

    /// <summary>
    /// FR-011, the one implementation: source absent → default; source stored at or below <see cref="AggregateSplit.SourceSchemaVersion"/> →
    /// source upgraders up to it, <see cref="AggregateSplit.InitialState"/>, target upgraders; source newer → its carried entry for the target
    /// (target upgraders) or the default. Rev 0, no document; <see cref="LoadedAggregate.FromSplit"/> unless the result is the default.
    /// A source failure never reports the source (it may not even be requested): only the target's failure is returned.
    /// </summary>
    private AggregateReadFailure? ReadSplit(PlayerAggregateDescriptor target, string playerId, AggregateSplitInput input, out LoadedAggregate? loaded) =>
        ReadSplit(target, playerId, input, countRead: true, out loaded);

    /// <summary>
    /// The split state of an absent target a writer carries into its source (FR-021, FR-024): <see cref="ReadSplit(PlayerAggregateDescriptor,
    /// string, AggregateSplitInput, out LoadedAggregate?)"/> without counting <c>aggregate_split_reads_total</c>, which counts reads shown to a
    /// reader, not the planning of a commit (026 review r1 m5). A state that cannot be built is reported once and thrown as the target's
    /// typed read failure (never drop the moved part).
    /// </summary>
    internal LoadedAggregate LoadCarry(PlayerAggregateDescriptor target, string playerId, AggregateSplitInput input)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(input);
        var failure = ReadSplit(target, playerId, input, countRead: false, out var loaded);
        if (loaded is not null)
        {
            return loaded;
        }

        var reported = failure ?? throw new InvalidOperationException($"Splitting '{target.AggregateId}' of {playerId} gave neither a state nor a failure.");
        _failures.Report(reported);
        throw reported.ToException();
    }

    /// <summary>
    /// 026 review r1 m3: a source document carries an entry for <paramref name="targetId"/>, which is no longer a declared split target of
    /// <paramref name="source"/> (its <c>SplitFrom</c> was removed while entries remained). Writing the source would drop the entry, the only
    /// copy of that part of the player's data: the write fails with <c>split_failed</c> on the undeclared target, reported once, nothing
    /// committed. Fix: declare the split again, run the bulk upgrade of the source until the census shows <c>carrying none</c>, then remove it.
    /// </summary>
    internal GameServerException UndeclaredCarry(PlayerAggregateDescriptor source, string targetId, string playerId, int entrySchemaVersion)
    {
        ArgumentNullException.ThrowIfNull(source);
        var failure = new AggregateReadFailure(
            targetId, playerId, AggregateReadFailureReason.SplitFailed, typeof(InvalidOperationException).FullName!, entrySchemaVersion, 0);
        _failures.Report(failure);
        return failure.ToException();
    }

    /// <summary>
    /// 026 review r1 M1: true when an absent split target would read as its default only because its source, stored past
    /// <see cref="AggregateSplit.SourceSchemaVersion"/> (and not ahead of the code), carries no entry for it. That is the player's true state
    /// when the split state was the default, and also what a read outside a transaction sees between the per-document commit of a transaction
    /// that inserted the target and rewrote the source: the caller re-reads such pairs inside a transaction. A damaged source envelope is false
    /// (the load reports it). Allocates nothing.
    /// </summary>
    internal static bool IsUncarriedSplit(PlayerAggregateDescriptor target, PlayerAggregateDescriptor source, StoredDocument? targetDocument, StoredDocument? sourceDocument)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        if (targetDocument is not null || sourceDocument is null || target.SplitFrom is not { } split)
        {
            return false;
        }

        var content = sourceDocument.Content;
        int version;
        try
        {
            version = JsonNumbers.ToInt32(content["schemaVersion"]) ?? 1;
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return false;
        }

        return version > split.SourceSchemaVersion
            && version <= source.SchemaVersion
            && content[SplitsField] switch
            {
                null => true,
                JsonObject entries => !entries.ContainsKey(target.AggregateId),
                _ => false,
            };
    }

    /// <summary>
    /// 026 review r2 M1: the envelope's <c>updatedAtUtc</c> (the time of the attempt that wrote the document); false when it is absent or
    /// cannot be parsed (the caller then treats the document as freshly written).
    /// </summary>
    internal static bool TryReadUpdatedAt(StoredDocument document, out DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(document);
        updatedAt = default;
        return document.Content["updatedAtUtc"] is JsonValue value
            && value.TryGetValue<string>(out var text)
            && DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out updatedAt);
    }

    private AggregateReadFailure? ReadSplit(
        PlayerAggregateDescriptor target,
        string playerId,
        AggregateSplitInput input,
        bool countRead,
        out LoadedAggregate? loaded)
    {
        loaded = null;
        var split = target.SplitFrom!;
        var source = input.Source;
        if (input.SourceDocument is not { } document)
        {
            loaded = Default(target, playerId);
            return null;
        }

        var content = document.Content;
        int version;
        try
        {
            version = JsonNumbers.ToInt32(content["schemaVersion"]) ?? 1;
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return SplitFailure(target, playerId, ex.GetType());
        }

        if (version > source.SchemaVersion)
        {
            // The source was written by newer code: so may the target be soon (deploy order, retryable), never a default.
            return new AggregateReadFailure(target.AggregateId, playerId, AggregateReadFailureReason.VersionAhead, string.Empty, version, source.SchemaVersion);
        }

        JsonObject? state;
        int stateVersion;
        try
        {
            if (version <= split.SourceSchemaVersion)
            {
                state = InitialState(source, split, content, version);
                stateVersion = split.InitialSchemaVersion;
            }
            else
            {
                if (!TryReadCarried(content[SplitsField], out var carried))
                {
                    return SplitFailure(target, playerId, typeof(JsonException));
                }

                var entry = carried.GetValueOrDefault(target.AggregateId);
                if (entry is not null && entry.SchemaVersion > target.SchemaVersion)
                {
                    return new AggregateReadFailure(
                        target.AggregateId, playerId, AggregateReadFailureReason.VersionAhead, string.Empty, entry.SchemaVersion, target.SchemaVersion);
                }

                state = (JsonObject?)entry?.State.DeepClone();
                stateVersion = entry?.SchemaVersion ?? target.SchemaVersion;
            }

            if (state is null)
            {
                loaded = Default(target, playerId);
                return null;
            }

            state = Upgrade(target, state, stateVersion);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // Game code (source upgraders, InitialState, target upgraders) may throw anything: only its type is kept (API-04).
            return SplitFailure(target, playerId, ex.GetType());
        }

        object typed;
        byte[] canonical;
        try
        {
            typed = DeserializeState(JsonSerializer.SerializeToUtf8Bytes(state, GameServerJson.Options), target);
            canonical = SerializeState(typed, target);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return SplitFailure(target, playerId, ex.GetType());
        }

        if (countRead)
        {
            _metrics.AggregateSplitRead(target.AggregateId);
        }

        loaded = new LoadedAggregate(target, playerId, null, 0, target.SchemaVersion, false, typed, canonical, fromSplit: true);
        return null;
    }

    /// <summary>The source state upgraded to <see cref="AggregateSplit.SourceSchemaVersion"/>, then <see cref="AggregateSplit.InitialState"/>.</summary>
    private static JsonObject? InitialState(PlayerAggregateDescriptor source, AggregateSplit split, JsonObject content, int version)
    {
        if (content["state"] is not JsonObject stored)
        {
            throw new JsonException($"The state of '{source.AggregateId}' is not a JSON object.");
        }

        var state = (JsonObject)stored.DeepClone();
        for (var v = version; v < split.SourceSchemaVersion; v++)
        {
            state = Step(source, state, v);
        }

        return split.InitialState(state);
    }

    /// <summary>Runs <paramref name="descriptor"/>'s upgraders from <paramref name="fromVersion"/> to its code version.</summary>
    private static JsonObject Upgrade(PlayerAggregateDescriptor descriptor, JsonObject state, int fromVersion)
    {
        for (var v = fromVersion; v < descriptor.SchemaVersion; v++)
        {
            state = Step(descriptor, state, v);
        }

        return state;
    }

    private static JsonObject Step(PlayerAggregateDescriptor descriptor, JsonObject state, int fromVersion)
    {
        var upgrader = descriptor.Upgraders.FirstOrDefault(u => u.FromVersion == fromVersion)
            ?? throw new InvalidOperationException($"No upgrader from schemaVersion {fromVersion} of '{descriptor.AggregateId}'.");
        return upgrader.Upgrade(state)
            ?? throw new InvalidOperationException($"The upgrader from schemaVersion {fromVersion} of '{descriptor.AggregateId}' returned null.");
    }

    private static LoadedAggregate Default(PlayerAggregateDescriptor descriptor, string playerId)
    {
        var initial = descriptor.CreateDefault();
        return new LoadedAggregate(descriptor, playerId, null, 0, descriptor.SchemaVersion, false, initial, SerializeState(initial, descriptor));
    }

    private static AggregateReadFailure SplitFailure(PlayerAggregateDescriptor target, string playerId, Type exceptionType) =>
        new(target.AggregateId, playerId, AggregateReadFailureReason.SplitFailed, exceptionType.FullName ?? exceptionType.Name, 0, target.SchemaVersion);

    /// <summary>FR-015: a reader that forgot the source would show the default instead of the player's data; it fails loudly instead.</summary>
    private static InvalidOperationException MissingSource(PlayerAggregateDescriptor target) =>
        new($"Aggregate '{target.AggregateId}' is split from '{target.SplitFrom!.SourceAggregateId}': read it with its source (AggregateReadSet). " +
            "Fix: read player aggregates through PlayerSnapshotReader, the command runner or the test kit, or pass the AggregateSplitInput (slice 026 FR-015).");

    /// <summary>
    /// The envelope of a stored document, without reading its state (slice 026 census and bulk upgrade, FR-061): <c>schemaVersion</c> (1 when
    /// absent, as the loader) and the targets of its carried entries. False for what the loader reports <c>unreadable</c> before any upgrader
    /// runs: a version that is not a number, a <c>state</c> that is not an object, a damaged <c>splits</c> field.
    /// </summary>
    internal static bool TryReadEnvelope(JsonObject content, out int schemaVersion, out IReadOnlyCollection<string> carriedTargets)
    {
        ArgumentNullException.ThrowIfNull(content);
        schemaVersion = 0;
        carriedTargets = [];
        try
        {
            schemaVersion = JsonNumbers.ToInt32(content["schemaVersion"]) ?? 1;
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return false;
        }

        if (content["state"] is not JsonObject || !TryReadCarried(content[SplitsField], out var carried))
        {
            return false;
        }

        carriedTargets = [.. carried.Keys];
        return true;
    }

    /// <summary>
    /// The entries of a <c>splits</c> field: absent or null → none; an object of <c>{schemaVersion ≥ 1, state: object}</c> per target →
    /// those; anything else → false (damage).
    /// </summary>
    private static bool TryReadCarried(JsonNode? node, out IReadOnlyDictionary<string, CarriedSplit> carried)
    {
        // Every load reads the field: a document without it (every game without a split) shares one empty instance (026 review r1 m4).
        carried = LoadedAggregate.NoCarriedSplits;
        if (node is null)
        {
            return true;
        }

        if (node is not JsonObject entries)
        {
            return false;
        }

        var result = new Dictionary<string, CarriedSplit>(StringComparer.Ordinal);
        foreach (var (target, value) in entries)
        {
            int? version;
            try
            {
                version = JsonNumbers.ToInt32(value?[EntryVersionField]);
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                return false;
            }

            if (value is not JsonObject || version is not >= 1 || value[EntryStateField] is not JsonObject state)
            {
                return false;
            }

            result[target] = new CarriedSplit(version.Value, state);
        }

        carried = result;
        return true;
    }

    /// <summary>The <c>splits</c> field of <paramref name="splits"/>, targets in ordinal order (FR-022).</summary>
    private static JsonObject CarriedNode(IReadOnlyDictionary<string, CarriedSplit> splits)
    {
        var node = new JsonObject();
        foreach (var (target, entry) in splits.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            node[target] = new JsonObject
            {
                [EntryVersionField] = entry.SchemaVersion,
                [EntryStateField] = entry.State.DeepClone(),
            };
        }

        return node;
    }
}
