using System.Buffers.Text;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T041 (FR-020): a conflict ticket round-trips; an edited byte, another purpose, another caller or another key ring opens to
/// null; the expiry comes from the host clock and is the caller's check; a ticket of instance 1 opens on instance 2 of the same
/// deployment (shared key ring on one store) and not on another environment.
/// </summary>
public sealed class LinkConflictTicketTests
{
    private const string Caller = "p_caller";
    private const string Holder = "p_holder";
    private const string Key = "playgames:subject-1";

    [Fact]
    public async Task A_ticket_round_trips_with_its_fields_and_an_expiry_from_the_clock()
    {
        await using var host = await TestHost.StartAsync();
        var tickets = Tickets(host);

        var sealedTicket = tickets.Seal(Caller, Key, Holder, 7);
        var opened = tickets.Open(sealedTicket, Caller).ShouldNotBeNull();

        opened.ShouldBe(new LinkConflictTicket(Caller, Key, "playgames", Holder, 7, host.Clock.UtcNow.AddSeconds(300)));
        sealedTicket.Length.ShouldBeLessThanOrEqualTo(LinkConflictTickets.MaxLength);
        sealedTicket.ShouldNotContain(Holder);
        host.Clock.Advance(TimeSpan.FromSeconds(301));
        tickets.Open(sealedTicket, Caller).ShouldNotBeNull("opening never checks the expiry");
        (host.Clock.UtcNow >= opened.ExpiresAtUtc).ShouldBeTrue("the caller detects the expiry with its clock");
    }

    [Fact]
    public async Task An_edited_foreign_or_other_caller_ticket_opens_to_null()
    {
        await using var host = await TestHost.StartAsync();
        var tickets = Tickets(host);
        var sealedTicket = tickets.Seal(Caller, Key, Holder, 1);
        var bytes = Base64Url.DecodeFromChars(sealedTicket);
        bytes[^5] ^= 0x01;
        var otherPurpose = Base64Url.EncodeToString(
            host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("other.purpose").Protect(Base64Url.DecodeFromChars(sealedTicket)));
        var otherRing = Base64Url.EncodeToString(
            new EphemeralDataProtectionProvider().CreateProtector(LinkConflictTickets.Purpose).Protect("{\"CallerId\":\"p_caller\"}"u8.ToArray()));

        tickets.Open(Base64Url.EncodeToString(bytes), Caller).ShouldBeNull();
        tickets.Open(otherPurpose, Caller).ShouldBeNull();
        tickets.Open(otherRing, Caller).ShouldBeNull();
        tickets.Open(sealedTicket, "p_someone_else").ShouldBeNull();
        tickets.Open("not base64 !", Caller).ShouldBeNull();
        tickets.Open(string.Empty, Caller).ShouldBeNull();
        tickets.Open(new string('a', LinkConflictTickets.MaxLength + 1), Caller).ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => tickets.Seal(Caller, Key, Caller, 1));
    }

    [Fact]
    public async Task A_ticket_opens_on_another_instance_of_the_deployment_and_not_in_another_environment()
    {
        await using var first = await TestHost.StartAsync();
        await using var second = await TestHost.StartAsync(store: first.Store, clock: first.Clock);
        await using var otherEnvironment = await TestHost.StartAsync(
            store: first.Store, clock: first.Clock, settings: s => s["GameServer:EnvironmentId"] = "other");

        var sealedTicket = Tickets(first).Seal(Caller, Key, Holder, 3);

        Tickets(second).Open(sealedTicket, Caller).ShouldNotBeNull().HolderSessionEpoch.ShouldBe(3);
        Tickets(otherEnvironment).Open(sealedTicket, Caller).ShouldBeNull();
    }

    private static LinkConflictTickets Tickets(TestHost host) => host.Services.GetRequiredService<LinkConflictTickets>();
}
