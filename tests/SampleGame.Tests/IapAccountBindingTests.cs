using GameServer.Commands;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform;
using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T050..T054 (FR-050..FR-055): <c>ALREADY_GRANTED</c> says who holds the claim, the account token of a player is one pinned
/// derivation, and <c>Iap:AccountBinding=IfPresent</c> refuses a purchase carrying another player's token before the claim.
/// </summary>
public sealed class IapAccountBindingTests
{
    /// <summary>The shared vectors (also asserted against the SDK in <c>GameServer.Client.Tests.IapPurchasesTests</c>).</summary>
    public static TheoryData<string, string> Vectors => new()
    {
        { "p_vector", "ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2" },
        { "p_7Kq2mZ", "97e9fbd6-9902-8cf1-a03d-21615a7fcf0b" },
        { "người chơi", "83920d01-92c8-86c4-8fc7-bbd60c46a278" },
    };

    [Theory]
    [MemberData(nameof(Vectors))]
    public void The_account_token_is_the_documented_uuid(string playerId, string token)
    {
        IapAccountToken.For(playerId).ShouldBe(token);
        Guid.TryParse(token, out _).ShouldBeTrue();
        token.Length.ShouldBeLessThanOrEqualTo(64, "Google's limit of obfuscatedAccountId");
        token[14].ShouldBe('8', "version 8");
        "89ab".ShouldContain(token[19], "RFC 4122 variant");
        IapAccountToken.Matches(token.ToUpperInvariant(), playerId).ShouldBeTrue("a UUID compares without case");
        Should.Throw<ArgumentException>(() => IapAccountToken.For(" "));
    }

    [Fact]
    public async Task If_present_refuses_another_players_token_before_the_claim()
    {
        await using var host = await StartAsync("IfPresent");
        var (buyer, _) = await host.NewPlayerAsync();
        var (other, _) = await host.NewPlayerAsync();
        var leaked = $"bound:{IapAccountToken.For(buyer.PlayerId)}:leaked-1";

        var refused = await other.IapAsync("google", "gems_100", leaked);

        refused.Code.ShouldBe("PURCHASE_ACCOUNT_MISMATCH");
        refused.ReceiptId.ShouldBeEmpty();
        (await other.WalletAsync()).Balances.GetValueOrDefault("gem").ShouldBe(0);
        (await buyer.IapAsync("google", "gems_100", leaked)).Code.ShouldBe("OK", "the token stayed unclaimed for its own player");
        (await other.IapAsync("google", "gems_100", leaked)).Code.ShouldBe("PURCHASE_ACCOUNT_MISMATCH", "binding comes before the claim");
        (await buyer.IapAsync("google", "gems_100", "valid:no-token")).Code.ShouldBe("OK", "a purchase without a token is not checked");
        (await buyer.IapAsync("google", "gems_100", $"bound:{IapAccountToken.For(buyer.PlayerId).ToUpperInvariant()}:upper")).Code.ShouldBe("OK");
    }

    [Fact]
    public async Task Off_ignores_the_token()
    {
        await using var host = await StartAsync(null);
        var (buyer, _) = await host.NewPlayerAsync();
        var (other, _) = await host.NewPlayerAsync();

        (await other.IapAsync("google", "gems_100", $"bound:{IapAccountToken.For(buyer.PlayerId)}:off-1")).Code.ShouldBe("OK");
        var again = await buyer.IapAsync("google", "gems_100", $"bound:{IapAccountToken.For(buyer.PlayerId)}:off-1");
        again.Code.ShouldBe("ALREADY_GRANTED");
        again.Details["granted_to"].ShouldBe("other_player");
    }

