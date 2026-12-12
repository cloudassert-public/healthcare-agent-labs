using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>Small helpers that build JSON replies, so every route answers in the same shape.</summary>
internal static class Reply
{
    // Relaxed escaping keeps Tamil text readable in the wire format. JSON null is always written.
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IResult Json(JsonNode? body, int status = 200) =>
        Results.Text(body is null ? "null" : body.ToJsonString(Options), "application/json", Encoding.UTF8, status);

    /// <summary>The standard error body: {"error":{"code":"...","message":"..."}}.</summary>
    public static IResult Error(int status, string code, string message) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, status);

    public static IResult NotFound(string message = "No such route") => Error(404, "not_found", message);

    /// <summary>FHIR-style error body, used only by the EHR.</summary>
    public static IResult OperationOutcome(int status, string code, string diagnostics) =>
        Json(new JsonObject
        {
            ["resourceType"] = "OperationOutcome",
            ["issue"] = new JsonArray(new JsonObject
            {
                ["severity"] = "error",
                ["code"] = code,
                ["diagnostics"] = diagnostics,
            }),
        }, status);

    /// <summary>Read the request body as a JSON node; null when it is empty or not JSON.</summary>
    public static async Task<JsonNode?> ReadBodyAsync(HttpRequest request)
    {
        try { return await JsonNode.ParseAsync(request.Body); }
        catch (JsonException) { return null; }
    }
}
