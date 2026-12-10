using GameServer.Platform.Config;
using GameServer.Platform.Couchbase;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Security;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// The environment variables named by the framework's rule (<c>COUCHBASE_KVTIMEOUTMS</c>): the configuration source, its place
/// between the .NET environment variables and the command line, and the startup warning for the old double-underscore names. Every
/// test gives the source its variables: none changes the process environment.
/// </summary>
public sealed class UppercaseEnvironmentVariablesTests
{
    private const string OldPassword = "Couchbase__Password";
    private const string SecretValue = "s3cret-value-never-printed";

    /// <summary>A root key a host reads by its own name, and the key the rule would map its variable to.</summary>
    private const string RootKey = "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64";
    private const string HierarchicalKey = "Iap:Google:ServiceAccountJsonBase64";

    private static readonly string OldPasswordWarning =
        $"[configuration] environment variable {OldPassword} uses the old name form (double underscore). Fix: rename it to " +
        "COUCHBASE_PASSWORD; the old name still works, and COUCHBASE_PASSWORD wins when both are set.";

    private static IConfigurationRoot Configuration(params (string Name, string? Value)[] variables) =>
        new ConfigurationBuilder().Add(Source(variables)).Build();

    private static UppercaseEnvironmentVariablesSource Source(params (string Name, string? Value)[] variables) =>
        new(variables.Select(variable => KeyValuePair.Create(variable.Name, variable.Value)));

    [Fact]
    public void A_variable_of_the_rule_is_the_key_with_colons_in_any_letter_case()
    {
        var configuration = Configuration(("COUCHBASE_KVTIMEOUTMS", "3000"), ("GAMESERVER_ANALYTICS_DIRECTORY", "/var/analytics"));

        configuration["Couchbase:KvTimeoutMs"].ShouldBe("3000");
        configuration["COUCHBASE:KVTIMEOUTMS"].ShouldBe("3000");
        configuration["GameServer:Analytics:Directory"].ShouldBe("/var/analytics");
    }

    [Fact]
    public void The_variables_bind_a_real_options_type()
    {
        var configuration = Configuration(
            ("COUCHBASE_CONNECTIONSTRING", "couchbases://cb1"),
            ("COUCHBASE_USERNAME", "gs"),
            ("COUCHBASE_PASSWORD", SecretValue),
            ("COUCHBASE_BUCKETNAME", "game"),
            ("COUCHBASE_KVTIMEOUTMS", "3000"),
            ("COUCHBASE_PROVISIONONSTARTUP", "true"));

        var options = configuration.GetSettings<CouchbaseOptions>(CouchbaseOptions.SectionName);

        options.ConnectionString.ShouldBe("couchbases://cb1");
        options.Username.ShouldBe("gs");
        options.Password.ShouldBe(SecretValue);
        options.BucketName.ShouldBe("game");
        options.KvTimeoutMs.ShouldBe(3000);
        options.ProvisionOnStartup.ShouldBe(true);
    }

    [Fact]
    public void Array_elements_are_addressed_by_their_index()
    {
        var configuration = Configuration(
            ("GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0", "/health/live"),
            ("GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_1", "/metrics"),
            ("GAMESERVER_HOSTING_FORWARDEDHEADERS_KNOWNNETWORKS_0", "10.0.0.0/8"));

        var options = configuration.GetSettings<GameServerOptions>(GameServerOptions.SectionName);

        options.RequestLog.ExcludedPaths.ShouldBe(["/health/live", "/metrics"]);
        options.Hosting.ForwardedHeaders.KnownNetworks.ShouldBe(["10.0.0.0/8"]);
    }

