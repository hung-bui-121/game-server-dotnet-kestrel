using System.ComponentModel;
using GameServer.Commands;

namespace GameServer.Platform.Commands;

/// <summary>
/// The one rule of a per-request command scope against the command's bound (slice 024 FR-004, FR-005), shared by the runner, the test
/// kit's double and module startup checks (the IAP self-granting products check), so a run-time violation, a kit failure and a startup
/// line read the same. Scope Touches: non-null, 1..<see cref="CommandDescriptor.MaxTouches"/>, distinct, each in the bound's Touches.
/// Scope Reads: non-null, distinct, none in the scope's Touches, each in the bound's Touches ∪ Reads. The effective lists keep the bound's
/// order (Touches; Touches-then-Reads), so the keys read and the receipt never depend on the order a resolver returns.
/// </summary>
/// <remarks>
/// A framework helper, public only because the framework's own module adapters (the IAP startup check) have no access to Platform
/// internals (024 review N6). It is not a module extension point: a module scopes a command with <c>.ScopedBy&lt;T&gt;()</c> and an
/// <see cref="ICommandScopeResolver{TRequest}"/>, and the runner applies this rule.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CommandScopes
{
    /// <summary>Message template of the violation line (category <c>GameServer.Commands</c>); <see cref="Violation"/> renders it.</summary>
    internal const string LineTemplate =
        "Command {Operation} scope from {ResolverType} is outside its declared bound: {Problem}. Fix: return only aggregates the command " +
        "declares, or declare the aggregate in the command's Touches/Reads (DAT-09).";

    /// <summary>
    /// The effective descriptor of <paramref name="scope"/> within <paramref name="bound"/> (same operation, claim count, profile and
    /// permission), or null with <paramref name="problem"/> naming the offending id(s), the scope and the bound.
    /// </summary>
    public static CommandDescriptor? TryApply(CommandDescriptor bound, CommandScope? scope, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(bound);
        problem = Problem(bound, scope);
        if (problem is not null)
        {
            problem += $" (scope {Describe(scope?.Touches, scope?.Reads)}; bound {Describe(bound.Touches, bound.Reads)})";
            return null;
        }

        var touches = bound.Touches.Where(id => scope!.Touches.Contains(id, StringComparer.Ordinal)).ToArray();
        var reads = bound.Touches.Concat(bound.Reads).Distinct(StringComparer.Ordinal).Where(id => scope!.Reads.Contains(id, StringComparer.Ordinal)).ToArray();
        return new CommandDescriptor(bound.Operation, touches, reads, bound.MaxClaimMarkers, bound.Profile, bound.Permission);
    }

    /// <summary>The violation line of <paramref name="problem"/> (from <see cref="TryApply"/>) for <paramref name="resolverType"/>.</summary>
    public static string Violation(string operation, Type resolverType, string problem)
    {
        ArgumentNullException.ThrowIfNull(resolverType);
        return LineTemplate
            .Replace("{Operation}", operation, StringComparison.Ordinal)
            .Replace("{ResolverType}", resolverType.FullName, StringComparison.Ordinal)
            .Replace("{Problem}", problem, StringComparison.Ordinal);
    }

    private static string? Problem(CommandDescriptor bound, CommandScope? scope)
    {
        if (scope is null)
        {
            return "the resolver returned no scope";
        }

        if (scope.Touches is null)
        {
            return "Touches is null";
        }

        if (scope.Reads is null)
        {
            return "Reads is null";
        }

        if (scope.Touches.Count is < 1 or > CommandDescriptor.MaxTouches)
        {
            return $"Touches holds {scope.Touches.Count} aggregates (1..{CommandDescriptor.MaxTouches})";
        }

        var boundAll = bound.Touches.Concat(bound.Reads).ToHashSet(StringComparer.Ordinal);
        return Repeated(scope.Touches, "Touches")
            ?? Outside(scope.Touches, bound.Touches.ToHashSet(StringComparer.Ordinal), "Touches", "the bound's Touches")
            ?? Repeated(scope.Reads, "Reads")
            ?? scope.Reads.Where(id => scope.Touches.Contains(id, StringComparer.Ordinal)).Select(id => $"'{id}' is in both Touches and Reads").FirstOrDefault()
            ?? Outside(scope.Reads, boundAll, "Reads", "the bound's Touches or Reads");
    }

    private static string? Repeated(IReadOnlyList<string> ids, string list) =>
        ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"{list} repeats '{g.Key}'").FirstOrDefault();

    private static string? Outside(IReadOnlyList<string> ids, HashSet<string> allowed, string list, string where)
    {
        var outside = ids.Where(id => id is null || !allowed.Contains(id)).Select(id => $"'{id ?? "null"}'").ToArray();
        return outside.Length == 0 ? null : $"{list} {string.Join(", ", outside)} not in {where}";
    }

    /// <summary><c>Touches [a, b], Reads [r]</c>: how the scope lines and the context's FR-007 suffix name a set.</summary>
    internal static string Describe(IReadOnlyList<string>? touches, IReadOnlyList<string>? reads) =>
        $"Touches {List(touches)}, Reads {List(reads)}";

    private static string List(IReadOnlyList<string>? ids) => ids is null ? "null" : $"[{string.Join(", ", ids.Select(id => id ?? "null"))}]";
}
