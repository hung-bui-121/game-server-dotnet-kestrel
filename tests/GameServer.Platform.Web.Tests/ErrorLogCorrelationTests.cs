using System.Collections.Concurrent;
using System.Net;
using GameServer.Modules.Economy.Protocol.V1;
using GameServer.Platform.Web.Middleware;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// v0.8.0 gate F2: the line <see cref="ExceptionMiddleware"/> logs for an error answer carries the client's <c>X-Request-Id</c> as
/// <c>RequestId</c>, like the lines of a successful request. It runs outside <see cref="CorrelationMiddleware"/>, whose scope has
/// ended by then, so the line used to carry only the host's request scope (the connection's trace identifier, e.g.
/// <c>0HNQHOAESSKBC:00000002</c>).
/// </summary>
public sealed class ErrorLogCorrelationTests
{
    private const string GrantRoute = "/api/v1/cheat/grant";

    [Fact]
    public async Task A_rejected_request_logs_the_clients_request_id()
    {
        var logs = new ScopeRecordingLoggerProvider();
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, services: s => s.AddSingleton<ILoggerProvider>(logs));
        var (player, _) = await host.NewPlayerAsync();
        var requestId = ProtobufHttp.NewRequestId();
        (await player.PostAsync(GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 1 }, requestId)).EnsureSuccessStatusCode();

        // Same request id, other bytes: the runner throws IDEMPOTENCY_PAYLOAD_MISMATCH (409) to ExceptionMiddleware.
        var mismatch = await player.PostAsync(GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 2 }, requestId);

        mismatch.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await mismatch.ReadErrorAsync()).Code.ShouldBe("IDEMPOTENCY_PAYLOAD_MISMATCH");
        var line = logs.Entries.Single(e =>
            e.Category == typeof(ExceptionMiddleware).FullName && e.Message.StartsWith("Request rejected with IDEMPOTENCY_PAYLOAD_MISMATCH", StringComparison.Ordinal));
        line.RequestId.ShouldBe(requestId);
    }

    /// <summary>Records each line with the innermost <c>RequestId</c> of its scopes (the value a structured sink keeps).</summary>
    private sealed class ScopeRecordingLoggerProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public ConcurrentQueue<(string Category, string Message, string? RequestId)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CategoryLogger(this, categoryName);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose()
        {
        }

        private string? InnermostRequestId()
        {
            string? requestId = null;

            // Outermost first: the last match is the innermost scope.
            _scopes.ForEachScope(
                (scope, _) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
                    {
                        foreach (var (key, value) in pairs)
                        {
                            if (key == "RequestId")
                            {
                                requestId = value?.ToString();
                            }
                        }
                    }
                },
                (object?)null);
            return requestId;
        }

        private sealed class CategoryLogger(ScopeRecordingLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => provider._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                provider.Entries.Enqueue((category, formatter(state, exception), provider.InnermostRequestId()));
        }
    }
}
