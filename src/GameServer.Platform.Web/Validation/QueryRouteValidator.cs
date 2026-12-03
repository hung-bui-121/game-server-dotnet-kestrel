using GameServer.Platform.Web.Routing;
using GameServer.Queries;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GameServer.Platform.Web.Validation;

/// <summary>
/// Checks every query route (<see cref="QueryOperationMetadata"/>) against the registered queries before traffic (slice 020, FR-010):
/// the operation is a registered query (a command's operation is reported too) and the route's security profile is the query's.
/// Registered queries without a route are not reported, as for commands.
/// </summary>
public static class QueryRouteValidator
{
    public static IReadOnlyList<string> Validate(
        IEnumerable<Endpoint> endpoints,
        IReadOnlyDictionary<string, QueryRegistration> queries,
        IReadOnlySet<string> commandOperations)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentNullException.ThrowIfNull(commandOperations);
        var errors = new List<string>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var operation = endpoint.Metadata.GetMetadata<QueryOperationMetadata>()?.Operation;
            if (operation is null)
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"];
            var label = $"{string.Join(",", methods)} /{(endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/')}";
            if (!queries.TryGetValue(operation, out var query))
            {
                errors.Add(commandOperations.Contains(operation)
                    ? $"[endpoint {label}] runs query '{operation}' which is a command. " +
                      "Fix: declare the route with RouteDeclaration.Command and map it with MapPlayerCommand, or register a query (FR-010)."
                    : $"[endpoint {label}] runs query '{operation}' which no registered module declares. " +
                      "Fix: add the query to its module's ModuleDescriptor.Queries and AddModule that module (FR-010).");
                continue;
            }

            // A route with zero or several profiles is already reported by EndpointSecurityValidator.
            var profiles = endpoint.Metadata.GetOrderedMetadata<SecurityProfileMetadata>();
            if (profiles.Count == 1 && profiles[0].Profile != query.Descriptor.Profile)
            {
                errors.Add(
                    $"[endpoint {label}] has profile {profiles[0].Profile} but runs query '{operation}' declared with profile {query.Descriptor.Profile}. " +
                    "Fix: map queries with MapPlayerQuery (SEC-08).");
            }
        }

        return errors;
    }
}
