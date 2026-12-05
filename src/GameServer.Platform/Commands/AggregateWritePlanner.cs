using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;

namespace GameServer.Platform.Commands;

/// <summary>What one command attempt read and set, for <see cref="AggregateWritePlanner"/> (the runner and the test kit build it alike).</summary>
/// <param name="Touches">The effective Touches, in the command's order.</param>
/// <param name="Loaded">The loaded aggregates (Touches and Reads; no hidden source, no probe).</param>
/// <param name="ProbedExists">Probed split targets (FR-020): target id → a document exists. Empty for a writer that does not probe.</param>
/// <param name="NewState">The state the handler set for an aggregate (canonical JSON), or null.</param>
/// <param name="Splits">The game's split plan.</param>
/// <param name="Serializer">Builds the split state of a probed or unknown absent target from its source's document.</param>
/// <param name="Now">The attempt's time (the documents' <c>updatedAtUtc</c>).</param>
internal sealed record AggregateWriteInput(
    IReadOnlyList<string> Touches,
    IReadOnlyDictionary<string, LoadedAggregate> Loaded,
    IReadOnlyDictionary<string, bool> ProbedExists,
    Func<string, byte[]?> NewState,
    AggregateSplits Splits,
    AggregateDocumentSerializer Serializer,
    DateTimeOffset Now);

/// <summary>One document a commit writes.</summary>
/// <param name="WriteBack">Written only because of FR-040 (the handler left it unchanged).</param>
/// <param name="Carried">Split targets whose entry this (source) document carries (FR-021).</param>
/// <param name="Pruned">Split targets whose stored entry this document drops (FR-023).</param>
internal sealed record PlannedWrite(
    LoadedAggregate Before,
    JsonObject Document,
    int SizeBytes,
    long NewRev,
    byte[] NewStateJson,
    bool WriteBack,
    IReadOnlyList<string> Carried,
    IReadOnlyList<string> Pruned);

/// <summary>A write-back dropped so that it never changes a command's outcome (FR-041).</summary>
internal sealed record SkippedWriteBack(string AggregateId, string Reason)
{
    public const string TooLarge = "too_large";
    public const string ReceiptLimit = "receipt_limit";
}

/// <summary>
/// The aggregate documents of a commit (slice 026): the handler's changes with the carry rule of split sources (FR-021..FR-025), then the
/// write-backs of unchanged Touches (FR-040, FR-041). One implementation for the command runner and the test kit's commit preview, so the
/// documents, sizes and receipts are the same (FR-043, FR-071). For a game without a split and current-version documents it produces
/// exactly the pre-026 writes.
/// </summary>
internal static class AggregateWritePlanner
{
    /// <summary>
    /// The handler's changes (canonical state different from the loaded one), in Touches order, with their carried entries. Sizes are not
    /// checked here: the caller applies its rule (the runner refuses <c>AGGREGATE_TOO_LARGE</c>). A carry that cannot be built throws the
    /// target's typed read failure (FR-024: never drop the moved part).
    /// </summary>
    public static IReadOnlyList<PlannedWrite> Changes(AggregateWriteInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var changed = new List<(LoadedAggregate Before, byte[] Json)>();
        foreach (var aggregateId in input.Touches)
        {
            var before = input.Loaded[aggregateId];
            if (input.NewState(aggregateId) is { } json && CommitRules.ChangesState(before, json))
            {
                changed.Add((before, json));
            }
        }

        var written = changed.Select(c => c.Before.Descriptor.AggregateId).ToHashSet(StringComparer.Ordinal);
        return changed.Select(c => Build(input, c.Before, c.Json, writeBack: false, written)).ToArray();
    }

