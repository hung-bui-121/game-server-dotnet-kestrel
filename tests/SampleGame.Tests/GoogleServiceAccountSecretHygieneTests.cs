using GameServer.Platform;
using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T034 (FR-035, SC-005): a sentinel inside every field of broken and valid key files, set as JSON text, as base64 and as
/// a file, never appears in a startup violation, an exception message or a captured log line (parser messages are never surfaced).
/// </summary>
public sealed class GoogleServiceAccountSecretHygieneTests
{
    private const string Sentinel = "S3NT1NEL-c0ffee";

    public static TheoryData<string, string> Broken()
    {
        var data = new TheoryData<string, string>();
        foreach (var file in new[] { "not-a-service-account", "no-client-email", "key-not-rsa", "truncated-json", "not-base64" })
        {
            foreach (var way in new[] { "json", "base64", "file" })
            {
                if (file == "not-base64" && way != "json")
                {
                    continue;
                }

                data.Add(file, way);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public async Task A_broken_key_file_is_reported_without_any_part_of_it(string file, string way)
    {
        using var key = new ServiceAccountKeyFile($"{Sentinel}@example-project.iam.gserviceaccount.com");
        var content = BrokenFile(key, file);
        var value = way switch
        {
            "json" => content,
            "base64" => ServiceAccountKeyFile.Base64(content),
            _ => key.WriteFile(content),
        };
        using var logs = new CapturedLogSink();

        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await GoogleServiceAccountTests.RealVerifiersAsync(
                s => s[way == "file" ? GoogleServiceAccountTests.JsonFileKey : GoogleServiceAccountTests.JsonKey] = value,
                new GooglePlayStub(),
                logs: logs);
        });

        ex.Violations.Where(v => v.StartsWith(GoogleServiceAccountTests.Prefix, StringComparison.Ordinal)).ShouldHaveSingleItem();
        var outputs = ex.Violations
            .Append(ex.ToString())
            .Concat(logs.Entries.Select(e => e.Message + " " + e.Exception))
            .ToArray();
        foreach (var output in outputs)
        {
            output.Contains(Sentinel, StringComparison.Ordinal).ShouldBeFalse("no output may quote the key file");
            if (way == "base64")
            {
                output.Contains(value, StringComparison.Ordinal).ShouldBeFalse("no output may quote the encoded value");
            }
        }
    }

    [Fact]
    public async Task A_valid_key_file_with_the_sentinel_in_every_field_serves_without_logging_it()
    {
        using var key = new ServiceAccountKeyFile($"{Sentinel}@example-project.iam.gserviceaccount.com");
        var json = key.Json(j =>
        {
            foreach (var field in new[] { "project_id", "private_key_id", "client_id", "auth_uri", "token_uri" })
            {
                j[field] = Sentinel;
            }
        });
        var stub = new GooglePlayStub();
        using var logs = new CapturedLogSink();
        var keyBody = key.PrivateKeyPem.Split('\n')[2];

        foreach (var google in new Action<Dictionary<string, string?>>[]
                 {
                     s => s[GoogleServiceAccountTests.JsonKey] = ServiceAccountKeyFile.Base64(json),
                     s => s[GoogleServiceAccountTests.JsonFileKey] = key.WriteFile(json),
                 })
        {
            await using var host = await GoogleServiceAccountTests.RealVerifiersAsync(google, stub, logs: logs);
            var (player, _) = await host.NewPlayerAsync();
            (await player.IapAsync("google", "gems_100", $"hygiene-{Guid.NewGuid():N}")).Code.ShouldBe("OK");

            foreach (var entry in host.LogEntries.Concat(logs.Entries))
            {
                var text = entry.Message + " " + entry.Exception;
                text.Contains(Sentinel, StringComparison.Ordinal).ShouldBeFalse("no log line may quote the key file");
                text.Contains(keyBody, StringComparison.Ordinal).ShouldBeFalse("no log line may quote the private key");
            }
        }

        stub.Assertions.Count.ShouldBe(2);
        stub.Assertions.ShouldAllBe(a => ServiceAccountKeyFile.Issuer(a) == key.Email, "the sentinel email signed: the key file was used");
    }

    private static string BrokenFile(ServiceAccountKeyFile key, string file) => file switch
    {
        "not-a-service-account" => key.Json(j =>
        {
            Fill(j);
            j["type"] = Sentinel;
        }),
        "no-client-email" => key.Json(j =>
        {
            Fill(j);
            j.Remove("client_email");
            j["private_key"] = Sentinel;
        }),
        "key-not-rsa" => key.Json(j =>
        {
            Fill(j);
            j["private_key"] = $"-----BEGIN PRIVATE KEY-----\n{Sentinel}\n-----END PRIVATE KEY-----\n";
        }),
        "truncated-json" => key.Json(Fill)[..^20],
        "not-base64" => Sentinel + " !!",
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, null),
    };

    private static void Fill(System.Text.Json.Nodes.JsonObject json)
    {
        foreach (var field in new[] { "project_id", "private_key_id", "client_id", "auth_uri", "token_uri" })
        {
            json[field] = Sentinel;
        }
    }
}
