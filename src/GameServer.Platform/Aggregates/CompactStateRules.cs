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
    /// check cannot build a sample of the state type. The round trip starts from <see cref="PlayerAggregateDescriptor.CompactSample"/>
    /// when the registration gives one (review r2 m2). Empty for a standard aggregate or a state type that passes.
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
        if (!TryGetSample(aggregate, prefix, out var sample, out var sampleLine))
        {
            return [sampleLine];
        }

        if (required.Count > 0)
        {
            lines.Add(
                $"{prefix} {type} has required member(s) {string.Join(", ", required)}: compact storage leaves a default value out and reading " +
                "it back would fail. Fix: drop 'required' (give the member its type's default) or keep StateFormat.Standard (FR-032).");
        }

        foreach (var finding in CompactStorageCheck.Check(aggregate.StateType, sample).Where(f => f.Problem != CompactStorageProblem.RequiredMember))
        {
            lines.Add(finding.Problem switch
            {
                CompactStorageProblem.DefaultNotPreserved => $"{prefix} {type}.{finding.Path} does not survive it: {finding.Message.TrimEnd('.')} (FR-032).",
                CompactStorageProblem.SampleNotPreserved => $"{prefix} {type} does not survive it: {finding.Message.TrimEnd('.')} (FR-032).",
                _ when sample is not null =>
                    $"{prefix} its CompactSample of {type} cannot be written and read back ({finding.Reason}), so its compact round trip is " +
                    "unverified. Fix: give a CompactSample with every member set that System.Text.Json can write, or keep StateFormat.Standard (FR-032).",
                _ => $"{prefix} the startup check cannot build a sample of {type} ({finding.Reason}), so its compact round trip is unverified. " +
                     "Fix: set CompactSample on the descriptor (a state with every member set), keep StateFormat.Standard, or use member types " +
                     "StorageConformance.Check<TState>() can fill (FR-032).",
            });
        }

        return lines;
    }

    /// <summary>
    /// The registration's <see cref="PlayerAggregateDescriptor.CompactSample"/> (null when it gives none); false with the startup line
    /// when the factory throws or returns something other than a state of the aggregate's type.
    /// </summary>
    private static bool TryGetSample(PlayerAggregateDescriptor aggregate, string prefix, out object? sample, out string line)
    {
        sample = null;
        line = string.Empty;
        if (aggregate.CompactSample is not { } factory)
        {
            return true;
        }

        try
        {
            sample = factory();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            line = $"{prefix} its CompactSample threw {ex.GetType().Name}: {ex.Message}. Fix: make CompactSample return a state with every member set (FR-032).";
            return false;
        }

        if (!aggregate.StateType.IsInstanceOfType(sample))
        {
            line = $"{prefix} its CompactSample returned {sample?.GetType().Name ?? "null"}, not a {aggregate.StateType.Name}. " +
                "Fix: make CompactSample return a state of the aggregate's type with every member set (FR-032).";
            return false;
        }

        return true;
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
