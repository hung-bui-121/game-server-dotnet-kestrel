using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Errors;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Line parity of <c>ledger</c> and <c>dev_command</c> across slice 025 (T002, FR-034, SC-003): the records of a player Dev
/// command (one <c>dev_command</c> and one <c>ledger</c> line), a GM resource adjustment (<c>ledger</c> with <c>actorId</c>) and a
/// GM Dev command (<c>dev_command</c> and <c>ledger</c> with <c>actorId</c>) are parsed and compared, key → value and order-free,
/// with the lines the v0.8.0 code wrote (<c>Fixtures/analytics-lines-v080.json</c>, generated on the spec commit with
/// <c>UPDATE_GOLDEN=1</c>). Since 025 the envelope writes <c>operation</c> (and <c>actorId</c>), so the only allowed difference is
/// an extra <c>operation</c> key equal to the command's operation; <c>ledger</c> and <c>dev_command</c> stopped storing what
/// the envelope now writes, so every other key and value is the same.
/// </summary>
public sealed class AnalyticsLineParityTests
{
    private const string FixturePath = "tests/GameServer.Platform.Web.Tests/Fixtures/analytics-lines-v080.json";
    private const string PlayerId = "parity-player";
    private const string GmId = "staff-parity";

    /// <summary>Keys a slice-025 line may hold on top of the v0.8.0 line (each equal to the receipt's operation).</summary>
    private static readonly string[] AddedByEnvelope = ["operation"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task Ledger_and_dev_command_lines_keep_their_v080_keys_and_values()
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule<CheatModule>());
        var runner = host.Services.GetRequiredService<ICommandRunner>();

        await RunAsync(runner, Grant(Player(), "00000000-0000-4000-8000-000000000001"));
        await RunAsync(runner, Adjust(Gm(EconomyPermissions.ResourceAdjust), "00000000-0000-4000-8000-000000000002"));
        await RunAsync(runner, Grant(Gm(), "00000000-0000-4000-8000-000000000003"));
        await host.FlushAnalyticsAsync();

        var actual = host.Analytics.Records
            .Where(r => r["event"]!.GetValue<string>() is "ledger" or "dev_command")
            .Select(r => (Operation: OperationOf(r), Line: Sorted(r)))
            .OrderBy(r => r.Line["receiptId"]!.GetValue<string>(), StringComparer.Ordinal)
            .ThenBy(r => r.Line["event"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToArray();
        actual.Length.ShouldBe(5, "cheat.grant (player): ledger + dev_command; economy.adjust (GM): ledger; cheat.grant (GM): ledger + dev_command");

        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            WriteFixture(new JsonArray(actual.Select(a => (JsonNode)a.Line.DeepClone()).ToArray()));
            return;
        }

        var expected = ReadFixture();
        expected.Count.ShouldBe(actual.Length);
        for (var i = 0; i < actual.Length; i++)
        {
            var line = actual[i].Line;
            var pinned = expected[i]!.AsObject();
            var context = $"line {i} ({pinned["event"]}, receipt {pinned["receiptId"]})";
            foreach (var key in AddedByEnvelope)
            {
                if (!pinned.ContainsKey(key))
                {
                    // Since 025 every outbox line names its command (T032): the key must be there, with the receipt's operation.
                    line[key].ShouldNotBeNull($"{context}: the envelope writes '{key}'").GetValue<string>()
                        .ShouldBe(actual[i].Operation, $"{context}: the added '{key}' is the command's operation");
                    line.Remove(key);
                }
            }

            JsonNode.DeepEquals(line, pinned).ShouldBeTrue($"{context}: {line.ToJsonString()} differs from the v0.8.0 line {pinned.ToJsonString()}");
        }
    }

    private static async Task RunAsync(ICommandRunner runner, CommandInvocation invocation) =>
        (await runner.ExecuteAsync(invocation, CancellationToken.None)).Code.ShouldBe(CoreErrorCodes.Ok);

    private static ActorContext Player() => new(PlayerId, ActorType.Player, PlayerId, "test", "test", new HashSet<string>(), "corr");

    private static ActorContext Gm(params string[] permissions) => new(GmId, ActorType.Gm, PlayerId, "test", "test", permissions.ToHashSet(), "corr");

    private static CommandInvocation Grant(ActorContext actor, string requestId) =>
        new(CheatGrantHandler.Operation, actor, requestId, "hash", new CheatGrantCommand("gold", 5), _ => [1]);

    private static CommandInvocation Adjust(ActorContext actor, string requestId) =>
        new(AdjustResourceHandler.Operation, actor, requestId, "hash", new AdjustResourceCommand("gold", 7, "parity"), _ => [1]);

    /// <summary>The operation of the line's command: a <c>gm_adjust</c> ledger line comes from economy.adjust, every other from cheat.grant.</summary>
    private static string OperationOf(JsonObject record) =>
        record["event"]!.GetValue<string>() == "ledger" && record["sourceType"]!.GetValue<string>() == AdjustResourceHandler.SourceType
            ? AdjustResourceHandler.Operation
            : CheatGrantHandler.Operation;

    private static JsonObject Sorted(JsonObject record)
    {
        var sorted = new JsonObject();
        foreach (var (key, value) in record.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sorted[key] = value?.DeepClone();
        }

        return sorted;
    }

    private static JsonArray ReadFixture()
    {
        var path = Path.Combine(RepositoryRoot(), FixturePath);
        File.Exists(path).ShouldBeTrue($"{FixturePath} is missing. Fix: run this test once with UPDATE_GOLDEN=1 on the v0.8.0 code.");
        return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsArray();
    }

    private static void WriteFixture(JsonArray lines)
    {
        var path = Path.Combine(RepositoryRoot(), FixturePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, lines.ToJsonString(Indented) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GameServer.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("GameServer.slnx not found above the test output.");
    }
}
