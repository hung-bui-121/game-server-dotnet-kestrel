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

    /// <summary>
    /// The startup lines of a compact aggregate (review r1 M6): one for its required members, then one per member that does not
    /// survive the compact round trip of <see cref="CompactStorageCheck"/> (an initializer or constructor default), or one when the
    /// check cannot build a sample of the state type. Empty for a standard aggregate or a state type that passes.
    /// </summary>
    public static IReadOnlyList<string> CheckRegistration(string owner, PlayerAggregateDescriptor aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (aggregate.StateFormat != StateFormat.Compact)
        {
            return [];
        }

        var prefix = $"[module {owner}] aggregate '{aggregate.AggregateId}' is stored compact but";
        var type = aggregate.StateType.Name;
        IReadOnlyList<string> required;
        try
        {
            required = RequiredMembers(aggregate.StateType);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return [$"{prefix} its state type {type} has no System.Text.Json contract ({ex.Message}). Fix: make the state type serializable (FR-030)."];
        }

        var lines = new List<string>();
        if (required.Count > 0)
        {
            lines.Add(
                $"{prefix} {type} has required member(s) {string.Join(", ", required)}: compact storage leaves a default value out and reading " +
                "it back would fail. Fix: drop 'required' (give the member its type's default) or keep StateFormat.Standard (FR-032).");
        }

        foreach (var finding in CompactStorageCheck.Check(aggregate.StateType).Where(f => f.Problem != CompactStorageProblem.RequiredMember))
        {
            lines.Add(finding.Problem switch
            {
                CompactStorageProblem.DefaultNotPreserved => $"{prefix} {type}.{finding.Path} does not survive it: {finding.Message.TrimEnd('.')} (FR-032).",
                CompactStorageProblem.SampleNotPreserved => $"{prefix} {type} does not survive it: {finding.Message.TrimEnd('.')} (FR-032).",
                _ => $"{prefix} the startup check cannot build a sample of {type} ({finding.Reason}), so its compact round trip is unverified. " +
                     "Fix: keep StateFormat.Standard, or use member types StorageConformance.Check<TState>() can fill (FR-032).",
            });
        }

        return lines;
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
