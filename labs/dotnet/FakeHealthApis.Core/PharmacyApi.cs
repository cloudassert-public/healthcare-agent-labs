using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a pharmacy system: orders and the separate dispense (hand-over) records.
/// An order with no dispense record has "dispense": null, which is not the same as "not dispensed".
/// </summary>
internal static class PharmacyApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/pharmacy/api/patients/{id}/medications", (string id) =>
        {
            var dispenses = fx.OfType("MedicationDispense").Where(d => Fixtures.PatientOf(d) == id).ToList();

            var orders = fx.OfType("MedicationRequest")
                .Where(r => Fixtures.PatientOf(r) == id)
                .Select(r =>
                {
                    var orderId = Fixtures.Str(r["id"]);
                    var dispense = dispenses.FirstOrDefault(d =>
                        Fixtures.Str(Fixtures.At(d["authorizingPrescription"], 0)?["reference"]) == "MedicationRequest/" + orderId);
                    return (JsonNode?)new JsonObject
                    {
                        ["order_id"] = orderId,
                        ["medicine"] = Fixtures.Str(r["medicationCodeableConcept"]?["text"]),
                        ["status"] = Fixtures.Str(r["status"]),
                        ["ordered_on"] = Fixtures.Str(r["authoredOn"]),
                        ["dispense"] = dispense is null ? null : new JsonObject
                        {
                            ["dispense_id"] = Fixtures.Str(dispense["id"]),
                            ["status"] = Fixtures.Str(dispense["status"]),
                            ["handed_over"] = Fixtures.Str(dispense["whenHandedOver"]),
                        },
                    };
                })
                .ToArray();

            return Reply.Json(new JsonObject { ["patient"] = id, ["count"] = orders.Length, ["orders"] = new JsonArray(orders) });
        });
    }
}
