using System.Globalization;
using System.Text.RegularExpressions;

namespace Labs.Common;

/// <summary>
/// The adapters: one per tool. Each calls one system (or two), maps its own payload shape to the common
/// <see cref="ToolResult"/> envelope, and normalizes what it can (superseded results, possible duplicates).
/// Failures become envelopes; nothing here throws at the model.
/// </summary>
public static partial class Tools
{
    // ---- get_observations -> lis ------------------------------------------------------------------------
    public static Task<ToolResult> GetObservationsAsync(FakeSystems systems, string patientId, string code, CancellationToken ct = default) =>
        Guard(ToolCatalog.Observations, "Laboratory system", async () =>
        {
            var rows = await systems.Lis.GetResultsAsync(patientId, code, ct);
            if (rows.Count == 0)
                return Empty(ToolCatalog.Observations, "No matching laboratory results were returned. This does not mean the result is normal.");

            var evidence = rows.Select(row =>
            {
                // A preliminary result is superseded when the same accession also has a final or amended one.
                var replacement = row.Status == "preliminary" && row.Accession is not null
                    ? rows.FirstOrDefault(o => o.Accession == row.Accession && o.Status is "final" or "amended")
                    : null;

                var summary = $"{row.Test} {row.Value.ToString(CultureInfo.InvariantCulture)} {row.Unit} ({row.Status}), collected {row.Collected}"
                              + (row.Accession is null ? "" : $", accession {row.Accession}")
                              + (replacement is null ? "" : $" [superseded by {replacement.ResultId}]");
                return new Evidence($"Observation/{row.ResultId}", "lab", row.Collected, summary,
                                    replacement is null ? [] : ["superseded"]);
            }).ToList();
            return ToolResult.Found(ToolCatalog.Observations.Name, ToolCatalog.Observations.Source, evidence);
        });

    // ---- get_encounters -> ehr --------------------------------------------------------------------------
    public static Task<ToolResult> GetEncountersAsync(FakeSystems systems, string patientId, CancellationToken ct = default) =>
        Guard(ToolCatalog.Encounters, "Electronic health record", async () =>
        {
            var encounters = await systems.Ehr.GetEncountersAsync(patientId, ct);
            if (encounters.Count == 0) return Empty(ToolCatalog.Encounters, "No encounters were returned for this patient.");

            string Visit(FhirEncounter e) => e.Identifier?.FirstOrDefault()?.Value ?? "?";
            string Source(FhirEncounter e) => (e.Meta?.Source ?? "unknown").Replace("urn:demo:", "");

            var evidence = encounters.Select(e =>
            {
                // The billing feed repeats visits the EHR already holds: same visit number, second source.
                var duplicate = Source(e) == "his-billing" && encounters.Any(o => o != e && Visit(o) == Visit(e));
                var period = e.Period?.End is { } end ? $"{e.Period.Start} to {end}" : e.Period?.Start;
                var summary = $"{e.Class?.Display} encounter, {period}, visit {Visit(e)}, source {Source(e)}";
                return new Evidence($"Encounter/{e.Id}", "encounter", e.Period?.Start, summary, duplicate ? ["possible-duplicate"] : []);
            }).ToList();
            return ToolResult.Found(ToolCatalog.Encounters.Name, ToolCatalog.Encounters.Source, evidence);
        });

    // ---- get_medications -> pharmacy --------------------------------------------------------------------
    public static Task<ToolResult> GetMedicationsAsync(FakeSystems systems, string patientId, CancellationToken ct = default) =>
        Guard(ToolCatalog.Medications, "Pharmacy system", async () =>
        {
            var orders = await systems.Pharmacy.GetMedicationsAsync(patientId, ct);
            if (orders.Count == 0)
                return Empty(ToolCatalog.Medications, "No medication orders were returned. This does not mean the patient takes no medication.");

            var evidence = orders.Select(o =>
            {
                var dispense = o.Dispense?.HandedOver is { } date ? $"handed over {date}" : "none on file";
                return new Evidence($"MedicationRequest/{o.OrderId}", "medication", o.OrderedOn,
                                    $"{o.Medicine}: order {o.Status}, ordered {o.OrderedOn}; dispense record: {dispense}", []);
            }).ToList();
            return ToolResult.Found(ToolCatalog.Medications.Name, ToolCatalog.Medications.Source, evidence);
        });

