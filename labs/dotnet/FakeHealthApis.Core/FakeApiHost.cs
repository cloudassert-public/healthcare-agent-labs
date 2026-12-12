using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace FakeHealthApis;

/// <summary>
/// Seven fake health systems and a scripted model, on one port, in one object. Start it from a console
/// exe or embed it inside a lab so a learner needs only one terminal.
/// </summary>
public sealed class FakeApiHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeApiHost(WebApplication app, string url) { _app = app; Url = url; }

    /// <summary>The address the host listens on, for example http://127.0.0.1:5080 (no trailing slash).</summary>
    public string Url { get; }

    /// <param name="url">Where to listen. Keep it on loopback.</param>
    /// <param name="quiet">true: print nothing at all. false: one coloured line per request.</param>
    /// <param name="apiKey">The X-Api-Key the systems expect; null means "demo-local-key".</param>
    public static async Task<FakeApiHost> StartAsync(
        string url = "http://127.0.0.1:5080", bool quiet = true, string? apiKey = null, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();                       // no ASP.NET / Kestrel console noise, ever
        builder.WebHost.UseUrls(url);
        // The host must not grab Ctrl+C or print "Application started": the caller owns the console.
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, QuietLifetime>());

        var app = builder.Build();
        var fixtures = new Fixtures();
        var faults = new FaultStore();
        var log = new RequestLog();

        SystemGate.Use(app, string.IsNullOrEmpty(apiKey) ? "demo-local-key" : apiKey, faults, log, quiet);
        AdminApi.Map(app, fixtures, faults, log);
        EhrApi.Map(app, fixtures);
        LisApi.Map(app, fixtures);
        PharmacyApi.Map(app, fixtures);
        DocsApi.Map(app, fixtures);
        KnowledgeApi.Map(app, fixtures);
        TranslateApi.Map(app, fixtures);
        ConsentApi.Map(app, fixtures);
        ScriptedModel.Map(app);
        app.MapFallback(() => Reply.NotFound("No such route"));  // unknown routes get JSON, not an empty 404

        await app.StartAsync(ct);
        var actual = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        return new FakeApiHost(app, (actual ?? url).TrimEnd('/'));
    }

    /// <summary>Completes when the host stops, or when <paramref name="ct"/> is cancelled (no exception).</summary>
    public async Task WaitForShutdownAsync(CancellationToken ct = default)
    {
        var stopped = new TaskCompletionSource();
        using var a = _app.Lifetime.ApplicationStopped.Register(() => stopped.TrySetResult());
        using var b = ct.Register(() => stopped.TrySetResult());
        await stopped.Task;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(2)); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }

    private sealed class QuietLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
