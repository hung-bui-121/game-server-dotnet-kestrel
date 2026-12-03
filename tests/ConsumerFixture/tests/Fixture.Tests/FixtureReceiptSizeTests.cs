using Fixture.Game;
using GameServer.Actors;
using GameServer.Config;
using GameServer.Modules.Identity;
using GameServer.Platform;
using GameServer.Platform.Commands;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Fixture.Tests;

/// <summary>
/// The receipt size of a game command checked with the kit (FG-016, FR-034, SC-005; slice 016 T065): <c>CheckCommit(outcome,
/// encode)</c> measures the receipt the runner would store with the runner's own builder, so a command that would be refused with
/// <c>COMMAND_OUTPUT_TOO_LARGE</c> fails in a unit test. Consumer guide §13.4 takes its example from here.
/// </summary>
public sealed class FixtureReceiptSizeTests
{
    private const string RequestId = "6c1f0e9a-2b3d-4e5f-8a9b-0c1d2e3f4a5b";

    private static readonly IGameConfig Rules =
        TestGameConfig.FromJson(new Dictionary<string, string> { [FixtureModuleDefinition.RulesFile] = "{\"maxLength\":40}" }, "fixture-test");

    /// <summary>The endpoint's result mapping (<c>FixtureModule.MapPlayerApi</c>): the receipt stores these bytes.</summary>
    private static byte[] Encode(object result) => new StringValue { Value = ((SaveNoteResult)result).Text }.ToByteArray();

    [Fact]
    public async Task A_save_fits_the_default_limits()
    {
        var context = CommandContextDouble.Create(SaveNoteHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1").WithConfig(Rules);

        var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote(new string('n', 40)), context);

        outcome.IsOk.ShouldBeTrue();
        context.CheckCommit(outcome, Encode).ShouldBeEmpty();

        // The sizes the runner would store (slice 022, FG-035): no line to parse.
        var preview = context.PreviewCommit(outcome, Encode);
        preview.Commits.ShouldBeTrue();
        preview.ResultBytes.ShouldBe(Encode(outcome.Result!).Length);
        preview.ReceiptBytes!.Value.ShouldBeLessThanOrEqualTo(new CommandSettings().ReceiptMaxBytes);
        preview.Aggregates.ShouldHaveSingleItem().AggregateId.ShouldBe(FixtureModuleDefinition.NotesAggregate);
    }

    [Fact]
    public async Task The_kit_measures_the_receipt_the_host_stores_and_reports_a_limit_it_exceeds()
    {
        // Inline relay off: the stored receipt is the one the runner committed, before the relay strips its outbox (slice 019).
        await using var host = await TestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<FixtureModule>(),
            settings: s => s["GameServer:Outbox:InlineRelayEnabled"] = "false",
            config: TestGameConfig.FromDirectory(FixtureConfigTests.CommittedConfig()));
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var response = await host.BearerClient(login.SessionToken).PostProtobufAsync(FixtureModule.SaveRoute, new StringValue { Value = "hello" }, RequestId);
        var command = await response.ReadProtobufAsync<CommandResponse>();
        command.Code.ShouldBe("OK");
        var key = ReceiptDocument.KeyFor(command.ReceiptId);
        var stored = ReceiptDocument.SizeOf(host.Store.Peek(key).ShouldNotBeNull());
        var receipt = ReceiptDocument.FromJson(key, host.Store.Peek(key)!);

        // Exactly at the limit commits ("greater than" rule); one byte less is the runner's rejection, as the kit's line.
        (await CheckAsync(host, login.PlayerId, receipt, stored)).ShouldBeEmpty();
        (await CheckAsync(host, login.PlayerId, receipt, stored - 1)).ShouldBe(
        [
            $"Command 'fixture.save' receipt would be {stored} bytes; ReceiptMaxBytes is {stored - 1}: the runner rejects the command with " +
            "COMMAND_OUTPUT_TOO_LARGE (part receipt) and nothing commits. Fix: fewer outbox entries (analytics events, audit) or raise GameServer:Commands:ReceiptMaxBytes.",
        ]);
    }

    /// <summary>
    /// The save of <paramref name="playerId"/> in the double with the inputs of the host's receipt: actor (game and environment of the
    /// host, the correlation id, which is stored only when it differs from the request id), request and receipt id, config, time and
    /// the note the welcome initializer created at rev 1. The kit applies the limit as given (the startup ranges are checked by the
    /// host, not by the double).
    /// </summary>
    private static async Task<IReadOnlyList<string>> CheckAsync(TestHost host, string playerId, ReceiptDocument receipt, int receiptMaxBytes)
    {
        var options = host.Services.GetRequiredService<GameServerOptions>();
        var context = CommandContextDouble.Create(SaveNoteHandler.Operation, new IdentityModule(), new FixtureModule())
            .WithActor(new ActorContext(playerId, ActorType.Player, playerId, options.GameId, options.EnvironmentId, new HashSet<string>(), receipt.EffectiveCorrelationId))
            .WithRequestId(receipt.RequestId)
            .WithReceiptId(receipt.ReceiptId)
            .WithConfig(host.Services.GetRequiredService<IGameConfig>())
            .At(receipt.CommittedAt)
            .WithCommandSettings(new CommandSettings { ReceiptMaxBytes = receiptMaxBytes })
            .Seed(FixtureModuleDefinition.NotesAggregate, new NotesState { Text = FixtureWelcomeInitializer.WelcomeText });

        var outcome = await new SaveNoteHandler().HandleAsync(new SaveNote("hello"), context);

        return context.CheckCommit(outcome, Encode);
    }
}
