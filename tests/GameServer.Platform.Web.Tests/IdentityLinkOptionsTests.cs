using GameServer.Modules.Identity;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>Slice 028 T035 (FR-020, FR-045): the link settings' defaults, and one startup line for each bad value.</summary>
public sealed class IdentityLinkOptionsTests
{
    [Fact]
    public async Task The_defaults_are_a_300_second_ticket_and_a_deletion_request()
    {
        await using var host = await SampleTestHost.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;

        options.LinkConflict.TicketSeconds.ShouldBe(300);
        options.LinkTakeOver.FormerHolder.ShouldBe(FormerHolderPolicy.RequestDeletion);
    }

    [Theory]
    [InlineData("Identity:LinkConflict:TicketSeconds", "59", "Identity:LinkConflict:TicketSeconds must be 60..1800")]
    [InlineData("Identity:LinkConflict:TicketSeconds", "1801", "Identity:LinkConflict:TicketSeconds must be 60..1800")]
    [InlineData("Identity:LinkTakeOver:FormerHolder", "7", "Identity:LinkTakeOver:FormerHolder must be RequestDeletion or Keep")]
    public async Task A_bad_link_setting_fails_startup_with_one_line(string key, string value, string line)
    {
        var failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(settings: s => s[key] = value);
        });

        failure.ToString().Split(line).Length.ShouldBe(2, "one line");
    }
}