    /// <summary>
    /// <paramref name="changes"/> plus the write-backs of FR-040 (when <paramref name="enabled"/>): unchanged Touches stored at an older
    /// version, absent split targets whose state came from their source (materialized), and split sources whose carried entries change.
    /// A write-back over its <see cref="PlayerAggregateDescriptor.HardBytes"/> is dropped (<c>too_large</c>); when
    /// <paramref name="receiptFits"/> refuses the receipt of the full set, every write-back is dropped (<c>receipt_limit</c>) and the result
    /// is <paramref name="changes"/> unchanged. Never throws for a write-back: the outcome stays the one of <paramref name="changes"/>.
    /// </summary>
    public static (IReadOnlyList<PlannedWrite> Writes, IReadOnlyList<SkippedWriteBack> Skipped) WithWriteBacks(
        AggregateWriteInput input,
        IReadOnlyList<PlannedWrite> changes,
        bool enabled,
        Func<IReadOnlyList<PlannedWrite>, bool> receiptFits)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(receiptFits);
        if (!enabled)
        {
            return (changes, []);
        }

        var changedIds = changes.Select(c => c.Before.Descriptor.AggregateId).ToHashSet(StringComparer.Ordinal);
        var unchanged = input.Touches.Where(id => !changedIds.Contains(id)).Select(id => input.Loaded[id]).ToArray();
        var candidates = unchanged.Where(l => (l.Exists && l.StoredSchemaVersion < l.Descriptor.SchemaVersion) || (!l.Exists && l.FromSplit))
            .Select(l => l.Descriptor.AggregateId)
            .ToHashSet(StringComparer.Ordinal);
        var skipped = new List<SkippedWriteBack>();
        List<PlannedWrite> planned;
        try
        {
            while (true)
            {
                var written = changedIds.Concat(candidates).ToHashSet(StringComparer.Ordinal);

                // Sources whose carried entries change only because of what this transaction writes or what the probes found (FR-023).
                // A source is never a split target (no chains), so adding one does not change another source's carry.
                var settling = unchanged
                    .Where(l => !written.Contains(l.Descriptor.AggregateId) && CarryChanges(input, l, written))
                    .Select(l => l.Descriptor.AggregateId);
                var writeBacks = candidates.Concat(settling).ToHashSet(StringComparer.Ordinal);
                written.UnionWith(writeBacks);

                planned = changes.Select(c => IsSource(input, c.Before) ? Rebuild(input, c, written) : c).ToList();
                var oversize = new List<string>();
                foreach (var l in unchanged.Where(l => writeBacks.Contains(l.Descriptor.AggregateId)))
                {
                    var write = Build(input, l, l.StateJson, writeBack: true, written);
                    if (CommitRules.ExceedsHardBytes(l.Descriptor, write.SizeBytes))
                    {
                        oversize.Add(l.Descriptor.AggregateId);
                    }
                    else
                    {
                        planned.Add(write);
                    }
                }

                if (oversize.Count == 0)
                {
                    break;
                }

                skipped.AddRange(oversize.Select(id => new SkippedWriteBack(id, SkippedWriteBack.TooLarge)));
                candidates.ExceptWith(oversize);
                unchanged = unchanged.Where(l => !oversize.Contains(l.Descriptor.AggregateId)).ToArray();
            }
        }
        catch (Exception ex) when (AggregateReadFailure.TryGet(ex, out _))
        {
            // A carry the write-backs would need cannot be built: they are dropped (the changes were built without them and stand).
            return (changes, skipped);
        }

        if (planned.Count == changes.Count)
        {
            return (changes, skipped);
        }

        var order = input.Touches.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        planned.Sort((a, b) => order[a.Before.Descriptor.AggregateId].CompareTo(order[b.Before.Descriptor.AggregateId]));
        if (!receiptFits(planned))
        {
            skipped.AddRange(planned.Where(p => p.WriteBack).Select(p => new SkippedWriteBack(p.Before.Descriptor.AggregateId, SkippedWriteBack.ReceiptLimit)));
            return (changes, skipped);
        }

