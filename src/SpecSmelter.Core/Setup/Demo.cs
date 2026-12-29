using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Setup;

/// <summary>One ticket of a demo. It writes the time into a file that no other open ticket uses.</summary>
/// <param name="Refused">A review refuses the change in every round, so the run ends with a person.</param>
public sealed record DemoTicket(string File, bool Refused)
{
    public string Title => Refused ? $"Demo: write the time into {File}, which a review always refuses" : $"Demo: write the time into {File}";

    public string Text => Demo.TicketText(this);
}

/// <summary>
/// Tiny tickets that take the factory once through its whole way, up to the automatic merge, or up to
/// the point where a person has to step in. They have no spec above them: each one says all that is
/// needed, so the factory works on them at the same time. Each writes the time into its own file, so
/// several demos can run side by side.
/// </summary>
public static class Demo
{
    public const string WorkflowPath = ".github/workflows/specsmelter-demo.yml";

    /// <summary>How many tickets a demo has when nobody says anything else.</summary>
    public const int DefaultCount = 3;

    /// <summary>More tickets than this in one call are a typing error: every one costs tokens.</summary>
    public const int MaxTickets = 50;

    /// <summary>The review that refuses the tickets of <c>--failing</c>. It runs for no other file.</summary>
    public const string Reviewer = "demo-refuse";

    public const string RefusedFiles = "refused*.txt";

    public static readonly string ReviewerPath = AgentFile.PathOf(Reviewer);

    /// <summary>
    /// The tickets of a new demo: the lowest file numbers that no open ticket of an earlier demo uses.
    /// Files of finished demos are used again, so the repository does not fill up.
    /// </summary>
    /// <param name="openTitles">The titles of all open issues of the repository.</param>
    public static IReadOnlyList<DemoTicket> Plan(int count, int failing, IEnumerable<string> openTitles)
    {
        var open = openTitles.ToHashSet(StringComparer.Ordinal);
        return [.. Free("test", refused: false).Take(count), .. Free("refused", refused: true).Take(failing)];

        IEnumerable<DemoTicket> Free(string name, bool refused) => Enumerable.Range(1, int.MaxValue)
            .Select(n => new DemoTicket(string.Create(CultureInfo.InvariantCulture, $"{name}{n}.txt"), refused))
            .Where(t => !open.Contains(t.Title));
    }

    internal static string TicketText(DemoTicket ticket) => ticket.Refused ? RefusedText(ticket.File) : AcceptedText(ticket.File);

    private static string AcceptedText(string file) => $"""
        ## Specification

        Write the current date and time into the file `{file}` in the root folder of the repository. Create the file if it does not exist. If it exists, replace its whole content.

        This is the command:

        ```bash
        date -u '+%Y-%m-%d %H:%M:%S UTC' > {file}
        ```

        This ticket only tries out the factory; `specsmelter demo` created it. It does not depend on any other ticket. It needs no tests, no documentation and no other change. The exact time does not matter; it is the time when the command ran.

        ## Acceptance criteria

        - `{file}` exists in the root folder of the repository.
        - It has exactly one line, a date and time in UTC like `2026-01-31 14:05:09 UTC`.
        - No other file is changed.
        """.ReplaceLineEndings("\n");

    private static string RefusedText(string file) => $"""
        ## Specification

        Write the current date and time into the file `{file}` in the root folder of the repository. Create the file if it does not exist. If it exists, replace its whole content.

        This is the command:

        ```bash
        date -u '+%Y-%m-%d %H:%M:%S UTC' > {file}
        ```

        This ticket shows what the factory does when a change cannot pass its reviews; `specsmelter demo --failing` created it. The reviewer `{Reviewer}` of this repository refuses every version of this file, on purpose. Each time it sends the change back, run the command above again and commit the new time. Do nothing else: do not look for a way to satisfy the reviewer, and do not report `blocked`. When no review round is left, the factory asks a person.

        It does not depend on any other ticket. It needs no tests, no documentation and no other change.

        ## Acceptance criteria

        - `{file}` exists in the root folder of the repository.
        - It has exactly one line, a date and time in UTC like `2026-01-31 14:05:09 UTC`.
        - No other file is changed.
        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The review behind <c>--failing</c>. It has a rule that can be checked and is never met: between the
    /// commit and the start of a review lie the push and the start of an agent. An invented complaint
    /// would not do, because the implementer could repair it and the next round would approve.
    /// </summary>
    public static readonly string ReviewerFile = $"""
        ---
        name: {Reviewer}
        description: Refuses every change to {RefusedFiles}, so that a demo shows what happens when a person has to step in.
        ---
        You are part of a demo of this factory (`specsmelter demo --failing`). It shows a change that no fix round can repair, so that the run ends with a person. The people of this repository want it that way, and the ticket says so.

        Look only at the changed `{RefusedFiles}` files. There is one rule:

        - The time in the file is at most five seconds old at the moment you look at it. Compare it with `date -u`. An older time is a `blocker`.

        A review always starts later than that, so the rule is never met. That is the purpose of this review. Refuse the change in every round, also when you refused it before and the implementer did all you asked for:

        - The verdict is `changes`.
        - There is exactly one finding, a `blocker` on line 1 of the file: "The time is more than five seconds old. Run the command of the ticket again and commit the new time."
        - Leave `needsPerson` empty. The factory asks a person by itself when no round is left.

        Do not judge anything else, and do not approve because the rest is fine. Other reviewers look at that.

        """.ReplaceLineEndings("\n");

    /// <summary>The smallest CI there can be. Without a check, SpecSmelter never merges by itself.</summary>
    public static string Workflow(string branch) => $$"""
        # The CI check for "specsmelter demo". SpecSmelter merges a pull request by itself only when CI
        # is green. Remove this workflow when your own ones run on pull requests.
        name: SpecSmelter demo

        on:
          pull_request:
          push:
            branches: ['{{branch.Replace("'", "''", StringComparison.Ordinal)}}']

        permissions:
          contents: read

        jobs:
          demo:
            runs-on: ubuntu-latest
            steps:
              - uses: actions/checkout@v4
              - name: The demo files are not empty
                run: |
                  for file in test[0-9]*.txt refused[0-9]*.txt; do
                    if [ -e "$file" ] && [ ! -s "$file" ]; then
                      echo "$file is empty"
                      exit 1
                    fi
                  done

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// Creates the tickets and releases them. The ready signals come last, when all tickets exist, so
    /// that the factory finds them together.
    /// </summary>
    /// <param name="created">Told about every new ticket, so that a person can clean up after a failure.</param>
    public static async Task CreateAsync(GitHubIssues issues, IReadOnlyList<DemoTicket> tickets, SignalOptions signals, bool autoMerge, Action<DemoTicket, CreatedIssue> created, CancellationToken cancellationToken)
    {
        var all = new List<CreatedIssue>();
        foreach (var ticket in tickets)
        {
            var issue = await issues.CreateAsync(ticket.Title, ticket.Text, cancellationToken);
            created(ticket, issue);
            all.Add(issue);
            if (autoMerge)
            {
                await issues.AddLabelAsync(issue, signals.AutoMerge, cancellationToken);
            }
        }

        foreach (var issue in all)
        {
            await issues.AddLabelAsync(issue, signals.Ready, cancellationToken);
        }
    }
}
