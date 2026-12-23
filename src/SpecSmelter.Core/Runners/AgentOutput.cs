using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Runners;

/// <summary>Reads what an agent CLI printed: its last message, what the turn used, and whether a usage limit stopped it.</summary>
public static partial class AgentOutput
{
    /// <summary>
    /// Understands the single JSON result of <c>claude -p --output-format json</c>. Any other output
    /// is returned as it is, without usage.
    /// </summary>
    public static (string Text, AgentUsage? Usage) Parse(string output)
    {
        var line = output.Split('\n').LastOrDefault(l => l.StartsWith('{') && l.Contains("\"result\"", StringComparison.Ordinal));
        if (line is null)
        {
            return (output, null);
        }

        try
        {
            if (JsonNode.Parse(line) is not JsonObject root || Text(root["type"]) != "result")
            {
                return (output, null);
            }

            var usage = root["usage"];
            var cost = root["total_cost_usd"] is JsonValue c && c.TryGetValue<decimal>(out var usd) ? usd : (decimal?)null;
            return (Text(root["result"]) ?? "", usage is null && cost is null
                ? null
                : new AgentUsage(
                    Number(usage?["input_tokens"]) + Number(usage?["cache_creation_input_tokens"]),
                    Number(usage?["cache_read_input_tokens"]),
                    Number(usage?["output_tokens"]),
                    cost));
        }
        catch (JsonException)
        {
            return (output, null);
        }

        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static long Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
    }

    /// <summary>
    /// True when the text says that the provider refuses work until later. Only asked when a turn
    /// ended without a result, so an agent that writes about rate limits is not mistaken for one.
    /// </summary>
    public static bool IsUsageLimit(string? text) => !string.IsNullOrWhiteSpace(text) && LimitRegex().IsMatch(text);

    [GeneratedRegex(
        @"usage limit|rate[ -]?limit|session limit|weekly limit|\bhit your\b[^.\n]{0,30}\blimit|limit (?:reached|exceeded)|quota (?:reached|exceeded)|exceeded your[^.\n]{0,30}quota|too many requests|insufficient_quota|overloaded_error|\b(?:429|529)\b[^.\n]{0,40}(?:error|too many|overloaded|limit)|(?:error|status)[^.\n]{0,20}\b(?:429|529)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitRegex();
}
