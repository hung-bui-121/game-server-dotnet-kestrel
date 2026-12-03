using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Web.Aggregates;

namespace GameServer.TestKit;

/// <summary>
/// Compact storage conformance (slice 019 FR-032, research R6): whether a state type may be stored with
/// <c>StateFormat.Compact</c>, where a member equal to its type's default is left out of the document. Starting from a sample
/// with every member set (the wire check's sample, or the one passed), each member that can hold its default is set to it in turn,
/// written and read back through the compact format; a member that reads back different is reported (a member initializer such as
/// <c>int Level { get; init; } = 1</c>, or a constructor default), and so is every <c>required</c> member. A non-nullable reference
/// member is not set to null (it never holds it). No unit-test framework, no host: call
/// <see cref="StorageConformanceReport.ThrowIfFailed"/> from any test framework, on every build of the game's tests.
/// </summary>
public static class StorageConformance
{
    /// <summary>Checks <typeparamref name="TState"/>; <paramref name="sample"/> replaces the built sample (e.g. for a member type the kit cannot fill).</summary>
    public static StorageConformanceReport Check<TState>(TState? sample = null)
        where TState : class => Run(typeof(TState), sample);

    private static StorageConformanceReport Run(Type stateType, object? sample)
    {
        var findings = new List<StorageConformanceFinding>();
        var required = CompactStateRules.RequiredMembers(stateType);
        findings.AddRange(required.Select(path => new StorageConformanceFinding(
            StorageConformanceProblem.RequiredMember,
            path,
            "a required member left out at its default makes the read throw. Fix: drop 'required' (give it its type's default) or keep " +
            "StateFormat.Standard.")));

        var members = StateMembers.Of(stateType);
        var root = sample is null ? SampleDocument.Build(members) : SampleStates.ToJson(sample, stateType);
        var baseline = RoundTrip(stateType, root);
        if (baseline.Error is not null)
        {
            findings.Add(new StorageConformanceFinding(
                StorageConformanceProblem.SampleNotSerializable,
                string.Empty,
                $"the sample state cannot be built: {baseline.Error}. Fix: StorageConformance.Check(sample) with a state whose every member is set."));
            return new StorageConformanceReport(stateType, findings);
        }

        if (!baseline.Preserved)
        {
            findings.Add(new StorageConformanceFinding(
                StorageConformanceProblem.SampleNotPreserved,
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
                findings.Add(new StorageConformanceFinding(
                    StorageConformanceProblem.DefaultNotPreserved,
                    member.Path,
                    $"set to its default ({Text(defaultValue)}), the member is left out of the compact document and {outcome}. Fix: remove the " +
                    "member initializer or constructor default (the type's default must be the member's default), or keep StateFormat.Standard."));
            }
        }

        return new StorageConformanceReport(stateType, findings);
    }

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
