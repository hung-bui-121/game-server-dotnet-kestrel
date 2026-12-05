using System.Globalization;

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

    /// <summary>
    /// Longest time one page may keep the store's key scan paused (026 review r1 m1): half the 60 s that a paused Couchbase range scan was
    /// measured to survive with margin (V-CB19: 90 s continues, 330 s fails), leaving the other half to store latency and conflict rounds.
    /// </summary>
    internal const int MaxPagePauseSeconds = 30;

    private const string Section = "GameServer:Aggregates:Maintenance";

    /// <summary>Keys of one scan batch read with one <c>GetManyAsync</c>.</summary>
    public int PageSize { get; set; } = 500;

    /// <summary>Upper bound of the documents the bulk upgrade writes per second (live traffic shares the store).</summary>
    public int MaxDocumentsPerSecond { get; set; } = 100;

    /// <summary>
    /// Upper bound of the documents the census reads per second (026 review r1 m6): read-only, so faster than the upgrade by default, but
    /// paced, since live traffic shares the store.
    /// </summary>
    public int MaxCensusDocumentsPerSecond { get; set; } = 1000;

    /// <summary>One line per value outside its documented range, then one per rate that pauses the key scan too long; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        var pageSizeValid = PageSize is >= MinPageSize and <= MaxPageSize;
        if (!pageSizeValid)
        {
            yield return $"[deployment] {Section}:{nameof(PageSize)} is {PageSize}; allowed {MinPageSize}..{MaxPageSize} (slice 026).";
        }

        foreach (var (name, rate) in Rates())
        {
            if (rate is < MinMaxDocumentsPerSecond or > MaxMaxDocumentsPerSecond)
            {
                yield return $"[deployment] {Section}:{name} is {rate}; allowed {MinMaxDocumentsPerSecond}..{MaxMaxDocumentsPerSecond} (slice 026).";
            }
            else if (pageSizeValid && PageSize > (long)MaxPagePauseSeconds * rate)
            {
                // Each page is paced at the rate, so the scan waits PageSize / rate seconds between pages (PCR platform §17, V-CB19).
                yield return $"[deployment] {Section}: {nameof(PageSize)} {PageSize} / {name} {rate} keeps the key scan paused " +
                    $"{(PageSize / (double)rate).ToString("0.##", CultureInfo.InvariantCulture)} s per page; allowed at most {MaxPagePauseSeconds} s (a Couchbase range scan paused too long " +
                    $"fails the pass). Fix: lower {nameof(PageSize)} or raise {name} so that {nameof(PageSize)} <= {MaxPagePauseSeconds} x {name} " +
                    "(026 review r1 m1).";
            }
        }
    }

    private IEnumerable<(string Name, int Rate)> Rates()
    {
        yield return (nameof(MaxDocumentsPerSecond), MaxDocumentsPerSecond);
        yield return (nameof(MaxCensusDocumentsPerSecond), MaxCensusDocumentsPerSecond);
    }
}
