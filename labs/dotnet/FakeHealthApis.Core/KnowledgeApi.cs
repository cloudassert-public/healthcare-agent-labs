using System.Text.Json.Nodes;

namespace FakeHealthApis;

/// <summary>
/// Imitates a search service over approved policy and education documents. No patient data lives here.
/// Ranking is deliberately simple (count of query words found), so a class can predict the result.
/// </summary>
internal static class KnowledgeApi
{
    public static void Map(WebApplication app, Fixtures fx)
    {
        app.MapGet("/knowledge/api/search", (string? q, string? set, string? lang) =>
        {
            if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(set))
                return Reply.Error(400, "missing_parameter", "Query parameters 'q' and 'set' are required");
            lang = string.IsNullOrEmpty(lang) ? "en" : lang;

            // Distinct lowercase words of 3+ characters, split on anything that is not a letter or digit.
            var words = SplitWords(q.ToLowerInvariant()).Where(w => w.Length >= 3).Distinct().ToList();

            var hits = new List<(string Ref, int Score, JsonObject Item)>();
            foreach (var doc in fx.KnowledgeDocuments.OfType<JsonObject>())
            {
                if (Fixtures.Str(doc["set"]) != set || Fixtures.Str(doc["lang"]) != lang
                    || Fixtures.Str(doc["status"]) != "approved") continue;
                var docId = Fixtures.Str(doc["id"]) ?? "";
                var version = Fixtures.Str(doc["version"]) ?? "";
                var title = Fixtures.Str(doc["title"]) ?? "";
                foreach (var p in doc["passages"]!.AsArray().OfType<JsonObject>())
                {
                    var passageId = Fixtures.Str(p["id"]) ?? "";
                    var text = Fixtures.Str(p["text"]) ?? "";
                    var haystack = (text + " " + title).ToLowerInvariant();
                    var score = words.Count(w => haystack.Contains(w, StringComparison.Ordinal));
                    if (score <= 0) continue;
                    var reference = $"{docId}@{version}#{passageId}";
                    hits.Add((reference, score, new JsonObject
                    {
                        ["ref"] = reference, ["doc_id"] = docId, ["version"] = version, ["title"] = title,
                        ["passage_id"] = passageId, ["text"] = text, ["score"] = score,
                    }));
                }
            }

            var top = hits.OrderByDescending(h => h.Score).ThenBy(h => h.Ref, StringComparer.Ordinal)
                .Take(3).Select(h => (JsonNode?)h.Item).ToArray();
            return Reply.Json(new JsonObject
            {
                ["query"] = q, ["set"] = set, ["lang"] = lang,
                ["count"] = top.Length, ["passages"] = new JsonArray(top),
            });
        });
    }

    private static IEnumerable<string> SplitWords(string text)
    {
        var current = new System.Text.StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) current.Append(ch);
            else if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
        }
        if (current.Length > 0) yield return current.ToString();
    }
}
