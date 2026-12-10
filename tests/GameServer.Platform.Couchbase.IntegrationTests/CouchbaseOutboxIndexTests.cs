using System.Diagnostics;
using System.Text.Json.Nodes;
using Couchbase.Query;
using GameServer.Platform.Commands;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// The outbox sweeper's index (<see cref="CouchbaseProvisioner.OutboxDueIndex"/>): pending receipts that are not dead letters. Dead
/// letters keep <c>outboxPending</c> and no expiry, and they are the oldest rows of the sweeper's <c>ORDER BY committedAtUtc</c>
/// scan, so the earlier index (<see cref="CouchbaseProvisioner.PendingOutboxIndex"/>, <c>WHERE outboxPending = true</c>) made every
/// sweep fetch each of them before the first live receipt. The first test needs no cluster; the others run on a real one only.
/// </summary>
public sealed class CouchbaseOutboxIndexTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private const string Receipts = "receipts";
    private const string OnlineState = "online";
    private const int FirstDeadLetters = 3;
    private const int MoreDeadLetters = 20;
    private const int QueryLimit = 10;
    private const int QueryServicePort = 8093;

    /// <summary>Commit times of the seeded receipts, far before any receipt another test could write; dead letters are the oldest.</summary>
    private const string DeadLetterCommittedAt = "2001-01-01T00:00:00.000Z";
    private const string LiveCommittedAt = "2001-01-02T00:00:00.000Z";
    private const string CommittedBefore = "2002-01-01T00:00:00.000Z";
    private const string Now = "2002-01-01T00:00:00.000Z";

    private static readonly TransactionRunOptions Transaction = new(TimeSpan.FromSeconds(10));
    private static readonly TimeSpan IndexOnlineLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IndexPollInterval = TimeSpan.FromMilliseconds(500);

    [Fact]
    public void The_schema_declares_the_due_index_with_the_predicates_of_the_pending_query_and_not_the_earlier_index()
    {
        var schema = new CouchbaseSchema(new ModuleRegistry(), "b", "s");

        var indexes = schema.Indexes();

        indexes.ShouldNotContain(i => i.Name == CouchbaseProvisioner.PendingOutboxIndex, "CREATE INDEX IF NOT EXISTS never changes a definition: the new one has a new name");
        var due = indexes.Single(i => i.Name == CouchbaseProvisioner.OutboxDueIndex);
        due.Collection.ShouldBe(Receipts);
        due.Statement.ShouldBe(
            "CREATE INDEX `ix_receipts_outbox_due` IF NOT EXISTS ON `b`.`s`.`receipts`(committedAtUtc) " +
            "WHERE outboxPending = true AND IFMISSINGORNULL(outboxDeadLetter, false) = false");

        // A partial index serves a query only when the query implies its condition: the statement repeats each predicate on alias r.
        CouchbaseDocumentStore.PendingOutboxStatement.ShouldContain("r.outboxPending = true");
        CouchbaseDocumentStore.PendingOutboxStatement.ShouldContain("IFMISSINGORNULL(r.outboxDeadLetter, false) = false");
        CouchbaseDocumentStore.PendingOutboxStatement.ShouldContain("ORDER BY r.committedAtUtc LIMIT $limit");
    }

    /// <summary>
    /// Review r2 I1 (no cluster needed): the earlier index is a retired one, which the provisioner reports when it still exists; its
    /// note points to the runbook check (EXPLAIN names the new index) that must pass before the operator drops it.
    /// </summary>
    [Fact]
    public void The_earlier_outbox_index_is_a_retired_index_whose_note_names_the_check_before_a_drop()
    {
        var retired = CouchbaseSchema.RetiredIndexes().ShouldHaveSingleItem();

        retired.Collection.ShouldBe(Receipts);
        retired.Name.ShouldBe(CouchbaseProvisioner.PendingOutboxIndex);
        retired.Note.ShouldBe(
            "replaced by ix_receipts_outbox_due; drop it only after EXPLAIN of the outbox sweeper's query names ix_receipts_outbox_due, " +
            "see the deploy guide, 5.5 Provisioning");
    }

    [Fact]
    public async Task The_pending_outbox_query_is_served_by_the_due_index()
    {
        fixture.RequireCouchbase();

        var alone = await ExplainAsync();

        alone.Operators.ShouldNotContain(o => o.StartsWith("PrimaryScan", StringComparison.Ordinal));
        alone.Indexes.ShouldBe([CouchbaseProvisioner.OutboxDueIndex]);

        // A deployment upgraded from an earlier version holds both indexes until the operator drops the earlier one. Which one the
        // planner then picks is recorded, not asserted: if this line names the earlier index, the documented DROP INDEX step is what
        // delivers the benefit (the query is correct with either).
        await CreateEarlierIndexAsync();
        try
        {
            var both = await ExplainAsync();

            both.Operators.ShouldNotContain(o => o.StartsWith("PrimaryScan", StringComparison.Ordinal));
            both.Indexes.ShouldNotBeEmpty();
            both.Indexes.ShouldAllBe(i => i == CouchbaseProvisioner.OutboxDueIndex || i == CouchbaseProvisioner.PendingOutboxIndex);
            TestContext.Current.TestOutputHelper?.WriteLine("With both outbox indexes present the planner scans: " + string.Join(", ", both.Indexes));
        }
        finally
        {
            await QueryAsync($"DROP INDEX `{CouchbaseProvisioner.PendingOutboxIndex}` IF EXISTS ON `{Receipts}`");
        }
    }

    [Fact]
    public async Task Dead_letters_are_not_fetched_by_the_pending_query()
    {
        fixture.RequireCouchbase();
        var live = NewKey();
        await InsertAsync(live, LiveCommittedAt, deadLetter: false);
        await InsertDeadLettersAsync(FirstDeadLetters);

        var few = await RunPendingQueryAsync();
        await InsertDeadLettersAsync(MoreDeadLetters);
        var many = await RunPendingQueryAsync();

        few.Ids.ShouldBe([live.Key]);
        many.Ids.ShouldBe([live.Key]);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Fetched documents: {few.Fetched} with {FirstDeadLetters} dead letters, {many.Fetched} with {FirstDeadLetters + MoreDeadLetters}.");
        many.Fetched.ShouldBe(few.Fetched, "the documents the query fetches must not grow with the number of dead letters");
        few.Fetched.ShouldBe(1, "only the live receipt is in the index");
    }

    private static DocumentKey NewKey() => ReceiptDocument.KeyFor("outboxix" + Guid.NewGuid().ToString("N")[..24]);

    private async Task InsertDeadLettersAsync(int count)
    {
        for (var index = 0; index < count; index++)
        {
            await InsertAsync(NewKey(), DeadLetterCommittedAt, deadLetter: true);
        }
    }

    /// <summary>A pending receipt with the fields the pending query reads; a dead letter keeps <c>outboxPending</c> (as the store leaves it).</summary>
    private async Task InsertAsync(DocumentKey key, string committedAtUtc, bool deadLetter)
    {
        var content = new JsonObject
        {
            ["receiptId"] = key.Key[ReceiptDocument.KeyPrefix.Length..],
            ["playerId"] = "p_outbox_index",
            ["committedAtUtc"] = committedAtUtc,
            ["outboxPending"] = true,
        };
        if (deadLetter)
        {
            content["outboxDeadLetter"] = true;
        }

        await fixture.Store.RunTransactionAsync(
            async tx =>
            {
                await tx.InsertAsync(key, content);
                return true;
            },
            Transaction);
    }

    /// <summary>Runs the sweeper's statement with profiling: the ids it returns and the documents its Fetch operators read.</summary>
    private async Task<(string[] Ids, long Fetched)> RunPendingQueryAsync()
    {
        // Sent to the query service's REST endpoint, not through the SDK: the SDK (3.10, System.Text.Json) hands the profile of a
        // query over as an empty object, so the Fetch operator's counters cannot be read from its metadata.
        var request = new JsonObject
        {
            ["statement"] = CouchbaseDocumentStore.PendingOutboxStatement,
            ["query_context"] = $"default:`{fixture.Options.BucketName}`.`{fixture.Connection.ScopeName}`",
            ["scan_consistency"] = "request_plus",
            ["profile"] = "timings",
            ["$before"] = CommittedBefore,
            ["$now"] = Now,
            ["$limit"] = QueryLimit,
        };
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{IntegrationCluster.AdminUser}:{IntegrationCluster.AdminPassword}")));
        using var content = new StringContent(request.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(new Uri($"http://{IntegrationCluster.ManagementUri.Host}:{QueryServicePort}/query/service"), content);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        answer["status"]?.GetValue<string>().ShouldBe("success", answer.ToJsonString());

        var ids = answer["results"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).ToArray();
        var profile = answer["profile"] ?? throw new InvalidOperationException("The query answered without a profile (profile=timings).");
        var fetched = 0L;
        SumFetched(profile, ref fetched);
        return (ids, fetched);
    }

    private static void SumFetched(JsonNode? node, ref long fetched)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["#operator"]?.GetValue<string>() == "Fetch" && obj["#stats"]?["#itemsIn"] is { } itemsIn)
                {
                    fetched += itemsIn.GetValue<long>();
                }

                foreach (var (_, child) in obj)
                {
                    SumFetched(child, ref fetched);
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    SumFetched(child, ref fetched);
                }

                break;
        }
    }

    private static QueryOptions Parameters(QueryOptions options) =>
        options.Parameter("before", CommittedBefore).Parameter("now", Now).Parameter("limit", QueryLimit);

    private async Task<(IReadOnlyList<string> Operators, IReadOnlyList<string> Indexes)> ExplainAsync()
    {
        var scope = await fixture.Connection.GetScopeAsync();
        var result = await scope.QueryAsync<JsonObject>("EXPLAIN " + CouchbaseDocumentStore.PendingOutboxStatement, Parameters(new QueryOptions()));
        var operators = new List<string>();
        var indexes = new List<string>();
        await foreach (var row in result.Rows)
        {
            Collect(row, operators, indexes);
        }

        return (operators, indexes);
    }

    private static void Collect(JsonNode? node, List<string> operators, List<string> indexes)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["#operator"]?.GetValue<string>() is { } op)
                {
                    operators.Add(op);
                    if (op.StartsWith("IndexScan", StringComparison.Ordinal) || op.StartsWith("PrimaryScan", StringComparison.Ordinal))
                    {
                        indexes.Add(obj["index"]?.GetValue<string>() ?? "?");
                    }
                }

                foreach (var (_, child) in obj)
                {
                    Collect(child, operators, indexes);
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    Collect(child, operators, indexes);
                }

                break;
        }
    }

    /// <summary>The index an earlier version provisioned, as a deployment that upgrades still holds it; waits until it is online.</summary>
    private async Task CreateEarlierIndexAsync()
    {
        await QueryAsync($"CREATE INDEX `{CouchbaseProvisioner.PendingOutboxIndex}` IF NOT EXISTS ON `{Receipts}`(committedAtUtc) WHERE outboxPending = true");
        var watch = Stopwatch.StartNew();
        while (await EarlierIndexStateAsync() != OnlineState)
        {
            (watch.Elapsed < IndexOnlineLimit).ShouldBeTrue($"{CouchbaseProvisioner.PendingOutboxIndex} is not online after {IndexOnlineLimit}.");
            await Task.Delay(IndexPollInterval);
        }
    }

    private async Task<string?> EarlierIndexStateAsync()
    {
        var cluster = await fixture.ClusterAsync();
        var result = await cluster.QueryAsync<string>(
            "SELECT RAW state FROM system:indexes WHERE bucket_id = $bucket AND scope_id = $scope AND keyspace_id = $collection AND name = $name",
            new QueryOptions()
                .Parameter("bucket", fixture.Options.BucketName)
                .Parameter("scope", fixture.Connection.ScopeName)
                .Parameter("collection", Receipts)
                .Parameter("name", CouchbaseProvisioner.PendingOutboxIndex));
        await foreach (var state in result.Rows)
        {
            return state;
        }

        return null;
    }

    /// <summary>A statement in the fixture's scope (its query context), drained.</summary>
    private async Task QueryAsync(string statement)
    {
        var scope = await fixture.Connection.GetScopeAsync();
        var result = await scope.QueryAsync<JsonObject>(statement);
        await foreach (var _ in result.Rows)
        {
        }
    }
}
