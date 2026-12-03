using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GameServer.LoadTest;

/// <summary>Minimal GM JSON client (cookie session) used to check a player's receipts against the stored aggregates.</summary>
public sealed class GmClient : IDisposable
{
    /// <summary>Aggregates the virtual players change (economy): each of their writes must have exactly one receipt.</summary>
    private static readonly string[] CheckedAggregates = ["wallet", "inventory"];

    private readonly HttpClient _http;

    private GmClient(HttpClient http) => _http = http;

    /// <summary>GM dev seed password: env <c>GM_DEV_PASSWORD</c>, else the committed Development seed (never a CLI argument).</summary>
    public static string DevPassword() => Environment.GetEnvironmentVariable("GM_DEV_PASSWORD") ?? "dev-only-change-me";

    /// <summary>Logs in, retrying for up to <paramref name="wait"/> (the store may still be recovering after a drill).</summary>
    public static async Task<GmClient> LoginAsync(Uri baseUrl, string staffId, string password, TimeSpan wait)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var http = new HttpClient(new HttpClientHandler { CookieContainer = new System.Net.CookieContainer() }) { BaseAddress = baseUrl };
            string failure;
            try
            {
                // Login is CSRF-protected (SEC-05): the token comes with its antiforgery cookie, kept by the cookie container.
                var csrf = await http.GetFromJsonAsync<JsonObject>("gm/v1/auth/csrf");
                using var login = new HttpRequestMessage(HttpMethod.Post, "gm/v1/auth/login") { Content = JsonContent.Create(new { staffId, password }) };
                login.Headers.Add("X-CSRF-Token", csrf?["token"]?.GetValue<string>());
                using var response = await http.SendAsync(login);
                if (response.IsSuccessStatusCode)
                {
                    return new GmClient(http);
                }

                failure = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
            }
            catch (TaskCanceledException)
            {
                failure = "timeout";
            }

            http.Dispose();
            if (watch.Elapsed >= wait)
            {
                throw new InvalidOperationException($"GM login failed: {failure}");
            }

            await Task.Delay(1000);
        }
    }

    /// <summary>
    /// Every write of an aggregate raises its rev by one and is committed with a receipt naming the new rev (account creation
    /// included), so the receipts' revisions of <c>wallet</c> and <c>inventory</c> must be exactly 1..rev of the stored aggregate.
    /// A lost commit (receipt without its state), a doubled one or a write without a receipt breaks that. Returns null when it
    /// holds, otherwise a description. Polls up to <paramref name="wait"/>: the receipt list is a query (index) that may lag or
    /// still be warming up after an outage.
    /// </summary>
    public async Task<string?> ReceiptRevisionsAsync(string playerId, TimeSpan wait)
    {
        string? last = null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var first = true; first || watch.Elapsed < wait; first = false)
        {
            try
            {
                var stored = await ReadStoredRevsAsync(playerId);
                var receipts = await ReadReceiptRevsAsync(playerId);
                last = Compare(stored, receipts);
                if (last == null)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
            {
                last = "GM read failed: " + ex.GetType().Name;
            }

            await Task.Delay(500);
        }

        return last;
    }

    private static string? Compare(Dictionary<string, long> stored, Dictionary<string, List<long>> receipts)
    {
        var problems = new List<string>();
        foreach (var id in CheckedAggregates)
        {
            var rev = stored.GetValueOrDefault(id);
            var revisions = receipts.GetValueOrDefault(id) ?? [];
            var duplicated = revisions.GroupBy(r => r).Where(g => g.Count() > 1).Select(g => g.Key).Order().ToArray();
            var beyond = revisions.Where(r => r < 1 || r > rev).Distinct().Order().ToArray();
            var missing = LongRange(1, rev).Except(revisions).ToArray();
            if (duplicated.Length == 0 && beyond.Length == 0 && missing.Length == 0)
            {
                continue;
            }

            var detail = new List<string>();
            if (missing.Length > 0)
            {
                detail.Add($"no receipt for rev {Join(missing)}");
            }

            if (duplicated.Length > 0)
            {
                detail.Add($"several receipts for rev {Join(duplicated)}");
            }

            if (beyond.Length > 0)
            {
                detail.Add($"receipts for rev {Join(beyond)} not in the state");
            }

            problems.Add($"{id} rev {rev}, {revisions.Count} receipt revision(s): {string.Join("; ", detail)}");
        }

        return problems.Count == 0 ? null : string.Join(" | ", problems);
    }

    private static IEnumerable<long> LongRange(long from, long to)
    {
        for (var value = from; value <= to; value++)
        {
            yield return value;
        }
    }

    private static string Join(long[] revisions) => string.Join(',', revisions.Select(r => r.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The stored rev of each checked aggregate (0 when it was never written), from the GM player view.</summary>
    private async Task<Dictionary<string, long>> ReadStoredRevsAsync(string playerId)
    {
        var player = await _http.GetFromJsonAsync<JsonObject>($"gm/v1/players/{Uri.EscapeDataString(playerId)}")
            ?? throw new InvalidOperationException("empty player view");
        var revs = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var aggregate in player["aggregates"]?.AsArray() ?? [])
        {
            if (aggregate?["id"]?.GetValue<string>() is { } id && CheckedAggregates.Contains(id, StringComparer.Ordinal))
            {
                revs[id] = Int64(aggregate["rev"]);
            }
        }

        return revs;
    }

    /// <summary>The new revs of each checked aggregate across every receipt of the player (all pages).</summary>
    private async Task<Dictionary<string, List<long>>> ReadReceiptRevsAsync(string playerId)
    {
        var revisions = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await _http.GetFromJsonAsync<JsonObject>(
                $"gm/v1/players/{Uri.EscapeDataString(playerId)}/receipts?pageSize=200{(cursor == null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor))}")
                ?? throw new InvalidOperationException("empty receipts page");
            foreach (var receipt in page["items"]?.AsArray() ?? [])
            {
                foreach (var aggregate in receipt?["aggregates"]?.AsArray() ?? [])
                {
                    if (aggregate?["aggregateId"]?.GetValue<string>() is { } id && CheckedAggregates.Contains(id, StringComparer.Ordinal))
                    {
                        if (!revisions.TryGetValue(id, out var list))
                        {
                            list = [];
                            revisions[id] = list;
                        }

                        list.Add(Int64(aggregate["newRev"]));
                    }
                }
            }

            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (!string.IsNullOrEmpty(cursor));
        return revisions;
    }

    /// <summary>An int64 the GM API writes as a JSON number or, per its schema, a numeric string.</summary>
    private static long Int64(JsonNode? node)
    {
        if (node is null)
        {
            throw new FormatException("expected an int64, got null");
        }

        return node.GetValueKind() switch
        {
            JsonValueKind.Number => node.GetValue<long>(),
            JsonValueKind.String => long.Parse(node.GetValue<string>(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            _ => throw new FormatException($"expected an int64, got {node.ToJsonString()}"),
        };
    }

    public void Dispose() => _http.Dispose();
}
