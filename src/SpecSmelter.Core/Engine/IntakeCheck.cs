using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

public sealed record IntakeResult(IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// The definition of ready, checked deterministically before any agent starts:
/// ready signal set by an authorised person, approved parent spec, acceptance criteria,
/// predecessors done, target repository known, no hidden content in the ticket text.
/// </summary>
public static class IntakeCheck
{
    public static IntakeResult Evaluate(WorkItem item, ProjectOptions project, SignalOptions signals)
    {
        var problems = new List<string>();

        if (!item.HasTag(signals.Ready))
        {
            problems.Add($"The ticket does not carry the `{signals.Ready}` signal.");
        }

        if (project.AuthorizedUsers.Count > 0)
        {
            if (item.ReadySetBy is null)
            {
                problems.Add($"Cannot tell who set `{signals.Ready}`; only {string.Join(", ", project.AuthorizedUsers)} may start the factory.");
            }
            else if (!project.AuthorizedUsers.Contains(item.ReadySetBy, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"`{signals.Ready}` was set by {item.ReadySetBy}, who is not allowed to start the factory.");
            }
        }

        if (project.RequireSpecApproval)
        {
            if (item.Parent is null)
            {
                problems.Add("The ticket has no parent item holding the spec.");
            }
            else if (!item.Parent.HasTag(signals.SpecApproved))
            {
                problems.Add($"The parent spec {item.Parent.Id} does not carry `{signals.SpecApproved}`.");
            }
        }

        if (project.RequireAcceptanceCriteria && !TrackerText.HasAcceptanceCriteria(item.Description))
        {
            problems.Add("The ticket has no \"Acceptance criteria\" section.");
        }

        var open = item.Predecessors.Where(p => !p.IsDone).ToList();
        if (open.Count > 0)
        {
            problems.Add("Predecessors are not done yet: " + string.Join(", ", open.Select(p => $"{p.Id} ({p.Title})")));
        }

        if (string.IsNullOrWhiteSpace(project.Repository.LocalPath) || string.IsNullOrWhiteSpace(project.Repository.Name))
        {
            problems.Add("The target repository is not configured for this project.");
        }

        if (TrackerText.ContainsHiddenContent(item.Description) || TrackerText.ContainsHiddenContent(item.Parent?.Description))
        {
            problems.Add("The ticket or spec contains hidden content (HTML comments or invisible characters). Remove it, then set the ready signal again.");
        }

        return new IntakeResult(problems);
    }

    /// <summary>Predecessors that are not done do not need a human: the ticket waits instead of going to needs-info.</summary>
    public static bool OnlyWaitingForPredecessors(IntakeResult result) =>
        result.Problems.Count == 1 && result.Problems[0].StartsWith("Predecessors are not done", StringComparison.Ordinal);
}

/// <summary>Checks the changed files against the protected paths of the project.</summary>
public static partial class DiffScope
{
    public static IReadOnlyList<string> Violations(IEnumerable<string> changedFiles, IEnumerable<string> protectedPaths)
    {
        var patterns = protectedPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return changedFiles
            .Select(f => f.Replace('\\', '/'))
            .Where(file => patterns.Any(pattern => Matches(file, pattern)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static bool Matches(string file, string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        if (pattern.Contains('*', StringComparison.Ordinal) || pattern.Contains('?', StringComparison.Ordinal))
        {
            return GlobToRegex(pattern).IsMatch(file);
        }

        if (pattern.EndsWith('/'))
        {
            return file.StartsWith(pattern, StringComparison.OrdinalIgnoreCase);
        }

        // A plain name protects the file anywhere if it has no slash (AGENTS.md), else the exact path.
        return pattern.Contains('/', StringComparison.Ordinal)
            ? string.Equals(file, pattern, StringComparison.OrdinalIgnoreCase) || file.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase)
            : string.Equals(Path.GetFileName(file), pattern, StringComparison.OrdinalIgnoreCase) || file.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static Regex GlobToRegex(string glob)
    {
        var escaped = Regex.Escape(glob)
            .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace(@"\?", "[^/]", StringComparison.Ordinal);
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
