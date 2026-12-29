using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Engine;

/// <summary>Everything the automatic merge looks at, collected before the decision.</summary>
public sealed record AutoMergeFacts
{
    public required RunRecord Run { get; init; }

    public required ProjectOptions Project { get; init; }

    public required PullRequestDetails PullRequest { get; init; }

    /// <summary>Who released the change with the auto-merge signal, or null when nobody allowed did.</summary>
    public string? ReleasedBy { get; init; }

    /// <summary>Why a release does not count, for example "set by mallory".</summary>
    public string? ReleaseProblem { get; init; }

    /// <summary>Set when the ticket belongs to another spec now than at the intake check.</summary>
    public string? ParentChanged { get; init; }

    /// <summary>The time of the decision; CI gets a moment after a push to register its checks.</summary>
    public DateTimeOffset Now { get; init; }

    /// <summary>Where the hold signal is set, or null.</summary>
    public string? HeldOn { get; init; }

    public required IReadOnlyList<DiffEntry> Changes { get; init; }

    /// <summary>The change by content, to compare with the reviewed one.</summary>
    public required string ChangeId { get; init; }

    /// <summary>The checks on the tip of the base branch.</summary>
    public IReadOnlyList<CheckInfo> BaseChecks { get; init; } = [];

    /// <summary>Why automatic merging is switched off for the project right now.</summary>
    public string? SwitchedOff { get; init; }

    /// <summary>A merge of this project whose result on the base branch is not known yet, for example "pull request #7".</summary>
    public string? MergeInProgress { get; init; }

    /// <summary>The checks a commit of this project should get.</summary>
    public ExpectedChecks Expected { get; init; } = ExpectedChecks.None;
}

/// <summary>What the rules say.</summary>
/// <param name="Person">Reasons why a person has to merge.</param>
/// <param name="Waiting">Reasons that go away by themselves.</param>
public sealed record AutoMergeDecision(IReadOnlyList<string> Person, IReadOnlyList<string> Waiting)
{
    /// <summary>What <see cref="Waiting"/> is about, for the dashboard.</summary>
    public IReadOnlyList<MergeWait> Waits { get; init; } = [];

    public AutoMergeVerdict Verdict => Person.Count > 0 ? AutoMergeVerdict.Person : Waiting.Count > 0 ? AutoMergeVerdict.Waiting : AutoMergeVerdict.Passed;
}

/// <summary>
/// Decides by fixed rules whether a pull request may be merged without a person. No language model
/// takes part; the reviewer's <c>needsPerson</c> can only add a reason against it.
/// </summary>
public static class AutoMergeRules
{
    /// <summary>Hosts register the checks of a new commit one after the other. Applies while it is not known which ones there are.</summary>
    public static readonly TimeSpan ChecksAppearWithin = TimeSpan.FromMinutes(2);

    /// <summary>A check that ran before and does not start again in this time is missing for good.</summary>
    public static readonly TimeSpan MissingChecksAfter = TimeSpan.FromMinutes(30);

    public const string NotReleased = "Nobody released it for an automatic merge.";

    public static AutoMergeDecision Decide(AutoMergeFacts facts)
    {
        var person = new List<string>();
        var waiting = new List<string>();
        var waits = new List<MergeWait>();
        var run = facts.Run;
        var pr = facts.PullRequest;
        var options = facts.Project.AutoMerge;

        // 1. A person released it, and nobody holds it back.
        if (facts.ReleasedBy is null)
        {
            person.Add(facts.ReleaseProblem ?? NotReleased);
        }

        if (facts.ParentChanged is not null)
        {
            person.Add(facts.ParentChanged);
        }

        if (facts.HeldOn is not null)
        {
            person.Add($"The hold signal is set on {facts.HeldOn}.");
        }

        if (facts.SwitchedOff is not null)
        {
            person.Add($"Automatic merging is switched off for this project: {facts.SwitchedOff}");
        }

        // 2. Gates and review are green for exactly this commit.
        if (run.GatedCommit is null || !string.Equals(run.GatedCommit, pr.HeadCommit, StringComparison.OrdinalIgnoreCase))
        {
            person.Add($"The newest commit {Short(pr.HeadCommit)} did not go through SpecSmelter's gates; the last one that did is {Short(run.GatedCommit)}.");
        }

        if (run.ReviewedChangeId is null || run.ReviewedChangeId != facts.ChangeId)
        {
            person.Add("The change is not the one the independent review approved.");
        }

        // Every review counts, not only the last one: a later reviewer may not know the reason. A person
        // who accepted the findings of a refused change is the person that reviews until then asked for.
        var accepted = run.Refusal is { AcceptedBy: not null } refusal ? refusal : null;
        foreach (var reason in run.Reviews.Where(r => r.Number > (accepted?.Review ?? 0)).Select(r => r.NeedsPerson).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.Ordinal))
        {
            person.Add($"A reviewer asks for a person: {reason}");
        }

