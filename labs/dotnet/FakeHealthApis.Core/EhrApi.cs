using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a hospital EHR that speaks FHIR REST (Patient and Encounter reads). Errors use the FHIR
/// OperationOutcome shape, unlike the other systems.
/// </summary>
internal static class EhrApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/ehr/fhir/Patient/{id}", (string id) =>
        {
            var patient = fx.OfType("Patient").FirstOrDefault(p => Fixtures.Str(p["id"]) == id);
            return patient is null
                ? Reply.OperationOutcome(404, "not-found", $"Patient {id} not found")
                : Reply.Json(patient.DeepClone());
        });

        app.MapGet("/ehr/fhir/Encounter", (string? patient) =>
        {
            if (string.IsNullOrEmpty(patient))
                return Reply.OperationOutcome(400, "required", "Query parameter 'patient' is required");

            // Every encounter of the patient, whatever feed it came from (the billing feed duplicates one visit).
            var entries = fx.OfType("Encounter")
                .Where(e => Fixtures.PatientOf(e) == patient)
                .Select(e => (JsonNode?)new JsonObject { ["resource"] = e.DeepClone() })
                .ToArray();
            return Reply.Json(new JsonObject
            {
                ["resourceType"] = "Bundle", ["type"] = "searchset",
                ["total"] = entries.Length, ["entry"] = new JsonArray(entries),
            });
        });
    }
}
