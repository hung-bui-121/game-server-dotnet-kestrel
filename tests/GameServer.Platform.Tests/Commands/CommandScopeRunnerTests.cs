using System.Text;
using System.Text.Json;
using GameServer.Actors;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 024 T014 (US1, FR-003..FR-008): a scoped command loads, checks and commits only its request's scope; a scope outside the bound
/// is <c>INTERNAL</c> before any read; the scope resolver runs once per execution and never on a replay; guards see the bound.
/// </summary>
public sealed class CommandScopeRunnerTests : IDisposable
{
    private const string Player = "p_scope";

    private readonly ScopeCalls _calls = new();
    private readonly RunnerHarness _harness;
    private readonly RecordingStore _recording;
    private readonly CommandRunner _runner;
    private readonly MetricCollector _metrics;

    public CommandScopeRunnerTests()
    {
        _harness = new RunnerHarness(null, ScopeModule.Create(_calls));
        _recording = new RecordingStore(_harness.Store);
        _runner = _harness.CreateRunner(_recording);
        _metrics = new MetricCollector(_harness.Metrics);
    }

    public void Dispose()
    {
        _metrics.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public async Task The_transaction_reads_only_the_scope_and_the_receipt_in_bound_order()
    {
        var execution = await RunAsync(ScopeModule.Request([ScopeModule.A], [ScopeModule.R], gets: [ScopeModule.R], writes: [ScopeModule.A]));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var keys = _recording.ReadKeys.ShouldHaveSingleItem();
        keys.Select(k => k.ToString()).ShouldBe(
            [$"pa_scope_a/{Player}", $"pa_scope_r/{Player}", $"receipts/rcpt::{execution.ReceiptId}"]);
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_receipt_records_the_scope_and_updates_list_only_written_visible_aggregates()
    {
        var execution = await RunAsync(ScopeModule.Request([ScopeModule.B, ScopeModule.A], [ScopeModule.R], writes: [ScopeModule.A, ScopeModule.B]));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var receipt = JsonDocument.Parse(_recording.Inserts.Single(i => i.Key.Collection == ReceiptDocument.Collection).Json).RootElement;
        receipt.GetProperty("schemaVersions").EnumerateObject().Select(p => p.Name).ShouldBe([ScopeModule.A, ScopeModule.B, ScopeModule.R]);
        receipt.GetProperty("aggregates").EnumerateArray().Select(a => a.GetProperty("aggregateId").GetString()).ShouldBe([ScopeModule.A, ScopeModule.B]);
        execution.Updates.Select(u => u.AggregateId).ShouldBe([ScopeModule.A], "scope_b is server-only");
    }

    [Fact]
    public async Task A_write_of_an_aggregate_the_scope_does_not_load_is_DAT_11_with_the_scope_and_the_bound()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(ScopeModule.Request([ScopeModule.A], [ScopeModule.R], writes: [ScopeModule.B])));

        ex.Message.ShouldBe(
            "Command 'scope.run' accessed aggregate 'scope_b' which is not declared in Touches or Reads (DAT-11). It is outside this request's " +
            "scope (Touches [scope_a], Reads [scope_r]); the command's bound is Touches [scope_a, scope_b, scope_c], Reads [scope_r, scope_s].");
        Committed().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_write_of_a_scope_read_is_DAT_09_with_the_scope_and_the_bound()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(ScopeModule.Request([ScopeModule.A], [ScopeModule.B], writes: [ScopeModule.B])));

