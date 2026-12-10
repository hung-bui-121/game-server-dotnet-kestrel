using GameServer.Aggregates;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Aggregates.Maintenance;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Web.Hosting;

/// <summary>
/// The census and bulk upgrade host modes (slice 026 FR-060..FR-065, docs/guides/environments-and-local-run.md §6.2): the reduced validation
/// of <c>--provision</c>, the aggregate ids, then the store is opened and one pass runs per aggregate. Maps no endpoint, starts no hosted
/// service, binds no port. Exit codes (<see cref="HostExitCodes"/>, review r1 m2): 0 done (upgrade: the pass wrote nothing), 1 invalid
/// configuration or an unknown id, 3 the upgrade pass wrote documents (run it again), 4 the upgrade pass left documents unreadable, in conflict
/// or skipped, 5 the store failed, 6 interrupted (Ctrl+C or SIGTERM).
/// </summary>
internal static class AggregateMaintenanceRunner
{
    private const string Contract = "docs/guides/environments-and-local-run.md §6.2";

    public static async Task<int> RunAsync(WebApplication app, HostMode mode, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (mode is not (HostMode.AggregateCensus or HostMode.UpgradeAggregates))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not an aggregate maintenance mode.");
        }

        var census = mode == HostMode.AggregateCensus;
        var services = app.Services;
        var registry = services.GetRequiredService<ModuleRegistry>();
        var errors = await ProvisioningRunner.ValidateAsync(app, error);
        var aggregates = Resolve(registry, app.Configuration[GameServerCommandLine.AggregateIdsKey], census, errors);
        if (errors.Count > 0)
        {
            await error.WriteLineAsync(new GameServerStartupException(errors).Message);
            return HostExitCodes.InvalidConfiguration;
        }

        var prefix = census ? "census" : "upgrade";
        try
        {
            GameServerApplicationExtensions.ConfigureStore(services, registry);
            if (services.GetService<IStoreInitializer>() is { } initializer)
            {
                await initializer.EnsureInitializedAsync(cancellationToken);
            }

            return census
                ? await CensusAsync(services, aggregates, output, cancellationToken)
                : await UpgradeAsync(services, registry, aggregates, output, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync($"{prefix}: interrupted (Ctrl+C or SIGTERM); run again (idempotent, {Contract}).");
            return HostExitCodes.MaintenanceInterrupted;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var cause = GameServerRunExtensions.FindStartupException(ex)?.Message ?? $"{ex.GetType().Name}: {ex.Message}";
            await error.WriteLineAsync($"{prefix}: stopped, the store failed: {cause} Fix the cause and run again (idempotent, {Contract}).");
            return HostExitCodes.MaintenanceStoreFailed;
        }
    }

    /// <summary>The aggregates to process: the given ids in order, or (census without ids) every registered aggregate in ordinal order.</summary>
    private static PlayerAggregateDescriptor[] Resolve(ModuleRegistry registry, string? configured, bool census, List<string> errors)
    {
        var ids = (configured ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0)
        {
            if (!census)
            {
                errors.Add($"[aggregates] no aggregate id: bulk upgrade mode needs {GameServerCommandLine.UpgradeAggregatesSwitch} <id>[,<id>…] parsed by " +
                    $"GameServerCommandLine.Parse(args). Fix: pass commandLine.HostArgs to WebApplication.CreateBuilder ({Contract}).");
                return [];
            }

            return [.. registry.Aggregates.Values.OrderBy(a => a.AggregateId, StringComparer.Ordinal)];
        }

        var known = string.Join(", ", registry.Aggregates.Keys.Order(StringComparer.Ordinal));
        var resolved = new List<PlayerAggregateDescriptor>(ids.Length);
        foreach (var id in ids)
        {
            if (registry.Aggregates.TryGetValue(id, out var aggregate))
            {
                resolved.Add(aggregate);
            }
            else
            {
                errors.Add($"[aggregates] '{id}' is not a registered aggregate. Fix: use one of {known} ({Contract}).");
            }
        }

        return [.. resolved];
    }

    private static async Task<int> CensusAsync(
        IServiceProvider services,
        PlayerAggregateDescriptor[] aggregates,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var options = services.GetRequiredService<GameServerOptions>();
        var census = new AggregateCensus(
            services.GetRequiredService<IMaintenanceScanStore>(),
            services.GetRequiredService<ITransactionalDocumentStore>(),
            options.Aggregates.Maintenance.PageSize,
            new AggregateUpgradePacer(services.GetRequiredService<IClock>(), options.Aggregates.Maintenance.MaxCensusDocumentsPerSecond, Task.Delay));
        foreach (var aggregate in aggregates)
        {
            await output.WriteLineAsync((await census.RunAsync(aggregate, cancellationToken)).ToLine());
        }

        await output.WriteLineAsync(
            "census: counts of the store as the scan read it; a gate for removing an upgrader or a split runs after every server runs the new " +
            $"code and the store has persisted its writes ({Contract}).");
        return HostExitCodes.Ok;
    }

    private static async Task<int> UpgradeAsync(
        IServiceProvider services,
        ModuleRegistry registry,
        PlayerAggregateDescriptor[] aggregates,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var options = services.GetRequiredService<GameServerOptions>();
        var clock = services.GetRequiredService<IClock>();
        var upgrader = new AggregateUpgrader(
            registry,
            services.GetRequiredService<ITransactionalDocumentStore>(),
            services.GetRequiredService<IMaintenanceScanStore>(),
            services.GetRequiredService<AggregateDocumentSerializer>(),
            clock,
            options,
            services.GetRequiredService<PlatformMetrics>(),
            new AggregateUpgradePacer(clock, options.Aggregates.Maintenance.MaxDocumentsPerSecond, Task.Delay),
            new AggregateUpgradePacer(clock, options.Aggregates.Maintenance.MaxCensusDocumentsPerSecond, Task.Delay));
        var results = new List<AggregateUpgradeResult>(aggregates.Length);
        foreach (var aggregate in aggregates)
        {
            if (registry.Splits.SourceOf(aggregate.AggregateId) is { } source)
            {
                // FR-063: an absent target has no document to scan; only its source's pass can insert it.
                await output.WriteLineAsync(
                    $"upgrade {aggregate.AggregateId}: split from '{source.AggregateId}': only stored {aggregate.AggregateId} documents are upgraded here; " +
                    $"absent ones come from the source: run {GameServerCommandLine.UpgradeAggregatesSwitch} {source.AggregateId}.");
            }

            var result = await upgrader.RunAsync(aggregate, cancellationToken);
            results.Add(result);
            await output.WriteLineAsync(result.ToLine());
        }

        var written = results.Sum(r => r.DocumentsWritten);
        var failed = results.Sum(r => r.Unreadable + r.Conflict + r.Skipped);
        await output.WriteLineAsync(
            written > 0
                ? $"upgrade: not complete: this pass wrote {written} documents; run it again until a pass writes nothing ({Contract})."
                : failed > 0
                    ? $"upgrade: not complete: {failed} documents unreadable, in conflict or skipped; fix the cause or wait, then run again ({Contract})."
                    : "upgrade: complete: this pass wrote nothing (valid when it started after every server ran the new code and the store had " +
                      $"persisted its writes, {Contract}).");
        return written > 0 ? HostExitCodes.UpgradeIncomplete : failed > 0 ? HostExitCodes.UpgradeDocumentsFailed : HostExitCodes.Ok;
    }
}
