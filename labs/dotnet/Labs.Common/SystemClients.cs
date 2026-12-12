using System.Net.Http.Json;
using System.Text.Json;
using Transport = Labs.Common.FakeSystems.Transport;

namespace Labs.Common;

// Typed clients, one per fake system. Each one is a few lines: build the URL, ask the shared transport, return
// a record. The DTOs mirror the JSON of DESIGN.md section 4, so a reader can see what each legacy system says.

// ---- ehr: FHIR-style --------------------------------------------------------------------------------------
public sealed record FhirMeta(string? Source);
public sealed record FhirIdentifier(string? Value);
public sealed record FhirCoding(string? Display);
public sealed record FhirPeriod(string? Start, string? End);
public sealed record FhirEncounter(string Id, FhirMeta? Meta, List<FhirIdentifier>? Identifier, FhirCoding? Class, FhirPeriod? Period);
public sealed record FhirEntry(FhirEncounter Resource);
public sealed record EncounterBundle(int Total, List<FhirEntry>? Entry);

public sealed class EhrClient(Transport http)
{
    public async Task<IReadOnlyList<FhirEncounter>> GetEncountersAsync(string patient, CancellationToken ct = default)
    {
        var bundle = await http.GetAsync<EncounterBundle>("ehr", $"/ehr/fhir/Encounter?patient={Uri.EscapeDataString(patient)}", LabJson.Fhir, ct: ct);
        return bundle?.Entry?.Select(e => e.Resource).ToList() ?? [];
    }
}

// ---- lis: legacy JSON, deliberately not FHIR --------------------------------------------------------------
public sealed record LabRow(string ResultId, string? Accession, string Loinc, string Test, decimal Value, string Unit,
                            string Collected, string Status, string Feed, string? Note);
public sealed record LabResults(string Mrn, string? Loinc, int Count, List<LabRow> Results);

public sealed class LisClient(Transport http)
{
    public async Task<IReadOnlyList<LabRow>> GetResultsAsync(string mrn, string? loinc, CancellationToken ct = default)
    {
        var url = $"/lis/api/results?mrn={Uri.EscapeDataString(mrn)}" + (loinc is null ? "" : $"&loinc={Uri.EscapeDataString(loinc)}");
        return (await http.GetAsync<LabResults>("lis", url, ct: ct))?.Results ?? [];
    }
}

// ---- pharmacy ---------------------------------------------------------------------------------------------
public sealed record DispenseRecord(string DispenseId, string Status, string? HandedOver);
public sealed record MedicationOrder(string OrderId, string Medicine, string Status, string OrderedOn, DispenseRecord? Dispense);
public sealed record MedicationList(string Patient, int Count, List<MedicationOrder> Orders);

public sealed class PharmacyClient(Transport http)
{
    public async Task<IReadOnlyList<MedicationOrder>> GetMedicationsAsync(string patient, CancellationToken ct = default) =>
        (await http.GetAsync<MedicationList>("pharmacy", $"/pharmacy/api/patients/{Uri.EscapeDataString(patient)}/medications", ct: ct))?.Orders ?? [];
}

// ---- docs -------------------------------------------------------------------------------------------------
public sealed record DocumentItem(string DocumentId, string Type, string Date, string? Title, string? Description,
                                  string Language, string Text, string? Patient = null);
public sealed record DocumentList(string Patient, string? Type, int Count, List<DocumentItem> Documents);

public sealed class DocsClient(Transport http)
{
    public async Task<IReadOnlyList<DocumentItem>> GetDocumentsAsync(string patient, string type, CancellationToken ct = default) =>
        (await http.GetAsync<DocumentList>("docs", $"/docs/api/documents?patient={Uri.EscapeDataString(patient)}&type={Uri.EscapeDataString(type)}", ct: ct))?.Documents ?? [];

    /// <summary>One document with its patient, or null when it does not exist.</summary>
    public Task<DocumentItem?> GetDocumentAsync(string documentId, CancellationToken ct = default) =>
        http.GetAsync<DocumentItem>("docs", $"/docs/api/documents/{Uri.EscapeDataString(documentId)}", notFoundIsNull: true, ct: ct);
}

