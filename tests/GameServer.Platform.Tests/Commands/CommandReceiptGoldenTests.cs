using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 024 T002 (FR-012, SC-001): the receipt and the transaction read keys of an unscoped command, pinned on the 023 runner before
/// the per-request scope was added. A command with Touches 2, Reads 1, one claim, one analytics entry and a committed business code
/// runs with a fixed clock, actor, player and request id; the inserted <c>rcpt::</c> JSON and the ordered keys of the transaction read
/// must stay byte-for-byte the fixtures (<c>UPDATE_GOLDEN=1</c> rewrites them; only ever on the code they pin).
/// </summary>
public sealed class CommandReceiptGoldenTests
{
    public const string ReceiptFixture = "tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-unscoped.json";
    public const string KeysFixture = "tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-unscoped.keys.txt";

    private const string PlayerId = "p_golden";
    private const string RequestId = "00000000-0000-4000-8000-000000000024";

    [Fact]
    public async Task An_unscoped_command_stores_the_pinned_receipt_and_reads_the_pinned_keys()
    {
        using var harness = new RunnerHarness(null, GoldenModule.Create());
        var recording = new RecordingStore(harness.Store);
        var runner = harness.CreateRunner(recording);

        var execution = await harness.RunAsync(GoldenHandler.Operation, new GoldenRequest("claim-1", 7), PlayerId, RequestId, runner: runner);

        execution.Code.ShouldBe(GoldenModule.Done);
        var receipt = recording.Inserts.Where(i => i.Key.Collection == ReceiptDocument.Collection).ShouldHaveSingleItem();
        GoldenFiles.Match(ReceiptFixture, receipt.Json);
        GoldenFiles.Match(KeysFixture, KeyLines(recording.ReadKeys));
    }

    /// <summary>One line per transaction read call: its keys in order, <c>collection/key</c>, comma separated.</summary>
    public static string KeyLines(IEnumerable<IReadOnlyList<DocumentKey>> reads) =>
        string.Concat(reads.Select(keys => string.Join(",", keys) + "\n"));
}

public sealed record GoldenRequest(string ClaimKey, long Amount);

public sealed record GoldenResult(long Total);

public sealed record GoldenState
{
    public long Value { get; init; }

    public string Note { get; init; } = string.Empty;
}

/// <summary>The command of the golden pin: claims, reads <c>golden_r</c>, writes both Touches, one analytics entry, commits a business code.</summary>
public sealed class GoldenHandler : ICommandHandler<GoldenRequest, GoldenResult>
{
    public const string Operation = "golden.run";

    public static AnalyticsEventType Event { get; } = new("golden_event", 1, "eventTime");

    public static CommandDescriptor Descriptor { get; } =
        new(Operation, touches: [GoldenModule.A, GoldenModule.B], reads: [GoldenModule.R], maxClaimMarkers: 1);

    public async ValueTask<CommandOutcome<GoldenResult>> HandleAsync(GoldenRequest request, ICommandContext context)
    {
        if (!await context.TryClaimAsync(GoldenModule.Claims, request.ClaimKey))
        {
            return CommandOutcome<GoldenResult>.Reject(GoldenErrors.Claimed);
        }

        var read = context.Get<GoldenState>(GoldenModule.R);
        var a = context.Get<GoldenState>(GoldenModule.A);
        context.Set(GoldenModule.A, a with { Value = a.Value + request.Amount, Note = "a:" + request.ClaimKey });
        context.Set(GoldenModule.B, new GoldenState { Value = read.Value + 1, Note = "b" });
        context.AddAnalyticsEvent(Event, new { amount = request.Amount, claim = request.ClaimKey });
        return CommandOutcome<GoldenResult>.Commit(new GoldenResult(a.Value + request.Amount), GoldenModule.Done);
    }
}

public static class GoldenErrors
{
    public static readonly ErrorCode Claimed = new(20101, "GOLDEN_CLAIMED", 200, false, "Claimed.");
}

public static class GoldenModule
{
    public const string A = "golden_a";
    public const string B = "golden_b";
    public const string R = "golden_r";
    public const string Claims = "golden_claims";

    public static readonly ErrorCode Done = new(20102, "GOLDEN_DONE", 200, false, "Done with a business code.");

    public static DescriptorModule Create() => new(new ModuleDescriptor
    {
        Name = "golden",
        DependsOn = ["identity"],
        Aggregates =
        [
            new PlayerAggregateDescriptor<GoldenState>(A, 1, clientVisible: true, () => new GoldenState()),
            new PlayerAggregateDescriptor<GoldenState>(B, 1, clientVisible: false, () => new GoldenState()),
            new PlayerAggregateDescriptor<GoldenState>(R, 1, clientVisible: true, () => new GoldenState()),
        ],
        Commands = [Command.Define<GoldenRequest, GoldenResult>(GoldenHandler.Descriptor).HandledBy<GoldenHandler>()],
        ErrorCodes = new ErrorCodeSet(20100, 20199, GoldenErrors.Claimed, Done),
        Collections = [new CollectionSpec(Claims, Deletion: DeletionTreatment.Anonymize)],
    });
}
