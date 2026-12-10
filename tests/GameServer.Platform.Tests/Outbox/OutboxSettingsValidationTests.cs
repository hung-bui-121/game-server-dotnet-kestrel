using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// Every <c>GameServer:Outbox</c> value outside its documented range is one startup line (OPS-05), and the finish queue's
/// capacity, when unset, follows the store.
/// </summary>
public sealed class OutboxSettingsValidationTests
{
    public static TheoryData<string, int, string> OutOfRange() => new()
    {
        { "SweepIntervalSeconds", 0, "[deployment] GameServer:Outbox:SweepIntervalSeconds is 0; allowed 1..3600 (OPS-05)." },
        { "SweepIntervalSeconds", 3601, "[deployment] GameServer:Outbox:SweepIntervalSeconds is 3601; allowed 1..3600 (OPS-05)." },
        { "MinAgeSeconds", -1, "[deployment] GameServer:Outbox:MinAgeSeconds is -1; allowed 0..3600 (OPS-05)." },
        { "MinAgeSeconds", 3601, "[deployment] GameServer:Outbox:MinAgeSeconds is 3601; allowed 0..3600 (OPS-05)." },
        { "BatchSize", 0, "[deployment] GameServer:Outbox:BatchSize is 0; allowed 1..1000 (OPS-05)." },
        { "BatchSize", 1001, "[deployment] GameServer:Outbox:BatchSize is 1001; allowed 1..1000 (OPS-05)." },
        { "SweepBudgetSeconds", 0, "[deployment] GameServer:Outbox:SweepBudgetSeconds is 0; allowed 1..600 (OPS-05)." },
        { "SweepBudgetSeconds", 601, "[deployment] GameServer:Outbox:SweepBudgetSeconds is 601; allowed 1..600 (OPS-05)." },
        { "MaxRelayAttempts", 0, "[deployment] GameServer:Outbox:MaxRelayAttempts is 0; allowed 1..100 (OPS-05)." },
        { "MaxRelayAttempts", 101, "[deployment] GameServer:Outbox:MaxRelayAttempts is 101; allowed 1..100 (OPS-05)." },
        { "RetryDelaySeconds", 0, "[deployment] GameServer:Outbox:RetryDelaySeconds is 0; allowed 1..3600 (OPS-05)." },
        { "RetryDelaySeconds", 3601, "[deployment] GameServer:Outbox:RetryDelaySeconds is 3601; allowed 1..3600 (OPS-05)." },

        // The lower bound of the cap is the first delay (default 30).
        { "MaxRetryDelaySeconds", 29, "[deployment] GameServer:Outbox:MaxRetryDelaySeconds is 29; allowed 30..86400 (OPS-05)." },
        { "MaxRetryDelaySeconds", 86401, "[deployment] GameServer:Outbox:MaxRetryDelaySeconds is 86401; allowed 30..86400 (OPS-05)." },
        { "FinishQueueCapacity", -1, "[deployment] GameServer:Outbox:FinishQueueCapacity is -1; allowed 0..65536 (OPS-05)." },
        { "FinishQueueCapacity", 65537, "[deployment] GameServer:Outbox:FinishQueueCapacity is 65537; allowed 0..65536 (OPS-05)." },
    };

    public static TheoryData<string, int> AtTheBounds() => new()
    {
        { "SweepIntervalSeconds", 1 },
        { "SweepIntervalSeconds", 3600 },
        { "MinAgeSeconds", 0 },
        { "MinAgeSeconds", 3600 },
        { "BatchSize", 1 },
        { "BatchSize", 1000 },
        { "SweepBudgetSeconds", 1 },
        { "SweepBudgetSeconds", 600 },
        { "MaxRelayAttempts", 1 },
        { "MaxRelayAttempts", 100 },
        { "MaxRetryDelaySeconds", 30 },
        { "MaxRetryDelaySeconds", 86400 },
        { "FinishQueueCapacity", 0 },
        { "FinishQueueCapacity", 65536 },
    };

