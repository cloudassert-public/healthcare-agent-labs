using System.Diagnostics;
using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>One active simulated failure for one system.</summary>
internal sealed class Fault
{
    public required string System { get; init; }
    public required string Mode { get; init; }      // error | slow | timeout
    public int Times { get; set; }                  // 0 = until cleared
    public int? DelayMs { get; init; }

    public JsonObject ToJson() => new()
    {
        ["system"] = System, ["mode"] = Mode, ["times"] = Times, ["delay_ms"] = DelayMs,
    };
}

/// <summary>Thread-safe store of faults (at most one per system).</summary>
internal sealed class FaultStore
{
    private readonly object _lock = new();
    private readonly List<Fault> _faults = new();

    public void Set(Fault fault)
    {
        lock (_lock)
        {
            _faults.RemoveAll(f => f.System == fault.System);
            _faults.Add(fault);
        }
    }

    public void Clear() { lock (_lock) _faults.Clear(); }

    public JsonArray ToJson()
    {
        lock (_lock) return new JsonArray(_faults.Select(f => (JsonNode?)f.ToJson()).ToArray());
    }

    /// <summary>If a fault is armed for this system, use up one firing and return a copy of it.</summary>
    public Fault? Fire(string system)
    {
        lock (_lock)
        {
            var fault = _faults.FirstOrDefault(f => f.System == system);
            if (fault is null) return null;
            var fired = new Fault { System = fault.System, Mode = fault.Mode, Times = fault.Times, DelayMs = fault.DelayMs };
            if (fault.Times > 0 && --fault.Times == 0) _faults.Remove(fault);
            return fired;
        }
    }
}

/// <summary>The last 200 requests to the seven systems, newest last.</summary>
internal sealed class RequestLog
{
    private const int Capacity = 200;
    private readonly object _lock = new();
    private readonly List<JsonObject> _entries = new();
    private int _seq;

    public JsonObject Add(string system, string method, string path, string query, int status, long ms, string? fault)
    {
        lock (_lock)
        {
            var entry = new JsonObject
            {
                ["seq"] = ++_seq,
                ["time"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["system"] = system, ["method"] = method, ["path"] = path, ["query"] = query,
                ["status"] = status, ["ms"] = ms, ["fault"] = fault,
            };
            _entries.Add(entry);
            if (_entries.Count > Capacity) _entries.RemoveAt(0);
            return entry;
        }
    }

    public JsonObject Snapshot(int limit)
    {
        lock (_lock)
        {
            var take = _entries.Skip(Math.Max(0, _entries.Count - limit)).Select(e => (JsonNode?)e.DeepClone()).ToArray();
            return new JsonObject { ["count"] = take.Length, ["requests"] = new JsonArray(take) };
        }
    }

    public void Clear() { lock (_lock) _entries.Clear(); }
}

/// <summary>
/// Middleware for the seven system prefixes only: checks X-Api-Key (the key the application holds and the
/// model never sees), applies armed faults, and records the request. Admin, index, health and /v1 pass
/// straight through unlogged; unknown paths outside those still need the key.
/// </summary>
internal static class SystemGate
{
    public static readonly string[] Systems = { "ehr", "lis", "pharmacy", "docs", "knowledge", "translate", "consent" };

    public static void Use(WebApplication app, string apiKey, FaultStore faults, RequestLog log, bool quiet)
    {
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            var system = path.Split('/', 3, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (system is null || !Systems.Contains(system))
            {
                // Index, health, admin and the scripted model need no key. Any other path does, even one
                // that does not exist: a caller without the key learns nothing about what is there.
                var open = system is null or "health" or "admin" or "v1";
                if (!open && ctx.Request.Headers["X-Api-Key"].ToString() != apiKey)
                {
                    await Reply.Error(401, "unauthorized", "Missing or wrong X-Api-Key").ExecuteAsync(ctx);
                    return;
                }
                await next();
                return;
            }

            var clock = Stopwatch.StartNew();
            string? firedMode = null;
            try
            {
                if (ctx.Request.Headers["X-Api-Key"].ToString() != apiKey)
                {
                    await Reply.Error(401, "unauthorized", "Missing or wrong X-Api-Key").ExecuteAsync(ctx);
                    return;
                }

                var fault = faults.Fire(system);
                if (fault is not null) firedMode = fault.Mode;
                if (fault?.Mode == "error")
                {
                    await Reply.Error(503, "upstream_unavailable", $"Simulated outage of {system}").ExecuteAsync(ctx);
                    return;
                }
                if (fault?.Mode == "slow")
                    await Task.Delay(fault.DelayMs ?? 1500, ctx.RequestAborted);
                if (fault?.Mode == "timeout")
                {
                    await Task.Delay(fault.DelayMs ?? 8000, ctx.RequestAborted);
                    await Reply.Error(504, "timeout", $"Simulated timeout of {system}").ExecuteAsync(ctx);
                    return;
                }

                await next();
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                ctx.Response.StatusCode = 499; // the client gave up first (as the labs' 4 s timeout does)
            }
            finally
            {
                clock.Stop();
                var query = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value![1..] : "";
                var status = ctx.Response.StatusCode;
                log.Add(system, ctx.Request.Method, path, query, status, clock.ElapsedMilliseconds, firedMode);
                if (!quiet) ConsoleLine(system, ctx.Request.Method, path + (query.Length > 0 ? "?" + query : ""),
                    status, clock.ElapsedMilliseconds, firedMode);
            }
        });
    }

    // ---- one coloured line per request (plain ANSI; NO_COLOR respected) ---------------------------

    private static readonly object ConsoleLock = new();
    private static readonly bool UseColor =
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) && !Console.IsOutputRedirected;

    private static string Paint(string text, string code) => UseColor ? $"\u001b[{code}m{text}\u001b[0m" : text;

    private static void ConsoleLine(string system, string method, string pathAndQuery, int status, long ms, string? fault)
    {
        var statusColor = status >= 500 ? "31" : status >= 400 ? "33" : "32"; // red, yellow, green
        var line = $"{Paint(DateTime.Now.ToString("HH:mm:ss"), "90")}  {Paint(system.PadRight(9), "36")} " +
                   $"{method.PadRight(6)} {pathAndQuery}  {Paint(status.ToString(), statusColor)}  {ms} ms" +
                   (fault is null ? "" : "  " + Paint($"[fault: {fault}]", "35"));
        lock (ConsoleLock) Console.WriteLine(line);
    }
}
