using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 028 T032 (FR-050): with <see cref="AccountLoginWrite{TProfile}.VerifyAnchorOnUpdate"/> a returning login reads its identity
/// mapping with the profile in one bundle read and refuses, nothing staged, when the mapping moved or is gone; without it (guest logins)
/// the returning login reads the profile alone.
/// </summary>
public sealed class AccountWriterAnchorTests : IDisposable
{
    private const string PlayerId = "p_anchor";

    private static readonly DocumentKey Anchor = new(IdentityCollections.Identities, "pgs:anchor");
    private static readonly DocumentKey ProfileKey = new("pa_profile", PlayerId);

    private readonly RunnerHarness _h = new(null, SeedModules.Anchors());
    private readonly RecordingStore _store;
    private readonly AccountWriter _writer;

    public AccountWriterAnchorTests()
    {
        _store = new RecordingStore(_h.Store);
        _writer = _h.CreateAccountWriter(_store);
        SeedAnchor(PlayerId);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_returning_login_with_its_mapping_reads_both_in_one_bundle_and_writes_the_profile()
    {
        await LoginAsync(verify: true);
        _store.Operations.Clear();

        var result = await LoginAsync(verify: true);

        result.Rev.ShouldBe(2);
        _store.Operations.ShouldBe(["read pa_profile,identities", "replace pa_profile"]);
    }

    [Theory]
    [InlineData("p_taker")]
    [InlineData(null)]
    public async Task A_moved_or_missing_mapping_throws_and_stages_nothing(string? holder)
    {
        await LoginAsync(verify: true);
        if (holder is null)
        {
            await _h.Store.RunTransactionAsync(
                async tx =>
                {
                    await tx.RemoveAsync((await tx.GetManyAsync([Anchor]))[0]!);
                    return 0;
                },
                new TransactionRunOptions(TimeSpan.FromSeconds(10)));
        }
        else
        {
            SeedAnchor(holder);
        }

        var before = _h.Store.Peek(ProfileKey)!.ToJsonString();
        _store.Operations.Clear();

        var ex = await Should.ThrowAsync<AggregateAnchorMovedException>(() => LoginAsync(verify: true));

        ex.Anchor.ShouldBe(Anchor);
        ex.PlayerId.ShouldBe(PlayerId);
        _store.Operations.ShouldBe(["read pa_profile,identities"]);
        _h.Store.Peek(ProfileKey)!.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public async Task The_mutation_refusal_wins_over_a_moved_mapping()
    {
        await LoginAsync(verify: true);
        SeedAnchor("p_taker");

        var ex = await Should.ThrowAsync<GameServerException>(() => _writer.WriteLoginAsync(
            new AccountLoginWrite<ProfileState>(
                PlayerId,
                _ => throw new GameServerException(CoreErrorCodes.AccountDeleted, "deleted meanwhile"),
                Anchor,
                "corr")
            {
                VerifyAnchorOnUpdate = true,
            },
            CancellationToken.None));

        ex.Code.ShouldBe(CoreErrorCodes.AccountDeleted);
    }

    [Fact]
    public async Task Without_the_flag_a_returning_login_never_reads_the_mapping()
    {
        await LoginAsync(verify: false);
        SeedAnchor("p_taker");
        _store.Operations.Clear();

        (await LoginAsync(verify: false)).Rev.ShouldBe(2);

        _store.Operations.ShouldBe(["read pa_profile", "replace pa_profile"]);
    }

    private Task<AccountWriteResult<ProfileState>> LoginAsync(bool verify) =>
        _writer.WriteLoginAsync(
            new AccountLoginWrite<ProfileState>(PlayerId, p => p with { SessionEpoch = p.SessionEpoch + 1 }, Anchor, "corr-" + PlayerId)
            {
                VerifyAnchorOnUpdate = verify,
            },
            CancellationToken.None);

    private void SeedAnchor(string playerId) => _h.Store.Seed(Anchor, new JsonObject { ["playerId"] = playerId });
}
