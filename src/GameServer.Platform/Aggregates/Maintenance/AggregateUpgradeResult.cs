namespace GameServer.Platform.Aggregates.Maintenance;

/// <summary>What one bulk upgrade pass did for one aggregate (slice 026 FR-065).</summary>
internal sealed class AggregateUpgradeResult(string aggregateId)
{
    private readonly Dictionary<string, long> _materialized = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _rewritten = new(StringComparer.Ordinal);

    public string AggregateId { get; } = aggregateId;

    /// <summary>Documents the pass read.</summary>
    public long Scanned { get; set; }

    /// <summary>Documents of the aggregate rewritten (at the code version, without carried entries once their targets are stored).</summary>
    public long Written { get; set; }

    /// <summary>Documents that needed nothing (or were removed or upgraded by someone else since the scan read them).</summary>
    public long Current { get; set; }

    /// <summary>Documents that cannot be read (damaged, an upgrader or a split that throws, ahead of the code).</summary>
    public long Unreadable { get; set; }

    /// <summary>Documents still in conflict with live traffic after the last round.</summary>
    public long Conflict { get; set; }

    /// <summary>Documents left as they were or incomplete: the player is being purged, has no profile, or a write is over its hard limit.</summary>
    public long Skipped { get; set; }

    /// <summary>Split target → documents inserted with their split state.</summary>
    public IReadOnlyDictionary<string, long> Materialized => _materialized;

    /// <summary>
    /// Split target → stored documents rewritten at the code version in their source's transaction (r3 close review n1: written, but
    /// neither a document of the aggregate nor an insert).
    /// </summary>
    public IReadOnlyDictionary<string, long> Rewritten => _rewritten;

    /// <summary>Every document the pass wrote: the aggregate's, the targets inserted and the targets rewritten.</summary>
    public long DocumentsWritten => Written + _materialized.Values.Sum() + _rewritten.Values.Sum();

    /// <summary>Exit code rule of FR-065: nothing unreadable, in conflict or skipped.</summary>
    public bool Clean => Unreadable + Conflict + Skipped == 0;

    /// <summary>The pass wrote no document (the only evidence that the upgrade is complete, see <see cref="AggregateUpgrader"/>).</summary>
    public bool WroteNothing => DocumentsWritten == 0;

    public void AddMaterialized(string targetId) => _materialized[targetId] = _materialized.GetValueOrDefault(targetId) + 1;

    public void AddRewritten(string targetId) => _rewritten[targetId] = _rewritten.GetValueOrDefault(targetId) + 1;

    /// <summary>
    /// <c>upgrade {id}: scanned {n}; written {w}; materialized {target}={m}[, …]; rewritten {target}={r}[, …]; current {c}; unreadable {u};
    /// conflict {k}; skipped {s}</c>, targets in ordinal order, <c>none</c> when no target was materialized / rewritten.
    /// </summary>
    public string ToLine() =>
        $"upgrade {AggregateId}: scanned {Scanned}; written {Written}; materialized {Targets(_materialized)}; rewritten {Targets(_rewritten)}; " +
        $"current {Current}; unreadable {Unreadable}; conflict {Conflict}; skipped {Skipped}";

    private static string Targets(Dictionary<string, long> counts) =>
        counts.Count == 0 ? "none" : string.Join(", ", counts.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}={m.Value}"));
}
