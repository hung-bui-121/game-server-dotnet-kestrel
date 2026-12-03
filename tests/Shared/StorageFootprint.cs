using System.Globalization;
using System.Text;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Protocol.Core.V1;
using Microsoft.Extensions.DependencyInjection;
using Wire = SampleGame.Protocol.V1;

namespace GameServer.Tests.Shared;

/// <summary>One stored document of the measured account: its key and its size in bytes.</summary>
public sealed record FootprintDocument(DocumentKey Key, int Bytes, bool FinishedReceipt);

/// <summary>Documents and bytes of one collection.</summary>
public sealed record FootprintRow(string Collection, int Documents, long Bytes);

/// <summary>The account built by <see cref="StorageFootprint.BuildAccountAsync"/>: the player and every key it is known to own.</summary>
public sealed record FootprintAccount(string PlayerId, string MappingKey, IReadOnlyList<string> ReceiptIds);

/// <summary>
/// Slice 019 FR-050 / research R7: builds one SampleGame account with a fixed command list and reports its documents and bytes
/// per collection, reading only keys the account is known to own (KV gets; no N1QL scan, so it runs on every store).
/// Bytes = UTF-8 length of the document JSON written with <see cref="GameServerJson.Options"/> (what <c>CommitRules</c>
/// measures): uncompressed, without store metadata.
/// </summary>
public static class StorageFootprint
{
    /// <summary>Logins of the measured player, the first one creating the account (SC-004).</summary>
    public const int Logins = 5;

    /// <summary>Repository-relative folder of the SampleHost config: the account starts with SampleHost's 100 gold.</summary>
    public static readonly string[] SampleHostConfigFolder = ["samples", "SampleHost", "config"];

    /// <summary>
    /// Entry indexes probed per receipt for each outbox projection (<c>{kind}::{receiptId}:{index}</c>): a relayed receipt no
    /// longer lists its entries, so the probe covers more entries than any command of the list writes.
    /// </summary>
    private const int ProjectionProbeEntries = 16;

    private const string CreationLogPrefix = "Account ";
    private const string CreationReceiptProperty = "ReceiptId";
    private const string DisplayName = "Measured01";
    private const string IapToken = "valid:footprint-token";

