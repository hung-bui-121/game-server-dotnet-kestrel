extern alias sdk;

using Google.Protobuf;
using sdk::GameServer.Client;
using Shouldly;
using Economy = sdk::GameServer.Modules.Economy.Protocol.V1;
using IapWire = sdk::GameServer.Modules.Iap.Protocol.V1;
using SdkCore = sdk::GameServer.Protocol.Core.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// v0.8.0 gate F1: <c>CommandResult.Result</c> is parsed for every committed answer, not only <c>OK</c>. The server sends the
/// committed result bytes with a business code committed by <c>CommandOutcome.Commit(result, code)</c> (<c>PURCHASE_PARKED</c>:
/// <c>parked</c> and <c>parked_id</c>, PCR iap) and with its replay; a rejection has no receipt and no result.
/// </summary>
public sealed class CommittedResultClientTests : IAsyncLifetime
{
    private const string Grant = "api/v1/cheat/grant";
    private const long GemCap = 1_000_000;

    /// <summary>Field 1, length-delimited, length 5, then nothing: a truncated message every parser refuses.</summary>
    private static readonly byte[] TruncatedMessage = [0x0A, 0x05];

    private SdkHarness _harness = null!;

    public async ValueTask InitializeAsync() => _harness = await SdkHarness.StartAsync();

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    [Fact]
    public async Task A_parked_purchase_returns_its_parked_grants_and_id_and_the_replay_returns_them_again()
    {
        var (client, _) = await PlayerAtGemCapAsync();
        var requestId = GameServerClient.NewRequestId();

        var parked = await PurchaseAsync(client, "gems_100", "valid:sdk-park-1", requestId);

        parked.Code.ShouldBe(ErrorCodes.PurchaseParked);
        parked.Committed.ShouldBeTrue();
        parked.ResultUnreadable.ShouldBeFalse();
        var result = parked.Result.ShouldNotBeNull("the server sends the committed result of PURCHASE_PARKED");
        result.Granted.ShouldBeEmpty();
        result.Parked.ShouldHaveSingleItem().ShouldBe(new IapWire.GrantedResource { Resource = "gem", Quantity = 100 });
        result.ParkedId.ShouldNotBeEmpty();
        client.Sections.Get(FrameworkSections.Iap)!.Parked.ShouldHaveSingleItem().Id.ShouldBe(result.ParkedId);
        IapPurchases.ShouldAcknowledge(parked).ShouldBeTrue();

        var replay = await PurchaseAsync(client, "gems_100", "valid:sdk-park-1", requestId);

        replay.Replayed.ShouldBeTrue();
        replay.Code.ShouldBe(ErrorCodes.PurchaseParked);
        replay.Result.ShouldNotBeNull().ParkedId.ShouldBe(result.ParkedId);
    }

    [Fact]
    public async Task A_rejection_has_no_result()
    {
        var (client, _) = await LoggedInAsync();

        var rejected = await PurchaseAsync(client, "not_in_catalog", "valid:sdk-reject-1", GameServerClient.NewRequestId());

        rejected.Code.ShouldBe(ErrorCodes.ProductNotConfigured);
        rejected.Committed.ShouldBeFalse();
        rejected.Result.ShouldBeNull();
        rejected.ResultUnreadable.ShouldBeFalse();
    }

    [Fact]
    public async Task Result_bytes_on_a_rejection_are_never_parsed()
    {
        var (client, transport) = await LoggedInAsync();
        transport.After = (request, _, response) => IsPurchase(request) ? WithResult(response, TruncatedMessage) : response;

        var rejected = await PurchaseAsync(client, "not_in_catalog", "valid:sdk-reject-2", GameServerClient.NewRequestId());

        rejected.Code.ShouldBe(ErrorCodes.ProductNotConfigured);
        rejected.Result.ShouldBeNull();
        rejected.ResultUnreadable.ShouldBeFalse("a rejection is not read, so it cannot be unreadable");
    }

    [Fact]
    public async Task An_unreadable_committed_business_result_is_reported_and_never_thrown()
    {
        var (client, transport) = await PlayerAtGemCapAsync();
        transport.After = (request, _, response) => IsPurchase(request) ? WithResult(response, TruncatedMessage) : response;

        var parked = await PurchaseAsync(client, "gems_100", "valid:sdk-park-2", GameServerClient.NewRequestId());

        parked.Code.ShouldBe(ErrorCodes.PurchaseParked);
        parked.Committed.ShouldBeTrue();
        parked.Result.ShouldBeNull();
        parked.ResultUnreadable.ShouldBeTrue();
        client.Sections.Get(FrameworkSections.Iap)!.Parked.ShouldHaveSingleItem("the sections are applied as for any answer");
    }

    private static bool IsPurchase(TransportRequest request) =>
        request.Url.AbsolutePath.TrimStart('/') == FrameworkRoutes.IapPurchase;

    private static TransportResponse WithResult(TransportResponse response, byte[] result)
    {
        var command = SdkCore.CommandResponse.Parser.ParseFrom(response.Body);
        command.Result = ByteString.CopyFrom(result);
        return new TransportResponse(response.Status, response.ContentType, command.ToByteArray());
    }

    private static Task<CommandResult<IapWire.IapPurchaseResult>> PurchaseAsync(GameServerClient client, string productId, string payload, string requestId) =>
        client.SendCommandAsync(
            FrameworkRoutes.IapPurchase,
            new IapWire.IapPurchaseRequest { Store = "google", ProductId = productId, ReceiptPayload = payload },
            IapWire.IapPurchaseResult.Parser,
            requestId);

    private async Task<(GameServerClient Client, ScriptedTransport Transport)> LoggedInAsync()
    {
        var (client, transport, _) = _harness.NewClient();
        var (localId, secret) = SdkHarness.NewDevice();
        await client.LoginGuestAsync(localId, secret);
        return (client, transport);
    }

    /// <summary>A player whose gem balance is at its cap, so a gem pack parks.</summary>
    private async Task<(GameServerClient Client, ScriptedTransport Transport)> PlayerAtGemCapAsync()
    {
        var (client, transport) = await LoggedInAsync();
        var grant = await client.SendCommandAsync(
            Grant, new Economy.CheatGrantRequest { Resource = "gem", Quantity = GemCap }, Economy.CheatGrantResult.Parser);
        grant.IsOk.ShouldBeTrue();
        return (client, transport);
    }
}
