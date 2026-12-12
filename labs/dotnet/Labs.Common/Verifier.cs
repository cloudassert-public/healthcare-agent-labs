using System.Text.RegularExpressions;

namespace Labs.Common;

/// <summary>
/// Checks a draft against the evidence it was written from (lab 04). Four plain checks, no model involved:
/// citations exist, something is cited, numbers and dates were seen in the evidence, gaps are acknowledged.
/// A failure never crashes the lab; it marks the draft FAILED VERIFICATION.
/// </summary>
public static partial class Verifier
{
    private static readonly string[] Acknowledgements = ["missing", "not available", "no ", "denied", "could not"];

    public static IReadOnlyList<CheckRow> Verify(string draft, IReadOnlyList<ToolResult> results)
    {
        var evidence = results.SelectMany(r => r.Evidence).ToList();
        var ids = evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var cited = Citations(draft);
        var rows = new List<CheckRow>();

        // (a) Every citation must name a record that was actually returned.
        var unknown = cited.Where(c => !ids.Contains(c)).Distinct().ToList();
        rows.Add(new("citations exist", unknown.Count == 0,
            unknown.Count == 0 ? (cited.Count == 0 ? "the draft contains no citations" : $"{cited.Distinct().Count()} distinct citation(s), all returned by a tool") : $"not returned by any tool: {string.Join(", ", unknown)}"));

        // (b) If there is evidence, the draft must cite some of it.
        rows.Add(new("evidence is cited", evidence.Count == 0 || cited.Count > 0,
            evidence.Count == 0 ? "no evidence was returned, so nothing to cite" : cited.Count > 0 ? "the draft cites returned records" : "evidence exists but the draft cites none of it"));

        // (c) Every number with a unit and every date in the draft must appear in some evidence summary.
        var allSummaries = string.Join("\n", evidence.Select(e => e.Summary));
        var evidenceFacts = Facts(allSummaries).ToHashSet();
        var unseen = Facts(StripCitations(draft)).Where(f => !evidenceFacts.Contains(f)).Distinct().ToList();
        rows.Add(new("numbers and dates come from evidence", unseen.Count == 0,
            unseen.Count == 0 ? "every value and date in the draft appears in the evidence" : $"not found in the evidence: {string.Join(", ", unseen)}"));

        // (d) A tool that returned nothing, failed or was refused must be acknowledged, not glossed over.
        var gaps = results.Where(r => r.Status is ToolStatus.NoData or ToolStatus.Error or ToolStatus.Denied)
                          .Select(r => r.Tool).Distinct().ToList();
        var acknowledged = gaps.Count == 0 || Acknowledgements.Any(a => draft.Contains(a, StringComparison.OrdinalIgnoreCase));
        rows.Add(new("gaps are acknowledged", acknowledged,
            gaps.Count == 0 ? "no tool came back empty, failed or refused"
            : acknowledged ? $"the draft acknowledges the gap(s): {string.Join(", ", gaps)}"
            : $"the draft does not say that {string.Join(", ", gaps)} returned nothing or failed"));
        return rows;
    }

    /// <summary>Does the English carry every number, date and unit of the original? For the side-by-side translation.</summary>
    public static IReadOnlyList<CheckRow> CheckTranslation(IEnumerable<(string Original, string? English)> pairs)
    {
        var list = pairs.ToList();
        var english = string.Join(" ", list.Select(p => p.English));
        return [.. list.SelectMany(p => TokenPattern().Matches(p.Original).Select(m => m.Value))
                       .Distinct()
                       .Select(token => new CheckRow(token, english.Contains(token, StringComparison.Ordinal),
                            english.Contains(token, StringComparison.Ordinal) ? "found in the English" : "NOT found in the English: check the original"))];
    }

    // ---- helpers --------------------------------------------------------------------------------------------
    /// <summary>Record ids in square brackets. A bracket may hold several ids separated by commas or semicolons.</summary>
    private static List<string> Citations(string draft) =>
        [.. BracketPattern().Matches(draft).SelectMany(m => m.Groups[1].Value.Split([',', ';']))
                            .Select(s => s.Trim())
                            .Where(s => ReferenceShape().IsMatch(s))];

    private static string StripCitations(string draft) => BracketPattern().Replace(draft, " ");

    /// <summary>"7.1 %" style value-unit pairs (spaces ignored) and ISO dates, as comparable strings.</summary>
    private static IEnumerable<string> Facts(string text) =>
        ValueWithUnit().Matches(text).Select(m => $"{m.Groups[1].Value}{m.Groups[2].Value}")
            .Concat(IsoDate().Matches(text).Select(m => m.Value));

    [GeneratedRegex(@"\[([^\[\]]+)\]")] private static partial Regex BracketPattern();
    [GeneratedRegex(@"^[A-Za-z]+/\S+$")] private static partial Regex ReferenceShape();
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(%|mg/dL|mmHg|kg)")] private static partial Regex ValueWithUnit();
    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")] private static partial Regex IsoDate();
    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}|\d+(?:\.\d+)?|mg/dL|mg|kg|mmHg|%")] private static partial Regex TokenPattern();
}
