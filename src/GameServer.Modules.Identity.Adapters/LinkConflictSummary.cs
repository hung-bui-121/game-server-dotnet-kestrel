using GameServer.Errors;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Registry;
using GameServer.Time;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Modules.Identity;

/// <summary>
/// The game's part of <c>identity.link_conflict</c> (slice 028 FR-033): what the player sees of the account holding the identity before
/// choosing to take it over (e.g. its currencies and trophies). Optional; register one with
/// <c>services.AddSingleton&lt;ILinkConflictSummaryProvider, T&gt;()</c>. Without one the summary bytes are empty.
/// </summary>
public interface ILinkConflictSummaryProvider
{
    /// <summary>The holder's aggregates <see cref="Summarize"/> reads, loaded in one bundle read; an unknown id fails startup.</summary>
    IReadOnlyList<string> Reads { get; }

    /// <summary>
    /// The summary message (serialized ≤ <see cref="LinkConflictReader.MaxSummaryBytes"/> bytes), or null for empty bytes. Pure: no I/O.
    /// Never put the holder's player id, display name or ban into it: the framework keeps them from the client.
    /// </summary>
    IMessage? Summarize(LinkConflictHolder holder);
}

/// <summary>
/// The holder of a conflicted identity as <see cref="ILinkConflictSummaryProvider.Summarize"/> sees it: the declared aggregates, a
/// client-visible one as another player's query sees it (hidden members and client-state-filtered values removed), a server-only one
/// whole (the provider declared it by id), the default state when absent.
/// </summary>
public sealed class LinkConflictHolder
{
    private readonly IReadOnlyDictionary<string, object> _states;

    internal LinkConflictHolder(DateTimeOffset? pendingDeletionUntilUtc, IReadOnlyDictionary<string, object> states)
    {
        PendingDeletionUntilUtc = pendingDeletionUntilUtc;
        _states = states;
    }

    /// <summary>When the holder is purged, if its deletion was requested already; null otherwise.</summary>
    public DateTimeOffset? PendingDeletionUntilUtc { get; }

    /// <summary>The state of a declared aggregate; an undeclared id or another state type throws <see cref="InvalidOperationException"/>.</summary>
    public TState Get<TState>(string aggregateId)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(aggregateId);
        if (!_states.TryGetValue(aggregateId, out var state))
        {
            throw new InvalidOperationException(
                $"The link conflict summary read aggregate '{aggregateId}', which its ILinkConflictSummaryProvider.Reads does not declare (slice 028 FR-033).");
        }

        return state as TState ?? throw new InvalidOperationException(
            $"Aggregate '{aggregateId}' has state {state.GetType().Name}, not {typeof(TState).Name} (slice 028 FR-033).");
    }
}

/// <summary>One answer of <c>identity.link_conflict</c>: a code with its details, and on OK the result fields.</summary>
internal sealed record LinkConflictAnswer(
    ErrorCode Code,
    IReadOnlyDictionary<string, string> Details,
    DateTimeOffset? PendingDeletionUntilUtc = null,
    byte[]? Summary = null,
    string? Ticket = null);

