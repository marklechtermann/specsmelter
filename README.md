# SpecSmelter

SpecSmelter is the control unit of an agentic software factory. People write specs and cut them into tickets. SpecSmelter picks up every ticket that a person marked ready, lets a coding agent implement it in its own git worktree, checks the result with your build and test scripts, has a second agent review it, and hands over a pull request. People merge it, or allow SpecSmelter to merge small changes that pass fixed rules.

It runs as a small background service, on your own machine or on a server, with the same setup. It works with **GitHub** and **Azure DevOps**, and uses **T3 Code** to run the agents (**Claude Code**, **OpenCode**, **GitHub Copilot CLI**, **Codex**). A dashboard in the browser shows what the factory is doing.

SpecSmelter supports [Matt Pocock's skills](https://github.com/mattpocock/skills) for the human side: write the spec and cut it into tickets with `to-spec` and `to-tickets`, and the factory's agents follow the `implement` skill. See [Specs with Matt Pocock's skills](#specs-with-matt-pococks-skills).

![SpecSmelter dashboard](docs/dashboard.png)

> **Status:** initial version (0.1). The engine, CLI, daemon and dashboard are tested; the GitHub and Azure DevOps adapters follow the documented REST APIs but have not yet run against a live project. Start with one small repository.

## Contents

- [Quick start](#quick-start)
- [From your machine to a server](#from-your-machine-to-a-server)
- [The idea](#the-idea)
- [How the factory works](#how-the-factory-works)
- [After the pull request is published](#after-the-pull-request-is-published)
- [Automatic merging](#automatic-merging)
- [Install](#install)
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

## Quick start

You need `git`, one agent CLI (for example [Claude Code](https://claude.com/claude-code)) that is logged in, and a repository on GitHub or Azure DevOps.

```bash
# 1. Install SpecSmelter (Linux and macOS; see Install for Windows and other ways)
curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh

# 2. Log in to the tracker, if you are not (Azure DevOps: az login)
gh auth login

# 3. Set up your repository
cd ~/git/shop
specsmelter init

# 4. Read factory.yaml, then commit and push it
git add factory.yaml && git commit -m "Add SpecSmelter settings" && git push

# 5. Check and start
specsmelter check
specsmelter up
```

`specsmelter up` prints the address of the dashboard. Now give the factory its first ticket:

1. Create an issue for the spec: what should be built and why. Label it `spec-approved`.
2. Create a sub-issue with one small task and a section "Acceptance criteria". Label it `ready-for-agent`.
3. Watch it in the dashboard. After a few minutes there is a reviewed pull request, or a question on the ticket.

### What `init` does

`specsmelter init` asks for almost nothing, because the repository already has the answers. You can run it again at any time; it keeps what is there.

| It | How |
|---|---|
| finds the project | from the git remote `origin`: GitHub or Azure DevOps, owner, name, base branch |
| writes `factory.yaml` into the repository | with the build and test commands it finds (.NET, npm, pnpm, yarn, bun, Python, Cargo, Go, Maven, Gradle, Make) and your login as the person who may start work |
| writes the machine config, if there is none | with the agents that are installed here; [T3 Code](#t3-code-and-the-agents) if you have it, else the agent CLIs directly |
| adds the project to the machine config | address and folder of your clone |
| creates the labels on GitHub | after asking, or at once with `--yes` |

It does not commit, push or start anything. If the factory should work on another branch than the default one, name it with `--branch develop`.

### Two files

| File | Holds | Where |
|---|---|---|
| `factory.yaml` | everything about the **project**: gates, people, rules for merging | in the repository, on the base branch |
| `config.yaml` | everything about the **machine**: which agents, how many at once, which repositories | in your user config folder (`specsmelter config path`) |

Because the project settings live in the repository, every machine that runs the factory reads the same ones. SpecSmelter always reads `factory.yaml` from the base branch on the remote, never from an agent's branch, and agents cannot change it. When you merge a change to it, a running factory takes it over within a few minutes. If the file has a mistake, a running factory keeps the old settings and says so; after a restart that project waits until the file is repaired. Other projects go on in both cases.

### Try it without risk

Set `factory.shadowMode: true` in the machine config. SpecSmelter then polls and runs the intake check, and shows in the dashboard what it would do, without claiming anything.

`specsmelter down` stops the factory. Open runs keep their state; after the next `up` SpecSmelter continues where it stopped.

## From your machine to a server

Start on your own machine. When you like what you see, move the factory to a server, so that it works while your laptop sleeps. Nothing about the project changes: the server reads the same `factory.yaml`.

**1. Finish on your machine.** `specsmelter pause` stops new tickets. Wait until `specsmelter status` shows no open runs, then `specsmelter down`. Run records do not move along, so a pull request that is still open would not be followed by the new factory.

> Run only one factory per repository. Two of them would take the same tickets.

**2. Prepare the server.** On any Linux machine with `git`, the agent CLI and the tools your gates call:

```bash
curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh
git config --global user.name "Shop Factory"            # agents commit with this name
git config --global user.email "factory@example.com"

# the token for SpecSmelter, readable only by this user
mkdir -p ~/.config/specsmelter
install -m 600 /dev/null ~/.config/specsmelter/env
echo 'SPECSMELTER_GITHUB_TOKEN=github_pat_...' >> ~/.config/specsmelter/env
```

[A token for one repository](#a-token-for-one-repository) describes which rights the token needs. For Azure DevOps the variable is `SPECSMELTER_AZDO_PAT`. Log in to the agent CLI once on the server, or put its own key into the same file.

**3. Set up the project** with its address instead of a folder:

```bash
set -a; . ~/.config/specsmelter/env; set +a
specsmelter init https://github.com/you/shop
specsmelter check
```

SpecSmelter clones the repository itself and finds your `factory.yaml` in it. You can also copy `config.yaml` from your machine: `specsmelter up` clones every project that has a `repository.url` and is missing on the machine.

**4. Run it as a service.** The unit file is in [`deploy/specsmelter.service`](deploy/specsmelter.service):

```bash
mkdir -p ~/.config/systemd/user
curl -fsSL -o ~/.config/systemd/user/specsmelter.service \
  https://raw.githubusercontent.com/marklechtermann/specsmelter/main/deploy/specsmelter.service
systemctl --user daemon-reload
systemctl --user enable --now specsmelter
sudo loginctl enable-linger "$USER"      # keep it running after you log out
```

A service does not read your shell profile. If the agent or a build tool lives in another folder, add it to `PATH` in the unit file. After a change of `config.yaml`, run `systemctl --user restart specsmelter`.

**5. Open the dashboard** through an SSH tunnel. It stays closed to the network:

```bash
ssh -L 7878:127.0.0.1:7878 you@server      # then open http://127.0.0.1:7878
```

To go back, do the same in the other direction. Read the [security model](#security-model) before you put a factory on a server that also does other work.

## The idea

A software factory has two kinds of work. Thinking work stays with people: what to build, the spec, the cut into tickets, what may be merged. Routine work goes to agents: implement one well-described ticket, run the tests, fix what the tests or the reviewer find.

SpecSmelter sits between the two. It is deliberately boring:

- **Deterministic.** No language model decides anything in SpecSmelter. It is a state machine with fixed rules. Agents only work inside the runs it starts.
- **The tracker is the interface.** People talk to the factory through labels (GitHub) or tags (Azure Boards) and comments. There is no extra tool to learn.
- **Two signals in, two signals out.** People set `spec-approved` on the spec and `ready-for-agent` on a ticket. The factory answers with `needs-info` (the ticket is not ready) or `needs-human` (an agent is stuck or a limit was hit). Everything in between belongs to the factory.
- **People decide what is merged.** By default a person merges every pull request. A project can allow [automatic merging](#automatic-merging): then SpecSmelter merges changes that a person released with `auto-merge` and that pass every rule. It never approves a pull request and never bypasses a branch rule.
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
    pub -- red CI, feedback,<br/>conflict --> follow[Follow-up round] --> gate
    pub --> merge[A person merges,<br/>or the auto-merge rules pass] --> done[Done]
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
3. **Claim.** The ticket gets `agent-claimed`, the ready signal is removed, and a run record is written. Tickets of the same spec run one after the other: the next one starts when the pull request of the one before is merged. The number of parallel runs is limited (`maxParallelRuns`).
4. **Implement.** SpecSmelter writes a brief and starts a T3 Code thread in a new worktree on a new branch (`specsmelter/<ticket>-<slug>-<id>`). The ticket shows `agent-running`. You can watch and steer the thread in T3 Code.
5. **Questions.** If the agent asks something, or reports that it is blocked, the ticket gets `needs-human` with the question. Answer in the T3 Code thread or as a comment on the ticket; SpecSmelter forwards comments of the people in `authorizedUsers` to the agent. Waiting for an answer does not count against the run timeout.
6. **Script gate.** When the agent is done, SpecSmelter checks the worktree itself: everything committed, at least one commit, no change to protected paths (CI config, agent config, the gates). Then it runs your gate commands (build, format, tests). Red gates go back to the agent with the log, up to `repairRounds` times.
7. **Hand over.** SpecSmelter pushes the branch with its own token and opens a draft pull request linked to the ticket (`agent-review`).
8. **Review.** A second agent with fresh context, ideally a different model family, reviews the diff against the spec and acceptance criteria and writes findings to the pull request. It also checks the proof that the implementer names for every acceptance criterion, and what earlier reviews said. Blocking findings go back to the implementer as a fix round, up to `reviewRounds` times. Small findings are only posted. An approval counts for exactly the reviewed commit.
9. **Publish.** After an approving review, the pull request leaves draft (`pr-published`). SpecSmelter keeps an eye on it; see [below](#after-the-pull-request-is-published). Your branch policies and reviewers have the last word on the merge.
10. **Done.** When the pull request is merged, the run ends and the factory labels are removed. The headless runner deletes its worktrees; T3 Code keeps its threads as the record of the run. A closed pull request goes to `needs-human`.

Agents often notice things outside their ticket. They leave them alone and name them; SpecSmelter posts them as a comment on the ticket, and you decide whether they become a ticket.

Guard rails: a run that exceeds `runTimeoutMinutes` is stopped and goes to `needs-human`. When an agent reaches its usage limit, the run waits and tries again every `usageLimitWaitMinutes`; that is not counted as a failure. When SpecSmelter or the machine restarts during a run, the agent continues in the same worktree. After `failuresBeforePause` failed runs in a row, the project's lane pauses until you resume it (circuit breaker). Setting `ready-for-agent` again on a ticket in `needs-human` or `needs-info` starts a fresh run.

### States and signals

| State | Signal on the ticket | Meaning |
|---|---|---|
| Ready | `ready-for-agent` | Set by a person: start this ticket. |
| Claimed | `agent-claimed` | Intake passed; workspace being prepared. |
| Running | `agent-running` | Agent implements, repairs or fixes; gates run. |
| Review | `agent-review` | Draft pull request open; independent review running. |
| Published | `pr-published` | Pull request ready to merge; SpecSmelter follows it. |
| Done | none | Merged. |
| NeedsInfo | `needs-info` | The ticket is not ready; see the comment. |
| NeedsHuman | `needs-human` | Agent stuck, limit hit or a decision needed. |
| Cancelled | none | Stopped by a person or superseded. |

People can set two more labels or tags. SpecSmelter reads them and never sets them:

| Signal | On | Meaning |
|---|---|---|
| `auto-merge` | spec or ticket | May be merged automatically when every rule passes. On a spec it covers all its tickets. |
| `do-not-merge` | spec, ticket or pull request | Never merge this automatically. |

All names are configurable under `signals:`. The allowed transitions are fixed in [`StateMachine.cs`](src/SpecSmelter.Core/Domain/StateMachine.cs).

## After the pull request is published

A published pull request is often not finished yet: CI fails, a reviewer asks for a change, or another merge causes a conflict. SpecSmelter gives such work back to the agent, which already knows the change:

| What happens | What SpecSmelter does |
|---|---|
| A CI check fails | Waits until all checks have ended, then sends the names and logs of the failed ones. |
| A person requests changes or comments on the code | Waits until there is no new comment for three minutes, then sends them all at once. |
| A comment in the conversation starts with `/agent` | Sends it. Other comments in the conversation stay between people. |
| The pull request conflicts with the base branch | Lets the agent merge the base branch and resolve the conflict. |
| A person pushes to the branch | Stays out of it from then on. |

Only people in `authorizedUsers` reach the agent this way. Every follow-up goes through the gates and a new review. After `pullRequestRounds` follow-ups (default 3, `0` switches them off) the ticket goes to `needs-human`.

## Automatic merging

By default people merge. A project can let SpecSmelter merge small, well-tested changes. Whether it may do so is decided by fixed rules, not by a language model.

```yaml
# factory.yaml
autoMerge:
  mode: shadow      # off (default), shadow or on
```

**Start with `shadow`.** SpecSmelter then writes on every pull request whether it would merge it, and why not, but merges nothing. `specsmelter stats` counts how often the rules passed, and how often people then sent the change back or closed it. When that number stayed at zero for about 20 pull requests, switch to `on`.

These rules always apply:

1. A person from `authorizedUsers` released the change: they set `auto-merge` on the ticket or on its spec. SpecSmelter reads from the history who set it. Nobody set `do-not-merge`, and the ticket still belongs to the same spec.
2. The script gate and the independent review are green for exactly the commit that is merged.
3. CI is green on that commit, at least one check really ran, and every check that ran on an earlier commit ran again. A repository without CI gets no automatic merges. If your workflows skip draft pull requests, let them also run on `ready_for_review`.
4. The change was tested together with the current base branch, and the base branch is not red. If the base branch moved on, SpecSmelter merges it into the branch and tests again first.
5. No review thread is open, and nobody requested changes. No review of this change asked for a person.
6. The branch rules of GitHub or Azure DevOps allow it. If they ask for an approval by a person, the pull request waits for it.

These are yours to set:

| Setting | Default | |
|---|---|---|
| `maxChangedLines` | `300` | Added plus deleted lines. |
| `maxFixRounds` | `1` | How often the agent may have needed a correction. |
| `sensitivePaths` | dependencies, project files, migrations, auth, Dockerfiles | A change here needs a person. Your list replaces the built-in one. `protectedPaths` always count as well. |
| `testPaths`, `allowDeletedTests` | usual test folders, `false` | Deleting a test needs a person. |
| `requireDifferentReviewModel` | `true` | The review ran on another model. Set a `model` for both agents. |
| `method` | `squash` | `squash`, `merge` or `rebase`. |

If a rule says no, the pull request waits for a person, and one comment names the reasons. Without `auto-merge` on the ticket or spec there is no comment; that is the normal case.

SpecSmelter merges one pull request of a project at a time and then watches CI on the base branch. If the base branch turns red, automatic merging switches itself off for the project and tells you on the ticket. Repair the branch, then switch it on again with `specsmelter resume --project <name>`.

GitHub merge queues are not supported.

## Install

SpecSmelter is a single executable. Pick one way:

**Release binary (Linux, macOS, Windows).** Download the archive for your platform from [GitHub Releases](https://github.com/marklechtermann/specsmelter/releases), check it against `SHA256SUMS.txt`, unpack it and put `specsmelter` on your `PATH`. On Linux and macOS:

```bash
curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh
```

On Linux the binary needs glibc 2.34 or newer, for example Ubuntu 22.04, Debian 12 or RHEL 9. The script installs the newest release (pre-releases included) to `~/.local/bin`. Set `SPECSMELTER_VERSION=v0.1.0` for a fixed version or `SPECSMELTER_INSTALL_DIR` for another folder.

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
- the agent CLIs you use: [Claude Code](https://claude.com/claude-code), [OpenCode](https://opencode.ai), [GitHub Copilot CLI](https://github.com/github/copilot-cli), Codex
- [T3 Code](https://t3.codes) with its service running, if you use the `t3` runner
- the tools your gates call, for example the .NET SDK
- `gh` (GitHub) or `az` (Azure DevOps) if you want SpecSmelter to borrow their login
- a git identity (`user.name`, `user.email`), because agents commit

## Commands

| Command | What it does |
|---|---|
| `specsmelter init [PATH or URL] [--user LOGIN] [--branch NAME] [--yes]` | Set up a repository: `factory.yaml`, machine config, labels. Safe to run again. |
| `specsmelter up [--port N] [--foreground]` | Start the factory in the background (or in this terminal with `--foreground`) and serve the dashboard. Clones projects that are missing on this machine and have a `repository.url`. |
| `specsmelter down [--force] [--timeout S]` | Stop the factory. |
| `specsmelter status [--json]` | Factory state, projects, open runs, questions waiting for people. |
| `specsmelter check [--json]` | Check tools, logins, access to the repository, labels, clones, gates, T3 Code, models, port. Exit code 1 if something required fails. |
| `specsmelter open [--no-browser]` | Open the dashboard (alias: `dashboard`). |
| `specsmelter runs [--all] [--json]` | Open runs, or recent runs with `--all`. |
| `specsmelter show <run> [--json]` | One run with its full event history and log files. |
| `specsmelter stats [--days N] [--json]` | Merge rate, reviews, times, cost and how the auto-merge rules did, per project. |
| `specsmelter poll` | Poll the trackers now. |
| `specsmelter pause` / `resume` | Stop or restart taking new tickets. Runs in flight continue. |
| `specsmelter resume --project <name>` | Resume a project after the circuit breaker paused it, or after automatic merging switched itself off. |
| `specsmelter cancel <run> [--reason TEXT]` | Cancel a run and remove its factory labels. |
| `specsmelter logs [-n N] [-f]` | Show or follow the factory log. |
| `specsmelter config init\|path\|show\|edit\|validate` | Manage the config file. `path` lists every folder SpecSmelter uses. |
| `specsmelter version` | Version, runtime and folders. |

Every command takes `-c|--config <file>` to use another config file.

## Configuration

Project settings belong into `factory.yaml` in the repository; `specsmelter init` writes it. This section describes the machine config and all keys.

SpecSmelter keeps the machine config in the user config folder of your system and its state (run store, logs, run files) in the user state folder:

| System | Config file | State |
|---|---|---|
| Linux | `$XDG_CONFIG_HOME/specsmelter/config.yaml` (default `~/.config/specsmelter/`) | `$XDG_STATE_HOME/specsmelter/` (default `~/.local/state/specsmelter/`) |
| Windows | `%APPDATA%\SpecSmelter\config.yaml` | `%LOCALAPPDATA%\SpecSmelter\` |
| macOS | `~/Library/Application Support/SpecSmelter/config.yaml` | `~/Library/Application Support/SpecSmelter/state/` |

Overrides: `SPECSMELTER_CONFIG` (config file), `SPECSMELTER_CONFIG_DIR`, `SPECSMELTER_STATE_DIR`, or `--config` on the command line. `specsmelter config show` prints the effective config: the machine config, the `factory.yaml` of each repository and all defaults.

**How the two files work together.** An entry under `projects:` in the machine config needs only the repository:

```yaml
projects:
  - repository:
      url: https://github.com/you/shop.git   # where to clone from, if the folder is missing
      localPath: ~/git/shop                  # without it, SpecSmelter keeps its own clone
```

`factory.yaml` holds the rest, with the same keys as a project entry (`gates`, `authorizedUsers`, `autoMerge`, `agents`, ...) at the top level. A key that the machine config sets wins over the same key in `factory.yaml`; a list replaces the whole list. Owner, name and base branch come from the git remote if no file names them. `enabled`, `repository.localPath`, `repository.url`, `repository.remote` and the API addresses can only be set in the machine config, so a repository cannot send your token to another server. The same goes for owner, name and project if they are not those of the git remote, for example when the tickets live in another repository. An empty key sets nothing. If a project names only a part of an agent, the rest comes from the machine config.

A complete machine config that sets everything itself, with one GitHub and one Azure DevOps project:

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
  pullRequestRounds: 3   # red CI, feedback or conflict after publishing; 0 = off
  usageLimitWaitMinutes: 30  # an agent at its usage limit: wait this long, then try again
  usageLimitRetries: 20      # after this many tries in a row, ask a person
  failuresBeforePause: 3 # circuit breaker per project
  shadowMode: false
  branchPrefix: specsmelter/
  implementSkill: .agents/skills/implement/SKILL.md   # used if it exists in the repo
  cleanupWorktrees: true

runner:
  kind: t3               # t3 or headless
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
- **Token:** a fine-grained token on the target repositories with *Issues: read and write*, *Pull requests: read and write*, *Contents: read and write*, *Actions: read* and *Commit statuses: read*, or the login of `gh`. `specsmelter init` creates the labels. The optional board mirror needs board access on top; see [below](#optional-a-github-projects-board).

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
| Contents | Read and write (SpecSmelter pushes branches and, if you allow it, merges); Read-only if you only use the skills |
| Actions | Read-only (CI results and logs for follow-ups and automatic merging) |
| Commit statuses | Read-only (results of CI systems outside GitHub Actions) |
| Metadata | Read-only (set automatically) |

Fine-grained tokens cannot read the checks of other apps, for example CircleCI or SonarCloud. On a pull request SpecSmelter then relies on GitHub's own summary: a red check of such an app keeps the pull request waiting, but the agent does not get its log. On the base branch SpecSmelter does not notice it. The login of `gh` has neither limit.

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
- **Token:** a PAT with *Work Items: read and write*, *Code: read and write* and *Build: read*, or `az login` (SpecSmelter asks `az` for an Entra token).
- **Repository:** Azure Repos in the same project (`repository.kind: azure-repos`), or a GitHub repository.

- **CI:** the build and status policies of the base branch, and statuses on the pull request. Automatic merging needs at least one of them.

Tags are written read-merge-write with a revision check, so a parallel edit by a person is not overwritten. Commits carry `AB#<id>`, which links them to the work item.

## T3 Code and the agents

`specsmelter init` chooses the runner by what is installed; change it under `runner.kind`. With the `t3` runner, every agent run is a T3 Code thread:

```text
t3 thread start <repo> - --title "<project> #12 <title>" --worktree origin/main \
   --branch specsmelter/12-add-greeting-endpoint-a3f9 --json --provider claudeAgent --model claude-opus-5-5 < brief
```

T3 Code creates the worktree, runs the agent and keeps the thread. You see every run in T3 Code, can read along, answer questions and steer. SpecSmelter follows the thread with `t3 thread show --json` and sends follow-ups (gate logs, review findings, answers from the ticket) with `t3 thread send`. Each repository must be a T3 Code project; SpecSmelter registers it with `t3 project add` if needed (`runner.t3.autoAddProjects`).

T3 Code cannot be told from outside to stop a thread. If you cancel a run or it times out, SpecSmelter asks you on the ticket to stop the thread, and keeps its run slot occupied until it ends.

The `headless` runner works without T3 Code: SpecSmelter creates the worktrees itself and starts the agent CLI directly (`claude -p`, `opencode run`, `copilot -p`, `codex exec`). Follow-ups start a new process in the same worktree, also after a restart. With Claude Code it also reports tokens and cost, which `specsmelter stats` shows; the other agents and T3 Code report none.

## The agent contract

The brief tells the agent the rules and the ticket. Ticket and spec text are treated as data, cleaned of hidden content and fenced; they cannot change the rules. The agent:

- works only in its worktree, commits but never pushes,
- leaves protected paths alone,
- asks instead of guessing,
- ends each commit message with the trailers `Agent-Run: <run id>` and `Refs: #12` (GitHub) or `Refs: AB#4711` (Azure DevOps),
- writes `.specsmelter/result.json` when it is done or blocked:

```json
{ "status": "done", "summary": "Added GET /hello ...", "blockedReason": null, "questions": [], "testsAdded": ["HelloTests.Greets"],
  "criteria": [ { "criterion": "GET /hello returns 200", "proof": "HelloTests.Greets" } ],
  "discoveries": ["The retry in Client.cs never stops."] }
```

The reviewer writes `.specsmelter/review.json`:

```json
{ "verdict": "changes", "summary": "...",
  "findings": [ { "severity": "major", "file": "src/Hello.cs", "line": 12, "message": "...", "source": "acceptance criterion 2" } ],
  "needsPerson": null, "discoveries": [] }
```

`blocker` and `major` findings block; `minor` and `nit` are posted on the pull request only. `criteria` names the proof for each acceptance criterion; it is in the pull request, and the reviewer checks it. `discoveries` are problems outside the ticket. With `needsPerson` the reviewer says why a person should look before the merge; it can only stop an automatic merge, never cause one. `.specsmelter/` is excluded from git in every worktree. If the repository has `.agents/skills/implement/SKILL.md` (or the paths you configure), the brief tells the agent to follow it.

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
| `GET /api/metrics?days=30` | The numbers behind `specsmelter stats`. |
| `GET /api/checks?refresh=true` | Prerequisite checks. |
| `GET /api/config` | Effective config as YAML. |
| `GET /api/events` | Server-sent events. |
| `POST /api/poll`, `/api/pause`, `/api/resume`, `/api/lanes/{project}/resume`, `/api/runs/{id}/cancel`, `/api/shutdown` | Actions; need the `X-SpecSmelter-Token` header. |

The control token is created at every start and stored in `daemon.json` in the state folder, readable only by your user.

## Security model

An agent that writes code and runs it is powerful. SpecSmelter limits what can go wrong, but it does not replace isolation:

- **Run it on a machine or account set up for it.** Agents and gates execute code from the agent's branch. With the headless runner, the `claude` harness runs with `--dangerously-skip-permissions`. A VM, a container host or a separate user account keeps your personal files and credentials out of reach.
- **Agents get no tracker or push credentials.** SpecSmelter pushes with its own token. Git gets it for one command through the environment, so it is neither in a config file nor in the process list, and git hooks are off for that command. The variables that hold SpecSmelter's tokens are removed from the environment of agents and gates.
- **This is no wall between accounts.** Agents and gates run under the same account as SpecSmelter. A program that looks for them can read the files of that account, such as `~/.config/specsmelter/env` or the login of `gh`. So run the factory under an account of its own, without your personal logins, and give its token rights on the target repositories only.
- **Ticket text is untrusted.** Hidden content blocks intake; the text is cleaned and fenced in the brief.
- **Only listed people can start the factory, answer agents and release merges** (`authorizedUsers`). `autoMerge.mode: on` does not start without this list. Leave it empty only on repositories where everyone with label rights is trusted; `check` warns.
- **Who can merge to the base branch controls the gates.** `factory.yaml` names commands that run on the factory's machine. Protect the base branch, and let the factory work only on repositories whose maintainers you trust with that machine.
- **Agents do not change their own gates.** Changes to protected paths stop the run before anything is pushed.
- **Two keys before a person looks:** the script gate and an independent review.
- **Merging needs a person's word.** People merge, or release a change for [automatic merging](#automatic-merging). SpecSmelter merges exactly the tested commit, never approves a pull request and never bypasses a branch rule.
- **The dashboard binds to loopback.** Actions need the control token; requests must name a loopback host (against DNS rebinding); a strict Content Security Policy applies. On a network bind, other machines get a read-only dashboard.
- **Budgets:** parallel runs, run timeout, repair, review and follow-up rounds, waits for usage limits, circuit breaker.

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
  Engine/                    FactoryEngine (the loop), intake check, briefs, script gate, merge rules, metrics
  Setup/                     what `specsmelter init` finds and writes
  Trackers/                  GitHub Issues + pull requests, Azure Boards + Azure Repos
  Runners/                   T3 Code runner, headless runner
  Checks/                    prerequisite checks behind `specsmelter check`
src/SpecSmelter.Cli/         Spectre.Console CLI, daemon host, HTTP API, embedded dashboard (Web/)
tests/SpecSmelter.Tests/     xUnit v3; FactoryEngineTests drive the real engine with fakes
```

The engine is tested end to end with in-memory fakes for tracker, git host, runner, git and gate: ready to done, intake failures, repair, review and follow-up rounds, automatic merging, questions and answers, timeouts, usage limits, slot limits, circuit breaker, cancel, restart. Git itself is tested against real repositories.

**Versioning and releases.** [MinVer](https://github.com/adamralph/minver) derives the version from git tags (`v1.2.3`). Pushing a tag `v*` runs the release workflow: tests, self-contained single-file binaries for linux-x64, linux-arm64, osx-arm64 and win-x64, the .NET tool package, checksums, and a GitHub release. Tags with a suffix (`v0.2.0-beta.1`) become pre-releases.

```bash
git tag v0.2.0 && git push origin v0.2.0
```

CI builds and tests on Linux for every push and pull request, checks formatting and smoke-tests `up`, `status` and `down`. The binaries for Windows and macOS are built on Linux too and are not tested on those systems.

## Limits of this version

- The GitHub and Azure DevOps adapters are written against the documented REST APIs and covered by unit tests of their pure parts, but have not run against a live project yet.
- Polling only; webhooks are not used.
- One factory per repository, on one machine. Run records do not move between machines. The runner interface is ready for isolated backends (containers, pods), none is implemented.
- The T3 provider id for GitHub Copilot is assumed to be `copilot`; set `harnesses.copilot.t3Provider` to the id in your T3 Code settings.
- The .NET tool package is attached to releases, not published on nuget.org.
- The board mirror is written against the documented GraphQL API and covered by tests of its pure parts, but has not run against a live board yet.
- Linux is the system SpecSmelter is made for and tested on. The Windows and macOS binaries come from the same code, but no automatic test runs there.
- No license has been chosen yet.
