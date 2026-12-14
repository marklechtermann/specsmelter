using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpecSmelter.Core.Domain;

/// <summary>
/// The contract between an agent run and SpecSmelter: <c>.specsmelter/result.json</c> in the worktree.
/// The agent's claim is never trusted for the gates; SpecSmelter runs them itself.
/// </summary>
public sealed class AgentResult
{
    public const string RelativePath = ".specsmelter/result.json";

    /// <summary><c>done</c> or <c>blocked</c>.</summary>
    public string Status { get; set; } = "";

    public string Summary { get; set; } = "";

    public string? BlockedReason { get; set; }

    public List<string> Questions { get; set; } = [];

    public List<string> TestsAdded { get; set; } = [];

    [JsonIgnore]
    public bool IsDone => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsBlocked => string.Equals(Status, "blocked", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The review run's verdict: <c>.specsmelter/review.json</c> in the review worktree.</summary>
public sealed class ReviewResult
{
    public const string RelativePath = ".specsmelter/review.json";

    /// <summary><c>approve</c> or <c>changes</c>.</summary>
    public string Verdict { get; set; } = "";

    public string Summary { get; set; } = "";

    public List<ReviewFinding> Findings { get; set; } = [];

    /// <summary>Findings that block publishing: severity blocker or major.</summary>
    [JsonIgnore]
    public IReadOnlyList<ReviewFinding> BlockingFindings =>
        Findings.Where(f => f.Severity is "blocker" or "major").ToList();

    [JsonIgnore]
    public bool Approves =>
        string.Equals(Verdict, "approve", StringComparison.OrdinalIgnoreCase) && BlockingFindings.Count == 0;
}

public sealed class ReviewFinding
{
    /// <summary><c>blocker</c>, <c>major</c> or <c>minor</c>.</summary>
    public string Severity { get; set; } = "minor";

    public string? File { get; set; }

    public int? Line { get; set; }

    public string Message { get; set; } = "";

    /// <summary>What the finding relies on: the spec, a guideline, an ADR.</summary>
    public string? Source { get; set; }

    public override string ToString()
    {
        var location = File is null ? "" : Line is null ? $" `{File}`" : $" `{File}:{Line}`";
        var source = string.IsNullOrWhiteSpace(Source) ? "" : $" (source: {Source})";
        return $"[{Severity}]{location} {Message}{source}";
    }
}

public static class ResultFiles
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AgentResult? ReadAgentResult(string worktree) => Read<AgentResult>(Path.Combine(worktree, AgentResult.RelativePath));

    public static ReviewResult? ReadReviewResult(string worktree)
    {
        var result = Read<ReviewResult>(Path.Combine(worktree, ReviewResult.RelativePath));
        if (result is not null)
        {
            foreach (var finding in result.Findings)
            {
                finding.Severity = (finding.Severity ?? "minor").Trim().ToLowerInvariant();
            }
        }

        return result;
    }

    public static T? ParseJson<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Removes old result files before a new round, so a stale result is never read.</summary>
    public static void Clear(string worktree, string relativePath)
    {
        var path = Path.Combine(worktree, relativePath);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static T? Read<T>(string path)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return ParseJson<T>(File.ReadAllText(path));
    }
}
