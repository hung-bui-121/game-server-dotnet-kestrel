namespace GameServer.Platform;

/// <summary>Section <c>GameServer:Aggregates</c> (slice 026): upgrade write-back and the census / bulk upgrade host modes.</summary>
public sealed class AggregateSettings
{
    /// <summary>
    /// FR-040: a command also writes, in its transaction, each aggregate of its Touches that it left unchanged and that is stored at an
    /// older version, is a split target built from its source, or is a split source whose carried entries change (rev + 1, listed in the
    /// receipt and the response). Never changes the command's outcome (FR-041). False keeps "write only what the handler changed".
    /// </summary>
    public bool WriteBackUpgrades { get; set; } = true;

    /// <summary>Census and bulk upgrade (<c>--aggregate-census</c>, <c>--upgrade-aggregates</c>), section <c>GameServer:Aggregates:Maintenance</c>.</summary>
    public AggregateMaintenanceSettings Maintenance { get; set; } = new();

    /// <summary>One line per value outside its documented range; empty when valid.</summary>
    public IEnumerable<string> Validate() => Maintenance.Validate();
}

/// <summary>Section <c>GameServer:Aggregates:Maintenance</c> (slice 026 FR-061, FR-064).</summary>
public sealed class AggregateMaintenanceSettings
{
    internal const int MinPageSize = 1;
    internal const int MaxPageSize = 5000;
    internal const int MinMaxDocumentsPerSecond = 1;
    internal const int MaxMaxDocumentsPerSecond = 10000;

    /// <summary>Keys of one scan batch read with one <c>GetManyAsync</c>.</summary>
    public int PageSize { get; set; } = 500;

    /// <summary>Upper bound of the documents the bulk upgrade writes per second (live traffic shares the store).</summary>
    public int MaxDocumentsPerSecond { get; set; } = 100;

    /// <summary>One line per value outside its documented range; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        if (PageSize is < MinPageSize or > MaxPageSize)
        {
            yield return $"[deployment] GameServer:Aggregates:Maintenance:{nameof(PageSize)} is {PageSize}; allowed {MinPageSize}..{MaxPageSize} (slice 026).";
        }

        if (MaxDocumentsPerSecond is < MinMaxDocumentsPerSecond or > MaxMaxDocumentsPerSecond)
        {
            yield return $"[deployment] GameServer:Aggregates:Maintenance:{nameof(MaxDocumentsPerSecond)} is {MaxDocumentsPerSecond}; allowed " +
                $"{MinMaxDocumentsPerSecond}..{MaxMaxDocumentsPerSecond} (slice 026).";
        }
    }
}
