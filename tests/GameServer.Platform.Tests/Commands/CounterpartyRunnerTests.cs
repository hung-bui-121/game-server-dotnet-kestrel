using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 028 T014 (FR-003..FR-010, FR-014): a command with a counterparty reads the counterparty's documents in the actor's bundle read,
/// commits its writes with the actor's in one transaction, resolves the counterparty once per execution and never on a replay, and keeps
/// the receipt the actor's. Claim reassign and outbox entries about the counterparty follow the runner's rules.
/// </summary>
[Collection(GiveCounterpartyCollection.Name)]
public sealed class CounterpartyRunnerTests
{
    public const string ReceiptFixture = "tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-counterparty.json";
    public const string KeysFixture = "tests/GameServer.Platform.Tests/Commands/Fixtures/receipt-golden-counterparty.keys.txt";

    private const string Actor = "p_actor";
    private const string Other = "p_other";

    public CounterpartyRunnerTests() => GiveCounterparty.Reset();

    [Fact]
    public async Task One_bundle_read_holds_the_actor_keys_then_the_counterparty_keys_then_the_receipt()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);
        var recording = new RecordingStore(h.Store);

        (await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3), Actor, runner: h.CreateRunner(recording))).Code.ShouldBe(CoreErrorCodes.Ok);

        var read = recording.ReadKeys.ShouldHaveSingleItem();
        read.Select(k => k.ToString()).Take(3).ShouldBe(
        [
            CounterpartyModule.Key(CounterpartyModule.Purse, Actor).ToString(),
            CounterpartyModule.Key(CounterpartyModule.Note, Actor).ToString(),
            CounterpartyModule.Key(CounterpartyModule.Bank, Other).ToString(),
        ]);
        read[^1].Collection.ShouldBe(ReceiptDocument.Collection);
        read.Count.ShouldBe(4);
    }

    [Fact]
    public async Task The_counterparty_write_commits_with_the_actor_write_and_the_receipt_keeps_no_counterparty_data()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);
        var recording = new RecordingStore(h.Store);

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3), Actor, runner: h.CreateRunner(recording));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        State(h, CounterpartyModule.Bank, Other).ShouldBe(13);
        State(h, CounterpartyModule.Purse, Actor).ShouldBe(-3);
        recording.Operations.ShouldBe(["read pa_cp_purse,pa_cp_note,pa_cp_bank,receipts", "insert pa_cp_purse", "replace pa_cp_bank", "insert receipts"]);

        var receiptJson = recording.Inserts.Single(i => i.Key.Collection == ReceiptDocument.Collection).Json;
        var receipt = ReceiptDocument.FromJson(ReceiptDocument.KeyFor(execution.ReceiptId!), JsonNode.Parse(receiptJson)!.AsObject());

        // Only the module's own result (base64) may mention the counterparty; no framework field of the receipt does.
        var framework = JsonNode.Parse(receiptJson)!.AsObject();
        framework.Remove("resultCompact");
        framework.ToJsonString().ShouldNotContain(Other);
        receipt.SchemaVersions.Keys.ShouldBe([CounterpartyModule.Purse, CounterpartyModule.Note], ignoreOrder: true);
        receipt.Aggregates.Select(a => a.AggregateId).ShouldBe([CounterpartyModule.Purse]);
        execution.Updates.Select(u => u.AggregateId).ShouldBe([CounterpartyModule.Purse], "updates are the actor's client-visible writes only");
    }

    [Fact]
    public async Task A_failure_after_staging_commits_neither_write()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);
        var recording = new RecordingStore(h.Store) { InsertRaceCollection = ReceiptDocument.Collection, InsertRacesToFake = 3 };

        var ex = await Should.ThrowAsync<GameServerException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3), Actor, runner: h.CreateRunner(recording)));

        ex.Code.ShouldBe(CoreErrorCodes.ConcurrentUpdate);
        recording.Operations.ShouldContain("replace pa_cp_bank");
        State(h, CounterpartyModule.Bank, Other).ShouldBe(10);
        h.Store.Peek(CounterpartyModule.Key(CounterpartyModule.Purse, Actor)).ShouldBeNull();
    }

    [Fact]
    public async Task A_missing_counterparty_document_reads_as_null_and_may_not_be_written()
    {
        using var h = Harness();

        var seen = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "get-only"), Actor);
        var write = await Should.ThrowAsync<InvalidOperationException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "set-missing"), Actor));

        Result(seen).CounterpartyBank.ShouldBe(-1);
        write.Message.ShouldContain("never creates another player's data");
        h.Store.Peek(CounterpartyModule.Key(CounterpartyModule.Bank, Other)).ShouldBeNull();
        h.Store.All(ReceiptDocument.Collection).Count(d => d.Content["operation"]!.GetValue<string>() == GiveHandler.Operation).ShouldBe(1, "only get-only committed");
    }

    [Fact]
    public async Task A_counterparty_write_outside_the_counterparty_touches_is_a_module_bug()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "set-undeclared"), Actor));

        ex.Message.ShouldBe("Command 'cp.give' wrote counterparty aggregate 'cp_note' which is not declared in CounterpartyTouches (DAT-09).");
    }

    [Fact]
    public async Task The_resolver_runs_once_per_execution_and_never_on_a_replay()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);
        var requestId = Guid.NewGuid().ToString("D");
        var request = new GiveRequest(Other, 3);
        var recording = new RecordingStore(h.Store);
        recording.AfterRead = async keys =>
        {
            if (keys.Any(k => k.Collection == ReceiptDocument.Collection))
            {
                // The counterparty's own command commits between this attempt's read and its write: the execution re-runs.
                recording.AfterRead = null;
                await DepositAsync(h, Other, 100);
            }
        };

        var first = await h.RunAsync(GiveHandler.Operation, request, Actor, requestId, runner: h.CreateRunner(recording));
        var replay = await h.RunAsync(GiveHandler.Operation, request, Actor, requestId);

        first.Code.ShouldBe(CoreErrorCodes.Ok);
        recording.BodyRuns.ShouldBeGreaterThan(1, "the conflict re-ran the attempt or the round");
        replay.Replayed.ShouldBeTrue();
        GiveCounterparty.Calls.ShouldBe(1);
        State(h, CounterpartyModule.Bank, Other).ShouldBe(113, "both the counterparty's deposit and the gift");
        (await h.Runner.TryReplayAsync(GiveHandler.Operation, RunnerHarness.Player(Actor), requestId, replay.ReceiptId is null ? string.Empty : Hash(request), CancellationToken.None))
            .ShouldNotBeNull();
        GiveCounterparty.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(Actor, "named the actor's own player")]
    [InlineData("not a player id!", "returned a value that is not a player id")]
    [InlineData("throw", "threw System.FormatException")]
    public async Task A_resolver_bug_is_one_error_line_and_internal_before_anything_is_read(string to, string problem)
    {
        using var h = Harness();
        var recording = new RecordingStore(h.Store);

        var ex = await Should.ThrowAsync<GameServerException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest(to, 3), Actor, runner: h.CreateRunner(recording)));

        ex.Code.ShouldBe(CoreErrorCodes.Internal);
        recording.ReadKeys.ShouldBeEmpty();
        h.RunnerLogs.Where(l => l.StartsWith("Error:", StringComparison.Ordinal)).ShouldHaveSingleItem().ShouldBe(
            $"Error: Command cp.give refused with INTERNAL: counterparty resolver {typeof(GiveCounterparty).FullName} {problem}. Nothing was read or " +
            "written. Fix: return the other player's id or null from ICounterpartyResolver.Resolve (slice 028 FR-003).");
    }

    [Fact]
    public async Task A_game_exception_of_the_resolver_is_answered_as_is()
    {
        using var h = Harness();

        var ex = await Should.ThrowAsync<GameServerException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest("game", 3), Actor));

        ex.Code.ShouldBe(CoreErrorCodes.BadRequest);
        h.RunnerLogs.ShouldNotContain(l => l.StartsWith("Error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_null_counterparty_runs_without_one_and_reads_only_the_actor_keys()
    {
        using var h = Harness();
        var recording = new RecordingStore(h.Store);

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest("none", 3, "get-only"), Actor, runner: h.CreateRunner(recording));

        Result(execution).Seen.ShouldBeNull();
        recording.ReadKeys.ShouldHaveSingleItem().Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_reassign_moves_the_marker_with_its_fields_to_the_new_owner_in_the_same_commit()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10, claim: "c1");
        var marker = new DocumentKey(CounterpartyModule.Claims, "c1");

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "reassign"), Actor);

        Result(execution).Reassignment.ShouldBe("Reassigned");
        var stored = h.Store.Peek(marker).ShouldNotBeNull();
        stored["playerId"]!.GetValue<string>().ShouldBe(Actor);
        stored["receiptId"]!.GetValue<string>().ShouldBe(execution.ReceiptId);
        stored["reassignedAtUtc"]!.GetValue<string>().ShouldBe("2026-10-26T00:00:00.000Z");
        stored["attributes"]!["kept"]!.GetValue<string>().ShouldBe("yes");
        State(h, CounterpartyModule.Bank, Other).ShouldBe(13);
        var receipt = ReceiptDocument.FromStored((await h.Store.GetAsync(ReceiptDocument.KeyFor(execution.ReceiptId!), CancellationToken.None))!);
        receipt.ClaimKeys.ShouldBe(["cp_claims/c1"]);
    }

    [Fact]
    public async Task A_reassign_answers_missing_other_owner_and_already_new_owner_without_staging()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);
        await DepositAsync(h, "p_third", 1, claim: "held");
        await DepositAsync(h, Actor, 1, claim: "mine");

        var missing = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 1, "reassign", "nobody"), Actor);
        var other = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 1, "reassign", "held"), Actor);
        var already = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 1, "reassign", "mine"), Actor);

        Result(missing).Reassignment.ShouldBe("Missing");
        Result(other).Reassignment.ShouldBe("OtherOwner");
        Result(already).Reassignment.ShouldBe("AlreadyNewOwner");
        h.Store.Peek(new DocumentKey(CounterpartyModule.Claims, "held"))!["playerId"]!.GetValue<string>().ShouldBe("p_third");
        h.Store.Peek(new DocumentKey(CounterpartyModule.Claims, "mine"))!["reassignedAtUtc"].ShouldBeNull();
        h.Store.Peek(new DocumentKey(CounterpartyModule.Claims, "nobody")).ShouldBeNull();
    }

    [Fact]
    public async Task A_claim_move_re_reads_the_counterparty_documents_the_bundle_read_found_missing_after_staging_the_move()
    {
        using var h = Harness();
        await SeedClaimWithoutBankAsync(h, "c1");
        var recording = new RecordingStore(h.Store);

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "reassign"), Actor, runner: h.CreateRunner(recording));

        Result(execution).Reassignment.ShouldBe("Reassigned");
        recording.Operations.ShouldBe(
            ["read pa_cp_purse,pa_cp_note,pa_cp_bank,receipts", "read cp_claims", "replace cp_claims", "read pa_cp_bank", "insert receipts"]);
        h.Store.Peek(new DocumentKey(CounterpartyModule.Claims, "c1"))!["playerId"]!.GetValue<string>().ShouldBe(Actor);
    }

    [Fact]
    public async Task A_counterparty_document_created_between_the_bundle_read_and_the_claim_read_re_runs_the_claim_move()
    {
        using var h = Harness();
        await SeedClaimWithoutBankAsync(h, "c1");
        var recording = new RecordingStore(h.Store);
        var created = false;
        recording.AfterRead = async keys =>
        {
            // After the first attempt's bundle read: the counterparty's own command creates its bank before the claim is read.
            if (!created && keys.Count > 1)
            {
                created = true;
                await DepositAsync(h, Other, 10);
            }
        };

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "reassign"), Actor, runner: h.CreateRunner(recording));

        recording.BodyRuns.ShouldBe(2, "the first attempt decided on a missing bank that exists now");
        Result(execution).CounterpartyBank.ShouldBe(13, "the re-run read the bank the deposit created");
        State(h, CounterpartyModule.Bank, Other).ShouldBe(13);
        h.Store.Peek(new DocumentKey(CounterpartyModule.Claims, "c1"))!["playerId"]!.GetValue<string>().ShouldBe(Actor);
    }

    [Fact]
    public async Task A_claim_move_from_a_counterparty_whose_documents_exist_reads_nothing_more()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10, claim: "c1");
        var recording = new RecordingStore(h.Store);

        (await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 3, "reassign"), Actor, runner: h.CreateRunner(recording))).Code.ShouldBe(CoreErrorCodes.Ok);

        recording.Operations.Count(o => o.StartsWith("read ", StringComparison.Ordinal)).ShouldBe(2, "the bundle read and the claim read");
    }

    [Theory]
    [InlineData("reassign-third", "the expected and the new owner must be the actor's player and the counterparty")]
    [InlineData("claim-reassign", "used claim 'cp_claims/c1' twice")]
    [InlineData("claim-then-reassign", "exceeded MaxClaimMarkers = 1 (DAT-04)")]
    [InlineData("outbox-other", "neither the actor's player nor the command's counterparty")]
    public async Task Claim_and_outbox_misuse_is_a_module_bug(string mode, string message)
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 1, mode), Actor));

        ex.Message.ShouldContain(message);
    }

    [Fact]
    public async Task An_entry_for_the_counterparty_names_it_and_the_actor_entry_stays_as_before()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10);

        var execution = await h.RunAsync(GiveHandler.Operation, new GiveRequest(Other, 2, "events"), Actor);

        var stored = h.Store.Peek(ReceiptDocument.KeyFor(execution.ReceiptId!)).ShouldNotBeNull();
        var outbox = stored["outbox"]!.AsArray();
        outbox.Count.ShouldBe(2);
        outbox[0]!.AsObject().ContainsKey("playerId").ShouldBeFalse();
        outbox[1]!["playerId"]!.GetValue<string>().ShouldBe(Other);
    }

    [Fact]
    public async Task A_counterparty_command_stores_the_pinned_receipt_and_reads_the_pinned_keys()
    {
        using var h = Harness();
        await DepositAsync(h, Other, 10, claim: "c1");
        var recording = new RecordingStore(h.Store);

        var execution = await h.RunAsync(
            GiveHandler.Operation, new GiveRequest(Other, 3, "reassign"), Actor, "00000000-0000-4000-8000-000000000028", runner: h.CreateRunner(recording));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        GoldenFiles.Match(ReceiptFixture, recording.Inserts.Single(i => i.Key.Collection == ReceiptDocument.Collection).Json);
        GoldenFiles.Match(KeysFixture, CommandReceiptGoldenTests.KeyLines(recording.ReadKeys));
    }

    private static RunnerHarness Harness() => new(null, CounterpartyModule.Create());

    private static async Task DepositAsync(RunnerHarness h, string playerId, long amount, string? claim = null) =>
        (await h.RunAsync(DepositHandler.Operation, new DepositRequest(amount, claim), playerId)).Code.ShouldBe(CoreErrorCodes.Ok);

    /// <summary>A claim marker of <see cref="Other"/>, who has no <c>cp_bank</c> document (as an identity mapping without an account).</summary>
    private static async Task SeedClaimWithoutBankAsync(RunnerHarness h, string claim) =>
        (await h.Store.InsertIfAbsentAsync(
            new DocumentKey(CounterpartyModule.Claims, claim), new JsonObject { ["playerId"] = Other }, CancellationToken.None)).ShouldBeTrue();

    private static long State(RunnerHarness h, string aggregateId, string playerId) =>
        h.Store.Peek(CounterpartyModule.Key(aggregateId, playerId)).ShouldNotBeNull()["state"]!["value"]?.GetValue<long>() ?? 0;

    private static GiveResult Result(CommandExecution execution) =>
        System.Text.Json.JsonSerializer.Deserialize<GiveResult>(execution.Result)!;

    private static string Hash(GiveRequest request) =>
        ReceiptIds.BodyHash(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(request)));
}

/// <summary>The tests that count <see cref="GiveCounterparty.Calls"/> share a static counter: they never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GiveCounterpartyCollection
{
    public const string Name = "GiveCounterparty";
}
