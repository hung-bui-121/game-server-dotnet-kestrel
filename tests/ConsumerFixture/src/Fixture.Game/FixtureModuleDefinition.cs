using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Queries;
using GameServer.Routing;

namespace Fixture.Game;

/// <summary>State of the player's note.</summary>
public sealed record NotesState
{
    public string Text { get; init; } = string.Empty;

    public int Saves { get; init; }
}

/// <summary>
/// Client-visible state of the player's card (section <c>card</c>, FG-028): a nested record list, a dictionary, a nullable member,
/// a <see cref="DateTimeOffset"/> sent as UTC milliseconds, and <see cref="InternalNote"/>, which stays on the server (hidden).
/// </summary>
public sealed record CardState
{
    public string Title { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, int> Counts { get; init; } = new Dictionary<string, int>();

    public IReadOnlyList<CardSlot> Slots { get; init; } = [];

    public string? Nickname { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; }

    /// <summary>Server-only note: never sent to the client (declared hidden on the wire mapper).</summary>
    public string InternalNote { get; init; } = string.Empty;
}

/// <summary>A slot of the card.</summary>
public sealed record CardSlot(string Item, DateTimeOffset UnlockEndUtc);

/// <summary>Game config file <c>notes.json</c>.</summary>
public sealed record NotesRules
{
    public int MaxLength { get; init; }
}

public sealed record SaveNote(string Text);

public sealed record SaveNoteResult(string Text, int Saves);

/// <summary>Game error codes: the first block of the game band (50000–89999).</summary>
public static class FixtureErrors
{
    public static readonly ErrorCode Unchanged = new(50001, "FIXTURE_UNCHANGED", 200, false, "The note is unchanged.");
    public static readonly ErrorCode TooLong = new(50002, "FIXTURE_TOO_LONG", 200, false, "The note is too long.");
    public static readonly ErrorCode PlayerUnavailable = new(50003, "FIXTURE_PLAYER_UNAVAILABLE", 200, false, "The player cannot be shown.");

    public static ErrorCodeSet All { get; } = new(50000, 50099, Unchanged, TooLong, PlayerUnavailable);
}

public sealed record CardTitleQuery(string PlayerId);

public sealed record CardTitleResult(string Title);

/// <summary>
/// Query <c>fixture.card_title</c> (slice 020): the title of any player's card, read by key with no transaction, receipt or write.
/// A deleted, purged or unknown player is the game's own code, never an account code.
/// </summary>
public sealed class CardTitleHandler : IQueryHandler<CardTitleQuery, CardTitleResult>
{
    public const string Operation = "fixture.card_title";

    public static QueryDescriptor Descriptor { get; } = new(Operation, reads: [FixtureModuleDefinition.CardAggregate], target: QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<CardTitleResult>> HandleAsync(IQueryContext context, CardTitleQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        var card = await context.ReadAsync<CardState>(request.PlayerId, FixtureModuleDefinition.CardAggregate, cancellationToken);
        return card.IsAvailable
            ? QueryOutcome<CardTitleResult>.Ok(new CardTitleResult(card.State.Title))
            : QueryOutcome<CardTitleResult>.Reject(FixtureErrors.PlayerUnavailable);
    }
}

public sealed class SaveNoteHandler : ICommandHandler<SaveNote, SaveNoteResult>
{
    public const string Operation = "fixture.save";

    public static CommandDescriptor Descriptor { get; } = new(Operation, touches: [FixtureModuleDefinition.NotesAggregate]);

    public ValueTask<CommandOutcome<SaveNoteResult>> HandleAsync(SaveNote request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var rules = context.Config.GetFile<NotesRules>(FixtureModuleDefinition.RulesFile);
        if (request.Text.Length > rules.MaxLength)
        {
            return ValueTask.FromResult(CommandOutcome<SaveNoteResult>.Reject(FixtureErrors.TooLong));
        }

        var notes = context.Get<NotesState>(FixtureModuleDefinition.NotesAggregate);
        if (notes.Text == request.Text)
        {
            return ValueTask.FromResult(CommandOutcome<SaveNoteResult>.Reject(FixtureErrors.Unchanged));
        }

        var next = notes with { Text = request.Text, Saves = notes.Saves + 1 };
        context.Set(FixtureModuleDefinition.NotesAggregate, next);
        return ValueTask.FromResult(CommandOutcome<SaveNoteResult>.Ok(new SaveNoteResult(next.Text, next.Saves)));
    }
}

/// <summary>HTTP routes of the game module (FG-026), declared in the business code next to the commands.</summary>
public static partial class FixtureRoutes
{
    public const string SaveTemplate = "/api/v1/fixture/save";

