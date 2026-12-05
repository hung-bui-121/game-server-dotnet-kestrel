using System.Text;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Domain = GameServer.Modules.Identity;
using WireCustom = GameServer.Modules.Identity.Protocol.V1.CustomCredential;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T003 (SC-001, FR-051, FR-073): the transaction read keys and the stored <c>pa_profile</c> of three logins, pinned before 028
/// changed the login: (a) a guest's first login, (b) the guest's returning login, (c) a provider's returning login. Fixed clock, local id and
/// provider subject; the generated player id is written as <c>{player}</c> and a generated receipt id as <c>{receipt}</c>. Fixtures are
/// rewritten with <c>UPDATE_GOLDEN=1</c>, only ever on the code they pin; T032 changed (c) by the anchor key alone (FR-050).
/// </summary>
public sealed class LoginGoldenTests
{
    private const string FixtureFolder = "tests/GameServer.Platform.Web.Tests/Fixtures/";
    private const string LocalId = "golden-local-0028";
    private const string Subject = "golden-subject-0028";
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task A_guest_first_login_reads_and_writes_the_pinned_documents()
    {
        var recording = new TransactionRecording();
        await using var host = await StartAsync(recording);

        var login = await host.Client().LoginAsync(LocalId, Secret);

        login.IsNewPlayer.ShouldBeTrue();
        Pin(host, recording, login.PlayerId, "login-golden-guest-first");
    }

    [Fact]
    public async Task A_guest_returning_login_reads_and_writes_the_pinned_documents()
    {
        var recording = new TransactionRecording();
        await using var host = await StartAsync(recording);
        await host.Client().LoginAsync(LocalId, Secret);
        recording.Clear();

        var login = await host.Client().LoginAsync(LocalId, Secret);

        login.IsNewPlayer.ShouldBeFalse();
        Pin(host, recording, login.PlayerId, "login-golden-guest-returning");
    }

    [Fact]
    public async Task A_provider_returning_login_reads_and_writes_the_pinned_documents()
    {
        var recording = new TransactionRecording();
        await using var host = await StartAsync(recording);
        await ProviderLoginAsync(host);
        recording.Clear();

        var login = await ProviderLoginAsync(host);

        login.IsNewPlayer.ShouldBeFalse();
        Pin(host, recording, login.PlayerId, "login-golden-provider-returning");
    }

    /// <summary>One line per transaction read (keys in order), then the stored profile document.</summary>
    private static void Pin(TestHost host, TransactionRecording recording, string playerId, string name)
    {
        // The shared Data Protection key ring is created on the first protector use, in a transaction of its own: not the login's.
        var keys = string.Concat(recording.ReadKeys
            .Where(read => read[0].Collection != "dataprotection")
            .Select(read => string.Join(",", read) + "\n"));
        var profile = host.Store.Peek(new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, playerId)).ShouldNotBeNull().ToJsonString();
        GoldenFiles.Match(FixtureFolder + name + ".keys.txt", Normalize(keys, playerId));
        GoldenFiles.Match(FixtureFolder + name + ".profile.json", Normalize(profile, playerId));
    }

    private static string Normalize(string text, string playerId) =>
        System.Text.RegularExpressions.Regex.Replace(text.Replace(playerId, "{player}", StringComparison.Ordinal), "rcpt::[A-Za-z0-9_-]{32}", "rcpt::{receipt}");

    private static Task<TestHost> StartAsync(TransactionRecording recording) =>
        TestHost.StartAsync(services: s =>
        {
            s.AddSingleton<IIdentityProviderAdapter>(new GoldenAdapter());
            recording.Install(s);
        });

    private static async Task<LoginResponse> ProviderLoginAsync(TestHost host)
    {
        var credential = new ProviderCredential { Custom = new WireCustom { Provider = GoldenAdapter.Name, Data = ByteString.CopyFromUtf8(Subject) } };
        var response = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = credential });
        response.IsSuccessStatusCode.ShouldBeTrue();
        return await response.ReadProtobufAsync<LoginResponse>();
    }

    /// <summary>A provider whose subject is the credential's data (no verification).</summary>
    private sealed class GoldenAdapter : IIdentityProviderAdapter
    {
        public const string Name = "golden";

        public string Provider => Name;

        public ValueTask<VerifiedIdentity> VerifyAsync(Domain.IdentityCredential credential, CancellationToken cancellationToken) =>
            credential is Domain.CustomCredential custom
                ? ValueTask.FromResult(new VerifiedIdentity(Name, Encoding.UTF8.GetString(custom.Data), new Dictionary<string, string>()))
                : throw new GameServerException(IdentityErrors.IdentityProofInvalid, "Not a golden credential.");
    }
}