        // 3. CI is green, and there is one.
        if (pr.ChecksProblem is not null)
        {
            person.Add(pr.ChecksProblem);
        }

        var age = run.PushedAt is { } pushed ? facts.Now - pushed : TimeSpan.MaxValue;
        // An earlier commit of the same pull request tells more than other pull requests.
        var expected = ExpectedChecks.Union(run.SettledChecks.Count > 0 ? run.SettledChecks : facts.Expected.PullRequest, facts.Expected.Required);
        var missing = run.KnownChecks.Except(pr.Checks.Select(c => c.Name), StringComparer.Ordinal).ToList();
        var toCome = expected.Distinct(StringComparer.Ordinal).Where(name => !AllStarted([.. expected.Where(n => n == name)], pr.Checks)).Except(missing, StringComparer.Ordinal).ToList();
        if (age < ChecksAppearWithin && (expected.Count == 0 || toCome.Count > 0))
        {
            Wait(MergeWait.ChecksStarting, "The change was pushed a moment ago. " + (toCome.Count > 0
                ? $"SpecSmelter waits up to two minutes for these checks to start: {Some(toCome)}."
                : "SpecSmelter gives CI up to two minutes to start everything, so that it does not merge before all tests ran."));
        }
        else if (pr.Checks.Count == 0 && (missing.Count == 0 || age >= MissingChecksAfter))
        {
            person.Add("The pull request has no CI checks.");
        }
        else if (pr.Checks.Count > 0 && pr.Checks.All(c => c.State == CheckState.Skipped))
        {
            person.Add("CI skipped every check on this commit, so nothing was tested. If the workflows skip drafts, let them also run on `ready_for_review`.");
        }

        if (missing.Count > 0)
        {
            var text = $"Checks that ran on an earlier commit are missing on this one: {Some(missing)}.";
            if (age < MissingChecksAfter)
            {
                Wait(MergeWait.ChecksMissing, text);
            }
            else
            {
                person.Add(text);
            }
        }

        var required = facts.Expected.Required.Except(pr.Checks.Select(c => c.Name), StringComparer.Ordinal).Except(missing, StringComparer.Ordinal).ToList();
        if (required.Count > 0 && age >= ChecksAppearWithin)
        {
            var text = $"Checks that the branch rules require did not start: {Some(required)}.";
            if (age < MissingChecksAfter)
            {
                Wait(MergeWait.ChecksMissing, text);
            }
            else
            {
                person.Add(text);
            }
        }

        if (pr.Checks.Any(c => c.State is CheckState.Failed or CheckState.Stopped))
        {
            person.Add($"CI is not green: {Names(pr.Checks, CheckState.Failed, CheckState.Stopped)}.");
        }

        if (pr.Checks.Any(c => c.State == CheckState.Pending))
        {
            Wait(MergeWait.ChecksRunning, $"CI is still running: {Names(pr.Checks, CheckState.Pending)}.");
        }

        // 4. The base branch is healthy, and one merge happens at a time.
        if (facts.BaseChecks.Any(c => c.State == CheckState.Failed))
        {
            Wait(MergeWait.BaseRed, $"The base branch is red: {Names(facts.BaseChecks, CheckState.Failed)}.");
        }

        if (facts.MergeInProgress is not null)
        {
            var main = facts.Project.Repository.BaseBranch is { Length: > 0 } branch ? branch : "the base branch";
            Wait(MergeWait.BaseTested, $"The tests on {main} have not ended yet after the merge of {facts.MergeInProgress}. The next merge follows when they are green.");
        }