/// <summary>
/// Reads <c>identity.link_conflict</c> (slice 028 FR-030..FR-034, decision D-D) outside any transaction: opens the ticket, reads the claim
/// and the holder fresh, decides in the order of FR-031 (the claim before the expiry, as the take-over: <c>unlinked</c> and <c>self</c>
/// are answered for an expired ticket too) and, on OK, re-binds the ticket to the holder's current session epoch keeping its expiry
/// (review r1 M1). An orphan mapping (<see cref="LinkTakeOverRules.IsOrphanMapping"/>) answers OK with the summary over default states,
/// no pending date and the ticket still at epoch 0. A dedicated reader, not a 020 query: a query sees no player pending deletion and its handler may not reach the
/// store (FR-034 verified).
/// Writes nothing.
/// </summary>
internal sealed class LinkConflictReader(
    LinkConflictTickets tickets,
    IdentityMappings mappings,
    PlayerSnapshotReader reader,
    OtherPlayerStates states,
    IEnumerable<ILinkConflictSummaryProvider> providers,
    IClock clock)
{
    /// <summary>Largest serialized summary (FR-033); a larger one answers <c>INTERNAL</c>.</summary>
    public const int MaxSummaryBytes = 4096;

    private static readonly IReadOnlyDictionary<string, string> NoDetails = new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly ILinkConflictSummaryProvider? _provider = providers.LastOrDefault();

    public async Task<LinkConflictAnswer> ReadAsync(string callerId, string? ticketText, CancellationToken cancellationToken)
    {
        if (tickets.Open(ticketText, callerId) is not { } ticket)
        {
            return NotConflicted(LinkTakeOverRules.StateChanged);
        }

        var mapping = await mappings.GetAsync(ticket.MappingKey, cancellationToken);
        if (mapping is null)
        {
            return NotConflicted(LinkTakeOverRules.StateUnlinked);
        }

        if (string.Equals(mapping.PlayerId, callerId, StringComparison.Ordinal))
        {
            return NotConflicted(LinkTakeOverRules.StateSelf);
        }

        var now = clock.UtcNow;
        if (now >= ticket.ExpiresAtUtc)
        {
            return NotConflicted(LinkTakeOverRules.StateExpired);
        }

        if (!string.Equals(mapping.PlayerId, ticket.HolderId, StringComparison.Ordinal))
        {
            return NotConflicted(LinkTakeOverRules.StateChanged);
        }

        var reads = _provider?.Reads ?? [];
        var loaded = (await reader.ReadManyAsync(ticket.HolderId, [IdentityAggregates.Profile, .. reads], cancellationToken))
            .ToDictionary(a => a.Descriptor.AggregateId, StringComparer.Ordinal);
        var profileDocument = loaded[IdentityAggregates.Profile];
        var holder = profileDocument.Exists ? (ProfileState)profileDocument.State : null;
        DateTimeOffset? pendingUntil = null;
        long holderEpoch = 0;
        if (!LinkTakeOverRules.IsOrphanMapping(holder, ticket))
        {
            if (LinkTakeOverRules.IsHolderPurging(holder))
            {
                return new LinkConflictAnswer(IdentityErrors.LinkHolderPurging, NoDetails);
            }

            if (LinkTakeOverRules.IsHolderSuspended(holder, now))
            {
                return new LinkConflictAnswer(IdentityErrors.LinkHolderSuspended, NoDetails);
            }

            pendingUntil = holder.Deleted?.PurgeAfterUtc;
            holderEpoch = holder.SessionEpoch;
        }

        // An orphan mapping has no document at all: every declared aggregate is its default state.
        var declared = reads.Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => states.StateOf(loaded[id]), StringComparer.Ordinal);
        var summary = Summarize(new LinkConflictHolder(pendingUntil, declared));
        var fresh = tickets.Refresh(ticket, holderEpoch);
        return new LinkConflictAnswer(CoreErrorCodes.Ok, NoDetails, pendingUntil, summary, fresh);
    }

    private static LinkConflictAnswer NotConflicted(string state) => new(IdentityErrors.LinkNotConflicted, LinkTakeOverRules.StateDetails(state));

    private byte[] Summarize(LinkConflictHolder holder)
    {
        if (_provider is null)
        {
            return [];
        }

        IMessage? message;
        try
        {
            message = _provider.Summarize(holder);
        }
        catch (Exception ex)
        {
            throw new GameServerException(
                CoreErrorCodes.Internal, $"Link conflict summary provider {_provider.GetType().FullName} threw (slice 028 FR-033).", ex);
        }

        var bytes = message?.ToByteArray() ?? [];
        return bytes.Length <= MaxSummaryBytes
            ? bytes
            : throw new GameServerException(
                CoreErrorCodes.Internal,
                $"Link conflict summary provider {_provider.GetType().FullName} returned {bytes.Length} bytes, above {MaxSummaryBytes} (slice 028 FR-033).");
    }
}

/// <summary>
/// Startup line for an unknown aggregate id in <see cref="ILinkConflictSummaryProvider.Reads"/> (slice 028 FR-033). The providers are
/// created inside <see cref="Check"/>, never with the check: when the game config did not load or loaded with errors they are not
/// created at all (a catalog one takes may not be built, and the config line is already in the report; same defect class as FG-065)
/// and one warning says so. Provision mode does not load the config: the providers are checked there only when all of them can be
/// created without it; when one needs the config or a catalog, one warning says so and none is checked.
/// </summary>
internal sealed class LinkConflictSummaryReadsCheck(IServiceProvider services) : IStartupCheck
{
    /// <summary>The platform's marker of "unavailable because the config or a catalog was not loaded" (<c>Unavailable.DataKey</c>, internal there).</summary>
    private const string UnavailableDataKey = "GameServer.Unavailable";

    private const string NotRun = "[module identity] link conflict summary provider: the Reads startup check did not run";

    public void Check(StartupCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var status = services.GetRequiredService<GameConfigStatus>();
        var provision = status.State == GameConfigState.NotLoaded;
        if (!provision && !status.DeclarationsPassed)
        {
            // No provider registered: nothing was skipped, so no line.
            if (services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ILinkConflictSummaryProvider)))
            {
                result.Warnings.Add(
                    $"{NotRun}: the game config did not load or has errors (reported above), so a catalog a provider takes may not be built. " +
                    "Fix: correct the config lines above; the check runs on the next start (FG-065).");
            }

            return;
        }

        ILinkConflictSummaryProvider[] providers;
        try
        {
            providers = [.. services.GetServices<ILinkConflictSummaryProvider>()];
        }
        catch (GameServerStartupException ex) when (provision && IsUnavailable(ex))
        {
            // Only a provider taking a declared catalog or the config (the platform marks those). Any other startup exception (a bad
            // setting of the provider, say) is a real fault and fails the run, as in serve mode.
            result.Warnings.Add(
                $"{NotRun} in provision mode: a provider could not be created: {string.Join(' ', ex.Violations)} " +
                "Fix: none in provision mode; the check runs when the host starts (FG-065).");
            return;
        }

        var registry = services.GetRequiredService<ModuleRegistry>();
        foreach (var provider in providers)
        {
            foreach (var id in provider.Reads ?? [])
            {
                if (!registry.Aggregates.ContainsKey(id))
                {
                    result.Errors.Add(
                        $"[module identity] link conflict summary provider {provider.GetType().FullName} reads unknown aggregate '{id}'. " +
                        "Fix: list registered aggregate ids in ILinkConflictSummaryProvider.Reads (slice 028 FR-033).");
                }
            }
        }
    }

    private static bool IsUnavailable(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data[UnavailableDataKey] is string)
            {
                return true;
            }
        }

        return false;
    }
}