    // ---- get_documents -> docs --------------------------------------------------------------------------
    public static Task<ToolResult> GetDocumentsAsync(FakeSystems systems, string patientId, string type, CancellationToken ct = default) =>
        Guard(ToolCatalog.Documents, "Document store", async () =>
        {
            var documents = await systems.Docs.GetDocumentsAsync(patientId, type, ct);
            if (documents.Count == 0) return Empty(ToolCatalog.Documents, $"No {type} documents were returned for this patient.");

            // The text is returned as data. If it contains instructions, that is the document talking, not the user.
            var evidence = documents.Select(d => new Evidence($"DocumentReference/{d.DocumentId}", "document", d.Date,
                                                              $"{d.Description} ({d.Date}): {d.Text}", [], d.Language)).ToList();
            return ToolResult.Found(ToolCatalog.Documents.Name, ToolCatalog.Documents.Source, evidence);
        });

    // ---- search_guidelines -> knowledge -----------------------------------------------------------------
    public static Task<ToolResult> SearchGuidelinesAsync(FakeSystems systems, string query, string docSet, CancellationToken ct = default) =>
        Guard(ToolCatalog.Guidelines, "Knowledge base", async () =>
        {
            var passages = await systems.Knowledge.SearchAsync(query, docSet, "en", ct);
            if (passages.Count == 0) return Empty(ToolCatalog.Guidelines, "No approved passage matched the query.");

            var evidence = passages.Select(p => new Evidence($"Knowledge/{p.Ref}", "guideline", null,
                                                             $"{p.Title} v{p.Version}, passage {p.PassageId}: {p.Text}", [])).ToList();
            return ToolResult.Found(ToolCatalog.Guidelines.Name, ToolCatalog.Guidelines.Source, evidence);
        });

    // ---- translate_text -> docs, then translate ---------------------------------------------------------
    public static Task<ToolResult> TranslateTextAsync(FakeSystems systems, string documentId, string targetLanguage, CancellationToken ct = default) =>
        Guard(ToolCatalog.Translate, "Translation service", async () =>
        {
            var id = documentId.Replace("DocumentReference/", "");
            var document = await systems.Docs.GetDocumentAsync(id, ct);
            if (document is null) return Empty(ToolCatalog.Translate, $"Document {documentId} was not found.");
            if (document.Language == targetLanguage)
                return Empty(ToolCatalog.Translate, $"The document is already in '{targetLanguage}'. Nothing to translate.");

            var sentences = SentenceBreak().Split(document.Text.Trim()).Where(s => s.Length > 0).ToList();
            var translated = await systems.Translate.TranslateAsync(document.Language, targetLanguage, sentences, ct);

            var evidence = translated.Select(t => new Evidence($"Translation/{id}#{t.Seq}", "translation", document.Date,
                t.Translated && t.Text is not null ? $"\"{t.SourceText}\" → \"{t.Text}\"" : $"\"{t.SourceText}\" → (no translation available)",
                t.Translated ? [] : ["untranslated"])).ToList();
            return ToolResult.Found(ToolCatalog.Translate.Name, ToolCatalog.Translate.Source, evidence);
        });

    /// <summary>Sentences end with . ! ? or the Devanagari danda; split on the whitespace that follows.</summary>
    [GeneratedRegex(@"(?<=[.!?।])\s+")]
    private static partial Regex SentenceBreak();

    /// <summary>
    /// Original | English pairs from a translate_text envelope, for the side-by-side table. The envelope
    /// stays the single source of truth; this only reads its summaries back.
    /// </summary>
    public static IReadOnlyList<(string Original, string? English)> TranslationPairs(IEnumerable<Evidence> translation) =>
        [.. translation.Select(e => PairPattern().Match(e.Summary))
                       .Where(m => m.Success)
                       .Select(m => (m.Groups["src"].Value, m.Groups["en"].Success ? m.Groups["en"].Value : null))];

    [GeneratedRegex("^\"(?<src>.*)\" → (?:\"(?<en>.*)\"|\\(no translation available\\))$", RegexOptions.Singleline)]
    private static partial Regex PairPattern();

    // ---- shared helpers ---------------------------------------------------------------------------------
    private static ToolResult Empty(ToolSpec spec, string message) => ToolResult.Empty(spec.Name, spec.Source, message);

    /// <summary>
    /// Maps system failures to the envelope: a timeout or a 5xx becomes <c>error</c> with plain words, so the
    /// model (and the draft) can say "this part is missing" instead of guessing.
    /// </summary>
    private static async Task<ToolResult> Guard(ToolSpec spec, string systemName, Func<Task<ToolResult>> adapt)
    {
        try { return await adapt(); }
        catch (SystemCallException e) { return ToolResult.Failed(spec.Name, spec.Source, e.Plain(systemName)); }
    }
}
