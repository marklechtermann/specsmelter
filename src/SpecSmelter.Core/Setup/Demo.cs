using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Setup;

/// <summary>
/// Three tiny tickets that take the factory once through its whole way, up to the automatic merge.
/// They have no spec above them: each one says all that is needed, so the factory works on them at
/// the same time. Each writes the time into its own file, so the demo can be repeated.
/// </summary>
public static class Demo
{
    public const string WorkflowPath = ".github/workflows/specsmelter-demo.yml";

    public static readonly IReadOnlyList<string> Files = ["test1.txt", "test2.txt", "test3.txt"];

    public static string TicketTitle(string file) => $"Demo: write the time into {file}";

    public static string TicketText(string file) => $"""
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

    /// <summary>The smallest CI there can be. Without a check, SpecSmelter never merges by itself.</summary>
    public static string Workflow(string branch) => $$"""
        # The CI check for "specsmelter demo". SpecSmelter merges a pull request by itself only when CI
        # is green. A missing file is fine, because each ticket adds only its own. Remove this workflow when
        # your own ones run on pull requests.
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
                  for file in {{string.Join(' ', Files)}}; do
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
    public static async Task CreateAsync(GitHubIssues issues, SignalOptions signals, bool autoMerge, Action<string, CreatedIssue> created, CancellationToken cancellationToken)
    {
        var tickets = new List<CreatedIssue>();
        foreach (var file in Files)
        {
            var ticket = await issues.CreateAsync(TicketTitle(file), TicketText(file), cancellationToken);
            created(TicketTitle(file), ticket);
            tickets.Add(ticket);
            if (autoMerge)
            {
                await issues.AddLabelAsync(ticket, signals.AutoMerge, cancellationToken);
            }
        }

        foreach (var ticket in tickets)
        {
            await issues.AddLabelAsync(ticket, signals.Ready, cancellationToken);
        }
    }
}
