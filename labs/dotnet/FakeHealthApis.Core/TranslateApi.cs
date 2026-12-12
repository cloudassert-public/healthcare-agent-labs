using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a machine-translation service. Here it is a fixed phrase table: a sentence it does not know
/// comes back untranslated (text null), never guessed.
/// </summary>
internal static class TranslateApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapPost("/translate/api/translate", async (HttpContext ctx) =>
        {
            var body = await Reply.ReadBodyAsync(ctx.Request) as JsonObject;
            var source = Fixtures.Str(body?["source_language"]);
            var target = Fixtures.Str(body?["target_language"]);
            var sentences = body?["sentences"] as JsonArray;
            if (source is null || target is null || sentences is null
                || sentences.Any(s => Fixtures.Str(s) is null))
                return Reply.Error(400, "bad_request",
                    "Body must be {\"source_language\":\"..\",\"target_language\":\"..\",\"sentences\":[\"..\"]}");

            if (fx.TranslationPairs[$"{source}>{target}"] is not JsonObject table)
                return Reply.Error(422, "unsupported_language_pair", $"No phrase table for {source}>{target}");

            var results = new JsonArray();
            var seq = 0;
            foreach (var node in sentences)
            {
                var original = Fixtures.Str(node)!;
                var translated = Fixtures.Str(table[original.Trim()]);
                results.Add(new JsonObject
                {
                    ["seq"] = ++seq, ["source_text"] = original,
                    ["text"] = translated, ["translated"] = translated is not null,
                });
            }
            return Reply.Json(new JsonObject
            {
                ["engine"] = "simulated phrase table",
                ["source_language"] = source, ["target_language"] = target, ["sentences"] = results,
            });
        });
    }
}
