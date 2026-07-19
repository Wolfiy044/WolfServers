using System.Net;
using System.Text.RegularExpressions;

namespace WolfServers.ControlCenter.Services;

public static partial class RichTextSanitizer
{
    public static string ToPlainText(string? input, int maximumLength = 20_000)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string text = input.Replace("\r\n", "\n").Replace('\r', '\n');

        text = DangerousBlocksRegex().Replace(text, string.Empty);
        text = HtmlAnchorRegex().Replace(text, match =>
        {
            string label = StripTags(match.Groups[2].Value).Trim();
            string url = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            return string.IsNullOrWhiteSpace(label) ? url : label;
        });
        text = HtmlImageRegex().Replace(text, match =>
        {
            Match alt = HtmlAltRegex().Match(match.Value);
            return alt.Success ? alt.Groups[1].Value : string.Empty;
        });
        text = HtmlLineBreakRegex().Replace(text, "\n");
        text = HtmlListItemRegex().Replace(text, "\n• ");
        text = HtmlBlockEndRegex().Replace(text, "\n");
        text = HtmlTagRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);

        text = MarkdownImageRegex().Replace(text, match => match.Groups[1].Value);
        text = MarkdownLinkRegex().Replace(text, match => match.Groups[1].Value);
        text = MarkdownHeadingRegex().Replace(text, string.Empty);
        text = MarkdownQuoteRegex().Replace(text, string.Empty);
        text = MarkdownFenceRegex().Replace(text, string.Empty);
        text = MarkdownEmphasisRegex().Replace(text, "$1");
        text = InlineCodeRegex().Replace(text, "$1");

        string[] lines = text.Split('\n')
            .Select(line => HorizontalWhitespaceRegex().Replace(line, " ").Trim())
            .ToArray();
        text = string.Join(Environment.NewLine, lines);
        text = ExcessBlankLinesRegex().Replace(text, Environment.NewLine + Environment.NewLine).Trim();
        return text.Length <= maximumLength ? text : text[..maximumLength].TrimEnd() + "…";
    }

    private static string StripTags(string value) =>
        WebUtility.HtmlDecode(HtmlTagRegex().Replace(value, string.Empty));

    [GeneratedRegex("<(script|style|iframe|object|embed)[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DangerousBlocksRegex();

    [GeneratedRegex("<a\\b[^>]*href\\s*=\\s*[\"']([^\"']+)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlAnchorRegex();

    [GeneratedRegex("<img\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlImageRegex();

    [GeneratedRegex("alt\\s*=\\s*[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAltRegex();

    [GeneratedRegex("<br\\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLineBreakRegex();

    [GeneratedRegex("<li\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlListItemRegex();

    [GeneratedRegex("</(?:p|div|section|article|header|footer|h[1-6]|li|ul|ol|table|tr)>|<(?:p|div|section|article|header|footer|h[1-6]|ul|ol|table|tr)\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockEndRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("!\\[([^]]*)]\\([^)]+\\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex("\\[([^]]+)]\\([^)]+\\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex("^\\s{0,3}#{1,6}\\s*", RegexOptions.Multiline)]
    private static partial Regex MarkdownHeadingRegex();

    [GeneratedRegex("^\\s*>\\s?", RegexOptions.Multiline)]
    private static partial Regex MarkdownQuoteRegex();

    [GeneratedRegex("^\\s*```[^\\n]*$", RegexOptions.Multiline)]
    private static partial Regex MarkdownFenceRegex();

    [GeneratedRegex("(?:\\*\\*|__)(.+?)(?:\\*\\*|__)", RegexOptions.Singleline)]
    private static partial Regex MarkdownEmphasisRegex();

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex("[ \\t\\f\\v]+")]
    private static partial Regex HorizontalWhitespaceRegex();

    [GeneratedRegex("(?:\\r?\\n[ \\t]*){3,}")]
    private static partial Regex ExcessBlankLinesRegex();
}
