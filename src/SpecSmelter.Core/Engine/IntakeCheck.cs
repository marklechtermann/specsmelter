using System.Globalization;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>What the intake check found.</summary>
/// <param name="Problems">Somebody has to change the ticket: it goes to needs-info.</param>
/// <param name="Approval">The approval of the spec is missing or does not count. The ticket waits for it.</param>
/// <param name="Predecessors">Tickets that have to be done first. The ticket waits for them.</param>
public sealed record IntakeResult(IReadOnlyList<string> Problems, string? Approval = null, string? Predecessors = null)
{
    public bool Ok => Problems.Count == 0 && Approval is null && Predecessors is null;

    /// <summary>Nothing is wrong with the ticket itself; it starts as soon as the rest is in place.</summary>
    public bool OnlyWaiting => Problems.Count == 0 && !Ok;

    public string WaitingFor => string.Join(" ", new[] { Approval, Predecessors }.Where(w => w is not null));
}

/// <summary>
/// The definition of ready, checked deterministically before any agent starts:
/// ready signal set by an authorised person on the ticket or on its spec, nobody else changed the text
/// since, acceptance criteria, predecessors done, target repository known, no hidden content in the text.
/// If the project asks for it, a person also has to approve the spec.
/// </summary>
public static class IntakeCheck
{
    /// <param name="release">The release of the spec the ticket belongs to, or null when the ticket itself carries the signal.</param>
    public static IntakeResult Evaluate(WorkItem item, ProjectOptions project, SignalOptions signals, SpecRelease? release = null)
    {
        var problems = new List<string>();

        if (release is not null)
        {
            item = item with { ReadySetBy = release.ReleasedBy, ReadySetAt = release.ReleasedAt };
        }
        else if (!item.HasTag(signals.Ready))
        {
            problems.Add($"The ticket does not carry the `{signals.Ready}` signal.");
        }

        AddSetterProblems(item, project, signals, problems);

        if (project.RequireAcceptanceCriteria && !TrackerText.HasAcceptanceCriteria(item.Description))
        {
            problems.Add("The ticket has no \"Acceptance criteria\" section.");
        }

        var open = item.Predecessors.Where(p => !p.IsDone).ToList();
        var predecessors = open.Count == 0 ? null : "Predecessors are not done yet: " + string.Join(", ", open.Select(p => $"{p.Id} ({p.Title})")) + ".";

        if (string.IsNullOrWhiteSpace(project.Repository.LocalPath) || string.IsNullOrWhiteSpace(project.Repository.Name))
        {
            problems.Add("The target repository is not configured for this project.");
        }

        if (TrackerText.ContainsHiddenContent(item.Description) || TrackerText.ContainsHiddenContent(item.Parent?.Description))
        {
            problems.Add("The ticket or spec contains hidden content (HTML comments or invisible characters). Remove it, then set the ready signal again.");
        }

        return new IntakeResult(problems, Predecessors: predecessors);
    }

    /// <summary>
    /// Why the spec does not count as approved, or null. A skill may set the ready signal before a
    /// person approves the spec, so a missing approval is no mistake: the work waits for it.
    /// </summary>
    /// <param name="approval">Who set the signal, or null when the history does not tell.</param>
    public static string? ApprovalProblem(string specId, bool hasSignal, SignalSetter? approval, ProjectOptions project, SignalOptions signals)
    {
        if (!hasSignal)
        {
            return $"The spec {specId} does not carry `{signals.SpecApproved}`.";
        }

        if (approval is null)
        {
            return $"Cannot tell who set `{signals.SpecApproved}` on the spec {specId}.";
        }

        return project.AuthorizedUsers.Count == 0 || project.AuthorizedUsers.Contains(approval.By, StringComparer.OrdinalIgnoreCase)
            ? null
            : $"`{signals.SpecApproved}` on the spec {specId} was set by {approval.By}, who is not in authorizedUsers.";
    }

    /// <summary>What speaks against working through the tickets of a spec that carries the ready signal.</summary>
    public static IntakeResult EvaluateSpec(WorkItem spec, IReadOnlyList<ChildItem> children, ProjectOptions project, SignalOptions signals)
    {
        var problems = new List<string>();
        AddSetterProblems(spec, project, signals, problems);
        if (!children.Any(c => c.IsTicket))
        {
            problems.Add("None of its sub-items is a ticket for the factory: they belong to another repository or have another work item type.");
        }
        else if (children.All(c => c.IsDone || !c.IsTicket))
        {
            problems.Add("All its tickets are closed already.");
        }

        if (TrackerText.ContainsHiddenContent(spec.Description))
        {
            problems.Add("The spec contains hidden content (HTML comments or invisible characters). Remove it, then set the ready signal again.");
        }

        return new IntakeResult(problems);
    }

    /// <summary>
    /// A release is for the text the person saw. What somebody else wrote after it has to be read
    /// first: the author of an issue can always edit it, also a stranger on a public repository.
    /// </summary>
    public static IReadOnlyList<string> UnreadChanges(string what, IReadOnlyList<TextChange> changes, DateTimeOffset? releasedAt, string signal, Func<string, bool, bool> trusts)
    {
        if (releasedAt is not { } since)
        {
            return [$"Cannot tell when `{signal}` was set, so nobody knows which text was released."];
        }

        return changes
            .Where(c => c.At >= since && !trusts(c.By, c.AuthorHasAccess))
            .GroupBy(c => c.By, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{what} was changed by {(g.Key.Length > 0 ? g.Key : "an unknown person")} on {g.Max(c => c.At).UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, after `{signal}` was set. Read it again first.")
            .ToList();
    }

    private static void AddSetterProblems(WorkItem item, ProjectOptions project, SignalOptions signals, List<string> problems)
    {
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
    }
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
