using Spectre.Console;

namespace Labs.Common;

// The call timeline, printed as each call happens (DESIGN.md section 7). These lines are written with
// MarkupLine, which scrolls above a running spinner; with redirected output they are simply lines.
public static partial class Ui
{
    /// <summary>The model proposed a call (magenta). Nothing has been decided or run yet.</summary>
    public static void ProposedCall(string tool, string argumentsJson) =>
        AnsiConsole.MarkupLine($"[{StyleOf(Role.Tool)}]→ {Markup.Escape(tool)}[/] [grey]{Markup.Escape(argumentsJson)}[/]");

    /// <summary>The gate's decision on one line: green when allowed, red with the failing check otherwise.</summary>
    public static void GateLine(GateDecision decision)
    {
        if (decision.Allowed)
        {
            Line(Role.Ok, $"gate: allowed, {decision.Checks.Count(c => c.Pass)}/{decision.Checks.Count} checks", "   ");
            return;
        }
        var failed = decision.Checks.FirstOrDefault(c => !c.Pass);
        Line(Role.Fail, $"gate: {decision.Word} by {failed?.Check ?? "policy"}: {failed?.Detail ?? decision.Message}", "   ");
    }

    /// <summary>A request the gate made to decide (care team, consent, a document's owner), marked so it is not mistaken for retrieval.</summary>
    public static void GateLookupLine(HttpCall call) =>
        Line(Role.Note, $"gate lookup: {call.Method} {call.Url}  {(call.Status == 0 ? "no answer" : call.Status)} in {call.Ms} ms", "   ");

    /// <summary>What came back to the model: the envelope status and how much evidence it carried.</summary>
    public static void EnvelopeLine(ToolResult result, long ms)
    {
        var detail = result.Status switch
        {
            ToolStatus.Ok => $"{result.Evidence.Count} evidence item(s)",
            _ => result.Message,
        };
        Line(StatusRole(result.Status), $"← {result.Status.Word()}: {detail} ({ms} ms)", "   ");
    }
}
