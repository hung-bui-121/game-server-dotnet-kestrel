using System.Net;
using System.Text;
using GameServer.Actors;
using GameServer.Config;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Hosting;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static GameServer.Platform.Web.Tests.LinkTakeOverHttp;
using ProfileState = GameServer.Modules.Identity.ProfileState;
using WireTakeOver = GameServer.Modules.Identity.Protocol.V1.TakeOverLinkResult;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T045 (FR-030..FR-034): <c>identity.link_conflict</c> answers every FR-031 branch in a <see cref="QueryResponse"/> with no
/// receipt; OK carries the ticket re-bound to the holder's current epoch with its own expiry (review r1 M1) and the game's summary built from a client-visible aggregate (as
/// another player's query sees it) and a server-only one of a holder pending deletion; without a provider the summary is empty; a
/// throwing or oversized provider answers 500 <c>INTERNAL</c>; an unknown read id fails startup; nothing of the holder leaks.
/// </summary>
public sealed class LinkConflictQueryTests
{
    [Fact]
    public async Task Every_branch_of_fr_031_is_a_business_code_without_a_receipt()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var receipts = Receipts(host);

        (await StateOf(host, caller, "garbage")).ShouldBe(("LINK_NOT_CONFLICTED", "changed"));
        (await StateOf(host, await GuestAsync(host), ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "changed"), "a ticket of another caller");
        var claimKey = new GameServer.Platform.Persistence.DocumentKey(IdentityCollections.Identities, KeyOf(pgsId));
        var claim = host.Store.Peek(claimKey)!;
        var third = claim.DeepClone().AsObject();
        third["playerId"] = "p_third";
        host.Store.Seed(claimKey, third);
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "changed"), "a third holder");
        host.Store.Seed(claimKey, claim);
        LinkTakeOverHttpTests.SetProfile(host, holder.PlayerId, p => p with { Ban = new BanInfo { Scope = ["shop"] } });
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_HOLDER_SUSPENDED", null));
        LinkTakeOverHttpTests.SetProfile(host, holder.PlayerId, p => p with
        {
            Ban = new BanInfo { Scope = ["shop"] },
            Deleted = new DeletionInfo { RequestedAtUtc = host.Clock.UtcNow, PurgeAfterUtc = host.Clock.UtcNow, PurgeStartedAtUtc = host.Clock.UtcNow },
        });
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_HOLDER_PURGING", null), "purging comes before the ban");
        await RemoveProfileAsync(host, holder.PlayerId);
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_HOLDER_PURGING", null), "a holder without a profile");
        await TakeOverCommandAsync(host, caller, ticket);
        (await StateOf(host, caller, ticket)).Code.ShouldBe("LINK_HOLDER_PURGING", "the take-over refused: the holder has no profile");

        host.Clock.Advance(TimeSpan.FromSeconds(300));
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "expired"));
        Receipts(host).ShouldBe(receipts);
    }

    [Fact]
    public async Task Unlinked_and_self_follow_the_claim()
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        await TakeOverCommandAsync(host, caller, ticket);

        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "self"));
        await ((GameServer.Platform.Persistence.IKeyValueStore)host.Store).RemoveAsync(
            new GameServer.Platform.Persistence.DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)), CancellationToken.None);
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "unlinked"));
    }

    /// <summary>Round 2 I1: the summary checks the claim before the expiry, as the take-over does (FR-031).</summary>
    [Fact]
    public async Task A_summary_after_the_callers_take_over_answers_self_when_the_ticket_has_expired()
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        (await TakeOverCommandAsync(host, caller, ticket)).Code.ShouldBe("OK");
        host.Clock.Advance(TimeSpan.FromSeconds(301));

        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "self"));
        WireTakeOver.Parser.ParseFrom((await TakeOverCommandAsync(host, caller, ticket)).Result).AlreadyLinked.ShouldBeTrue("the take-over agrees");
    }

    [Fact]
    public async Task An_expired_ticket_of_an_identity_nobody_holds_answers_unlinked()
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        await ((GameServer.Platform.Persistence.IKeyValueStore)host.Store).RemoveAsync(
            new GameServer.Platform.Persistence.DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)), CancellationToken.None);
        host.Clock.Advance(TimeSpan.FromSeconds(301));

        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "unlinked"));
        (await TakeOverCommandAsync(host, caller, ticket)).Details[LinkTakeOverRules.StateDetail].ShouldBe("unlinked", "the take-over agrees");
    }

    /// <summary>
    /// Round 2 I2: the summary of an orphan mapping (its first login never created the account) is built over default states, with no
    /// pending date and a ticket still bound to epoch 0.
    /// </summary>
    [Fact]
    public async Task The_summary_of_an_orphan_mapping_is_built_over_default_states()
    {
        await using var host = await StartWithProviderAsync(new BankSummary());
        var pgsId = NewPgsId();
        var orphanId = SeedOrphanMapping(host, pgsId);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var linkedExpiry = Open(host, ticket, caller.PlayerId).ExpiresAtUtc;

        var response = await SummaryQueryAsync(host, caller, ticket);

        response.Code.ShouldBe("OK");
        var result = LinkConflictResult.Parser.ParseFrom(response.Result);
        result.PendingDeletionUntilUtcMs.ShouldBe(0);
        var summary = Struct.Parser.ParseFrom(result.Summary);
        summary.Fields["bank"].NumberValue.ShouldBe(0);
        summary.Fields["name"].StringValue.ShouldBeEmpty();
        summary.Fields["pending"].BoolValue.ShouldBeFalse();
        var fresh = Open(host, result.ConflictTicket, caller.PlayerId);
        fresh.HolderId.ShouldBe(orphanId);
        fresh.HolderSessionEpoch.ShouldBe(0);
        fresh.ExpiresAtUtc.ShouldBe(linkedExpiry);
    }

    [Fact]
    public async Task Ok_carries_the_ticket_at_the_holders_current_epoch_with_its_expiry_and_an_empty_summary_without_a_provider()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var stale = await ConflictTicketAsync(host, caller, pgsId);
        var linkedExpiry = Open(host, stale, caller.PlayerId).ExpiresAtUtc;
        (await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) }))
            .StatusCode.ShouldBe(HttpStatusCode.OK, "the holder logs in: its epoch moves");
        host.Clock.Advance(TimeSpan.FromSeconds(60));

        var bytes = await (await SummaryAsync(host, caller, stale)).Content.ReadAsByteArrayAsync();
        var response = QueryResponse.Parser.ParseFrom(bytes);

        response.Code.ShouldBe("OK");
        Encoding.UTF8.GetString(bytes).ShouldNotContain(holder.PlayerId);
        var result = LinkConflictResult.Parser.ParseFrom(response.Result);
        result.PendingDeletionUntilUtcMs.ShouldBe(0);
        result.Summary.IsEmpty.ShouldBeTrue();
        var fresh = Open(host, result.ConflictTicket, caller.PlayerId);
        fresh.HolderSessionEpoch.ShouldBe(Profile(host, holder.PlayerId)!.SessionEpoch);
        fresh.ExpiresAtUtc.ShouldBe(linkedExpiry, "the summary never extends the proof (review r1 M1)");
        (await TakeOverCommandAsync(host, caller, stale)).Details[LinkTakeOverRules.StateDetail].ShouldBe("changed");
        (await TakeOverCommandAsync(host, caller, result.ConflictTicket)).Code.ShouldBe("OK");
    }

    /// <summary>
    /// Review r1 M1: polling the summary just before each expiry used to renew the ticket forever. The chain keeps the expiry set when
    /// <c>identity.link</c> verified the credential, so after <c>TicketSeconds</c> both calls answer <c>expired</c>.
    /// </summary>
    [Fact]
    public async Task A_summary_read_near_the_expiry_does_not_extend_it_and_the_expired_chain_is_refused()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var linkedExpiry = Open(host, ticket, caller.PlayerId).ExpiresAtUtc;

        for (var poll = 0; poll < 2; poll++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(140));
            var answer = await SummaryQueryAsync(host, caller, ticket);
            answer.Code.ShouldBe("OK");
            ticket = LinkConflictResult.Parser.ParseFrom(answer.Result).ConflictTicket;
            Open(host, ticket, caller.PlayerId).ExpiresAtUtc.ShouldBe(linkedExpiry);
        }

        host.Clock.Advance(TimeSpan.FromSeconds(20));
        (await StateOf(host, caller, ticket)).ShouldBe(("LINK_NOT_CONFLICTED", "expired"));
        var takeOver = await TakeOverCommandAsync(host, caller, ticket);
        takeOver.Code.ShouldBe("LINK_NOT_CONFLICTED");
        takeOver.Details[LinkTakeOverRules.StateDetail].ShouldBe("expired");
        Owner(host, pgsId).ShouldBe(holder.PlayerId, "nothing moved");
    }

    [Fact]
    public async Task The_game_summary_reads_a_visible_and_a_server_only_aggregate_of_a_holder_pending_deletion()
    {
        await using var host = await StartWithProviderAsync(new BankSummary());
        var (holder, pgsId) = await HolderAsync(host);
        var runner = host.Services.GetRequiredService<ICommandRunner>();
        (await runner.ExecuteAsync(Invocation(KitGiftModule.DepositOperation, holder.PlayerId, new KitDeposit(42, "lc-" + holder.PlayerId)), CancellationToken.None))
            .Code.Name.ShouldBe("OK");
        LinkTakeOverHttpTests.SetProfile(host, holder.PlayerId, p => p with
        {
            DisplayName = "Holder",
            Deleted = new DeletionInfo { RequestedAtUtc = host.Clock.UtcNow, PurgeAfterUtc = host.Clock.UtcNow.AddDays(9) },
        });
        var caller = await GuestAsync(host);

        var response = await SummaryQueryAsync(host, caller, await ConflictTicketAsync(host, caller, pgsId));

        response.Code.ShouldBe("OK");
        var result = LinkConflictResult.Parser.ParseFrom(response.Result);
        result.PendingDeletionUntilUtcMs.ShouldBe(host.Clock.UtcNow.AddDays(9).ToUnixTimeMilliseconds());
        var summary = Struct.Parser.ParseFrom(result.Summary);
        summary.Fields["bank"].NumberValue.ShouldBe(42);
        summary.Fields["name"].StringValue.ShouldBe("Holder");
        summary.Fields["identities"].NumberValue.ShouldBe(0, "hidden members of a client-visible aggregate are removed");
        summary.Fields["deleted"].BoolValue.ShouldBeFalse("hidden members of a client-visible aggregate are removed");
        summary.Fields["pending"].BoolValue.ShouldBeTrue();
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("oversized")]
    public async Task A_throwing_or_oversized_provider_answers_internal(string kind)
    {
        await using var host = await StartWithProviderAsync(new BadSummary(kind));
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);

        var response = await SummaryAsync(host, caller, await ConflictTicketAsync(host, caller, pgsId));

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.Logs.Count(l => l.Contains(typeof(BadSummary).FullName!, StringComparison.Ordinal)).ShouldBe(1, "one line per failed request");
    }

    [Fact]
    public async Task An_unknown_read_id_fails_startup_with_one_line()
    {
        var failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await StartWithProviderAsync(new UnknownReads());
        });

        failure.ToString().Split("reads unknown aggregate 'nope'").Length.ShouldBe(2);
    }

    [Fact]
    public async Task A_config_error_that_leaves_a_providers_catalog_unbuilt_gets_no_second_line_from_the_reads_check()
    {
        // Same defect class as FG-065: the provider takes a declared catalog, which is not built when its file has a rule error.
        var failure = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                SummaryModules(refuse: true), services: s => s.AddSingleton<ILinkConflictSummaryProvider, CatalogSummary>());
        });

        failure.Violations.ShouldBe([SummaryRuleLine]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_config_that_failed_or_has_errors_skips_the_reads_check_with_one_warning_and_creates_no_provider(bool loaded, bool registered)
    {
        // The provider here throws in its constructor, so an empty error list also shows it was never created.
        var config = TestGameConfig.FromJson(new Dictionary<string, string> { ["counter.json"] = "{}" });
        var status = loaded ? TestGameConfigStatus.From(ConfigDeclarationCheck.Check(config, new SummaryModule(refuse: true))) : TestGameConfigStatus.Failed();
        status.DeclarationsPassed.ShouldBeFalse();
        var collection = new ServiceCollection().AddSingleton(status);
        if (registered)
        {
            collection.AddSingleton<ILinkConflictSummaryProvider, ThrowingSummary>();
        }

        using var services = collection.BuildServiceProvider();
        var result = new StartupCheckResult();

        new LinkConflictSummaryReadsCheck(services).Check(result);

        result.Errors.ShouldBeEmpty();
        result.Warnings.ShouldBe(registered ? [ConfigNotRun] : []);
    }

    [Fact]
    public async Task Provision_mode_warns_once_when_a_provider_needs_a_catalog_and_checks_providers_that_need_no_config()
    {
        await using var app = SampleTestHost.BuildApp(
            SummaryModules(refuse: false),
            services: s => s.AddSingleton<ILinkConflictSummaryProvider, CatalogSummary>().AddSingleton<IStoreProvisioner>(new NoopProvisioner()));
        var error = new StringWriter();

        var code = await ProvisioningRunner.RunAsync(app, new StringWriter(), error, CancellationToken.None);

        code.ShouldBe(HostExitCodes.Ok, error.ToString());
        error.ToString().ShouldBe("warning: " + ProvisionNotRun + Environment.NewLine);

        await using var unknown = SampleTestHost.BuildApp(
            services: s => s.AddSingleton<ILinkConflictSummaryProvider>(new UnknownReads()).AddSingleton<IStoreProvisioner>(new NoopProvisioner()));
        var unknownError = new StringWriter();

        (await ProvisioningRunner.RunAsync(unknown, new StringWriter(), unknownError, CancellationToken.None)).ShouldBe(HostExitCodes.InvalidConfiguration);
        unknownError.ToString().ShouldContain("reads unknown aggregate 'nope'");
    }

    [Fact]
    public async Task Provision_mode_checks_no_provider_when_one_of_them_needs_a_catalog()
    {
        // The providers are created together: one that cannot be created leaves the unknown id of another unreported until the host starts.
        await using var app = SampleTestHost.BuildApp(
            SummaryModules(refuse: false),
            services: s => s
                .AddSingleton<ILinkConflictSummaryProvider>(new UnknownReads())
                .AddSingleton<ILinkConflictSummaryProvider, CatalogSummary>()
                .AddSingleton<IStoreProvisioner>(new NoopProvisioner()));
        var error = new StringWriter();

        var code = await ProvisioningRunner.RunAsync(app, new StringWriter(), error, CancellationToken.None);

        code.ShouldBe(HostExitCodes.Ok, error.ToString());
        error.ToString().ShouldBe("warning: " + ProvisionNotRun + Environment.NewLine);
    }

    [Fact]
    public async Task Provision_mode_fails_when_a_provider_cannot_be_created_for_a_reason_other_than_the_config()
    {
        await using var app = SampleTestHost.BuildApp(
            services: s => s
                .AddSingleton<ILinkConflictSummaryProvider>(_ => throw new GameServerStartupException("[configuration] Game:Summary:Limit is not a number."))
                .AddSingleton<IStoreProvisioner>(new NoopProvisioner()));
        var error = new StringWriter();

        var code = await ProvisioningRunner.RunAsync(app, new StringWriter(), error, CancellationToken.None);

        code.ShouldBe(HostExitCodes.InvalidConfiguration, error.ToString());
        error.ToString().ShouldContain("Game:Summary:Limit is not a number");
        error.ToString().ShouldNotContain("Fix: none in provision mode");
    }

    [Fact]
    public async Task A_ticket_above_1024_characters_is_a_bad_request()
    {
        await using var host = await TestHost.StartAsync();
        var caller = await GuestAsync(host);

        var response = await SummaryAsync(host, caller, new string('A', 1025));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private const string SummaryRuleLine = "[module summary] config counter.json: the counter is refused. Fix: accept it.";

    private const string ConfigNotRun =
        "[module identity] link conflict summary provider: the Reads startup check did not run: the game config did not load or has errors " +
        "(reported above), so a catalog a provider takes may not be built. Fix: correct the config lines above; the check runs on the next " +
        "start (FG-065).";

    private const string ProvisionNotRun =
        "[module identity] link conflict summary provider: the Reads startup check did not run in provision mode: a provider could not be " +
        "created: [catalog SummaryCatalog] was not built: provision mode does not load the game config. Fix: none in provision mode; the " +
        "check runs when the host starts (FG-065).";

    // The defaults first: a modules callback replaces them.
    private static Action<GameServerBuilder> SummaryModules(bool refuse) =>
        gs =>
        {
            SampleTestHost.DefaultModules(gs);
            gs.AddModule(new SummaryModule(refuse));
        };

    private static async Task<(string Code, string? State)> StateOf(TestHost host, Party caller, string ticket)
    {
        var response = await SummaryQueryAsync(host, caller, ticket);
        response.Result.IsEmpty.ShouldBeTrue();
        return (response.Code, response.Details.TryGetValue(LinkTakeOverRules.StateDetail, out var state) ? state : null);
    }

    private static Task<TestHost> StartWithProviderAsync(ILinkConflictSummaryProvider provider) =>
        TestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule(new KitGiftModule()),
            services: s => s.AddSingleton(provider));

    private static CommandInvocation Invocation(string operation, string playerId, object request) =>
        new(
            operation,
            new ActorContext(playerId, ActorType.Player, playerId, "test", "test", new HashSet<string>(), "corr-" + playerId),
            Guid.NewGuid().ToString("D"),
            new string('a', 64),
            request,
            _ => [1]);

    private sealed class BankSummary : ILinkConflictSummaryProvider
    {
        public IReadOnlyList<string> Reads { get; } = [IdentityAggregates.Profile, KitGiftModule.Bank];

        public IMessage? Summarize(LinkConflictHolder holder)
        {
            var profile = holder.Get<ProfileState>(IdentityAggregates.Profile);
            return new Struct
            {
                Fields =
                {
                    ["bank"] = Value.ForNumber(holder.Get<KitCoins>(KitGiftModule.Bank).Value),
                    ["name"] = Value.ForString(profile.DisplayName),
                    ["identities"] = Value.ForNumber(profile.Identities.Count),
                    ["deleted"] = Value.ForBool(profile.Deleted is not null),
                    ["pending"] = Value.ForBool(holder.PendingDeletionUntilUtc is not null),
                },
            };
        }
    }

    private sealed class BadSummary(string kind) : ILinkConflictSummaryProvider
    {
        public IReadOnlyList<string> Reads { get; } = [];

        public IMessage? Summarize(LinkConflictHolder holder) => kind == "throws"
            ? throw new InvalidOperationException("summary failed")
            : new StringValue { Value = new string('x', 5000) };
    }

    private sealed class UnknownReads : ILinkConflictSummaryProvider
    {
        public IReadOnlyList<string> Reads { get; } = ["nope"];

        public IMessage? Summarize(LinkConflictHolder holder) => null;
    }

    private sealed class SummaryCatalog;

    /// <summary>A provider that takes a declared catalog, as a game's provider reading its own tables does.</summary>
    private sealed class CatalogSummary(SummaryCatalog catalog) : ILinkConflictSummaryProvider
    {
        public IReadOnlyList<string> Reads { get; } = catalog is null ? ["nope"] : [];

        public IMessage? Summarize(LinkConflictHolder holder) => null;
    }

    private sealed class ThrowingSummary : ILinkConflictSummaryProvider
    {
        public ThrowingSummary() => throw new InvalidOperationException("created");

        public IReadOnlyList<string> Reads { get; } = [];

        public IMessage? Summarize(LinkConflictHolder holder) => null;
    }

    private sealed class SummaryModule(bool refuse) : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "summary",
            ConfigFiles = [ConfigFileDeclaration.Required("counter.json", new ConfigRule("summary.counter", Check))],
            ConfigCatalogs = [ConfigCatalogDeclaration.Of(_ => new SummaryCatalog(), "counter.json")],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }

        private void Check(ConfigContext context)
        {
            if (refuse)
            {
                context.Problems.Error(ConfigLocation.WholeFile, "the counter is refused", "accept it");
            }
        }
    }

    private sealed class NoopProvisioner : IStoreProvisioner
    {
        public Task ProvisionAsync(IProgress<ProvisioningItem> progress, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