// ---- knowledge: approved documents, no patient data -------------------------------------------------------
public sealed record Passage(string Ref, string DocId, string Version, string Title, string PassageId, string Text, int Score);
public sealed record KnowledgeHits(string Query, string Set, string Lang, int Count, List<Passage> Passages);

public sealed class KnowledgeClient(Transport http)
{
    public async Task<IReadOnlyList<Passage>> SearchAsync(string query, string set, string lang = "en", CancellationToken ct = default) =>
        (await http.GetAsync<KnowledgeHits>("knowledge", $"/knowledge/api/search?q={Uri.EscapeDataString(query)}&set={Uri.EscapeDataString(set)}&lang={lang}", ct: ct))?.Passages ?? [];
}

// ---- translate: a fixed phrase table standing in for a translation service --------------------------------
public sealed record TranslatedSentence(int Seq, string SourceText, string? Text, bool Translated);
public sealed record TranslationReply(string Engine, string SourceLanguage, string TargetLanguage, List<TranslatedSentence> Sentences);

public sealed class TranslateClient(Transport http)
{
    public async Task<IReadOnlyList<TranslatedSentence>> TranslateAsync(string source, string target, IReadOnlyList<string> sentences, CancellationToken ct = default)
    {
        var body = new { source_language = source, target_language = target, sentences };
        return (await http.PostAsync<TranslationReply>("translate", "/translate/api/translate", body, ct))?.Sentences ?? [];
    }
}

// ---- consent ----------------------------------------------------------------------------------------------
public sealed record ConsentRecord(string Id, string Status, string? Expires, List<string> Purposes);
public sealed record ConsentList(string Patient, int Count, List<ConsentRecord> Consents);
public sealed record CareTeam(string Clinician, List<string> Patients);

public sealed class ConsentClient(Transport http)
{
    public async Task<IReadOnlyList<ConsentRecord>> GetConsentsAsync(string patient, CancellationToken ct = default) =>
        (await http.GetAsync<ConsentList>("consent", $"/consent/api/consents?patient={Uri.EscapeDataString(patient)}", ct: ct))?.Consents ?? [];

    public async Task<IReadOnlyList<string>> GetCareTeamAsync(string clinician, CancellationToken ct = default) =>
        (await http.GetAsync<CareTeam>("consent", $"/consent/api/care-team?clinician={Uri.EscapeDataString(clinician)}", ct: ct))?.Patients ?? [];
}

// ---- admin: teaching controls (not an application system, so not counted as an application request) --------
public sealed record LoggedRequest(int Seq, string Time, string System, string Method, string Path, string? Query,
                                   int Status, double Ms, string? Fault);
public sealed record RequestLogPage(int Count, List<LoggedRequest> Requests);
public sealed record ActiveFault(string System, string Mode, int Times, int? DelayMs);
public sealed record FaultList(List<ActiveFault> Faults);

public sealed class AdminClient : IDisposable
{
    private readonly HttpClient _http;

    internal AdminClient(string baseUrl) => _http = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };

    public async Task<IReadOnlyList<LoggedRequest>> GetRequestsAsync(int limit = 50, CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<RequestLogPage>($"admin/requests?limit={limit}", LabJson.Options, ct))?.Requests ?? [];

    public async Task ClearRequestsAsync(CancellationToken ct = default) => (await _http.DeleteAsync("admin/requests", ct)).EnsureSuccessStatusCode();

    /// <param name="times">0 keeps the fault until it is cleared.</param>
    public async Task SetFaultAsync(string system, string mode, int times = 0, int? delayMs = null, CancellationToken ct = default) =>
        (await _http.PostAsJsonAsync("admin/faults", new { system, mode, times, delay_ms = delayMs }, LabJson.Options, ct)).EnsureSuccessStatusCode();

    public async Task<IReadOnlyList<ActiveFault>> GetFaultsAsync(CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<FaultList>("admin/faults", LabJson.Options, ct))?.Faults ?? [];

    public async Task ClearFaultsAsync(CancellationToken ct = default) => (await _http.DeleteAsync("admin/faults", ct)).EnsureSuccessStatusCode();

    public void Dispose() => _http.Dispose();
}
