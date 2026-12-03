using GameServer.Platform.Aggregates;

namespace GameServer.TestKit;

/// <summary>
/// Compact storage conformance (slice 019 FR-032, research R6): whether a state type may be stored with
/// <c>StateFormat.Compact</c>, where a member equal to its type's default is left out of the document. Starting from a sample
/// with every member set (the wire check's sample, or the one passed), each member that can hold its default is set to it in turn,
/// written and read back through the compact format; a member that reads back different is reported (a member initializer such as
/// <c>int Level { get; init; } = 1</c>, or a constructor default), and so is every <c>required</c> member. A non-nullable reference
/// member is not set to null (it never holds it). The host runs the same check at startup for every compact aggregate (review r1
/// M6); here a sample can be passed for a member type the check cannot fill. No unit-test framework, no host: call
/// <see cref="StorageConformanceReport.ThrowIfFailed"/> from any test framework, on every build of the game's tests.
/// </summary>
public static class StorageConformance
{
    /// <summary>Checks <typeparamref name="TState"/>; <paramref name="sample"/> replaces the built sample (e.g. for a member type the kit cannot fill).</summary>
    public static StorageConformanceReport Check<TState>(TState? sample = null)
        where TState : class =>
        new(typeof(TState), CompactStorageCheck.Check(typeof(TState), sample).Select(ToFinding).ToArray());

    private static StorageConformanceFinding ToFinding(CompactStorageFinding finding) =>
        new(
            finding.Problem switch
            {
                CompactStorageProblem.DefaultNotPreserved => StorageConformanceProblem.DefaultNotPreserved,
                CompactStorageProblem.RequiredMember => StorageConformanceProblem.RequiredMember,
                CompactStorageProblem.SampleNotPreserved => StorageConformanceProblem.SampleNotPreserved,
                _ => StorageConformanceProblem.SampleNotSerializable,
            },
            finding.Path,
            finding.Message);
}
