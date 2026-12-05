using System.Text.Json.Nodes;
using GameServer.Platform.Commands;

namespace GameServer.Platform.Persistence;

/// <summary>
/// Non-transactional document access with Insert/CAS (CMD-05) for collections outside the command
/// transaction: <c>identities</c>, <c>sessions</c>, <c>gate</c>, <c>gm_staff</c>… Collections <c>pa_*</c> and
/// <c>receipts</c> are refused: they are written only by the command runner / aggregate writer.
/// </summary>
public interface IKeyValueStore
{
    Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken);

    /// <summary>Inserts if absent. Returns false if the key exists.</summary>
    Task<bool> InsertAsync(DocumentKey key, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken);

    /// <summary>Replaces when the document is unchanged since <paramref name="existing"/> was read (CAS). False on mismatch or missing.</summary>
    Task<bool> ReplaceAsync(StoredDocument existing, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken);

    /// <summary>Removes the document if it exists.</summary>
    Task RemoveAsync(DocumentKey key, CancellationToken cancellationToken);

    /// <summary>Removes when the document is unchanged since <paramref name="existing"/> was read (CAS). False on mismatch or missing.</summary>
    Task<bool> RemoveAsync(StoredDocument existing, CancellationToken cancellationToken);

    /// <summary>
    /// Sets the expiry of a live document without reading or writing its content (slice 025, FG-060): one operation instead of a
    /// get and a CAS replace of the same content. True when the document existed and now has the new expiry; false when it is
    /// missing or expired (nothing is created). The document gets a new CAS / version, so a <see cref="StoredDocument"/> read
    /// before the touch no longer matches <see cref="ReplaceAsync"/> or <see cref="RemoveAsync(StoredDocument, CancellationToken)"/>.
    /// The same collections are refused as for every key-value write (<see cref="KeyValueCollections.EnsureWritable"/>).
    /// Couchbase: the touch is not majority-durable (the SDK offers no durability for it), so a failover right after it can lose
    /// the new expiry and the document then expires at its old time — use it to renew an expiry, never as a lock or a commit point.
    /// </summary>
    /// <param name="key">The document.</param>
    /// <param name="expiry">Time to live from now; null = the document never expires. Zero or negative →
    /// <see cref="ArgumentOutOfRangeException"/> before any store call.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<bool> TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken);
}

/// <summary>Argument rule of <see cref="IKeyValueStore.TouchAsync"/> shared by every store (slice 025 FR-002).</summary>
public static class KeyValueExpiry
{
    /// <summary>
    /// Throws when a touch expiry is zero or negative: Couchbase reads zero as "never expires", so a caller must say null for that.
    /// </summary>
    public static void EnsureValidTouch(TimeSpan? expiry)
    {
        if (expiry is { } e && e <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(expiry), e, "A touch expiry must be positive; pass null for a document that never expires.");
        }
    }
}

public static class KeyValueCollections
{
    /// <summary>
    /// Throws when a non-transactional write targets a runner-owned collection (CMD-05, DAT-09) or one declared
    /// <see cref="GameServer.Modules.CollectionSpec.TransactionOnly"/>.
    /// </summary>
    public static void EnsureWritable(DocumentKey key, IReadOnlySet<string> transactionOnly)
    {
        if (key.Collection == ReceiptDocument.Collection || key.Collection.StartsWith("pa_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Collection '{key.Collection}' is written only through the command runner or IPlayerAggregateWriter (CMD-05).");
        }

        if (key.Collection == GameServer.Commands.AuditExtensions.OutboxKind)
        {
            throw new InvalidOperationException($"Collection '{key.Collection}' is written only by the audit projection (SEC-14).");
        }

        if (transactionOnly.Contains(key.Collection))
        {
            // A plain insert onto a key that a transaction is inserting wins silently and the transaction's write is
            // lost (TST-04 V15-T2): collections written in transactions are never written outside them.
            throw new InvalidOperationException($"Collection '{key.Collection}' is written only inside transactions (DAT-04).");
        }
    }
}
