using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T051 (FR-043, FR-071): on a player whose split source is stored before the split, the receipt and the aggregate documents the
/// host stores measure the same in the double seeded with <c>SeedDocument</c> (0 bytes difference) — a source change with its carried
/// entries, a no-op touch of the source (write-back with carries) and a no-op touch of the targets (materialized write-backs).
/// </summary>
public sealed partial class ReceiptParityTests
{
    private const string SplitPlayer = "p-split";

    [Theory]
    [InlineData("split.stats", "stats")]
    [InlineData("split.stats_noop", "stats")]
    [InlineData("split.targets_noop", "badges,streak")]
    public async Task A_split_write_measures_the_same_in_the_host_and_the_double(string operation, string written)
    {
        await using var host = await SplitHttpModule.StartAsync(TestStoreKind.InMemory, NoInlineRelay);
        var stats = SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9);
        host.Store.Seed(
            new DocumentKey("pa_" + SplitProbe.Stats, SplitPlayer),
            new JsonObject { ["schemaVersion"] = 2, ["rev"] = 6, ["updatedAtUtc"] = "2026-01-01T00:00:00.000Z", ["state"] = stats.DeepClone() });
        object request = operation == "split.stats" ? new SplitStatsRequest(1) : new SplitEmpty();
        var actor = new ActorContext(SplitPlayer, ActorType.Player, SplitPlayer, "test", "test", new HashSet<string>(), "corr-split");
        var execution = await host.Services.GetRequiredService<ICommandRunner>().ExecuteAsync(
            new CommandInvocation(operation, actor, RequestId, new string('a', 64), request, _ => [1]), // SHA-256 hex length, as the HTTP path
            CancellationToken.None);
        execution.Code.Name.ShouldBe("OK");
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var json = host.Store.Peek(key).ShouldNotBeNull();
        string.Join(',', json["aggregates"]!.AsArray().Select(a => a!["aggregateId"]!.GetValue<string>())).ShouldBe(written);

        var context = CommandContextDouble.Create(operation, new IdentityModule(), new SplitHttpModule());
        Configure(context, host, ReceiptDocument.FromJson(key, json), ActorType.Player);
        context.SeedDocument(SplitProbe.Stats, 2, stats, rev: 6);
        var registration = host.Services.GetRequiredService<ModuleRegistry>().GetCommand(operation);
        var handler = ActivatorUtilities.CreateInstance(host.Services, registration.HandlerType);
        var outcome = await registration.InvokeAsync(handler, request, context);
        var preview = context.PreviewCommit(outcome, _ => [1]);

        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.ReceiptBytes.ShouldBe(ReceiptDocument.SizeOf(json));
        string.Join(',', preview.Aggregates.Select(a => a.AggregateId)).ShouldBe(written);
        ShouldMatchStoredAggregates(host, SplitPlayer, preview.Aggregates);
        string.Join(',', preview.Writes.Select(w => w.AggregateId)).ShouldBe(written, "the handler's change or the write-backs");
    }
}
