using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Labs.Common;

/// <summary>
/// What every lab does before its own lesson starts: read settings, show the title, find or start the fake
/// systems, pick the model, show the banner. The lab's Program.cs then reads as the lesson only.
/// </summary>
public sealed partial class LabRun : IAsyncDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private LabRun(LabSettings settings, FakeSystems systems, ModelChoice model)
    {
        Settings = settings; Systems = systems; Model = model;
    }

    public LabSettings Settings { get; }
    public FakeSystems Systems { get; }
    public ModelChoice Model { get; }
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>
    /// Starts a lab. Flags that end the run early (<c>--list-models</c>, a bad flag) exit the process here, so
    /// a lab's Program.cs never has to deal with them.
    /// </summary>
    public static async Task<LabRun> StartAsync(string[] args, int number, string title)
    {
        Ui.Init();
        LabSettings settings;
        try { settings = LabSettings.Load(args); }
        catch (ArgumentException e) { Ui.Fatal(e.Message, null); Environment.Exit(2); throw; }

        // Anything unhandled later is shown without a stack trace, and with the endpoint address and keys removed.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Ui.Fatal(e.ExceptionObject is Exception ex ? $"{ex.GetType().Name}: {ex.Message}" : "Unexpected failure.", settings);
            Environment.Exit(1);
        };

        if (settings.ListModels)
        {
            foreach (var name in settings.ModelNames) Console.WriteLine(name);
            Environment.Exit(0);
        }

        Ui.Title(number, title);
        ModelChoice? requested = null;
        try { requested = settings.RequestedModel(); }
        catch (ArgumentException e) { Ui.Fatal(e.Message, settings); Environment.Exit(2); }

        var systems = await FakeSystems.EnsureRunningAsync(settings);
        var picked = Ui.Choose(settings, "Model", settings.ModelNames, settings.DefaultModel.Name, preset: requested?.Name);
        var model = new ModelChoice(picked, picked == LabSettings.ScriptedModelName);

        Ui.Banner(settings, systems, model);
        return new LabRun(settings, systems, model);
    }

    public string Ask(string label, string defaultValue, string? preset = null) => Ui.Ask(Settings, label, defaultValue, preset);

    public void Pause(string text = "Press Enter to continue") => Ui.Pause(Settings, text);

    /// <summary>The closing line: model turns, tool calls, systems reached, total time, tokens when reported.</summary>
    public void Finish(int modelTurns, int toolCalls, long? tokens, int callsFrom = 0) =>
        Ui.Summary(modelTurns, toolCalls, Systems.CallsSince(callsFrom).Select(c => c.System).Distinct().Count(), Elapsed, tokens);

    /// <summary>The text of a model's answer without any reasoning block some models put in the content.</summary>
    public static string CleanAnswer(string? text)
    {
        var cleaned = ThinkBlock().Replace(text ?? "", "").Trim();
        return cleaned.Length > 0 ? cleaned : "(the model returned no text)";
    }

    // Reasoning shows up as <think>...</think> or, for some models, as <|channel>thought ... <channel|>.
    [GeneratedRegex(@"<think>.*?</think>|<\|channel>.*?<channel\|>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();


    public ValueTask DisposeAsync() => Systems.DisposeAsync();
}
