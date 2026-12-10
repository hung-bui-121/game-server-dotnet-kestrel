using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GameServer.Platform;
using GameServer.Platform.Config;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Iap;

/// <summary>
/// Startup validation of the <c>Iap</c> section (IAP-01, FR-009), merged into the one startup report of serve mode (not run by
/// <c>--provision</c>, which needs no IAP credentials). The fake verifier is refused outside Development/Test. Whenever the real
/// verifiers are used (default outside Development/Test, or <c>Iap:UseFakeVerifier=false</c>), their keys must be set and the key
/// material must parse, so a deployment never starts with purchases that can only fail. Messages name the key, never its value.
/// The Google service account gives one line whatever way it is set (slice 023 FR-033, <see cref="GoogleServiceAccountSource"/>).
/// </summary>
internal sealed class IapOptionsValidator(GameServerOptions gameServer, GoogleServiceAccountSource googleAccount) : IValidateOptions<IapOptions>
{
    private const string Prefix = "[module iap] ";

    public ValidateOptionsResult Validate(string? name, IapOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();

        if (IapOptions.ParseAccountBinding(options.AccountBinding) is null)
        {
            errors.Add(
                $"{Prefix}Iap:AccountBinding is not a known mode. Fix: set IAP_ACCOUNTBINDING to Off (default) or IfPresent (slice 023).");
        }

        if (options.VerifyPerPlayerPerMinute is < IapOptions.MinVerifyPerPlayerPerMinute or > IapOptions.MaxVerifyPerPlayerPerMinute)
        {
            errors.Add(
                $"{Prefix}Iap:VerifyPerPlayerPerMinute must be {IapOptions.MinVerifyPerPlayerPerMinute}..{IapOptions.MaxVerifyPerPlayerPerMinute}. " +
                $"Fix: set {EnvironmentVariableNames.ForKey("Iap:VerifyPerPlayerPerMinute")} in that range (default 30).");
        }

        if (options.UsesFakeVerifier(gameServer))
        {
            if (!IapOptions.AllowsFakeVerifier(gameServer))
            {
                errors.Add(
                    $"{Prefix}Iap:UseFakeVerifier is true in '{gameServer.DeploymentEnvironment}'. Fix: remove it and configure the Apple/Google " +
                    "verifiers (IAP-01); the fake verifier is for Development/Test only.");
            }

            return Result(errors);
        }

        Required(errors, "Iap:Google:PackageName", options.Google.PackageName);
        if (googleAccount.Resolve(options.Google).Problem is { } problem)
        {
            errors.Add(Prefix + problem);
        }

        Required(errors, "Iap:Apple:BundleId", options.Apple.BundleId);
        if (Required(errors, "Iap:Apple:RootCertificateBase64", options.Apple.RootCertificateBase64)
            && !IsCertificate(options.Apple.RootCertificateBase64))
        {
            errors.Add(
                $"{Prefix}Iap:Apple:RootCertificateBase64 is not a base64 DER X.509 certificate. Fix: set the Apple Root CA - G3 certificate " +
                "(DER, base64).");
        }

        return Result(errors);
    }

    private static ValidateOptionsResult Result(List<string> errors) =>
        errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);

    /// <summary>True when set; otherwise adds the error naming the key and its environment variable.</summary>
    private static bool Required(List<string> errors, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        errors.Add($"{Prefix}{key} is not set. Fix: set the environment variable {EnvironmentVariableNames.ForKey(key)} (IAP-01).");
        return false;
    }

    /// <summary>Same load as <c>AppleJwsReceiptVerifier</c>.</summary>
    private static bool IsCertificate(string base64)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
