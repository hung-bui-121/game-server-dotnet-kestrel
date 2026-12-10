using System.Net;
using GameServer.Errors;
using GameServer.Modules.Iap;
using GameServer.Platform.Testing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// <c>Iap:VerifyPerPlayerPerMinute</c>: the purchase route counts a player's receipt verifications before the store is called, so one
/// player cannot spend the deployment's store API quota. The real Google verifier runs on a stubbed Play API that counts its calls.
/// The limit is served in 30-second windows of half of it (rounded up), so <c>retry_after_ms</c> never exceeds the 30 s the released
/// SDK waits by itself (review r2 I2), and only a store whose verification calls out is counted.
/// </summary>
public sealed class IapVerifyRateLimitTests
{
    private const int DefaultLimit = 30;
    private const string LimitKey = "Iap:VerifyPerPlayerPerMinute";

    /// <summary>The Unity SDK's default <c>MaxRetryAfter</c>: a longer delay makes the SDK throw instead of waiting.</summary>
    private const int MaxRetryAfterMs = 30_000;

    [Fact]
    public async Task Half_the_limit_is_served_per_30_second_window_and_a_purchase_above_it_is_rate_limited_before_the_store_is_called()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        await using var host = await RealAsync(key, stub);
        var (player, _) = await host.NewPlayerAsync();
        var (other, _) = await host.NewPlayerAsync();
        for (var index = 0; index < DefaultLimit / 2; index++)
        {
            (await PurchaseAsync(player, $"tok-limit-{index}")).StatusCode.ShouldBe(HttpStatusCode.OK, $"purchase {index + 1} is within the window's budget");
        }

        stub.PurchaseCalls.ShouldBe(DefaultLimit / 2);

        var limited = await PurchaseAsync(player, "tok-limit-over");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var error = await limited.ReadErrorAsync();
        error.Code.ShouldBe("RATE_LIMITED");
        error.RetryAfterMs.ShouldBeInRange(1, MaxRetryAfterMs, "the released SDK waits by itself only up to MaxRetryAfter (30 s)");
        stub.PurchaseCalls.ShouldBe(DefaultLimit / 2, "the store is not called for a request over the budget");
        (await PurchaseAsync(other, "tok-limit-other")).StatusCode.ShouldBe(HttpStatusCode.OK, "the budget is per player");

        host.Clock.Advance(TimeSpan.FromMilliseconds(error.RetryAfterMs));
        for (var index = DefaultLimit / 2; index < DefaultLimit; index++)
        {
            (await PurchaseAsync(player, $"tok-limit-{index}")).StatusCode.ShouldBe(HttpStatusCode.OK, $"purchase {index + 1} is in the next window");
        }

        (await PurchaseAsync(player, "tok-limit-over-2")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, "the limit of a minute is used up");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    public async Task A_window_serves_half_the_limit_rounded_up_and_never_less_than_one(int limit, int perWindow)
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        await using var host = await RealAsync(key, stub, limit);
        var (player, _) = await host.NewPlayerAsync();
        for (var index = 0; index < perWindow; index++)
        {
            (await PurchaseAsync(player, $"tok-half-{index}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var limited = await PurchaseAsync(player, "tok-half-over");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await limited.ReadErrorAsync()).RetryAfterMs.ShouldBeInRange(1, MaxRetryAfterMs);
        stub.PurchaseCalls.ShouldBe(perWindow);
    }

    /// <summary>
    /// Apple verification is a local signature check (no store call, no quota): a restore of many App Store purchases is never refused.
    /// The payloads here are not signed transactions, so each answers the invalid-receipt code after the local check.
    /// </summary>
    [Fact]
    public async Task Apple_purchases_above_the_limit_are_not_rate_limited()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();
        await using var host = await RealAsync(key, stub, limit: 1);
        var (player, _) = await host.NewPlayerAsync();

        for (var index = 0; index < 5; index++)
        {
            var response = await player.PostAsync(
                IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "apple", ProductId = "gems_100", ReceiptPayload = $"not-a-jws-{index}" });
            response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests, $"apple purchase {index + 1} calls no store");
        }

