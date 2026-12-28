# AGENTS.md

Guidance for coding agents (and people) working on SpecSmelter itself.

## What SpecSmelter is for

SpecSmelter is the control unit of an agentic software factory. People decide what to build: they write the spec, cut it into tickets, release it, and decide what is merged. Agents do the routine part: implement one ticket in a worktree, make the checks green, fix review findings. SpecSmelter connects the two through the tracker (GitHub Issues or Azure Boards), runs the agents through T3 Code, and hands a reviewed pull request back to people, or merges it when people allowed that and fixed rules pass.

The goal is a factory that a team can trust without watching it: every step is visible on the ticket and in the dashboard, every limit is explicit, and nothing reaches a person's review queue that has not passed the team's own checks and an independent review. It must also be easy to bring into a project: one command on a laptop, the same command on a server.

## Principles that the code must keep

These are design decisions, not preferences. A change that breaks one of them needs an explicit decision by the maintainer, not a refactoring.

1. **The orchestrator is deterministic.** No language model decides anything inside SpecSmelter. `FactoryEngine` is a loop over a fixed state machine. Agents only act inside runs that SpecSmelter starts.
2. **Only SpecSmelter writes factory state.** Labels and tags are set by the engine, through `ITracker.SetStateAsync`, after `StateMachine.EnsureCanMove`. At its start the engine also creates labels that the repository does not have yet (`EnsureSignalsExistAsync`); that defines them and sets none. Agents never get tracker or push credentials; briefs tell them so, and SpecSmelter pushes with its own token.
3. **People own the signals in and receive two signals back.** In: `ready-for-agent`, on a spec for all its tickets or on a single ticket, and for merging `auto-merge` and `do-not-merge`. Back: `needs-info`, `needs-human`. `ready-for-agent` alone starts the work, and the skill a person works with may set it. `spec-approved` is a second switch that only a person sets, for projects that ask for it (`requireSpecApproval`, off by default); the work waits for it, and one comment on the spec says so. The engine never writes an inbound signal, and checks who set `ready-for-agent`, `spec-approved` and `auto-merge`. `authorizedUsers` is optional: with a list only those people count, without one everybody whom the tracker lets set the signal. `specsmelter demo` sets signals too, but as the person who runs it and after asking them. A release covers only the linked tickets the spec had at that time (`SpecRelease`), and only the text people saw: a later change by somebody else stops the start. Do not add states that need a person without a matching signal and comment.
4. **Polling is the source of truth.** Anything event-driven may only shorten the wait, never replace the poll.
5. **Read, merge, write.** Factory signals replace only factory signals; labels and tags that belong to people are kept (`TrackerText.MergeSignals`, revision checks on Azure Boards).
6. **Ticket text is untrusted input.** Sanitize it, fence it in briefs, block hidden content at intake. Never build shell commands or file paths from it.
7. **Two keys before people review.** The project's own checks and a separate review run with fresh context, plus every review the project names in `reviews` that matches the change. The checks are CI on the draft pull request (`DraftChecks`). They run at the same time as the reviews, or before them with `ciBeforeReview`; nothing is published before both answered. `gates`, commands that SpecSmelter runs itself, are optional. If CI gives no answer in time, the run goes on and says so. All must approve; plain code selects them and combines the verdicts. A named review is an `AgentFile` of the project, `.agents/agents/NAME.md`, which may name its own harness and model. Agents do not change their own gates or reviewers (`protectedPaths`).
8. **People decide what is merged.** SpecSmelter merges a pull request only when the project allows it (`autoMerge.mode: on`, off by default), a person released it (one from `authorizedUsers`, if there is a list), and every rule in `AutoMergeRules` passes for exactly the merged commit. The rules are plain code; a reviewing agent can only add a reason against a merge. SpecSmelter never approves a pull request and never bypasses branch policies.
9. **Every run can be resumed.** All run state lives in the run store (`RunRecord`, and `SpecRelease` for a released spec), so `down` and `up`, or a crash, lose nothing. New state belongs in these records, not in memory.
10. **Explicit budgets.** Parallel runs, parallel reviews of a run, run timeout, the wait for CI on a draft, repair rounds, review rounds, follow-up rounds, waits for usage limits, branch updates before a merge, rounds for conflicts, tries of a merge, steps at the same time and the time of one step, circuit breaker. New loops need a limit.
11. **The project's settings live in the project.** `factory.yaml` is read from the base branch on the remote, never from an agent's branch. Keys that say where files live or where a token is sent belong to the machine config only (`ProjectFile.MachineOnly`). Nothing in the setup may work only on a laptop or only on a server.

## Architecture

