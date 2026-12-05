using System.Text.Json.Nodes;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;

namespace GameServer.TestKit;

/// <summary>
/// What a stored source document becomes after a split (slice 026 FR-072): the source upgraded to its code version, and the state each
/// split target starts from at its code version (null = the target's default: the split function returned null or the source had nothing
/// to move).
/// </summary>
/// <param name="Source">The source state at its code version (canonical JSON of the state type, as the host stores it).</param>
/// <param name="Targets">Each split target of the source, in registration order, with its split state at its code version or null.</param>
public sealed record SplitPreview(JsonObject Source, IReadOnlyDictionary<string, JsonObject?> Targets);

/// <summary>
/// Checks of an aggregate's evolution without host or store (slice 026). <see cref="Split"/> runs the host's serializer on one stored
/// source document, so a game test can assert that every member of the old document lands in exactly one place.
/// </summary>
public static class AggregateEvolutionCheck
{
    private const string PlayerId = "p_check";
    private static readonly DateTimeOffset StoredAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The split of a <paramref name="sourceAggregateId"/> document stored at <paramref name="storedSchemaVersion"/> with
    /// <paramref name="storedState"/>: the host's read of the source (its upgraders) and of each absent split target (FR-011). Throws
    /// <see cref="InvalidOperationException"/> with the startup lines of an invalid split declaration (FR-003, FR-004),
    /// <see cref="ArgumentException"/> when no given module registers the source or the source has no split target, and the host's
    /// exception for a document the host cannot read (an upgrader or a split function that throws, a version ahead of the code).
    /// </summary>
    public static SplitPreview Split(string sourceAggregateId, int storedSchemaVersion, JsonObject storedState, params IGameModule[] modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAggregateId);
        ArgumentOutOfRangeException.ThrowIfLessThan(storedSchemaVersion, 1);
        ArgumentNullException.ThrowIfNull(storedState);
        ArgumentNullException.ThrowIfNull(modules);
        var registry = new ModuleRegistry();
        foreach (var module in modules)
        {
            ArgumentNullException.ThrowIfNull(module, nameof(modules));
            registry.Add(module, serviceOnly: false);
        }

        if (registry.SplitErrors() is { Count: > 0 } errors)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }

        if (!registry.Aggregates.TryGetValue(sourceAggregateId, out var source))
        {
            throw new ArgumentException(
                $"Aggregate '{sourceAggregateId}' is not registered by the given modules. Fix: pass the module that registers it.", nameof(sourceAggregateId));
        }

        var targets = registry.Splits.TargetsOf(sourceAggregateId);
        if (targets.Count == 0)
        {
            throw new ArgumentException(
                $"Aggregate '{sourceAggregateId}' is not the source of a split: no given aggregate declares SplitFrom it. " +
                "Fix: pass the module of the split targets.",
                nameof(sourceAggregateId));
        }

        using var metrics = new PlatformMetrics();
        var serializer = new AggregateDocumentSerializer(metrics);
        var key = AggregateDocumentSerializer.KeyFor(source, PlayerId);
        var document = new StoredDocument(
            key,
            new JsonObject
            {
                ["schemaVersion"] = storedSchemaVersion,
                ["rev"] = 1,
                ["updatedAtUtc"] = AggregateDocumentSerializer.FormatTime(StoredAt),
                ["state"] = storedState.DeepClone(),
            },
            handle: null);
        var upgraded = serializer.Load(source, PlayerId, document);
        var split = new AggregateSplitInput(source, document);
        var states = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var loaded = serializer.Load(target, PlayerId, null, split);
            states[target.AggregateId] = loaded.FromSplit ? JsonNode.Parse(loaded.StateJson)!.AsObject() : null;
        }

        return new SplitPreview(JsonNode.Parse(upgraded.StateJson)!.AsObject(), states);
    }
}
