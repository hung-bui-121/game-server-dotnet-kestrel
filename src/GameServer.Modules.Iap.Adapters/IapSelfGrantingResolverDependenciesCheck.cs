using GameServer.Platform;
using GameServer.Platform.Registry;

namespace GameServer.Modules.Iap;

/// <summary>
/// 024 review N2: the constructor rule of command scope resolvers (slice 024 FR-009, the query-handler rule) applied to the concrete
/// self-granting resolver. The registry checks <see cref="IapPurchaseScope"/>, which takes the resolver as <c>IIapSelfGrantingResolver</c>,
/// an interface the walk cannot follow before DI exists; the module knows the concrete type, so it checks it here. The resolver plans
/// the request's scope before the transaction and grants inside it through its context: a store, runner, writer or the provider in its
/// constructor would bypass both. One error line per refused parameter; static (no config), so it also runs in provision mode.
/// </summary>
internal sealed class IapSelfGrantingResolverDependenciesCheck(Type resolverType) : IStartupCheck
{
    public void Check(StartupCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var (parameter, how) in ConstructorDependencies.Refused(resolverType))
        {
            result.Errors.Add(
                $"[module iap] self-granting resolver {resolverType.FullName} takes {ConstructorDependencies.Display(parameter.ParameterType)} " +
                $"'{parameter.Name}'{how}: Plan reads config only (before the transaction) and GrantAsync writes only through its context. " +
                "Fix: inject only services that never reach the store; write through the ICommandContext GrantAsync receives (FG-057).");
        }
    }
}
