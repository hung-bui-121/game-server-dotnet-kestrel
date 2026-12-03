using GameServer.Platform;
using GameServer.Platform.Couchbase;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Web.Hosting;

namespace GameServer.Hosting;

/// <summary>
/// Composition steps every game host repeats (slice 021 FR-020, FG-009), usable one by one in an explicit <c>Program.cs</c>;
/// <see cref="GameServerHost"/> calls them in the order of the framework's sample host.
/// </summary>
public static class GameServerHostingExtensions
{
    /// <summary>
    /// Registers the document store chosen by <c>GameServer:Store</c>: <see cref="StoreKind.Couchbase"/> with the <c>Couchbase</c>
    /// section (secrets from the environment, OPS-08; a value of the wrong type is a startup error), <see cref="StoreKind.File"/>
    /// with <c>FileStore:Folder</c> relative to the content root, <see cref="StoreKind.InMemory"/> otherwise. The InMemory and File
    /// stores are refused outside Development/Test at startup (FR-007); Couchbase settings are checked by its startup check.
    /// </summary>
    public static GameServerBuilder AddGameServerStore(this GameServerBuilder gameServer)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        var builder = gameServer.Host;
        switch (gameServer.Options.Store)
        {
            case StoreKind.Couchbase:
                builder.Services.AddCouchbaseDocumentStore(builder.Configuration.GetSettings<CouchbaseOptions>(CouchbaseOptions.SectionName));
                break;
            case StoreKind.File:
                builder.Services.AddFileDocumentStore(builder.Configuration, builder.Environment);
                break;
            default:
                builder.Services.AddInMemoryDocumentStore();
                break;
        }

        return gameServer;
    }

    /// <summary>
    /// Development tools, fail-closed (FG-010, FG-039): header test authentication only where
    /// <see cref="GameServerOptions.AllowsDevelopmentTools"/> (Development/Test), then <paramref name="devModules"/> (the Dev-profile,
    /// cheat modules) only where <see cref="GameServerOptions.AllowsDevProfile"/> (Development/Test, and Staging with
    /// <c>GameServer:Staging:AllowCheatModule</c>). Elsewhere it registers nothing, so a Production host never carries either.
    /// </summary>
    public static GameServerBuilder AddDevelopmentTools(this GameServerBuilder gameServer, Action<GameServerBuilder>? devModules = null)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        gameServer.AddTestAuthenticationWhereAllowed();
        return gameServer.AddDevModulesWhereAllowed(devModules);
    }

    /// <summary>
    /// The first half of <see cref="AddDevelopmentTools"/>: test authentication, Development/Test only (SEC-16). Public for explicit
    /// compositions that register the modules in between (as <see cref="GameServerHost"/>: test authentication before the modules).
    /// </summary>
    public static GameServerBuilder AddTestAuthenticationWhereAllowed(this GameServerBuilder gameServer)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        if (gameServer.Options.AllowsDevelopmentTools)
        {
            gameServer.UseTestAuthentication();
        }

        return gameServer;
    }

    /// <summary>
    /// The second half of <see cref="AddDevelopmentTools"/>: <paramref name="devModules"/> (cheat modules) only where
    /// <see cref="GameServerOptions.AllowsDevProfile"/>. Public so a host with its own test-authentication rule (or none) still uses
    /// the framework's fail-closed Dev-profile gate instead of a hand-written condition (review m6).
    /// </summary>
    public static GameServerBuilder AddDevModulesWhereAllowed(this GameServerBuilder gameServer, Action<GameServerBuilder>? devModules)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        if (devModules is not null && gameServer.Options.AllowsDevProfile)
        {
            devModules(gameServer);
        }

        return gameServer;
    }
}
