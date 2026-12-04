using GameServer.Config;

namespace SampleGame;

/// <summary>A pack of <c>stage_packs.json</c>: gems per unlocked stage, plus potions (0 = none).</summary>
public sealed record StagePack(long GemPerStage, long Potion = 0);

/// <summary>
/// The optional, server-only <c>stage_packs.json</c> (slice 024 FR-060): products the sample sells from a game table through
/// <see cref="StagePackResolver"/> instead of <c>iap.json</c>, keyed like <c>iap.json</c> (<c>google:stage_pack</c>). Checked by rule
/// <c>sample.stage_packs</c>; without the file the game sells no stage pack.
/// </summary>
public sealed class StagePackCatalog
{
    public const string ConfigFile = "stage_packs.json";

    public static StagePackCatalog Empty { get; } = new() { Packs = new Dictionary<string, StagePack>(StringComparer.Ordinal) };

    /// <summary>Packs by product key (<c>{store}:{productId}</c>).</summary>
    public required IReadOnlyDictionary<string, StagePack> Packs { get; init; }

    /// <summary>The absent file is an empty catalog (the build of an optional file decides what absence means).</summary>
    public static StagePackCatalog Load(IGameConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.HasFile(ConfigFile)
            ? new() { Packs = new Dictionary<string, StagePack>(config.GetFile<StagePackFile>(ConfigFile).Packs, StringComparer.Ordinal) }
            : Empty;
    }

    public StagePack? Find(string store, string productId) => Packs.GetValueOrDefault(store + ":" + productId);

    private sealed record StagePackFile(Dictionary<string, StagePack> Packs);
}
