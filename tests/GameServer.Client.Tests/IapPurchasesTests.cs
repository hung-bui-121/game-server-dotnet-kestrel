extern alias sdk;

using sdk::GameServer.Client;
using Shouldly;
using IapWire = sdk::GameServer.Modules.Iap.Protocol.V1;
using SdkCore = sdk::GameServer.Protocol.Core.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 023 T016 (FR-011): <c>IapPurchases.ShouldAcknowledge</c> is true exactly for a committed answer (<c>OK</c>,
/// <c>PURCHASE_PARKED</c>) and for <c>ALREADY_GRANTED</c>; false for every rejection and every thrown error.
/// </summary>
public sealed class IapPurchasesTests
{
    [Theory]
    [InlineData(ErrorCodes.Ok, "r-1", true)]
    [InlineData(ErrorCodes.PurchaseParked, "r-2", true)]
    [InlineData(ErrorCodes.AlreadyGranted, "", true)]
    [InlineData("INVALID_RECEIPT", "", false)]
    [InlineData(ErrorCodes.ProductNotConfigured, "", false)]
    [InlineData("QUANTITY_LIMIT_EXCEEDED", "", false)]
    [InlineData("A_CODE_FROM_A_NEWER_SERVER", "", false)]
    public void Acknowledge_exactly_a_committed_answer_or_already_granted(string code, string receiptId, bool acknowledge)
    {
        var result = new CommandResult<IapWire.IapPurchaseResult>(new SdkCore.CommandResponse { Code = code, ReceiptId = receiptId }, null, false, false);

        IapPurchases.ShouldAcknowledge(result).ShouldBe(acknowledge);
    }

    [Fact]
    public void A_newer_committed_business_code_is_acknowledged_because_it_has_a_receipt()
    {
        var result = new CommandResult<IapWire.IapPurchaseResult>(new SdkCore.CommandResponse { Code = "SOME_COMMITTED_CODE", ReceiptId = "r-3" }, null, false, false);

        IapPurchases.ShouldAcknowledge(result).ShouldBeTrue();
    }

    [Theory]
    [InlineData(ErrorCodes.StoreUnavailable, 503)]
    [InlineData(ErrorCodes.NetworkError, 0)]
    [InlineData(ErrorCodes.Internal, 500)]
    [InlineData(ErrorCodes.CommitUnknownRetry, 503)]
    public void A_thrown_error_is_never_acknowledged(string code, int status)
    {
        var exception = new GameServerException(new GameServerError(code, 1, status, code, false, 0, null, new Dictionary<string, string>()));

        IapPurchases.ShouldAcknowledge(exception).ShouldBeFalse();
    }

    [Fact]
    public void Null_arguments_are_refused()
    {
        Should.Throw<ArgumentNullException>(() => IapPurchases.ShouldAcknowledge((CommandResult<IapWire.IapPurchaseResult>)null!));
        Should.Throw<ArgumentNullException>(() => IapPurchases.ShouldAcknowledge((GameServerException)null!));
    }

    [Fact]
    public void The_new_constants_are_the_server_names()
    {
        ErrorCodes.PurchaseParked.ShouldBe(GameServer.Modules.Iap.IapErrors.PurchaseParked.Name);
        ErrorCodes.ProductNotConfigured.ShouldBe(GameServer.Modules.Iap.IapErrors.ProductNotConfigured.Name);
        ErrorCodes.AlreadyGranted.ShouldBe(GameServer.Modules.Economy.EconomyErrors.AlreadyGranted.Name);
        ErrorCodes.IsDefinitelyNotCommitted(ErrorCodes.PurchaseParked).ShouldBeFalse("PURCHASE_PARKED commits");
        ErrorCodes.IsDefinitelyNotCommitted(ErrorCodes.ProductNotConfigured).ShouldBeFalse("business codes stay out of the allow-list (FR-011)");
    }
}
