using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Privacy;
using GameServer.Platform.Registry;
using GameServer.Time;

namespace GameServer.Platform.Aggregates.Maintenance;

/// <summary>
/// The bulk upgrade host mode (slice 026 FR-062..FR-065). One streamed pass over the aggregate's documents (<see cref="AggregateDocumentPages"/>);
/// each document older than the code or carrying split entries gets its own transaction through <see cref="AggregateReadSet"/> (the document
/// and, for a split source, every target): the write-backs of <see cref="AggregateWritePlanner.WithWriteBacks"/> rewrite it at the code
/// version, insert each absent target whose state comes from the split, and drop the entries of stored targets. No receipt, outbox or
/// analytics. Inserting a target also rewrites the player's profile unchanged (creation anchor, as <see cref="PlayerAggregateWriter"/>), so it
/// conflicts with a purge that starts meanwhile; a player with an <c>account_deletions</c> record, or without a profile when a target would
/// be inserted, is skipped. Conflicts with live traffic re-run the document, at most 3 rounds. At most
/// <c>MaxDocumentsPerSecond</c> documents start per second (<c>pacer</c>), and the pass reads at most <c>MaxCensusDocumentsPerSecond</c>
/// documents per second (<c>readPacer</c>, as the census): a confirming pass writes nothing, so the write rate alone would not slow it.
/// <para>
/// Idempotent and restartable: each document is decided from what its transaction reads, so a re-run (after a crash, Ctrl+C or a failure)
/// writes only what is still old. A document written during the pass may be missing from it (the scan; Couchbase reads its on-disk
/// snapshot), and a server still running older code keeps writing old documents: the upgrade is complete only after a pass that wrote
/// nothing, run once every server runs the new code (docs/guides/environments-and-local-run.md §6.2).
/// </para>
/// </summary>
internal sealed class AggregateUpgrader(
    ModuleRegistry registry,
    ITransactionalDocumentStore store,
    IMaintenanceScanStore scans,
    AggregateDocumentSerializer serializer,
    IClock clock,
    GameServerOptions options,
    PlatformMetrics metrics,
    AggregateUpgradePacer pacer,
    AggregateUpgradePacer readPacer)
{
    /// <summary>Transactions per document before it counts as <c>conflict</c> (FR-064).</summary>
    private const int MaxRounds = 3;

    public async Task<AggregateUpgradeResult> RunAsync(PlayerAggregateDescriptor aggregate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        var result = new AggregateUpgradeResult(aggregate.AggregateId);
        var pages = AggregateDocumentPages.ReadAsync(scans, store, aggregate.Collection, options.Aggregates.Maintenance.PageSize, readPacer, cancellationToken);
        await foreach (var page in pages)
        {
            foreach (var document in page)
            {
                result.Scanned++;

                // A document ahead of the code was written by a newer server: this code cannot read it (the transaction would fail alike).
                if (!AggregateDocumentSerializer.TryReadEnvelope(document.Content, out var version, out var carried) || version > aggregate.SchemaVersion)
                {
                    result.Unreadable++;
                    continue;
                }

                if (version == aggregate.SchemaVersion && carried.Count == 0)
                {
                    result.Current++;
                    continue;
                }

                // r3 close review m2: Ctrl+C / SIGTERM stops the pass here, between two documents' transactions, also inside a page.
                cancellationToken.ThrowIfCancellationRequested();
                await pacer.WaitAsync(cancellationToken);
                Add(result, aggregate, await UpgradeAsync(aggregate, document.Key.Key));
            }
        }

        return result;
    }

    private void Add(AggregateUpgradeResult result, PlayerAggregateDescriptor aggregate, DocumentResult document)
    {
        switch (document.Kind)
        {
            case DocumentKind.Unreadable:
                result.Unreadable++;
                return;
            case DocumentKind.Conflict:
                result.Conflict++;
                return;
            case DocumentKind.Skipped:
                result.Skipped++;
                break;
            case DocumentKind.Current:
                result.Current++;
                return;
        }

        foreach (var write in document.Writes)
        {
            AggregateWritePlanner.Record(metrics, write, AggregateMetricLabels.Bulk);
            if (write.Before.Exists && write.Before.Descriptor.AggregateId == aggregate.AggregateId)
            {
                result.Written++;
            }
            else if (!write.Before.Exists)
            {
                result.AddMaterialized(write.Before.Descriptor.AggregateId);
            }
            else
            {
                // A stored split target at an older version, rewritten in its source's transaction (r3 close review n1).
                result.AddRewritten(write.Before.Descriptor.AggregateId);
            }
        }

        foreach (var skipped in document.SkippedWriteBacks)
        {
            metrics.AggregateUpgradeWriteSkipped(skipped.AggregateId, skipped.Reason);
        }

        if (document.Kind == DocumentKind.Written && document.SkippedWriteBacks.Count > 0)
        {
            result.Skipped++;
        }
    }

    private async Task<DocumentResult> UpgradeAsync(PlayerAggregateDescriptor aggregate, string playerId)
    {
        for (var round = 1; ; round++)
        {
            try
            {
                // No cancellation token below: a commit is never abandoned half-way; Ctrl+C stops the pass between documents.
                return await store.RunTransactionAsync(
                    tx => AttemptAsync(tx, aggregate, playerId),
                    new TransactionRunOptions(TimeSpan.FromSeconds(options.Transactions.ExpirationSeconds)));
            }
            catch (Exception ex) when (ex is DocumentExistsException or StaleReadException or TransactionConflictExpiredException)
            {
                // A live command or login wrote the player meanwhile (Couchbase may report a raced insert as "exists"): read again.
                if (round == MaxRounds)
                {
                    return DocumentResult.Of(DocumentKind.Conflict);
                }
            }
        }
    }

    private async Task<DocumentResult> AttemptAsync(ITransactionContext tx, PlayerAggregateDescriptor aggregate, string playerId)
    {
        PlayerAggregateDescriptor[] requested = [aggregate, .. registry.Splits.TargetsOf(aggregate.AggregateId)];
        var set = AggregateReadSet.Create(registry.Splits, requested, playerId);
        var deletion = set.Keys.Count;
        var profile = deletion + 1;

        // The profile is never a split source or target (registry rule), so its key is not in the set when there are targets.
        DocumentKey[] extra = requested.Length > 1
            ? [AccountDeletionRecord.KeyOf(playerId), AggregateDocumentSerializer.KeyFor(registry.GetAggregate(ModuleRegistry.RequiredProfileAggregate), playerId)]
            : [AccountDeletionRecord.KeyOf(playerId)];
        var documents = await tx.GetManyAsync([.. set.Keys, .. extra]);
        if (documents[deletion] is not null)
        {
            // Being purged (or purged): the purge removes the player's documents.
            return DocumentResult.Of(DocumentKind.Skipped);
        }

        var loaded = new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal);
        for (var i = 0; i < requested.Length; i++)
        {
            if (!set.TryLoad(serializer, documents, i, out var aggregateState, out _))
            {
                return DocumentResult.Of(DocumentKind.Unreadable);
            }

            loaded[requested[i].AggregateId] = aggregateState;
        }

        if (!loaded[aggregate.AggregateId].Exists)
        {
            return DocumentResult.Of(DocumentKind.Current); // Removed since the scan read it.
        }

        var input = new AggregateWriteInput(
            [.. requested.Select(a => a.AggregateId)],
            loaded,
            new Dictionary<string, bool>(StringComparer.Ordinal),
            _ => null,
            registry.Splits,
            serializer,
            clock.UtcNow);
        var (writes, skipped) = AggregateWritePlanner.WithWriteBacks(input, [], enabled: true, receiptFits: _ => true);
        if (writes.Count == 0)
        {
            return skipped.Count > 0 ? new DocumentResult(DocumentKind.Skipped, [], skipped) : DocumentResult.Of(DocumentKind.Current);
        }

        if (writes.Any(w => !w.Before.Exists))
        {
            if (documents[profile] is not { } anchor)
            {
                return DocumentResult.Of(DocumentKind.Skipped);
            }

            // A read alone is not conflict-detected by Couchbase transactions; the unchanged rewrite is (write lock).
            await tx.ReplaceAsync(anchor, (JsonObject)anchor.Content.DeepClone());
        }

        foreach (var write in writes)
        {
            if (write.Before.Document is { } existing)
            {
                await tx.ReplaceAsync(existing, write.Document);
            }
            else
            {
                await tx.InsertAsync(AggregateDocumentSerializer.KeyFor(write.Before.Descriptor, playerId), write.Document);
            }
        }

        return new DocumentResult(DocumentKind.Written, writes, skipped);
    }

    private enum DocumentKind
    {
        Current,
        Written,
        Unreadable,
        Conflict,
        Skipped,
    }

    /// <summary>The outcome of one document's transaction: the committed writes and the write-backs dropped as too large.</summary>
    private sealed record DocumentResult(DocumentKind Kind, IReadOnlyList<PlannedWrite> Writes, IReadOnlyList<SkippedWriteBack> SkippedWriteBacks)
    {
        public static DocumentResult Of(DocumentKind kind) => new(kind, [], []);
    }
}
