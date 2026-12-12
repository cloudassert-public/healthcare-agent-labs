using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace Labs.Common;

/// <summary>
/// The six read-only tools as ordinary typed C# methods. <c>AIFunctionFactory.Create</c> turns each into a tool
/// the model can call; the parameter names are the JSON argument names, which is why they are snake_case.
/// The methods only fetch and adapt. Whether they may run at all is decided before they are reached.
/// </summary>
public sealed class RecordTools(FakeSystems systems)
{
    [Description(ToolCatalog.ObservationsDescription)]
    public Task<ToolResult> GetObservations(string patient_id, string code, CancellationToken ct = default) =>
        Tools.GetObservationsAsync(systems, patient_id, code, ct);

    [Description(ToolCatalog.EncountersDescription)]
    public Task<ToolResult> GetEncounters(string patient_id, CancellationToken ct = default) =>
        Tools.GetEncountersAsync(systems, patient_id, ct);

    [Description(ToolCatalog.MedicationsDescription)]
    public Task<ToolResult> GetMedications(string patient_id, CancellationToken ct = default) =>
        Tools.GetMedicationsAsync(systems, patient_id, ct);

    [Description(ToolCatalog.DocumentsDescription)]
    public Task<ToolResult> GetDocuments(string patient_id, string type, CancellationToken ct = default) =>
        Tools.GetDocumentsAsync(systems, patient_id, type, ct);

    [Description(ToolCatalog.GuidelinesDescription)]
    public Task<ToolResult> SearchGuidelines(string query, string doc_set, CancellationToken ct = default) =>
        Tools.SearchGuidelinesAsync(systems, query, doc_set, ct);

    [Description(ToolCatalog.TranslateDescription)]
    public Task<ToolResult> TranslateText(string document_id, string target_language, CancellationToken ct = default) =>
        Tools.TranslateTextAsync(systems, document_id, target_language, ct);

    /// <summary>
    /// Options for <c>AIFunctionFactory.Create</c>: the tool's snake_case name, and the envelope handed back as the
    /// object it is (instead of being serialized by the SDK) so the runtime can record its status and evidence.
    /// </summary>
    public static AIFunctionFactoryOptions Tool(string name) => new()
    {
        Name = name,
        MarshalResult = (result, _, _) => new ValueTask<object?>(result),
    };
}
