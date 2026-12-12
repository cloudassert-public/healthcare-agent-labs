using System.Text.Json;

namespace Labs.Common;

/// <summary>
/// Everything that happened for one proposed tool call: what the model asked, what the gate decided, which
/// requests reached which system, and what came back. The timeline, the gate tables and the audit file are all
/// views of this one record.
/// </summary>
public sealed record ToolInvocation(
    int Seq,
    DateTimeOffset Time,
    string Tool,
    JsonElement Arguments,
    string System,
    GateDecision Gate,
    ToolResult Result,
    long Ms,
    IReadOnlyList<HttpCall> GateLookups,
    IReadOnlyList<HttpCall> Http)
{
    public string ArgumentsText => Arguments.GetRawText();
}

/// <summary>An in-memory, append-only list of decisions. Lab 04 writes it to <c>labs/runs/</c>.</summary>
public sealed class AuditTrail
{
    private readonly List<ToolInvocation> _entries = [];
    public IReadOnlyList<ToolInvocation> Entries => _entries;
    public void Add(ToolInvocation entry) => _entries.Add(entry);

    /// <summary>The shape saved to disk: no secrets, no endpoint address, only what the lab itself did.</summary>
    public IEnumerable<object> ToAuditRecords() => _entries.Select(e => new
    {
        time = e.Time,
        tool = e.Tool,
        arguments = e.Arguments,
        decision = e.Gate.Word,
        checks = e.Gate.Checks,
        result = e.Result.Status,
        evidence_ids = e.Result.Evidence.Select(x => x.Id),
        http = e.GateLookups.Concat(e.Http).Select(h => new { h.System, h.Method, url = h.Url, h.Status, h.Ms }),
    });
}
