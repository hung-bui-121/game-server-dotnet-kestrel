using GameServer.Actors;
using GameServer.Commands;
using GameServer.Errors;

namespace GameServer.Modules.Economy;

/// <summary>GM permissions owned by the Economy module (SEC-07 catalog).</summary>
public static class EconomyPermissions
{
    public const string ResourceAdjust = "resource.adjust";

    /// <summary>Shared read permission (also declared by module gm); the catalog is the union of all modules.</summary>
    public const string PlayerRead = "player.read";

    /// <summary>
    /// Shared GM sign-in permission (also declared by module gm): the resource option list needs only it (resource names are
    /// not sensitive), so every staff who may adjust can load the list (slice 017 review r1 m2).
    /// </summary>
    public const string GmAccess = "gm.access";
}

/// <summary>GM resource adjustment (GM-03): positive delta grants, negative delta debits.</summary>
public sealed record AdjustResourceCommand(string Resource, long Delta, string Reason);

public sealed record AdjustResourceResult(long BalanceBefore, long BalanceAfter);

/// <summary>Before/after of an <c>economy.adjust</c> audit entry: one resource and its balance (slice 019 FR-013).</summary>
public sealed record ResourceBalance(string Resource, long Balance);

/// <summary>
/// <c>economy.adjust</c>: changes one resource of the target player with a ledger record <c>sourceType = gm_adjust</c> and an
/// audit entry, both in the outbox of the same receipt (GM-03, SEC-14). The audit carries the balance before and after, so it
/// stands alone: receipts expire and the ledger is an analytics stream (slice 019 FR-013).
/// </summary>
public sealed class AdjustResourceHandler(ResourceCatalog catalog) : ICommandHandler<AdjustResourceCommand, AdjustResourceResult>
{
    public const string Operation = "economy.adjust";
    public const string SourceType = "gm_adjust";

    public static CommandDescriptor Descriptor { get; } = new(
        Operation,
        touches: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
        profile: SecurityProfile.Gm,
        permission: EconomyPermissions.ResourceAdjust);

    public ValueTask<CommandOutcome<AdjustResourceResult>> HandleAsync(AdjustResourceCommand request, ICommandContext context)
    {
        var before = EconomyOperations.Balance(context, catalog, request.Resource);
        var source = new LedgerSource(SourceType);
        var error = request.Delta switch
        {
            0 or long.MinValue => EconomyErrors.InvalidQuantity,
            > 0 => EconomyOperations.Grant(context, catalog, request.Resource, request.Delta, source),
            _ => EconomyOperations.Debit(context, catalog, request.Resource, -request.Delta, source),
        };
        if (error is not null)
        {
            return ValueTask.FromResult(CommandOutcome<AdjustResourceResult>.Reject(error));
        }

        var after = EconomyOperations.Balance(context, catalog, request.Resource);
        context.AddAudit(
            EconomyPermissions.ResourceAdjust,
            Operation,
            request.Reason,
            new ResourceBalance(request.Resource, before),
            new ResourceBalance(request.Resource, after));
        return ValueTask.FromResult(CommandOutcome<AdjustResourceResult>.Ok(new AdjustResourceResult(before, after)));
    }
}
