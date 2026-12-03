using System.Text.Json;
using System.Text.Json.Nodes;

namespace GameServer.Platform.Aggregates;

/// <summary>
/// The members of an aggregate state that never leave the server (FG-027: declared hidden next to the wire mapper): C# member names
/// joined by '.', collection and dictionary elements transparent. A query removes them from another player's state before its
/// handler sees it (slice 020 review r1 M1). The web host answers from its wire mappers; empty for an aggregate without hidden members.
/// </summary>
public interface IHiddenStateMembers
{
    IReadOnlyList<string> For(string aggregateId);
}

/// <summary>Removes hidden members from stored state JSON, so the state deserializes with their default values (review r1 M1).</summary>
internal static class HiddenStateStripper
{
    /// <summary>
    /// <paramref name="stateJson"/> without the members at <paramref name="hiddenPaths"/> (unknown paths are ignored: the startup
    /// check reports them); the same array when there is nothing to remove.
    /// </summary>
    public static byte[] Strip(byte[] stateJson, Type stateType, IReadOnlyList<string> hiddenPaths)
    {
        ArgumentNullException.ThrowIfNull(stateJson);
        ArgumentNullException.ThrowIfNull(stateType);
        ArgumentNullException.ThrowIfNull(hiddenPaths);
        if (hiddenPaths.Count == 0 || JsonNode.Parse(stateJson) is not JsonObject root)
        {
            return stateJson;
        }

        var members = StateMembers.Of(stateType);
        foreach (var path in hiddenPaths)
        {
            Remove(root, members.Root, path.Split('.'), 0);
        }

        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    /// <summary>
    /// Why the member at <paramref name="path"/> cannot be removed before deserialization, or null when it comes back as its default:
    /// a <c>required</c> member fails the read, and a constructor parameter without a default value of a non-nullable reference type
    /// comes back null.
    /// </summary>
    public static string? Unstrippable(Type stateType, string path)
    {
        ArgumentNullException.ThrowIfNull(stateType);
        ArgumentNullException.ThrowIfNull(path);
        var members = StateMembers.Of(stateType);
        var lastDot = path.LastIndexOf('.');
        var parentType = stateType;
        if (lastDot > 0)
        {
            if (!members.Resolve(path[..lastDot], out var parent) || ObjectType(parent.Node) is not { } type)
            {
                return null;
            }

            parentType = type;
        }

        var name = path[(lastDot + 1)..];
        var property = GameServerJson.Options.GetTypeInfo(parentType).Properties
            .FirstOrDefault(p => string.Equals((p.AttributeProvider as System.Reflection.MemberInfo)?.Name ?? p.Name, name, StringComparison.Ordinal));
        return property switch
        {
            null => null,
            { IsRequired: true } => "is required",
            { AssociatedParameter: { HasDefaultValue: false, IsNullable: false } parameter } when !parameter.ParameterType.IsValueType =>
                "is a constructor parameter of a non-nullable reference type without a default value",
            _ => null,
        };
    }

    private static Type? ObjectType(StateNode node) => node switch
    {
        StateObject value => value.Type,
        StateNullable nullable => ObjectType(nullable.Inner),
        StateCollection collection => ObjectType(collection.Element),
        StateDictionary dictionary => ObjectType(dictionary.Value),
        _ => null,
    };

    private static void Remove(JsonNode? json, StateNode node, string[] segments, int index)
    {
        switch (node)
        {
            case StateNullable nullable:
                Remove(json, nullable.Inner, segments, index);
                return;
            case StateCollection collection when json is JsonArray array:
                foreach (var element in array)
                {
                    Remove(element, collection.Element, segments, index);
                }

                return;
            case StateDictionary dictionary when json is JsonObject entries:
                foreach (var entry in entries)
                {
                    Remove(entry.Value, dictionary.Value, segments, index);
                }

                return;
            case StateObject value when json is JsonObject obj:
                var member = value.Members.FirstOrDefault(m => string.Equals(m.Name, segments[index], StringComparison.Ordinal));
                if (member is null)
                {
                    return;
                }

                if (index == segments.Length - 1)
                {
                    obj.Remove(member.JsonName);
                }
                else
                {
                    Remove(obj[member.JsonName], member.Node, segments, index + 1);
                }

                return;
        }
    }
}