        ex.Message.ShouldBe(
            "Command 'scope.run' wrote aggregate 'scope_b' which is not declared in Touches (DAT-09). It is outside this request's scope " +
            "(Touches [scope_a], Reads [scope_b]); the command's bound is Touches [scope_a, scope_b, scope_c], Reads [scope_r, scope_s].");
        Committed().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_read_outside_the_scope_is_DAT_11_with_the_scope_and_the_bound()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(ScopeModule.Request([ScopeModule.A], [ScopeModule.R], gets: [ScopeModule.S])));

        ex.Message.ShouldEndWith(
            "(DAT-11). It is outside this request's scope (Touches [scope_a], Reads [scope_r]); the command's bound is Touches [scope_a, scope_b, " +
            "scope_c], Reads [scope_r, scope_s].");
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("empty")]
    [InlineData("repeated")]
    [InlineData("read-in-touches")]
    public async Task A_scope_outside_the_bound_is_INTERNAL_before_any_read_with_one_reported_line(string name)
    {
        var request = name switch
        {
            "outside" => ScopeModule.Request(["other"], []),
            "empty" => ScopeModule.Request([], []),
            "repeated" => ScopeModule.Request([ScopeModule.A, ScopeModule.A], []),
            _ => ScopeModule.Request([ScopeModule.A], [ScopeModule.A]),
        };

        var ex = await Should.ThrowAsync<GameServerException>(() => RunAsync(request));

        ex.Code.ShouldBe(CoreErrorCodes.Internal);
        ReportedFailure.IsReported(ex).ShouldBeTrue("the error middleware adds no second line");
        _recording.BodyRuns.ShouldBe(0, "no transaction ran");
        _recording.ReadKeys.ShouldBeEmpty();
        var line = _harness.RunnerLogs.ShouldHaveSingleItem();
        line.ShouldStartWith($"Error: Command scope.run scope from {typeof(ScopeProbeResolver).FullName} is outside its declared bound: ");
        line.ShouldContain("Fix:");
        line.ShouldBe("Error: " + ex.Detail);
        _metrics.SumTagged("command_results_total", ("operation", ScopeModule.Operation), ("code", "INTERNAL")).ShouldBe(1);
    }

    [Fact]
    public async Task A_GameServerException_of_the_resolver_is_answered_as_is_with_nothing_read()
    {
        var ex = await Should.ThrowAsync<GameServerException>(() => RunAsync(ScopeModule.Request(null, null, fail: ScopeModule.ThrowBadRequest)));

        ex.Code.ShouldBe(CoreErrorCodes.BadRequest);
        _recording.BodyRuns.ShouldBe(0);
        _harness.RunnerLogs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Any_other_exception_of_the_resolver_propagates_as_a_bug()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(ScopeModule.Request(null, null, fail: ScopeModule.ThrowInvalid)));

        _recording.BodyRuns.ShouldBe(0);
        _metrics.SumTagged("command_results_total", ("operation", ScopeModule.Operation), ("code", "INTERNAL")).ShouldBe(1);
    }

    [Fact]
    public async Task The_resolver_runs_once_across_transaction_attempts()
    {
        _harness.Store.Faults.Enqueue(StoreFault.ConflictOnce, 2);

        var execution = await RunAsync(ScopeModule.Request([ScopeModule.A], [], writes: [ScopeModule.A]));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        _recording.BodyRuns.ShouldBe(3);
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_resolver_runs_once_across_insert_race_rounds()
    {
        _recording.InsertRaceCollection = "pa_scope_a";
        _recording.InsertRacesToFake = 1;

        var execution = await RunAsync(ScopeModule.Request([ScopeModule.A], [], writes: [ScopeModule.A]));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        _recording.BodyRuns.ShouldBe(2, "one DocumentExists round");
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task No_replay_path_runs_the_resolver()
    {
        var request = ScopeModule.Request([ScopeModule.A], [], writes: [ScopeModule.A]);
        var requestId = Guid.NewGuid().ToString("D");
        await RunAsync(request, requestId);
        _calls.Count.ShouldBe(1);

        var fast = await RunAsync(request, requestId);
        var tryReplay = await _runner.TryReplayAsync(ScopeModule.Operation, RunnerHarness.Player(Player), requestId, BodyHash(request), CancellationToken.None);

        fast.Replayed.ShouldBeTrue();
        tryReplay.ShouldNotBeNull().Replayed.ShouldBeTrue();
        _calls.Count.ShouldBe(1, "the fast replay and TryReplayAsync never compute a scope");
    }

    [Fact]
    public async Task An_in_transaction_replay_adds_no_resolver_call()
    {
        var request = ScopeModule.Request([ScopeModule.A], [], writes: [ScopeModule.A]);
        var requestId = Guid.NewGuid().ToString("D");

        // Another instance commits the same request after this execution's fast replay check found nothing.
        _recording.AfterGet = async _ => (await _harness.RunAsync(ScopeModule.Operation, request, Player, requestId)).Replayed.ShouldBeFalse();
        var execution = await RunAsync(request, requestId);

        execution.Replayed.ShouldBeTrue("the receipt read in the transaction is replayed");
        _calls.Count.ShouldBe(2, "one per execution: the other instance's and this one's (before its transaction), none for the replay");
    }

    [Fact]
    public async Task Guards_receive_the_bound_descriptor()
    {
        var guard = new RecordingGuard();
        _harness.Guards.Add(guard);
        var runner = _harness.CreateRunner(_recording);

        await _harness.RunAsync(ScopeModule.Operation, ScopeModule.Request([ScopeModule.A], []), Player, runner: runner);

        guard.Seen.ShouldHaveSingleItem().ShouldBeSameAs(ScopeModule.Bound);
    }

    [Fact]
    public async Task An_unscoped_command_never_creates_a_scope_resolver()
    {
        using var harness = new RunnerHarness(null, ScopeModule.Create(_calls, Command.Define<ScopeRequest, ScopeResult>(ScopeModule.Bound).HandledBy<ScopeHandler>()));
        var recording = new RecordingStore(harness.Store);

        await harness.RunAsync(ScopeModule.Operation, ScopeModule.Request(["ignored"], null, writes: [ScopeModule.B]), Player, runner: harness.CreateRunner(recording));

        _calls.Count.ShouldBe(0);
        recording.ReadKeys[0].Select(k => k.Collection).ShouldBe(["pa_scope_a", "pa_scope_b", "pa_scope_c", "pa_scope_r", "pa_scope_s", "receipts"]);
    }

    private Task<CommandExecution> RunAsync(ScopeRequest request, string? requestId = null) =>
        _harness.RunAsync(ScopeModule.Operation, request, Player, requestId, runner: _runner);

    private static string BodyHash(ScopeRequest request) => ReceiptIds.BodyHash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));

    private IEnumerable<string> Committed() => _recording.Inserts.Select(i => i.Key.Collection);

    private sealed class RecordingGuard : ICommandGuard
    {
        public List<CommandDescriptor> Seen { get; } = [];

        public ValueTask<ErrorCode?> CheckAsync(ActorContext actor, CommandDescriptor descriptor, CancellationToken cancellationToken)
        {
            Seen.Add(descriptor);
            return ValueTask.FromResult<ErrorCode?>(null);
        }
    }
}
