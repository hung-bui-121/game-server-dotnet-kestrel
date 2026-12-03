using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameServer.Modules.Iap;

/// <summary>The service account the Google verifier signs its OAuth assertion with (<c>iss</c> = <see cref="ClientEmail"/>).</summary>
internal sealed record GoogleServiceAccount(string ClientEmail, string PrivateKeyPem);

/// <summary>Why a key file value cannot be used (slice 023 FR-033); never carries any part of the value.</summary>
internal enum GoogleKeyFileProblem
{
    None,
    NotJsonOrBase64,
    NotJsonObject,
    NotServiceAccount,
    MissingClientEmail,
    MissingPrivateKey,
    KeyNotRsaPrivateKey,
    FileUnreadable,
}

/// <summary>
/// Reads the JSON key file Google Cloud issues for a service account (slice 023 FR-030): the text itself, or its base64 / base64url
/// (whitespace anywhere ignored, padding optional), with or without a UTF-8 BOM. Accepted: a JSON object whose <c>type</c>, when
/// present, is <c>service_account</c>, with non-empty <c>client_email</c> and <c>private_key</c> (a PEM RSA private key that signs).
/// Other fields, <c>token_uri</c> included, are ignored. Parser and crypto messages can quote the input: they are never surfaced.
/// </summary>
internal static class GoogleServiceAccountKeyFile
{
    private const string TypeField = "type";
    private const string ServiceAccountType = "service_account";
    private const string EmailField = "client_email";
    private const string PrivateKeyField = "private_key";
    private const int Base64BlockLength = 4;
    private const char ByteOrderMark = '﻿';

    /// <summary>Reads the key file from a configuration value (JSON text or its base64).</summary>
    public static GoogleKeyFileProblem TryRead(string value, out GoogleServiceAccount? account)
    {
        ArgumentNullException.ThrowIfNull(value);
        account = null;
        var text = value.Trim().TrimStart(ByteOrderMark).TrimStart();
        byte[] json;
        if (text.StartsWith('{'))
        {
            json = Encoding.UTF8.GetBytes(text);
        }
        else if (!TryDecodeBase64(text, out json))
        {
            return GoogleKeyFileProblem.NotJsonOrBase64;
        }

        return TryParse(json, out account);
    }

    /// <summary>Reads the key file at <paramref name="path"/> once (same accepted content as <see cref="TryRead"/>).</summary>
    public static GoogleKeyFileProblem TryReadFile(string path, out GoogleServiceAccount? account)
    {
        ArgumentNullException.ThrowIfNull(path);
        account = null;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return GoogleKeyFileProblem.FileUnreadable;
        }

        return TryRead(Encoding.UTF8.GetString(bytes), out account);
    }

    /// <summary>
    /// Same import and signature as <see cref="GooglePlayReceiptVerifier"/> (RS256). A public key imports too: signing one byte proves
    /// the private part is there.
    /// </summary>
    public static bool IsRsaPrivateKey(string pem)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            _ = rsa.SignData([0], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The reason of a startup line; names fields, never values.</summary>
    public static string Describe(GoogleKeyFileProblem problem) => problem switch
    {
        GoogleKeyFileProblem.NotJsonOrBase64 => "the value is neither JSON nor base64",
        GoogleKeyFileProblem.NotJsonObject => "the content is not a JSON object",
        GoogleKeyFileProblem.NotServiceAccount => $"its \"{TypeField}\" is not \"{ServiceAccountType}\"",
        GoogleKeyFileProblem.MissingClientEmail => $"its \"{EmailField}\" is missing, empty or not a string",
        GoogleKeyFileProblem.MissingPrivateKey => $"its \"{PrivateKeyField}\" is missing, empty or not a string",
        GoogleKeyFileProblem.KeyNotRsaPrivateKey => $"its \"{PrivateKeyField}\" is not a PEM RSA private key",
        GoogleKeyFileProblem.FileUnreadable => "the file cannot be read",
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, "No reason for a usable key file."),
    };

    private static GoogleKeyFileProblem TryParse(byte[] bytes, out GoogleServiceAccount? account)
    {
        account = null;
        var json = bytes.AsMemory();
        if (json.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            json = json[Encoding.UTF8.Preamble.Length..];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return GoogleKeyFileProblem.NotJsonObject;
            }

            if (root.TryGetProperty(TypeField, out var type)
                && !(type.ValueKind == JsonValueKind.String && string.Equals(type.GetString(), ServiceAccountType, StringComparison.Ordinal)))
            {
                return GoogleKeyFileProblem.NotServiceAccount;
            }

            if (!TryGetText(root, EmailField, out var email))
            {
                return GoogleKeyFileProblem.MissingClientEmail;
            }

            if (!TryGetText(root, PrivateKeyField, out var privateKeyPem))
            {
                return GoogleKeyFileProblem.MissingPrivateKey;
            }

            if (!IsRsaPrivateKey(privateKeyPem))
            {
                return GoogleKeyFileProblem.KeyNotRsaPrivateKey;
            }

            account = new GoogleServiceAccount(email, privateKeyPem);
            return GoogleKeyFileProblem.None;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JsonException: not JSON. InvalidOperationException: GetString() on a string that is not valid UTF-8, which Parse lets
            // through. Either message can quote the offending bytes: never surfaced.
            return GoogleKeyFileProblem.NotJsonObject;
        }
    }

    private static bool TryDecodeBase64(string encoded, out byte[] bytes)
    {
        var text = new StringBuilder(encoded.Length + Base64BlockLength);
        foreach (var c in encoded)
        {
            if (!char.IsWhiteSpace(c))
            {
                // base64url ('-', '_') maps one to one onto the standard alphabet ('+', '/'), which never contains either character.
                text.Append(c switch { '-' => '+', '_' => '/', _ => c });
            }
        }

        // base64url usually drops the '=' padding; a length that no padding can fix still fails the decode below.
        var remainder = text.Length % Base64BlockLength;
        if (remainder != 0)
        {
            text.Append('=', Base64BlockLength - remainder);
        }

        try
        {
            bytes = Convert.FromBase64String(text.ToString());
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    private static bool TryGetText(JsonElement root, string field, out string value)
    {
        value = string.Empty;
        if (root.TryGetProperty(field, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
        }

        return !string.IsNullOrWhiteSpace(value);
    }
}
