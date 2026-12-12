using Spectre.Console;

namespace Labs.Common;

/// <summary>
/// The visible pipeline of lab 04: every step starts pending and is ticked off as it finishes, with one line of
/// detail saying what it did. (A spinner shows the running step while the model works.)
/// </summary>
public sealed class Pipeline(params string[] steps)
{
    /// <summary>All steps, pending.</summary>
    public void Show() =>
        Ui.Line(Role.Note, "Pipeline: " + string.Join("  →  ", steps.Select(s => "○ " + s)));

    public void Done(string step, string detail) => Mark(step, "✓", Role.Ok, detail);
    public void Failed(string step, string detail) => Mark(step, "✗", Role.Fail, detail);
    public void Skipped(string step, string detail) => Mark(step, "–", Role.Note, detail);

    private void Mark(string step, string mark, Role role, string detail)
    {
        var index = Array.IndexOf(steps, step) + 1;
        AnsiConsole.MarkupLine($"[{Ui.StyleOf(role)}]{mark}[/] [bold]{index}/{steps.Length} {Markup.Escape(step.PadRight(13))}[/] {Markup.Escape(detail)}");
    }
}
