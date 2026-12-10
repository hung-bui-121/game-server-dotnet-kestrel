using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// The Google purchase token is a path segment of the <c>purchases.products.get</c> URL. The named HttpClient of the verifier is
/// registered without HttpClient logging (its handlers log the request URL at Information), so a purchase through the real
/// <c>IHttpClientFactory</c> pipeline leaves the token in no log entry.
/// </summary>
public sealed class GooglePurchaseTokenHygieneTests
{
    private const string Marker = "PURCHASE-T0KEN-7d1e55";

    [Fact]
    public async Task A_google_purchase_leaves_its_token_in_no_log_entry()
    {
        using var key = new ServiceAccountKeyFile();
        using var logs = new CapturedLogSink();
        await using var host = await GoogleServiceAccountTests.RealVerifiersAsync(
            s => GoogleServiceAccountTests.Set(s, GoogleServiceAccountTests.Google(key, "json")),
            new GooglePlayStub(),
            logs: logs);
        var (player, _) = await host.NewPlayerAsync();

        (await player.IapAsync("google", "gems_100", Marker)).Code.ShouldBe("OK");

        var entries = host.LogEntries.Concat(logs.Entries).ToArray();
        entries.ShouldNotBeEmpty();
        foreach (var entry in entries)
        {
            var text = $"{entry.Message} {entry.Exception} {string.Join(' ', entry.Properties.Values)}";
            text.Contains(Marker, StringComparison.Ordinal).ShouldBeFalse($"{entry.Category} must not log the purchase token: {entry.Message}");
        }
    }
}
