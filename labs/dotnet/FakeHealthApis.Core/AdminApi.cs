using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Control routes for teaching: arm a simulated failure, read the request log. Index and health live here
/// too. None of these need the API key and none are logged.
/// </summary>
internal static class AdminApi
{
    private static readonly string[] Modes = { "error", "slow", "timeout" };

    public static void Map(WebApplication app, Fixtures fx, FaultStore faults, RequestLog log)
    {
        app.MapGet("/health", () => Reply.Json(new JsonObject { ["status"] = "ok" }));

        app.MapGet("/", () => Reply.Json(new JsonObject
        {
            ["name"] = "Fake Health APIs", ["synthetic"] = true, ["demo_date"] = fx.DemoDate,
            ["systems"] = new JsonArray(
                Describe("ehr", "Electronic health record", "FHIR REST",
                    "GET /ehr/fhir/Patient/{id}", "GET /ehr/fhir/Encounter?patient={id}"),
                Describe("lis", "Laboratory information system", "legacy JSON",
                    "GET /lis/api/results?mrn={id}&loinc={code}"),
                Describe("pharmacy", "Pharmacy", "REST JSON",
                    "GET /pharmacy/api/patients/{id}/medications"),
                Describe("docs", "Document store", "REST JSON",
                    "GET /docs/api/documents?patient={id}&type={type}", "GET /docs/api/documents/{document_id}"),
                Describe("knowledge", "Approved knowledge search", "REST JSON",
                    "GET /knowledge/api/search?q={text}&set={policy|discharge-education}&lang={en|ta}"),
                Describe("translate", "Translation service (phrase table)", "REST JSON",
                    "POST /translate/api/translate"),
                Describe("consent", "Consent and care team", "REST JSON",
                    "GET /consent/api/consents?patient={id}", "GET /consent/api/care-team?clinician={id}")),
            ["scripted_model"] = "/v1",
        }));

        app.MapPost("/admin/faults", async (HttpContext ctx) =>
        {
            var body = await Reply.ReadBodyAsync(ctx.Request) as JsonObject;
            var system = Fixtures.Str(body?["system"]);
            var mode = Fixtures.Str(body?["mode"]);
            if (system is null || !SystemGate.Systems.Contains(system))
                return Reply.Error(400, "bad_request", "system must be one of: " + string.Join(", ", SystemGate.Systems));
            if (mode is null || !Modes.Contains(mode))
                return Reply.Error(400, "bad_request", "mode must be one of: " + string.Join(", ", Modes));

            var times = 1;
            if (body!["times"] is JsonNode t && !(t is JsonValue tv && tv.TryGetValue<int>(out times) && times >= 0))
                return Reply.Error(400, "bad_request", "times must be a whole number, 0 or more");
            int? delay = null;
            if (body["delay_ms"] is JsonNode d)
            {
                if (d is JsonValue dv && dv.TryGetValue<int>(out var dms) && dms >= 0) delay = dms;
                else return Reply.Error(400, "bad_request", "delay_ms must be a whole number, 0 or more, or null");
            }

            faults.Set(new Fault { System = system, Mode = mode, Times = times, DelayMs = delay });
            return Reply.Json(new JsonObject { ["faults"] = faults.ToJson() });
        });

        app.MapGet("/admin/faults", () => Reply.Json(new JsonObject { ["faults"] = faults.ToJson() }));

        app.MapDelete("/admin/faults", () =>
        {
            faults.Clear();
            return Reply.Json(new JsonObject { ["faults"] = new JsonArray() });
        });

        app.MapGet("/admin/requests", (string? limit) =>
        {
            var n = int.TryParse(limit, out var parsed) && parsed > 0 ? parsed : 50;
            return Reply.Json(log.Snapshot(n));
        });

        app.MapDelete("/admin/requests", () =>
        {
            log.Clear();
            return Reply.Json(new JsonObject { ["count"] = 0, ["requests"] = new JsonArray() });
        });
    }

    private static JsonNode Describe(string id, string name, string style, params string[] routes) => new JsonObject
    {
        ["id"] = id, ["name"] = name, ["style"] = style,
        ["routes"] = new JsonArray(routes.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
    };
}