    [Fact]
    public void The_defaults_are_valid()
    {
        new OutboxSettings().Validate().ShouldBeEmpty();
        new GameServerOptions().ValidateBackgroundWork().ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(OutOfRange))]
    public void A_value_one_past_its_bound_is_one_line(string setting, int value, string line)
    {
        With(setting, value).Validate().ShouldBe([line]);
    }

    [Theory]
    [MemberData(nameof(AtTheBounds))]
    public void A_value_at_its_bound_is_valid(string setting, int value)
    {
        With(setting, value).Validate().ShouldBeEmpty();
    }

    /// <summary>A receipt the finish queue drops is finished by the sweeper only: no sweeper beside a queue is one startup warning.</summary>
    [Fact]
    public void A_finish_queue_without_a_sweeper_is_one_warning_and_no_error()
    {
        const string warning =
            "[outbox] GameServer:Outbox:SweeperEnabled=false with a finish queue of 2048 receipts (GameServer:Outbox:FinishQueueCapacity): " +
            "a receipt without outbox entries that finds the queue full, or is still queued when this instance stops, stays pending " +
            "without an expiry until an instance that runs the sweeper finishes it. Fix: set GameServer:Outbox:SweeperEnabled=true, or " +
            "GameServer:Outbox:FinishQueueCapacity=0 (finish before answering).";
        var noSweeper = new OutboxSettings { SweeperEnabled = false };

        // The capacity that counts is the effective one: unset is 2048 on Couchbase and 0 on the local stores.
        noSweeper.UnsweptFinishQueueWarning(StoreKind.Couchbase).ShouldBe(warning);
        noSweeper.UnsweptFinishQueueWarning(StoreKind.InMemory).ShouldBeNull();
        noSweeper.UnsweptFinishQueueWarning(StoreKind.File).ShouldBeNull();
        new OutboxSettings { SweeperEnabled = false, FinishQueueCapacity = 8 }.UnsweptFinishQueueWarning(StoreKind.InMemory)
            .ShouldNotBeNull().ShouldContain("a finish queue of 8 receipts");
        new OutboxSettings { SweeperEnabled = false, FinishQueueCapacity = 0 }.UnsweptFinishQueueWarning(StoreKind.Couchbase).ShouldBeNull();
        new OutboxSettings().UnsweptFinishQueueWarning(StoreKind.Couchbase).ShouldBeNull();
        noSweeper.Validate().ShouldBeEmpty();
    }

    [Fact]
    public void The_first_delay_and_its_cap_are_valid_together_at_both_ends()
    {
        new OutboxSettings { RetryDelaySeconds = 1, MaxRetryDelaySeconds = 1 }.Validate().ShouldBeEmpty();
        new OutboxSettings { RetryDelaySeconds = 3600, MaxRetryDelaySeconds = 3600 }.Validate().ShouldBeEmpty();
        new OutboxSettings { RetryDelaySeconds = 60, MaxRetryDelaySeconds = 59 }.Validate()
            .ShouldBe(["[deployment] GameServer:Outbox:MaxRetryDelaySeconds is 59; allowed 60..86400 (OPS-05)."]);
    }

    [Fact]
    public void The_startup_validation_of_the_background_work_reports_the_outbox_lines()
    {
        var options = new GameServerOptions();
        options.Outbox.BatchSize = 0;

        options.ValidateBackgroundWork().ShouldBe(["[deployment] GameServer:Outbox:BatchSize is 0; allowed 1..1000 (OPS-05)."]);
    }

    [Fact]
    public void An_unset_finish_queue_capacity_follows_the_store()
    {
        var settings = new OutboxSettings();

        settings.EffectiveFinishQueueCapacity(StoreKind.Couchbase).ShouldBe(2048);
        settings.EffectiveFinishQueueCapacity(StoreKind.InMemory).ShouldBe(0);
        settings.EffectiveFinishQueueCapacity(StoreKind.File).ShouldBe(0);
    }

    [Fact]
    public void A_set_finish_queue_capacity_applies_on_every_store()
    {
        new OutboxSettings { FinishQueueCapacity = 0 }.EffectiveFinishQueueCapacity(StoreKind.Couchbase).ShouldBe(0);
        new OutboxSettings { FinishQueueCapacity = 16 }.EffectiveFinishQueueCapacity(StoreKind.InMemory).ShouldBe(16);
    }

    [Fact]
    public void The_retry_delay_doubles_per_attempt_up_to_its_cap()
    {
        var settings = new OutboxSettings { RetryDelaySeconds = 30, MaxRetryDelaySeconds = 100 };

        settings.RetryDelay(1).ShouldBe(TimeSpan.FromSeconds(30));
        settings.RetryDelay(2).ShouldBe(TimeSpan.FromSeconds(60));
        settings.RetryDelay(3).ShouldBe(TimeSpan.FromSeconds(100));
        settings.RetryDelay(1000).ShouldBe(TimeSpan.FromSeconds(100));
    }

    private static OutboxSettings With(string setting, int value)
    {
        var settings = new OutboxSettings();
        typeof(OutboxSettings).GetProperty(setting)!.SetValue(settings, value);
        return settings;
    }
}
