using System.Text.RegularExpressions;
using Spectre.Console.Rendering;
using Spectre.Console;

namespace Labs.Common;

public static partial class Ui
{
    /// <summary>Is there text in a script whose combining marks terminals measure inconsistently (Devanagari to Malayalam)?</summary>
    public static bool HasCombiningScript(string? text) => text is not null && text.Any(c => c is >= 'ऀ' and <= '෿');

    /// <summary>
    /// Turns the light Markdown that models write into Spectre markup: <c>**bold**</c> and <c>*italic*</c>,
    /// <c>#</c> headings as bold lines, <c>*</c> / <c>-</c> bullets as a bullet mark, and every citation such as
    /// <c>[Observation/a1c-nov]</c> in the citation colour (blue) so the evidence links stand out.
    /// Order matters: the text is cut into plain, bold, italic and citation pieces FIRST and each piece is
    /// escaped on its own, so a stray "[" in model output can never be read as a markup tag.
    /// </summary>
    public static string MarkdownToMarkup(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(line =>
        {
            var heading = HeadingLine().Match(line);
            if (heading.Success) return $"[bold]{Inline(heading.Groups[1].Value.Replace("**", ""))}[/]";

            var bullet = BulletLine().Match(line);
            return bullet.Success ? $"{bullet.Groups[1].Value}• {Inline(bullet.Groups[2].Value)}" : Inline(line);
        });
        return string.Join('\n', lines);
    }

    /// <summary>A model's answer as a renderable. Falls back to plain text if the markup were ever invalid.</summary>
    public static IRenderable Markdown(string text)
    {
        try { return new Markup(MarkdownToMarkup(text)); }
        catch (InvalidOperationException) { return new Text(text); }
    }

    private static string Inline(string line)
    {
        var result = new System.Text.StringBuilder();
        var last = 0;
        foreach (Match m in InlineToken().Matches(line))
        {
            result.Append(Markup.Escape(line[last..m.Index]));
            if (m.Groups["bold"].Success) result.Append("[bold]").Append(Citations(m.Groups["bold"].Value)).Append("[/]");
            else if (m.Groups["italic"].Success) result.Append("[italic]").Append(Citations(m.Groups["italic"].Value)).Append("[/]");
            else result.Append(Citation(m.Value));
            last = m.Index + m.Length;
        }
        return result.Append(Markup.Escape(line[last..])).ToString();
    }

    /// <summary>Escapes text that may itself contain citations (inside bold or italic).</summary>
    private static string Citations(string text)
    {
        var result = new System.Text.StringBuilder();
        var last = 0;
        foreach (Match m in CitationToken().Matches(text))
        {
            result.Append(Markup.Escape(text[last..m.Index])).Append(Citation(m.Value));
            last = m.Index + m.Length;
        }
        return result.Append(Markup.Escape(text[last..])).ToString();
    }

    private static string Citation(string citation) => $"[{StyleOf(Role.Http)}]{Markup.Escape(citation)}[/]";

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.*)$")] private static partial Regex HeadingLine();
    [GeneratedRegex(@"^(\s*)[*\-]\s+(.*)$")] private static partial Regex BulletLine();
    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|(?<![*\w])\*(?<italic>[^*\s][^*]*?)\*(?![*\w])|\[[A-Za-z]+/[^\[\]]*\]")] private static partial Regex InlineToken();
    [GeneratedRegex(@"\[[A-Za-z]+/[^\[\]]*\]")] private static partial Regex CitationToken();
}
