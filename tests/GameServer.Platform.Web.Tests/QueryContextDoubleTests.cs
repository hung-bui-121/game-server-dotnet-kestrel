using GameServer.Actors;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Queries;
using GameServer.TestKit;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 020 T031 (FR-050): the query-context double and <see cref="QueryCheck"/> — build errors, defaults, seeds and statuses, the
/// runner's rules and messages (declared reads, target, malformed ids, account codes) and typed read failures.
/// </summary>
public sealed class QueryContextDoubleTests
{
    private const string Other = "p_other";

    private static QueryContextDouble Card() => QueryContextDouble.Create(ProbeCardHandler.Descriptor.Operation, new IdentityModule(), new QueryProbeModule());

    private static QueryContextDouble Self() => QueryContextDouble.Create(ProbeSelfHandler.Descriptor.Operation, new IdentityModule(), new QueryProbeModule());

    private static Task<QueryCheckReport<string>> RunCardAsync(QueryContextDouble context, ProbeMode mode, string target = Other) =>
        QueryCheck.RunAsync(new ProbeCardHandler(), context, new ProbeQuery(target, mode));

    [Fact]
    public void An_unknown_query_names_the_registered_queries_and_a_missing_module_names_the_aggregate()
    {
        var unknown = Should.Throw<ArgumentException>(() => QueryContextDouble.Create("qprobe.nope", new IdentityModule(), new QueryProbeModule()));
        var missing = Should.Throw<ArgumentException>(() => QueryContextDouble.Create(ProbeCardHandler.Descriptor.Operation, new QueryProbeModule()));

        unknown.Message.ShouldStartWith(
            "Query 'qprobe.nope' is not registered by the given modules. Registered queries: qprobe.card, qprobe.self. " +
            "Fix: pass the module that registers the query.");
        missing.Message.ShouldStartWith(
            "Query 'qprobe.card' declares aggregate 'profile' in Reads, but no given module registers it. Fix: pass the module that registers it.");
    }

