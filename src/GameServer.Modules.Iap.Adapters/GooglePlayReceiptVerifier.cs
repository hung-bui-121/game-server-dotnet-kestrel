using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameServer.Platform;
using GameServer.Platform.Diagnostics;
using GameServer.Time;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Iap;

/// <summary>
/// Google Play verification (IAP-01, [VERIFY] V20): service-account JWT (RS256) → OAuth access token →
/// <c>purchases.products.get(packageName, productId, token)</c>; valid when <c>purchaseState = 0</c>. Test purchases
/// (<c>purchaseType = 0</c>) are refused in Production. External reference = purchase token; <c>orderId</c> kept in the ledger.
/// The service account is the one <see cref="GoogleOptions"/> resolves to (key file JSON, key file path, or email + PEM; slice 023).
/// The purchase token is a path segment of the request URL: the request carries <see cref="OutboundHttpTelemetry.RedactedUrl"/> for
/// traces and the named client is registered without HttpClient logging (<see cref="IapModule"/>), so the token reaches no log or span.
/// </summary>
public sealed class GooglePlayReceiptVerifier : IStoreReceiptVerifier, IDisposable
{
    public const string StoreName = "google";
    public const string HttpClientName = "iap-google";
    private const string Scope = "https://www.googleapis.com/auth/androidpublisher";

    /// <summary>Stands for the purchase token in the URL that traces record.</summary>
    private const string RedactedToken = "REDACTED";

    /// <summary>9999-12-31T23:59:59.999Z, the last instant DateTimeOffset can hold.</summary>
    private const long MaxUnixMilliseconds = 253_402_300_799_999;

    private readonly IHttpClientFactory _httpClients;
    private readonly GameServerOptions _gameServer;
    private readonly IClock _clock;
    private readonly ILogger<GooglePlayReceiptVerifier> _logger;
    private readonly GoogleOptions _options;
    private readonly GoogleServiceAccount _account;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private (string Token, DateTimeOffset ExpiresAt)? _accessToken;

    /// <summary>A verifier whose service account comes from <paramref name="options"/> alone (no host alias).</summary>
    /// <exception cref="InvalidOperationException">The options set no usable service account (the message names keys, never values).</exception>
    public GooglePlayReceiptVerifier(
        IHttpClientFactory httpClients,
        IOptions<IapOptions> options,
        GameServerOptions gameServer,
        IClock clock,
        ILogger<GooglePlayReceiptVerifier> logger)
        : this(httpClients, options, gameServer, clock, logger, AccountOf(options))
    {
    }

    /// <summary>The module's verifier, with the service account its startup validation resolved.</summary>
    internal GooglePlayReceiptVerifier(
        IHttpClientFactory httpClients,
        IOptions<IapOptions> options,
        GameServerOptions gameServer,
        IClock clock,
        ILogger<GooglePlayReceiptVerifier> logger,
        GoogleServiceAccount account)
    {
        ArgumentNullException.ThrowIfNull(httpClients);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(gameServer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(account);
        _httpClients = httpClients;
        _gameServer = gameServer;
        _clock = clock;
        _logger = logger;
        _options = options.Value.Google;
        _account = account;
    }

    public string Store => StoreName;

    public async Task<VerifiedPurchase> VerifyAsync(string productId, string receiptPayload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(receiptPayload) || receiptPayload.Length > 4096)
        {
            return VerifiedPurchase.Invalid(StoreName, productId, "token format");
        }

        var token = await GetAccessTokenAsync(cancellationToken);
        var client = _httpClients.CreateClient(HttpClientName);
        var tokens = $"{_options.ApiBaseUri.TrimEnd('/')}/androidpublisher/v3/applications/{Uri.EscapeDataString(_options.PackageName)}" +
                     $"/purchases/products/{Uri.EscapeDataString(productId)}/tokens/";
        using var request = new HttpRequestMessage(HttpMethod.Get, tokens + Uri.EscapeDataString(receiptPayload));
        request.Options.Set(OutboundHttpTelemetry.RedactedUrl, tokens + RedactedToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new StoreUnavailableException("Google Play API unreachable.", ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Gone)
            {
                return VerifiedPurchase.Invalid(StoreName, productId, $"google {(int)response.StatusCode}");
            }

            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    _accessToken = null;
                }

                throw new StoreUnavailableException($"Google Play API returned {(int)response.StatusCode}.");
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
            var purchase = json.RootElement;
            var state = purchase.TryGetProperty("purchaseState", out var s) ? s.GetInt32() : -1;
            // purchaseType is only set outside the standard billing flow: 0 test, 1 promo, 2 rewarded ([VERIFY] V5).
            int? purchaseType = purchase.TryGetProperty("purchaseType", out var type) && type.ValueKind == JsonValueKind.Number ? type.GetInt32() : null;
            var isTest = purchaseType == 0;
            if (state != 0 || (isTest && _gameServer.IsProduction))
            {
                _logger.LogInformation("Google purchase rejected: state {State}, test {IsTest}.", state, isTest);
                return VerifiedPurchase.Invalid(StoreName, productId, "purchase state");
            }

            var orderId = purchase.TryGetProperty("orderId", out var order) ? order.GetString() : null;
            return new VerifiedPurchase(true, StoreName, productId, receiptPayload, orderId, null)
            {
                IsTest = isTest,
                PurchaseCategory = purchaseType switch { 0 => "test", 1 => "promo", 2 => "rewarded", _ => null },
                PurchasedAt = PurchaseTime(purchase),
                // The value the game passed to setObfuscatedAccountId (slice 023 FR-054, [VERIFY] V32).
                AccountToken = Text(purchase, "obfuscatedExternalAccountId"),
            };
        }
    }

    /// <summary>A non-empty string property, else null.</summary>
    private static string? Text(JsonElement purchase, string name) =>
        purchase.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    /// <summary><c>purchaseTimeMillis</c> is an int64 encoded as a string; missing or unparsable → unknown.</summary>
    private static DateTimeOffset? PurchaseTime(JsonElement purchase)
    {
        if (!purchase.TryGetProperty("purchaseTimeMillis", out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var millis)
               && millis is >= 0 and <= MaxUnixMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
            : null;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is { } cached && cached.ExpiresAt > _clock.UtcNow.AddSeconds(60))
        {
            return cached.Token;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken is { } again && again.ExpiresAt > _clock.UtcNow.AddSeconds(60))
            {
                return again.Token;
            }

            var client = _httpClients.CreateClient(HttpClientName);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = CreateAssertion(),
            });
            HttpResponseMessage response;
            try
            {
                response = await client.PostAsync(_options.TokenUri, content, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new StoreUnavailableException("Google OAuth unreachable.", ex);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new StoreUnavailableException($"Google OAuth returned {(int)response.StatusCode}.");
                }

                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
                var accessToken = json.RootElement.GetProperty("access_token").GetString()!;
                var expiresIn = json.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
                _accessToken = (accessToken, _clock.UtcNow.AddSeconds(expiresIn));
                return accessToken;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>RS256 JWT assertion of the service account (RFC 7523).</summary>
    private string CreateAssertion()
    {
        var now = _clock.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = _account.ClientEmail,
            scope = Scope,
            aud = _options.TokenUri,
            iat = now,
            exp = now + 3600,
        }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(_account.PrivateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(header + "." + claims), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + claims + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static GoogleServiceAccount AccountOf(IOptions<IapOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var resolution = new GoogleServiceAccountSource(null, []).Resolve(options.Value.Google);
        return resolution.Account ?? throw new InvalidOperationException("Google Play verifier: " + resolution.Problem);
    }

    public void Dispose() => _tokenLock.Dispose();
}
