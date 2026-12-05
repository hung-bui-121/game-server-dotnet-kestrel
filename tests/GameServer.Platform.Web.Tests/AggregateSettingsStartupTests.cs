using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T040 (FR-040, FR-061): section <c>GameServer:Aggregates</c> — defaults, binding, and one startup line per out-of-range value in
/// the aggregated report.
/// </summary>
public sealed class AggregateSettingsStartupTests
{
    [Fact]
    public async Task The_defaults_write_back_and_scan_500_keys_at_100_documents_per_second()
    {
        await using var host = await SampleTestHost.StartAsync();

        var aggregates = host.Services.GetRequiredService<GameServerOptions>().Aggregates;

        aggregates.WriteBackUpgrades.ShouldBeTrue();
        (aggregates.Maintenance.PageSize, aggregates.Maintenance.MaxDocumentsPerSecond).ShouldBe((500, 100));
    }

    [Fact]
    public async Task The_section_binds()
    {
        await using var host = await SampleTestHost.StartAsync(settings: s =>
        {
            s["GameServer:Aggregates:WriteBackUpgrades"] = "false";
            s["GameServer:Aggregates:Maintenance:PageSize"] = "5000";
            s["GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond"] = "1";
        });

        var aggregates = host.Services.GetRequiredService<GameServerOptions>().Aggregates;

        aggregates.WriteBackUpgrades.ShouldBeFalse();
        (aggregates.Maintenance.PageSize, aggregates.Maintenance.MaxDocumentsPerSecond).ShouldBe((5000, 1));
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
}
