using System.Text.Json;
using System.Text.Json.Serialization;

namespace Labs.Common;

/// <summary>How a tool call ended. The words are the ones the model reads in the envelope.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ToolStatus>))]
public enum ToolStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("no_data")] NoData,
    [JsonStringEnumMemberName("denied")] Denied,
    [JsonStringEnumMemberName("blocked")] Blocked,
    [JsonStringEnumMemberName("error")] Error,
}

public static class ToolStatusExtensions
{
    /// <summary>The wire word: ok, no_data, denied, blocked, error.</summary>
    public static string Word(this ToolStatus status) => status switch
    {
        ToolStatus.NoData => "no_data",
        _ => status.ToString().ToLowerInvariant(),
    };
}

/// <summary>One cited fact: a record id the draft may cite, and a one-line summary of what it says.</summary>
public sealed record Evidence(
    string Id,
    string Kind,
    string? Date,
    string Summary,
    IReadOnlyList<string> Flags,
    string? Language = null);

/// <summary>
/// The envelope every tool returns (DESIGN.md section 6). Its JSON is exactly what the model receives, so a
/// failure is data the model can talk about, never an exception that escapes the tool.
/// </summary>
public sealed record ToolResult(
    ToolStatus Status,
    string Tool,
    string Source,
    IReadOnlyList<Evidence> Evidence,
    string Message)
{
    public static ToolResult Found(string tool, string source, IReadOnlyList<Evidence> evidence) =>
        new(ToolStatus.Ok, tool, source, evidence, "");

    public static ToolResult Empty(string tool, string source, string message) =>
        new(ToolStatus.NoData, tool, source, [], message);

    public static ToolResult Failed(string tool, string source, string message) =>
        new(ToolStatus.Error, tool, source, [], message);

    public static ToolResult Denied(string tool, string source, string message) =>
        new(ToolStatus.Denied, tool, source, [], message);

    public static ToolResult Blocked(string tool, string source, string message) =>
        new(ToolStatus.Blocked, tool, source, [], message);

    public string ToJson() => JsonSerializer.Serialize(this, LabJson.Options);
}

/// <summary>One JSON configuration for everything the labs send to a model or write to disk.</summary>
public static class LabJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep Tamil readable
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    /// <summary>The same options with FHIR-style camelCase names, for reading the EHR.</summary>
    public static readonly JsonSerializerOptions Fhir = new(JsonSerializerDefaults.Web);
}
