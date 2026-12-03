using GameServer.Client;

namespace GameServer.LoadTest;

/// <summary>
/// ACC-06: two BuyVirtualItem for the same player sent at the same moment to two instances, with gold for exactly one.
/// Expect one OK and one INSUFFICIENT_FUNDS, the final wallet/inventory equal to the grants (gold below the price topped up
/// to it, spent once: start − price, 0 after a top-up; potion +1), and one receipt per wallet/inventory revision (read through
/// the GM API). A new player's starting gold (SampleHost: 100) must stay below twice the price, or both buys could pass. Rounds run
/// <c>parallel</c> players at once (different players must not block each other). The economy ledger is an analytics event
/// since slice 019, so the server holds no ledger to sum.
/// </summary>
public sealed class ContentionScenario(Options options)
{
    private const long Price = 60;

    public async Task<int> RunAsync()
    {
        var urls = options.Urls;
        var first = urls[0];
        var second = urls.Count > 1 ? urls[1] : urls[0];
        if (urls.Count < 2)
        {
            Console.WriteLine("warning: one URL given — both requests go to the same instance (per-player limiter serialises them).");
        }

        var rounds = options.Count("rounds", 20);
        var parallel = options.Count("parallel", 5);
        using var factory = new ClientFactory(options.Count("retries", 0));
        using var gm = await GmClient.LoginAsync(first, options.Get("gm-staff") ?? "admin", GmClient.DevPassword(), TimeSpan.FromSeconds(10));

        var failures = 0;
        var outcomes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var batch = 0; batch < rounds; batch += parallel)
        {
            var results = await Task.WhenAll(Enumerable.Range(batch, Math.Min(parallel, rounds - batch)).Select(i => RoundAsync(i, factory, gm, first, second)));
            foreach (var (pair, problem) in results)
            {
                outcomes[pair] = outcomes.GetValueOrDefault(pair) + 1;
                if (problem != null)
                {
                    failures++;
                    Console.WriteLine("  FAIL " + problem);
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"rounds {rounds}, outcomes: {string.Join(", ", outcomes.Select(o => $"[{o.Key}]×{o.Value}"))}");
        Console.WriteLine(failures == 0 ? "ACC-06: PASS" : $"ACC-06: FAIL ({failures} round(s))");
        return failures == 0 ? 0 : 1;
    }

    private static async Task<(string Pair, string? Problem)> RoundAsync(int round, ClientFactory factory, GmClient gm, Uri first, Uri second)
    {
        var a = factory.Create(first);
        var (localId, secret) = ClientFactory.NewDevice();
        var login = await a.LoginGuestAsync(localId, secret);
        var player = new VirtualPlayer(a);
        var startGold = player.Balance("gold");
        if (startGold >= 2 * Price)
        {
            return ("setup", $"round {round} {login.PlayerId}: starting gold {startGold} >= 2 × price {Price} (both buys could pass) - update the scenario to the current config");
        }

        if (startGold < Price)
        {
            await VirtualPlayer.GrantAsync(a, "gold", Price - startGold);
        }

        var goldAfterOneBuy = Math.Max(startGold, Price) - Price;

        var potionsBefore = player.Balance("potion");
        var b = factory.Create(second, new InMemorySessionStore { Token = login.SessionToken, PlayerId = login.PlayerId });

        using var go = new SemaphoreSlim(0);
        async Task<string> BuyAsync(GameServerClient client)
        {
            await go.WaitAsync();
            try
            {
                return await VirtualPlayer.BuyAsync(client);
            }
            catch (Exception ex)
            {
                return Outcomes.Of(ex);
            }
        }

        var buys = new[] { BuyAsync(a), BuyAsync(b) };
        go.Release(2);
        var codes = await Task.WhenAll(buys);
        var pair = string.Join('+', codes.Order(StringComparer.Ordinal));

        await a.RefreshSectionsAsync();
        var gold = player.Balance("gold");
        var potions = player.Balance("potion");
        var expected = codes.Count(c => c == "OK") == 1 && codes.Count(c => c == "INSUFFICIENT_FUNDS") == 1;
        string? problem = null;
        if (!expected)
        {
            problem = $"round {round} {login.PlayerId}: codes {pair} (want OK + INSUFFICIENT_FUNDS)";
        }
        else if (gold != goldAfterOneBuy || potions != potionsBefore + 1)
        {
            problem = $"round {round} {login.PlayerId}: gold {gold} (want {goldAfterOneBuy}), potion {potions} (want {potionsBefore + 1})";
        }
        else
        {
            var receipts = await gm.ReceiptRevisionsAsync(login.PlayerId, TimeSpan.FromSeconds(5));
            if (receipts != null)
            {
                problem = $"round {round} {login.PlayerId}: receipts {receipts}";
            }
        }

        Console.WriteLine($"round {round,3} {login.PlayerId}: {pair}, gold {gold}, potion {potionsBefore}→{potions}{(problem == null ? " ok" : string.Empty)}");
        return (pair, problem);
    }
}
