using System.Text.RegularExpressions;

namespace Labs.Common;

/// <summary>A value that must never reach the screen, a log or an audit file. ToString says so.</summary>
public readonly record struct Secret(string Value)
{
    public override string ToString() => "(hidden)";
}

/// <summary>One model the picker can offer.</summary>
public sealed record ModelChoice(string Name, bool IsScripted);

/// <summary>
/// Everything a lab needs to know before it starts: where the model is, which fake systems to use and the
/// common command-line flags (DESIGN.md section 3).
/// Values come from the process environment first, then from the nearest <c>.env</c>. The endpoint address and
/// the key are kept private on purpose: the screen may be projected to a class, so the only things the rest of
/// the code can ask for are <see cref="EndpointLabel"/> and model names.
/// </summary>
public sealed partial class LabSettings
{
    public const string ScriptedModelName = "scripted-demo";

    private readonly Uri? _endpoint;
    private readonly Secret _apiKey;
    private readonly Dictionary<string, string> _modelLabels = new(StringComparer.OrdinalIgnoreCase);

    private LabSettings(Uri? endpoint, Secret apiKey, string? defaultModel, List<string> models,
                        Dictionary<string, string> modelLabels, string fakeApiUrl, string fakeApiKey)
    {
        _endpoint = endpoint;
        _apiKey = apiKey;
        _modelLabels = modelLabels;
        FakeApiUrl = fakeApiUrl.TrimEnd('/');
        FakeApiKey = new Secret(fakeApiKey);

        // Real models first (default model leading), then the scripted stand-in, which is always available.
        var real = endpoint is null ? [] : models;
        if (defaultModel is not null && real.Remove(defaultModel)) real.Insert(0, defaultModel);
        RealModels = real;
    }

    // ---- where things are --------------------------------------------------------------------------------
    public string FakeApiUrl { get; }
    public Secret FakeApiKey { get; }
    public bool HasEndpoint => _endpoint is not null;
    public IReadOnlyList<string> RealModels { get; }

    /// <summary>The names offered in the picker: configured models in order, then <c>scripted-demo</c>.</summary>
    public IReadOnlyList<string> ModelNames => [.. RealModels, ScriptedModelName];

    /// <summary>"localhost" for a loopback address, "configured endpoint" for anything else. Never the address.</summary>
    public string EndpointLabel => _endpoint is { IsLoopback: true } ? "localhost" : "configured endpoint";

    // ---- command-line flags ------------------------------------------------------------------------------
    public bool Yes { get; private set; }
    public bool NoPause { get; private set; }
    public bool Scripted { get; private set; }
    public bool ListModels { get; private set; }
    public string? Model { get; private set; }
    public string? Question { get; private set; }
    public string? Scenario { get; private set; }

    /// <summary>True when the lab may show prompt objects: not --yes, and a person is actually at the keyboard.</summary>
    public bool CanPrompt => !Yes && !Console.IsInputRedirected && !Console.IsOutputRedirected;

    // ---- loading -----------------------------------------------------------------------------------------
    public static LabSettings Load(string[] args)
    {
        var env = ReadEnvironment();
        string? Get(string key) => env.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var models = new List<string>();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var defaultModel = Get("OPENAI_API_DEFAULT_MODEL");
        if (defaultModel is not null) { models.Add(defaultModel); labels["default"] = defaultModel; }

        // OPENAI_API_<NAME>_MODEL: any number of further models for the picker.
        foreach (var (key, value) in env.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var m = ExtraModelKey().Match(key);
            if (!m.Success || string.IsNullOrWhiteSpace(value) || m.Groups[1].Value.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)) continue;
            if (!models.Contains(value)) models.Add(value);
            labels[m.Groups[1].Value] = value;
        }

        Uri? endpoint = Uri.TryCreate(Get("OPENAI_API_URL"), UriKind.Absolute, out var u) ? u : null;
        var settings = new LabSettings(
            endpoint,
            new Secret(Get("OPENAI_API_KEY") ?? "not-needed"),
            defaultModel, models, labels,
            Get("FAKE_API_URL") ?? "http://127.0.0.1:5080",
            Get("FAKE_API_KEY") ?? "demo-local-key");

