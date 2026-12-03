using Shouldly;

namespace GameServer.Platform.Tests;

/// <summary>
/// One decision for the Dev profile (FG-010, FR-006, research R1): Development and Test always; Staging only with
/// <c>GameServer:Staging:AllowCheatModule</c> (slice 021, FG-039); never Production. The switch never widens the development tools.
/// </summary>
public sealed class DevProfileDecisionTests
{
    [Theory]
    [InlineData("Development", true)]
    [InlineData("Test", true)]
    [InlineData("development", true)]
    [InlineData("Staging", false)]
    [InlineData("Production", false)]
    [InlineData("Qa", false)]
    [InlineData("", false)]
    public void Without_the_switch_the_dev_profile_is_allowed_only_where_development_tools_are(string deploymentEnvironment, bool expected)
    {
        var options = new GameServerOptions { DeploymentEnvironment = deploymentEnvironment };

        options.AllowsDevProfile.ShouldBe(expected);
        options.AllowsDevProfile.ShouldBe(options.AllowsDevelopmentTools);
    }

    [Theory]
    [InlineData("Development", true, true)]
    [InlineData("Test", true, true)]
    [InlineData("Staging", true, false)]
    [InlineData("staging", true, false)]
    [InlineData("Production", false, false)]
    [InlineData("Qa", false, false)]
    [InlineData("", false, false)]
    public void The_staging_switch_opens_the_dev_profile_in_staging_only_and_never_the_development_tools(
        string deploymentEnvironment, bool devProfile, bool developmentTools)
    {
        var options = new GameServerOptions { DeploymentEnvironment = deploymentEnvironment, Staging = { AllowCheatModule = true } };

        options.AllowsDevProfile.ShouldBe(devProfile);
        options.AllowsDevelopmentTools.ShouldBe(developmentTools);
    }

    [Fact]
    public void Default_options_allow_the_dev_profile_because_the_default_environment_is_development()
    {
        var options = new GameServerOptions();

        options.DeploymentEnvironment.ShouldBe("Development");
        options.Staging.AllowCheatModule.ShouldBeFalse();
        options.AllowsDevProfile.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Production", "live")]
    [InlineData("Qa", "qa")]
    public void The_switch_outside_staging_development_and_test_is_one_startup_line(string deploymentEnvironment, string environmentId)
    {
        var options = new GameServerOptions
        {
            DeploymentEnvironment = deploymentEnvironment,
            EnvironmentId = environmentId,
            Staging = { AllowCheatModule = true },
        };

        options.ValidateStaging().ShouldHaveSingleItem().ShouldBe(
            $"[deployment] GameServer:Staging:AllowCheatModule is true in deployment environment '{deploymentEnvironment}' (environment id " +
            $"'{environmentId}'). Fix: remove it; it enables Dev-profile (cheat) commands in Staging only, never in Production (FG-039).");
        options.StagingCheatWarning().ShouldBeNull();
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Test", true)]
    [InlineData("Staging", true)]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    public void The_switch_is_accepted_in_development_test_and_staging_and_off_is_always_valid(string deploymentEnvironment, bool on)
    {
        var options = new GameServerOptions { DeploymentEnvironment = deploymentEnvironment, Staging = { AllowCheatModule = on } };

        options.ValidateStaging().ShouldBeEmpty();
    }

    [Fact]
    public void Only_staging_with_the_switch_gets_the_security_warning()
    {
        var staging = new GameServerOptions { DeploymentEnvironment = "Staging", EnvironmentId = "beta", Staging = { AllowCheatModule = true } };

        staging.StagingCheatWarning().ShouldNotBeNull()
            .ShouldStartWith("[security] Dev-profile commands are enabled in Staging by GameServer:Staging:AllowCheatModule (environment id 'beta')");
        new GameServerOptions { DeploymentEnvironment = "Staging" }.StagingCheatWarning().ShouldBeNull();
        new GameServerOptions { DeploymentEnvironment = "Development", Staging = { AllowCheatModule = true } }.StagingCheatWarning().ShouldBeNull();
    }
}
