using System.Security.Cryptography;
using GameServer.Platform.Web.Security;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using ScopeNotFoundException = Couchbase.Core.Exceptions.ScopeNotFoundException;

namespace GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;

/// <summary>
/// A throw-away scope <c>g_prov&lt;8 hex&gt;</c> provisioned once by the real sample host binary (<c>--provision</c>, Beta flavor,
/// admin credential), shared by the provisioning and flavor readiness tests (T042, T043). <see cref="FirstRun"/> is the run on
/// the empty scope. Tests that change the scope restore it. The scope and the data-only user are removed at the end, also
/// after a failure.
/// </summary>
/// <remarks>
/// Every serving host on the scope shares its Data Protection key ring (<c>dataprotection/keyring</c>), whatever its flavor, so
/// they all get the same master key (<see cref="ServingHostSettings"/>, <see cref="StagingHostSettings"/>), as the hosts of one
/// deployment do. With a master key per host, the first host to write the ring decided which later hosts could decrypt it,
/// and the outcome followed the random test order.
/// </remarks>
public sealed class ProvisionedSampleScope : IAsyncLifetime
{
    private const int MasterKeyBytes = 32;

    private readonly string _masterKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(MasterKeyBytes));
    private CouchbaseConnection? _admin;
    private DataOnlyUser? _dataOnly;

    public string GameId { get; } = "prov" + Guid.NewGuid().ToString("N")[..8];

    public string ScopeName => CouchbaseOptions.ScopeName(GameId);

    /// <summary>The first provisioning run, on the empty scope.</summary>
    internal HostRun FirstRun { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        if (!IntegrationCluster.Available)
        {
            return;
        }

        _admin = new CouchbaseConnection(IntegrationCluster.AdminOptions(), new GameServerOptions { GameId = GameId }, NullLoggerFactory.Instance);
        FirstRun = await ProvisionAsync(IntegrationCluster.AdminUser, IntegrationCluster.AdminPassword);
    }

    /// <summary>Skips the calling test when no Couchbase is configured.</summary>
    public static void RequireCouchbase() => Assert.SkipUnless(IntegrationCluster.Available, IntegrationCluster.SkipReason);

    /// <summary>Settings of a sample host on this scope.</summary>
    internal Dictionary<string, string?> HostSettings(string username, string password) => IntegrationCluster.HostSettings(GameId, username, password);

    /// <summary><see cref="HostSettings"/> plus the scope's Data Protection master key: for any host that serves on this scope.</summary>
    internal Dictionary<string, string?> ServingHostSettings(string username, string password)
    {
        var settings = HostSettings(username, password);
        settings[DataProtectionSettings.SectionName + ":" + nameof(DataProtectionSettings.MasterKey)] = _masterKey;
        return settings;
    }

    /// <summary>
    /// <see cref="ServingHostSettings"/> plus fresh <see cref="StagingSecrets"/> for a Staging or Production host; the scope's master
    /// key replaces the generated one.
    /// </summary>
    internal Dictionary<string, string?> StagingHostSettings(string username, string password)
    {
        var settings = ServingHostSettings(username, password);
        foreach (var (key, value) in StagingSecrets.Create())
        {
            settings.TryAdd(key, value);
        }

        return settings;
    }

    /// <summary><c>SampleHost --provision</c> on this scope (Beta flavor by default: no SSO, IAP, pepper or master key needed).</summary>
    internal Task<HostRun> ProvisionAsync(string username, string password, string flavor = "Beta") =>
        SampleHostProcess.RunAsync(flavor, HostSettings(username, password), ["--provision"]);

    internal Task<HostRun> ProvisionAsAdminAsync() => ProvisionAsync(IntegrationCluster.AdminUser, IntegrationCluster.AdminPassword);

    /// <summary>One data-only user for the whole run (creating users is slow to propagate).</summary>
    internal async Task<DataOnlyUser> DataOnlyUserAsync() => _dataOnly ??= await DataOnlyUser.CreateAsync(GameId);

    /// <summary>
    /// Drops <paramref name="collection"/> and waits until the data service no longer serves it: the cluster manager accepts a drop
    /// before the data service applies the new manifest (2-8 s measured on a local EE 7.6.13 node), and a host started in between
    /// still finds the collection with its key-value probe.
    /// </summary>
    public async Task DropCollectionAsync(string collection)
    {
        var cluster = await _admin!.GetClusterAsync();
        var bucket = await cluster.BucketAsync(IntegrationCluster.Bucket);
        await bucket.Collections.DropCollectionAsync(ScopeName, collection);
        await WaitForCollectionAsync(collection, exists: false);
    }

    /// <summary>Creates a collection the deployment does not declare (a leftover of an earlier version), and waits until it is served.</summary>
    public async Task CreateCollectionAsync(string collection)
    {
        var cluster = await _admin!.GetClusterAsync();
        var bucket = await cluster.BucketAsync(IntegrationCluster.Bucket);
        await bucket.Collections.CreateCollectionAsync(ScopeName, collection, new global::Couchbase.Management.Collections.CreateCollectionSettings());
        await WaitForCollectionAsync(collection, exists: true);
    }

    private async Task WaitForCollectionAsync(string collection, bool exists)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (await CollectionExistsAsync(collection) != exists)
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Collection '{collection}' of scope '{ScopeName}' still {(exists ? "missing" : "served")} after 30 s.");
            }

            await Task.Delay(250);
        }
    }

    public async Task<bool> CollectionExistsAsync(string collection) =>
        await CouchbaseCollectionProbe.ExistsAsync(await _admin!.GetCollectionAsync(collection), CancellationToken.None);

    /// <summary>Index name → state of every index in the scope (<c>system:indexes</c>, admin credential).</summary>
    public async Task<Dictionary<string, string>> IndexStatesAsync()
    {
        var cluster = await _admin!.GetClusterAsync();
        var result = await cluster.QueryAsync<IndexState>(
            "SELECT name, state FROM system:indexes WHERE bucket_id = $bucket AND scope_id = $scope",
            new global::Couchbase.Query.QueryOptions().Parameter("bucket", IntegrationCluster.Bucket).Parameter("scope", ScopeName));
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var row in result.Rows)
        {
            states[row.Name] = row.State;
        }

        return states;
    }

    public async ValueTask DisposeAsync()
    {
        if (_admin is null)
        {
            return;
        }

        try
        {
            if (_dataOnly is not null)
            {
                await _dataOnly.DisposeAsync();
            }

            var cluster = await _admin.GetClusterAsync();
            var bucket = await cluster.BucketAsync(IntegrationCluster.Bucket);
            await bucket.Collections.DropScopeAsync(ScopeName);
        }
        catch (ScopeNotFoundException)
        {
            // The first run failed before it created the scope.
        }
        finally
        {
            await _admin.DisposeAsync();
        }
    }

    private sealed record IndexState(string Name, string State);
}

/// <summary>The provisioning (T042) and flavor readiness (T043) tests share one provisioned scope and run one after another.</summary>
[CollectionDefinition(Name)]
public sealed class SampleScopeCollection : ICollectionFixture<ProvisionedSampleScope>
{
    public const string Name = "Provisioned sample scope";
}
