using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Trackers;

/// <summary>Pure helpers for tracker text: signals, references, sanitizing. Kept free of I/O so they are easy to test.</summary>
public static partial class TrackerText
{
    /// <summary>Marks comments written by SpecSmelter, so answers from people can be told apart.</summary>
    public const string CommentPrefix = "**SpecSmelter**";
    public const string HiddenMarker = "<!-- specsmelter -->";

    /// <summary>Removes every factory signal and the ready signal, then adds the one for the new state.</summary>
    public static IReadOnlyList<string> MergeSignals(IEnumerable<string> existing, SignalOptions signals, FactoryState state)
    {
        var owned = new HashSet<string>(signals.All, StringComparer.OrdinalIgnoreCase);
        var result = existing
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && !owned.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var signal = StateMachine.SignalFor(state, signals);
        if (signal is not null)
        {
            result.Add(signal);
        }

        return result;
    }

    /// <summary>Azure Boards stores tags as "a; b; c".</summary>
    public static IReadOnlyList<string> SplitAzureTags(string? tags) =>
        string.IsNullOrWhiteSpace(tags)
            ? []
            : tags.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string JoinAzureTags(IEnumerable<string> tags) => string.Join("; ", tags);

    public static bool HasAcceptanceCriteria(string description) =>
        AcceptanceCriteriaRegex().IsMatch(description);

    /// <summary>Finds a parent reference in an issue body, for example "## Parent PRD\n\n#12" or "Part of #12".</summary>
    public static int? FindParentReference(string body)
    {
        var match = ParentRegex().Match(body);
        return match.Success && int.TryParse(match.Groups[1].Value, out var number) ? number : null;
    }

    /// <summary>Finds predecessor references, for example "Blocked by #3, #4" or "Depends on #5".</summary>
    public static IReadOnlyList<int> FindBlockedByReferences(string body)
    {
        var numbers = new List<int>();
        foreach (Match match in BlockedByRegex().Matches(body))
        {
            foreach (Match number in IssueNumberRegex().Matches(match.Groups[1].Value))
            {
                if (int.TryParse(number.Groups[1].Value, out var n) && !numbers.Contains(n))
                {
                    numbers.Add(n);
                }
            }
        }

        return numbers;
    }

    /// <summary>
    /// Ticket text is untrusted input. Removes HTML comments and invisible or direction-changing
    /// characters that can hide instructions from a human reviewer.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var withoutComments = HtmlCommentRegex().Replace(text, "");
        var builder = new StringBuilder(withoutComments.Length);
        foreach (var c in withoutComments)
        {
            if (IsHiddenCharacter(c))
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    public static bool ContainsHiddenContent(string? text) =>
        !string.IsNullOrEmpty(text) && (HtmlCommentRegex().IsMatch(text) || text.Any(IsHiddenCharacter));

    /// <summary>Turns Azure Boards HTML into readable text with Markdown-like structure.</summary>
    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        if (!LooksLikeHtml(html))
        {
            return html.Trim();
        }

        var text = html;
        text = HeadingRegex().Replace(text, m => "\n\n" + new string('#', int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) + " ");
        text = ListItemRegex().Replace(text, "\n- ");
        text = BlockBreakRegex().Replace(text, "\n");
        text = TagRegex().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        text = MultiBlankLineRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    public static bool LooksLikeHtml(string text) => SimpleTagRegex().IsMatch(text);

    public static bool IsFactoryComment(string text) =>
        text.Contains(HiddenMarker, StringComparison.Ordinal)
        || text.TrimStart().StartsWith(CommentPrefix, StringComparison.Ordinal)
        || text.TrimStart().StartsWith("SpecSmelter", StringComparison.Ordinal);

    public static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..Math.Max(0, max - 20)] + "\n\n[... truncated]";

    private static bool IsHiddenCharacter(char c) =>
        c is '​' or '‌' or '‍' or '⁠' or '﻿' or '­'
        || (c >= '‪' && c <= '‮')
        || (c >= '⁦' && c <= '⁩')
        || (c >= '' && c <= '')
        || (char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    [GeneratedRegex(@"acceptance\s+criteria", RegexOptions.IgnoreCase)]
    private static partial Regex AcceptanceCriteriaRegex();

    [GeneratedRegex(@"(?:^|\n)[ \t>*_-]*(?:#+[ \t]*)?(?:parent(?:[ \t]+(?:prd|issue|spec|item))?|spec|part[ \t]+of)\b[*_]*[ \t]*:?[*_]*[ \t]*(?:\r?\n[ \t]*)*#(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ParentRegex();

    [GeneratedRegex(@"(?:blocked[ \t]+by|depends[ \t]+on|predecessors?)[*_]*[ \t]*:?[*_]*[ \t]*((?:(?:(?:\r?\n[ \t]*)+[-*+]?[ \t]*)?#\d+[ \t,]*(?:and[ \t]*)?)+)", RegexOptions.IgnoreCase)]
    private static partial Regex BlockedByRegex();

    [GeneratedRegex(@"#(\d+)")]
    private static partial Regex IssueNumberRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<h([1-6])[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"<(?:br\s*/?|/p|/div|/h[1-6]|/ul|/ol|/tr)>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"</?(?:p|div|br|ul|ol|li|h[1-6]|span|b|i|strong|em|table|code|pre)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex SimpleTagRegex();

    [GeneratedRegex(@"\n[ \t]*\n(?:[ \t]*\n)+")]
    private static partial Regex MultiBlankLineRegex();
}
