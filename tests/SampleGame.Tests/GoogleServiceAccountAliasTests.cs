using GameServer.Modules.Iap;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T031 (FR-032): a host alias of the service account JSON read as a real process environment variable. A root key with
/// single underscores is its own spelling: the .NET environment variables provider gives it as that root key, and the module has
/// the host exclude it from the framework's mapping to a key with <c>:</c>, so it never also sets an <c>Iap:Google:*</c> key. The
/// variable is process-wide, so the class runs alone; any value already on the machine is put back afterwards.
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

    /// <summary>
    /// An alias named like the variable of one of the module's own keys (<c>IAP_GOOGLE_SERVICEACCOUNTJSON</c> spells
    /// <c>Iap:Google:ServiceAccountJson</c>): without the exclusion the one variable would be the alias and that key, "set more than
    /// one way". It resolves exactly one way, and the key its name spells stays unset.
    /// </summary>
    [Fact]
    public async Task An_alias_named_like_the_variable_of_a_module_key_is_one_way_not_two()
    {
        const string alias = "IAP_GOOGLE_SERVICEACCOUNTJSON";
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        var previous = Environment.GetEnvironmentVariable(alias);
        Environment.SetEnvironmentVariable(alias, ServiceAccountKeyFile.Base64(key.Json()));
        try
        {
            await using var host = await GoogleServiceAccountTests.RealVerifiersAsync(_ => { }, stub, o => o.GoogleServiceAccountJsonKeys(alias));
            var configuration = host.Services.GetRequiredService<IConfiguration>();
            configuration[alias].ShouldNotBeNullOrEmpty();
            configuration["Iap:Google:ServiceAccountJson"].ShouldBeNull();
            host.Services.GetRequiredService<IOptions<IapOptions>>().Value.Google.ServiceAccountJson.ShouldBeNullOrEmpty();

            host.Services.GetRequiredService<IStoreReceiptVerifiers>().Find("google").ShouldBeOfType<GooglePlayReceiptVerifier>();
            var (player, _) = await host.NewPlayerAsync();
            (await player.IapAsync("google", "gems_100", "alias-like-key-1")).Code.ShouldBe("OK");
            ServiceAccountKeyFile.Issuer(stub.Assertions.ShouldHaveSingleItem()).ShouldBe(key.Email);
        }
        finally
        {
            Environment.SetEnvironmentVariable(alias, previous);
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
                "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64 or IAP_GOOGLE_SERVICEACCOUNTJSON (the JSON key file of the service account, or its " +
                "base64), IAP_GOOGLE_SERVICEACCOUNTJSONFILE (the path of that file), or the pair IAP_GOOGLE_SERVICEACCOUNTEMAIL and " +
                "IAP_GOOGLE_SERVICEACCOUNTPRIVATEKEYPEM (IAP-01).",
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