    [Theory]
    [InlineData("5")]
    [InlineData("1")]
    [InlineData("Required")]
    [InlineData("")]
    public async Task An_unknown_binding_mode_fails_the_start(string value)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await StartAsync(value);
        });

        ex.Violations.Where(v => v.StartsWith("[module iap] ", StringComparison.Ordinal)).ShouldBe(
            ["[module iap] Iap:AccountBinding is not a known mode. Fix: set Iap__AccountBinding to Off (default) or IfPresent (slice 023)."]);
    }

    [Fact]
    public async Task The_mode_ignores_case()
    {
        await using var host = await StartAsync("ifpresent");
        var (buyer, _) = await host.NewPlayerAsync();
        var (other, _) = await host.NewPlayerAsync();

        (await other.IapAsync("google", "gems_100", $"bound:{IapAccountToken.For(buyer.PlayerId)}:case-1")).Code.ShouldBe("PURCHASE_ACCOUNT_MISMATCH");
    }

    [Fact]
    public async Task The_kit_reports_the_seeded_claim_owner_in_already_granted()
    {
        var handler = new IapPurchaseHandler(
            new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>> { ["google:gems_100"] = [new IapGrant("gem", 100)] } },
            new ResourceCatalog([new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem")]));
        var purchase = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "gems_100", "k1", "GPA.k1", null));

        async Task<IReadOnlyDictionary<string, string>?> DetailsAsync(Func<CommandContextDouble, CommandContextDouble> seed)
        {
            var context = seed(CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new IapModule()).AsPlayer("p_kit"));
            var outcome = await handler.HandleAsync(purchase, context);
            outcome.Error.ShouldBe(EconomyErrors.AlreadyGranted);
            return outcome.Details;
        }

        (await DetailsAsync(c => c.SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::k1", "p_kit")))!["granted_to"].ShouldBe("this_player");
        (await DetailsAsync(c => c.SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::k1", "p_else")))!["granted_to"].ShouldBe("other_player");
        (await DetailsAsync(c => c.SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::k1"))).ShouldBeNull("owner unknown: no detail");
    }

    [Fact]
    public async Task The_kit_refuses_a_mismatched_token_with_if_present()
    {
        var handler = new IapPurchaseHandler(
            new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>> { ["google:gems_100"] = [new IapGrant("gem", 100)] } },
            new ResourceCatalog([new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem")]),
            settings: new IapPurchaseSettings(IapAccountBinding.IfPresent));
        var context = CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new IapModule()).AsPlayer("p_kit");
        var purchase = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "gems_100", "k2", "GPA.k2", null) { AccountToken = IapAccountToken.For("p_else") });

        var outcome = await handler.HandleAsync(purchase, context);

        outcome.Error.ShouldBe(IapErrors.PurchaseAccountMismatch);
        context.Claims.ShouldBeEmpty();
        context.PreviewCommit(outcome).Commits.ShouldBeFalse();
    }

    [Fact]
    public async Task An_actor_with_an_empty_player_id_matches_no_token()
    {
        // Review r1 m5: IapAccountToken refuses an empty id (ArgumentException → INTERNAL); the handler answers a mismatch instead. A
        // null id never reaches the handler: the context refuses a player-aggregate command without a target player.
        const string playerId = "";
        var handler = new IapPurchaseHandler(
            new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>> { ["google:gems_100"] = [new IapGrant("gem", 100)] } },
            new ResourceCatalog([new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem")]),
            settings: new IapPurchaseSettings(IapAccountBinding.IfPresent));
        var actor = new GameServer.Actors.ActorContext(
            "job_1", GameServer.Actors.ActorType.System, playerId, "test", "test", new HashSet<string>(StringComparer.Ordinal), "corr");
        var context = CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new IapModule()).WithActor(actor);
        var purchase = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "gems_100", "k3", "GPA.k3", null) { AccountToken = IapAccountToken.For("p_else") });

        var outcome = await handler.HandleAsync(purchase, context);

        outcome.Error.ShouldBe(IapErrors.PurchaseAccountMismatch);
        context.Claims.ShouldBeEmpty();
    }

    private static Task<TestHost> StartAsync(string? binding) =>
        SampleTestHost.StartAsync(
            modules: GoogleServiceAccountTests.Game(),
            settings: s =>
            {
                if (binding is not null)
                {
                    s["Iap:AccountBinding"] = binding;
                }
            });
}
