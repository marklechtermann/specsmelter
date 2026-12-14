# AGENTS.md

Guidance for coding agents (and people) working on SpecSmelter itself.

## What SpecSmelter is for

SpecSmelter is the control unit of an agentic software factory. People decide what to build: they write the spec, cut it into tickets, approve, and merge. Agents do the routine part: implement one ticket in a worktree, make the gates green, fix review findings. SpecSmelter connects the two through the tracker (GitHub Issues or Azure Boards), runs the agents through T3 Code, and hands a reviewed pull request back to people.

The goal is a factory that a team can trust without watching it: every step is visible on the ticket and in the dashboard, every limit is explicit, and nothing reaches a person's review queue that has not passed the team's own scripts and an independent review.

## Principles that the code must keep

These are design decisions, not preferences. A change that breaks one of them needs an explicit decision by the maintainer, not a refactoring.

1. **The orchestrator is deterministic.** No language model decides anything inside SpecSmelter. `FactoryEngine` is a loop over a fixed state machine. Agents only act inside runs that SpecSmelter starts.
2. **Only SpecSmelter writes factory state.** Labels and tags are set by the engine, through `ITracker.SetStateAsync`, after `StateMachine.EnsureCanMove`. Agents never get tracker or push credentials; briefs tell them so, and SpecSmelter pushes with its own token.
3. **People own two signals in and receive two signals back.** In: `spec-approved`, `ready-for-agent`. Back: `needs-info`, `needs-human`. Do not add states that need a person without a matching signal and comment.
4. **Polling is the source of truth.** Anything event-driven may only shorten the wait, never replace the poll.
5. **Read, merge, write.** Factory signals replace only factory signals; labels and tags that belong to people are kept (`TrackerText.MergeSignals`, revision checks on Azure Boards).
6. **Ticket text is untrusted input.** Sanitize it, fence it in briefs, block hidden content at intake. Never build shell commands or file paths from it.
7. **Two keys before people review.** The script gate (the project's own commands) and a separate review run with fresh context. Agents do not change their own gates (`protectedPaths`).
8. **People merge.** SpecSmelter publishes pull requests; it never merges, approves or bypasses branch policies.
9. **Every run can be resumed.** All run state lives in the run store (`RunRecord`), so `down` and `up`, or a crash, lose nothing. New run state belongs in `RunRecord`, not in memory.
10. **Explicit budgets.** Parallel runs, run timeout, repair rounds, review rounds, circuit breaker. New loops need a limit.

## Architecture

```text
src/SpecSmelter.Core/
  Configuration/   FactoryConfig (YAML model, defaults), ConfigLoader (load, validate), AppPaths (per-OS folders)
  Domain/          FactoryState, StateMachine (allowed transitions), RunRecord, result files of agents
  Engine/          FactoryEngine (poll, intake, claim, run, gate, hand over, review, publish, merge),
                   IntakeCheck, DiffScope, Briefs (agent prompts), ScriptGate, ProjectContext
  Trackers/        ITracker + IGitHost; GitHub (REST + GraphQL, optional Projects board mirror), Azure Boards and Azure Repos (REST)
  Runners/         IRunner; T3CodeRunner (t3 CLI), HeadlessRunner (agent CLIs directly)
  Infrastructure/  ProcessRunner (no shell), Git, credentials, EventBus (dashboard stream)
  Storage/         RunStore (SQLite: runs, run events, settings)
  Checks/          PrerequisiteChecker (`specsmelter check`)
src/SpecSmelter.Cli/
  Commands/        Spectre.Console.Cli commands (up, down, status, check, ...)
  Daemon/          DaemonHost (ASP.NET Core minimal host), Api (HTTP + SSE), launcher, daemon.json
  Web/             dashboard: index.html, app.css, app.js (embedded resources, no CDN, no build step)
tests/SpecSmelter.Tests/
  FactoryEngineTests drive the real engine with fakes (Fakes.cs); CoreTests cover the pure parts.
```

The engine talks to the outside world only through interfaces (`ITracker`, `IGitHost`, `IRunner`, `IScriptGate`, `IGit`, `TimeProvider`). Keep it that way: it is what makes the engine testable without network, git or agents.

## Working on the code

- .NET 10, C# with nullable reference types, file-scoped namespaces, warnings are errors, .NET analyzers on. Central package versions in `Directory.Packages.props`.
- Build, test and format before you finish:

  ```bash
  dotnet build SpecSmelter.slnx
  dotnet test --solution SpecSmelter.slnx
  dotnet format SpecSmelter.slnx --verify-no-changes
  node --check src/SpecSmelter.Cli/Web/app.js
  ```

- Every behaviour change in the engine gets a test in `FactoryEngineTests` that drives the engine through ticks. Pure helpers (parsing, mapping, validation) get unit tests in `CoreTests`.
- External processes go through `IProcessRunner` with an argument list, never through a shell, except the gate commands, which are the project's own shell lines by design.
- The dashboard uses plain DOM APIs. Never assign tracker text with `innerHTML`; use `textContent` (the `el()` helper does). No external scripts, fonts or styles: the Content Security Policy allows only the page's own files.
- The HTTP API reads are open on the bound interface; every action needs the control token. Keep new actions behind the token filter.
- Secrets never go into logs, run records, comments, briefs or `check` output.
- Versions come from git tags through MinVer. Do not set version numbers in project files.

## Writing

- Code, comments, docs, commit messages and pull requests are in English.
- Write plainly: say what happens and why, in short sentences. No marketing words.
- Comments on tickets are addressed to people who did not watch the run: say what happened, what is needed, and what they should do next.

## Releases

Push a tag `vX.Y.Z` (or `vX.Y.Z-suffix` for a pre-release). The release workflow tests, builds single-file binaries for Linux, macOS and Windows, packs the .NET tool and creates the GitHub release with checksums.
