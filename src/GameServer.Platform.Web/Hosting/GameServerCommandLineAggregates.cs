namespace GameServer.Platform.Web.Hosting;

/// <summary>The aggregate maintenance switches of the host binary (slice 026 FR-060).</summary>
public sealed partial record GameServerCommandLine
{
    /// <summary><c>--aggregate-census [&lt;id&gt;[,&lt;id&gt;…]]</c>: no id = every registered aggregate.</summary>
    public const string AggregateCensusSwitch = "--aggregate-census";

    /// <summary><c>--upgrade-aggregates &lt;id&gt;[,&lt;id&gt;…]</c>: the ids are required.</summary>
    public const string UpgradeAggregatesSwitch = "--upgrade-aggregates";

    /// <summary>Configuration key carrying the aggregate ids (comma-separated) from <see cref="Parse"/> to <c>RunGameServerAsync(mode)</c>.</summary>
    internal const string AggregateIdsKey = "GameServerCommandLine:AggregateIds";

    private const string CensusName = "aggregate-census";

    private const string UpgradeName = "upgrade-aggregates";

    /// <summary>Where the two modes, their lines and exit codes are documented.</summary>
    private const string AggregatesContract = "docs/guides/environments-and-local-run.md §6.2";

    /// <summary>
    /// The aggregate ids given to <see cref="AggregateCensusSwitch"/> or <see cref="UpgradeAggregatesSwitch"/>, in order, without duplicates;
    /// empty for a census of every aggregate and in the other modes.
    /// </summary>
    public IReadOnlyList<string> AggregateIds { get; init; } = [];

    /// <summary>
    /// Collects the two switches while <see cref="Parse"/> walks the arguments. The ids are the next argument when it neither starts with
    /// <c>-</c> nor contains <c>=</c> (a <c>key=value</c> stays configuration), split on <c>,</c>. Refused: a misspelled form, a switch
    /// given twice, both switches or one combined with another mode switch, and <see cref="UpgradeAggregatesSwitch"/> without an id.
    /// </summary>
    private sealed class AggregateSwitches
    {
        private readonly List<string> _ids = [];
        private int _census;
        private int _upgrade;

        /// <summary>True when <c>args[i]</c> is one of the two switches; its ids, when present, are consumed (<paramref name="i"/> moves past them).</summary>
        public bool TryTake(string[] args, ref int i, List<string> refused)
        {
            var census = IsSwitch(args[i], AggregateCensusSwitch);
            if (!census && !IsSwitch(args[i], UpgradeAggregatesSwitch))
            {
                return false;
            }

            if (census)
            {
                _census++;
            }
            else
            {
                _upgrade++;
            }

            var ids = i + 1 < args.Length && !args[i + 1].StartsWith('-') && !args[i + 1].Contains('=', StringComparison.Ordinal)
                ? args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
            foreach (var id in ids.Where(id => !_ids.Contains(id, StringComparer.Ordinal)))
            {
                _ids.Add(id);
            }

            if (!census && ids.Length == 0)
            {
                refused.Add($"[aggregates] {UpgradeAggregatesSwitch} needs the aggregate ids as the next argument. Fix: {UpgradeAggregatesSwitch} " +
                    $"<id>[,<id>…] ({AggregatesContract}).");
            }

            return true;
        }

        public static void RefuseMisspelled(string arg, List<string> refused)
        {
            if (IsMisspelledSwitch(arg, AggregateCensusSwitch, CensusName))
            {
                refused.Add($"[aggregates] '{Redacted(arg)}' is not the census switch. Fix: write {AggregateCensusSwitch}, optionally followed by the " +
                    $"aggregate ids as the next argument ({AggregatesContract}).");
            }
            else if (IsMisspelledSwitch(arg, UpgradeAggregatesSwitch, UpgradeName))
            {
                refused.Add($"[aggregates] '{Redacted(arg)}' is not the bulk upgrade switch. Fix: write {UpgradeAggregatesSwitch} <id>[,<id>…], the " +
                    $"ids as the next argument ({AggregatesContract}).");
            }
        }

        /// <param name="otherModes">The other mode switches given (provision, export, check-config).</param>
        /// <param name="refused">The refusal lines so far.</param>
        public void Validate(string[] otherModes, List<string> refused)
        {
            foreach (var (name, count) in new[] { (AggregateCensusSwitch, _census), (UpgradeAggregatesSwitch, _upgrade) })
            {
                if (count > 1)
                {
                    refused.Add($"[aggregates] {name} is given {count} times. Fix: give it once ({AggregatesContract}).");
                }
            }

            if (_census == 0 && _upgrade == 0)
            {
                return;
            }

            var own = _census > 0 ? AggregateCensusSwitch : UpgradeAggregatesSwitch;
            var other = _census > 0 && _upgrade > 0 ? UpgradeAggregatesSwitch : otherModes.Length > 0 ? otherModes[0] : null;
            if (other is not null)
            {
                refused.Add($"[aggregates] {own} cannot be combined with {other}. Fix: run the host once per mode ({AggregatesContract}).");
            }
        }

        /// <summary>The command line of an aggregate maintenance mode (the ids appended last as configuration), or null for another mode.</summary>
        public GameServerCommandLine? Build(List<string> hostArgs)
        {
            if (_census == 0 && _upgrade == 0)
            {
                return null;
            }

            if (_ids.Count > 0)
            {
                hostArgs.Add($"--{AggregateIdsKey}={string.Join(',', _ids)}");
            }

            var mode = _census > 0 ? HostMode.AggregateCensus : HostMode.UpgradeAggregates;
            return new GameServerCommandLine(mode, [.. hostArgs]) { AggregateIds = [.. _ids] };
        }
    }
}
