namespace GameServer.Platform.Aggregates;

/// <summary>
/// Another player's aggregate state as the caller's code may see it (slice 028, the identity module's link conflict summary): a
/// client-visible aggregate loses its declared hidden members and goes through the host's <see cref="ClientStateFilters"/>, exactly as a
/// query handler reads another player (slice 020 review r1 M1, 027 review r1 M2); a server-only aggregate is returned whole, so only code
/// that declared it by id may ask (it never reaches the wire as state).
/// </summary>
public sealed class OtherPlayerStates(IHiddenStateMembers hidden, ClientStateFilters filters)
{
    /// <summary>A new state instance for <paramref name="loaded"/> (the default state when the aggregate does not exist).</summary>
    public object StateOf(LoadedAggregate loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var descriptor = loaded.Descriptor;
        if (!descriptor.ClientVisible)
        {
            return AggregateDocumentSerializer.DeserializeState(loaded.StateJson, descriptor);
        }

        var json = HiddenStateStripper.Strip(loaded.StateJson, descriptor.StateType, hidden.For(descriptor.AggregateId));
        return filters.Apply(descriptor.AggregateId, AggregateDocumentSerializer.DeserializeState(json, descriptor));
    }
}