    /// <summary>
    /// Round 2 E1: an id of <c>DataProtection:PreviousMasterKeys</c> is a dictionary key, and a variable can only spell it in upper
    /// case. The ids are matched ignoring case, so the variable serves a key ring whose keys were encrypted under the id <c>k1</c>.
    /// </summary>
    [Fact]
    public void A_previous_master_key_set_by_its_upper_case_variable_decrypts_a_key_ring_written_under_the_lower_case_id()
    {
        var retired = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var current = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var configuration = Configuration(
            ("DATAPROTECTION_MASTERKEY", Convert.ToBase64String(current)),
            ("DATAPROTECTION_MASTERKEYID", "k2"),
            ("DATAPROTECTION_PREVIOUSMASTERKEYS_K1", Convert.ToBase64String(retired)));
        var settings = configuration.GetSettings<DataProtectionSettings>(DataProtectionSettings.SectionName);
        var written = new MasterKeyXmlEncryptor("k1", retired).Encrypt(new System.Xml.Linq.XElement("key", "ring-secret"));
        using var services = new ServiceCollection().AddSingleton(settings).BuildServiceProvider();

        var read = new MasterKeyXmlDecryptor(services).Decrypt(written.EncryptedElement);

        read.Value.ShouldBe("ring-secret");
        settings.Validate(new GameServerOptions { DeploymentEnvironment = "Production" }).ShouldBeEmpty();
        settings.DerivePurposeKeys("test.purpose", new GameServerOptions()).VerificationKeys.Count.ShouldBe(2);
    }

    /// <summary>Review r2 m2: the current id is matched like the previous ids, so <c>MasterKeyId</c> may change its case.</summary>
    [Fact]
    public void The_current_master_key_decrypts_a_key_ring_written_under_its_id_in_another_case()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var configuration = Configuration(
            ("DATAPROTECTION_MASTERKEY", Convert.ToBase64String(key)),
            ("DATAPROTECTION_MASTERKEYID", "K1"));
        var settings = configuration.GetSettings<DataProtectionSettings>(DataProtectionSettings.SectionName);
        var written = new MasterKeyXmlEncryptor("k1", key).Encrypt(new System.Xml.Linq.XElement("key", "ring-secret"));
        using var services = new ServiceCollection().AddSingleton(settings).BuildServiceProvider();

        var read = new MasterKeyXmlDecryptor(services).Decrypt(written.EncryptedElement);

