namespace GameServer.Modules.Identity;

/// <summary>
/// The game's display name for an account without one (slice 028 FR-070, FG-054), e.g. <c>"PLAYER_" + digits</c>. Pure and synchronous: it
/// runs inside the login's profile write. Every login of an account whose name is empty (its first login included) stores the
/// normalized result when it passes <see cref="DisplayNameRules"/> and <see cref="IDisplayNamePolicy"/>; an invalid result (or an
/// exception) leaves the name empty and the login succeeds. An empty string means "no default". Account initializers never write the
/// profile: this is the place for a starting name.
/// </summary>
public interface IDefaultDisplayName
{
    string For(string playerId);
}

/// <summary>The default registration: no starting name (logins are unchanged).</summary>
public sealed class NoDefaultDisplayName : IDefaultDisplayName
{
    public string For(string playerId) => string.Empty;
}
