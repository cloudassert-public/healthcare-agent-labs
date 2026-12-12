using Spectre.Console;

namespace Labs.Common;

// Tables and result views. Cells are Text objects, not markup, so record ids such as [Observation/a1c] and
// Tamil text print exactly as they are.
public static partial class Ui
{
    private static Text Cell(string text, Role role = Role.Plain) =>
        new(text, role == Role.Plain ? Style.Plain : StyleFor(role));

    /// <param name="plain">Use a border without vertical lines, for text in combining scripts (see <see cref="HasCombiningScript"/>).</param>
    private static Table NewTable(bool plain, params string[] columns)
    {
        var table = new Table { Border = plain ? TableBorder.Simple : TableBorder.Rounded, Expand = false };
        foreach (var column in columns) table.AddColumn(new TableColumn($"[bold]{Markup.Escape(column)}[/]"));
        return table;
    }

    private static string Mark(bool pass) => pass ? "✓ pass" : "✗ FAIL";

    /// <summary>The evidence the model was given: id, kind, date, summary, flags (yellow).</summary>
    public static void EvidenceTable(IEnumerable<Evidence> evidence, string? title = null)
    {
        var items = evidence.ToList();
        var table = NewTable(items.Any(e => HasCombiningScript(e.Summary)), "id", "kind", "date", "summary", "flags");
        table.Columns[0].NoWrap();                               // an id broken in the middle cannot be cited
        var any = false;
        foreach (var e in items)
        {
            any = true;
            table.AddRow(Cell(e.Id, Role.Ok), Cell(e.Kind), Cell(e.Date ?? "-"), Cell(e.Summary),
                         Cell(e.Flags.Count == 0 ? "-" : string.Join(", ", e.Flags), e.Flags.Count == 0 ? Role.Plain : Role.Warn));
        }
        if (title is not null) Heading(title);
        if (any) AnsiConsole.Write(table); else Line(Role.Warn, "(no evidence was returned)", "  ");
    }

    /// <summary>The gate's checks for one proposed call, with a pass mark and a word, not colour alone.</summary>
    public static void GateTable(GateDecision decision)
    {
        var table = NewTable(false, "check", "result", "detail");
        foreach (var row in decision.Checks)
            table.AddRow(Cell(row.Check), Cell(Mark(row.Pass), row.Pass ? Role.Ok : Role.Fail), Cell(row.Detail));
        AnsiConsole.Write(table);
    }

    /// <summary>Checks with a pass mark: the verifier, or the translation number check.</summary>
    public static void CheckTable(IEnumerable<CheckRow> rows, string firstColumn = "check")
    {
        var table = NewTable(false, firstColumn, "result", "detail");
        foreach (var row in rows)
            table.AddRow(Cell(row.Check), Cell(Mark(row.Pass), row.Pass ? Role.Ok : Role.Fail), Cell(row.Detail));
        AnsiConsole.Write(table);
    }

    /// <summary>The requests that actually reached a system, from the fake systems' own log.</summary>
    public static void RequestLogTable(IEnumerable<LoggedRequest> requests)
    {
        var table = NewTable(false, "#", "system", "request", "status", "ms", "fault");
        var any = false;
        foreach (var r in requests)
        {
            any = true;
            var ok = r.Status is >= 200 and < 300;
            table.AddRow(Cell(table.Rows.Count + 1 + ""),   // 1, 2, 3 for the case shown, not the server's running number Cell(r.System, Role.Http), Cell($"{r.Method} {r.Path}{(string.IsNullOrEmpty(r.Query) ? "" : "?" + r.Query.TrimStart('?'))}"),
                         Cell(r.Status.ToString(), ok ? Role.Ok : Role.Fail), Cell(r.Ms.ToString("0")), Cell(r.Fault ?? "-"));
        }
        if (any) AnsiConsole.Write(table);
        else Line(Role.Warn, "(no request reached any system)", "  ");
    }

    /// <summary>What the SDK-managed loop did, in order: tool, arguments, system, status, time, evidence count.</summary>
    public static void TimelineTable(IEnumerable<ToolInvocation> calls)
    {
        var table = NewTable(false, "#", "tool", "arguments", "system", "status", "ms", "evidence");
        foreach (var c in calls)
            table.AddRow(Cell(c.Seq.ToString()), Cell(c.Tool, Role.Tool), Cell(c.ArgumentsText), Cell(c.System, Role.Http),
                         Cell(c.Result.Status.Word(), StatusRole(c.Result.Status)), Cell(c.Ms.ToString()),
                         Cell(c.Result.Evidence.Count.ToString()));
        AnsiConsole.Write(table);
    }

    public static Role StatusRole(ToolStatus status) => status switch
    {
        ToolStatus.Ok => Role.Ok,
        ToolStatus.NoData => Role.Warn,
        _ => Role.Fail,
    };

    /// <summary>The HTTP requests one tool call made, in the blue role.</summary>
    public static void HttpLine(HttpCall call)
    {
        var ok = call.Status is >= 200 and < 300;
        var status = call.Status == 0 ? "no answer" : call.Status.ToString();
        AnsiConsole.MarkupLine($"   [{StyleOf(Role.Http)}]{Markup.Escape(call.Method)} {Markup.Escape(call.Url)}[/]  [{StyleOf(ok ? Role.Ok : Role.Fail)}]{status}[/] in {call.Ms} ms");
    }

    /// <summary>
    /// Original beside translation, stacked: one numbered pair per sentence, the original on a "ta" line (or the
    /// language code given) and the English under it. No grid, because combining scripts break column borders.
    /// </summary>
    public static void SideBySide(IEnumerable<(string Original, string? English)> pairs, string languageCode = "ta")
    {
        var n = 0;
        foreach (var (original, english) in pairs)
        {
            n++;
            var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
            grid.AddRow(new Text($"{n}  {languageCode}".PadRight(6), Style.Parse("grey")), new Text(original));
            grid.AddRow(new Text("   en".PadRight(6), Style.Parse("grey")),
                        english is null ? Cell("(no translation available)", Role.Warn) : new Text(english));
            AnsiConsole.Write(new Padder(grid, new Padding(2, 0, 0, 1)));
        }
    }

    /// <summary>The trusted session, as a two-column table.</summary>
    public static void SessionTable(Session session)
    {
        var table = NewTable(false, "session", "value");
        void Add(string k, string v) => table.AddRow(Cell(k), Cell(v));
        Add("session_id", session.SessionId);
        Add("clinician", session.Clinician);
        Add("patient", session.Patient);
        Add("purpose", session.Purpose);
        Add("scopes", string.Join(", ", session.Scopes));
        Add("exposed tools", string.Join(", ", session.ExposedTools));
        Add("read only / max calls", $"{session.ReadOnly} / {session.MaxCalls}");
        AnsiConsole.Write(table);
    }
}
