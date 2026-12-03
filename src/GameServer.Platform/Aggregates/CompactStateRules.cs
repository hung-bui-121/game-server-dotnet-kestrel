using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using GameServer.Aggregates;

namespace GameServer.Platform.Aggregates;

/// <summary>
/// What makes a state type unfit for <see cref="StateFormat.Compact"/> and can be told from the serializer's contract alone
/// (slice 019 FR-032, research R6): a <c>required</c> member (or <c>[JsonRequired]</c>) is left out when it holds its default and
/// reading the document back then throws. Shared by the startup check and the test kit's storage check.
/// </summary>
internal static class CompactStateRules
{
    /// <summary>
    /// The required members of <paramref name="stateType"/> and of every object type below it (through nullable, collection and
    /// dictionary values), as C# member names joined by '.'; each type is expanded once per path (cycles stop).
    /// </summary>
    public static IReadOnlyList<string> RequiredMembers(Type stateType)
    {
        ArgumentNullException.ThrowIfNull(stateType);
        var found = new List<string>();
        Visit(stateType, string.Empty, [], found);
        return found;
    }

    /// <summary>The startup line for a compact aggregate with required members; null when it has none.</summary>
    public static string? CheckRegistration(string owner, PlayerAggregateDescriptor aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (aggregate.StateFormat != StateFormat.Compact)
        {
            return null;
        }

        IReadOnlyList<string> required;
        try
        {
            required = RequiredMembers(aggregate.StateType);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return $"[module {owner}] aggregate '{aggregate.AggregateId}' is stored compact but its state type {aggregate.StateType.Name} has no " +
                   $"System.Text.Json contract ({ex.Message}). Fix: make the state type serializable (FR-030).";
        }

        return required.Count == 0
            ? null
            : $"[module {owner}] aggregate '{aggregate.AggregateId}' is stored compact but {aggregate.StateType.Name} has required member(s) " +
              $"{string.Join(", ", required)}: compact storage leaves a default value out and reading it back would fail. Fix: drop " +
              "'required' (give the member its type's default) or keep StateFormat.Standard (FR-032).";
    }

    private static void Visit(Type type, string path, HashSet<Type> enclosing, List<string> found)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var info = GameServerJson.CompactStorage.GetTypeInfo(type);
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary:
                Visit(info.ElementType!, path, enclosing, found);
                break;
            case JsonTypeInfoKind.Object when enclosing.Add(type):
                foreach (var property in info.Properties)
                {
                    var name = (property.AttributeProvider as MemberInfo)?.Name ?? property.Name;
                    var memberPath = path.Length == 0 ? name : path + "." + name;
                    if (property.IsRequired)
                    {
                        found.Add(memberPath);
                    }

                    Visit(property.PropertyType, memberPath, enclosing, found);
                }

                enclosing.Remove(type);
                break;
        }
    }
}
