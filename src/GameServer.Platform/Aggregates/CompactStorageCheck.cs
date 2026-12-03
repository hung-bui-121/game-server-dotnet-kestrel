using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GameServer.Platform.Aggregates;

/// <summary>What the compact storage check found wrong (slice 019 FR-032); the test kit's <c>StorageConformanceProblem</c> mirrors it.</summary>
internal enum CompactStorageProblem
{
    DefaultNotPreserved,
    RequiredMember,
    SampleNotPreserved,
    SampleNotSerializable,
}

/// <summary>
/// One finding: the problem, the member path (C# names joined by '.'; empty for the whole state) and the message with its fix.
/// <paramref name="Reason"/> is the serializer error of a <see cref="CompactStorageProblem.SampleNotSerializable"/> finding.
/// </summary>
internal sealed record CompactStorageFinding(CompactStorageProblem Problem, string Path, string Message, string? Reason = null);

/// <summary>
/// Compact storage round trip (slice 019 FR-032, research R6; review r1 M6: shared by the startup check and the test kit's
/// <c>StorageConformance</c>). Starting from a sample with every member set (built from the member tree, or the one passed), each
/// member that can hold its default is set to it in turn, written and read back through the compact format; a member that reads back
/// different is reported (a member initializer such as <c>int Level { get; init; } = 1</c>, or a constructor default), and so is
/// every <c>required</c> member. A non-nullable reference member is not set to null (it never holds it). A type the check cannot
/// build a sample of (a member type without a sample value, a type System.Text.Json cannot create) is one
/// <see cref="CompactStorageProblem.SampleNotSerializable"/> finding, never an exception.
/// </summary>
internal static class CompactStorageCheck
{
    /// <summary>Findings of the built sample per state type: the startup check runs on every host start (and many test hosts).</summary>
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<CompactStorageFinding>> BuiltSampleFindings = new();

    /// <summary>Checks <paramref name="stateType"/>; <paramref name="sample"/> replaces the built sample (e.g. for a member type without a sample value).</summary>
    public static IReadOnlyList<CompactStorageFinding> Check(Type stateType, object? sample = null)
    {
        ArgumentNullException.ThrowIfNull(stateType);
        return sample is null ? BuiltSampleFindings.GetOrAdd(stateType, type => Run(type, null)) : Run(stateType, sample);
    }

    private static List<CompactStorageFinding> Run(Type stateType, object? sample)
    {
        var findings = new List<CompactStorageFinding>();
        var required = CompactStateRules.RequiredMembers(stateType);
        findings.AddRange(required.Select(path => new CompactStorageFinding(
            CompactStorageProblem.RequiredMember,
            path,
            "a required member left out at its default makes the read throw. Fix: drop 'required' (give it its type's default) or keep " +
            "StateFormat.Standard.")));

        var members = StateMembers.Of(stateType);
        JsonNode? root;
        try
        {
            root = sample is null ? SampleStateDocument.Build(members) : SampleStates.ToJson(sample, stateType);
        }
        catch (Exception ex) when (IsSerializationFailure(ex))
        {
            findings.Add(NotSerializable($"{ex.GetType().Name}: {ex.Message}"));
            return findings;
        }

        var baseline = RoundTrip(stateType, root);
        if (baseline.Error is not null)
        {
            findings.Add(NotSerializable(baseline.Error));
            return findings;
        }

        if (!baseline.Preserved)
        {
            findings.Add(new CompactStorageFinding(
                CompactStorageProblem.SampleNotPreserved,
                string.Empty,
                $"the sample with every member set reads back different: {baseline.Detail}. Fix: keep times in UTC at millisecond precision, " +
                "or keep StateFormat.Standard."));
        }

        foreach (var (owner, member) in Members(members.Root))
        {
            if (required.Contains(member.Path, StringComparer.Ordinal) || !CanHoldDefault(owner, member))
            {
                continue;
            }

            var changed = root!.DeepClone();
            var places = Owners(members.Root, changed, member);
            if (places.Count == 0)
            {
                // The member sits below a null or empty value of a supplied sample: nothing to set.
                continue;
            }

            var defaultValue = DefaultJson(member.Node.Type);
            foreach (var place in places)
            {
                place[member.JsonName] = defaultValue?.DeepClone();
            }

            var result = RoundTrip(stateType, changed);
            if (result.Error is not null || !result.Preserved)
            {
                var outcome = result.Error is null ? $"reads back as {ReadBack(members.Root, result.ReadBack, member)}" : $"does not read back: {result.Error}";
                findings.Add(new CompactStorageFinding(
                    CompactStorageProblem.DefaultNotPreserved,
                    member.Path,
                    $"set to its default ({Text(defaultValue)}), the member is left out of the compact document and {outcome}. Fix: remove the " +
                    "member initializer or constructor default (the type's default must be the member's default), or keep StateFormat.Standard."));
            }
        }

        return findings;
    }

