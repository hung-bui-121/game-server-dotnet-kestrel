using Microsoft.Extensions.Options;

namespace GameServer.Platform.Analytics;

/// <summary>
/// Slice 021 review M1 (FG-039): the audit of a Staging cheat is its <c>dev_command</c> analytics record, so the Staging switch
/// <c>GameServer:Staging:AllowCheatModule</c> needs active analytics (enabled and at least one sink): otherwise the outbox
/// consumer acknowledges every record without writing it and players would run cheats with no trace. Registered by the platform
/// next to <see cref="AnalyticsOptionsValidator"/>, so it applies whatever modules the host registers; the check-config mode runs
/// <see cref="Problem"/> itself (it does not validate options).
/// </summary>
public sealed class DevAuditAnalyticsRequirement(AnalyticsActivation activation, GameServerOptions gameServer) : IValidateOptions<AnalyticsOptions>
{
    public ValidateOptionsResult Validate(string? name, AnalyticsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Problem(gameServer, activation.IsActive(options)) is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
    }

    /// <summary>The startup line when the Staging switch is on and analytics is not active; null otherwise.</summary>
    public static string? Problem(GameServerOptions gameServer, bool analyticsActive)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        if (!gameServer.IsStaging || !gameServer.Staging.AllowCheatModule || analyticsActive)
        {
            return null;
        }

        return $"[deployment] {StagingSettings.AllowCheatModuleKey} is true in deployment environment '{gameServer.DeploymentEnvironment}' " +
            $"(environment id '{gameServer.EnvironmentId}') but analytics is not active ({AnalyticsOptions.EnabledKey} is false or no " +
            "analytics sink is registered), so Dev commands would run without their dev_command audit record (FG-039). Fix: call " +
            $"AddAnalyticsFiles() on the game server builder (or register an IAnalyticsSink) and keep {AnalyticsOptions.EnabledKey}=true, " +
            $"or turn {StagingSettings.AllowCheatModuleKey} off.";
    }
}
