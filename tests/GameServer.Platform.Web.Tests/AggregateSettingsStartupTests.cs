using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T040 (FR-040, FR-061): section <c>GameServer:Aggregates</c> — defaults, binding, and one startup line per out-of-range value in
/// the aggregated report. Review r1 m1, m6: a page paced at either rate may keep the key scan paused at most 30 s; the census has its own rate.
/// </summary>
public sealed class AggregateSettingsStartupTests
{
    [Fact]
    public async Task The_defaults_write_back_and_scan_500_keys_at_100_documents_per_second_and_count_1000()
    {
        await using var host = await SampleTestHost.StartAsync();

        var aggregates = host.Services.GetRequiredService<GameServerOptions>().Aggregates;

        aggregates.WriteBackUpgrades.ShouldBeTrue();
        (aggregates.Maintenance.PageSize, aggregates.Maintenance.MaxDocumentsPerSecond, aggregates.Maintenance.MaxCensusDocumentsPerSecond)
            .ShouldBe((500, 100, 1000));
    }

    [Fact]
    public async Task The_section_binds()
    {
        await using var host = await SampleTestHost.StartAsync(settings: s =>
        {
            s["GameServer:Aggregates:WriteBackUpgrades"] = "false";
            s["GameServer:Aggregates:Maintenance:PageSize"] = "3000";
            s["GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond"] = "100";
            s["GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond"] = "200";
        });

        var aggregates = host.Services.GetRequiredService<GameServerOptions>().Aggregates;

        aggregates.WriteBackUpgrades.ShouldBeFalse();
        (aggregates.Maintenance.PageSize, aggregates.Maintenance.MaxDocumentsPerSecond, aggregates.Maintenance.MaxCensusDocumentsPerSecond)
            .ShouldBe((3000, 100, 200), "3000 / 100 = 30 s: the longest pause allowed");
    }

    [Theory]
    [InlineData("0", "10001", "PageSize is 0; allowed 1..5000", "MaxDocumentsPerSecond is 10001; allowed 1..10000")]
    [InlineData("5001", "0", "PageSize is 5001; allowed 1..5000", "MaxDocumentsPerSecond is 0; allowed 1..10000")]
    public async Task Each_out_of_range_value_is_one_line_of_the_startup_report(string pageSize, string rate, string pageLine, string rateLine)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(settings: s =>
            {
                s["GameServer:Aggregates:Maintenance:PageSize"] = pageSize;
                s["GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond"] = rate;
            });
        });

        ex.Message.ShouldContain($"[deployment] GameServer:Aggregates:Maintenance:{pageLine} (slice 026).");
        ex.Message.ShouldContain($"[deployment] GameServer:Aggregates:Maintenance:{rateLine} (slice 026).");
    }

    [Fact]
    public async Task A_rate_that_pauses_the_key_scan_over_30_seconds_per_page_is_one_line_with_a_fix()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(settings: s =>
            {
                s["GameServer:Aggregates:Maintenance:PageSize"] = "5000";
                s["GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond"] = "1";
                s["GameServer:Aggregates:Maintenance:MaxCensusDocumentsPerSecond"] = "150";
            });
        });

        ex.Message.ShouldContain(
            "[deployment] GameServer:Aggregates:Maintenance: PageSize 5000 / MaxDocumentsPerSecond 1 keeps the key scan paused 5000 s per page; " +
            "allowed at most 30 s (a Couchbase range scan paused too long fails the pass). Fix: lower PageSize or raise MaxDocumentsPerSecond so " +
            "that PageSize <= 30 x MaxDocumentsPerSecond (026 review r1 m1).");
        ex.Message.ShouldContain("PageSize 5000 / MaxCensusDocumentsPerSecond 150 keeps the key scan paused 33.33 s per page;");
    }
}
