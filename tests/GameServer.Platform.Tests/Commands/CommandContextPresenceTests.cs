using System.Text;
using System.Text.Json;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 T033 (FR-051, FR-052): <c>ICommandContext.Presence</c> in the runner's context — a stored aggregate, an absent one, an absent
/// split target whose state came from its source; the answer describes the loaded document, so a <c>Set</c> does not change it; an id the
/// command does not declare (also a split target's hidden source) is the DAT-11 programming error.
/// </summary>
public sealed class CommandContextPresenceTests : IDisposable
{
    private readonly RunnerHarness _h = new(null, new DescriptorModule(SplitProbe.Describe()), new DescriptorModule(PresenceModule()));

    public CommandContextPresenceTests() => _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Presence_reports_the_loaded_document_and_whether_an_absent_state_came_from_a_split()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        SplitDocs.Put(_h, SplitProbe.Note, SplitDocs.Doc(1, 4, new() { ["text"] = "n" }));
        SplitDocs.Put(_h, SplitProbe.Note, SplitDocs.Doc(1, 4, new() { ["text"] = "n" }), "p2");

        (await PresenceAsync([SplitProbe.Note, SplitProbe.Badges, SplitProbe.Streak])).ShouldBe(
            ["split_note=True/4/False", "badges=False/0/True", "streak=False/0/True"]);
        (await PresenceAsync([SplitProbe.Badges], player: "p2")).ShouldBe(["badges=False/0/False"], "no stats: the default, not a split state");
    }

    [Fact]
    public async Task A_set_does_not_change_the_answer()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        (await PresenceAsync([SplitProbe.Badges], set: true)).ShouldBe(["badges=False/0/True"]);
        SplitDocs.Peek(_h, SplitProbe.Badges).ShouldNotBeNull("the command committed its Set");
    }

    [Fact]
    public async Task An_undeclared_id_and_the_hidden_source_are_the_dat_11_error()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        (await PresenceAsync([SplitProbe.Stats, "nope"])).ShouldBe(
        [
            "stats!Command 'split.presence' accessed aggregate 'stats' which is not declared in Touches or Reads (DAT-11).",
            "nope!Command 'split.presence' accessed aggregate 'nope' which is not declared in Touches or Reads (DAT-11).",
        ]);
    }

    private async Task<string[]> PresenceAsync(string[] ids, bool set = false, string player = SplitDocs.Player)
    {
        var execution = await _h.RunAsync(PresenceHandler.Descriptor.Operation, new PresenceRequest(ids, set), player);
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        return JsonSerializer.Deserialize<string[]>(Encoding.UTF8.GetString(execution.Result))!;
    }

    private static ModuleDescriptor PresenceModule() => new()
    {
        Name = "split.presence",
        DependsOn = [SplitProbe.ModuleName],
        Commands = [Command.Define<PresenceRequest, string[]>(PresenceHandler.Descriptor).HandledBy<PresenceHandler>()],
    };

    private sealed record PresenceRequest(string[] Ids, bool Set);

    /// <summary>Touches <c>badges</c> and <c>split_note</c>, reads <c>streak</c>; answers <c>id=Exists/Rev/FromSplit</c> or <c>id!message</c>.</summary>
    private sealed class PresenceHandler : ICommandHandler<PresenceRequest, string[]>
    {
        public static CommandDescriptor Descriptor { get; } = new("split.presence", [SplitProbe.Badges, SplitProbe.Note], reads: [SplitProbe.Streak]);

        public ValueTask<CommandOutcome<string[]>> HandleAsync(PresenceRequest request, ICommandContext context)
        {
            if (request.Set)
            {
                context.Set(SplitProbe.Badges, new SplitBadgesState { Items = ["set"] });
            }

            var answers = request.Ids.Select(id =>
            {
                try
                {
                    var presence = context.Presence(id);
                    return $"{id}={presence.Exists}/{presence.Rev}/{presence.FromSplit}";
                }
                catch (InvalidOperationException ex)
                {
                    return $"{id}!{ex.Message}";
                }
            });
            return ValueTask.FromResult(CommandOutcome<string[]>.Ok(answers.ToArray()));
        }
    }
}