        return (planned, skipped);
    }

    /// <summary>
    /// The entries a written source carries (FR-021): for each split target, none when it is stored (loaded or probed) or written by this
    /// transaction, else its split state when that came from the source (a probed or unknown target's from the source's stored document).
    /// A writer that knows nothing of a target (not loaded, not probed) keeps its entry and adds the one of a pre-split source (FR-024).
    /// </summary>
    public static IReadOnlyDictionary<string, CarriedSplit> Carry(AggregateWriteInput input, LoadedAggregate source, IReadOnlySet<string> written)
    {
        var entries = new Dictionary<string, CarriedSplit>(StringComparer.Ordinal);
        foreach (var target in input.Splits.TargetsOf(source.Descriptor.AggregateId))
        {
            var id = target.AggregateId;
            LoadedAggregate state;
            if (input.Loaded.TryGetValue(id, out var loaded))
            {
                if (loaded.Exists || written.Contains(id))
                {
                    continue;
                }

                state = loaded;
            }
            else if (input.ProbedExists.TryGetValue(id, out var exists) && exists)
            {
                continue;
            }
            else
            {
                state = input.Serializer.Load(target, source.PlayerId, null, new AggregateSplitInput(source.Descriptor, source.Document));
            }

            if (state.FromSplit)
            {
                entries[id] = new CarriedSplit(target.SchemaVersion, (JsonObject)JsonNode.Parse(state.StateJson)!);
            }
        }

        return entries;
    }

    /// <summary>
    /// The per-document counters of a committed write (FR-045): size (as before), <c>aggregate_upgrade_writes_total{writer}</c> for a
    /// document stored older than the code (<see cref="AggregateMetricLabels.WriteBack"/> for a command's write-back; the bulk upgrade's
    /// write-backs keep <see cref="AggregateMetricLabels.Bulk"/>), and the split writes.
    /// </summary>
    public static void Record(PlatformMetrics metrics, PlannedWrite write, string writer)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(write);
        var before = write.Before;
        var descriptor = before.Descriptor;
        metrics.AggregateWritten(descriptor.AggregateId, write.SizeBytes, write.SizeBytes >= descriptor.WarnBytes);
        if (before.Exists && before.StoredSchemaVersion < descriptor.SchemaVersion)
        {
            var label = write.WriteBack && writer == AggregateMetricLabels.Command ? AggregateMetricLabels.WriteBack : writer;
            metrics.AggregateUpgradeWritten(descriptor.AggregateId, label);
        }

        if (!before.Exists && before.FromSplit)
        {
            metrics.AggregateSplitWritten(descriptor.AggregateId, AggregateMetricLabels.Materialized);
        }

        foreach (var target in write.Carried)
        {
            metrics.AggregateSplitWritten(target, AggregateMetricLabels.Carried);
        }

        foreach (var target in write.Pruned)
        {
            metrics.AggregateSplitWritten(target, AggregateMetricLabels.Pruned);
        }
    }

    private static bool IsSource(AggregateWriteInput input, LoadedAggregate aggregate) =>
        input.Splits.TargetsOf(aggregate.Descriptor.AggregateId).Count > 0;

    /// <summary>
    /// FR-040 (b): an unchanged source whose entries would differ from the stored ones by target or version (a stored target to prune, a
    /// target to add, an entry to upgrade); the state of an entry is not compared, so an unchanged source is never rewritten for formatting.
    /// </summary>
    private static bool CarryChanges(AggregateWriteInput input, LoadedAggregate source, IReadOnlySet<string> written)
    {
        if (!IsSource(input, source) || !source.Exists)
        {
            return false;
        }

        var desired = Carry(input, source, written);
        var stored = source.CarriedSplits;
        return desired.Count != stored.Count
            || desired.Any(d => !stored.TryGetValue(d.Key, out var s) || s.SchemaVersion != d.Value.SchemaVersion);
    }

    private static PlannedWrite Rebuild(AggregateWriteInput input, PlannedWrite write, IReadOnlySet<string> written) =>
        Build(input, write.Before, write.NewStateJson, write.WriteBack, written);

    private static PlannedWrite Build(AggregateWriteInput input, LoadedAggregate before, byte[] json, bool writeBack, IReadOnlySet<string> written)
    {
        var carried = IsSource(input, before) ? Carry(input, before, written) : null;
        var newRev = before.Rev + 1;
        var (document, size) = AggregateDocumentSerializer.BuildDocument(before, json, newRev, input.Now, carried);
        var carriedIds = carried?.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray() ?? [];
        var pruned = before.CarriedSplits.Keys.Where(k => carried is null || !carried.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        return new PlannedWrite(before, document, size, newRev, json, writeBack, carriedIds, pruned);
    }
}
