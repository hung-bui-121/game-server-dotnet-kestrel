using System.Globalization;
using GameServer.Aggregates;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Aggregates.Maintenance;

/// <summary>What one census pass counted for one aggregate (slice 026 FR-061): envelope fields only, never state content or a player id.</summary>
/// <param name="AggregateId">The aggregate.</param>
/// <param name="Documents">Documents read, unreadable ones included.</param>
/// <param name="Versions">Stored <c>schemaVersion</c> → documents (readable envelopes only).</param>
/// <param name="Carrying">Split target → documents carrying its entry (FR-022).</param>
/// <param name="Unreadable">Documents whose envelope is damaged (see <see cref="AggregateDocumentSerializer.TryReadEnvelope"/>).</param>
internal sealed record AggregateCensusResult(
    string AggregateId,
    long Documents,
    IReadOnlyDictionary<int, long> Versions,
    IReadOnlyDictionary<string, long> Carrying,
    long Unreadable)
{
    /// <summary>
    /// <c>census {id}: {n} documents; schemaVersion {v}={count}[, …]; carrying {target}={count}[, …]; unreadable {k}</c>, versions ascending and
    /// targets in ordinal order; <c>none</c> for an empty list.
    /// </summary>
    public string ToLine() =>
        $"census {AggregateId}: {Documents} documents; schemaVersion {List(Versions.OrderBy(v => v.Key).Select(v => (v.Key.ToString(CultureInfo.InvariantCulture), v.Value)))}; " +
        $"carrying {List(Carrying.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => (c.Key, c.Value)))}; unreadable {Unreadable}";

    private static string List(IEnumerable<(string Key, long Count)> entries)
    {
        var text = string.Join(", ", entries.Select(e => $"{e.Key}={e.Count}"));
        return text.Length == 0 ? "none" : text;
    }
}

/// <summary>
/// The census host mode (slice 026 FR-061): counts the stored documents of an aggregate by <c>schemaVersion</c> and carried split entries in one
/// streamed pass (<see cref="AggregateDocumentPages"/>). Read-only. The counts are those of the store when the scan reads it: on Couchbase a
/// document written moments before the pass may be missing, so a census used as the removal gate (FR-067) runs after every server of the old
/// code has stopped and the store has persisted its writes (docs/guides/environments-and-local-run.md §6.2). Paced by
/// <c>pacer</c> (<c>MaxCensusDocumentsPerSecond</c>, 026 review r1 m6): live traffic shares the store.
/// </summary>
internal sealed class AggregateCensus(IMaintenanceScanStore scans, ITransactionalDocumentStore store, int pageSize, AggregateUpgradePacer pacer)
{
    public async Task<AggregateCensusResult> RunAsync(PlayerAggregateDescriptor aggregate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        long documents = 0;
        long unreadable = 0;
        var versions = new Dictionary<int, long>();
        var carrying = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var page in AggregateDocumentPages.ReadAsync(scans, store, aggregate.Collection, pageSize, pacer, cancellationToken))
        {
            foreach (var document in page)
            {
                documents++;
                if (!AggregateDocumentSerializer.TryReadEnvelope(document.Content, out var version, out var targets))
                {
                    unreadable++;
                    continue;
                }

                versions[version] = versions.GetValueOrDefault(version) + 1;
                foreach (var target in targets)
                {
                    carrying[target] = carrying.GetValueOrDefault(target) + 1;
                }
            }
        }

        return new AggregateCensusResult(aggregate.AggregateId, documents, versions, carrying, unreadable);
    }
}
