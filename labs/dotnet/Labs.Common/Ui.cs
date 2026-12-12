using System.Text;
using Spectre.Console;
using Spectre.Console.Json;
using Spectre.Console.Rendering;

namespace Labs.Common;

/// <summary>The colour roles of DESIGN.md section 7. Colour is never the only signal: marks and words carry meaning too.</summary>
public enum Role { Plain, Model, Tool, Http, Ok, Fail, Warn, Note }

/// <summary>
/// The labs' console experience on Spectre.Console: banner, prompts with defaults, spinners, tables, panels and
/// the closing summary line. It degrades cleanly when output is redirected (no spinners, no prompt objects, no
/// control codes) so the same lab runs unattended with <c>--yes</c>.
/// </summary>
public static partial class Ui
{
    private static StatusContext? _status;

    /// <summary>Call once at start. Sets UTF-8 (for Tamil and the arrows), the width and NO_COLOR handling.</summary>
    public static void Init()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var profile = AnsiConsole.Profile;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
            profile.Capabilities.ColorSystem = ColorSystem.NoColors;

        // Redirected output has no width of its own: honour COLUMNS, else 100 columns. On a terminal, cap at 110.
        var columns = int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), out var c) && c >= 40 ? c : 0;
        profile.Width = Console.IsOutputRedirected ? (columns > 0 ? columns : 100) : Math.Min(profile.Width, columns > 0 ? columns : 110);
    }

    /// <summary>True when spinners may be drawn: a real terminal that accepts cursor control.</summary>
    public static bool Animated => AnsiConsole.Profile.Capabilities.Interactive && !Console.IsOutputRedirected;

    // ---- colour roles ---------------------------------------------------------------------------------------
    public static string StyleOf(Role role) => role switch
    {
        Role.Model => "cyan",
        Role.Tool => "magenta",
        Role.Http => "royalblue1",
        Role.Ok => "green",
        Role.Fail => "red",
        Role.Warn => "yellow",
        Role.Note => "grey",
        _ => "default",
    };

    public static Style StyleFor(Role role) => Style.Parse(StyleOf(role));

    /// <summary>One line in a colour role. The text is escaped, so "[Observation/a1c]" prints as written.</summary>
    public static void Line(Role role, string text, string indent = "")
    {
        if (role == Role.Plain) AnsiConsole.MarkupLine($"{indent}{Markup.Escape(text)}");
        else AnsiConsole.MarkupLine($"{indent}[{StyleOf(role)}]{Markup.Escape(text)}[/]");
    }

    /// <summary>A grey teaching note: what just happened and why it matters.</summary>
    public static void Note(string text) => Line(Role.Note, text, "  ");

    public static void Blank() => AnsiConsole.WriteLine();

    public static void Heading(string text)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(text)}[/]");
    }

    public static void Step(int number, string title) => Heading($"{number}. {title}");

    /// <summary>Indented text such as a JSON body, wrapped at commas and spaces so it fits the console width.</summary>
    public static void Block(Role role, string text, string indent = "   ")
    {
        var width = Math.Max(30, AnsiConsole.Profile.Width - indent.Length - 1);
        foreach (var raw in text.Split('\n'))
        {
            var rest = raw.TrimEnd();
            do
            {
                var cut = rest.Length <= width ? rest.Length : Math.Max(rest.LastIndexOfAny([',', ' '], width - 1) + 1, width / 2);
                Line(role, rest[..cut], indent);
                rest = rest[cut..];
            } while (rest.Length > 0);
        }
    }

    // ---- banner ---------------------------------------------------------------------------------------------
    public static void Title(int lab, string title)
    {
        AnsiConsole.Write(new Rule($"[bold]Lab {lab:00}[/] · {Markup.Escape(title)}") { Justification = Justify.Left });
    }

    /// <summary>A lighter rule for sections inside a lab, such as one case of several.</summary>
    public static void Divider(string title) =>
        AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(title)}[/]") { Justification = Justify.Left, Style = Style.Parse("grey") });

    public static void Banner(LabSettings settings, FakeSystems systems, ModelChoice model)
    {
        var modelLine = model.IsScripted
            ? $"[yellow]{Markup.Escape(model.Name)} (no language model is called)[/]"
            : $"[green]{Markup.Escape(model.Name)} (real model call, {settings.EndpointLabel})[/]";

        var body = new Rows(
            new Markup($"[bold]Records:[/] synthetic (fictional patients, no real data)"),
            new Markup($"[bold]Systems:[/] fake, {Markup.Escape(systems.Url)} ({(systems.Embedded ? "embedded" : "external")})"),
            new Markup($"[bold]Model:[/]   {modelLine}"),
            new Markup("[grey]A teaching pattern, not a clinical tool. It makes no clinical or compliance claims.[/]"));
        AnsiConsole.Write(new Panel(body) { Border = BoxBorder.Rounded, Padding = new Padding(1, 0) });
    }

    // ---- prompts with defaults ------------------------------------------------------------------------------
    /// <summary>
    /// Free text with a default. A value given on the command line (preset) is echoed and used; with
    /// <c>--yes</c> or a redirected stdin the default is printed as if typed; otherwise Enter accepts it.
    /// </summary>
    public static string Ask(LabSettings settings, string label, string defaultValue, string? preset = null)
    {
        if (preset is not null) return Echo(label, preset, "from the command line");
        if (!settings.CanPrompt) return Echo(label, defaultValue, "default");

        var prompt = new TextPrompt<string>($"[bold]{Markup.Escape(label)}[/]")
            .DefaultValue(defaultValue).ShowDefaultValue(true).DefaultValueStyle(Style.Parse("grey"));
        return AnsiConsole.Prompt(prompt);
    }

    /// <summary>A short fixed list: the default is highlighted first. Non-interactive runs take it and say so.</summary>
    public static string Choose(LabSettings settings, string label, IReadOnlyList<string> choices, string defaultChoice, string? preset = null)
    {
        if (preset is not null) return Echo(label, preset, "from the command line");
        if (!settings.CanPrompt) return Echo(label, defaultChoice, "default");

        var ordered = choices.Where(c => c == defaultChoice).Concat(choices.Where(c => c != defaultChoice)).ToList();
        var prompt = new SelectionPrompt<string>().Title($"[bold]{Markup.Escape(label)}[/] [grey](Enter accepts {Markup.Escape(defaultChoice)})[/]")
            .AddChoices(ordered).UseConverter(Markup.Escape);
        var answer = AnsiConsole.Prompt(prompt);
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(label)}:[/] {Markup.Escape(answer)}");
        return answer;
    }

    /// <summary>Yes/no with a default of yes. Unattended runs answer yes and the caller labels it as such.</summary>
    public static bool Confirm(LabSettings settings, string label, bool defaultValue = true)
    {
        if (!settings.CanPrompt)
        {
            Echo(label, defaultValue ? "yes" : "no", "default");
            return defaultValue;
        }
        return AnsiConsole.Confirm($"[bold]{Markup.Escape(label)}[/]", defaultValue);
    }

    /// <summary>"Press Enter" pause, skipped by --yes, --no-pause or a redirected stdin.</summary>
    public static void Pause(LabSettings settings, string text = "Press Enter to continue")
    {
        if (!settings.CanPrompt || settings.NoPause) return;
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(text)} ...[/]");
        Console.ReadLine();
    }

    private static string Echo(string label, string value, string why)
    {
        var colon = label.EndsWith('?') ? "" : ":";
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(label)}{colon}[/] {Markup.Escape(value)} [grey]({Markup.Escape(why)})[/]");
        return value;
    }

    // ---- progress -------------------------------------------------------------------------------------------
    /// <summary>
    /// Runs <paramref name="work"/> under a spinner with a live status line. Anything that happens meanwhile
    /// can call <see cref="Progress"/> to change the line. Without a terminal it just runs.
    /// </summary>
    public static async Task<T> WorkingAsync<T>(string text, Func<Task<T>> work)
    {
        if (!Animated) return await work();
        return await AnsiConsole.Status().Spinner(Spinner.Known.Dots).SpinnerStyle(Style.Parse("cyan"))
            .StartAsync(Markup.Escape(text), async context =>
            {
                _status = context;
                try { return await work(); }
                finally { _status = null; }
            });
    }

    /// <summary>Changes the live status line, when a spinner is showing. Safe to call from anywhere.</summary>
    public static void Progress(string text) => _status?.Status(Markup.Escape(text));

    // ---- panels and the closing line ------------------------------------------------------------------------
    /// <summary>
    /// A boxed panel. A model's answer (<paramref name="markdown"/>) is rendered, not shown with raw asterisks.
    /// Text in a combining script gets a rule above and below instead of a box, because box edges would not line up.
    /// </summary>
    public static void Panel(string title, string body, Role role = Role.Plain, string? footer = null, bool markdown = false)
    {
        IRenderable content = markdown ? Markdown(body) : new Text(body);
        if (HasCombiningScript(body))
        {
            var style = role == Role.Plain ? Style.Plain : StyleFor(role);
            AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(title)}[/]") { Justification = Justify.Left, Style = style });
            AnsiConsole.Write(new Padder(content, new Padding(1, 0)));
            AnsiConsole.Write(new Rule { Style = style });
        }
        else
        {
            var panel = new Panel(content) { Header = new PanelHeader(title), Border = BoxBorder.Rounded, Padding = new Padding(1, 0), Expand = true };
            if (role != Role.Plain) panel.BorderStyle = StyleFor(role);
            AnsiConsole.Write(panel);
        }
        if (footer is not null) Line(Role.Note, footer, "  ");
    }

    /// <summary>JSON, indented and coloured, for the proposed arguments and the envelope. Falls back to wrapped text if it is not valid JSON.</summary>
    public static void Json(string json, string indent = "   ")
    {
        try { AnsiConsole.Write(new Padder(new JsonText(json), new Padding(indent.Length, 0, 0, 0))); }
        catch (Exception) { Block(Role.Plain, json, indent); }
    }

    public static void Summary(int modelTurns, int toolCalls, int systemsReached, TimeSpan elapsed, long? tokens)
    {
        var tokenText = tokens is > 0 ? $"{tokens} tokens" : "tokens not reported";
        AnsiConsole.Write(new Rule());
        Line(Role.Note, $"{modelTurns} model turn{(modelTurns == 1 ? "" : "s")} · {toolCalls} tool call{(toolCalls == 1 ? "" : "s")} · {systemsReached} system{(systemsReached == 1 ? "" : "s")} reached · {elapsed.TotalSeconds:0.0} s · {tokenText}");
    }

    /// <summary>A failure shown without a stack trace, with the endpoint address and keys removed.</summary>
    public static void Fatal(string message, LabSettings? settings)
    {
        var safe = settings?.Redact(message) ?? message;
        AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(safe)}[/]");
    }
}