        settings.ParseFlags(args);
        return settings;
    }

    private void ParseFlags(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var (flag, inline) = args[i].Split('=', 2) is [var f, var v] ? (f, v) : (args[i], null);
            string Value() => inline ?? (i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{flag} needs a value."));

            switch (flag)
            {
                case "--yes" or "-y": Yes = true; break;
                case "--no-pause": NoPause = true; break;
                case "--scripted": Scripted = true; break;
                case "--list-models": ListModels = true; break;
                case "--model": Model = Value(); break;
                case "--question": Question = Value(); break;
                case "--scenario": Scenario = Value(); break;
                default: throw new ArgumentException($"Unknown option {flag}. Common options: --yes --model <name> --scripted --question \"<text>\" --scenario <id> --no-pause --list-models");
            }
        }

        // A model label such as "default" or the NAME part of OPENAI_API_<NAME>_MODEL is accepted as a shortcut.
        if (Model is not null && _modelLabels.TryGetValue(Model, out var named)) Model = named;
    }

    /// <summary>
    /// The model named by --model / --scripted, or null when the user should be asked.
    /// A name that is not in the picker is still accepted when an endpoint is configured (the endpoint decides).
    /// </summary>
    public ModelChoice? RequestedModel()
    {
        if (Scripted || Model == ScriptedModelName) return new ModelChoice(ScriptedModelName, true);
        if (Model is null) return null;
        return HasEndpoint
            ? new ModelChoice(Model, false)
            : throw new ArgumentException($"No model endpoint is configured, so only {ScriptedModelName} is available. Use --scripted.");
    }

    /// <summary>The choice taken when the user just presses Enter: the default real model, else the scripted one.</summary>
    public ModelChoice DefaultModel => RealModels.Count > 0 ? new(RealModels[0], false) : new(ScriptedModelName, true);

    // ---- keeping secrets off the screen -------------------------------------------------------------------
    /// <summary>The model client factory is the only caller: it needs the real address and key.</summary>
    internal (Uri? Endpoint, Secret Key) Credentials => (_endpoint, _apiKey);

    /// <summary>Removes the endpoint address and the keys from text that is about to be shown or saved.</summary>
    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (_endpoint is not null)
        {
            text = text.Replace(_endpoint.AbsoluteUri, EndpointLabel, StringComparison.OrdinalIgnoreCase)
                       .Replace(_endpoint.OriginalString, EndpointLabel, StringComparison.OrdinalIgnoreCase)
                       .Replace(_endpoint.Host, EndpointLabel, StringComparison.OrdinalIgnoreCase);
        }
        foreach (var secret in new[] { _apiKey.Value, FakeApiKey.Value })
            if (secret.Length >= 6) text = text.Replace(secret, "(hidden)", StringComparison.Ordinal);
        return text;
    }

    public override string ToString() =>
        $"LabSettings(model endpoint: {(HasEndpoint ? EndpointLabel : "none")}, models: {ModelNames.Count}, fake systems: {FakeApiUrl}, key: (hidden))";

    // ---- environment and .env ----------------------------------------------------------------------------
    [GeneratedRegex("^OPENAI_API_(.+)_MODEL$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraModelKey();

    /// <summary>Process environment over the nearest .env (walking up from the working directory, then from the binary).</summary>
    private static Dictionary<string, string> ReadEnvironment()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        // Lowest priority first, so later writes win: the .env next to the binary, the .env near the working
        // directory, and finally the real environment.
        var files = new[] { FindUp(AppContext.BaseDirectory), FindUp(Directory.GetCurrentDirectory()) }
            .Where(f => f is not null).Distinct();
        foreach (var file in files.Reverse()) foreach (var (k, v) in ParseDotEnv(File.ReadAllLines(file!))) values[k] = v;

        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v) values[k] = v;
        return values;
    }

    private static string? FindUp(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, ".env");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Simple KEY=VALUE lines, '#' comments, optional single or double quotes, optional "export ".</summary>
    private static IEnumerable<KeyValuePair<string, string>> ParseDotEnv(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1];
            else if (value.IndexOf(" #", StringComparison.Ordinal) is var hash and >= 0) value = value[..hash].TrimEnd();
            yield return new(key, value);
        }
    }
}
