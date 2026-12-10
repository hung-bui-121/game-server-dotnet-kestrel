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
    [InlineData(ErrorCodes.RateLimited, 429)]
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

    /// <summary>Slice 023 FR-055: the same vectors as the server's <c>IapAccountBindingTests</c>, and the SDK equals the server.</summary>
    [Theory]
    [InlineData("p_vector", "ca2578f0-99bc-8e7a-9bb4-6d8ae52eeaa2")]
    [InlineData("p_7Kq2mZ", "97e9fbd6-9902-8cf1-a03d-21615a7fcf0b")]
    [InlineData("người chơi", "83920d01-92c8-86c4-8fc7-bbd60c46a278")]
    public void The_account_token_is_the_servers_derivation(string playerId, string token)
    {
        IapPurchases.AccountToken(playerId).ShouldBe(token);
        IapPurchases.AccountToken(playerId).ShouldBe(GameServer.Modules.Iap.IapAccountToken.For(playerId));
    }

    [Fact]
    public void The_account_token_needs_a_player_id()
    {
        Should.Throw<ArgumentException>(() => IapPurchases.AccountToken(""));
        Should.Throw<ArgumentException>(() => IapPurchases.AccountToken(null!));
    }

    [Fact]
    public void Granted_to_reads_the_detail_of_already_granted_only()
    {
        CommandResult<IapWire.IapPurchaseResult> Result(string code, string? owner)
        {
            var response = new SdkCore.CommandResponse { Code = code };
            if (owner is not null)
            {
                response.Details[IapPurchases.GrantedToDetail] = owner;
            }

            return new CommandResult<IapWire.IapPurchaseResult>(response, null, false, false);
        }

        IapPurchases.GrantedTo(Result(ErrorCodes.AlreadyGranted, IapPurchases.GrantedToThisPlayer)).ShouldBe("this_player");
        IapPurchases.GrantedTo(Result(ErrorCodes.AlreadyGranted, IapPurchases.GrantedToOtherPlayer)).ShouldBe("other_player");
        IapPurchases.GrantedTo(Result(ErrorCodes.AlreadyGranted, null)).ShouldBeNull();
        IapPurchases.GrantedTo(Result("SOME_OTHER_CODE", "this_player")).ShouldBeNull();
        IapPurchases.ShouldAcknowledge(Result(ErrorCodes.PurchaseAccountMismatch, null)).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => IapPurchases.GrantedTo(null!));
    }

    [Fact]
    public void The_new_constants_are_the_server_names()
    {
        ErrorCodes.PurchaseAccountMismatch.ShouldBe(GameServer.Modules.Iap.IapErrors.PurchaseAccountMismatch.Name);
        ErrorCodes.IsDefinitelyNotCommitted(ErrorCodes.PurchaseAccountMismatch).ShouldBeFalse("business codes stay out of the allow-list");
        IapPurchases.GrantedToDetail.ShouldBe(GameServer.Modules.Iap.IapGrantedTo.Detail);
        IapPurchases.GrantedToThisPlayer.ShouldBe(GameServer.Modules.Iap.IapGrantedTo.ThisPlayer);
        IapPurchases.GrantedToOtherPlayer.ShouldBe(GameServer.Modules.Iap.IapGrantedTo.OtherPlayer);
        ErrorCodes.PurchaseParked.ShouldBe(GameServer.Modules.Iap.IapErrors.PurchaseParked.Name);
        ErrorCodes.ProductNotConfigured.ShouldBe(GameServer.Modules.Iap.IapErrors.ProductNotConfigured.Name);
        ErrorCodes.AlreadyGranted.ShouldBe(GameServer.Modules.Economy.EconomyErrors.AlreadyGranted.Name);
        ErrorCodes.IsDefinitelyNotCommitted(ErrorCodes.PurchaseParked).ShouldBeFalse("PURCHASE_PARKED commits");
        ErrorCodes.IsDefinitelyNotCommitted(ErrorCodes.ProductNotConfigured).ShouldBeFalse("business codes stay out of the allow-list (FR-011)");
    }
}
