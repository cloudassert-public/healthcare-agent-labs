using System.Text.Json;
using System.Text.RegularExpressions;

namespace Labs.Common;

/// <summary>
/// A deliberately small JSON Schema checker: the handful of keywords the tool schemas use (type, required,
/// properties, additionalProperties, pattern, enum, maxLength). Enough to show that arguments are validated
/// in code before anything runs, without a library to explain.
/// </summary>
public static class JsonSchemaCheck
{
    public static IReadOnlyList<string> Validate(JsonElement schema, JsonElement arguments)
    {
        var errors = new List<string>();
        if (arguments.ValueKind != JsonValueKind.Object) return ["arguments must be a JSON object"];

        var properties = schema.TryGetProperty("properties", out var p) ? p : default;
        var extraAllowed = !schema.TryGetProperty("additionalProperties", out var ap) || ap.ValueKind != JsonValueKind.False;

        if (schema.TryGetProperty("required", out var required))
            foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
                if (!arguments.TryGetProperty(name, out _)) errors.Add($"missing required property '{name}'");

        foreach (var argument in arguments.EnumerateObject())
        {
            if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(argument.Name, out var rule))
            {
                if (!extraAllowed) errors.Add($"unexpected property '{argument.Name}'");
                continue;
            }
            CheckValue(argument.Name, argument.Value, rule, errors);
        }
        return errors;
    }

    private static void CheckValue(string name, JsonElement value, JsonElement rule, List<string> errors)
    {
        if (rule.TryGetProperty("type", out var type) && type.GetString() == "string")
        {
            if (value.ValueKind != JsonValueKind.String) { errors.Add($"'{name}' must be a string"); return; }
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        if (rule.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(a => a.GetString() == text))
            errors.Add($"'{name}' must be one of: {string.Join(", ", allowed.EnumerateArray().Select(a => a.GetString()))}");
        if (rule.TryGetProperty("pattern", out var pattern) && !Regex.IsMatch(text, pattern.GetString()!))
            errors.Add($"'{name}' does not match the pattern {pattern.GetString()}");
        if (rule.TryGetProperty("maxLength", out var max) && text.Length > max.GetInt32())
            errors.Add($"'{name}' is longer than {max.GetInt32()} characters");
    }
}