        // 5. Nobody asked for something.
        if (pr.ChangesRequestedBy.Count > 0)
        {
            person.Add($"Changes were requested by {string.Join(", ", pr.ChangesRequestedBy)}.");
        }

        if (pr.OpenThreads > 0)
        {
            person.Add(string.Create(CultureInfo.InvariantCulture, $"{pr.OpenThreads} review thread(s) are not resolved."));
        }

        // 6. The host's own rules.
        if (pr.ApprovalMissing)
        {
            person.Add("The branch rules ask for an approval by a person.");
        }

        if (pr.HasConflicts == true)
        {
            person.Add("The pull request conflicts with the base branch.");
        }
        else if ((pr.HasConflicts is null || pr.SummaryPending) && waiting.Count == 0)
        {
            // Hosts work this out again for every open pull request after each merge. Next to another reason it only confuses.
            Wait(MergeWait.Host, "The host still checks whether the pull request can be merged.");
        }

        // 7. Small, ordinary changes only.
        var lines = facts.Changes.Sum(c => c.Added + c.Deleted);
        if (lines > options.MaxChangedLines)
        {
            person.Add(string.Create(CultureInfo.InvariantCulture, $"{lines} changed lines are more than the limit of {options.MaxChangedLines}."));
        }

        var sensitive = DiffScope.Violations(facts.Changes.Select(c => c.Path), facts.Project.ProtectedPaths.Concat(options.SensitivePaths));
        if (sensitive.Count > 0)
        {
            person.Add($"Sensitive files changed: {Some(sensitive)}.");
        }

        var deletedTests = DiffScope.Violations(facts.Changes.Where(c => c.IsDeleted).Select(c => c.Path), options.TestPaths);
        if (deletedTests.Count > 0 && !options.AllowDeletedTests)
        {
            person.Add($"Test files were deleted: {Some(deletedTests)}.");
        }

        // A refused change has used all its rounds, and the person who accepted it knew that.
        var fixRounds = run.FixRounds - (accepted?.FixRounds ?? 0);
        if (fixRounds > options.MaxFixRounds)
        {
            person.Add(string.Create(CultureInfo.InvariantCulture, $"The agent needed {fixRounds} fix rounds; the limit is {options.MaxFixRounds}."));
        }

        if (options.RequireDifferentReviewModel && ModelProblem(run) is { } problem)
        {
            person.Add(problem);
        }

        return new AutoMergeDecision(person, waiting) { Waits = waits };

        void Wait(MergeWait kind, string text)
        {
            waits.Add(kind);
            waiting.Add(text);
        }
    }

    /// <summary>
    /// Hosts register checks one after the other, so a green one alone says little. When every check that
    /// is expected is there, as often as it is expected, no other one has to be waited for.
    /// </summary>
    public static bool AllStarted(IReadOnlyCollection<string> expected, IReadOnlyList<CheckInfo> checks) =>
        expected.Count > 0
        && expected.GroupBy(n => n, StringComparer.Ordinal).All(g => checks.Count(c => string.Equals(c.Name, g.Key, StringComparison.Ordinal)) >= g.Count());

    private static string? ModelProblem(RunRecord run)
    {
        if (string.IsNullOrWhiteSpace(run.Model) || string.IsNullOrWhiteSpace(run.ReviewModel))
        {
            return "SpecSmelter cannot tell whether the review ran on another model; set a model for both agents.";
        }

        return string.Equals(Name(run.Model), Name(run.ReviewModel), StringComparison.OrdinalIgnoreCase)
            ? $"Implementation and review ran on the same model ({Name(run.Model)})."
            : null;

        // "openrouter/anthropic/claude-x" and "claude-x" are the same model.
        static string Name(string model) => model[(model.LastIndexOf('/') + 1)..].Trim();
    }

    private static string Names(IReadOnlyList<CheckInfo> checks, params CheckState[] states) =>
        string.Join(", ", checks.Where(c => states.Contains(c.State)).Select(c => c.Name).Distinct(StringComparer.Ordinal));

    private static string Some(IReadOnlyList<string> files) =>
        string.Join(", ", files.Take(10)) + (files.Count > 10 ? ", ..." : "");

    private static string Short(string? commit) => string.IsNullOrEmpty(commit) ? "(none)" : commit.Length > 10 ? commit[..10] : commit;
}
