using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a consent and access service: who is on a clinician's care team, and which patient consents
/// are on file. The application asks this before reading patient data; the model never does.
/// </summary>
internal static class ConsentApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/consent/api/consents", (string? patient) =>
        {
            if (string.IsNullOrEmpty(patient))
                return Reply.Error(400, "missing_parameter", "Query parameter 'patient' is required");
            var consents = fx.Consents.OfType<JsonObject>()
                .Where(c => Fixtures.Str(c["patient"]) == patient)
                .Select(c => (JsonNode?)new JsonObject
                {
                    ["id"] = Fixtures.Str(c["id"]), ["status"] = Fixtures.Str(c["status"]),
                    ["expires"] = Fixtures.Str(c["expires"]), ["purposes"] = Fixtures.Copy(c["purposes"]),
                })
                .ToArray();
            return Reply.Json(new JsonObject { ["patient"] = patient, ["count"] = consents.Length, ["consents"] = new JsonArray(consents) });
        });

        app.MapGet("/consent/api/care-team", (string? clinician) =>
        {
            if (string.IsNullOrEmpty(clinician))
                return Reply.Error(400, "missing_parameter", "Query parameter 'clinician' is required");
            var entry = fx.Clinicians.OfType<JsonObject>().FirstOrDefault(c => Fixtures.Str(c["id"]) == clinician);
            return Reply.Json(new JsonObject
            {
                ["clinician"] = clinician,
                ["patients"] = entry?["care_team"] is JsonNode team ? team.DeepClone() : new JsonArray(),
            });
        });
    }
}
