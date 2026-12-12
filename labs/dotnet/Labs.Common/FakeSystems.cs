using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using FakeHealthApis;

namespace Labs.Common;

/// <summary>One HTTP request the application made to a (fake) system: what the request log is made of.</summary>
public sealed record HttpCall(string System, string Method, string Url, int Status, long Ms);

/// <summary>
/// A system did not give a usable answer: it was down, too slow, or refused us. Adapters turn this into an
/// <c>error</c> envelope; it never reaches the model as an exception.
/// </summary>
public sealed class SystemCallException(string system, int status, bool timedOut, string detail) : Exception(detail)
{
    public string System { get; } = system;
    public int Status { get; } = status;
    public bool TimedOut { get; } = timedOut;

    /// <summary>Plain wording for the model and the screen, in the style of "Laboratory system did not answer within 4 s".</summary>
    public string Plain(string systemName) => TimedOut
        ? $"{systemName} did not answer within {FakeSystems.TimeoutSeconds} s"
        : Status > 0 ? $"{systemName} returned HTTP {Status}" : $"{systemName} could not be reached";
}

/// <summary>
/// The seven fake systems, as typed clients that share one <see cref="HttpClient"/>. The application holds the
/// X-Api-Key (the model never sees it), applies a 4 s timeout and records every request it makes.
/// </summary>
public sealed class FakeSystems : IAsyncDisposable
{
    public const int TimeoutSeconds = 4;

    private readonly FakeApiHost? _host;
    private readonly HttpClient _http;
    private readonly List<HttpCall> _calls = [];
    private readonly Lock _gate = new();

    private FakeSystems(string url, string apiKey, FakeApiHost? host)
    {
        _host = host;
        Url = url;
        _http = new HttpClient { BaseAddress = new Uri(url + "/"), Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
        _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var transport = new Transport(this);
        Ehr = new EhrClient(transport);
        Lis = new LisClient(transport);
        Pharmacy = new PharmacyClient(transport);
        Docs = new DocsClient(transport);
        Knowledge = new KnowledgeClient(transport);
        Translate = new TranslateClient(transport);
        Consent = new ConsentClient(transport);
        Admin = new AdminClient(url);
    }

    public string Url { get; }
    /// <summary>True when this process started the fake systems itself (the lab says so on screen).</summary>
    public bool Embedded => _host is not null;

    public EhrClient Ehr { get; }
    public LisClient Lis { get; }
    public PharmacyClient Pharmacy { get; }
    public DocsClient Docs { get; }
    public KnowledgeClient Knowledge { get; }
    public TranslateClient Translate { get; }
    public ConsentClient Consent { get; }
    /// <summary>Faults and the request log. Teaching controls, not part of the application's data path.</summary>
    public AdminClient Admin { get; }

    public int CallCount { get { lock (_gate) return _calls.Count; } }
    public IReadOnlyList<HttpCall> CallsSince(int mark) { lock (_gate) return [.. _calls.Skip(mark)]; }
    public IReadOnlyList<HttpCall> Calls => CallsSince(0);

    /// <summary>
    /// Uses the fake systems already listening on FAKE_API_URL, or starts them inside this process.
    /// Running them in a second terminal is optional and shows the live request log to a class.
    /// </summary>
    public static async Task<FakeSystems> EnsureRunningAsync(LabSettings settings, CancellationToken ct = default)
    {
        var url = settings.FakeApiUrl;
        if (await IsHealthyAsync(url, ct))
            return new FakeSystems(url, settings.FakeApiKey.Value, host: null);

        var host = await FakeApiHost.StartAsync(url, quiet: true, settings.FakeApiKey.Value, ct);
        Ui.Note($"No fake systems answered at {url}, so this lab started them inside its own process.");
        return new FakeSystems(host.Url, settings.FakeApiKey.Value, host);
    }

    private static async Task<bool> IsHealthyAsync(string url, CancellationToken ct)
    {
        try
        {
            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            using var response = await probe.GetAsync(url + "/health", ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        Admin.Dispose();
        if (_host is not null) await _host.DisposeAsync();
    }

    // ------------------------------------------------------------------------------------------------------
    /// <summary>The one place a request leaves the application: adds timing, the log entry and failure mapping.</summary>
    public sealed class Transport
    {
        private readonly FakeSystems owner;
        internal Transport(FakeSystems owner) => this.owner = owner;

        public async Task<T?> GetAsync<T>(string system, string pathAndQuery, JsonSerializerOptions? options = null,
                                          bool notFoundIsNull = false, CancellationToken ct = default) =>
            await SendAsync<T>(system, HttpMethod.Get, pathAndQuery, null, options, notFoundIsNull, ct);

        public async Task<T?> PostAsync<T>(string system, string pathAndQuery, object body, CancellationToken ct = default) =>
            await SendAsync<T>(system, HttpMethod.Post, pathAndQuery, body, null, false, ct);

        private async Task<T?> SendAsync<T>(string system, HttpMethod method, string pathAndQuery, object? body,
                                            JsonSerializerOptions? options, bool notFoundIsNull, CancellationToken ct)
        {
            Ui.Progress($"{method} {pathAndQuery} ...");
            var clock = Stopwatch.StartNew();
            var status = 0;
            try
            {
                using var request = new HttpRequestMessage(method, pathAndQuery.TrimStart('/'));
                if (body is not null) request.Content = JsonContent.Create(body, options: LabJson.Options);
                using var response = await owner._http.SendAsync(request, ct);
                status = (int)response.StatusCode;

                if (status == 404 && notFoundIsNull) return default;
                if (!response.IsSuccessStatusCode) throw new SystemCallException(system, status, false, $"HTTP {status}");
                return await response.Content.ReadFromJsonAsync<T>(options ?? LabJson.Options, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new SystemCallException(system, 0, timedOut: true, "timeout");   // HttpClient.Timeout elapsed
            }
            catch (HttpRequestException e)
            {
                throw new SystemCallException(system, 0, false, e.Message);
            }
            finally
            {
                lock (owner._gate) owner._calls.Add(new HttpCall(system, method.Method, pathAndQuery, status, clock.ElapsedMilliseconds));
            }
        }
    }
}
