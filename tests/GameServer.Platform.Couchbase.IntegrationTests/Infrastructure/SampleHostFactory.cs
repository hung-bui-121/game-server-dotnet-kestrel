using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;

/// <summary>
/// The shipped sample host in process (<see cref="WebApplicationFactory{TEntryPoint}"/>, content root = the SampleHost source
/// folder, so <c>appsettings.{Flavor}.json</c> is the committed flavor file) with deployment settings layered on top. Analytics
/// files go to a fresh temporary directory under their own instance id (see <see cref="IsolatedAnalytics"/>).
/// </summary>
internal static class SampleHostFactory
{
    public static WebApplicationFactory<Program> Create(string flavor, IReadOnlyDictionary<string, string?> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(flavor);
            b.UseSetting("GameServer:Hosting:DrainDelaySeconds", "0");

            foreach (var (key, value) in IsolatedAnalytics())
            {
                b.UseSetting(key, value);
            }

            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

    /// <summary>
    /// Slice 012: the flavor files enable analytics files under the content root (the source folder) with the machine name as
    /// instance id, which parallel hosts would share. They stay on (slice 019 FR-012: a shared flavor with economy refuses to
    /// start without analytics, the ledger's only store) in a fresh temporary directory with an instance id of their own.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> IsolatedAnalytics()
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        return new Dictionary<string, string?>
        {
            ["GameServer:Analytics:Directory"] = Path.Combine(Path.GetTempPath(), "gameserver-it-analytics", id),
            ["Observability:InstanceId"] = "it-" + id,
        };
    }
}
