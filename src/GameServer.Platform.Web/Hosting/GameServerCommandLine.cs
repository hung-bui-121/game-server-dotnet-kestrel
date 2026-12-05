namespace GameServer.Platform.Web.Hosting;

/// <summary>What the host binary does (contracts/operations-cli.md §1, slice 014 contracts/wiregen-cli.md §1).</summary>
public enum HostMode
{
    /// <summary>Validate, then serve traffic until stopped.</summary>
    Serve,

    /// <summary>Create the store schema and exit (<c>--provision</c>, DAT-07).</summary>
    Provision,

    /// <summary>Write the catalog export and exit (<c>--export-wire-contract &lt;path&gt;</c>); never serves or opens the store.</summary>
    ExportWireContract,

    /// <summary>
    /// Check the game config and exit 0/1 (<c>--check-config [&lt;path&gt;]</c>, slice 021 FG-037): never opens the store, needs no
    /// secret, maps no endpoint, starts no hosted service and binds no port.
    /// </summary>
    CheckConfig,

    /// <summary>
    /// Count the stored documents of player aggregates by envelope and exit (<c>--aggregate-census [&lt;id&gt;[,&lt;id&gt;…]]</c>, slice 026
    /// FR-060, FR-061): read-only, maps no endpoint, starts no hosted service and binds no port.
    /// </summary>
    AggregateCensus,

    /// <summary>
    /// Rewrite the old documents of the listed player aggregates at the code version and exit (<c>--upgrade-aggregates &lt;id&gt;[,&lt;id&gt;…]</c>,
    /// slice 026 FR-060, FR-062..FR-065): maps no endpoint, starts no hosted service and binds no port.
    /// </summary>
    UpgradeAggregates,
}

/// <summary>The host's own switches, split from the arguments given to <c>WebApplication.CreateBuilder</c>.</summary>
/// <param name="Mode">
/// Serve, Provision when <see cref="ProvisionSwitch"/> was given, ExportWireContract for <see cref="ExportWireContractSwitch"/>,
/// CheckConfig for <see cref="CheckConfigSwitch"/>, AggregateCensus for <see cref="AggregateCensusSwitch"/>, UpgradeAggregates for
/// <see cref="UpgradeAggregatesSwitch"/>.
/// </param>
/// <param name="HostArgs">Every other argument, in order (ordinary command-line configuration).</param>
public sealed partial record GameServerCommandLine(HostMode Mode, string[] HostArgs)
{
    public const string ProvisionSwitch = "--provision";

    public const string ExportWireContractSwitch = "--export-wire-contract";

    /// <summary><c>--check-config [&lt;path&gt;]</c> (slice 021 FR-010): the optional path replaces <c>GameServer:ConfigPath</c>.</summary>
    public const string CheckConfigSwitch = "--check-config";

    /// <summary>
    /// Configuration key carrying the export path from <see cref="Parse"/> to <c>RunGameServerAsync(mode)</c> through
    /// <see cref="HostArgs"/>: the host passes only the mode, so the path travels with the host's own configuration.
    /// </summary>
    internal const string ExportPathKey = "GameServerCommandLine:ExportWireContract";

    private const string ProvisionName = "provision";

    private const string ExportName = "export-wire-contract";

    private const string CheckConfigName = "check-config";

    private const string ExportContract = "contracts/wiregen-cli.md §1";

    private const string CheckConfigContract = "docs/guides/environments-and-local-run.md §6.1";

    /// <summary>Configuration key the check-config path is passed through (same key as the setting it replaces).</summary>
    private const string ConfigPathKey = GameServerOptions.SectionName + ":" + nameof(GameServerOptions.ConfigPath);

    /// <summary>Target file of <see cref="HostMode.ExportWireContract"/>; null otherwise.</summary>
    public string? ExportPath { get; init; }

    /// <summary>
    /// Config root given to <see cref="CheckConfigSwitch"/>, as a full path (a relative path is resolved against the current
    /// directory, as any command-line path); null without a path or in another mode.
    /// </summary>
    public string? CheckConfigPath { get; init; }

