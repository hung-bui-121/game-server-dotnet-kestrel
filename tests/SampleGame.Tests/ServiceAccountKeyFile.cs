using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SampleGame.Tests;

/// <summary>
/// A throwaway Google service account key file (slice 023 FG-045) in the shape Google Cloud issues: a fresh RSA key, a placeholder
/// email, and the other fields Google writes (ignored by the framework, <c>token_uri</c> included). Nothing calls Google.
/// </summary>
internal sealed class ServiceAccountKeyFile : IDisposable
{
    public const string PlaceholderEmail = "iap-verifier@example-project.iam.gserviceaccount.com";
    private const int RsaKeyBits = 2048;

    private readonly RSA _rsa = RSA.Create(RsaKeyBits);
    private readonly List<string> _files = [];

    public ServiceAccountKeyFile(string email = PlaceholderEmail)
    {
        Email = email;
        PrivateKeyPem = _rsa.ExportPkcs8PrivateKeyPem();
    }

    public string Email { get; }

    public string PrivateKeyPem { get; }

    /// <summary>The key file text; <paramref name="change"/> edits the JSON object before it is written.</summary>
    public string Json(Action<JsonObject>? change = null)
    {
        var json = new JsonObject
        {
            ["type"] = "service_account",
            ["project_id"] = "example-project",
            ["private_key_id"] = "0123456789abcdef",
            ["private_key"] = PrivateKeyPem,
            ["client_email"] = Email,
            ["client_id"] = "100000000000000000000",
            ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth",
            ["token_uri"] = "https://key-file-token-uri.invalid/token",
        };
        change?.Invoke(json);
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>base64url without padding, wrapped every 76 characters as the <c>base64</c> tool does.</summary>
    public static string Base64UrlWrapped(string text)
    {
        var url = Base64(text).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Join('\n', url.Chunk(76).Select(chunk => new string(chunk)));
    }

    /// <summary>Writes <paramref name="content"/> to a temporary file deleted with this instance.</summary>
    public string WriteFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sa-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        _files.Add(path);
        return path;
    }

    /// <summary>True when <paramref name="assertion"/> (RS256 JWT) is signed by this key file's key.</summary>
    public bool Signed(string assertion)
    {
        var parts = assertion.Split('.');
        return parts.Length == 3
               && _rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <summary>The <c>iss</c> claim of <paramref name="assertion"/>.</summary>
    public static string? Issuer(string assertion) =>
        JsonNode.Parse(FromBase64Url(assertion.Split('.')[1]))!["iss"]?.GetValue<string>();

    public void Dispose()
    {
        _rsa.Dispose();
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    private static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '='));
    }
}

/// <summary>
/// Stub of Google OAuth (<c>oauth.test</c>) and the Play Developer API (<c>play.test</c>): records every OAuth assertion and answers
/// every purchase token with a purchased state.
/// </summary>
internal sealed class GooglePlayStub : HttpMessageHandler
{
    public const string TokenUri = "https://oauth.test/token";
    public const string ApiBaseUri = "https://play.test";

    public ConcurrentQueue<string> Assertions { get; } = new();

    private int _purchaseCalls;

    /// <summary>Calls of the Play Developer API (one per verified purchase token).</summary>
    public int PurchaseCalls => Volatile.Read(ref _purchaseCalls);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host == "oauth.test")
        {
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            var assertion = form.Split('&').Select(p => p.Split('=', 2)).Single(p => p[0] == "assertion")[1];
            Assertions.Enqueue(Uri.UnescapeDataString(assertion));
            return Json(new { access_token = "at", expires_in = 3600 });
        }

        Interlocked.Increment(ref _purchaseCalls);
        return Json(new { purchaseState = 0, orderId = "GPA.1", purchaseTimeMillis = "1793500000000" });
    }

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
