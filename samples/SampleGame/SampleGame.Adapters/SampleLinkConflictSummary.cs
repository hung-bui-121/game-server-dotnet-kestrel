using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using Google.Protobuf;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Adapters;

/// <summary>
/// The sample's summary of an identity holder (slice 028 FR-033, FR-090): level and stage of its progression and its gold and gems, so
/// the player can tell which account the identity would leave. The wallet is client-visible, so only its visible balances arrive here.
/// </summary>
public sealed class SampleLinkConflictSummary : ILinkConflictSummaryProvider
{
    public const string Gold = "gold";

    public const string Gem = "gem";

    public IReadOnlyList<string> Reads { get; } = [SampleGameAggregates.Progression, EconomyAggregates.Wallet];

    public IMessage? Summarize(LinkConflictHolder holder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var progression = holder.Get<ProgressionState>(SampleGameAggregates.Progression);
        var wallet = holder.Get<WalletState>(EconomyAggregates.Wallet);
        return new Wire.SampleLinkSummary
        {
            Level = progression.Level,
            Stage = progression.Stage,
            Gold = wallet.BalanceOf(Gold),
            Gem = wallet.BalanceOf(Gem),
        };
    }
}
