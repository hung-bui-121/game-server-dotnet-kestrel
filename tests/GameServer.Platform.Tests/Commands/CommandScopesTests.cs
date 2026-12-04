using GameServer.Actors;
using GameServer.Commands;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>Slice 024 T011 (FR-004, FR-005): the scope rule against the bound and the effective descriptor.</summary>
public sealed class CommandScopesTests
{
    private const string A = ScopeModule.A;
    private const string B = ScopeModule.B;
    private const string C = ScopeModule.C;
    private const string R = ScopeModule.R;
    private const string S = ScopeModule.S;

    private static readonly CommandDescriptor Bound = new(
        ScopeModule.Operation, touches: [A, B, C], reads: [R, S], maxClaimMarkers: 2, profile: SecurityProfile.Gm, permission: "scope.edit");

    [Fact]
    public void A_subset_gives_an_effective_descriptor_with_the_bound_settings()
    {
        var effective = CommandScopes.TryApply(Bound, new CommandScope([A], [R]), out var problem);

        problem.ShouldBeNull();
        effective.ShouldNotBeNull();
        effective.Operation.ShouldBe(Bound.Operation);
        effective.Touches.ShouldBe([A]);
        effective.Reads.ShouldBe([R]);
        effective.MaxClaimMarkers.ShouldBe(2);
        effective.Profile.ShouldBe(SecurityProfile.Gm);
        effective.Permission.ShouldBe("scope.edit");
    }

    [Fact]
    public void The_effective_lists_keep_the_bound_order()
    {
        var effective = CommandScopes.TryApply(Bound, new CommandScope([C, A], [S, B, R]), out _)!;

        effective.Touches.ShouldBe([A, C]);
        effective.Reads.ShouldBe([B, R, S], "Reads in the bound's Touches-then-Reads order");
    }

    [Fact]
    public void A_bound_touch_may_be_read_only_in_a_scope()
    {
        CommandScopes.TryApply(Bound, new CommandScope([A], [B]), out _)!.Reads.ShouldBe([B]);
    }

    [Theory]
    [InlineData("null-touches", "Touches is null")]
    [InlineData("null-reads", "Reads is null")]
    [InlineData("empty", "Touches holds 0 aggregates (1..4)")]
    [InlineData("five", "Touches holds 5 aggregates (1..4)")]
    [InlineData("repeated-touch", "Touches repeats 'scope_a'")]
    [InlineData("touch-is-a-bound-read", "Touches 'scope_r' not in the bound's Touches")]
    [InlineData("touch-unknown", "Touches 'other' not in the bound's Touches")]
    [InlineData("read-outside", "Reads 'other' not in the bound's Touches or Reads")]
    [InlineData("read-in-touches", "'scope_a' is in both Touches and Reads")]
    [InlineData("repeated-read", "Reads repeats 'scope_r'")]
    public void A_scope_outside_the_bound_is_refused_with_one_line_naming_everything(string name, string expected)
    {
        var scope = name switch
        {
            "null-touches" => new CommandScope(null!, [R]),
            "null-reads" => new CommandScope([A], null!),
            "empty" => new CommandScope([], []),
            "five" => new CommandScope([A, B, C, "x", "y"], []),
            "repeated-touch" => new CommandScope([A, A], []),
            "touch-is-a-bound-read" => new CommandScope([R], []),
            "touch-unknown" => new CommandScope(["other"], []),
            "read-outside" => new CommandScope([A], ["other"]),
            "read-in-touches" => new CommandScope([A], [A]),
            "repeated-read" => new CommandScope([A], [R, R]),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        CommandScopes.TryApply(Bound, scope, out var problem).ShouldBeNull();

        var line = CommandScopes.Violation(Bound.Operation, typeof(ScopeProbeResolver), problem!);
        line.ShouldStartWith(
            $"Command scope.run scope from {typeof(ScopeProbeResolver).FullName} is outside its declared bound: {expected} (scope Touches ");
        line.ShouldContain("; bound Touches [scope_a, scope_b, scope_c], Reads [scope_r, scope_s])");
        line.ShouldEndWith(
            ". Fix: return only aggregates the command declares, or declare the aggregate in the command's Touches/Reads (DAT-09).");
    }

    [Fact]
    public void A_null_scope_is_refused()
    {
        CommandScopes.TryApply(Bound, null, out var problem).ShouldBeNull();

        problem.ShouldBe("the resolver returned no scope (scope Touches null, Reads null; bound Touches [scope_a, scope_b, scope_c], Reads [scope_r, scope_s])");
    }

    [Fact]
    public void The_line_names_the_scope_as_returned()
    {
        CommandScopes.TryApply(Bound, new CommandScope([B, "x"], [S]), out var problem);

        problem.ShouldBe(
            "Touches 'x' not in the bound's Touches (scope Touches [scope_b, x], Reads [scope_s]; bound Touches [scope_a, scope_b, scope_c], " +
            "Reads [scope_r, scope_s])");
    }
}
