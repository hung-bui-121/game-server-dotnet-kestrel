using GameServer.Platform.Outbox;

namespace GameServer.TestKit;

/// <summary>
/// What the runner (or the account writer) would commit for the run so far, with the sizes it would store (slice 022, FG-035,
/// FG-036): <see cref="CommandContextDouble.PreviewCommit(GameServer.Commands.ICommandOutcome)"/> and
/// <see cref="CommandContextDouble.PreviewAccountCreation"/>.
/// </summary>
/// <param name="Commits">
/// True when the outcome is OK and no commit rule this preview checked is broken. Without the result encoder the result and receipt
/// limits are not checked (<see cref="OutputLimitsChecked"/> false), so the runner may still refuse with
/// <c>COMMAND_OUTPUT_TOO_LARGE</c>.
/// </param>
/// <param name="Violations">The runner's rule lines, as <c>CheckCommit</c> / <c>CheckAccountCreation</c> return them; empty when it commits.</param>
/// <param name="Writes">Aggregates the runner would write (first-<c>Set</c> order); empty unless <see cref="Commits"/>.</param>
/// <param name="Outbox">
/// Outbox entries the runner would commit, the <c>dev_command</c> entry of a Dev command included; empty unless
/// <see cref="Commits"/>.
/// </param>
/// <param name="Claims">Claim markers the runner would commit; empty unless <see cref="Commits"/>.</param>
/// <param name="ResultBytes">
/// Size of the encoded result (resultCompact) when the preview was given the result encoder; 0 for an account creation (empty
/// result); null for a rejection or without the encoder.
/// </param>
/// <param name="ReceiptBytes">
/// Size of the receipt document the runner would store (its own builder and measure); null for a rejection, without the encoder,
/// or for an account creation that creates no receipt.
/// </param>
/// <param name="Aggregates">Stored document size of every written aggregate, in Touches order; empty for a rejection.</param>
/// <param name="OutputLimitsChecked">
/// True when the result and receipt limits (<c>ResultCompactMaxBytes</c>, <c>ReceiptMaxBytes</c>) were checked: a command preview
/// with the encoder, or an account creation preview. False without the encoder and for a rejection (review r1 m4).
/// </param>
public sealed record CommitPreview(
    bool Commits,
    IReadOnlyList<string> Violations,
    IReadOnlyList<RecordedWrite> Writes,
    IReadOnlyList<OutboxEntry> Outbox,
    IReadOnlyList<RecordedClaim> Claims,
    int? ResultBytes,
    int? ReceiptBytes,
    IReadOnlyList<AggregateSizePreview> Aggregates,
    bool OutputLimitsChecked)
{
    /// <summary>A rejected outcome: nothing commits and nothing is measured.</summary>
    internal static CommitPreview Rejected { get; } = new(false, [], [], [], [], null, null, [], false);
}

/// <summary>The stored document size of a written aggregate and the aggregate's budgets (<c>WarnBytes</c>, <c>HardBytes</c>).</summary>
public sealed record AggregateSizePreview(string AggregateId, int DocumentBytes, int WarnBytes, int HardBytes);
