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

    /// <summary>One entry per acceptance criterion: which test or command proves it.</summary>
    public List<CriterionProof> Criteria { get; set; } = [];

    /// <summary>Problems outside the ticket that the agent noticed and left alone.</summary>
    public List<string> Discoveries { get; set; } = [];

    [JsonIgnore]
    public bool IsDone => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsBlocked => string.Equals(Status, "blocked", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The agent's claim how an acceptance criterion is proven. The reviewer checks it.</summary>
public sealed class CriterionProof
{
    public string Criterion { get; set; } = "";

    /// <summary>The test, or the command and what it shows.</summary>
    public string Proof { get; set; } = "";
}

/// <summary>The review run's verdict: <c>.specsmelter/review.json</c> in the review worktree.</summary>
public sealed class ReviewResult
{
    public const string RelativePath = ".specsmelter/review.json";

    /// <summary><c>approve</c> or <c>changes</c>.</summary>
    public string Verdict { get; set; } = "";

    public string Summary { get; set; } = "";

    public List<ReviewFinding> Findings { get; set; } = [];

    /// <summary>Why a person should look at the change before it is merged. It can only stop an automatic merge, never allow one.</summary>
    public string? NeedsPerson { get; set; }

    /// <summary>Problems outside the ticket that the reviewer noticed.</summary>
    public List<string> Discoveries { get; set; } = [];

    /// <summary>Findings that block publishing. Everything that is not clearly a small remark blocks.</summary>
    [JsonIgnore]
    public IReadOnlyList<ReviewFinding> BlockingFindings =>
        Findings.Where(f => f.Blocks).ToList();

    /// <summary>
    /// The findings decide, not the word: "changes" with nothing but small remarks publishes, because
    /// another round would cost more than it brings. "changes" without any finding still blocks.
    /// </summary>
    [JsonIgnore]
    public bool Approves =>
        BlockingFindings.Count == 0
        && (Is("approve") || (Is("changes") && Findings.Count > 0));

    /// <summary>
    /// The verdict of a round: approved only when every review approves. Plain code, no judgement; two
    /// reviews may name the same problem.
    /// </summary>
    public static ReviewResult Combine(IReadOnlyList<(string Name, ReviewResult Result)> reviews)
    {
        var several = reviews.Count > 1;
        var findings = new List<ReviewFinding>();
        foreach (var (name, result) in reviews)
        {
            findings.AddRange(result.Findings.Select(f => new ReviewFinding
            {
                Severity = f.Severity,
                File = f.File,
                Line = f.Line,
                Message = f.Message,
                Source = f.Source,
                Review = several ? name : null,
            }));

            // Otherwise the small remarks of another review would turn this refusal into an approval.
            if (!result.Approves && result.BlockingFindings.Count == 0)
            {
                findings.Add(new ReviewFinding
                {
                    Severity = "major",
                    Message = $"The verdict is \"{result.Verdict}\", but no finding explains it. {result.Summary}".TrimEnd(),
                    Review = several ? name : null,
                });
            }
        }

        var persons = reviews.Where(r => !string.IsNullOrWhiteSpace(r.Result.NeedsPerson)).Select(r => several ? $"{r.Name}: {r.Result.NeedsPerson}" : r.Result.NeedsPerson).ToList();
        return new ReviewResult
        {
            Verdict = reviews.Count > 0 && reviews.All(r => r.Result.Approves) ? "approve" : "changes",
            Summary = string.Join("\n\n", reviews.Select(r => several ? $"{r.Name}: {r.Result.Summary}" : r.Result.Summary)),
            Findings = findings,
            NeedsPerson = persons.Count == 0 ? null : string.Join(" ", persons),
            Discoveries = [.. reviews.SelectMany(r => r.Result.Discoveries)],
        };
    }

    private bool Is(string verdict) => string.Equals(Verdict?.Trim(), verdict, StringComparison.OrdinalIgnoreCase);
}

public sealed class ReviewFinding
{
    private static readonly string[] SmallSeverities = ["minor", "nit", "low", "info", "note", "suggestion", "trivial"];

    /// <summary><c>blocker</c>, <c>major</c> or <c>minor</c>.</summary>
    public string Severity { get; set; } = "minor";

    /// <summary>An unknown severity such as "critical" blocks, so a reviewer's own word never lets a problem through.</summary>
    [JsonIgnore]
    public bool Blocks => !SmallSeverities.Contains(Severity, StringComparer.OrdinalIgnoreCase);

    public string? File { get; set; }

    public int? Line { get; set; }

    public string Message { get; set; } = "";

    /// <summary>What the finding relies on: the spec, a guideline, an ADR.</summary>
    public string? Source { get; set; }

    /// <summary>The review it comes from, when a round has more than one. SpecSmelter sets it, not the agent.</summary>
    public string? Review { get; set; }

    public override string ToString()
    {
        var review = string.IsNullOrWhiteSpace(Review) ? "" : $" {Review}:";
        var location = File is null ? "" : Line is null ? $" `{File}`" : $" `{File}:{Line}`";
        var source = string.IsNullOrWhiteSpace(Source) ? "" : $" (source: {Source})";
        return $"[{Severity}]{review}{location} {Message}{source}";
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

    public static AgentResult? ReadAgentResult(string worktree)
    {
        var result = Read<AgentResult>(Path.Combine(worktree, AgentResult.RelativePath));
        if (result is not null)
        {
            result.Questions ??= [];
            result.Criteria ??= [];
            result.Discoveries ??= [];
        }

        return result;
    }

    public static ReviewResult? ReadReviewResult(string worktree)
    {
        var result = Read<ReviewResult>(Path.Combine(worktree, ReviewResult.RelativePath));
        if (result is not null)
        {
            result.Findings ??= [];
            result.Discoveries ??= [];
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
