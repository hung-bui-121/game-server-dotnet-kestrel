using System.Text.Json.Nodes;

namespace GameServer.Platform.Aggregates;

/// <summary>
/// The JSON document of a sample state built from its member tree (data-model §7.2): two elements per collection, two entries per
/// dictionary, a distinct ordinal per leaf. Shared by the startup compact storage check and the test kit's wire and storage checks.
/// </summary>
internal static class SampleStateDocument
{
    /// <summary>Elements per collection and entries per dictionary in a built sample; the wire check perturbs the first and the last.</summary>
    private const int SampleCount = 2;

    /// <summary>Enum samples outside any collection or dictionary take the first non-zero value.</summary>
    private const int RootPosition = 1;

    public static JsonNode? Build(StateMembers members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var ordinal = 0;
        return Build(members.Root, ref ordinal, RootPosition);
    }

    /// <summary>
    /// <paramref name="position"/> is the 1-based index of the innermost collection element or dictionary entry being built; enum
    /// samples use it (see <see cref="SampleStates.Sample"/>), every other leaf the running ordinal.
    /// </summary>
    private static JsonNode? Build(StateNode node, ref int ordinal, int position)
    {
        switch (node)
        {
            case StateObject value:
                var members = new JsonObject();
                foreach (var member in value.Members)
                {
                    members[member.JsonName] = Build(member.Node, ref ordinal, position);
                }

                return members;
            case StateNullable nullable:
                return Build(nullable.Inner, ref ordinal, position);
            case StateCollection collection:
                var elements = new JsonArray();
                for (var i = 1; i <= SampleCount; i++)
                {
                    elements.Add(Build(collection.Element, ref ordinal, i));
                }

                return elements;
            case StateDictionary dictionary:
                // An enum key with a single non-zero value has one sample key, so its two entries collapse into one.
                var entries = new JsonObject();
                for (var i = 1; i <= SampleCount; i++)
                {
                    if (SampleStates.KeySample(dictionary.KeyType, ++ordinal, i) is { } key)
                    {
                        entries[SampleStates.KeyToJson(key, dictionary.KeyType)] = Build(dictionary.Value, ref ordinal, i);
                    }
                }

                return entries;
            case StateLeaf leaf:
                var sample = SampleStates.Sample(leaf.Type, ++ordinal, position);
                return sample is null ? null : SampleStates.ToJson(sample, leaf.Type);
            default:
                return null;
        }
    }
}