        read.Value.ShouldBe("ring-secret");
    }

    [Fact]
    public void A_master_key_id_that_differs_from_a_previous_id_only_by_case_fails_the_start()
    {
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var configuration = Configuration(
            ("DATAPROTECTION_MASTERKEY", key),
            ("DATAPROTECTION_MASTERKEYID", "k1"),
            ("DATAPROTECTION_PREVIOUSMASTERKEYS_K1", key));

        var settings = configuration.GetSettings<DataProtectionSettings>(DataProtectionSettings.SectionName);

        settings.Validate(new GameServerOptions { DeploymentEnvironment = "Production" }).ShouldHaveSingleItem()
            .ShouldBe("[dataprotection] DataProtection:MasterKeyId must be set and differ from every previous master key id (ids are compared ignoring case).");
    }

    /// <summary>Round 2 E1: a job name is a dictionary key too; its override binds whatever the case the variable gives it.</summary>
    [Fact]
    public void A_job_override_binds_whatever_the_case_of_its_name()
    {
        var configuration = Configuration(
            ("GAMESERVER_JOBS_SETTINGS_SWEEP_ENABLED", "false"),
            ("GAMESERVER_JOBS_SETTINGS_SWEEP_INTERVALSECONDS", "120"));

        var jobs = configuration.GetSettings<GameServerOptions>(GameServerOptions.SectionName).Jobs;

        jobs.IsJobEnabled("sweep").ShouldBeFalse();
        jobs.Interval("sweep", defaultIntervalSeconds: 60).ShouldBe(TimeSpan.FromSeconds(120));
        jobs.IsJobEnabled("other").ShouldBeTrue();
    }

    [Theory]
    [InlineData("couchbase_kvtimeoutms")]
    [InlineData("Couchbase_KvTimeoutMs")]
    [InlineData("COUCHBASE_KvTimeoutMs")]
    [InlineData("COUCHBASE__KVTIMEOUTMS")]
    [InlineData("Couchbase__KvTimeoutMs")]
    [InlineData("_COUCHBASE_KVTIMEOUTMS")]
    [InlineData("COUCHBASE_KVTIMEOUTMS_")]
    [InlineData("COUCHBASEKVTIMEOUTMS")]
    public void A_name_outside_the_rule_is_not_read(string variable)
    {
        var configuration = Configuration((variable, "3000"));

        configuration.AsEnumerable().ShouldBeEmpty();
    }

    /// <summary>
    /// The variables of the repository's own tests and tools follow the rule, so they are mapped too: none may reach a bound property.
    /// The Kubernetes service links of a Service named like a section (<c>couchbase</c>, <c>gameserver</c>) are ignored the same way.
    /// </summary>
    [Fact]
    public void Variables_that_spell_no_option_leave_the_options_at_their_defaults()
    {
        var configuration = Configuration(
            ("GAMESERVER_TEST_STORE", "File"),
            ("GAMESERVER_PERF", "1"),
            ("GAMESERVER_PERF_OUT", "out.json"),
            ("GAMESERVER_SCRIPT_TESTS", "1"),
            ("GAMESERVER_KILL_TEST", "1"),
            ("GAMESERVER_PORT", "tcp://10.0.0.7:8080"),
            ("GAMESERVER_SERVICE_HOST", "10.0.0.7"),
            ("GAMESERVER_PORT_8080_TCP_PROTO", "tcp"),
            ("COUCHBASE_PW", SecretValue),
            ("COUCHBASE_CONNSTR", "couchbase://it"),
            ("COUCHBASE_BUCKET", "gameserver-it"),
            ("COUCHBASE_PORT", "tcp://10.0.0.9:8091"),
            ("COUCHBASE_SERVICE_HOST", "10.0.0.9"),
            ("COUCHBASE_SERVICE_PORT", "8091"),
            ("COUCHBASE_PORT_8091_TCP_ADDR", "10.0.0.9"),
            ("GM_DEV_PASSWORD", SecretValue));

        var gameServer = configuration.GetSettings<GameServerOptions>(GameServerOptions.SectionName);
        var couchbase = configuration.GetSettings<CouchbaseOptions>(CouchbaseOptions.SectionName);

        gameServer.Store.ShouldBe(new GameServerOptions().Store);
        gameServer.GameId.ShouldBe(new GameServerOptions().GameId);
        couchbase.ConnectionString.ShouldBeEmpty();
        couchbase.Password.ShouldBeEmpty();
        couchbase.BucketName.ShouldBeEmpty();
    }

    /// <summary>
    /// Order of a real host builder: settings files, the .NET environment variables (the old names), the names of the rule, command
    /// line. The layer below the .NET environment source stands in for a flavor file, the layer the old names would override.
    /// </summary>
    [Fact]
    public void The_source_sits_directly_after_the_net_environment_variables_and_before_the_command_line()
    {
        var builder = WebApplication.CreateBuilder(["--Couchbase:QueryTimeoutMs=4"]);
        var sources = builder.Configuration.Sources;
        var environmentIndex = LastEnvironmentSource(sources);
        builder.Configuration.Sources.Insert(environmentIndex, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["Couchbase:KvTimeoutMs"] = "1",
                ["Couchbase:QueryTimeoutMs"] = "1",
                ["Couchbase:Username"] = "from-file",
            },
        });

        var added = builder.Configuration.AddUppercaseEnvironmentVariables(Source(("COUCHBASE_KVTIMEOUTMS", "2"), ("COUCHBASE_QUERYTIMEOUTMS", "2")));

        added.ShouldNotBeNull();
        sources.IndexOf(added).ShouldBe(LastEnvironmentSource(sources) + 1);
        sources[sources.IndexOf(added) + 1].ShouldBeOfType<Microsoft.Extensions.Configuration.CommandLine.CommandLineConfigurationSource>();
        builder.Configuration["Couchbase:KvTimeoutMs"].ShouldBe("2");
        builder.Configuration["Couchbase:QueryTimeoutMs"].ShouldBe("4");
        builder.Configuration["Couchbase:Username"].ShouldBe("from-file");
    }

    /// <summary>The old name is a key of an earlier source: the name of the rule, in the source added after it, wins.</summary>
    [Fact]
    public void A_name_of_the_rule_wins_over_the_old_name_of_the_same_key()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Couchbase:Password"] = "from-flavor-file", ["Couchbase:Username"] = "from-flavor-file" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Couchbase:Password"] = "from-old-name" })
            .AddEnvironmentVariables()
            .AddCommandLine(["--Couchbase:BucketName=from-command-line"]);
        configuration.AddUppercaseEnvironmentVariables(Source(("COUCHBASE_PASSWORD", "from-new-name"), ("COUCHBASE_BUCKETNAME", "from-new-name")));

        var built = configuration.Build();

        built["Couchbase:Username"].ShouldBe("from-flavor-file");
        built["Couchbase:Password"].ShouldBe("from-new-name");
        built["Couchbase:BucketName"].ShouldBe("from-command-line");
    }

    [Fact]
    public void The_source_is_never_added_twice_and_add_game_server_keeps_the_one_present()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        var first = builder.Configuration.AddUppercaseEnvironmentVariables(Source(("GAMESERVER_GAMEID", "fromrule"), (OldPassword, SecretValue)));

        builder.Configuration.AddUppercaseEnvironmentVariables().ShouldBeSameAs(first);
        builder.Configuration.AddUppercaseEnvironmentVariables(Source(("GAMESERVER_GAMEID", "second"))).ShouldBeSameAs(first);
        var gameServer = builder.AddGameServer();

        builder.Configuration.Sources.OfType<UppercaseEnvironmentVariablesSource>().ShouldHaveSingleItem().ShouldBeSameAs(first);
        gameServer.Options.GameId.ShouldBe("fromrule");
        Warnings(builder.Services).ShouldBe([OldPasswordWarning]);
    }

    [Fact]
    public void Add_game_server_adds_the_source_of_the_process_before_it_binds()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });

        builder.AddGameServer();

        var sources = builder.Configuration.Sources;
        var added = sources.OfType<UppercaseEnvironmentVariablesSource>().ShouldHaveSingleItem();
        sources.IndexOf(added).ShouldBe(LastEnvironmentSource(sources) + 1);
        added.Names.ShouldContain(name => string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_configuration_without_environment_variables_gets_no_source()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection();

        configuration.AddUppercaseEnvironmentVariables().ShouldBeNull();
        configuration.Sources.OfType<UppercaseEnvironmentVariablesSource>().ShouldBeEmpty();
    }

    [Fact]
    public void The_names_are_kept_and_the_values_are_not_in_the_warnings()
    {
        var source = Source((OldPassword, SecretValue), ("Gm__Oidc__ClientSecret", SecretValue), ("COUCHBASE_USERNAME", SecretValue));

        var warnings = EnvironmentVariableNames.OldNameWarnings(source.Names);

        warnings.Count.ShouldBe(2);
        warnings.ShouldContain(OldPasswordWarning);
        warnings.ShouldAllBe(warning => !warning.Contains(SecretValue, StringComparison.Ordinal));
    }

    /// <summary>
    /// A deployment that still sets the old name while the image (or another layer) sets the new one: the old variable loses, and the
    /// warning says so instead of "still works". Names only; that the two values differ is said without printing either.
    /// </summary>
    [Fact]
    public void An_old_name_set_beside_its_replacement_is_reported_as_ignored_without_any_value()
    {
        const string old = "Observability__Logging__Directory";
        const string replacement = "OBSERVABILITY_LOGGING_DIRECTORY";
        const string same = "Gm__Oidc__ClientSecret";

        var warnings = Source(
            (old, "/mnt/logs-of-the-manifest"),
            (replacement, "/var/log/gameserver"),
            (same, SecretValue),
            ("GM_OIDC_CLIENTSECRET", SecretValue),
            (OldPassword, SecretValue)).OldNameWarnings();

        warnings.ShouldBe(
        [
            OldPasswordWarning,
            $"[configuration] environment variable {same} uses the old name form (double underscore) and is IGNORED: GM_OIDC_CLIENTSECRET " +
            $"is set too and wins. Fix: remove {same}.",
            $"[configuration] environment variable {old} uses the old name form (double underscore) and is IGNORED: {replacement} is set " +
            $"too and wins, and the two variables hold different values. Fix: remove {old} after checking that {replacement} holds the " +
            "value this deployment needs.",
        ]);
        warnings.ShouldAllBe(warning => !warning.Contains(SecretValue, StringComparison.Ordinal) && !warning.Contains("/mnt/", StringComparison.Ordinal)
            && !warning.Contains("/var/", StringComparison.Ordinal));
    }

    [Fact]
    public void Names_alone_report_an_ignored_old_name_without_comparing_values()
    {
        EnvironmentVariableNames.OldNameWarnings([OldPassword, "COUCHBASE_PASSWORD"]).ShouldBe(
        [
            $"[configuration] environment variable {OldPassword} uses the old name form (double underscore) and is IGNORED: COUCHBASE_PASSWORD " +
            $"is set too and wins. Fix: remove {OldPassword}.",
        ]);
    }

    /// <summary>
    /// A root key a host reads by a name of the rule (<c>configuration["IAP_GOOGLE_SERVICEACCOUNTJSONBASE64"]</c>): excluded, the
    /// variable gives no hierarchical key, and the .NET environment provider still supplies the root key.
    /// </summary>
    [Fact]
    public void An_excluded_name_gives_no_hierarchical_key_and_stays_readable_as_the_root_key()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [RootKey] = "from-the-net-provider" })
            .AddEnvironmentVariables();
        var source = configuration.AddUppercaseEnvironmentVariables(Source((RootKey, "from-the-net-provider"), ("IAP_GOOGLE_PACKAGENAME", "com.example")));

        configuration.ExcludeFromEnvironmentVariableMapping(RootKey).ShouldBeSameAs(configuration);
        var built = configuration.Build();

        built[HierarchicalKey].ShouldBeNull();
        built[RootKey].ShouldBe("from-the-net-provider");
        built["Iap:Google:PackageName"].ShouldBe("com.example");
        source.ShouldNotBeNull().ExcludedNames.ShouldBe([RootKey]);
        source.Names.ShouldContain(RootKey);
    }

    [Fact]
    public void An_exclusion_made_after_the_configuration_loaded_takes_effect_and_signals_a_reload()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.AddUppercaseEnvironmentVariables(Source((RootKey, "value"), ("COUCHBASE_KVTIMEOUTMS", "3000")));
        var gameServer = builder.AddGameServer();
        builder.Configuration[HierarchicalKey].ShouldBe("value");
        var reloaded = false;
        using var registration = ((IConfiguration)builder.Configuration).GetReloadToken().RegisterChangeCallback(_ => reloaded = true, null);

        // Letter case is ignored, as for the root key itself.
        gameServer.ExcludeFromEnvironmentVariableMapping(RootKey.ToLowerInvariant()).ShouldBeSameAs(gameServer);

        builder.Configuration[HierarchicalKey].ShouldBeNull();
        builder.Configuration["Couchbase:KvTimeoutMs"].ShouldBe("3000");
        reloaded.ShouldBeTrue();
    }

    [Fact]
    public void An_exclusion_made_before_add_game_server_adds_the_source_and_is_kept()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });

        builder.Configuration.ExcludeFromEnvironmentVariableMapping(RootKey);
        builder.AddGameServer();

        builder.Configuration.Sources.OfType<UppercaseEnvironmentVariablesSource>().ShouldHaveSingleItem().ExcludedNames.ShouldBe([RootKey]);
    }

    [Fact]
    public void A_configuration_without_environment_variables_ignores_an_exclusion()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection();

        configuration.ExcludeFromEnvironmentVariableMapping(RootKey);

        configuration.Sources.OfType<UppercaseEnvironmentVariablesSource>().ShouldBeEmpty();
    }

    /// <summary>
    /// A host that refuses a key from every provider, each asked on its own (a removed way to set a secret): the variable of its root
    /// key spells that refused key, so the framework's provider supplies it until the name is excluded. The provider is a public
    /// type, so such a check can also name it.
    /// </summary>
    [Fact]
    public void A_per_provider_check_of_a_refused_key_passes_once_the_root_key_variable_is_excluded()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.AddUppercaseEnvironmentVariables(Source((RootKey, "base64-of-the-key-file")));
        var gameServer = builder.AddGameServer();
        IConfigurationRoot root = builder.Configuration;

        ProvidersSupplying(root, HierarchicalKey).ShouldHaveSingleItem().ShouldBeOfType<UppercaseEnvironmentVariablesProvider>();

        gameServer.ExcludeFromEnvironmentVariableMapping(RootKey);

        ProvidersSupplying(root, HierarchicalKey).ShouldBeEmpty();
    }

    /// <summary>A module that names its root keys (<see cref="IRootConfigurationKeysModule"/>) gets them excluded by <c>AddModule</c>.</summary>
    [Fact]
    public void Add_module_excludes_the_root_keys_a_module_names()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        var source = builder.Configuration.AddUppercaseEnvironmentVariables(Source((RootKey, "value"))).ShouldNotBeNull();

        builder.AddGameServer().AddModule(new RootKeysModule(RootKey));

        source.ExcludedNames.ShouldBe([RootKey]);
        builder.Configuration[HierarchicalKey].ShouldBeNull();
    }

    /// <summary>The replacement of an old name is excluded from the mapping: the old name is the one that binds, so it is not "ignored".</summary>
    [Fact]
    public void An_excluded_replacement_does_not_make_the_old_name_ignored()
    {
        var source = Source((OldPassword, SecretValue), ("COUCHBASE_PASSWORD", SecretValue));
        source.Exclude("COUCHBASE_PASSWORD");

        source.OldNameWarnings().ShouldBe([OldPasswordWarning]);
    }

    [Fact]
    public async Task Serve_mode_logs_one_startup_warning_per_old_name()
    {
        await using var host = await SampleTestHost.StartAsync(services: OldNames(OldPassword, "Gm__Oidc__ClientSecret", "COUCHBASE_USERNAME"));

        var warnings = host.LogEntries
            .Where(e => e.Category == GameServerApplicationExtensions.StartupLogCategory && e.Level == LogLevel.Warning)
            .Select(e => e.Message)
            .Where(message => message.StartsWith("[configuration] environment variable ", StringComparison.Ordinal))
            .ToList();

        warnings.Count.ShouldBe(2);
        warnings[0].ShouldBe(OldPasswordWarning);
        warnings[1].ShouldContain("Gm__Oidc__ClientSecret");
        warnings[1].ShouldContain("GM_OIDC_CLIENTSECRET");
    }

    [Fact]
    public async Task Check_config_mode_prints_the_warning_on_stderr_and_still_exits_0()
    {
        var app = SampleTestHost.BuildApp(testAuthentication: false, services: OldNames(OldPassword));
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await ConfigCheckRunner.RunAsync(app, output, error);

        code.ShouldBe(HostExitCodes.Ok, error.ToString());
        error.ToString().ReplaceLineEndings("\n").ShouldBe("warning: " + OldPasswordWarning + "\n");
        output.ToString().ShouldStartWith("Config check: OK (");
    }

    [Fact]
    public async Task Provision_mode_prints_the_warning_on_stderr()
    {
        await using var app = SampleTestHost.BuildApp(testAuthentication: false, services: OldNames(OldPassword));
        var error = new StringWriter();

        await ProvisioningRunner.ValidateAsync(app, error);

        error.ToString().ReplaceLineEndings("\n").Split('\n').ShouldContain("warning: " + OldPasswordWarning);
    }

    /// <summary>Replaces what <c>AddGameServer</c> computed from the process environment by the warnings of the given names.</summary>
    private static Action<IServiceCollection> OldNames(params string[] names) => services =>
    {
        services.RemoveAll<OldEnvironmentVariableWarnings>();
        services.AddSingleton(new OldEnvironmentVariableWarnings(EnvironmentVariableNames.OldNameWarnings(names)));
    };

    /// <summary>What <c>AddGameServer</c> registered: computed when read, from the source and its exclusions at that moment.</summary>
    private static IReadOnlyList<string> Warnings(IServiceCollection services) =>
        ((OldEnvironmentVariableWarnings)services.Single(d => d.ServiceType == typeof(OldEnvironmentVariableWarnings)).ImplementationFactory!(null!)).Lines;

    private static List<IConfigurationProvider> ProvidersSupplying(IConfigurationRoot configuration, string key) =>
        [.. configuration.Providers.Where(provider => provider.TryGet(key, out var value) && !string.IsNullOrWhiteSpace(value))];

    private sealed class RootKeysModule(params string[] keys) : GameServer.Modules.IGameModule, IRootConfigurationKeysModule
    {
        public IReadOnlyCollection<string> RootConfigurationKeys { get; } = keys;

        public GameServer.Modules.ModuleDescriptor Describe() => new() { Name = "rootkeys" };

        public void ConfigureServices(IServiceCollection services, GameServer.Modules.ModuleContext context)
        {
        }
    }

    private static int LastEnvironmentSource(IList<IConfigurationSource> sources)
    {
        var index = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is EnvironmentVariablesConfigurationSource)
            {
                index = i;
            }
        }

        index.ShouldBeGreaterThanOrEqualTo(0);
        return index;
    }
}
