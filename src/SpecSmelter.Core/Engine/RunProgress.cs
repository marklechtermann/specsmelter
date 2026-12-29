using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Engine;

public enum StepState
{
    Todo,
    Active,
    Done,

    /// <summary>The run stands still here until a person does something.</summary>
    Person,
}

public sealed record ProgressStep(string Name, StepState State);

public enum ReviewState
{
    /// <summary>It starts as soon as there is a place for another review agent.</summary>
    Waiting,

    /// <summary>The provider of its agent refuses more work for now.</summary>
    UsageLimit,

    Running,
    Approved,
    Refused,
}

/// <summary>One review of the current round.</summary>
/// <param name="Agent">Harness and model that do this review.</param>
/// <param name="Findings">What it found, also small remarks of a review that approves.</param>
/// <param name="Until">When a review that waits for a usage limit is tried again.</param>
/// <param name="ThreadLink">The thread of its agent, once it has started.</param>
public sealed record ReviewProgress(string Name, string Agent, ReviewState State, int Findings = 0, DateTimeOffset? Until = null, string? ThreadLink = null);

/// <summary>Where a run is, for people who did not watch it: what happens now, why, and what comes next.</summary>
/// <param name="Now">What happens or what the run waits for, in a few words.</param>
/// <param name="Detail">Why, or what a person has to do.</param>
/// <param name="Next">What SpecSmelter does after that.</param>
/// <param name="NeedsPerson">Nothing goes on before a person acts.</param>
/// <param name="Until">When the wait ends at the latest, if that is known.</param>
/// <param name="AtNextPoll">SpecSmelter looks again at the next poll at the latest.</param>
/// <param name="LooksOften">SpecSmelter looks again every few seconds. The record does not say it, the engine does.</param>
/// <param name="Reviews">Every review of the current round, in the order of the settings. Null while the run is not in review.</param>
public sealed record RunProgress(
    IReadOnlyList<ProgressStep> Steps,
    string Now,
    string? Detail = null,
    string? Next = null,
    bool NeedsPerson = false,
    DateTimeOffset? Until = null,
    bool AtNextPoll = false,
    bool LooksOften = false,
    IReadOnlyList<ReviewProgress>? Reviews = null)
{
    private const string Implement = "Implement";
    private const string Gates = "Gates";
    private const string Review = "Review";
    private const string Ci = "CI";
    private const string Both = "CI + review";
    private const string Merge = "Merge";

    /// <summary>Reads the record only, so it can be asked at any time. Null when the run is over or a person has it.</summary>
    /// <param name="waitsForCi">CI has to answer before the pull request is published, see <see cref="FactoryOptions.ChecksWaitMinutes"/>.</param>
    /// <param name="project">The settings of the project, or null when it is not in the factory any more.</param>
    public static RunProgress? Of(RunRecord run, ProjectOptions? project, SignalOptions signals, bool waitsForCi = true)
    {
        if (run.State.IsTerminal() || run.State.WaitsForHuman())
        {
            return null;
        }

        var automatic = project?.AutoMerge.Mode == AutoMergeModes.On;
        string[] gates = project?.Gates.Count > 0 ? [Gates] : [];
        var ciFirst = waitsForCi && project?.CiBeforeReview == true;
        string[] names = waitsForCi && !ciFirst ? [Implement, .. gates, Both, Merge]
            : ciFirst ? [Implement, .. gates, Ci, Review, Merge]
            : automatic ? [Implement, .. gates, Review, Ci, Merge]
            : [Implement, .. gates, Review, Merge];
        return run.State == FactoryState.Published ? Published(run, project, signals, names, waitsForCi) : Working(run, project, names, waitsForCi, ciFirst) with { Reviews = ReviewsOf(run) };
    }

    private static List<ReviewProgress>? ReviewsOf(RunRecord run)
    {
        return run.State != FactoryState.Review || run.CurrentReviews.Count == 0 ? null : run.CurrentReviews.ConvertAll(Of);

        ReviewProgress Of(ReviewRun review)
        {
            // Records of older versions do not name the agent of a review: then it is the review agent of the run.
            var agent = string.Join(' ', new[] { review.Harness ?? run.ReviewHarness, review.Harness is null ? run.ReviewModel : review.Model }.Where(p => !string.IsNullOrEmpty(p)));
            return review switch
            {
                { Result: { } result } => new(review.Name, agent, result.Approves ? ReviewState.Approved : ReviewState.Refused, result.Findings.Count, ThreadLink: review.ThreadLink),
                { RetryAt: { } retryAt } => new(review.Name, agent, ReviewState.UsageLimit, Until: retryAt, ThreadLink: review.ThreadLink),
                { IsAtWork: true } => new(review.Name, agent, ReviewState.Running, ThreadLink: review.ThreadLink),
                _ => new(review.Name, agent, ReviewState.Waiting),
            };
        }
    }

    private static RunProgress Working(RunRecord run, ProjectOptions? project, string[] names, bool waitsForCi, bool ciFirst)
    {
        var gates = project?.Gates.Count > 0;
        const string ReviewIt = "An independent agent reviews the change.";
        var both = waitsForCi && !ciFirst;
        var reviewStep = both ? Both : Review;
        var ciStep = both ? Both : Ci;
        var afterPush = ciFirst ? "CI tests the change." : both ? "CI tests the change, and an independent agent reviews it." : ReviewIt;
        var checkIt = gates ? "Run the gates, the project's own checks." : afterPush;
        var redCi = run.ChecksNote;
        return run.Phase switch
        {
            RunPhase.WaitingForLimit => At(run.State == FactoryState.Review ? reviewStep : Implement, "Waiting for the agent's usage limit",
                "The provider of the agent refuses more work for now. SpecSmelter tries again by itself.", "The agent goes on where it stopped.") with
            { Until = run.RetryAt },
            RunPhase.Gating when gates => At(Gates, "The gates are running", "They are the project's own checks. A red one goes back to the agent.", afterPush),
            RunPhase.Gating => At(Implement, "Checking what the agent committed", null, afterPush),
            RunPhase.Repairing when redCi is not null => At(ciStep, "The agent repairs what CI found", redCi, gates ? "Run the gates again." : afterPush),
            RunPhase.Repairing => At(gates ? Gates : Implement, gates ? "The agent repairs what the gates found" : "The agent puts its worktree in order", null, checkIt),
            RunPhase.OpeningPullRequest => At(ciFirst ? Ci : reviewStep, "Opening the draft pull request", null, afterPush),
            RunPhase.WaitingForChecks when run.Verdict is not null => At(ciStep, "The review approved the change, CI is still testing it", redCi, "If CI is green, publish the pull request for the merge. If not, the agent repairs it.") with { AtNextPoll = true },
            RunPhase.WaitingForChecks => At(Ci, "CI is testing the change", redCi, "If it is green, an independent agent reviews the change. If not, the agent repairs it.") with { AtNextPoll = true },
            RunPhase.Reviewing => Reviewing(),
            RunPhase.Fixing => At(reviewStep, "The agent fixes what the review found", redCi, gates ? "Run the gates and the review again." : waitsForCi ? "CI and the review run again." : "Review the change again."),
            RunPhase.Publishing => At(reviewStep, "Publishing the pull request", null, "Merge the pull request."),
            RunPhase.FollowingUp => At(Implement, "The agent works on the pull request again", "The reason is red CI, feedback by a person or a conflict; the history of the run says which.", checkIt),
            RunPhase.Implementing => At(Implement, "The agent implements the ticket", null, checkIt),
            _ => At(Implement, "Preparing the work", "SpecSmelter checked the ticket and starts an agent in its own worktree.", "The agent implements the ticket."),
        };

        RunProgress Reviewing()
        {
            var all = run.CurrentReviews.Count;
            var done = run.CurrentReviews.Count(r => r.Result is not null);
            return At(reviewStep, all > 1 ? string.Create(CultureInfo.InvariantCulture, $"Independent reviews: {done} of {all} are done") : "An independent agent reviews the change",
                both ? "CI tests the change at the same time. Findings and red checks go back to the agent together." : "Findings go back to the agent that implemented the ticket.", both ? "If it is approved and CI is green, publish the pull request for the merge." : "If it is approved, publish the pull request for the merge.");
        }

        RunProgress At(string step, string now, string? detail, string? next) => new(StepsAt(names, step), now, detail, next);
    }

    private static RunProgress Published(RunRecord run, ProjectOptions? project, SignalOptions signals, string[] names, bool waitsForCi)
    {
        var main = project?.Repository.BaseBranch is { Length: > 0 } branch ? branch : "the base branch";
        var pr = $"pull request #{run.PullRequestNumber}";
        var done = "After the merge the run is done.";
        var mergeIt = $"Merge into {main}.";
        var catchUp = $"Bring this pull request up to date with {main}, run CI again, then merge.";
        var merge = run.AutoMerge;
        var review = run.Refusal?.AcceptedBy is { } person ? $"{person} accepted the findings of the review." : null;

        // CI was green before the pull request was published, so its step is done. What CI does now belongs to the merge.
        var ci = waitsForCi ? Merge : Ci;

        if (run.WaitsForSlot && run.PullRequestNote is not null)
        {
            return At(ci, "Waiting for a free agent", run.PullRequestNote, "The agent goes on with this pull request as soon as another run makes room.") with { AtNextPoll = true };
        }

        if (run.PullRequestNote is not null)
        {
            return ByPerson(run.PullRequestNote);
        }

        if (project?.AutoMerge.Mode != AutoMergeModes.On)
        {
            return ByPerson(review ?? "The checks passed and the review approved it.");
        }

        if (run.Phase == RunPhase.Gating)
        {
            return At(Merge, $"Testing the change together with the current {main}", null, "Push it and run CI again.");
        }

        if (merge is null)
        {
            return At(ci, "Checking whether SpecSmelter may merge", review ?? "The review approved the pull request.", mergeIt) with { AtNextPoll = true };
        }

        if (run.PushedCommit is not null && merge.Commit != run.PushedCommit && merge.RedCommit is null)
        {
            // The verdict is about an older commit.
            return At(ci, "Waiting for CI", "SpecSmelter just pushed a new commit to the pull request.", mergeIt) with { AtNextPoll = true };
        }

        if (merge.RedCommit is not null && merge.UntestedBase is not null)
        {
            return At(Merge, $"Waiting for the tests on {main}", $"The change does not pass the gates together with the current {main}, whose own tests have not passed yet. SpecSmelter waits to see where the failure comes from.",
                $"If {main} is green, the agent repairs the change. If not, SpecSmelter takes in {main} again when it is repaired.") with
            { AtNextPoll = true };
        }

        if (merge.RedCommit is not null)
        {
            return At(Merge, "Waiting for a free agent", $"The change does not pass the gates together with the current {main}. The agent repairs it as soon as another run makes room.", "Run the gates again.") with { AtNextPoll = true };
        }

        if (merge.Verdict == AutoMergeVerdict.Person)
        {
            return ByPerson(string.Join(" ", merge.Reasons)
                + (merge.Reasons.Count == 1 && merge.Reasons[0] == AutoMergeRules.NotReleased ? $" To let SpecSmelter do it, set `{signals.AutoMerge}` on the ticket." : ""));
        }

        if (merge.RequestedCommit is not null && merge.RequestedCommit == run.PushedCommit && !merge.Waits.Contains(MergeWait.Retry))
        {
            return At(Merge, "The merge is requested", "It happens as soon as the branch rules of the repository allow it.", done) with { AtNextPoll = true };
        }

        var reasons = string.Join(" ", merge.Reasons);
        var waits = merge.Waits;
        if (waits.Contains(MergeWait.BaseRed))
        {
            return new(StepsAt(names, Merge, StepState.Person), $"A person has to repair {main}", reasons + " Nothing is merged on top of that. It goes on by itself when CI is green again.", catchUp, NeedsPerson: true);
        }

        return (waits switch
        {
            _ when waits.Contains(MergeWait.BaseTested) && merge.UntestedBase is not null => At(Merge, $"Waiting for the tests on {main}", reasons, mergeIt),
            _ when waits.Contains(MergeWait.BaseTested) => At(Merge, $"Waiting for the tests on {main}", $"Another pull request was just merged. Before the next merge, SpecSmelter waits until the tests on {main} have passed.", catchUp),
            _ when waits.Contains(MergeWait.Turn) => At(Merge, "Waiting for its turn to be merged", reasons, catchUp),
            _ when waits.Contains(MergeWait.ChecksRunning) => At(ci, "CI is testing the pull request", reasons, mergeIt),
            _ when waits.Contains(MergeWait.ChecksMissing) => At(ci, "Waiting for CI tests that have not started", reasons, mergeIt),
            _ when waits.Contains(MergeWait.ChecksStarting) => At(ci, "Waiting for CI to start its tests",
                merge.Reasons.ElementAtOrDefault(waits.IndexOf(MergeWait.ChecksStarting)), mergeIt) with
            { Until = run.PushedAt + AutoMergeRules.ChecksAppearWithin },
            _ when waits.Contains(MergeWait.Retry) => At(Merge, "Trying the merge again", reasons, done),
            _ when waits.Contains(MergeWait.Host) => At(Merge, "Checking for merge conflicts", "The answer for this pull request is not there yet.", mergeIt),
            _ => merge.Verdict == AutoMergeVerdict.Passed ? At(Merge, "Every rule passed, the merge comes next", null, mergeIt) : At(ci, "Waiting for the merge", reasons, mergeIt),
        }) with
        // Whoever waits for its turn goes on right after the merge before it, not at a poll.
        { AtNextPoll = !waits.Contains(MergeWait.Turn) };

        RunProgress ByPerson(string why) => new(StepsAt(names, Merge, StepState.Person), $"A person has to merge {pr}", why, done, NeedsPerson: true);

        RunProgress At(string step, string now, string? detail, string? next) => new(StepsAt(names, step), now, detail, next);
    }

    private static List<ProgressStep> StepsAt(string[] names, string current, StepState state = StepState.Active)
    {
        var at = Array.IndexOf(names, current);
        return names.Select((n, i) => new ProgressStep(n, i < at ? StepState.Done : i == at ? state : StepState.Todo)).ToList();
    }
}