    /// <summary>
    /// Removes the switches (any letter case) from the arguments passed to <c>WebApplication.CreateBuilder</c>: the command-line
    /// configuration provider would read a bare <c>--provision</c> as a key and swallow the next argument as its value. The
    /// export switch takes the next argument as its path and both are removed. Throws <see cref="GameServerStartupException"/>
    /// (exit 1) for the forms the configuration provider would read as a key instead (<c>--provision=…</c>, <c>-provision</c>,
    /// <c>/provision</c>, <c>--export-wire-contract=…</c>, <c>-export-wire-contract</c>, <c>/export-wire-contract</c>): the host
    /// would otherwise serve traffic when the caller asked for another mode. Also refused: the export switch without a path
    /// (none, or the next argument starts with <c>-</c>), given twice, or combined with <c>--provision</c>. The check-config switch
    /// takes the next argument as its config root when one follows that neither starts with <c>-</c> nor contains <c>=</c> (a
    /// <c>key=value</c> stays configuration); it is refused when misspelled,
    /// given twice or combined with another mode switch (slice 021 FR-013). The aggregate maintenance switches follow the same rules
    /// (<see cref="AggregateSwitches"/>, slice 026 FR-060).
    /// </summary>
    public static GameServerCommandLine Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var refused = new List<string>();
        var hostArgs = new List<string>(args.Length);
        var provision = false;
        var exportSwitches = 0;
        string? exportPath = null;
        var checkSwitches = 0;
        string? checkPath = null;
        var aggregates = new AggregateSwitches();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (IsSwitch(arg, ProvisionSwitch))
            {
                provision = true;
            }
            else if (IsSwitch(arg, ExportWireContractSwitch))
            {
                exportSwitches++;
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    exportPath = args[++i];
                }
                else
                {
                    refused.Add($"[export] {ExportWireContractSwitch} needs the output file as the next argument. Fix: " +
                        $"{ExportWireContractSwitch} <path> ({ExportContract}).");
                }
            }
            else if (aggregates.TryTake(args, ref i, refused))
            {
                // --aggregate-census / --upgrade-aggregates and their ids.
            }
            else if (IsSwitch(arg, CheckConfigSwitch))
            {
                checkSwitches++;
                // A following key=value (the command-line configuration form without dashes) is configuration, not the path (review m4).
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-') && !args[i + 1].Contains('=', StringComparison.Ordinal))
                {
                    checkPath = args[++i];
                }
            }
            else
            {
                if (IsMisspelledSwitch(arg, ProvisionSwitch, ProvisionName))
                {
                    refused.Add($"[provision] '{Redacted(arg)}' is not the provisioning switch. Fix: write {ProvisionSwitch} alone, without a value " +
                        "(contracts/operations-cli.md §1).");
                }
                else if (IsMisspelledSwitch(arg, ExportWireContractSwitch, ExportName))
                {
                    refused.Add($"[export] '{Redacted(arg)}' is not the export switch. Fix: write {ExportWireContractSwitch} <path>, the path as the " +
                        $"next argument ({ExportContract}).");
                }
                else if (IsMisspelledSwitch(arg, CheckConfigSwitch, CheckConfigName))
                {
                    refused.Add($"[check-config] '{Redacted(arg)}' is not the config check switch. Fix: write {CheckConfigSwitch}, optionally followed " +
                        $"by the config folder as the next argument ({CheckConfigContract}).");
                }
                else
                {
                    AggregateSwitches.RefuseMisspelled(arg, refused);
                }

                hostArgs.Add(arg);
            }
        }

        if (exportSwitches > 1)
        {
            refused.Add($"[export] {ExportWireContractSwitch} is given {exportSwitches} times. Fix: give it once ({ExportContract}).");
        }

        if (provision && exportSwitches > 0)
        {
            refused.Add($"[export] {ExportWireContractSwitch} cannot be combined with {ProvisionSwitch}. Fix: run the host once per mode ({ExportContract}).");
        }

        if (checkSwitches > 1)
        {
            refused.Add($"[check-config] {CheckConfigSwitch} is given {checkSwitches} times. Fix: give it once ({CheckConfigContract}).");
        }

        if (checkSwitches > 0 && (provision || exportSwitches > 0))
        {
            var other = provision ? ProvisionSwitch : ExportWireContractSwitch;
            refused.Add($"[check-config] {CheckConfigSwitch} cannot be combined with {other}. Fix: run the host once per mode ({CheckConfigContract}).");
        }

        var otherModes = new[] { provision ? ProvisionSwitch : null, exportSwitches > 0 ? ExportWireContractSwitch : null, checkSwitches > 0 ? CheckConfigSwitch : null };
        aggregates.Validate(otherModes.OfType<string>().ToArray(), refused);
        if (refused.Count > 0)
        {
            throw new GameServerStartupException(refused);
        }

        if (aggregates.Build(hostArgs) is { } maintenance)
        {
            return maintenance;
        }

        if (checkSwitches > 0)
        {
            string? root = null;
            if (checkPath is not null)
            {
                // Last, so it wins over a GameServer:ConfigPath given earlier on the command line (FR-010).
                root = Path.GetFullPath(checkPath);
                hostArgs.Add($"--{ConfigPathKey}={root}");
            }

            return new GameServerCommandLine(HostMode.CheckConfig, [.. hostArgs]) { CheckConfigPath = root };
        }

        if (exportPath is not null)
        {
            hostArgs.Add($"--{ExportPathKey}={exportPath}");
            return new GameServerCommandLine(HostMode.ExportWireContract, [.. hostArgs]) { ExportPath = exportPath };
        }

        return new GameServerCommandLine(provision ? HostMode.Provision : HostMode.Serve, [.. hostArgs]);
    }

    private static bool IsSwitch(string arg, string name) => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>A key-shaped argument (prefix <c>--</c>, <c>-</c> or <c>/</c>) named <paramref name="name"/> that is not the bare switch.</summary>
    private static bool IsMisspelledSwitch(string arg, string bareSwitch, string name)
    {
        if (IsSwitch(arg, bareSwitch))
        {
            return false;
        }

        var trimmed = arg.TrimStart('-', '/');
        if (trimmed.Length == arg.Length)
        {
            // No prefix: a value of the previous key, not a switch.
            return false;
        }

        var separator = trimmed.IndexOf('=', StringComparison.Ordinal);
        return string.Equals(separator < 0 ? trimmed : trimmed[..separator], name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The argument without its value: never echo what follows <c>=</c>.</summary>
    private static string Redacted(string arg)
    {
        var separator = arg.IndexOf('=', StringComparison.Ordinal);
        return separator < 0 ? arg : arg[..(separator + 1)] + "…";
    }
}

/// <summary>Process exit codes of the host binary (contracts/operations-cli.md §1); changing one is a breaking change (PCR-01).</summary>
public static class HostExitCodes
{
    public const int Ok = 0;

    /// <summary>Invalid configuration or a startup refusal before traffic.</summary>
    public const int InvalidConfiguration = 1;

    /// <summary>Provisioning failed or timed out; a re-run continues (idempotent).</summary>
    public const int ProvisioningFailed = 2;

    /// <summary>
    /// Bulk upgrade (slice 026, review r1 m2): the pass wrote documents, so it does not prove the upgrade complete; run it again until a pass
    /// exits 0 (a loop <c>until exit 0</c> keeps going).
    /// </summary>
    public const int UpgradeIncomplete = 3;

    /// <summary>Bulk upgrade: the pass wrote nothing but left documents unreadable, in conflict or skipped; fix the cause or wait, then run again.</summary>
    public const int UpgradeDocumentsFailed = 4;

    /// <summary>Census or bulk upgrade: the store failed during the pass; fix the cause and run again (idempotent).</summary>
    public const int MaintenanceStoreFailed = 5;

    /// <summary>Census or bulk upgrade: interrupted by Ctrl+C or SIGTERM between documents; run again (idempotent).</summary>
    public const int MaintenanceInterrupted = 6;
}
