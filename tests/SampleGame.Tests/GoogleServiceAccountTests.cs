using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using GameServer.Platform;
using GameServer.Platform.Web.Hosting;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sample.Counter.Adapters;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 phase 3 (US4, FG-045, FR-030..FR-036, FR-038): the Google service account as the key file Google issues (JSON text or
/// base64 in <c>Iap:Google:ServiceAccountJson</c>, or a path in <c>Iap:Google:ServiceAccountJsonFile</c>) besides the email + PEM
/// pair; exactly one way; one startup line per problem naming keys, never values; the OPS-08 file check for the JSON.
/// </summary>
public sealed class GoogleServiceAccountTests
{
    internal const string Prefix = "[module iap] ";
    internal const string JsonKey = "Iap:Google:ServiceAccountJson";
    internal const string JsonFileKey = "Iap:Google:ServiceAccountJsonFile";
    internal const string EmailKey = "Iap:Google:ServiceAccountEmail";
    internal const string PrivateKeyKey = "Iap:Google:ServiceAccountPrivateKeyPem";
    internal const string Alias = "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64";

    /// <summary>The "not set" line of a host without aliases (FR-033).</summary>
    internal const string NotSet =
        Prefix + "the Google service account is not set. Fix: set exactly one of these environment variables: " +
        "Iap__Google__ServiceAccountJson (the JSON key file of the service account, or its base64), Iap__Google__ServiceAccountJsonFile " +
        "(the path of that file), or the pair Iap__Google__ServiceAccountEmail and Iap__Google__ServiceAccountPrivateKeyPem (IAP-01).";

    public static TheoryData<string> Ways => ["json", "base64", "base64url", "file", "pair"];

    [Theory]
    [MemberData(nameof(Ways))]
    public void Every_input_form_resolves_to_the_key_files_email_and_key(string way)
    {
        using var key = new ServiceAccountKeyFile();
        var google = Google(key, way);

        var resolution = new GoogleServiceAccountSource(null, []).Resolve(google);

        resolution.Problem.ShouldBeNull();
        resolution.Account!.ClientEmail.ShouldBe(key.Email);
        string.Equals(resolution.Account.PrivateKeyPem, key.PrivateKeyPem, StringComparison.Ordinal).ShouldBeTrue("private_key unchanged");
    }

    [Fact]
    public void Byte_order_marks_and_surrounding_whitespace_are_accepted()
    {
        using var key = new ServiceAccountKeyFile();
        var json = key.Json();
        var bomBytes = Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes(json)).ToArray();

        foreach (var value in new[] { "﻿" + json, "  \n" + json + "\n", Convert.ToBase64String(bomBytes), " " + ServiceAccountKeyFile.Base64(json) + "\r\n" })
        {
            GoogleServiceAccountKeyFile.TryRead(value, out var account).ShouldBe(GoogleKeyFileProblem.None);
            account!.ClientEmail.ShouldBe(key.Email);
        }

        var bomFile = key.WriteFile(string.Empty);
        File.WriteAllBytes(bomFile, bomBytes);
        GoogleServiceAccountKeyFile.TryReadFile(bomFile, out var fromFile).ShouldBe(GoogleKeyFileProblem.None);
        fromFile!.ClientEmail.ShouldBe(key.Email);
    }

    [Fact]
    public void Each_problem_class_is_recognised()
    {
        using var key = new ServiceAccountKeyFile();
        using var other = RSA.Create(2048);

        Read("not base64 at all!").ShouldBe(GoogleKeyFileProblem.NotJsonOrBase64);
        Read("{\"client_email\": ").ShouldBe(GoogleKeyFileProblem.NotJsonObject);
        Read(ServiceAccountKeyFile.Base64("[1, 2]")).ShouldBe(GoogleKeyFileProblem.NotJsonObject);
        Read(key.Json(j => j["type"] = "authorized_user")).ShouldBe(GoogleKeyFileProblem.NotServiceAccount);
        Read(key.Json(j => j["type"] = 5)).ShouldBe(GoogleKeyFileProblem.NotServiceAccount);
        Read(key.Json(j => j.Remove("type"))).ShouldBe(GoogleKeyFileProblem.None, "type is checked only when present");
        Read(key.Json(j => j.Remove("client_email"))).ShouldBe(GoogleKeyFileProblem.MissingClientEmail);
        Read(key.Json(j => j["client_email"] = " ")).ShouldBe(GoogleKeyFileProblem.MissingClientEmail);
        Read(key.Json(j => j["private_key"] = string.Empty)).ShouldBe(GoogleKeyFileProblem.MissingPrivateKey);
        Read(key.Json(j => j["private_key"] = 42)).ShouldBe(GoogleKeyFileProblem.MissingPrivateKey);
        Read(key.Json(j => j["private_key"] = other.ExportSubjectPublicKeyInfoPem())).ShouldBe(GoogleKeyFileProblem.KeyNotRsaPrivateKey);
        Read(key.Json(j => j["private_key"] = "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")).ShouldBe(GoogleKeyFileProblem.KeyNotRsaPrivateKey);
        GoogleServiceAccountKeyFile.TryReadFile(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json"), out _)
            .ShouldBe(GoogleKeyFileProblem.FileUnreadable);
        GoogleServiceAccountKeyFile.TryReadFile(Path.GetTempPath(), out _).ShouldBe(GoogleKeyFileProblem.FileUnreadable);

        static GoogleKeyFileProblem Read(string value) => GoogleServiceAccountKeyFile.TryRead(value, out _);
    }

    [Fact]
    public void Invalid_utf8_inside_a_json_string_is_not_a_json_object()
    {
        // {"client_email":"<C3 28>"} — Parse lets the bad sequence through; reading the string then throws, which is hidden.
        byte[] bytes = [.. "{\"type\":\"service_account\",\"client_email\":\""u8, 0xC3, 0x28, .. "\",\"private_key\":\"x\"}"u8];

        GoogleServiceAccountKeyFile.TryRead(Convert.ToBase64String(bytes), out var account).ShouldBe(GoogleKeyFileProblem.NotJsonObject);
        account.ShouldBeNull();
    }

    [Fact]
    public void The_not_set_line_names_every_way_with_aliases_first()
    {
        var configuration = new ConfigurationBuilder().Build();

        Problem(new GoogleServiceAccountSource(null, []), new GoogleOptions()).ShouldBe(NotSet);
        Problem(new GoogleServiceAccountSource(configuration, ["IAP_A", "Secrets:Google:KeyFile"]), new GoogleOptions()).ShouldBe(
            Prefix + "the Google service account is not set. Fix: set exactly one of these environment variables: IAP_A or " +
            "Secrets__Google__KeyFile or Iap__Google__ServiceAccountJson (the JSON key file of the service account, or its base64), " +
            "Iap__Google__ServiceAccountJsonFile (the path of that file), or the pair Iap__Google__ServiceAccountEmail and " +
            "Iap__Google__ServiceAccountPrivateKeyPem (IAP-01).");
    }

    [Fact]
    public void More_than_one_way_is_one_line_naming_the_keys_that_are_set()
    {
        using var key = new ServiceAccountKeyFile();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(Alias, ServiceAccountKeyFile.Base64(key.Json()))]).Build();
        var source = new GoogleServiceAccountSource(configuration, [Alias]);

        Problem(source, new GoogleOptions { ServiceAccountJson = key.Json(), ServiceAccountEmail = key.Email }).ShouldBe(
            Prefix + "the Google service account is set more than one way: IAP_GOOGLE_SERVICEACCOUNTJSONBASE64, " +
            "Iap__Google__ServiceAccountJson, Iap__Google__ServiceAccountEmail. Fix: keep exactly one of them (IAP-01).");
        Problem(new GoogleServiceAccountSource(null, []), new GoogleOptions { ServiceAccountJsonFile = "/run/secrets/sa.json", ServiceAccountPrivateKeyPem = "x" })
            .ShouldBe(
                Prefix + "the Google service account is set more than one way: Iap__Google__ServiceAccountJsonFile, " +
                "Iap__Google__ServiceAccountPrivateKeyPem. Fix: keep exactly one of them (IAP-01).");
    }

    [Fact]
    public void An_unusable_value_is_one_line_naming_the_key_the_path_and_the_reason()
    {
        using var key = new ServiceAccountKeyFile();
        var plain = new GoogleServiceAccountSource(null, []);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(Alias, "%%%")]).Build();
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json");

        Problem(plain, new GoogleOptions { ServiceAccountJson = key.Json(j => j["type"] = "authorized_user") }).ShouldBe(
            Prefix + "Iap:Google:ServiceAccountJson is not a usable service account key file: its \"type\" is not \"service_account\". Fix: " +
            "set Iap__Google__ServiceAccountJson to the JSON key file Google Cloud issued for the service account (the text or its base64) " +
            "through the secret provider (OPS-08).");
        Problem(new GoogleServiceAccountSource(configuration, [Alias]), new GoogleOptions()).ShouldBe(
            Prefix + "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64 is not a usable service account key file: the value is neither JSON nor base64. " +
            "Fix: set IAP_GOOGLE_SERVICEACCOUNTJSONBASE64 to the JSON key file Google Cloud issued for the service account (the text or " +
            "its base64) through the secret provider (OPS-08).");
        Problem(plain, new GoogleOptions { ServiceAccountJsonFile = missing }).ShouldBe(
            Prefix + $"Iap:Google:ServiceAccountJsonFile ('{missing}') is not a usable service account key file: the file cannot be read. " +
            "Fix: mount the JSON key file Google Cloud issued for the service account at that path (OPS-08).");
        Problem(plain, new GoogleOptions { ServiceAccountJsonFile = key.WriteFile(key.Json(j => j.Remove("private_key"))) })
            .ShouldEndWith("is not a usable service account key file: its \"private_key\" is missing, empty or not a string. Fix: mount the " +
                           "JSON key file Google Cloud issued for the service account at that path (OPS-08).");
        Problem(plain, new GoogleOptions { ServiceAccountEmail = key.Email }).ShouldBe(
            Prefix + "Iap:Google:ServiceAccountPrivateKeyPem is not set. Fix: set the environment variable " +
            "Iap__Google__ServiceAccountPrivateKeyPem (IAP-01).");
    }

    [Fact]
    public void The_key_file_is_read_once_per_options_instance()
    {
        using var key = new ServiceAccountKeyFile();
        var path = key.WriteFile(key.Json());
        var source = new GoogleServiceAccountSource(null, []);
        var google = new GoogleOptions { ServiceAccountJsonFile = path };

        source.Resolve(google).Account.ShouldNotBeNull();
        File.Delete(path);

        source.Resolve(google).Account!.ClientEmail.ShouldBe(key.Email, "the validator and the verifier share one read");
        source.Resolve(new GoogleOptions { ServiceAccountJsonFile = path }).Problem.ShouldNotBeNull("another options instance reads again");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(JsonKey)]
    [InlineData("iap:google:serviceaccountjsonfile")]
    public void An_alias_must_not_be_empty_or_a_key_of_the_module(string alias)
    {
        Should.Throw<ArgumentException>(() => new IapModuleOptions().GoogleServiceAccountJsonKeys(alias));
    }

    [Fact]
    public void An_alias_declared_twice_is_refused()
    {
        Should.Throw<ArgumentException>(() => new IapModuleOptions().GoogleServiceAccountJsonKeys(Alias, Alias.ToLowerInvariant()));
        new IapModuleOptions().GoogleServiceAccountJsonKeys("A").GoogleServiceAccountJsonKeys("B").GoogleServiceAccountJsonKeyAliases.ShouldBe(["A", "B"]);
    }

    /// <summary>FR-038: each way serves a purchase on a host whose real Google verifier signs with the key file's account.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_host_verifies_a_google_purchase_with_the_service_account_of_each_way(string way)
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        await using var host = await RealVerifiersAsync(s => Set(s, Google(key, way)), stub);
        var (player, _) = await host.NewPlayerAsync();

        (await player.IapAsync("google", "gems_100", $"token-{way}")).Code.ShouldBe("OK");

        var assertion = stub.Assertions.ShouldHaveSingleItem();
        ServiceAccountKeyFile.Issuer(assertion).ShouldBe(key.Email);
        key.Signed(assertion).ShouldBeTrue("the assertion is signed with the key file's private key");
    }

    [Fact]
    public async Task Missing_and_conflicting_ways_fail_the_start_with_one_google_line()
    {
        using var key = new ServiceAccountKeyFile();

        (await IapErrorsAsync(_ => { })).ShouldBe([NotSet]);
        (await IapErrorsAsync(s =>
        {
            s[JsonKey] = key.Json();
            s[JsonFileKey] = key.WriteFile(key.Json());
        })).ShouldBe(
        [
            Prefix + "the Google service account is set more than one way: Iap__Google__ServiceAccountJson, Iap__Google__ServiceAccountJsonFile. " +
            "Fix: keep exactly one of them (IAP-01).",
        ]);
    }

    /// <summary>FR-036: outside Development/Test, the JSON in a JSON settings file fails the start (one line per key and file).</summary>
    [Theory]
    [InlineData(JsonKey)]
    [InlineData(Alias)]
    public async Task The_json_in_a_staging_settings_file_fails_the_start(string fileKey)
    {
        using var key = new ServiceAccountKeyFile();
        using var folder = new TempFolder();
        var file = folder.Write("appsettings.Staging.json", SettingsFile(fileKey, ServiceAccountKeyFile.Base64(key.Json())));

        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: Game(o => o.GoogleServiceAccountJsonKeys(Alias)),
                settings: s =>
                {
                    StagingSettings(s);
                    s[EmailKey] = null;
                    s[PrivateKeyKey] = null;
                },
                beforeUseGameServer: app => ((IConfigurationBuilder)app.Configuration).AddJsonFile(file, optional: false, reloadOnChange: false),
                testAuthentication: false,
                services: StagingInMemoryStore.Replace,
                storeKind: TestStoreKind.InMemory);
        });

        var lines = ex.Violations.Where(v => v.Contains($"'{fileKey}'", StringComparison.Ordinal)).ToArray();
        lines.ShouldHaveSingleItem().ShouldBe(
            $"[deployment] secret '{fileKey}' is present in appsettings.Staging.json. Fix: remove it from the file and provide it through an " +
            $"environment variable ({fileKey.Replace(":", "__", StringComparison.Ordinal)}) or a secret provider; never commit secrets (OPS-08).");
        ex.Violations.ShouldNotContain(v => v.StartsWith(Prefix, StringComparison.Ordinal), "the key file itself is valid");
    }

    [Fact]
    public async Task The_json_in_a_development_settings_file_is_allowed()
    {
        using var key = new ServiceAccountKeyFile();
        using var folder = new TempFolder();
        var file = folder.Write("appsettings.Development.json", SettingsFile(Alias, key.Json()));

        await using var host = await SampleTestHost.StartAsync(
            modules: Game(o => o.GoogleServiceAccountJsonKeys(Alias)),
            beforeUseGameServer: app => ((IConfigurationBuilder)app.Configuration).AddJsonFile(file, optional: false, reloadOnChange: false));

        host.Services.GetRequiredService<IStoreReceiptVerifiers>().UsesFakeVerifiers.ShouldBeTrue();
    }

    [Fact]
    public void The_default_secret_keys_hold_the_json_key()
    {
        new GameServerOptions().SecretKeys.ShouldContain(JsonKey);
    }

    /// <summary>The Google keys of a host whose real verifiers are stubbed; <paramref name="way"/> picks how the account is set.</summary>
    internal static GoogleOptions Google(ServiceAccountKeyFile key, string way) => way switch
    {
        "json" => new GoogleOptions { ServiceAccountJson = key.Json() },
        "base64" => new GoogleOptions { ServiceAccountJson = ServiceAccountKeyFile.Base64(key.Json()) },
        "base64url" => new GoogleOptions { ServiceAccountJson = ServiceAccountKeyFile.Base64UrlWrapped(key.Json()) },
        "file" => new GoogleOptions { ServiceAccountJsonFile = key.WriteFile(key.Json()) },
        "pair" => new GoogleOptions { ServiceAccountEmail = key.Email, ServiceAccountPrivateKeyPem = key.PrivateKeyPem },
        _ => throw new ArgumentOutOfRangeException(nameof(way), way, null),
    };

    internal static void Set(Dictionary<string, string?> settings, GoogleOptions google)
    {
        settings[JsonKey] = NullIfEmpty(google.ServiceAccountJson);
        settings[JsonFileKey] = NullIfEmpty(google.ServiceAccountJsonFile);
        settings[EmailKey] = NullIfEmpty(google.ServiceAccountEmail);
        settings[PrivateKeyKey] = NullIfEmpty(google.ServiceAccountPrivateKeyPem);
    }

    /// <summary>The sample game with the IAP module built from <paramref name="iap"/>; Cheat only where development tools are allowed.</summary>
    internal static Action<GameServerBuilder> Game(Action<IapModuleOptions>? iap = null) => builder =>
    {
        builder.AddModule<IdentityModule>()
            .AddModule<EconomyModule>()
            .AddModule(new IapModule(iap ?? (_ => { })))
            .AddModule<SampleGameModule>()
            .AddModule<CounterModule>();
        if (builder.Options.AllowsDevelopmentTools)
        {
            builder.AddModule<CheatModule>();
        }
    };

    /// <summary>
    /// A Development host that opts into the real verifiers (<c>Iap:UseFakeVerifier=false</c>) with the Google API stubbed; the Google
    /// service account keys come from <paramref name="google"/> only.
    /// </summary>
    internal static Task<TestHost> RealVerifiersAsync(
        Action<Dictionary<string, string?>> google,
        GooglePlayStub stub,
        Action<IapModuleOptions>? iap = null,
        ILoggerProvider? logs = null) =>
        SampleTestHost.StartAsync(
            modules: Game(iap),
            settings: s =>
            {
                RealVerifierSettings(s);
                google(s);
            },
            services: services =>
            {
                services.AddHttpClient(GooglePlayReceiptVerifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
                if (logs is not null)
                {
                    services.AddSingleton(logs);
                }
            });

    /// <summary>The IAP lines of a Development start with the real verifiers that fails.</summary>
    internal static async Task<string[]> IapErrorsAsync(
        Action<Dictionary<string, string?>> google,
        Action<IapModuleOptions>? iap = null,
        ILoggerProvider? logs = null)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await RealVerifiersAsync(google, new GooglePlayStub(), iap, logs);
        });
        return ex.Violations.Where(v => v.StartsWith(Prefix, StringComparison.Ordinal)).ToArray();
    }

    internal static void RealVerifierSettings(Dictionary<string, string?> settings)
    {
        using var appleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var appleRoot = new CertificateRequest("CN=Test Apple Root", appleKey, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(100));
        settings["Iap:UseFakeVerifier"] = "false";
        settings["Iap:Google:PackageName"] = "com.example.sample";
        settings["Iap:Google:TokenUri"] = GooglePlayStub.TokenUri;
        settings["Iap:Google:ApiBaseUri"] = GooglePlayStub.ApiBaseUri;
        settings["Iap:Apple:BundleId"] = "com.example.sample";
        settings["Iap:Apple:RootCertificateBase64"] = Convert.ToBase64String(appleRoot.RawData);
    }

    private static void StagingSettings(Dictionary<string, string?> settings)
    {
        foreach (var (key, value) in StagingSecrets.Create())
        {
            settings[key] = value;
        }

        settings["GameServer:DeploymentEnvironment"] = "Staging";
        settings["GameServer:EnvironmentId"] = "beta";
    }

    private static string? Problem(GoogleServiceAccountSource source, GoogleOptions google) =>
        source.Resolve(google).Problem is { } problem ? Prefix + problem : null;

    /// <summary>A JSON settings file holding <paramref name="value"/> at the configuration key <paramref name="key"/>.</summary>
    private static string SettingsFile(string key, string value)
    {
        var names = key.Split(':');
        JsonNode node = JsonValue.Create(value);
        for (var index = names.Length - 1; index >= 0; index--)
        {
            node = new JsonObject { [names[index]] = node };
        }

        return node.ToJsonString();
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    internal sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"iap-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Write(string name, string content)
        {
            var file = System.IO.Path.Combine(Path, name);
            File.WriteAllText(file, content);
            return file;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
