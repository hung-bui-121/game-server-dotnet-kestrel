using GameServer.Modules;

namespace GameServer.Platform.Registry;

/// <summary>
/// A collection an earlier framework version provisioned that this one no longer writes (slice 019 FR-014): provisioning reports
/// an existing one as unused and never creates or drops it; while it holds player data its <paramref name="Deletion"/> treatment
/// stays in the account purge (review r1 M4). <paramref name="Note"/> says why it is no longer used.
/// </summary>
public sealed record RetiredCollectionSpec(string Name, string Note, DeletionTreatment Deletion, string PlayerField = CollectionSpec.DefaultPlayerField);

/// <summary>The retired collections; an entry goes once operators no longer have the collection (release notes).</summary>
public static class RetiredCollections
{
    /// <summary>
    /// <c>ledger</c>: the <c>v0.7.0</c> money ledger. Its documents hold the player id and the <c>v0.7.0</c> external reference,
    /// so the purge keeps anonymizing them as <c>v0.7.0</c> did until operators drop the collection.
    /// </summary>
    public static IReadOnlyList<RetiredCollectionSpec> All { get; } =
    [
        new("ledger", "since slice 019 the economy ledger is the analytics event 'ledger'", DeletionTreatment.Anonymize),
    ];
}
