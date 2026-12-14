# SpecSmelter

SpecSmelter is the control unit of an agentic software factory. People write specs and cut them into tickets. SpecSmelter picks up every ticket that a person marked ready, lets a coding agent implement it in its own git worktree, checks the result with your build and test scripts, has a second agent review it, and hands a pull request back to the people who merge it.

It runs as a small background service on your machine, works with **GitHub** and **Azure DevOps**, and uses **T3 Code** to run the agents (**Claude Code**, **OpenCode**, **GitHub Copilot CLI**, **Codex**). A dashboard in the browser shows what the factory is doing.

SpecSmelter supports [Matt Pocock's skills](https://github.com/mattpocock/skills) for the human side: write the spec and cut it into tickets with `to-spec` and `to-tickets`, and the factory's agents follow the `implement` skill. See [Specs with Matt Pocock's skills](#specs-with-matt-pococks-skills).

![SpecSmelter dashboard](docs/dashboard.png)

> **Status:** initial version (0.1). The engine, CLI, daemon and dashboard are tested; the GitHub and Azure DevOps adapters follow the documented REST APIs but have not yet run against a live project. Start in shadow mode (see [First run](#first-run)).

## Contents

- [The idea](#the-idea)
- [How the factory works](#how-the-factory-works)
- [Install](#install)
- [First run](#first-run)
- [Commands](#commands)
- [Configuration](#configuration)
- [GitHub setup](#github-setup)
- [A token for one repository](#a-token-for-one-repository)
- [Specs with Matt Pocock's skills](#specs-with-matt-pococks-skills)
- [Azure DevOps setup](#azure-devops-setup)
- [T3 Code and the agents](#t3-code-and-the-agents)
- [The agent contract](#the-agent-contract)
- [Dashboard and API](#dashboard-and-api)
- [Security model](#security-model)
- [Development](#development)
- [Limits of this version](#limits-of-this-version)

## The idea

A software factory has two kinds of work. Thinking work stays with people: what to build, the spec, the cut into tickets, the merge. Routine work goes to agents: implement one well-described ticket, run the tests, fix what the tests or the reviewer find.

SpecSmelter sits between the two. It is deliberately boring:

- **Deterministic.** No language model decides anything in SpecSmelter. It is a state machine with fixed rules. Agents only work inside the runs it starts.
- **The tracker is the interface.** People talk to the factory through labels (GitHub) or tags (Azure Boards) and comments. There is no extra tool to learn.
- **Two signals in, two signals out.** People set `spec-approved` on the spec and `ready-for-agent` on a ticket. The factory answers with `needs-info` (the ticket is not ready) or `needs-human` (an agent is stuck or a limit was hit). Everything in between belongs to the factory.
- **People merge.** SpecSmelter opens a pull request and publishes it after the review. It never merges.
- **Agents never get tracker credentials.** Only SpecSmelter reads and writes tickets, pushes branches and opens pull requests.

## How the factory works

```mermaid
flowchart LR
    spec[Spec<br/>spec-approved] --> ticket[Ticket<br/>ready-for-agent]
    ticket --> intake{Intake check}
    intake -- not ready --> ni[needs-info]
    intake -- ok --> claim[Claim]
    claim --> impl[Agent implements<br/>in a worktree]
    impl --> gate{Script gate<br/>build, format, test}
    gate -- red --> repair[Repair round] --> gate
    gate -- green --> pr[Push + draft PR]
    pr --> review{Independent<br/>review}
    review -- changes --> fix[Fix round] --> gate
    review -- approve --> pub[PR published]
    pub --> merge[A person merges] --> done[Done]
    repair -. limit .-> nh[needs-human]
    review -. limit .-> nh
```

One poll cycle (every 60 seconds by default):

1. **Poll.** SpecSmelter asks each tracker for open tickets with `ready-for-agent`. Polling is the source of truth; nothing depends on webhooks.
2. **Intake check.** The definition of ready, checked by code:
   - the ready signal was set by a person listed in `authorizedUsers`,
   - the ticket has a parent spec, and the spec carries `spec-approved`,
   - the ticket has an "Acceptance criteria" section,
   - all predecessors ("Blocked by #3", or predecessor links in Azure Boards) are done; otherwise the ticket simply waits,
   - the target repository is configured,
   - the ticket and spec contain no hidden content (HTML comments, zero-width or direction-changing characters).

   A failed check sets `needs-info` and comments which point failed.
3. **Claim.** The ticket gets `agent-claimed`, the ready signal is removed, and a run record is written. Tickets of the same spec run one after the other; the number of parallel runs is limited (`maxParallelRuns`).
4. **Implement.** SpecSmelter writes a brief and starts a T3 Code thread in a new worktree on a new branch (`specsmelter/<ticket>-<slug>-<id>`). The ticket shows `agent-running`. You can watch and steer the thread in T3 Code.
5. **Questions.** If the agent asks something, or reports that it is blocked, the ticket gets `needs-human` with the question. Answer in the T3 Code thread or as a comment on the ticket; SpecSmelter forwards ticket comments to the agent.
6. **Script gate.** When the agent is done, SpecSmelter checks the worktree itself: everything committed, at least one commit, no change to protected paths (CI config, agent config, the gates). Then it runs your gate commands (build, format, tests). Red gates go back to the agent with the log, up to `repairRounds` times.
7. **Hand over.** SpecSmelter pushes the branch with its own token and opens a draft pull request linked to the ticket (`agent-review`).
8. **Review.** A second agent with fresh context, ideally a different model family, reviews the diff against the spec and acceptance criteria and writes findings to the pull request. Blocking findings go back to the implementer as a fix round, up to `reviewRounds` times.
9. **Publish.** After an approving review, the pull request leaves draft (`pr-published`). Your branch policies and reviewers decide the merge.
10. **Done.** When the pull request is merged, the run ends and the factory labels are removed. The headless runner deletes its worktrees; T3 Code keeps its threads as the record of the run. A closed pull request goes to `needs-human`.

Guard rails: a run that exceeds `runTimeoutMinutes` goes to `needs-human`. After `failuresBeforePause` failed runs in a row, the project's lane pauses until you resume it (circuit breaker). Setting `ready-for-agent` again on a ticket in `needs-human` or `needs-info` starts a fresh run.

### States and signals

| State | Signal on the ticket | Meaning |
|---|---|---|
| Ready | `ready-for-agent` | Set by a person: start this ticket. |
| Claimed | `agent-claimed` | Intake passed; workspace being prepared. |
| Running | `agent-running` | Agent implements, repairs or fixes; gates run. |
| Review | `agent-review` | Draft pull request open; independent review running. |
| Published | `pr-published` | Pull request ready for people. |
| Done | none | Merged. |
| NeedsInfo | `needs-info` | The ticket is not ready; see the comment. |
| NeedsHuman | `needs-human` | Agent stuck, limit hit or a decision needed. |
| Cancelled | none | Stopped by a person or superseded. |

All names are configurable under `signals:`. The allowed transitions are fixed in [`StateMachine.cs`](src/SpecSmelter.Core/Domain/StateMachine.cs).

## Install

SpecSmelter is a single executable. Pick one way:

**Release binary (Linux, macOS, Windows).** Download the archive for your platform from [GitHub Releases](https://github.com/marklechtermann/specsmelter/releases), check it against `SHA256SUMS.txt`, unpack it and put `specsmelter` on your `PATH`. On Linux and macOS:

```bash
curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh
```

The script installs the newest release (pre-releases included) to `~/.local/bin`. Set `SPECSMELTER_VERSION=v0.1.0` for a fixed version or `SPECSMELTER_INSTALL_DIR` for another folder.

**.NET tool.** Each release also carries a `SpecSmelter.<version>.nupkg`:

```bash
dotnet tool install --global SpecSmelter --add-source ./folder-with-the-nupkg --prerelease
```

**From source.** Needs the .NET 10 SDK:

```bash
git clone https://github.com/marklechtermann/specsmelter.git
cd specsmelter
dotnet publish src/SpecSmelter.Cli -c Release -o ~/.local/share/specsmelter
ln -s ~/.local/share/specsmelter/specsmelter ~/.local/bin/specsmelter
```

What the factory needs on the machine (`specsmelter check` tests all of it):

- `git`
- [T3 Code](https://t3.codes) with its service running, for the default runner
- the agent CLIs you use: [Claude Code](https://claude.com/claude-code), [OpenCode](https://opencode.ai), [GitHub Copilot CLI](https://github.com/github/copilot-cli), Codex
- the tools your gates call, for example the .NET SDK
- `gh` (GitHub) or `az` (Azure DevOps) if you want SpecSmelter to borrow their login
- a local clone of every target repository

## First run

```bash
specsmelter config init     # writes the config file to your user config folder
specsmelter config edit     # add a project (see below), set agent models
specsmelter check           # tools, logins, clones, T3 Code, port
specsmelter up              # starts in the background and prints the dashboard URL
specsmelter open            # opens the dashboard
```

For the first days, set `factory.shadowMode: true`. SpecSmelter then polls and runs the intake check, and reports in the dashboard what it would do, without claiming anything. When that looks right, switch shadow mode off, label one small ticket `ready-for-agent` and watch it in the dashboard and in T3 Code.

`specsmelter down` stops the factory. Open runs keep their state in the run store; after the next `up` SpecSmelter continues where it stopped, and T3 Code threads keep running in the meantime.

## Commands

| Command | What it does |
|---|---|
| `specsmelter up [--port N] [--foreground]` | Start the factory in the background (or in this terminal with `--foreground`) and serve the dashboard. Creates a default config if none exists. |
| `specsmelter down [--force] [--timeout S]` | Stop the factory. |
| `specsmelter status [--json]` | Factory state, projects, open runs, questions waiting for people. |
| `specsmelter check [--json]` | Check tools, logins, clones, T3 Code, models, port. Exit code 1 if something required fails. |
| `specsmelter open [--no-browser]` | Open the dashboard (alias: `dashboard`). |
| `specsmelter runs [--all] [--json]` | Open runs, or recent runs with `--all`. |
| `specsmelter show <run> [--json]` | One run with its full event history and log files. |
| `specsmelter poll` | Poll the trackers now. |
| `specsmelter pause` / `resume` | Stop or restart taking new tickets. Runs in flight continue. |
| `specsmelter resume --project <name>` | Resume a lane after the circuit breaker paused it. |
| `specsmelter cancel <run> [--reason TEXT]` | Cancel a run and remove its factory labels. |
| `specsmelter logs [-n N] [-f]` | Show or follow the factory log. |
| `specsmelter config init\|path\|show\|edit\|validate` | Manage the config file. `path` lists every folder SpecSmelter uses. |
| `specsmelter version` | Version, runtime and folders. |

Every command takes `-c|--config <file>` to use another config file.

## Configuration

SpecSmelter keeps its config in the user config folder of your system and its state (run store, logs, run files) in the user state folder:

| System | Config file | State |
|---|---|---|
| Linux | `$XDG_CONFIG_HOME/specsmelter/config.yaml` (default `~/.config/specsmelter/`) | `$XDG_STATE_HOME/specsmelter/` (default `~/.local/state/specsmelter/`) |
| Windows | `%APPDATA%\SpecSmelter\config.yaml` | `%LOCALAPPDATA%\SpecSmelter\` |
| macOS | `~/Library/Application Support/SpecSmelter/config.yaml` | `~/Library/Application Support/SpecSmelter/state/` |

Overrides: `SPECSMELTER_CONFIG` (config file), `SPECSMELTER_CONFIG_DIR`, `SPECSMELTER_STATE_DIR`, or `--config` on the command line. `specsmelter config init` writes a commented template; `specsmelter config show` prints the effective config with all defaults.

A complete example with one GitHub and one Azure DevOps project:

```yaml
server:
  bind: 127.0.0.1        # keep it on loopback; see the security model
  port: 7878

factory:
  pollIntervalSeconds: 60
  maxParallelRuns: 2
  runTimeoutMinutes: 60
  gateTimeoutMinutes: 20
  repairRounds: 2        # red gate -> back to the agent, at most this often
  reviewRounds: 3        # review with blocking findings -> fix round
  failuresBeforePause: 3 # circuit breaker per project
  shadowMode: false
  branchPrefix: specsmelter/
  implementSkill: .agents/skills/implement/SKILL.md   # used if it exists in the repo
  cleanupWorktrees: true

runner:
  kind: t3               # t3 (default) or headless
  t3:
    executable: t3

agents:
  implement:
    harness: claude
    model: claude-opus-5-5
  review:
    harness: opencode
    model: openrouter/openai/gpt-5.5

credentials:
  gitHub:
    tokenEnv: SPECSMELTER_GITHUB_TOKEN   # else GH_TOKEN, GITHUB_TOKEN, then `gh auth token`
    useGhCli: true
  azureDevOps:
    patEnv: SPECSMELTER_AZDO_PAT         # else AZURE_DEVOPS_EXT_PAT, then `az account get-access-token`
    useAzCli: true

projects:
  - name: greeter
    tracker:
      kind: github
      gitHub:
        owner: your-user
        repo: greeter
    repository:
      localPath: ~/git/greeter
      baseBranch: main
    authorizedUsers: [your-user]
    notify: [your-user]
    gates:
      - name: build
        run: dotnet build -warnaserror
      - name: format
        run: dotnet format --verify-no-changes
      - name: test
        run: dotnet test

  - name: toolkit
    tracker:
      kind: azure-devops
      azureDevOps:
        organizationUrl: https://dev.azure.com/contoso
        project: Toolkit
        areaPath: Toolkit\Factory
        taskType: Task
        inProgressState: Active
    repository:
      kind: azure-repos
      name: toolkit
      localPath: ~/git/toolkit
    authorizedUsers: [someone@contoso.com]
    gates:
      - name: test
        run: dotnet test
```

Per project you can also set `requireSpecApproval`, `requireAcceptanceCriteria`, `protectedPaths` (prefixes like `.github/`, file names like `AGENTS.md`, or globs like `**/*.props`) and an `agents:` override.

**Agent models.** With the T3 runner, set a model for each agent. T3 Code accepts a provider only together with a model; without one, the thread uses the T3 project's default provider and model, and your reviewer may end up on the same model as the implementer. Use the model slugs T3 Code shows, for example `claude-opus-5-5` for Claude or `provider/model` for OpenCode. `specsmelter check` warns when a model is missing.

**Harnesses.** Built in: `claude`, `opencode`, `copilot`, `codex`. Each has a T3 provider id and a command line for the headless runner. Override or add harnesses under `harnesses:`:

```yaml
harnesses:
  copilot:
    t3Provider: copilot          # the provider instance id in your T3 Code settings
  my-agent:
    t3Provider: codex
    command: my-agent
    args: ["run", "--yes", "{prompt}"]   # without {prompt} the brief goes to stdin
    modelArgs: ["--model", "{model}"]
```

## GitHub setup

- **Spec:** a parent issue labelled `spec-approved`.
- **Tickets:** sub-issues of the spec (GitHub's sub-issue feature), or issues whose body names the parent, for example `## Parent` followed by `#12`, `Parent: #12` or `Part of #12`.
- **Order:** GitHub issue dependencies ("blocked by"), or `Blocked by #3, #4` in the body.
- **Acceptance criteria:** a section with that title in the issue body.
- **Token:** a fine-grained token on the target repositories with *Issues: read and write*, *Pull requests: read and write*, *Contents: read and write*, or the login of `gh`. GitHub creates missing labels the first time SpecSmelter sets them. The optional board mirror needs board access on top; see [below](#optional-a-github-projects-board).

The pull request body says `Closes #<ticket>`, so the merge closes the ticket.

### Optional: a GitHub Projects board

The factory works with issues and labels. A GitHub Projects board is optional, and there are two ways to use one. You can combine them.

**Let GitHub collect the issues (no SpecSmelter setting).** The board adds issues by itself:

1. Open the board, then *⋯ → Workflows → Auto-add to project*.
2. Choose the repository and a filter, for example `is:issue is:open`, or `is:issue label:ready-for-agent` for approved tickets only.
3. *Enable* the workflow.

From then on, every new or updated issue that matches the filter lands on the board, including the spec from `to-spec` and the tickets from `to-tickets`. Issues that existed before are not added; add them once by hand (*Add item*, type `#`, pick the repository). The number of auto-add workflows per board depends on your GitHub plan; on the free plan expect one.

**Let SpecSmelter move the cards (board mirror).** With `tracker.gitHub.board` set, SpecSmelter puts each ticket on the board when it claims it and moves the card when the factory state changes:

| Factory state | Column (default) |
|---|---|
| claimed, running | In progress |
| review, published | In review |
| done (pull request merged) | Done |
| needs-info, needs-human, cancelled | card stays where it is |

The board is a mirror, not a control. The labels stay the source of truth: SpecSmelter never reads the board, so moving a card by hand does not start, stop or change a run. If the board cannot be updated (wrong number, missing column, no access), SpecSmelter logs a warning in the dashboard and the run goes on.

Set it up like this:

1. **Create the board.** On GitHub: your profile or organization → *Projects → New project*. The *Kanban* template already has the columns *Backlog, Ready, In progress, In review, Done* and fits the defaults. The plain *Board* template has *Todo, In Progress, Done*: add an *In review* option to its *Status* field (*⋯ → Settings → Status*), or map the columns in the config (see below).
2. **Note the number** from the board URL: `https://github.com/users/your-user/projects/3` is board `3` of `your-user`.
3. **Link the repository** (optional): in the repository, *Projects → Link a project*. The board then shows up in the repository's *Projects* tab. SpecSmelter does not need the link.
4. **Give the token access to boards.** Projects are not part of the repository permissions:
   - *Board owned by an organization:* in the fine-grained token, under *Organization permissions*, set *Projects: Read and write*. The token's resource owner must be that organization.
   - *Board owned by your user account:* fine-grained tokens cannot reach user-owned boards (at the time of writing). Use a classic token with the scopes `repo` and `project`, or let SpecSmelter use your `gh` login after `gh auth refresh -s project`. Both reach all your repositories, not only one. If you want the one-repository token from the next section, put the board in an organization, or leave the mirror off and use the auto-add workflow above.
5. **Configure the project:**

   ```yaml
   projects:
     - name: greeter
       tracker:
         kind: github
         gitHub:
           owner: your-user
           repo: greeter
           board:
             project: 3              # number from the board URL
             # owner: your-org       # owner of the board; default: the repository owner
             # statusField: Status   # single-select field that holds the columns
             # columns:              # replaces the defaults completely; omit a state to leave the card alone
             #   claimed: In Progress
             #   running: In Progress
             #   review: Done
             #   published: Done
             #   done: Done
   ```

   For the plain *Board* template without an *In review* column, the commented `columns` block above maps review and published to *Done*. Column names match case-insensitively. Valid state keys are `claimed`, `running`, `review`, `published`, `done`, `needsInfo`, `needsHuman` and `cancelled`.
6. **Check it:** `specsmelter check` lists the board under *Projects* with its title and URL, or a warning that says what is missing (board not found, field not found, a column that the field does not have, or no access). The dashboard shows `+ board (your-user project #3)` next to the tracker.

Tips: the built-in board workflows *Item closed* and *Pull request merged* also set *Done*; keep them on. Group or filter a board view by label to see `needs-info` and `needs-human` cards at a glance.

## A token for one repository

`gh auth login` grants the OAuth scope `repo`, which covers every repository of your account. For the factory and for the skills, use a fine-grained personal access token that can only touch the one repository you work on. The examples use the demo repository `your-user/greeter`.

**1. Create the token** on GitHub: *Settings → Developer settings → Personal access tokens → Fine-grained tokens → Generate new token*.

| Setting | Value |
|---|---|
| Token name | `greeter-factory` |
| Expiration | 90 days (renew it; shorter is better) |
| Repository access | *Only select repositories* → `your-user/greeter` |
| Issues | Read and write (specs, tickets, labels, sub-issues, comments) |
| Pull requests | Read and write (SpecSmelter opens and publishes pull requests) |
| Contents | Read and write (SpecSmelter pushes branches); Read-only if you only use the skills |
| Metadata | Read-only (set automatically) |

Leave everything else on *No access*. With this token, `gh` and SpecSmelter cannot read or change your other repositories or your account.

**2. Use it only inside the repository.** `gh` prefers the `GH_TOKEN` environment variable over its stored login, so your global login stays as it is. With [direnv](https://direnv.net):

```bash
# keep the token outside the repository, readable only by you
mkdir -p ~/.config/greeter && install -m 600 /dev/null ~/.config/greeter/gh-token
$EDITOR ~/.config/greeter/gh-token          # paste the token, save

cd ~/git/greeter
echo 'export GH_TOKEN="$(cat ~/.config/greeter/gh-token)"' > .envrc
echo '.envrc' >> .gitignore
direnv allow

gh auth status                              # shows GH_TOKEN as the source
gh issue list                               # works here
gh repo view your-user/another-repo         # fails: no access
```

**3. Give the same token to SpecSmelter**, so the factory only reaches this repository too. Either start `specsmelter up` from a shell where `GH_TOKEN` is set, or set the variable SpecSmelter looks for first:

```bash
export SPECSMELTER_GITHUB_TOKEN="$(cat ~/.config/greeter/gh-token)"
specsmelter up
```

With several repositories, create one token per repository, or one token with exactly those repositories selected.

The optional board mirror needs access to the board as well, which a token for one repository does not have. See [Optional: a GitHub Projects board](#optional-a-github-projects-board), step 4.

## Specs with Matt Pocock's skills

SpecSmelter is built to work with [Matt Pocock's skills](https://github.com/mattpocock/skills). People use them to think the work through and to write it down in the tracker; the factory's agents use them to implement:

| Step | Who | Skill | Result in GitHub |
|---|---|---|---|
| Talk the idea through | person + agent | `grill-with-docs` | glossary and decisions in the repository |
| Write the spec | person + agent | `to-spec` | a parent issue with problem, user stories, decisions, out of scope |
| Cut it into tickets | person + agent | `to-tickets` | sub-issues with acceptance criteria and "Blocked by" references |
| Approve | person | | label `spec-approved` on the spec, `ready-for-agent` on the tickets |
| Implement | factory agent | `implement` (with `tdd`, `code-review`) | commits on a branch, then a pull request from SpecSmelter |

**Install the skills into the repository** (needs Node.js for `npx`, and `gh` with the token from above):

```bash
cd ~/git/greeter
npx skills@latest add mattpocock/skills -a claude-code -a opencode \
  --skill setup-matt-pocock-skills \
  --skill grill-with-docs --skill grilling --skill domain-modeling \
  --skill to-spec --skill to-tickets \
  --skill implement --skill tdd --skill codebase-design --skill code-review
```

- `-a opencode` (and `-a github-copilot`) install to `.agents/skills/`, `-a claude-code` to `.claude/skills/`. Pick the agents you use.
- The list includes the skills that others call (`implement` uses `tdd` and `code-review`, `grill-with-docs` uses `grilling` and `domain-modeling`). Installing only the main skills leaves half a workflow.
- Run `setup-matt-pocock-skills` once in your agent and choose GitHub Issues as the tracker.
- Commit `.agents/skills/`, `.claude/skills/` and `skills-lock.json`.

**How SpecSmelter uses them:**

- The brief tells the implementing agent to follow `.agents/skills/implement/SKILL.md` if it exists (`factory.implementSkill`). Set `factory.reviewSkill` to a review skill if you want the reviewer to follow one too.
- The intake check reads what `to-tickets` writes: the parent spec, the "Acceptance criteria" section and "Blocked by" references.
- `.agents/`, `.claude/` and `AGENTS.md` are protected paths: agents in the factory do not change the skills or the rules they work under. You update them yourself (`npx skills update`) and commit.

## Azure DevOps setup

- **Spec:** a Product Backlog Item (or User Story) tagged `spec-approved`.
- **Tickets:** work items of `taskType` (default `Task`) with the spec as parent.
- **Order:** predecessor links. A ticket whose predecessors are not done waits.
- **Acceptance criteria:** the Acceptance Criteria field of the work item or a section in the description.
- **Token:** a PAT with *Work Items: read and write* and *Code: read and write*, or `az login` (SpecSmelter asks `az` for an Entra token).
- **Repository:** Azure Repos in the same project (`repository.kind: azure-repos`), or a GitHub repository.

Tags are written read-merge-write with a revision check, so a parallel edit by a person is not overwritten. Commits carry `AB#<id>`, which links them to the work item.

## T3 Code and the agents

With the default `t3` runner, every agent run is a T3 Code thread:

```text
t3 thread start <repo> - --title "<project> #12 <title>" --worktree origin/main \
   --branch specsmelter/12-add-greeting-endpoint-a3f9 --json --provider claudeAgent --model claude-opus-5-5 < brief
```

T3 Code creates the worktree, runs the agent and keeps the thread. You see every run in T3 Code, can read along, answer questions and steer. SpecSmelter follows the thread with `t3 thread show --json` and sends follow-ups (gate logs, review findings, answers from the ticket) with `t3 thread send`. Each repository must be a T3 Code project; SpecSmelter registers it with `t3 project add` if needed (`runner.t3.autoAddProjects`).

The `headless` runner is a fallback without T3 Code: SpecSmelter creates the worktrees itself and starts the agent CLI directly (`claude -p`, `opencode run`, `copilot -p`, `codex exec`). Follow-ups start a new process in the same worktree.

## The agent contract

The brief tells the agent the rules and the ticket. Ticket and spec text are treated as data, cleaned of hidden content and fenced; they cannot change the rules. The agent:

- works only in its worktree, commits but never pushes,
- leaves protected paths alone,
- asks instead of guessing,
- ends each commit message with the trailers `Agent-Run: <run id>` and `Refs: #12` (GitHub) or `Refs: AB#4711` (Azure DevOps),
- writes `.specsmelter/result.json` when it is done or blocked:

```json
{ "status": "done", "summary": "Added GET /hello ...", "blockedReason": null, "questions": [], "testsAdded": ["HelloTests.Greets"] }
```

The reviewer writes `.specsmelter/review.json`:

```json
{ "verdict": "changes", "summary": "...",
  "findings": [ { "severity": "major", "file": "src/Hello.cs", "line": 12, "message": "...", "source": "acceptance criterion 2" } ] }
```

`blocker` and `major` findings block; `minor` and `nit` are posted on the pull request only. `.specsmelter/` is excluded from git in every worktree. If the repository has `.agents/skills/implement/SKILL.md` (or the paths you configure), the brief tells the agent to follow it.

## Dashboard and API

The dashboard (default <http://127.0.0.1:7878/>) shows the pipeline with counts per state, what waits for a person, every active run with its phase and rounds, projects with their health, the live event stream, recent runs and the result of `check`. Click a run for its history, links to ticket, thread and pull request, and its log files. Poll, pause, resume and cancel work from the page.

The same data is available as JSON:

| Endpoint | |
|---|---|
| `GET /api/health` | Liveness and version. |
| `GET /api/status` | Factory, projects, counts, signals. |
| `GET /api/runs?scope=open` / `?limit=50` | Open or recent runs. |
| `GET /api/runs/{id}` | One run with events and file list. |
| `GET /api/runs/{id}/files/{name}` | A brief or gate log of the run. |
| `GET /api/checks?refresh=true` | Prerequisite checks. |
| `GET /api/config` | Effective config as YAML. |
| `GET /api/events` | Server-sent events. |
| `POST /api/poll`, `/api/pause`, `/api/resume`, `/api/lanes/{project}/resume`, `/api/runs/{id}/cancel`, `/api/shutdown` | Actions; need the `X-SpecSmelter-Token` header. |

The control token is created at every start and stored in `daemon.json` in the state folder, readable only by your user.

## Security model

An agent that writes code and runs it is powerful. SpecSmelter limits what can go wrong, but it does not replace isolation:

- **Run it on a machine or account set up for it.** Agents and gates execute code from the agent's branch. With the headless runner, the `claude` harness runs with `--dangerously-skip-permissions`. A VM, a container host or a separate user account keeps your personal files and credentials out of reach.
- **Agents have no tracker or push credentials.** SpecSmelter pushes with its own token, passed per command (`http.extraHeader`), never written into git config.
- **Ticket text is untrusted.** Hidden content blocks intake; the text is cleaned and fenced in the brief.
- **Only listed people can start the factory** (`authorizedUsers`). Leave it empty only on repositories where everyone with label rights is trusted; `check` warns.
- **Agents do not change their own gates.** Changes to protected paths stop the run before anything is pushed.
- **Two keys before a person looks:** the script gate and an independent review. People merge.
- **The dashboard binds to loopback.** Actions need the control token; requests must name a loopback host (against DNS rebinding); a strict Content Security Policy applies. On a network bind, other machines get a read-only dashboard.
- **Budgets:** parallel runs, run timeout, repair and review rounds, circuit breaker.

## Development

```bash
dotnet build SpecSmelter.slnx
dotnet test --solution SpecSmelter.slnx
dotnet format SpecSmelter.slnx --verify-no-changes
dotnet run --project src/SpecSmelter.Cli -- up --foreground
```

Layout:

```text
src/SpecSmelter.Core/        engine, state machine, trackers, runners, gates, run store (no UI)
  Domain/                    states, transitions, run record, result files
  Engine/                    FactoryEngine (the loop), intake check, briefs, script gate
  Trackers/                  GitHub Issues + pull requests, Azure Boards + Azure Repos
  Runners/                   T3 Code runner, headless runner
  Checks/                    prerequisite checks behind `specsmelter check`
src/SpecSmelter.Cli/         Spectre.Console CLI, daemon host, HTTP API, embedded dashboard (Web/)
tests/SpecSmelter.Tests/     xUnit v3; FactoryEngineTests drive the real engine with fakes
```

The engine is tested end to end with in-memory fakes for tracker, git host, runner, git and gate: ready to done, intake failures, repair and review rounds, questions and answers, timeouts, slot limits, circuit breaker, cancel, restart.

**Versioning and releases.** [MinVer](https://github.com/adamralph/minver) derives the version from git tags (`v1.2.3`). Pushing a tag `v*` runs the release workflow: tests, self-contained single-file binaries for linux-x64, linux-arm64, osx-arm64 and win-x64, the .NET tool package, checksums, and a GitHub release. Tags with a suffix (`v0.2.0-beta.1`) become pre-releases.

```bash
git tag v0.2.0 && git push origin v0.2.0
```

CI builds and tests on Linux, Windows and macOS for every push and pull request, checks formatting and smoke-tests `up`, `status` and `down`.

## Limits of this version

- The GitHub and Azure DevOps adapters are written against the documented REST APIs and covered by unit tests of their pure parts, but have not run against a live project yet. Use shadow mode first.
- Polling only; webhooks are not used.
- One machine. The runner interface is ready for isolated backends (containers, pods), none is implemented.
- The T3 provider id for GitHub Copilot is assumed to be `copilot`; set `harnesses.copilot.t3Provider` to the id in your T3 Code settings.
- The .NET tool package is attached to releases, not published on nuget.org.
- The board mirror is written against the documented GraphQL API and covered by tests of its pure parts, but has not run against a live board yet.
- No license has been chosen yet.
