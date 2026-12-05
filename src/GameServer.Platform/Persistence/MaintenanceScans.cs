using System.Text;

namespace GameServer.Platform.Persistence;

/// <summary>
/// The keys of one collection that start with <paramref name="Prefix"/> (slice 025, FG-061), for <see cref="IMaintenanceScanStore"/>.
/// An empty prefix scans the whole collection. No field, no index: the store walks its keys.
/// </summary>
/// <param name="Collection">A provisioned collection (any: <c>pa_*</c> and <c>receipts</c> included, read-only).</param>
/// <param name="Prefix">Key prefix, at most <see cref="MaxPrefixBytes"/> UTF-8 bytes; empty = every key of the collection.</param>
public sealed record KeyScanQuery(string Collection, string Prefix = "")
{
    /// <summary>Longest prefix in UTF-8 bytes (a Couchbase document key is at most 250 bytes).</summary>
    public const int MaxPrefixBytes = 250;

    /// <summary>Throws <see cref="ArgumentException"/> naming the invalid part (collection name, null or too long prefix).</summary>
    public void Validate()
    {
        MaintenanceQueryRules.ValidateCollection(Collection);
        if (Prefix is null)
        {
            throw new ArgumentNullException(nameof(Prefix), "The key prefix must not be null; use \"\" to scan the whole collection.");
        }

        if (Encoding.UTF8.GetByteCount(Prefix) > MaxPrefixBytes)
        {
            throw new ArgumentException($"The key prefix is longer than {MaxPrefixBytes} UTF-8 bytes.", nameof(Prefix));
        }
    }
}

/// <summary>
/// Key scan for maintenance jobs (slice 025, FG-061): lists the documents of a collection that has no field or index to query.
/// <para>
/// Contract: enumerating the result of <see cref="ScanKeysAsync"/> runs <b>one pass</b> over the keys of
/// <see cref="KeyScanQuery.Collection"/> that start with <see cref="KeyScanQuery.Prefix"/> <b>as the store holds them when the pass
/// starts — on Couchbase, each vbucket's on-disk snapshot, so a document written or removed shortly before the pass may be missing or
/// still listed</b> (see "Couchbase freshness"). Keys only (read the content with <see cref="IKeyValueStore.GetAsync"/> when needed).
/// The order is unspecified (in-memory and File may yield ordinal order; never rely on it). Every matching document that exists for the
/// whole pass (on Couchbase: persisted before it starts) is yielded exactly once; documents created or removed during the pass may or
/// may not appear; expired documents are skipped where the store knows it. Enumerating the same result twice runs two passes.
/// Cancelling the token stops the pass with <see cref="OperationCanceledException"/>.
/// </para>
/// <para>
/// Jobs: there is no cursor. A lease job makes its per-key work idempotent and is restartable: after a crash, a lost lease or a
/// cancelled run it starts a new pass. A job whose result must be <b>complete</b> ("no orphan left") finishes only after a pass that
/// found no work, or after a pass that started at least a delay the job documents after the last write that could create work.
/// </para>
/// <para>
/// Errors: an invalid query throws <see cref="ArgumentException"/> from the call itself; an unprovisioned collection throws
/// <see cref="CollectionNotProvisionedException"/> from the enumeration. Couchbase: a KV range scan (ids only, streamed, one stream
/// per vbucket) that reads every matching id once — cost linear in the collection; it needs Couchbase Server 7.6 or later (an older
/// server throws <see cref="NotSupportedException"/>) and the Data Reader role. For lease jobs only, never the request path: query
/// handlers, scope resolvers and self-granting resolvers may not take this interface.
/// </para>
/// <para>
/// Couchbase freshness: the range scan reads each vbucket's <b>on-disk</b> snapshot. A document written or removed shortly before or
/// during the pass is seen as of its last persisted state: a write still in the disk write queue may be missing, a removal not yet
/// persisted may still be yielded (EE 7.6.13, slice 025: right after a 100 000-document burst a pass saw 56 % of it; even a durable
/// <c>PersistToMajority</c> write may lag a moment). A job reads each key with <see cref="IKeyValueStore.GetAsync"/>, skips a null
/// result, and relies on its next pass for documents written meanwhile.
/// </para>
/// </summary>
public interface IMaintenanceScanStore
{
    /// <summary>One pass over the matching keys (see the interface contract). Validates <paramref name="query"/> at the call.</summary>
    IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery query, CancellationToken cancellationToken);
}
