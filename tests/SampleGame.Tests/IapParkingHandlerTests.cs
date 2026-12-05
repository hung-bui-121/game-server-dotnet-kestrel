using GameServer.Commands;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Outbox;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T012..T015 (FR-001..FR-009) on the kit's command-context double: a paid purchase that does not fit is parked and
/// committed (claim, parked entry, purchase count, <c>payment</c> record, no ledger entry), a product missing from the catalog is
/// refused before the claim, a full parked list keeps today's rejection, <c>iap.deliver_parked</c> grants what fits now with the
/// purchase's ledger source, and <c>iap.discard_parked</c> removes an entry with an audit.
/// </summary>
public sealed class IapParkingHandlerTests
{
    private const long GemCap = 1_000;
    private const long SwordCap = 10;
    private const string Player = "p_park";

    private static readonly ResourceCatalog Resources = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000_000, "Gold"),
        new ResourceDefinition("gem", ResourceKind.Currency, GemCap, "Gem"),
        new ResourceDefinition("sword", ResourceKind.Item, SwordCap, "Sword"),
        new ResourceDefinition("token", ResourceKind.Currency, long.MaxValue, "Token"),
    ]);

    private static readonly IapCatalog Catalog = new()
    {
        Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal)
        {
            ["google:gems_100"] = [new IapGrant("gem", 100)],
            ["google:starter_pack"] = [new IapGrant("gold", 500), new IapGrant("sword", 1)],

            // Review r1 M1: two lines that each fit but add up past the gem cap (iap.json refuses this at start; a hand-built catalog does not).
            ["google:double_gems"] = [new IapGrant("gem", 600), new IapGrant("gem", 600)],

            // Review r2 n1: the total overflows long with a cap of long.MaxValue.
            ["google:overflow"] = [new IapGrant("token", long.MaxValue), new IapGrant("token", 1)],
        },
    };

    private readonly RecordingReporter _reporter = new();

    [Fact]
    public async Task A_purchase_that_fits_is_granted_counted_and_paid()
    {
        var context = Purchase(gems: 0);

        var outcome = await Handler().HandleAsync(Valid("gems_100", "t1"), context);

        outcome.IsOk.ShouldBeTrue();
        outcome.Error.ShouldBeNull();
        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 100)]);
        outcome.Result.Parked.ShouldBeEmpty();
        outcome.Result.ParkedId.ShouldBeNull();
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.Claims.ShouldHaveSingleItem().Key.ShouldBe("extref::iap_google::t1");
        Events(preview.Outbox).ShouldBe(["ledger", "payment"]);
        var iap = context.Written<IapState>(IapAggregates.Iap).ShouldNotBeNull();
        iap.Parked.ShouldBeEmpty();
        iap.PurchaseCounts.ShouldBe(new Dictionary<string, long> { ["google:gems_100"] = 1 });
    }

    [Fact]
    public async Task A_purchase_over_the_cap_is_parked_and_committed_with_its_payment_and_no_grant()
    {
        var context = Purchase(gems: GemCap).At(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));

        var outcome = await Handler().HandleAsync(Valid("gems_100", "t2"), context);

        outcome.IsOk.ShouldBeTrue("a parked purchase commits");
        outcome.Error.ShouldBe(IapErrors.PurchaseParked);
        outcome.Result!.Granted.ShouldBeEmpty();
        outcome.Result.Parked.ShouldBe([new IapGrant("gem", 100)]);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.Writes.Select(w => w.AggregateId).ShouldBe([IapAggregates.Iap], "no balance changes");
        preview.Claims.ShouldHaveSingleItem().Key.ShouldBe("extref::iap_google::t2");
        Events(preview.Outbox).ShouldBe(["payment"], "money was taken: the payment record commits, no ledger entry");

        var parked = context.Written<IapState>(IapAggregates.Iap).ShouldNotBeNull().Parked.ShouldHaveSingleItem();
        parked.ShouldBe(new ParkedPurchase(
            context.NewId(IapPurchaseHandler.ParkedIdPurpose),
            "google",
            "gems_100",
            "google:GPA.t2",
            "GPA.t2",
            parked.Grants,
            context.Now,
            ParkedPurchase.QuantityLimitReason));
        parked.Grants.ShouldBe([new IapGrant("gem", 100)]);
        outcome.Result.ParkedId.ShouldBe(parked.Id);
        context.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts["google:gems_100"].ShouldBe(1);
    }

    [Fact]
    public async Task A_product_whose_second_grant_does_not_fit_is_parked_whole()
    {
        var context = Purchase(gold: 0, swords: SwordCap);

        var outcome = await Handler().HandleAsync(Valid("starter_pack", "t3"), context);

        outcome.Error.ShouldBe(IapErrors.PurchaseParked);
        outcome.Result!.Parked.ShouldBe([new IapGrant("gold", 500), new IapGrant("sword", 1)]);
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull("the gold that fits is not granted either");
        context.Written<InventoryState>(EconomyAggregates.Inventory).ShouldBeNull();
    }

    [Fact]
    public async Task A_product_missing_from_the_catalog_is_refused_before_the_claim_and_granted_once_configured()
    {
        var unconfigured = Purchase();

        var refused = await new IapPurchaseHandler(new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>>() }, Resources, _reporter)
            .HandleAsync(Valid("gems_100", "t4"), unconfigured);

        refused.IsOk.ShouldBeFalse();
        refused.Error.ShouldBe(IapErrors.ProductNotConfigured);
        unconfigured.Claims.ShouldBeEmpty("the token stays unclaimed");
        unconfigured.PreviewCommit(refused).Commits.ShouldBeFalse();
        _reporter.Lines.ShouldBe(["not_configured google gems_100"]);

        var configured = Purchase();
        (await Handler().HandleAsync(Valid("gems_100", "t4"), configured)).Error.ShouldBeNull("the same token is granted after the config fix");
    }

    [Fact]
    public async Task An_invalid_receipt_is_refused_without_a_report()
    {
        var context = Purchase();

        var outcome = await Handler().HandleAsync(new IapPurchaseCommand(VerifiedPurchase.Invalid("google", "gems_100", "forged")), context);

        outcome.Error.ShouldBe(IapErrors.InvalidReceipt);
        context.Claims.ShouldBeEmpty();
        _reporter.Lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_claimed_token_is_already_granted_and_counts_nothing()
    {
        var context = Purchase().SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::t5");

        var outcome = await Handler().HandleAsync(Valid("gems_100", "t5"), context);

        outcome.Error.ShouldBe(EconomyErrors.AlreadyGranted);
        outcome.IsOk.ShouldBeFalse();
        context.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_purchase_over_the_cap_with_a_full_parked_list_is_rejected_and_reported()
    {
        var full = new IapState { Parked = [.. Enumerable.Range(0, IapState.MaxParked).Select(i => Entry($"old{i}", ("gem", 1)))] };
        var context = Purchase(gems: GemCap).Seed(IapAggregates.Iap, full);

        var outcome = await Handler().HandleAsync(Valid("gems_100", "t6"), context);

        outcome.IsOk.ShouldBeFalse("nothing commits: the client must not acknowledge");
        outcome.Error.ShouldBe(EconomyErrors.QuantityLimitExceeded);
        context.PreviewCommit(outcome).Commits.ShouldBeFalse();
        _reporter.Lines.ShouldBe([$"parking_full {Player} google gems_100 google:GPA.t6"]);
    }

    [Fact]
    public async Task A_purchase_that_could_never_fit_is_rejected_not_parked_and_reported()
    {
        var context = Purchase(gems: 0);

        var outcome = await Handler().HandleAsync(Valid("double_gems", "t9"), context);

        outcome.IsOk.ShouldBeFalse("nothing commits: the client must not acknowledge, the store refunds or presents it again");
        outcome.Error.ShouldBe(EconomyErrors.QuantityLimitExceeded);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeFalse();
        context.Writes.ShouldBeEmpty("not parked, not counted");
        context.Outbox.ShouldBeEmpty("no payment record");
        _reporter.Lines.ShouldBe([$"purchase_never_fits {Player} google double_gems google:GPA.t9 gem 1200 1000"]);
    }

    [Fact]
    public async Task A_total_past_long_max_value_could_never_fit_even_under_a_cap_of_long_max_value()
    {
        var context = Purchase();

        var outcome = await Handler().HandleAsync(Valid("overflow", "t10"), context);

        outcome.Error.ShouldBe(EconomyErrors.QuantityLimitExceeded, "not parked: EconomyOperations.Fits never accepts it");
        context.PreviewCommit(outcome).Commits.ShouldBeFalse();
        _reporter.Lines.ShouldBe([$"purchase_never_fits {Player} google overflow google:GPA.t10 token {long.MaxValue} {long.MaxValue}"]);
    }

    [Fact]
    public async Task The_purchase_count_grows_for_granted_and_parked_purchases()
    {
        var seeded = new IapState { PurchaseCounts = new Dictionary<string, long> { ["google:gems_100"] = 2, ["google:starter_pack"] = 7 } };

        var granted = Purchase(gems: 0).Seed(IapAggregates.Iap, seeded);
        await Handler().HandleAsync(Valid("gems_100", "t7"), granted);
        var parked = Purchase(gems: GemCap).Seed(IapAggregates.Iap, seeded);
        await Handler().HandleAsync(Valid("gems_100", "t8"), parked);

        granted.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts.ShouldBe(new Dictionary<string, long> { ["google:gems_100"] = 3, ["google:starter_pack"] = 7 });
        parked.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts["google:gems_100"].ShouldBe(3);
    }

    [Fact]
    public async Task Delivery_grants_every_entry_that_fits_in_order_with_the_purchase_ledger_source()
    {
        var blocked = Entry("a", ("sword", 1)) with { TransactionId = "google:GPA.a", OrderId = "GPA.a" };
        var first = Entry("b", ("gem", 100)) with { TransactionId = "apple:2001", OrderId = "2001", Store = "apple" };
        var second = Entry("c", ("gem", 100)) with { TransactionId = "google:h:0123", OrderId = null };
        var context = Deliver(gems: GemCap - 150, swords: SwordCap, new IapState { Parked = [blocked, first, second] });

        var outcome = await new IapDeliverParkedHandler(Resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), context);

        outcome.Error.ShouldBeNull();
        outcome.Result!.Delivered.Select(d => d.ParkedId).ShouldBe(["b"], "c no longer fits after b; a never fit and does not block b");
        outcome.Result.Delivered[0].Grants.ShouldBe([new IapGrant("gem", 100)]);
        outcome.Result.Remaining.ShouldBe(2);
        context.Written<IapState>(IapAggregates.Iap)!.Parked.Select(p => p.Id).ShouldBe(["a", "c"]);
        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances["gem"].ShouldBe(GemCap - 50);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        var ledger = preview.Outbox.ShouldHaveSingleItem().Payload!;
        ledger["event"]!.GetValue<string>().ShouldBe("ledger", "no second payment record");
        ledger["fields"]!["sourceType"]!.GetValue<string>().ShouldBe("iap");
        ledger["fields"]!["externalReference"]!.GetValue<string>().ShouldBe("apple:2001");
        ledger["fields"]!["orderId"]!.GetValue<string>().ShouldBe("2001");
    }

    [Fact]
    public async Task Delivery_with_nothing_that_fits_is_ok_and_writes_nothing()
    {
        var context = Deliver(gems: 0, swords: SwordCap, new IapState { Parked = [Entry("a", ("sword", 1))] });

        var outcome = await new IapDeliverParkedHandler(Resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), context);

        outcome.Error.ShouldBeNull();
        outcome.Result!.Delivered.ShouldBeEmpty();
        outcome.Result.Remaining.ShouldBe(1);
        context.Writes.ShouldBeEmpty();
        context.PreviewCommit(outcome).Commits.ShouldBeTrue("an empty delivery still commits its receipt");
    }

    [Fact]
    public async Task An_entry_naming_an_unknown_resource_is_kept_and_reported_and_does_not_block_later_ones()
    {
        var context = Deliver(gems: 0, swords: 0, new IapState { Parked = [Entry("gone", ("removed_item", 1)), Entry("ok", ("gem", 10))] });

        var outcome = await new IapDeliverParkedHandler(Resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), context);

        outcome.Result!.Delivered.Select(d => d.ParkedId).ShouldBe(["ok"]);
        context.Written<IapState>(IapAggregates.Iap)!.Parked.Select(p => p.Id).ShouldBe(["gone"]);
        _reporter.Lines.ShouldBe([$"unknown_resource {Player} gone removed_item"]);
    }

    [Fact]
    public async Task An_entry_over_a_lowered_cap_is_kept_and_reported_in_every_run_and_does_not_block_later_ones()
    {
        // Parked under an older resources.json: 11 swords when the cap is now 10, and two gem lines adding up past the gem cap.
        var parked = new IapState { Parked = [Entry("lowered", ("sword", SwordCap + 1)), Entry("summed", ("gem", 600), ("gem", 600)), Entry("ok", ("gem", 10))] };
        var context = Deliver(gems: 0, swords: 0, parked);

        var outcome = await new IapDeliverParkedHandler(Resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), context);

        outcome.Result!.Delivered.Select(d => d.ParkedId).ShouldBe(["ok"]);
        outcome.Result.Remaining.ShouldBe(2);
        context.Written<IapState>(IapAggregates.Iap)!.Parked.Select(p => p.Id).ShouldBe(["lowered", "summed"], "never discarded automatically");
        _reporter.Lines.ShouldBe([$"parked_never_fits {Player} lowered sword 11 10", $"parked_never_fits {Player} summed gem 1200 1000"]);

        _reporter.Lines.Clear();
        var again = Deliver(gems: 0, swords: 0, context.Written<IapState>(IapAggregates.Iap)!);
        (await new IapDeliverParkedHandler(Resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), again)).Result!.Delivered.ShouldBeEmpty();
        _reporter.Lines.Count.ShouldBe(2, "reported again in the next run, so support sees it");
        again.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_gm_discard_removes_the_entry_with_an_audit_holding_it()
    {
        var entry = Entry("refunded", ("gem", 100));
        var context = CommandContextDouble.Create(IapDiscardParkedHandler.Operation, new EconomyModule(), new IapModule())
            .AsGm("support_1", Player, IapPermissions.PurchaseDiscard)
            .Seed(IapAggregates.Iap, new IapState { Parked = [entry, Entry("kept", ("gem", 1))] });

        var outcome = await new IapDiscardParkedHandler().HandleAsync(new IapDiscardParkedCommand("refunded", "refunded in Play Console"), context);

        outcome.Error.ShouldBeNull();
        outcome.Result!.Discarded.ShouldBe(entry with { Grants = outcome.Result.Discarded.Grants });
        outcome.Result.Discarded.Grants.ShouldBe(entry.Grants);
        context.Written<IapState>(IapAggregates.Iap)!.Parked.Select(p => p.Id).ShouldBe(["kept"]);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        var audit = preview.Outbox.ShouldHaveSingleItem();
        audit.Kind.ShouldBe(AuditExtensions.OutboxKind);
        audit.Payload!["permission"]!.GetValue<string>().ShouldBe(IapPermissions.PurchaseDiscard);
        audit.Payload["action"]!.GetValue<string>().ShouldBe(IapDiscardParkedHandler.Operation);
        audit.Payload["reason"]!.GetValue<string>().ShouldBe("refunded in Play Console");
        audit.Payload["before"]!["id"]!.GetValue<string>().ShouldBe("refunded");
        audit.Payload["before"]!["transactionId"]!.GetValue<string>().ShouldBe(entry.TransactionId);
        audit.Payload["after"].ShouldBeNull();
    }

    [Fact]
    public async Task A_gm_discard_of_an_unknown_id_is_not_found_and_writes_nothing()
    {
        var context = CommandContextDouble.Create(IapDiscardParkedHandler.Operation, new EconomyModule(), new IapModule())
            .AsGm("support_1", Player, IapPermissions.PurchaseDiscard)
            .Seed(IapAggregates.Iap, new IapState { Parked = [Entry("kept", ("gem", 1))] });

        var outcome = await new IapDiscardParkedHandler().HandleAsync(new IapDiscardParkedCommand("missing", "refund"), context);

        outcome.Error.ShouldBe(IapErrors.ParkedPurchaseNotFound);
        context.Writes.ShouldBeEmpty();
        context.Outbox.ShouldBeEmpty();
    }

    /// <summary>Slice 027 T041 (FR-042, US4-4): a grant retired after parking keeps the entry, reported in every run.</summary>
    [Fact]
    public async Task An_entry_granting_a_retired_resource_is_kept_and_reported_and_delivered_once_un_retired()
    {
        var context = Deliver(gems: 0, swords: 0, new IapState { Parked = [Entry("old", ("voucher", 1)), Entry("ok", ("gem", 10))] });

        var outcome = await new IapDeliverParkedHandler(WithVoucher(retired: true), _reporter).HandleAsync(new IapDeliverParkedCommand(), context);

        outcome.Result!.Delivered.Select(d => d.ParkedId).ShouldBe(["ok"], "the retired entry does not block later ones");
        outcome.Result.Remaining.ShouldBe(1);
        context.Written<IapState>(IapAggregates.Iap)!.Parked.Select(p => p.Id).ShouldBe(["old"]);
        _reporter.Lines.ShouldBe([$"retired_resource {Player} old voucher"]);

        _reporter.Lines.Clear();
        var again = Deliver(gems: 0, swords: 0, context.Written<IapState>(IapAggregates.Iap)!);
        (await new IapDeliverParkedHandler(WithVoucher(retired: true), _reporter).HandleAsync(new IapDeliverParkedCommand(), again)).Result!.Delivered.ShouldBeEmpty();
        _reporter.Lines.ShouldBe([$"retired_resource {Player} old voucher"], "reported again in the next run");

        var unretired = Deliver(gems: 0, swords: 0, context.Written<IapState>(IapAggregates.Iap)!);
        var delivered = await new IapDeliverParkedHandler(WithVoucher(retired: false), _reporter).HandleAsync(new IapDeliverParkedCommand(), unretired);
        delivered.Result!.Delivered.Select(d => d.ParkedId).ShouldBe(["old"]);
        unretired.Written<WalletState>(EconomyAggregates.Wallet)!.Balances["voucher"].ShouldBe(1);
    }

    /// <summary>
    /// Slice 027 T042 (FR-043): with a hand-built catalog that grants a retired resource (the config rule keeps it out of a validated
    /// <c>iap.json</c>), the purchase parks like an over-cap one — never the "framework bug" exception of the grant — and delivery keeps it.
    /// </summary>
    [Fact]
    public async Task A_purchase_granting_a_retired_resource_parks_and_delivery_keeps_it()
    {
        var resources = WithVoucher(retired: true);
        var catalog = new IapCatalog
        {
            Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal) { ["google:voucher_pack"] = [new IapGrant("voucher", 1)] },
        };
        var context = Purchase();

        var outcome = await new IapPurchaseHandler(catalog, resources, _reporter).HandleAsync(Valid("voucher_pack", "t11"), context);

        outcome.Error.ShouldBe(IapErrors.PurchaseParked);
        outcome.Result!.Parked.ShouldBe([new IapGrant("voucher", 1)]);
        context.PreviewCommit(outcome).Writes.Select(w => w.AggregateId).ShouldBe([IapAggregates.Iap]);
        var parked = context.Written<IapState>(IapAggregates.Iap)!;
        parked.Parked.ShouldHaveSingleItem().Reason.ShouldBe(ParkedPurchase.RetiredResourceReason, "027 review r1 n2: not a quantity limit");
        var delivery = Deliver(gems: 0, swords: 0, parked);
        (await new IapDeliverParkedHandler(resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), delivery)).Result!.Remaining.ShouldBe(1);
        _reporter.Lines.ShouldBe([$"retired_resource {Player} {parked.Parked[0].Id} voucher"]);
    }

    /// <summary>
    /// 027 review r1 M2: <c>Granted</c>, <c>Parked</c> and the delivered grants never name a resource the catalog marks hidden; the wallet
    /// and the stored parked entry still get every grant.
    /// </summary>
    [Fact]
    public async Task Purchase_and_delivery_results_leave_out_hidden_resources()
    {
        var resources = new ResourceCatalog([.. Resources.All, new ResourceDefinition("vip", ResourceKind.Currency, 1_000, "VIP points") { ClientVisible = false }]);
        var catalog = new IapCatalog
        {
            Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal) { ["google:vip_pack"] = [new IapGrant("gem", 100), new IapGrant("vip", 5)] },
        };
        var handler = new IapPurchaseHandler(catalog, resources, _reporter);

        var fits = Purchase(gems: 0);
        var granted = await handler.HandleAsync(Valid("vip_pack", "t20"), fits);

        granted.Result!.Granted.ShouldBe([new IapGrant("gem", 100)]);
        fits.Written<WalletState>(EconomyAggregates.Wallet)!.HiddenBalances.ShouldBe(new Dictionary<string, long> { ["vip"] = 5 });

        var full = Purchase(gems: GemCap);
        var parked = await handler.HandleAsync(Valid("vip_pack", "t21"), full);

        parked.Error.ShouldBe(IapErrors.PurchaseParked);
        parked.Result!.Parked.ShouldBe([new IapGrant("gem", 100)]);
        var state = full.Written<IapState>(IapAggregates.Iap)!;
        var entry = state.Parked.ShouldHaveSingleItem();
        entry.Grants.ShouldBe([new IapGrant("gem", 100), new IapGrant("vip", 5)], "the stored entry keeps what was paid for");
        entry.Reason.ShouldBe(ParkedPurchase.QuantityLimitReason);

        var delivery = Deliver(gems: 0, swords: 0, state);
        var delivered = await new IapDeliverParkedHandler(resources, _reporter).HandleAsync(new IapDeliverParkedCommand(), delivery);

        delivered.Result!.Delivered.ShouldHaveSingleItem().Grants.ShouldBe([new IapGrant("gem", 100)]);
        delivery.Written<WalletState>(EconomyAggregates.Wallet)!.HiddenBalances.ShouldBe(new Dictionary<string, long> { ["vip"] = 5 });
    }

    private static ResourceCatalog WithVoucher(bool retired) =>
        new([.. Resources.All, new ResourceDefinition("voucher", ResourceKind.Currency, 10, "Voucher") { Retired = retired }]);

    private static IapPurchaseCommand Valid(string productId, string reference) =>
        new(new VerifiedPurchase(true, "google", productId, reference, "GPA." + reference, null) { IsTest = true });

    private static ParkedPurchase Entry(string id, params (string Resource, long Quantity)[] grants) =>
        new(id, "google", "gems_100", "google:GPA." + id, "GPA." + id, [.. grants.Select(g => new IapGrant(g.Resource, g.Quantity))], DateTimeOffset.UnixEpoch, ParkedPurchase.QuantityLimitReason);

    private static IEnumerable<string> Events(IReadOnlyList<OutboxEntry> outbox) => outbox.Select(e => e.Payload!["event"]!.GetValue<string>());

    private static CommandContextDouble Purchase(long gold = 0, long gems = 0, long swords = 0) =>
        Seeded(CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new IapModule()), gold, gems, swords);

    private static CommandContextDouble Deliver(long gems, long swords, IapState state) =>
        Seeded(CommandContextDouble.Create(IapDeliverParkedHandler.Operation, new EconomyModule(), new IapModule()), 0, gems, swords).Seed(IapAggregates.Iap, state);

    private static CommandContextDouble Seeded(CommandContextDouble context, long gold, long gems, long swords) =>
        context.AsPlayer(Player)
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long> { ["gold"] = gold, ["gem"] = gems } })
            .Seed(EconomyAggregates.Inventory, new InventoryState { Items = new Dictionary<string, long> { ["sword"] = swords } });

    private IapPurchaseHandler Handler() => new(Catalog, Resources, _reporter);

    private sealed class RecordingReporter : IIapReporter
    {
        public List<string> Lines { get; } = [];

        public void ProductNotConfigured(string store, string productId) => Lines.Add($"not_configured {store} {productId}");

        public void ParkingFull(string playerId, string store, string productId, string transactionId) =>
            Lines.Add($"parking_full {playerId} {store} {productId} {transactionId}");

        public void ParkedResourceUnknown(string playerId, string parkedId, string resource) => Lines.Add($"unknown_resource {playerId} {parkedId} {resource}");

        public void ParkedResourceRetired(string playerId, string parkedId, string resource) => Lines.Add($"retired_resource {playerId} {parkedId} {resource}");

        public void PurchaseNeverFits(string playerId, string store, string productId, string transactionId, string resource, long total, long maxQuantity) =>
            Lines.Add($"purchase_never_fits {playerId} {store} {productId} {transactionId} {resource} {total} {maxQuantity}");

        public void ParkedNeverFits(string playerId, string parkedId, string resource, long total, long maxQuantity) =>
            Lines.Add($"parked_never_fits {playerId} {parkedId} {resource} {total} {maxQuantity}");
    }
}