    private static CompactStorageFinding NotSerializable(string error) => new(
        CompactStorageProblem.SampleNotSerializable,
        string.Empty,
        $"the sample state cannot be built: {error}. Fix: StorageConformance.Check(sample) with a state whose every member is set.",
        error);

    /// <summary>A value-type member holds its default; a reference member only when it is declared nullable (it may hold null).</summary>
    private static bool CanHoldDefault(Type owner, StateMember member)
    {
        if (member.Node.Type.IsValueType)
        {
            return true;
        }

        var property = GameServerJson.Options.GetTypeInfo(owner).Properties.First(p => p.Name == member.JsonName);
        return property.IsSetNullable;
    }

    /// <summary>JSON of the type's default: null for a reference or nullable type, else the default value as the document writes it.</summary>
    private static JsonNode? DefaultJson(Type type) =>
        !type.IsValueType || Nullable.GetUnderlyingType(type) is not null
            ? null
            : JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, GameServerJson.Options);

    /// <summary>
    /// The state of <paramref name="json"/> (read as the standard format reads it), written and read back through the compact
    /// format; preserved when both give the same standard JSON.
    /// </summary>
    private static RoundTripResult RoundTrip(Type stateType, JsonNode? json)
    {
        object state;
        try
        {
            state = json.Deserialize(stateType, GameServerJson.Options) ?? throw new JsonException("the document deserializes to null");
        }
        catch (Exception ex) when (IsSerializationFailure(ex))
        {
            return new RoundTripResult(false, null, string.Empty, $"{ex.GetType().Name}: {ex.Message}");
        }

        var expected = JsonSerializer.SerializeToNode(state, stateType, GameServerJson.Options);
        var stored = JsonSerializer.SerializeToUtf8Bytes(state, stateType, GameServerJson.CompactStorage);
        try
        {
            var back = JsonSerializer.Deserialize(stored, stateType, GameServerJson.CompactStorage);
            var actual = JsonSerializer.SerializeToNode(back, stateType, GameServerJson.Options);
            var preserved = JsonNode.DeepEquals(expected, actual);
            return new RoundTripResult(preserved, actual, preserved ? string.Empty : $"wrote {Text(expected)}, read {Text(actual)}", null);
        }
        catch (Exception ex) when (IsSerializationFailure(ex))
        {
            return new RoundTripResult(false, null, string.Empty, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsSerializationFailure(Exception exception) =>
        exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException;

    /// <summary>Every member of the tree with the object type that declares it, depth first.</summary>
    private static IEnumerable<(Type Owner, StateMember Member)> Members(StateNode node)
    {
        switch (node)
        {
            case StateObject value:
                foreach (var member in value.Members)
                {
                    yield return (value.Type, member);
                    foreach (var nested in Members(member.Node))
                    {
                        yield return nested;
                    }
                }

                break;
            case StateNullable nullable:
                foreach (var nested in Members(nullable.Inner))
                {
                    yield return nested;
                }

                break;
            case StateCollection collection:
                foreach (var nested in Members(collection.Element))
                {
                    yield return nested;
                }

                break;
            case StateDictionary dictionary:
                foreach (var nested in Members(dictionary.Value))
                {
                    yield return nested;
                }

                break;
        }
    }

    /// <summary>The JSON objects that hold <paramref name="target"/> in <paramref name="json"/> (every element and entry).</summary>
    private static List<JsonObject> Owners(StateNode node, JsonNode? json, StateMember target)
    {
        var owners = new List<JsonObject>();
        Collect(node, json, target, owners);
        return owners;
    }

    private static void Collect(StateNode node, JsonNode? json, StateMember target, List<JsonObject> owners)
    {
        switch (node)
        {
            case StateObject value when json is JsonObject members:
                foreach (var member in value.Members)
                {
                    if (ReferenceEquals(member, target))
                    {
                        owners.Add(members);
                    }
                    else
                    {
                        Collect(member.Node, members[member.JsonName], target, owners);
                    }
                }

                break;
            case StateNullable nullable:
                Collect(nullable.Inner, json, target, owners);
                break;
            case StateCollection collection when json is JsonArray elements:
                foreach (var element in elements)
                {
                    Collect(collection.Element, element, target, owners);
                }

                break;
            case StateDictionary dictionary when json is JsonObject entries:
                foreach (var (_, entry) in entries)
                {
                    Collect(dictionary.Value, entry, target, owners);
                }

                break;
        }
    }

    /// <summary>The value the first holder of <paramref name="target"/> read back.</summary>
    private static string ReadBack(StateNode root, JsonNode? actual, StateMember target)
    {
        var owners = Owners(root, actual, target);
        return owners.Count == 0 ? "a state without it" : Text(owners[0][target.JsonName]);
    }

    private static string Text(JsonNode? json) => json?.ToJsonString() ?? "null";

    private sealed record RoundTripResult(bool Preserved, JsonNode? ReadBack, string Detail, string? Error);
}
