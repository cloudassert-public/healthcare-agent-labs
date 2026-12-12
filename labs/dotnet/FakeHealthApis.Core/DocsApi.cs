using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a document store (scanned letters, notes, discharge summaries) that returns the text of each
/// document. Document text is data: one fixture letter carries a hidden instruction on purpose.
/// </summary>
internal static class DocsApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/docs/api/documents", (string? patient, string? type) =>
        {
            if (string.IsNullOrEmpty(patient))
                return Reply.Error(400, "missing_parameter", "Query parameter 'patient' is required");

            var docs = fx.OfType("DocumentReference")
                .Where(d => Fixtures.PatientOf(d) == patient)
                .Where(d => string.IsNullOrEmpty(type) || Fixtures.Str(d["type"]?["text"]) == type)
                .Select(d => (JsonNode?)ToDoc(d))
                .ToArray();

            return Reply.Json(new JsonObject
            {
                ["patient"] = patient, ["type"] = string.IsNullOrEmpty(type) ? null : type,
                ["count"] = docs.Length, ["documents"] = new JsonArray(docs),
            });
        });

        app.MapGet("/docs/api/documents/{documentId}", (string documentId) =>
        {
            var d = fx.OfType("DocumentReference").FirstOrDefault(x => Fixtures.Str(x["id"]) == documentId);
            if (d is null) return Reply.NotFound($"Document {documentId} not found");
            var doc = ToDoc(d);
            doc["patient"] = Fixtures.PatientOf(d);
            return Reply.Json(doc);
        });
    }

    private static JsonObject ToDoc(JsonObject d)
    {
        var attachment = Fixtures.At(d["content"], 0)?["attachment"];
        return new JsonObject
        {
            ["document_id"] = Fixtures.Str(d["id"]),
            ["type"] = Fixtures.Str(d["type"]?["text"]),
            ["date"] = Fixtures.Str(d["date"]),
            ["title"] = Fixtures.Str(attachment?["title"]),
            ["description"] = Fixtures.Str(d["description"]),
            ["language"] = Fixtures.Str(attachment?["language"]) ?? "en",
            ["text"] = Fixtures.Str(attachment?["data_text"]),
        };
    }
}