        (await PurchaseAsync(player, "tok-after-apple")).StatusCode.ShouldBe(HttpStatusCode.OK, "the apple purchases used none of the google budget");
        stub.PurchaseCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_request_id_whose_purchase_already_committed_is_not_counted_against_the_limit()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();

        // 4 per minute = 2 per window.
        await using var host = await RealAsync(key, stub, limit: 4);
        var (player, _) = await host.NewPlayerAsync();
        const string requestId = "00000000-0000-4000-8000-0000000000b1";
        var first = await player.IapAsync("google", "gems_100", "tok-replay-1", requestId);
        for (var index = 0; index < 5; index++)
        {
            var replay = await player.IapAsync("google", "gems_100", "tok-replay-1", requestId);
            replay.Replayed.ShouldBeTrue();
            replay.Result.ShouldBe(first.Result);
        }

        (await PurchaseAsync(player, "tok-replay-2")).StatusCode.ShouldBe(HttpStatusCode.OK, "the replays used none of the window's budget of 2");
        stub.PurchaseCalls.ShouldBe(2);

        var limited = await PurchaseAsync(player, "tok-replay-3");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await limited.ReadErrorAsync()).Code.ShouldBe("RATE_LIMITED");
        stub.PurchaseCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Fake_verifiers_are_not_rate_limited()
    {
        await using var host = await SampleTestHost.StartAsync(modules: GoogleServiceAccountTests.Game(), settings: s => s[LimitKey] = "1");
        var (player, _) = await host.NewPlayerAsync();

        for (var index = 0; index < 3; index++)
        {
            (await player.IapAsync("google", "gems_100", $"valid:fake-limit-{index}")).Code.ShouldBe("OK");
        }
    }

    /// <summary>
    /// Review r3 I-1: a game sells through its own command route, whose <c>toDomainAsync</c> calls
    /// <see cref="IapVerification.VerifyAsync(IStoreReceiptVerifiers, string, string, string, CancellationToken)"/> with the module's
    /// registry and names no player. The limit is enforced inside the helper, on the budget the framework's route uses.
    /// </summary>
    [Fact]
    public async Task A_game_route_that_verifies_with_the_helper_is_rate_limited_on_the_same_budget()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();

        // 4 per minute = 2 per window.
        await using var host = await RealWithGameRouteAsync(key, stub, limit: 4);
        var (player, _) = await host.NewPlayerAsync();
        var (other, _) = await host.NewPlayerAsync();
        const string requestId = "00000000-0000-4000-8000-0000000000c1";
        (await ProbeAsync(player, "tok-game-1", requestId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        for (var index = 0; index < 3; index++)
        {
            var replay = await player.CommandAsync(StoreVerifierChoiceTests.VerifyProbeModule.Template, Request("tok-game-1"), requestId);
            replay.Replayed.ShouldBeTrue("a committed request id is replayed before the game's mapper runs");
        }

        (await ProbeAsync(player, "tok-game-2")).StatusCode.ShouldBe(HttpStatusCode.OK, "the replays used none of the window's budget of 2");
        stub.PurchaseCalls.ShouldBe(2);

        var limited = await ProbeAsync(player, "tok-game-3");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var error = await limited.ReadErrorAsync();
        error.Code.ShouldBe("RATE_LIMITED");
        error.RetryAfterMs.ShouldBeInRange(1, MaxRetryAfterMs);
        stub.PurchaseCalls.ShouldBe(2, "the store is not called for a request over the budget");
        (await PurchaseAsync(player, "tok-game-4")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, "the framework's route spends the same budget");
        (await ProbeAsync(other, "tok-game-other")).StatusCode.ShouldBe(HttpStatusCode.OK, "the budget is per player");
    }

    /// <summary>The framework's route enters the limit once per purchase (inside the helper only), not twice.</summary>
    [Fact]
    public async Task A_purchase_on_the_framework_route_is_counted_once()
    {
        using var key = new ServiceAccountKeyFile();
        var stub = new GooglePlayStub();

        // 4 per minute = 2 per window: counted twice, the second purchase would be refused.
        await using var host = await RealAsync(key, stub, limit: 4);
        var (player, _) = await host.NewPlayerAsync();

        (await PurchaseAsync(player, "tok-once-1")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PurchaseAsync(player, "tok-once-2")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PurchaseAsync(player, "tok-once-3")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        stub.PurchaseCalls.ShouldBe(2);
    }

    /// <summary>
    /// Review r3 m-2: a clock stepped backwards leaves the window's start in the future, so the rest of the window is longer than the
    /// window. <c>retry_after_ms</c> stays within what the released SDK waits for.
    /// </summary>
    [Fact]
    public void A_clock_stepped_backwards_never_gives_a_retry_after_above_the_window()
    {
        var clock = new FakeClock();
        var limiter = new IapVerifyLimiter(clock, Options.Create(new IapOptions { VerifyPerPlayerPerMinute = 1 }), new HttpContextAccessor());
        limiter.Enter("player-1");

        clock.Set(clock.UtcNow - TimeSpan.FromMinutes(10));
        var refused = Should.Throw<GameServerException>(() => limiter.Enter("player-1"));

        refused.Code.ShouldBe(CoreErrorCodes.RateLimited);
        refused.RetryAfterMs.ShouldBe(MaxRetryAfterMs);
    }

    [Fact]
    public void A_refusal_at_the_end_of_the_window_gives_a_retry_after_of_at_least_one_second()
    {
        var clock = new FakeClock();
        var limiter = new IapVerifyLimiter(clock, Options.Create(new IapOptions { VerifyPerPlayerPerMinute = 1 }), new HttpContextAccessor());
        limiter.Enter("player-1");

        clock.Set(clock.UtcNow + TimeSpan.FromMilliseconds(29_999));
        var refused = Should.Throw<GameServerException>(() => limiter.Enter("player-1"));

        refused.RetryAfterMs.ShouldBe(1000);
    }

    /// <summary>The helper called outside a player's request (no <see cref="HttpContext"/>) counts nothing.</summary>
    [Fact]
    public void Without_a_request_nothing_is_counted()
    {
        var limiter = new IapVerifyLimiter(new FakeClock(), Options.Create(new IapOptions { VerifyPerPlayerPerMinute = 1 }), new HttpContextAccessor());

        for (var index = 0; index < 3; index++)
        {
            Should.NotThrow(limiter.Enter);
        }
    }

    private static Task<TestHost> RealAsync(ServiceAccountKeyFile key, GooglePlayStub stub, int? limit = null) =>
        GoogleServiceAccountTests.RealVerifiersAsync(s => Settings(s, key, limit), stub);

    /// <summary>The real-verifier host with a game route that verifies by itself (<see cref="StoreVerifierChoiceTests.VerifyProbeModule"/>).</summary>
    private static Task<TestHost> RealWithGameRouteAsync(ServiceAccountKeyFile key, GooglePlayStub stub, int limit) =>
        SampleTestHost.StartAsync(
            modules: builder =>
            {
                GoogleServiceAccountTests.Game()(builder);
                builder.AddModule<StoreVerifierChoiceTests.VerifyProbeModule>();
            },
            settings: s =>
            {
                GoogleServiceAccountTests.RealVerifierSettings(s);
                Settings(s, key, limit);
            },
            services: services => services.AddHttpClient(GooglePlayReceiptVerifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub));

    private static void Settings(Dictionary<string, string?> settings, ServiceAccountKeyFile key, int? limit)
    {
        GoogleServiceAccountTests.Set(settings, GoogleServiceAccountTests.Google(key, "json"));
        if (limit is { } value)
        {
            settings[LimitKey] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static IapWire.IapPurchaseRequest Request(string token) => new() { Store = "google", ProductId = "gems_100", ReceiptPayload = token };

    private static Task<HttpResponseMessage> ProbeAsync(GamePlayer player, string token, string? requestId = null) =>
        player.PostAsync(StoreVerifierChoiceTests.VerifyProbeModule.Template, Request(token), requestId);

    private static Task<HttpResponseMessage> PurchaseAsync(GamePlayer player, string token) =>
        player.PostAsync(IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = "gems_100", ReceiptPayload = token });
}
