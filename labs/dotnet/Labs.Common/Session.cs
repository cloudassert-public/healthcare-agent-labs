namespace Labs.Common;

/// <summary>
/// The trusted description of who is asking, for whom and why (DESIGN.md section 6). The lab builds it in
/// application code. Nothing in it ever comes from model output, which is why the gate can believe it.
/// </summary>
public sealed record Session(
    string SessionId,
    string Clinician,
    string Patient,
    string Purpose,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> ExposedTools,
    bool ReadOnly = true,
    int MaxCalls = 8)
{
    public const string DemoClinician = "clinician-demo-01";

    /// <summary>The demo clinician with every read scope, working on one patient for one purpose.</summary>
    public static Session ForDemo(string patient, string purpose, IEnumerable<ToolSpec> exposed)
    {
        var tools = exposed.ToList();
        return new Session(
            $"sess-{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x1000, 0xFFFF):x}",
            DemoClinician, patient, purpose,
            Scopes: [.. ToolCatalog.All.Select(t => t.Scope)],
            ExposedTools: [.. tools.Select(t => t.Name)]);
    }
}
