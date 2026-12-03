using GameServer.Modules.Iap;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T031 (FR-032): a host alias of the service account JSON read as a real process environment variable. A root key with
/// single underscores is its own spelling (the environment variables provider maps only <c>__</c> to <c>:</c>). The variable is
/// process-wide, so the class runs alone; any value already on the machine is put back afterwards.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class GoogleServiceAccountAliasTests
{
    private const string Alias = GoogleServiceAccountTests.Alias;

    [Fact]
    public async Task A_host_alias_set_as_an_environment_variable_serves_the_real_google_verifier()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        var previous = Environment.GetEnvironmentVariable(Alias);
        Environment.SetEnvironmentVariable(Alias, ServiceAccountKeyFile.Base64(key.Json()));
        try
        {
            await using var host = await GoogleServiceAccountTests.RealVerifiersAsync(_ => { }, stub, o => o.GoogleServiceAccountJsonKeys(Alias));
            var verifiers = host.Services.GetRequiredService<IStoreReceiptVerifiers>();
            verifiers.UsesFakeVerifiers.ShouldBeFalse();
            verifiers.Find("google").ShouldBeOfType<GooglePlayReceiptVerifier>();

            var (player, _) = await host.NewPlayerAsync();
            (await player.IapAsync("google", "gems_100", "alias-1")).Code.ShouldBe("OK");

            var assertion = stub.Assertions.ShouldHaveSingleItem();
            ServiceAccountKeyFile.Issuer(assertion).ShouldBe(key.Email);
            key.Signed(assertion).ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(Alias, previous);
        }
    }

    [Fact]
    public async Task A_missing_alias_is_named_first_in_the_one_not_set_line()
    {
        var previous = Environment.GetEnvironmentVariable(Alias);
        Environment.SetEnvironmentVariable(Alias, null);
        try
        {
            var errors = await GoogleServiceAccountTests.IapErrorsAsync(_ => { }, o => o.GoogleServiceAccountJsonKeys(Alias));

            errors.ShouldBe(
            [
                GoogleServiceAccountTests.Prefix + "the Google service account is not set. Fix: set exactly one of these environment variables: " +
                "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64 or Iap__Google__ServiceAccountJson (the JSON key file of the service account, or its " +
                "base64), Iap__Google__ServiceAccountJsonFile (the path of that file), or the pair Iap__Google__ServiceAccountEmail and " +
                "Iap__Google__ServiceAccountPrivateKeyPem (IAP-01).",
            ]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Alias, previous);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "Process environment variables";
}
