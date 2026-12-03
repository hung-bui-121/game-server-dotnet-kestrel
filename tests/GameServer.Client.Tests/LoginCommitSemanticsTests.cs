extern alias sdk;

using System.Reflection;
using System.Text.RegularExpressions;
using ErrorCode = GameServer.Errors.ErrorCode;
using CoreErrorCodes = GameServer.Errors.CoreErrorCodes;
using ErrorCodeSet = GameServer.Errors.ErrorCodeSet;
using GameServer.Modules.Economy;
using GameServer.Modules.Gm;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using sdk::GameServer.Client;
using Shouldly;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 022 T022..T025 (FG-034, FR-011..FR-014, SC-002): per-code commit meaning in the SDK (<c>IsDefinitelyNotCommitted</c>,
/// allow-list), a guard that every server code is classified, XML doc on every <c>ErrorCodes</c> constant, and the guest-only
/// retry of 409 <c>CONCURRENT_UPDATE</c>.
/// </summary>
public sealed class LoginCommitSemanticsTests : IAsyncLifetime
{
    /// <summary>FR-012 allow-list, plus the two HTTP 200 core rejections (classified for the guard).</summary>
    private static readonly string[] NotCommitted =
    [
        "BAD_REQUEST", "UNAUTHENTICATED", "FORBIDDEN", "NOT_FOUND", "METHOD_NOT_ALLOWED", "PAYLOAD_TOO_LARGE", "UNSUPPORTED_MEDIA_TYPE",
        "RATE_LIMITED", "MAINTENANCE", "UPDATE_REQUIRED", "IDEMPOTENCY_PAYLOAD_MISMATCH", "CONCURRENT_UPDATE", "ACCOUNT_SUSPENDED",
        "ACCOUNT_DELETED", "SESSION_REPLACED", "IDENTITY_CONFLICT", "SWITCH_ACCOUNT", "CSRF_FAILED", "IDENTITY_PROOF_INVALID",
        "PROVIDER_UNAVAILABLE", "AGGREGATE_VERSION_AHEAD", "AGGREGATE_UNREADABLE", "STORE_UNAVAILABLE",
        "COMMAND_OUTPUT_TOO_LARGE", "AGGREGATE_TOO_LARGE",
    ];

    private static readonly string[] Unknown =
    [
        "OK", "COMMIT_UNKNOWN_RETRY", "INTERNAL", "REQUEST_TIMEOUT", "NETWORK_ERROR", "INVALID_RESPONSE", "A_CODE_FROM_A_NEWER_SERVER", "",
    ];

    private SdkHarness _harness = null!;

    public async ValueTask InitializeAsync() => _harness = await SdkHarness.StartAsync();

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    public static TheoryData<string> NotCommittedCodes() => [.. NotCommitted];

    public static TheoryData<string> UnknownCodes() => [.. Unknown];

    [Theory]
    [MemberData(nameof(NotCommittedCodes))]
    public void An_allow_listed_code_is_definitely_not_committed(string code)
    {
        ErrorCodes.IsDefinitelyNotCommitted(code).ShouldBeTrue();
        Error(code).IsDefinitelyNotCommitted.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(UnknownCodes))]
    public void Any_other_code_is_unknown(string code)
    {
        ErrorCodes.IsDefinitelyNotCommitted(code).ShouldBeFalse();
        Error(code).IsDefinitelyNotCommitted.ShouldBeFalse();
    }

    [Fact]
    public void The_allow_list_is_exactly_the_specified_one() =>
        ErrorCodes.NotCommittedCodes.Order(StringComparer.Ordinal).ShouldBe(NotCommitted.Order(StringComparer.Ordinal));

    /// <summary>T024: every core code and every non-200 code of the framework modules is in one of the two SDK lists.</summary>
    [Fact]
    public void Every_server_code_is_classified_by_the_sdk() => Unclassified(ServerCodes()).ShouldBeEmpty();

    [Fact]
    public void A_new_server_code_fails_the_guard_with_its_name()
    {
        var added = new ErrorCode(998, "SOME_NEW_CODE", 503, true, "new");

        Unclassified([.. ServerCodes(), added]).ShouldBe(["SOME_NEW_CODE (998, HTTP 503): add it to ErrorCodes.NotCommitted or ErrorCodes.MayHaveCommitted"]);
    }

    [Fact]
    public void The_two_lists_do_not_overlap() => ErrorCodes.NotCommittedCodes.Intersect(ErrorCodes.MayHaveCommitted).ShouldBeEmpty();

    /// <summary>T022: every constant is a server catalog name (or a client-side code) and has an XML summary.</summary>
    [Fact]
    public void Every_constant_names_a_server_code_and_is_documented()
    {
        var server = ServerCodes(includeBusiness: true).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var constants = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);
        constants.Values.Where(v => !server.Contains(v) && v is not (ErrorCodes.NetworkError or ErrorCodes.InvalidResponse)).ShouldBeEmpty();
        constants.Keys.ShouldContain("Internal");

        var source = File.ReadAllText(SdkSource("GameServerError.cs"));
        var undocumented = constants.Keys.Where(name => !DocumentedConstant(name).IsMatch(source)).ToArray();
        undocumented.ShouldBeEmpty();
    }

    // ---- T025: guest login retries 409, provider login and unknown outcomes do not ----

    [Fact]
    public async Task A_guest_login_answered_409_is_retried_with_the_same_bytes_and_a_first_login_stays_new()
    {
        var (client, transport, delay) = _harness.NewClient();
        var conflicts = 0;
        transport.Before = (request, _) => IsLogin(request) && conflicts++ == 0 ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 200) : null;
        var (localId, secret) = SdkHarness.NewDevice();

        var login = await client.LoginGuestAsync(localId, secret);

        login.IsNewPlayer.ShouldBeTrue();
        var sent = transport.RequestsTo(GameServerClient.LoginRoute).ToArray();
        sent.Length.ShouldBe(2);
        sent[1].Body.ShouldBe(sent[0].Body);
        sent[1].Headers[GameServerClient.RequestIdHeader].ShouldBe(sent[0].Headers[GameServerClient.RequestIdHeader]);
        delay.Delays.ShouldHaveSingleItem().ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
    }

    /// <summary>Review r1 m3: at most two 409 retries per call (each attempt counts against the per-device login rate limit).</summary>
    [Fact]
    public async Task A_guest_login_answered_409_on_every_attempt_throws_after_two_retries()
    {
        var (client, transport, _) = _harness.NewClient();
        transport.Before = (request, _) => IsLogin(request) ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 200) : null;
        var (localId, secret) = SdkHarness.NewDevice();

        var ex = await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret));

        ex.Error.Code.ShouldBe(ErrorCodes.ConcurrentUpdate);
        ex.Error.IsDefinitelyNotCommitted.ShouldBeTrue();
        new GameServerClientOptions(new Uri("http://x/"), "1", "p", "b").MaxRetries.ShouldBeGreaterThan(GameServerClient.MaxLoginConflictRetries);
        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBe(GameServerClient.MaxLoginConflictRetries + 1);
        client.HasSession.ShouldBeFalse();
    }

    /// <summary>Review r1 m3: the 409 cap is separate from the RATE_LIMITED retries; both stay within MaxRetries.</summary>
    [Fact]
    public async Task Rate_limited_retries_do_not_use_up_the_409_cap()
    {
        var (client, transport, _) = _harness.NewClient();
        var logins = 0;
        transport.Before = (request, _) => !IsLogin(request) ? null : logins++ switch
        {
            0 or 1 => ScriptedTransport.Error(429, ErrorCodes.RateLimited, true, 10),
            2 or 3 => ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 10),
            _ => null,
        };
        var (localId, secret) = SdkHarness.NewDevice();

        var login = await client.LoginGuestAsync(localId, secret);

        login.IsNewPlayer.ShouldBeTrue();
        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBe(5);
    }

    [Fact]
    public async Task A_409_whose_retry_after_is_over_the_limit_is_thrown_at_once()
    {
        var (client, transport, _) = _harness.NewClient();
        transport.Before = (request, _) => IsLogin(request) ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 60_000) : null;
        var (localId, secret) = SdkHarness.NewDevice();

        (await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret))).Error.Code.ShouldBe(ErrorCodes.ConcurrentUpdate);

        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(503, ErrorCodes.CommitUnknownRetry, true)]
    [InlineData(500, ErrorCodes.Internal, false)]
    [InlineData(503, ErrorCodes.RequestTimeout, true)]
    public async Task A_guest_login_that_may_have_committed_is_never_retried(int status, string code, bool retryable)
    {
        var (client, transport, delay) = _harness.NewClient();
        transport.Before = (request, _) => IsLogin(request) ? ScriptedTransport.Error(status, code, retryable, 100) : null;
        var (localId, secret) = SdkHarness.NewDevice();

        var ex = await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret));

        ex.Error.Code.ShouldBe(code);
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBe(1);
        delay.Delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_lost_guest_login_is_never_retried()
    {
        var (client, transport, _) = _harness.NewClient();
        transport.After = (request, _, response) => IsLogin(request) ? throw new TransportException("lost") : response;
        var (localId, secret) = SdkHarness.NewDevice();

        var ex = await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret));

        ex.Error.Code.ShouldBe(ErrorCodes.NetworkError);
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBe(1);
    }

    [Fact]
    public async Task A_provider_login_answered_409_is_thrown_at_once()
    {
        var (client, transport, delay) = _harness.NewClient();
        transport.Before = (request, _) =>
            request.Url.AbsolutePath.TrimStart('/') == GameServerClient.ProviderLoginRoute ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 200) : null;
        var credential = new sdk::GameServer.Modules.Identity.Protocol.V1.ProviderCredential
        {
            PlayGames = new sdk::GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential { ServerAuthCode = "fake:g" + Guid.NewGuid().ToString("N")[..12] },
        };

        var ex = await Should.ThrowAsync<GameServerException>(() => client.LoginWithProviderAsync(credential));

        ex.Error.Code.ShouldBe(ErrorCodes.ConcurrentUpdate);
        transport.RequestsTo(GameServerClient.ProviderLoginRoute).Count().ShouldBe(1);
        delay.Delays.ShouldBeEmpty();
    }

    private static GameServerError Error(string code) =>
        new(code, 1, 500, code, false, 0, null, new Dictionary<string, string>());

    private static bool IsLogin(TransportRequest request) => request.Url.AbsolutePath.TrimStart('/') == GameServerClient.LoginRoute;

    /// <summary>
    /// Core codes (all) and the non-200 codes of every other framework code set; with <paramref name="includeBusiness"/> every code.
    /// The sets are discovered (review r1 m8): every public static <c>ErrorCodeSet All</c> of a <c>GameServer.*</c> assembly.
    /// </summary>
    private static List<ErrorCode> ServerCodes(bool includeBusiness = false)
    {
        var codes = new List<ErrorCode>();
        foreach (var (owner, set) in FrameworkCodeSets())
        {
            codes.AddRange(set.Codes.Where(c => includeBusiness || owner == typeof(CoreErrorCodes) || c.HttpStatus != 200));
        }

        return codes;
    }

    /// <summary>
    /// Every <c>public static ErrorCodeSet All</c> declared in a <c>GameServer.*</c> framework assembly next to the tests (not <c>*.Tests</c>,
    /// not <c>GameServer.Tests.Shared</c>).
    /// </summary>
    private static List<(Type Owner, ErrorCodeSet Set)> FrameworkCodeSets()
    {
        var sets = new List<(Type, ErrorCodeSet)>();
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "GameServer.*.dll").Order(StringComparer.Ordinal))
        {
            // Framework assemblies only: test assemblies and the shared test sources may declare probe code sets (review r2 m3).
            var name = AssemblyName.GetAssemblyName(file);
            if (name.Name!.EndsWith(".Tests", StringComparison.Ordinal) || name.Name == "GameServer.Tests.Shared")
            {
                continue;
            }

            var assembly = Assembly.Load(name);
            foreach (var type in assembly.GetExportedTypes())
            {
                if (type.GetProperty("All", BindingFlags.Public | BindingFlags.Static) is { } all && all.PropertyType == typeof(ErrorCodeSet))
                {
                    sets.Add((type, (ErrorCodeSet)all.GetValue(null)!));
                }
            }
        }

        return sets;
    }

    /// <summary>The discovery cannot go vacuous: the framework's known sets are all found (a new one is guarded without listing it).</summary>
    [Fact]
    public void The_guard_discovers_every_framework_code_set()
    {
        var owners = FrameworkCodeSets().Select(s => s.Owner).ToList();

        foreach (var expected in new[] { typeof(CoreErrorCodes), typeof(IdentityErrors), typeof(IapErrors), typeof(EconomyErrors), typeof(GmErrorCodes) })
        {
            owners.ShouldContain(expected);
        }
    }

    private static string[] Unclassified(IEnumerable<ErrorCode> codes) =>
        [.. codes
            .Where(c => !ErrorCodes.NotCommittedCodes.Contains(c.Name) && !ErrorCodes.MayHaveCommitted.Contains(c.Name, StringComparer.Ordinal))
            .Select(c => $"{c.Name} ({c.Number}, HTTP {c.HttpStatus}): add it to ErrorCodes.NotCommitted or ErrorCodes.MayHaveCommitted")];

    /// <summary>A constant declaration whose previous line ends an XML summary.</summary>
    private static Regex DocumentedConstant(string name) =>
        new($@"</summary>\r?\n\s*public const string {name} = ", RegexOptions.CultureInvariant);

    private static string SdkSource(string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "sdk", "unity", "com.gameserver.client", "Runtime", "Core", file);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException($"SDK source {file} not found above {AppContext.BaseDirectory}.");
    }
}
