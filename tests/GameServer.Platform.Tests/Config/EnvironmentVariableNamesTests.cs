using GameServer.Platform.Config;
using Shouldly;

namespace GameServer.Platform.Tests.Config;

/// <summary>
/// The naming rule of environment variables: the configuration key in upper case with <c>:</c> written as one <c>_</c>; the old
/// double-underscore names are recognised only to be reported with their replacement.
/// </summary>
public sealed class EnvironmentVariableNamesTests
{
    [Theory]
    [InlineData("Couchbase:KvTimeoutMs", "COUCHBASE_KVTIMEOUTMS")]
    [InlineData("GameServer:RequestLog:ExcludedPaths:0", "GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0")]
    [InlineData("Identity:Providers:PlayGames:ClientSecret", "IDENTITY_PROVIDERS_PLAYGAMES_CLIENTSECRET")]
    [InlineData("IAP_GOOGLE_SERVICEACCOUNTJSONBASE64", "IAP_GOOGLE_SERVICEACCOUNTJSONBASE64")]
    public void A_key_becomes_its_variable_name(string key, string variable) =>
        EnvironmentVariableNames.ForKey(key).ShouldBe(variable);

    [Theory]
    [InlineData("COUCHBASE_KVTIMEOUTMS", "COUCHBASE:KVTIMEOUTMS")]
    [InlineData("GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0", "GAMESERVER:REQUESTLOG:EXCLUDEDPATHS:0")]
    [InlineData("GM_OIDC_BOOTSTRAPMANAGERS_1_EMAIL", "GM:OIDC:BOOTSTRAPMANAGERS:1:EMAIL")]
    [InlineData("A1_B2", "A1:B2")]
    public void A_name_of_the_rule_gives_its_key(string variable, string key)
    {
        EnvironmentVariableNames.TryGetKey(variable, out var found).ShouldBeTrue();
        found.ShouldBe(key);
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("couchbase_password")]
    [InlineData("Couchbase_Password")]
    [InlineData("COUCHBASE_Password")]
    [InlineData("COUCHBASE__PASSWORD")]
    [InlineData("Couchbase__Password")]
    [InlineData("_COUCHBASE_PASSWORD")]
    [InlineData("COUCHBASE_PASSWORD_")]
    [InlineData("__COMPAT_LAYER")]
    [InlineData("1COUCHBASE_PASSWORD")]
    [InlineData("COUCHBASE_PASS-WORD")]
    [InlineData("COUCHBASE_LEVELOVERRIDES_GAMESERVER.REQUESTS")]
    [InlineData("COUCHBASE_PASSWORD\n")]
    [InlineData("")]
    public void Any_other_name_gives_no_key(string variable)
    {
        EnvironmentVariableNames.TryGetKey(variable, out var key).ShouldBeFalse();
        key.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Couchbase__Password", "COUCHBASE_PASSWORD")]
    [InlineData("COUCHBASE__PASSWORD", "COUCHBASE_PASSWORD")]
    [InlineData("GameServer__RequestLog__ExcludedPaths__0", "GAMESERVER_REQUESTLOG_EXCLUDEDPATHS_0")]
    [InlineData("Identity__Providers__PlayGames__ClientSecret", "IDENTITY_PROVIDERS_PLAYGAMES_CLIENTSECRET")]
    public void An_old_name_gives_its_replacement(string variable, string replacement)
    {
        EnvironmentVariableNames.TryGetReplacement(variable, out var found).ShouldBeTrue();
        found.ShouldBe(replacement);
    }

    [Theory]
    [InlineData("COUCHBASE_PASSWORD")]
    [InlineData("__COMPAT_LAYER")]
    [InlineData("__Couchbase__Password")]
    [InlineData("Couchbase__Password__")]
    [InlineData("Couchbase___Password")]
    [InlineData("ASPNETCORE_Kestrel__Endpoints__Http__Url")]
    [InlineData("Observability__Logging__LevelOverrides__GameServer.Requests")]
    [InlineData("DataProtection__PreviousMasterKeys__key_1")]
    [InlineData("0__Value")]
    [InlineData("PATH")]
    public void A_name_that_is_not_the_old_form_has_no_replacement(string variable)
    {
        EnvironmentVariableNames.TryGetReplacement(variable, out var replacement).ShouldBeFalse();
        replacement.ShouldBeEmpty();
    }

    [Fact]
    public void Every_old_name_gets_one_warning_with_the_new_name_in_name_order()
    {
        var warnings = EnvironmentVariableNames.OldNameWarnings(
        [
            "PATH", "Gm__Oidc__ClientSecret", "COUCHBASE_USERNAME", "Couchbase__Password", "__COMPAT_LAYER", "Couchbase__Password", "DOTNET_ROOT",
        ]);

        warnings.ShouldBe(
        [
            "[configuration] environment variable Couchbase__Password uses the old name form (double underscore). Fix: rename it to " +
            "COUCHBASE_PASSWORD; the old name still works, and COUCHBASE_PASSWORD wins when both are set.",
            "[configuration] environment variable Gm__Oidc__ClientSecret uses the old name form (double underscore). Fix: rename it to " +
            "GM_OIDC_CLIENTSECRET; the old name still works, and GM_OIDC_CLIENTSECRET wins when both are set.",
        ]);
    }

    /// <summary>
    /// The replacement is set too: the old variable loses to it, so the warning says "ignored" instead of "still works". With the
    /// values, a difference between the two is named; no value is printed either way.
    /// </summary>
    [Fact]
    public void An_old_name_whose_replacement_is_set_too_is_reported_as_ignored()
    {
        const string ignored =
            "[configuration] environment variable Couchbase__Password uses the old name form (double underscore) and is IGNORED: " +
            "COUCHBASE_PASSWORD is set too and wins";

        EnvironmentVariableNames.OldNameWarnings(["COUCHBASE_PASSWORD", "Couchbase__Password"])
            .ShouldBe([ignored + ". Fix: remove Couchbase__Password."]);
        EnvironmentVariableNames.OldNameWarnings(Pairs(("Couchbase__Password", "same"), ("COUCHBASE_PASSWORD", "same")))
            .ShouldBe([ignored + ". Fix: remove Couchbase__Password."]);
        EnvironmentVariableNames.OldNameWarnings(Pairs(("Couchbase__Password", "old-value"), ("COUCHBASE_PASSWORD", "new-value")))
            .ShouldBe(
            [
                ignored + ", and the two variables hold different values. Fix: remove Couchbase__Password after checking that " +
                "COUCHBASE_PASSWORD holds the value this deployment needs.",
            ]);

        static KeyValuePair<string, string?>[] Pairs(params (string Name, string Value)[] variables) =>
            [.. variables.Select(variable => KeyValuePair.Create(variable.Name, (string?)variable.Value))];
    }

    [Fact]
    public void Names_of_the_rule_alone_give_no_warning() =>
        EnvironmentVariableNames.OldNameWarnings(["COUCHBASE_PASSWORD", "ASPNETCORE_ENVIRONMENT", "PATH", "GAMESERVER_TEST_STORE"]).ShouldBeEmpty();
}
