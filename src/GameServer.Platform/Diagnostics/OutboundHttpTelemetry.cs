namespace GameServer.Platform.Diagnostics;

/// <summary>
/// What an outbound HTTP request tells telemetry about itself. A request whose URL carries a secret (the Google purchase token is a path
/// segment) sets <see cref="RedactedUrl"/>; the HttpClient tracing of <c>AddObservability</c> then records that URL instead of the real
/// one. HttpClient logging is separate: the named client of such a request is registered with <c>RemoveAllLoggers()</c>.
/// </summary>
public static class OutboundHttpTelemetry
{
    /// <summary>The absolute URL to record for the request in place of its real one, the secret part replaced by a fixed word.</summary>
    public static readonly HttpRequestOptionsKey<string> RedactedUrl = new("GameServer.RedactedUrl");
}
