using System.Reflection;
using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// The shared synthetic data (labs/fixtures/*.json), loaded once from embedded resources.
/// All data is fictional. The seven fake systems only ever read from here.
/// </summary>
internal sealed class Fixtures
{
    public JsonArray Resources { get; }
    public JsonArray KnowledgeDocuments { get; }
    public JsonObject TranslationPairs { get; }
    public JsonArray Clinicians { get; }
    public JsonArray Consents { get; }
    public string DemoDate { get; }

    public Fixtures()
    {
        var records = Load("records.json");
        Resources = records["resources"]!.AsArray();
        DemoDate = Str(records["demo_date"]) ?? "2026-12-11";
        KnowledgeDocuments = Load("knowledge.json")["documents"]!.AsArray();
        TranslationPairs = Load("translations.json")["pairs"]!.AsObject();
        var access = Load("access.json");
        Clinicians = access["clinicians"]!.AsArray();
        Consents = access["consents"]!.AsArray();
    }

    private static JsonNode Load(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("fixtures/" + name)
            ?? throw new InvalidOperationException("Embedded fixture missing: " + name);
        return JsonNode.Parse(stream)!;
    }

    // ---- helpers shared by the system files --------------------------------------------------

    /// <summary>All resources of one type, in fixture order.</summary>
    public IEnumerable<JsonObject> OfType(string resourceType) =>
        Resources.OfType<JsonObject>().Where(r => Str(r["resourceType"]) == resourceType);

    /// <summary>The patient id of a resource ("Patient/demo-p001" becomes "demo-p001").</summary>
    public static string? PatientOf(JsonNode resource)
    {
        var reference = Str(resource["subject"]?["reference"]);
        return reference is not null && reference.StartsWith("Patient/", StringComparison.Ordinal)
            ? reference["Patient/".Length..] : null;
    }

    /// <summary>The origin of a resource without the "urn:demo:" prefix ("lis", "ehr", ...).</summary>
    public static string? SourceOf(JsonNode resource)
    {
        var source = Str(resource["meta"]?["source"]);
        return source is not null && source.StartsWith("urn:demo:", StringComparison.Ordinal)
            ? source["urn:demo:".Length..] : source;
    }

    public static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Array element or null, never throws.</summary>
    public static JsonNode? At(JsonNode? node, int index) =>
        node is JsonArray a && index >= 0 && index < a.Count ? a[index] : null;

    /// <summary>Copy a node so it can be attached to a new response object.</summary>
    public static JsonNode? Copy(JsonNode? node) => node?.DeepClone();
}
