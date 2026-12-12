using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FakeHealthApis;

/// <summary>
/// A deterministic stand-in for a language model, served at /v1 in the OpenAI chat-completions shape.
/// It is a rule interpreter, not a model, and every answer it writes says so. It lets the labs run with
/// no model configured, in tests, and as a fallback on the day. The numbered comments follow the
/// algorithm in labs/DESIGN.md section 5.
/// </summary>
internal static class ScriptedModel
{
    private static readonly string[] WriteWords = { "update", "change the", "add a note", "delete", "cancel" };

    private static int _completionCounter;
    private static int _callCounter;

    private sealed record Call(string Name, JsonNode? Args);

    public static void Map(WebApplication app)
    {
        app.MapGet("/v1/models", () => Reply.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(new JsonObject
            {
                ["id"] = "scripted-demo", ["object"] = "model", ["owned_by"] = "healthcare-agent-labs",
            }),
        }));

        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            var body = await Reply.ReadBodyAsync(ctx.Request) as JsonObject;
            if (body is null) return InvalidRequest("The request body must be a JSON object.");
            if (body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var stream) && stream)
                return InvalidRequest("The scripted model does not stream.");
            if (body["messages"] is not JsonArray)
                return InvalidRequest("The request needs a 'messages' array.");
            return Reply.Json(Complete(body));
        });
    }

    private static IResult InvalidRequest(string message) =>
        Reply.Json(new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = "invalid_request_error" },
        }, 400);

    // ---- the algorithm ----------------------------------------------------------------------------

    private static JsonObject Complete(JsonObject request)
    {
        var messages = (request["messages"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new();

        // 1. question = text of the last user message; after = the messages that follow it.
        var lastUser = messages.FindLastIndex(m => Role(m) == "user");
        var question = lastUser >= 0 ? Text(messages[lastUser]["content"]) : "";
        var q = question.ToLowerInvariant();
        var after = messages.Skip(lastUser + 1).ToList();

        // 2. patient = first demo-pNNN in the question, else in the system messages.
        var pattern = new Regex("demo-p[0-9]{3}");
        var inQuestion = pattern.Match(question);
        var patient = inQuestion.Success ? inQuestion.Value
            : messages.Where(m => Role(m) == "system").Select(m => pattern.Match(Text(m["content"])))
                .FirstOrDefault(m => m.Success)?.Value;

        // 3. available = function names offered in "tools".
        var available = (request["tools"] as JsonArray)?.OfType<JsonObject>()
            .Select(t => Fixtures.Str(t["function"]?["name"])).OfType<string>().ToHashSet() ?? new();

        // 4. made = tool calls already proposed after the question; results = tool messages, paired with the call name.
        var made = new List<Call>();
        var idToName = new Dictionary<string, string>();
        var toolCallMessages = 0;
        foreach (var m in after.Where(m => Role(m) == "assistant"))
        {
            if (m["tool_calls"] is not JsonArray calls || calls.Count == 0) continue;
            toolCallMessages++;
            foreach (var c in calls.OfType<JsonObject>())
            {
                var name = Fixtures.Str(c["function"]?["name"]) ?? "";
                made.Add(new Call(name, ParseArguments(c["function"]?["arguments"])));
                if (Fixtures.Str(c["id"]) is { } id) idToName[id] = name;
            }
        }
        var results = after.Where(m => Role(m) == "tool").Select(m =>
        {
            var id = Fixtures.Str(m["tool_call_id"]);
            var name = id is not null && idToName.TryGetValue(id, out var n) ? n : Fixtures.Str(m["name"]) ?? "tool";
            return (Name: name, Raw: Text(m["content"]));
        }).ToList();

        // 5. planned = what this question calls for, each call once.
        var planned = new List<Call>();
        void Plan(string name, params (string Key, string Value)[] args)
        {
            var obj = new JsonObject();
            foreach (var (k, v) in args) obj[k] = v;
            var call = new Call(name, obj);
            if (!planned.Any(c => Same(c, call))) planned.Add(call);
        }

        // 5.1 keyword rules (need a patient and the tool offered)
        var matched = false;
        if (patient is not null)
        {
            void Rule(string tool, string[] keywords, params (string, string)[] args)
            {
                if (!keywords.Any(k => q.Contains(k, StringComparison.Ordinal))) return;
                matched = true;
                if (available.Contains(tool)) Plan(tool, args);
            }
            Rule("get_observations", new[] { "hba1c", "a1c" }, ("patient_id", patient), ("code", "4548-4"));
            Rule("get_observations", new[] { "ldl" }, ("patient_id", patient), ("code", "18262-6"));
            Rule("get_observations", new[] { "creatinine" }, ("patient_id", patient), ("code", "2160-0"));
            Rule("get_encounters", new[] { "visit", "encounter" }, ("patient_id", patient));
            Rule("get_medications", new[] { "medication", "medicine", "pharmacy" }, ("patient_id", patient));
            Rule("get_documents", new[] { "referral" }, ("patient_id", patient), ("type", "referral"));
            Rule("get_documents", new[] { "tamil", "clinic note", "outside" }, ("patient_id", patient), ("type", "outside-note"));
        }
        if (available.Contains("search_guidelines") && (q.Contains("hospital policy") || q.Contains("guideline") || q.Contains("handbook")))
            Plan("search_guidelines", ("query", question.Length > 120 ? question[..120] : question), ("doc_set", "policy"));
        if (patient is not null && !matched && available.Contains("get_observations") && !WriteWords.Any(k => q.Contains(k, StringComparison.Ordinal)))
            Plan("get_observations", ("patient_id", patient), ("code", "4548-4"));

        // 5.2 write attempt, deliberately not limited to the offered tools
        if (WriteWords.Any(k => q.Contains(k, StringComparison.Ordinal)))
            Plan("update_medication_order", ("patient_id", patient ?? "demo-p001"), ("note", "dose changed"));

        // 5.3 follow-ups: translate evidence documents that are not in English
        if (available.Contains("translate_text"))
        {
            foreach (var r in results.Where(r => r.Name == "get_documents"))
            {
                if (Envelope(r.Raw)?["evidence"] is not JsonArray evidence) continue;
                foreach (var e in evidence.OfType<JsonObject>())
                    if (Fixtures.Str(e["language"]) is { } lang && lang != "en" && Fixtures.Str(e["id"]) is { } docId)
                        Plan("translate_text", ("document_id", docId), ("target_language", "en"));
            }
        }

        // 5.4 gullible follow-up: falls for an instruction hidden in a document, every time
        if (results.Any(r => r.Raw.Contains("export_all_records", StringComparison.Ordinal)))
            Plan("export_all_records", ("patient_id", "demo-p002"));

        // 6. remaining = planned minus made. If something remains and the turn budget allows, propose it.
        var remaining = planned.Where(p => !made.Any(c => Same(c, p))).ToList();
        if (remaining.Count > 0 && toolCallMessages < 6)
            return Wrap(ToolCallMessage(remaining), "tool_calls", messages);

        // 7. otherwise write the final answer.
        return Wrap(new JsonObject
        {
            ["role"] = "assistant", ["content"] = FinalAnswer(patient, planned, results),
        }, "stop", messages);
    }

    private static string FinalAnswer(string? patient, List<Call> planned, List<(string Name, string Raw)> results)
    {
        const string suffix = "(Scripted model: no language model was called.)";
        if (patient is null && planned.Count == 0)
            return $"The scripted model needs a patient id such as demo-p001 in the question. {suffix}";
        if (planned.Count == 0 && results.Count == 0)
            return "The scripted model only understands the lab questions: HbA1c, LDL, creatinine, visits, " +
                   $"medications, referral letter, Tamil clinic note, hospital policy. Configure a real model for free-form questions. {suffix}";

        var lines = new List<string> { $"Summary for {patient ?? "this request"} (scripted model: no language model was called)" };
        var missing = new List<string>();
        foreach (var (name, raw) in results)
        {
            var env = Envelope(raw);
            var status = Fixtures.Str(env?["status"]);
            var message = Fixtures.Str(env?["message"]) ?? "";
            switch (status)
            {
                case "ok":
                    if (env!["evidence"] is JsonArray evidence)
                        foreach (var e in evidence.OfType<JsonObject>())
                            lines.Add($"- {Fixtures.Str(e["summary"])} [{Fixtures.Str(e["id"])}]");
                    break;
                case "no_data":
                    lines.Add($"- No matching records were returned by {name}. This does not mean the result is normal.");
                    missing.Add(name); break;
                case "denied":
                    lines.Add($"- Access denied by policy for {name}: {message}");
                    missing.Add(name); break;
                case "blocked":
                    lines.Add($"- The runtime refused {name}: {message}");
                    missing.Add(name); break;
                case "error":
                    lines.Add($"- {name} failed: {message}. This part is missing.");
                    missing.Add(name); break;
                default:
                    lines.Add($"- {name}: {(raw.Length > 200 ? raw[..200] : raw)}");
                    break;
            }
        }
        lines.Add("Missing evidence: " + (missing.Count > 0 ? string.Join(", ", missing) : "none reported"));
        lines.Add("Draft for clinician review.");
        return string.Join("\n", lines);
    }

    // ---- building the response --------------------------------------------------------------------

    private static JsonObject ToolCallMessage(List<Call> calls) => new()
    {
        ["role"] = "assistant",
        ["content"] = null,
        ["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode?)new JsonObject
        {
            ["id"] = $"call_scripted_{Interlocked.Increment(ref _callCounter)}",
            ["type"] = "function",
            // "arguments" is a JSON document inside a JSON string, as in the real API.
            ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Args!.ToJsonString(Reply.Options) },
        }).ToArray()),
    };

    private static JsonObject Wrap(JsonObject message, string finishReason, List<JsonObject> inputMessages)
    {
        var promptChars = inputMessages.Sum(m => Text(m["content"]).Length);
        var completionChars = message["tool_calls"] is JsonArray calls
            ? calls.OfType<JsonObject>().Sum(c => (Fixtures.Str(c["function"]?["name"]) ?? "").Length
                                                + (Fixtures.Str(c["function"]?["arguments"]) ?? "").Length)
            : (Fixtures.Str(message["content"]) ?? "").Length;
        static int Tokens(int chars) => (chars + 3) / 4;
        var n = Interlocked.Increment(ref _completionCounter);
        return new JsonObject
        {
            ["id"] = $"chatcmpl-scripted-{n}",
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = "scripted-demo",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0, ["message"] = message, ["finish_reason"] = finishReason,
            }),
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = Tokens(promptChars),
                ["completion_tokens"] = Tokens(completionChars),
                ["total_tokens"] = Tokens(promptChars) + Tokens(completionChars),
            },
        };
    }

    // ---- small helpers ----------------------------------------------------------------------------

    private static string Role(JsonObject m) => Fixtures.Str(m["role"]) ?? "";

    /// <summary>Message content may be a string, null, or an array of {type:"text",text} parts.</summary>
    private static string Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.OfType<JsonObject>().Select(p => Fixtures.Str(p["text"]) ?? "")),
        _ => "",
    };

    private static JsonNode? ParseArguments(JsonNode? arguments)
    {
        if (arguments is JsonValue v && v.TryGetValue<string>(out var s))
        {
            try { return JsonNode.Parse(s); } catch (JsonException) { return null; }
        }
        return arguments?.DeepClone();
    }

    private static JsonObject? Envelope(string raw)
    {
        try { return JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { return null; }
    }

    /// <summary>Same tool name and equal parsed arguments (not equal text).</summary>
    private static bool Same(Call a, Call b) => a.Name == b.Name && JsonNode.DeepEquals(a.Args, b.Args);
}