    /// <summary>The SampleHost config folder of this repository (found from the test binaries).</summary>
    public static string SampleHostConfigPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GameServer.slnx")))
            {
                return Path.Combine([directory.FullName, .. SampleHostConfigFolder]);
            }
        }

        throw new InvalidOperationException($"GameServer.slnx not found above {AppContext.BaseDirectory}: the measurement needs the SampleHost config.");
    }

    /// <summary>
    /// Guest login, the command list (display name, two won battles, a gold and a gem purchase, one IAP), then
    /// <see cref="Logins"/> − 1 more logins of the same guest. <paramref name="logs"/> gives the creation receipt id, which no
    /// response carries.
    /// </summary>
    public static async Task<FootprintAccount> BuildAccountAsync(Func<HttpClient> client, Func<string, HttpClient> bearer, Func<IEnumerable<CapturedLog>> logs)
    {
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var login = await client().LoginAsync(localId, secret);
        var player = new GamePlayer(bearer(login.SessionToken), login.PlayerId);
        var receipts = new List<string> { CreationReceiptId(logs(), login.PlayerId) };

        receipts.Add(Committed(await player.CommandAsync(IdentityModule.DisplayNameRoute, new SetDisplayNameRequest { DisplayName = DisplayName })));
        for (var stage = 1; stage <= 2; stage++)
        {
            var start = await player.StartBattleAsync(stage);
            receipts.Add(Committed(start));
            receipts.Add(Committed(await player.EndBattleAsync(Wire.StartBattleResult.Parser.ParseFrom(start.Result).BattleId, won: true)));
        }

        receipts.Add(Committed(await player.BuyAsync("potion_pack", 1)));
        receipts.Add(Committed(await player.IapAsync("google", "gems_100", IapToken)));
        receipts.Add(Committed(await player.BuyAsync("sword", 1)));

        for (var i = 1; i < Logins; i++)
        {
            await client().LoginAsync(localId, secret);
        }

        return new FootprintAccount(login.PlayerId, GuestCredentials.MappingKey(localId), receipts);
    }

    /// <summary>
    /// Reads every document the account owns: <c>pa_*</c>, receipts, their claims and projections, the session and the mapping.
    /// Claim keys are listed by the receipts, so a read after the receipts expired passes the keys of an earlier read in
    /// <paramref name="earlierKeys"/>.
    /// </summary>
    public static async Task<IReadOnlyList<FootprintDocument>> ReadAsync(
        IServiceProvider services,
        FootprintAccount account,
        IEnumerable<DocumentKey>? earlierKeys = null)
    {
        var store = services.GetRequiredService<ITransactionalDocumentStore>();
        var registry = services.GetRequiredService<ModuleRegistry>();
        var receiptKeys = account.ReceiptIds.Select(ReceiptDocument.KeyFor).ToArray();
        var receipts = await store.GetManyAsync(receiptKeys, CancellationToken.None);

        var keys = new List<DocumentKey>();
        keys.AddRange(registry.Aggregates.Values.Select(d => AggregateDocumentSerializer.KeyFor(d, account.PlayerId)));
        keys.AddRange(receiptKeys);
        keys.Add(SessionService.KeyOf(account.PlayerId));
        keys.Add(new DocumentKey(IdentityCollections.Identities, account.MappingKey));
        keys.AddRange(receipts.OfType<StoredDocument>().SelectMany(ClaimKeys));
        keys.AddRange(registry.OutboxProjections.SelectMany(p => account.ReceiptIds.SelectMany(id =>
            Enumerable.Range(0, ProjectionProbeEntries).Select(i => new DocumentKey(p.Collection, $"{p.Kind}::{id}:{i}")))));
        keys.AddRange(earlierKeys ?? []);

        var distinct = keys.Distinct().ToArray();
        var documents = await store.GetManyAsync(distinct, CancellationToken.None);
        return documents.OfType<StoredDocument>()
            .Select(d => new FootprintDocument(d.Key, SizeOf(d), IsFinishedReceipt(d)))
            .ToArray();
    }

    /// <summary>Rows per collection, ordered by name; <paramref name="withoutFinishedReceipts"/> counts relayed receipts as expired.</summary>
    public static IReadOnlyList<FootprintRow> Rows(IEnumerable<FootprintDocument> documents, bool withoutFinishedReceipts = false) =>
        documents
            .Where(d => !(withoutFinishedReceipts && d.FinishedReceipt))
            .GroupBy(d => d.Key.Collection, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new FootprintRow(g.Key, g.Count(), g.Sum(d => (long)d.Bytes)))
            .ToArray();

    /// <summary>A Markdown table of <paramref name="rows"/> with a total line.</summary>
    public static string Format(string title, IReadOnlyList<FootprintRow> rows)
    {
        var text = new StringBuilder();
        text.AppendLine(title);
        text.AppendLine("| Collection | Documents | Bytes |");
        text.AppendLine("| --- | ---: | ---: |");
        foreach (var row in rows)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| `{row.Collection}` | {row.Documents} | {row.Bytes} |");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"| **total** | **{rows.Sum(r => r.Documents)}** | **{rows.Sum(r => r.Bytes)}** |");
        return text.ToString();
    }

    private static string Committed(CommandResponse response) =>
        response.Code == "OK" && response.ReceiptId.Length > 0
            ? response.ReceiptId
            : throw new InvalidOperationException($"Measured command answered {response.Code} without a receipt; the account would differ from the reference.");

    private static string CreationReceiptId(IEnumerable<CapturedLog> logs, string playerId) =>
        logs.Where(e => e.Message.StartsWith(CreationLogPrefix + playerId, StringComparison.Ordinal))
            .Select(e => e.Properties.TryGetValue(CreationReceiptProperty, out var id) ? id as string : null)
            .LastOrDefault(id => id is { Length: > 0 } && id != "none")
        ?? throw new InvalidOperationException($"No creation receipt logged for {playerId}: the SampleHost config grants starting gold, so the creation must write one.");

    private static IEnumerable<DocumentKey> ClaimKeys(StoredDocument receipt) =>
        (receipt.Content["claimKeys"]?.AsArray() ?? [])
            .Select(k => k!.GetValue<string>())
            .Select(k => k.Split('/', 2))
            .Select(parts => new DocumentKey(parts[0], parts[1]));

    private static int SizeOf(StoredDocument document) => Encoding.UTF8.GetByteCount(document.Content.ToJsonString(GameServerJson.Options));

    private static bool IsFinishedReceipt(StoredDocument document) =>
        document.Key.Collection == ReceiptDocument.Collection
        && document.Content["outboxPending"]?.GetValue<bool>() is not true
        && document.Content["outboxDeadLetter"]?.GetValue<bool>() is not true;
}
