using System.Diagnostics;
using System.Security.Cryptography;
using GameServer.Modules.Iap;
using GameServer.Platform;
using GameServer.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace GameServer.Observability.Tests;

/// <summary>
/// The Google purchase token is a path segment of the verifier's request URL. The request carries
/// <c>OutboundHttpTelemetry.RedactedUrl</c>, and the HttpClient tracing of <c>AddObservability</c> records that URL: the token is in no
/// span tag, span name or metric tag. The request goes over a real socket (the HttpClient span comes from the socket handler).
/// </summary>
public sealed class OutboundUrlRedactionTests
{
    private const string Marker = "PURCHASE-T0KEN-41c9ab";

    [Fact]
    public async Task A_google_purchase_request_leaves_its_token_in_no_span_and_no_metric()
    {
        await using var google = await StartGoogleAsync();
        var baseUri = google.Urls.Single();
        await using var observed = await ObservedHost.StartAsync();
        using var rsa = RSA.Create(2048);
        var options = new IapOptions
        {
            Google = new GoogleOptions
            {
                PackageName = "com.example.sample",
                ServiceAccountEmail = "verifier@example-project.iam.gserviceaccount.com",
                ServiceAccountPrivateKeyPem = rsa.ExportPkcs8PrivateKeyPem(),
                TokenUri = baseUri + "/token",
                ApiBaseUri = baseUri,
            },
        };
        using var verifier = new GooglePlayReceiptVerifier(
            observed.Host.Services.GetRequiredService<IHttpClientFactory>(),
            Microsoft.Extensions.Options.Options.Create(options),
            observed.Host.Services.GetRequiredService<GameServerOptions>(),
            observed.Host.Services.GetRequiredService<IClock>(),
            NullLogger<GooglePlayReceiptVerifier>.Instance);

        (await verifier.VerifyAsync("gems_100", Marker, CancellationToken.None)).Valid.ShouldBeTrue();

        var redacted = $"{baseUri}/androidpublisher/v3/applications/com.example.sample/purchases/products/gems_100/tokens/REDACTED";
        var activities = await observed.ActivitiesOnceAsync(a => Equals(a.GetTagItem("url.full"), redacted));
        activities.ShouldContain(a => a.Source.Name == "System.Net.Http" && Equals(a.GetTagItem("url.full"), redacted), "the purchase request has a span");

        // The stand-in Google server runs in this process, so its own server span (with the real path) is captured too: not the host's.
        var port = new Uri(baseUri).Port;
        foreach (var activity in activities.Where(a => !(a.Kind == ActivityKind.Server && Equals(a.GetTagItem("server.port"), port))))
        {
            Text(activity).Contains(Marker, StringComparison.Ordinal).ShouldBeFalse($"span '{activity.DisplayName}' must not carry the purchase token");
        }

        var metrics = await observed.FlushMetricsAsync(["http.client.request.duration"]);
        metrics.ShouldContain(m => m.Name == "http.client.request.duration");
        foreach (var metric in metrics)
        {
            foreach (var point in metric.MetricPoints)
            {
                foreach (var tag in point.Tags)
                {
                    $"{tag.Value}".Contains(Marker, StringComparison.Ordinal).ShouldBeFalse($"metric {metric.Name} tag {tag.Key} must not carry the purchase token");
                }
            }
        }
    }

    /// <summary>Everything an exporter sends of a span: its names, tags, events and links.</summary>
    private static string Text(Activity activity) =>
        string.Join(
            ' ',
            new[] { activity.DisplayName, activity.OperationName, activity.StatusDescription }
                .Concat(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"))
                .Concat(activity.Baggage.Select(b => $"{b.Key}={b.Value}"))
                .Concat(activity.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name}:{t.Key}={t.Value}"))));

    /// <summary>A loopback server answering as Google's OAuth and <c>purchases.products.get</c> endpoints.</summary>
    private static async Task<WebApplication> StartGoogleAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/token", () => Results.Json(new { access_token = "at", expires_in = 3600 }));
        app.MapGet("/androidpublisher/{**rest}", () => Results.Json(new { purchaseState = 0, orderId = "GPA.1" }));
        await app.StartAsync();
        return app;
    }
}