    [Fact]
    public void Defaults_are_the_test_player_and_fixed_time_and_configuration_freezes_on_first_use()
    {
        var context = Card();

        context.Actor.PlayerId.ShouldBe("p_test");
        context.Actor.ActorType.ShouldBe(ActorType.Player);
        context.Now.ShouldBe(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        context.Descriptor.ShouldBeSameAs(ProbeCardHandler.Descriptor);
        Should.Throw<InvalidOperationException>(() => context.AsPlayer("p_late")).Message.ShouldContain("configure the double before running the handler");
    }

    [Fact]
    public async Task Seeded_aggregates_of_another_player_are_read_once_each_in_call_order()
    {
        var context = Card()
            .Seed(Other, IdentityAggregates.Profile, new ProfileState { DisplayName = "Ann" })
            .Seed(Other, QueryProbeModule.Card, new QpCardState { Name = "ann", Score = 7 });

        var report = await RunCardAsync(context, ProbeMode.Card);

        report.IsOk.ShouldBeTrue();
        report.Outcome!.Value.Result.ShouldBe("ann|7");
        report.Reads.ShouldBe([new RecordedRead(Other, IdentityAggregates.Profile), new RecordedRead(Other, QueryProbeModule.Card)]);
    }

    [Fact]
    public async Task A_player_with_one_seed_reads_the_others_as_default_state()
    {
        var context = Card().Seed(Other, QueryProbeModule.Card, new QpCardState { Name = "x", Score = 1 });

        var report = await RunCardAsync(context, ProbeMode.Card);

        report.Code.ShouldBe("OK");
        report.Outcome!.Value.Result.ShouldBe("x|1");
    }

    [Fact]
    public async Task Unknown_given_unavailable_and_malformed_players_are_unavailable_without_a_read()
    {
        var context = Card()
            .Seed("p_deleted", QueryProbeModule.Card, new QpCardState())
            .WithStatus("p_deleted", PlayerStatus.Unavailable)
            .WithStatus("bad id!", PlayerStatus.Active);

        var unknown = await RunCardAsync(context, ProbeMode.Card, "p_nobody");
        var deleted = await RunCardAsync(context, ProbeMode.Card, "p_deleted");
        var malformed = await RunCardAsync(context, ProbeMode.Card, "bad id!");

        unknown.Code.ShouldBe(QueryProbeCodes.Unavailable.Name);
        deleted.Code.ShouldBe(QueryProbeCodes.Unavailable.Name);
        malformed.Code.ShouldBe(QueryProbeCodes.Unavailable.Name);
        context.Reads.ShouldBeEmpty();
        context.Violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_caller_is_active_and_another_players_status_comes_from_the_seeds()
    {
        var context = Card().AsPlayer("p_me").Seed(Other, QueryProbeModule.Card, new QpCardState());

        (await RunCardAsync(context, ProbeMode.Status, "p_me")).Outcome!.Value.Result.ShouldBe(nameof(PlayerStatus.Active));
        (await RunCardAsync(context, ProbeMode.Status)).Outcome!.Value.Result.ShouldBe(nameof(PlayerStatus.Active));
        (await RunCardAsync(context, ProbeMode.Status, "p_nobody")).Outcome!.Value.Result.ShouldBe(nameof(PlayerStatus.Unavailable));
    }

    [Fact]
    public async Task An_undeclared_read_is_the_runners_violation_and_answers_internal()
    {
        var context = Card().Seed(Other, QueryProbeModule.Card, new QpCardState());

        var report = await RunCardAsync(context, ProbeMode.Undeclared);

        report.Code.ShouldBe("INTERNAL");
        report.IsOk.ShouldBeFalse();
        report.Exception.ShouldBeOfType<InvalidOperationException>();
        report.Violations.ShouldBe(
            ["Query 'qprobe.card' read aggregate 'qp_secret' which is not declared in Reads (FR-022). Fix: add it to the QueryDescriptor's Reads."]);
    }

    [Fact]
    public async Task A_self_query_reads_the_callers_server_only_state_but_not_another_players()
    {
        var context = Self().AsPlayer("p_me").Seed("p_me", QueryProbeModule.Secret, new QpSecretState { Secret = "s3" });

        var own = await QueryCheck.RunAsync(new ProbeSelfHandler(), context, new ProbeQuery("p_me", ProbeMode.Card));
        var other = await QueryCheck.RunAsync(new ProbeSelfHandler(), context, new ProbeQuery(Other, ProbeMode.Card));

        own.IsOk.ShouldBeTrue();
        own.Outcome!.Value.Result.ShouldBe("s3");
        other.Code.ShouldBe("INTERNAL");
        other.Violations.ShouldHaveSingleItem().ShouldStartWith($"Query 'qprobe.self' read player {Other}, not the caller, but its target is Self (FR-022).");
    }

    [Theory]
    [InlineData(AggregateReadFailureReason.Unreadable, "AGGREGATE_UNREADABLE")]
    [InlineData(AggregateReadFailureReason.VersionAhead, "AGGREGATE_VERSION_AHEAD")]
    public async Task A_broken_aggregate_is_the_typed_read_failure(AggregateReadFailureReason reason, string code)
    {
        var context = Card().Break(Other, QueryProbeModule.Card, reason);

        var report = await RunCardAsync(context, ProbeMode.Card);

        report.Code.ShouldBe(code);
        report.Violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_handler_may_catch_the_typed_read_failure()
    {
        var context = Card().Break(Other, QueryProbeModule.Card);

        var report = await RunCardAsync(context, ProbeMode.CatchUnreadable);

        report.Code.ShouldBe(QueryProbeCodes.Broken.Name);
        report.Exception.ShouldBeNull();
    }

    [Theory]
    [InlineData(ProbeMode.RejectAccountDeleted, "ACCOUNT_DELETED")]
    [InlineData(ProbeMode.ThrowSessionReplaced, "SESSION_REPLACED")]
    public async Task An_account_code_is_a_violation_and_answers_internal(ProbeMode mode, string answered)
    {
        var report = await RunCardAsync(Card(), mode);

        report.Code.ShouldBe("INTERNAL");
        report.Violations.ShouldHaveSingleItem().ShouldStartWith($"Query 'qprobe.card' answered {answered}; a query never answers ACCOUNT_DELETED");
    }

    [Fact]
    public async Task Business_rejections_and_exceptions_are_reported_like_the_runner()
    {
        var business = await RunCardAsync(Card(), ProbeMode.RejectBusiness);
        var conflict = await RunCardAsync(Card(), ProbeMode.RejectConflict);
        var thrown = await RunCardAsync(Card(), ProbeMode.Throw);

        business.Code.ShouldBe(QueryProbeCodes.Unavailable.Name);
        business.Outcome!.Value.Details!["why"].ShouldBe("business");
        conflict.Code.ShouldBe(QueryProbeCodes.Conflict.Name);
        thrown.Code.ShouldBe("INTERNAL");
        thrown.Exception!.Message.ShouldBe("probe handler failure");
        thrown.Violations.ShouldBeEmpty();
    }

    [Fact]
    public void Seeds_must_be_declared_and_of_the_state_type()
    {
        var context = Card();

        Should.Throw<ArgumentException>(() => context.Seed(Other, QueryProbeModule.Secret, new QpSecretState())).Message
            .ShouldStartWith("Aggregate 'qp_secret' is not declared in Reads of 'qprobe.card' (profile, qp_card).");
        Should.Throw<ArgumentException>(() => context.Seed(Other, QueryProbeModule.Card, new QpSecretState())).Message
            .ShouldStartWith("Aggregate 'qp_card' has state type QpCardState, not QpSecretState.");
    }
}
