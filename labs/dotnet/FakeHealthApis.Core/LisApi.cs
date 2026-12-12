using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a laboratory information system with an older, home-grown JSON API: flat rows, its own field
/// names, not FHIR. Unknown patients answer 200 with zero rows, as many real systems do.
/// </summary>
internal static class LisApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/lis/api/results", (string? mrn, string? loinc) =>
        {
            if (string.IsNullOrEmpty(mrn))
                return Reply.Error(400, "missing_parameter", "Query parameter 'mrn' is required");

            var rows = fx.OfType("Observation")
                .Where(o => Fixtures.PatientOf(o) == mrn)
                .Where(o => Fixtures.SourceOf(o) is "lis" or "hl7v2-feed")
                .Where(o => o["valueQuantity"] is JsonObject)
                .Where(o => string.IsNullOrEmpty(loinc) || Fixtures.Str(Fixtures.At(o["code"]?["coding"], 0)?["code"]) == loinc)
                .Select(o => new
                {
                    Collected = Fixtures.Str(o["effectiveDateTime"]) ?? "",
                    Id = Fixtures.Str(o["id"]) ?? "",
                    Row = new JsonObject
                    {
                        ["result_id"] = Fixtures.Str(o["id"]),
                        ["accession"] = Fixtures.Str(Fixtures.At(o["identifier"], 0)?["value"]),
                        ["loinc"] = Fixtures.Str(Fixtures.At(o["code"]?["coding"], 0)?["code"]),
                        ["test"] = Fixtures.Str(o["code"]?["text"]),
                        ["value"] = Fixtures.Copy(o["valueQuantity"]?["value"]),
                        ["unit"] = Fixtures.Str(o["valueQuantity"]?["unit"]),
                        ["collected"] = Fixtures.Str(o["effectiveDateTime"]),
                        ["status"] = Fixtures.Str(o["status"]),
                        ["feed"] = Fixtures.SourceOf(o),
                        ["note"] = Fixtures.Str(Fixtures.At(o["note"], 0)?["text"]),
                    },
                })
                .OrderByDescending(x => x.Collected, StringComparer.Ordinal)
                .ThenBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => (JsonNode?)x.Row)
                .ToArray();

            return Reply.Json(new JsonObject
            {
                ["mrn"] = mrn, ["loinc"] = string.IsNullOrEmpty(loinc) ? null : loinc,
                ["count"] = rows.Length, ["results"] = new JsonArray(rows),
            });
        });
    }
}