    public const string CardTemplate = "/api/v1/fixture/card";

    public const string CardTitleTemplate = "/api/v1/fixture/card-title";

    public static RouteDeclaration Save { get; } = RouteDeclaration.Command(SaveNoteHandler.Descriptor, SaveTemplate);

    /// <summary>The player's card (a plain read route: no command, returns the <c>card</c> section).</summary>
    public static RouteDeclaration Card { get; } = RouteDeclaration.Post("fixture.card", CardTemplate, SecurityProfile.Player);

    /// <summary>Any player's card title (a query route, slice 020: answered with a <c>QueryResponse</c>).</summary>
    public static RouteDeclaration CardTitle { get; } = RouteDeclaration.Query(CardTitleHandler.Descriptor, CardTitleTemplate);
}

public static class FixtureModuleDefinition
{
    public const string ModuleName = "fixture";
    public const string NotesAggregate = "notes";
    public const string CardAggregate = "card";
    public const string RulesFile = "notes.json";

    /// <summary>Compact state (slice 019 FR-030), guarded by the kit's StorageConformance check.</summary>
    public static PlayerAggregateDescriptor<NotesState> Aggregate { get; } =
        new(NotesAggregate, schemaVersion: 1, clientVisible: false, createDefault: () => new NotesState()) { StateFormat = StateFormat.Compact };

    /// <summary>Compact state (slice 019 FR-030), guarded by the kit's StorageConformance check.</summary>
    public static PlayerAggregateDescriptor<CardState> Card { get; } =
        new(CardAggregate, schemaVersion: 1, clientVisible: true, createDefault: () => new CardState()) { StateFormat = StateFormat.Compact };

    public static ModuleDescriptor Describe() => new()
    {
        Name = ModuleName,
        DependsOn = ["identity"],
        ConfigFiles = [ConfigFileDeclaration.Required(RulesFile, FixtureConfigRules.Notes)],
        Aggregates = [Aggregate, Card],
        Commands =
        [
            Command.Define<SaveNote, SaveNoteResult>(SaveNoteHandler.Descriptor).HandledBy<SaveNoteHandler>(),
            Command.Define<SetNoteCommand, SetNoteResult>(SetNoteHandler.Descriptor).HandledBy<SetNoteHandler>(),
        ],
        Queries = [Query.Define<CardTitleQuery, CardTitleResult>(CardTitleHandler.Descriptor).HandledBy<CardTitleHandler>()],
        Permissions = [FixturePermissions.NoteEdit],

        // Runs once per account, in the transaction that creates it (FG-015): the welcome note.
        AccountInitializers = [FixtureWelcomeInitializer.Registration],
        ErrorCodes = FixtureErrors.All,
        Routes = [FixtureRoutes.Save, FixtureRoutes.Card, FixtureRoutes.CardTitle, FixtureRoutes.NoteSet, FixtureRoutes.NotePresets],
    };
}

/// <summary>Content rules of <c>notes.json</c>, checked at every start and by the kit call in the game's tests (FG-018).</summary>
public static class FixtureConfigRules
{
    /// <summary>Rule <c>fixture.notes</c>: <c>maxLength</c> is an integer of at least 1.</summary>
    public static ConfigRule Notes { get; } = new("fixture.notes", CheckNotes);

    private static void CheckNotes(ConfigContext context) =>
        ConfigJson.RequiredInteger(
            context.Json(FixtureModuleDefinition.RulesFile),
            "maxLength",
            ConfigLocation.WholeFile,
            context.Problems,
            min: 1,
            fix: "set the longest note a player may save, at least 1");
}