```text
src/SpecSmelter.Core/
  Configuration/   FactoryConfig (YAML model, defaults), ConfigLoader (load, merge, validate), ProjectFile (factory.yaml),
                   RemoteUrl, AppPaths (per-OS folders)
  Domain/          FactoryState, StateMachine (allowed transitions), RunRecord, pull request details, result files of agents
  Engine/          FactoryEngine (poll, intake, claim, run, gate, hand over, review, publish); its partial files:
                   .Specs (releasing a spec, starting its tickets), .Approval (the second switch), .Agents (turns, stopping, usage limits), .Checks (CI on the draft), .Reviews (a round of reviews), .PullRequests (follow-ups, merge by people),
                   .AutoMerge, .Projects (changed settings, added and removed projects, labels), .Rounds (what happens at the same time, and the locks), .Log (`Record` and `Announce`: what the dashboard shows is also in the log). AutoMergeRules (the decision, pure), IntakeCheck,
                   DiffScope, Briefs (agent prompts), ScriptGate, FactoryMetrics, ProjectContext
  Setup/           what `specsmelter init` and `specsmelter add` find and write: GateDetector, SetupFiles, MissingClones;
                   Demo, the texts and issues of `specsmelter demo`
  Trackers/        ITracker + IGitHost; GitHub (REST + GraphQL, optional Projects board mirror), Azure Boards and Azure Repos (REST)
  Runners/         IRunner; T3CodeRunner (t3 CLI), HeadlessRunner (agent CLIs directly)
  Infrastructure/  ProcessRunner (no shell), Git, credentials, EventBus (dashboard stream)
  Storage/         RunStore (SQLite: runs, run events, spec releases, settings)
  Checks/          PrerequisiteChecker (`specsmelter check`)
src/SpecSmelter.Cli/
  Commands/        Spectre.Console.Cli commands (up, down, status, check, ...)
  Daemon/          DaemonHost (ASP.NET Core minimal host), Api (HTTP + SSE), launcher, daemon.json
  Web/             dashboard: index.html, app.css, app.js (embedded resources, no CDN, no build step).
                   Factory view, loaded on first use: factory.js (which run stands where, motion, camera),
                   factory-parts.js (colours, floor plan, machines, figures), factory-gl.js (WebGL 2 renderer)
tests/SpecSmelter.Tests/
  FactoryEngineTests*.cs drive the real engine with fakes (Fakes.cs); CoreTests*.cs cover the pure parts,
  the adapters with recorded answers, and Git with real repositories.
deploy/            systemd unit for a server
docker/            test environment: this working tree with T3 Code and Claude Code in a container
```

The engine talks to the outside world only through interfaces (`ITracker`, `IGitHost`, `IRunner`, `IScriptGate`, `IGit`, `TimeProvider`). Keep it that way: it is what makes the engine testable without network, git or agents.

## Working on the code

- .NET 10, C# with nullable reference types, file-scoped namespaces, warnings are errors, .NET analyzers on. Central package versions in `Directory.Packages.props`.
- Build, test and format before you finish:

  ```bash
  dotnet build SpecSmelter.slnx
  dotnet test --solution SpecSmelter.slnx
  dotnet format SpecSmelter.slnx --verify-no-changes
  for f in src/SpecSmelter.Cli/Web/*.js; do node --check "$f" || break; done
  ```

- Every behaviour change in the engine gets a test in `FactoryEngineTests` that drives the engine through ticks. Pure helpers (parsing, mapping, validation) get unit tests in `CoreTests`.
- A round (`TickAsync`) takes one step with every run, all at the same time, and waits for all of them. Keep it that way: no work that goes on after its round, and no second step for a run. What runs share needs one of the locks in `FactoryEngine.Rounds.cs`, taken in the order that is written there: the merges of a project before its clone, never the same one twice. Git commands that write to the clone go through `FetchAsync`, `StartAgentAsync` and `RemoveAgentAsync`. A run slot is taken with `TryReserveSlot`, never by looking at the free ones. `ChaosTests` runs the engine with slow, failing and interrupted steps; a new shared thing belongs there too.
- External processes go through `IProcessRunner` with an argument list, never through a shell, except the gate commands, which are the project's own shell lines by design.
- The dashboard uses plain DOM APIs. Never assign tracker text with `innerHTML`; use `textContent` (the `el()` helper does). No external scripts, fonts or styles: the Content Security Policy allows only the page's own files.
- The factory view shows the data that the dashboard already has; it asks for nothing itself. Where a ticket stands must follow from the state and phase of its run. A new state or phase needs a place there too (`placeOf` and `levelOf` in `factory.js`).
- The HTTP API reads are open on the bound interface; every action needs the control token. Keep new actions behind the token filter. The one exception is `/t3`, which signs a browser in to T3 Code: the maintainer wants it to work with one click until the dashboard has a login of its own. Links to T3 Code always go through it, never to T3's hosted app.
- Secrets never go into logs, run records, comments, briefs, `check` output, command lines, or the environment of agents and gates (`CredentialOptions.SecretVariables`).
- Versions come from git tags through MinVer. Do not set version numbers in project files.

## Writing

- Code, comments, docs, commit messages and pull requests are in English.
- Write plainly: say what happens and why, in short sentences. No marketing words.
- Comments on tickets are addressed to people who did not watch the run: say what happened, what is needed, and what they should do next.

## Releases

Push a tag `vX.Y.Z` (or `vX.Y.Z-suffix` for a pre-release). The release workflow tests, builds single-file binaries for Linux, macOS and Windows, all on a Linux runner, packs the .NET tool and creates the GitHub release with checksums.
