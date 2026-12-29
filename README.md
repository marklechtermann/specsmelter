# SpecSmelter

SpecSmelter is the control unit of an agentic software factory. People write specs and cut them into tickets. SpecSmelter picks up every ticket that a person marked ready, lets a coding agent implement it in its own git worktree, checks the result with your build and test scripts, has a second agent review it, and hands over a pull request. People merge it, or allow SpecSmelter to merge small changes that pass fixed rules.

It runs as a small background service, on your own machine or on a server, with the same setup. It works with **GitHub** and **Azure DevOps**, and uses **T3 Code** to run the agents (**Claude Code**, **OpenCode**, **GitHub Copilot CLI**, **Codex**). A dashboard in the browser shows what the factory is doing.

How you write the specs is up to you: with a skill of your own, with [Matt Pocock's skills](https://github.com/mattpocock/skills) or with [OpenSpec](https://openspec.dev). SpecSmelter only reads the result in the tracker. See [Specs and tickets](#specs-and-tickets).

![SpecSmelter dashboard](docs/dashboard.png)

> **Status:** initial version (0.1). The engine, CLI, daemon and dashboard are tested; the GitHub and Azure DevOps adapters follow the documented REST APIs but have not yet run against a live project. Start with one small repository.

## Contents

- [Quick start](#quick-start)
- [From your machine to a server](#from-your-machine-to-a-server)
- [The idea](#the-idea)
- [Specs and tickets](#specs-and-tickets): your own skill, Matt Pocock's skills or OpenSpec
- [How the factory works](#how-the-factory-works)
- [After the pull request is published](#after-the-pull-request-is-published)
- [Automatic merging](#automatic-merging)
- [Install](#install)
- [Commands](#commands)
- [Configuration](#configuration)
- [GitHub setup](#github-setup)
- [A token for one repository](#a-token-for-one-repository)
- [Azure DevOps setup](#azure-devops-setup)
- [T3 Code and the agents](#t3-code-and-the-agents)
- [The agent contract](#the-agent-contract)
- [Dashboard and API](#dashboard-and-api)
- [Security model](#security-model)
- [Development](#development)
- [Limits of this version](#limits-of-this-version)

## Quick start

You need `git`, one agent CLI (for example [Claude Code](https://claude.com/claude-code)) that is logged in, and a repository on GitHub or Azure DevOps. Install [T3 Code](https://t3.codes) too: there you watch and steer the agents. The factory also [works without it](#t3-code-and-the-agents), but then you cannot look into a running agent.

```bash
# 1. Install SpecSmelter (Linux and macOS; see Install for Windows and other ways)
curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh

# 2. Log in to the tracker, if you are not (Azure DevOps: az login)
gh auth login

# 3. Prepare your repository: factory.yaml and labels
cd ~/git/shop
specsmelter init

# 4. Read factory.yaml, then commit and push it
git add factory.yaml && git commit -m "Add SpecSmelter settings" && git push

# 5. Bring the repository into the factory on this machine
specsmelter add

# 6. Check and start
specsmelter check
specsmelter up
```

`specsmelter up` prints the address of the dashboard. Now give the factory its first ticket:

1. Create an issue for the spec: what should be built and why.
2. Create a sub-issue with one small task and a section "Acceptance criteria".
3. Label the spec `ready-for-agent`. The sub-issue needs no label.
4. Watch it in the dashboard. After a few minutes there is a reviewed pull request, or a question on the ticket.

Later, let an agent write specs and tickets with you: see [Specs and tickets](#specs-and-tickets).

### Prepare a repository, add it to a factory

These are two steps, because they often happen on two machines. The order does not matter.

| Command | Where | What it does |
|---|---|---|
| `specsmelter init` | in your clone | writes `factory.yaml` and creates the labels |
| `specsmelter add <URL>` | where the factory runs | brings the repository into the factory |
| `specsmelter remove <NAME>` | where the factory runs | takes it out again |

**`init`** finds the project from the git remote `origin` (GitHub or Azure DevOps). It writes `factory.yaml` with the build and test commands it finds (.NET, npm, pnpm, yarn, bun, Python, Cargo, Go, Maven, Gradle, Make). If you are logged in, it enters you under `authorizedUsers`, so that only you may start work. The list is optional: add others, or empty it, and everybody who may set labels in the repository can start work. Then it creates the labels on GitHub, after asking. Only the labels need a login; without one, `init` says so and goes on. You can run it again at any time: it asks before it overwrites a `factory.yaml`, and creates labels that are still missing. `--yes` creates the labels without asking and keeps the file. If T3 Code is not installed on this machine, `init` recommends it and says what you miss without it. `init` does not commit or push, and does not touch the machine config.

**`add`** checks that the factory can reach the repository, clones it and enters it in the machine config; the rest of that file stays as it is. Without a config it writes one with the agents that are installed here and with [T3 Code](#t3-code-and-the-agents) as the runner. If T3 Code is not installed, it says so and asks whether the agents should run headless; `--headless` answers that in advance. Inside your clone, `specsmelter add` without an address uses that clone. A running factory takes the repository over at once, without a restart, and creates missing labels, except in shadow mode. If `factory.yaml` is not on the base branch yet, the repository waits for it.

**`remove`** refuses while the project has open runs. It keeps the clone, the run records and everything in the repository.

If the factory should work on another branch than the default one, name it with `--branch develop`.

### Two files

| File | Holds | Where |
|---|---|---|
| `factory.yaml` | everything about the **project**: gates, people, rules for merging | in the repository, on the base branch |
| `config.yaml` | everything about the **machine**: which agents, how many at once, which repositories | in your user config folder (`specsmelter config path`) |

Because the project settings live in the repository, every machine that runs the factory reads the same ones. SpecSmelter always reads `factory.yaml` from the base branch on the remote, never from an agent's branch, and agents cannot change it. When you merge a change to it, a running factory takes it over within a few minutes, and in any case before it starts the next ticket. While the file is missing on the base branch, the dashboard says so, the factory looks for it at every poll, and nothing starts. There are two exceptions: a draft in the clone that the factory uses, and a project whose settings are in the machine config. If the file has a mistake, a running factory keeps the old settings and says so; after a restart that project waits until the file is repaired. Other projects go on in both cases.

### Try it with a demo

`specsmelter demo` takes a repository on GitHub through the whole way, from the ticket to the automatic merge, or to the point where a person has to step in. Use a repository for testing. Run it in your clone, after `init`, with a login on GitHub (`gh auth login`):

```bash
specsmelter demo                          # three tickets that go through to the merge
specsmelter demo --count 6                # six of them
specsmelter demo --failing 1              # three that go through, and one that needs you
specsmelter demo --count 0 --failing 2    # only tickets that need you
```

1. It checks that the base branch allows an automatic merge. If something is missing, it asks and then writes it into your clone: `autoMerge.mode: on` in `factory.yaml`, and a tiny CI workflow, because SpecSmelter never merges without a CI check. Commit and push both, then run the command again.
2. After asking you, it creates the tickets and sets `auto-merge` and `ready-for-agent` on each of them with your login. The tickets are independent: there is no spec above them, each one contains its own specification. Each lets an agent write the current time into one file: `test1.txt`, `test2.txt` and so on.
3. The factory works on the tickets at the same time, as far as `factory.maxParallelRuns` in the machine config allows (default 2; set it to 3 to see three of them at once). The others wait for a free place.
4. It merges the pull requests one after the other. After each merge it takes the new base branch into the next pull request and tests that again. The next merge follows when CI is green on both.

You can start another demo while one is still running. Each new ticket takes a file that no open ticket uses, so the demos do not get in each other's way. When a ticket is closed, its file is free again, and a later demo replaces its content.

**When the factory needs you.** `--failing N` adds N tickets that never pass their reviews. They write into `refused1.txt`, `refused2.txt` and so on, and the review `demo-refuse` refuses every change to these files: it asks for a time that is at most five seconds old, and a review always starts later than that. The agent corrects the file, the review refuses it again, and after `factory.reviewRounds` rounds (default 3) the ticket gets `needs-human`. The comments on the ticket say after each round who refused the file and why. Then you decide:

- **The change is good as it is:** set `accept-findings` on the ticket. SpecSmelter publishes the pull request at the next poll and merges it, because the demo has also set `auto-merge`. You can also mark the pull request as ready and merge it yourself. A comment on the ticket alone does nothing. See [When the reviews refuse a change](#when-the-reviews-refuse-a-change).
- **You do not want it:** close the ticket and the pull request, and cancel the run in the dashboard.
- **Once more:** set `ready-for-agent` again. In this demo the new run is refused again.

The first call with `--failing` writes the review into your clone, `.agents/agents/demo-refuse.md` and its entry under `reviews` in `factory.yaml`, and you commit it. It runs for no other file. Every refused ticket counts as a failed run: after `factory.failuresBeforePause` of them in a row (default 3) the factory takes no new ticket of this repository until you run `specsmelter resume --project <name>`. That is the circuit breaker, and part of what the demo shows. A merge sets the count back to zero.

The merge also needs two different models for implementing and reviewing, see [the rules](#automatic-merging). With `--no-auto-merge` the demo leaves the settings alone, and you merge the pull requests yourself. The runs cost tokens like any other run. Afterwards delete the files, the workflow and the review if you do not want them. Set `autoMerge.mode` back if the repository should not keep it.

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
specsmelter add https://github.com/you/shop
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

A service does not read your shell profile. If the agent or a build tool lives in another folder, add it to `PATH` in the unit file. After a change of `config.yaml`, run `systemctl --user restart specsmelter`. Only the list of `projects` needs no restart.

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
- **One signal in, two signals out.** `ready-for-agent` on the spec starts the work, and the factory goes through its tickets. A person sets it, or the [skill](#specs-and-tickets) they write specs with. A project can ask for a second switch, [`spec-approved`](#how-often-a-person-looks), that only a person sets. The factory answers with `needs-info` (the ticket is not ready) or `needs-human` (an agent is stuck or a limit was hit). Everything in between belongs to the factory.
- **People decide what is merged.** By default a person merges every pull request. A project can allow [automatic merging](#automatic-merging): then SpecSmelter merges changes that a person released with `auto-merge` and that pass every rule. It never approves a pull request and never bypasses a branch rule.
- **Agents never get tracker credentials.** Only SpecSmelter reads and writes tickets, pushes branches and opens pull requests.

## Specs and tickets

SpecSmelter does not write specs and does not care how you write them. It reads the tracker. So you can use any skill, or none, as long as the result looks like this:

| SpecSmelter needs | On GitHub | On Azure Boards |
|---|---|---|
| a **spec** (recommended; agents and reviewers read it) | an issue | a Product Backlog Item (Scrum) or User Story (Agile) |
| **tickets** that belong to it | sub-issues in the same repository | work items of `taskType` (default `Task`) with a **parent link** to the spec |
| **acceptance criteria** on every ticket | a section with that title in the body | a section with that title in the description, or the Acceptance Criteria field |
| the **order**, if there is one | issue dependencies, or a line `Blocked by: #13, #14` | **predecessor links**; text in the description does not count |
| **no hidden content** | no HTML comments, no invisible characters | the same |
| the **start signal** on the spec | label `ready-for-agent` | tag `ready-for-agent` |

There are three ways to get there:

| | Choose it if | The spec lives in | Tracker |
|---|---|---|---|
| [1. Your own skill](#1-your-own-skill) | you want to decide how a spec looks, or already have a skill | the tracker | GitHub, Azure Boards |
| [2. Matt Pocock's skills](#2-matt-pococks-skills) | you want a ready-made set, from the first idea to the implementation | the tracker | GitHub; Azure Boards with the file from step 0 |
| [3. OpenSpec](#3-openspec) | you want specs as files in the repository that grow with the code | the repository, with a copy in the tracker | GitHub, Azure Boards |

All three share one step, and with all three you choose [how often a person looks](#how-often-a-person-looks).

### 0. Describe your tracker once

Put the rules for your tracker into one file, `docs/agents/issue-tracker.md`, and commit it. Every skill reads the same file, so you can change the skill later without touching the rules.

**Azure Boards.** Replace the type, the area path and the names with yours:

````markdown
# Issue tracker: Azure Boards

Organization https://dev.azure.com/contoso, project Toolkit, area path `Toolkit\Factory`.
Specs are Product Backlog Items. Tickets are Tasks below the spec.

Write each text as HTML into a temporary file outside the repository, then:

```bash
# a spec; prints its id
az boards work-item create --type "Product Backlog Item" --title "Greeting" \
  --area "Toolkit\Factory" --description @spec.html --query id -o tsv

# a ticket; prints its id
az boards work-item create --type Task --title "Add GET /hello" \
  --area "Toolkit\Factory" --description @ticket.html --query id -o tsv

# ticket 4712 belongs to spec 4711
az boards work-item relation add --id 4712 --relation-type parent --target-id 4711

# ticket 4713 waits for ticket 4712
az boards work-item relation add --id 4713 --relation-type predecessor --target-id 4712

# read an item with its links
az boards work-item show --id 4712

# start the work on spec 4711; this replaces all its tags, so repeat the ones it has: "a; b; ready-for-agent"
az boards work-item update --id 4711 --fields "System.Tags=ready-for-agent"
```

- Every ticket has a heading `<h2>Acceptance criteria</h2>`, followed by a list.
- Parent and order are links. Writing them into the text is not enough.
- No HTML comments.
- Read every new item back. If the file name was wrong, `az` stores the text `@ticket.html`.
- Never set the tags `spec-approved`, `auto-merge` and `accept-findings`. A person sets them on the board.
- Set `ready-for-agent` once, on the spec, as the very last step: when all its tickets exist and
  their text, parent and order are in place. Never set it on a spec without tickets, and not on
  the tickets, even if a skill tells you to.
````

Each person needs the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) with `az extension add --name azure-devops` and `az login`. In a clone from Azure Repos, `az` finds organization and project by itself; elsewhere set them with `az devops configure --defaults organization=https://dev.azure.com/contoso project=Toolkit`.

**GitHub.** The same file, shorter:

````markdown
# Issue tracker: GitHub

Specs are issues. Tickets are sub-issues of the spec. Write each text into a temporary file
outside the repository, then:

```bash
gh issue create --title "Greeting" --body-file spec.md
gh issue create --title "Add GET /hello" --body-file ticket.md --parent 12 --blocked-by 13,14
gh issue edit 12 --add-label ready-for-agent     # start the work on spec 12
```

- `--parent` and `--blocked-by` need `gh` 2.94 or newer. Tickets have to be sub-issues; naming
  the spec in the text is not enough.
- Every ticket has a section `## Acceptance criteria` with a list.
- No HTML comments.
- Never set the labels `spec-approved`, `auto-merge` and `accept-findings`. A person sets them on the issue.
- Set `ready-for-agent` once, on the spec, as the very last step: when all its tickets exist and
  their text, parent and order are in place. Never set it on a spec without tickets, and not on
  the tickets, even if a skill tells you to.
````

`ready-for-agent` on the spec starts the factory, and covers the tickets the spec has at that moment. That is why it comes last. [Releasing a spec](#releasing-a-spec) has the details. A skill works with your login, so for SpecSmelter a signal from the skill is a signal from you; if there is a list of `authorizedUsers`, your login has to be in it. For the same reason SpecSmelter cannot stop a skill that sets `spec-approved` or `auto-merge`. The rule in this file does that, and these two only mean something if a person sets them.

### How often a person looks

`ready-for-agent` alone starts the work. If you want a person to approve the spec first, switch that on in `factory.yaml`:

```yaml
# factory.yaml
requireSpecApproval: true      # default: false
```

Then the work waits until a person sets `spec-approved` on the spec; if there is a list of `authorizedUsers`, it has to be one of them. The order does not matter: the skill can create the spec and all tickets in one go and set `ready-for-agent`, and nothing starts yet. SpecSmelter asks for the approval in one comment on the spec. The person can read spec and tickets together, and the work starts by itself once the signal is there. Take the signal away, and no further ticket starts.

With this switch and [automatic merging](#automatic-merging) you choose how many times a person has to look:

| A person reads | `requireSpecApproval` | `autoMerge.mode` | What the person does |
|---|---|---|---|
| **only the pull request** (default) | `false` | `off` | merges |
| **spec and pull request** | `true` | `off` | sets `spec-approved`, merges |
| **only the spec** | `true` | `on` | sets `spec-approved` and `auto-merge` on the spec |

- **Only the pull request** is the simple start. If the spec was wrong, you notice it late, after the agents have done the work.
- **Only the spec** puts the one review where a mistake is cheapest. Large changes, changes to sensitive files and everything a reviewing agent is unsure about still go to a person. Start with `autoMerge.mode: shadow` to see how often that happens. If your branch rules ask for an approval by a person, every pull request waits for one.

CI on the draft pull request and the independent review by a second agent come before every publishing. A script gate of your own is optional.

### 1. Your own skill

**You already have a skill that writes specs?** Keep it. Add this to it, and it works with SpecSmelter:

```markdown
Read `docs/agents/issue-tracker.md`. Publish the spec and its tickets as described there.
Give every ticket acceptance criteria. Set only the signals that the file allows.
```

**You start from zero?** Copy this one to `.agents/skills/factory-spec/SKILL.md` and change it until it fits your team:

```markdown
---
name: factory-spec
description: Write a spec together with the user, cut it into tickets and put both into the issue tracker. Use it when the user wants to plan a feature, write a spec, or cut a spec into tickets.
---

# Spec and tickets for the factory

Read `docs/agents/issue-tracker.md` first. It says where specs and tickets go. If it is missing,
stop and tell the user. Do not write product code while you use this skill.

## 1. Clarify

Read the code and the docs that the idea touches. If there is already a plan, for example a folder
below `openspec/changes/`, read it and ask only about gaps. Otherwise ask one question at a time,
each with the answer you recommend, until these are clear: the problem, the behaviour people will
see, the limits, and how to test it. Do not ask what the code can answer.

## 2. Write the spec

Use these sections: Problem, Solution, Rules (numbered, each one testable), Decisions, How to test,
Out of scope. Show it to the user and change it until they agree. Then create the spec in the
tracker and give the user the link.

## 3. Cut the tickets

Read the spec from the tracker, if it is not from this conversation. Cut it so that every ticket

- is one small pull request that leaves build and tests green,
- delivers something that can be tested on its own, not one layer of the code,
- can be understood without this conversation,
- names the rules of the spec it covers,
- has two to seven acceptance criteria that a test can prove.

Show the list with the order: which ticket has to wait for which. Change it until the user agrees.
Then create the tickets, the ones that others wait for first, with their parent and their order.

## 4. Check

Read every ticket back from the tracker: text, acceptance criteria, parent, order. Only then set
the signals that the tracker file allows. If `factory.yaml` has `requireSpecApproval: true`, tell
the user that the work waits until they set `spec-approved` on the spec. Give the user the links.
```

Agents look for skills in different folders. Most read `.agents/skills/`; Claude Code reads `.claude/skills/`, so link it there:

```bash
mkdir -p .claude/skills
ln -s ../../.agents/skills/factory-spec .claude/skills/factory-spec     # on Windows, copy the folder
git add .agents .claude docs/agents && git commit -m "Add the spec skill"
```

Then the work looks like this:

1. In your agent, inside the repository: `/factory-spec Customers want to be greeted by name`. The agent asks, writes the spec, shows the list of tickets and creates them, all with your consent.
2. It sets `ready-for-agent` on the spec, and the factory starts. With `requireSpecApproval: true` it waits until you have read the spec and its tickets on the board and set `spec-approved`. If you change the spec at that point, let the skill adapt the tickets first.
3. Read the pull requests and merge them.

### 2. Matt Pocock's skills

[Matt Pocock's skills](https://github.com/mattpocock/skills) cover the whole way:

| Step | Who | Skill | Result |
|---|---|---|---|
| Talk the idea through | person + agent | `grill-with-docs` | glossary and decisions in the repository |
| Write the spec | person + agent | `to-spec` | the spec, with problem, user stories, decisions, out of scope |
| Cut it into tickets | person + agent | `to-tickets` | tickets with acceptance criteria and their order; then `ready-for-agent` on the spec |
| Approve the spec, if the project [asks for it](#how-often-a-person-looks) | person | | `spec-approved` on the spec |
| Implement | factory agent | `implement` (with `tdd`, `code-review`) | commits on a branch, then a pull request from SpecSmelter |

**Install them into the repository** (needs Node.js for `npx`):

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

**Connect them to your tracker.** Run `setup-matt-pocock-skills` once in your agent:

- *GitHub:* choose GitHub. It writes its own `docs/agents/issue-tracker.md`. Add the last two rules from [step 0](#0-describe-your-tracker-once) to that file.
- *Azure Boards:* the skills have no template for it. Write the file from step 0 first, then choose *Other* and answer: "Azure Boards. Keep `docs/agents/issue-tracker.md` as it is."

> **Why the last rule matters here.** Left alone, `to-spec` sets `ready-for-agent` on the spec before there are any tickets. SpecSmelter takes a spec without tickets for a small ticket: if it has acceptance criteria, one agent gets all of it, otherwise it goes to `needs-info`. Check on your first spec that the agent follows the rule. If you want to be safe, switch on `requireSpecApproval` as well: then nothing starts before you approve.

Commit `docs/agents/`, `.agents/skills/`, `.claude/skills/`, `skills-lock.json` and the change in `AGENTS.md` or `CLAUDE.md`. Update the skills with `npx skills update`.

### 3. OpenSpec

[OpenSpec](https://openspec.dev) keeps specs as files. `openspec/specs/` says what the system does today; every planned change gets a folder in `openspec/changes/` with a proposal, the changed requirements and a task list. OpenSpec does not know trackers, so the skill from [way 1](#1-your-own-skill) carries the change over:

```mermaid
flowchart LR
    propose["/openspec-propose<br/>writes the change folder"] --> main[Change folder on<br/>the base branch]
    main --> publish["/factory-spec<br/>creates spec and tickets"]
    publish --> factory[SpecSmelter<br/>implements and reviews]
    factory --> archive["/openspec-archive-change<br/>updates openspec/specs"]
```

**Set it up once** (needs Node.js 22.20 or newer), together with step 0 and the skill from way 1:

```bash
npm install -g @fission-ai/openspec@latest
cd ~/git/greeter
openspec init --scope project --tools claude,opencode     # the skills go into the repository
```

Then tell the factory about it in `factory.yaml`. A list replaces the built-in one, so the usual paths are repeated:

```yaml
# factory.yaml
protectedPaths:          # agents implement the spec, they do not change it
  - openspec/
  - .github/
  - azure-pipelines.yml
  - .azure-pipelines/
  - AGENTS.md
  - CLAUDE.md
  - .claude/
  - .agents/
  - .opencode/
  - factory.yaml

gates:                   # in addition to your build and tests
  - name: openspec
    run: openspec validate --all --strict --no-interactive
```

The gate needs `openspec` on the machine of the factory too. Leave it out if you do not want that.

**For every change:**

1. **Plan.** `/openspec-explore` to think, `/openspec-propose` to write the change folder.
2. **Merge the plan.** Bring the folder to the base branch, best with a pull request that people review. The factory's agents start from the base branch; without this step they do not see it.
3. **Create spec and tickets.** `/factory-spec Put the OpenSpec change add-greeting into the tracker`. The proposal and the requirements become the spec, the scenarios (*WHEN ... THEN ...*) become acceptance criteria. Not every line of `tasks.md` is a ticket: several lines that only make sense together are one.
4. **Start.** The skill sets `ready-for-agent` on the spec. People already approved the plan in step 2, so the second switch, `requireSpecApproval`, is usually not needed. SpecSmelter gives agents and reviewers the text in the tracker. If you change the plan later, change both.
5. **Archive.** When the last ticket is merged, run `/openspec-archive-change` in your clone and commit the result. The boxes in `tasks.md` are still empty, because the board shows the progress; confirm that when you are asked.

Do not use `/openspec-apply-change` for work that the factory does. It implements the change in your own session.

### Skills for the factory's agents

The skills above help people. The agents of the factory can follow skills too, whichever way you chose:

- The brief tells the implementing agent to follow `.agents/skills/implement/SKILL.md` if it exists. Put your own skill there, or name another path with `factory.implementSkill` in the machine config. Without one, the rules of the brief are enough.
- `factory.reviewSkill` does the same for the general reviewer. It is empty by default. For reviews with a focus of their own, see [Several reviews](#several-reviews).
- `.agents/`, `.claude/` and `AGENTS.md` are protected paths: agents in the factory do not change the skills or the rules they work under. People update and commit them.

## How the factory works

```mermaid
flowchart LR
    spec[Spec<br/>ready-for-agent] --> ticket[Its tickets,<br/>one after the other]
    ticket --> intake{Intake check}
    intake -- not ready --> ni[needs-info]
    intake -- ok --> claim[Claim]
    claim --> impl[Agent implements<br/>in a worktree]
    impl --> gate{Worktree check,<br/>optional gates}
    gate -- red --> repair[Repair round] --> gate
    gate -- green --> pr[Push + draft PR]
    pr --> review{CI and independent<br/>review, together}
    review -- only CI is red --> repair
    review -- changes --> fix[Fix round] --> gate
    review -- both green --> pub[PR published]
    pub -- red CI, feedback,<br/>conflict --> follow[Follow-up round] --> gate
    pub --> merge[A person merges,<br/>or the auto-merge rules pass] --> done[Done]
    repair -. limit .-> nh[needs-human]
    review -. limit .-> nh
    nh -- a person accepts<br/>the findings --> pub
```

One poll cycle (every 60 seconds by default):

1. **Poll.** SpecSmelter asks each tracker for open specs and tickets with `ready-for-agent`; see [Releasing a spec](#releasing-a-spec). Polling is the source of truth; nothing depends on webhooks.
2. **Intake check.** The definition of ready, checked by code:
   - the ready signal, on the spec or on the ticket, was set by a person listed in `authorizedUsers`, if there is a list,
   - if the project sets `requireSpecApproval`: one of them also set `spec-approved` on the spec; until then the work waits,
   - nobody outside that list changed the title or text of the ticket or its spec after that,
   - the ticket has an "Acceptance criteria" section,
   - all predecessors ("Blocked by #3", or predecessor links in Azure Boards) are done; otherwise the ticket simply waits,
   - the target repository is configured,
   - the ticket and spec contain no hidden content (HTML comments, zero-width or direction-changing characters).

   A failed check sets `needs-info` and comments which point failed.
3. **Claim.** The ticket gets `agent-claimed`, the ready signal is removed, and a run record is written. Tickets of the same spec run one after the other: the next one starts when the pull request of the one before is merged. The number of parallel runs is limited (`maxParallelRuns`).
4. **Implement.** SpecSmelter writes a brief and starts a T3 Code thread in a new worktree on a new branch (`specsmelter/<ticket>-<slug>-<id>`). The ticket shows `agent-running`. You can watch and steer the thread in T3 Code.
5. **Questions.** If the agent asks something, or reports that it is blocked, the ticket gets `needs-human` with the question. Answer in the T3 Code thread or as a comment on the ticket; SpecSmelter forwards comments of the people in `authorizedUsers` to the agent; without a list, of everybody with rights on the repository. Waiting for an answer does not count against the run timeout.
6. **Worktree check and gates.** When the agent is done, SpecSmelter checks the worktree itself: everything committed, at least one commit, no change to protected paths (CI config, agent config, the gates). If the project names commands under `gates`, it runs them too; red ones go back to the agent with the log, up to `repairRounds` times. See [CI or gates](#ci-or-gates).
7. **Hand over.** SpecSmelter pushes the branch with its own token and opens a draft pull request linked to the ticket (`agent-review`). CI and the review now run at the same time.
8. **Review.** A second agent with fresh context, ideally a different model family, reviews the diff against the spec and acceptance criteria and writes findings to the pull request. It also checks the proof that the implementer names for every acceptance criterion, and what earlier reviews said. Blocking findings go back to the implementer as a fix round, up to `reviewRounds` times. After that [a person decides](#when-the-reviews-refuse-a-change). Small findings are only posted. The ticket gets a comment about every round. An approval counts for exactly the reviewed commit. A project can add [more reviews](#several-reviews), which run at the same time; then all of them must approve.
9. **Publish.** After an approving review and green CI, the pull request leaves draft (`pr-published`). SpecSmelter keeps an eye on it; see [below](#after-the-pull-request-is-published). Your branch policies and reviewers have the last word on the merge.
10. **Done.** When the pull request is merged, the run ends and the factory labels are removed. The headless runner deletes its worktrees; T3 Code keeps its threads as the record of the run. A closed pull request goes to `needs-human`.

**One round.** Between two polls SpecSmelter looks at its runs every 10 seconds. A round takes one step with every run, with all of them at the same time, and ends when the last step has ended. So a run never has two steps at once, and a slow ticket does not add its time to the others; but the next round waits for it. While a pull request only waits for CI or for the host, there is a quick round every 3 seconds that looks at nothing else, for up to ten minutes after a push or a merge. After that SpecSmelter asks at every poll. Agents start one by one; a round that is older than 5 seconds leaves the other starts to the next round, which follows at once, so that merges do not wait for them. `specsmelter poll`, or "Poll now" in the dashboard, polls at once, or right after the round that is at work.

GitHub allows a number of requests per hour. SpecSmelter asks it only for what changed since the last answer, and GitHub does not count the answer "nothing". When less than a fifth of the requests is left, there are no quick rounds until the hour is over; the dashboard says so at the project.

These things still go one by one: git commands that write to the same clone, and the decision which pull request of a project is merged next. A step that fails changes nothing for the other runs. The next round tries it again from the run record, and a step that hangs is stopped after 30 minutes plus the time limits of the gates.

**The ticket tells the whole story.** Every step of a run is a comment on the ticket: the claim, the start of the agent, each round of repairs with its reason, and each round of reviews, also when all of them approve. The comment on a round says which review refused and which approved, what each of them found, small findings included, and whether the work goes back to the agent. It links to the comment on the pull request, which has the full text.

Agents often notice things outside their ticket. They leave them alone and name them; SpecSmelter posts them as a comment on the ticket, and you decide whether they become a ticket.

Guard rails: a run that exceeds `runTimeoutMinutes` is stopped and goes to `needs-human`. When an agent reaches its usage limit, the run waits and tries again every `usageLimitWaitMinutes`; that is not counted as a failure. When SpecSmelter or the machine restarts during a run, the agent continues in the same worktree. After `failuresBeforePause` failed runs in a row, the project's lane pauses until you resume it (circuit breaker). Setting `ready-for-agent` again on a ticket in `needs-human` or `needs-info` starts a fresh run.

### CI or gates

Put the checks of your project into CI. It is the place that people and agents share, and SpecSmelter needs no copy of it. CI and the reviews start together when the draft pull request is pushed, and both must be green before it is published:

| What happens | What SpecSmelter does |
|---|---|
| A review has blocking findings | Sends them to the agent at once, together with the logs of the checks that are red by then. It does not wait for the rest of CI, because the code changes anyway. |
| The reviews approve, CI still runs | Waits for CI. |
| The reviews approve, CI is red | Sends the logs to the agent, up to `repairRounds` times. CI and the reviews then run again, because an approval counts for one commit only. |
| Both are green | Publishes the pull request. |

- **CI has to run on draft pull requests.** On GitHub it does, unless your workflow skips drafts.
- **The wait has a limit.** If no check starts within two minutes, if CI skips every check, or if it does not end within `factory.checksWaitMinutes` (default 60), the run goes on without a result, and the ticket says so. An automatic merge still needs green CI. When SpecSmelter sees that earlier pull requests of the repository had no checks, it does not wait.
- **`ciBeforeReview: true`** in `factory.yaml` starts the reviews only when CI is green. That takes longer, but saves tokens if your CI is quick and often red, or if the project has many reviews.

`gates` in `factory.yaml` are optional: commands that SpecSmelter runs on its own machine before it pushes. Use them if the project has no CI, or for a quick check in front of a slow one. The agent gets the commands too and runs them before it reports that it is done. The gates of different tickets can run at the same time, each in its own worktree, just like the tests that the agents run themselves. So they must not share a port or a database. When CI keeps finding the same kind of mistake, describe the rule in `AGENTS.md`, so that agents know it from the start.

### Several reviews

The general review checks a change against its ticket and spec. A project can add reviews with a focus of their own, for example for its web API or its frontend. Each one is an agent that you describe in a file of the repository, and name in `factory.yaml`:

```yaml
# factory.yaml
reviews:
  - agent: web-api
    paths: [src/Api/]
  - agent: frontend
    paths: [src/Web/, '**/*.css']
  - agent: security        # no paths: for every change
```

This is `.agents/agents/security.md`:

```markdown
---
name: security
description: Checks changes for security problems.
harness: claude
model: claude-opus-5-6
---
Look only at security. Report as `blocker`:

- an endpoint or a query without a permission check
- a secret in code, logs or test data
```

The head is optional. Without `harness` and `model` the agent runs as `agents.review` says. With them, a difficult review gets a strong model and a simple one a cheap model. A `harness` without a `model` uses the default model of that harness, and it has to be installed on the machine of the factory. Below the head you write what to look for; SpecSmelter adds the rules, the ticket and the format of the result. The text can refer to other files of the repository, for example to a skill that the implementing agent uses too.

`.agents/agents/` is a convention of SpecSmelter: Claude Code, OpenCode and Codex have formats and folders of their own and do not read it. SpecSmelter passes the text on, so one file works with all of them. The head has to start in the first line. Only agents named under `reviews` run.

- **SpecSmelter decides what runs, not an agent.** The general review always runs. A named review runs when the pull request changes, deletes or moves a file that matches its `paths` (prefixes, file names or globs, as in `protectedPaths`).
- **Each review is an agent of its own**, with fresh context and its own worktree. They run at the same time, at most `factory.maxParallelReviews` for one run (default 5). The run still takes one place of `maxParallelRuns`, so up to `maxParallelRuns` × `maxParallelReviews` review agents can be at work on the machine.
- **All must approve.** SpecSmelter waits for every review of the round and writes one comment with all verdicts on the pull request, a refusal first, and a short one on the ticket. If one of them has blocking findings, all findings go back to the implementer together, as one of the `reviewRounds`.
- **After a fix, all matching reviews run again**, also those that had approved: the fix may break what they accepted.
- **Nothing is skipped silently.** An agent file that is missing on the base branch or cannot be used, or a review that ends without a result, sends the ticket to `needs-human`. `specsmelter check` finds such files before that.
- **Agents cannot change what judges them.** The agent files are protected paths, and the version of the base branch counts.

Every review costs tokens in every round. Let CI check what a script can check: linters, tests, a comparison of the API description. It costs no tokens and always gives the same answer. Add a review for what needs judgement, and give it `paths`, so that it runs only where it helps.

### Releasing a spec

`ready-for-agent` on the parent issue, or on the backlog item in Azure Boards, releases the whole spec. The sub-issues or tasks need no signal of their own.

- **What it covers.** The open tickets that are linked below the spec when SpecSmelter sees the signal. SpecSmelter lists them in a comment on the spec and replaces the signal with `agent-running`.
- **Tickets added later do not start.** Nobody has released them. Set `ready-for-agent` on the spec again to take them in. That also starts tickets again that are in `needs-info`; runs that are under way or wait in `needs-human` stay as they are.
- **A single ticket.** `ready-for-agent` on one ticket starts only that ticket. Use it to release part of a spec, or to start a stuck ticket afresh.
- **Only links count.** A sub-issue or child link needs rights on the repository. A text like `Part of #12` does not release anything, because anybody can write that into a new issue on a public repository.
- **The text you saw.** When somebody outside `authorizedUsers` changes a ticket after the release, it goes to `needs-info` instead of starting. When they change the spec, no further ticket of it starts. Read the text again, then set the signal again. With `requireSpecApproval`, the time of `spec-approved` counts for the spec. With an empty list, this applies to people without rights on the repository.
- **A spec without tickets is a ticket itself.** It needs acceptance criteria. This is meant for small work. If you forget to cut a large spec into tickets, one agent gets all of it.
- **Stop.** Close the spec, and no further ticket starts. Running ones go on; cancel them in the dashboard. Closing or unlinking a single ticket leaves out that one.

The spec shows `needs-human` when none of its tickets can go on without a person. When all are through, SpecSmelter removes the signal and lists the results. It does not close the spec.

### States and signals

| State | Signal on the ticket | Meaning |
|---|---|---|
| Ready | `ready-for-agent` | Set by a person, or by the skill they work with: start this ticket, or all tickets of this spec. |
| Claimed | `agent-claimed` | Intake passed; workspace being prepared. |
| Running | `agent-running` | Agent implements, repairs or fixes; gates run, if there are any. |
| Review | `agent-review` | Draft pull request open; independent review running. |
| Published | `pr-published` | Pull request ready to merge; SpecSmelter follows it. |
| Done | none | Merged. |
| NeedsInfo | `needs-info` | The ticket is not ready; see the comment. |
| NeedsHuman | `needs-human` | Agent stuck, limit hit or a decision needed. |
| Cancelled | none | Stopped by a person or superseded. |

People can set three more labels or tags. SpecSmelter reads them and never sets them:

| Signal | On | Meaning |
|---|---|---|
| `auto-merge` | spec or ticket | May be merged automatically when every rule passes. On a spec it covers all its tickets. |
| `do-not-merge` | spec, ticket or pull request | Never merge this automatically. |
| `accept-findings` | ticket | The reviews [refused the change](#when-the-reviews-refuse-a-change) in every round; go on with it anyway. |

All names are configurable under `signals:`. The allowed transitions are fixed in [`StateMachine.cs`](src/SpecSmelter.Core/Domain/StateMachine.cs).

## When the reviews refuse a change

A review is the judgement of a language model. It can be wrong, or stricter than you want. When blocking findings are left after the last round (`reviewRounds`), the ticket gets `needs-human`, and the comment lists them. Then you have three ways:

- **Accept the findings.** Set `accept-findings` on the ticket. SpecSmelter publishes the pull request at the next poll, and from there it goes the usual way: a person merges it, or SpecSmelter does when the project allows it, `auto-merge` is set and the [rules](#automatic-merging) pass.
- **Merge it yourself.** Mark the pull request as ready and merge it. SpecSmelter then finishes the ticket.
- **Change the ticket or the spec** and set `ready-for-agent` again. A fresh run starts.

What `accept-findings` means exactly:

- **It replaces the approval of the reviews, nothing else.** A red CI still stops the change. When CI becomes green for the same commit, SpecSmelter goes on by itself.
- **It counts only after the refusal.** A label that was there before does not count, because nobody knew the findings then. SpecSmelter says so on the ticket; remove the label and set it again. The same holds when the reviews refuse a later change of the same pull request.
- **It counts for one commit.** If somebody pushed to the pull request in the meantime, SpecSmelter leaves it to people.
- **Who may set it** follows the same rule as for `auto-merge`: the people in `authorizedUsers`, or without a list everybody who may set labels or tags. On GitHub that includes people with the triage role, who may not merge themselves. With `autoMerge.mode: on` and no list they can have a refused change merged, so set a list if that is not what you want.
- **It is on record.** A comment on the pull request and one on the ticket say who accepted which findings.

If you accept the findings of one review again and again, that review is probably too strict. Correct its file under `.agents/agents/`.

## After the pull request is published

A published pull request is often not finished yet: CI fails, a reviewer asks for a change, or another merge causes a conflict. SpecSmelter gives such work back to the agent, which already knows the change:

| What happens | What SpecSmelter does |
|---|---|
| A CI check fails | Waits until all checks have ended, then sends the names and logs of the failed ones. |
| A person requests changes or comments on the code | Waits until there is no new comment for three minutes, then sends them all at once. |
| A comment in the conversation starts with `/agent` | Sends it. Other comments in the conversation stay between people. |
| The pull request conflicts with the base branch | Lets the agent merge the base branch and resolve the conflict. When another merge causes the next conflict, it does so again. |
| A person pushes to the branch | Stays out of it from then on. |

Only people in `authorizedUsers` reach the agent this way; without a list, everybody with rights on the repository. Every follow-up goes through the gates, CI and a new review. After `pullRequestRounds` follow-ups (default 3, `0` switches them off) the ticket goes to `needs-human`. Rounds that only resolve a conflict count on their own, up to `conflictRounds` (default 5): with several open pull requests every merge can cause the next conflict, and that is no mistake of the agent.

## Automatic merging

By default people merge. A project can let SpecSmelter merge small, well-tested changes. Whether it may do so is decided by fixed rules, not by a language model.

```yaml
# factory.yaml
autoMerge:
  mode: shadow      # off (default), shadow or on
```

**Start with `shadow`.** SpecSmelter then writes on every pull request whether it would merge it, and why not, but merges nothing. `specsmelter stats` counts how often the rules passed, and how often people then sent the change back or closed it. When that number stayed at zero for about 20 pull requests, switch to `on`.

These rules always apply:

1. A person released the change: they set `auto-merge` on the ticket or on its spec. If there is a list of `authorizedUsers`, only those people count; without one, everybody who may set labels or tags can have code merged. The spec speaks only for tickets that are linked below it; a ticket that just names the spec in its text (`Part of #12`) needs the signal itself. SpecSmelter reads from the history who set it. Nobody set `do-not-merge`, and the ticket still belongs to the same spec.
2. The worktree check, the gates if there are any, and the independent review are green for exactly the commit that is merged. A person can [accept the findings](#when-the-reviews-refuse-a-change) of a review that is not. That also covers the fix rounds until then (`maxFixRounds`) and a reviewer who asked for a person.
3. CI is green on that commit, at least one check really ran, and every check that ran on an earlier commit ran again. A repository without CI gets no automatic merges. If your workflows skip draft pull requests, let them also run on `ready_for_review`.
4. The change was tested together with the current base branch, and the base branch is not red. If the base branch moved on, SpecSmelter merges it into the branch and tests again first.
5. No review thread is open, and nobody requested changes. No review of this change asked for a person, unless a person then accepted its findings.
6. The branch rules of GitHub or Azure DevOps allow it. If they ask for an approval by a person, the pull request waits for it.

These are yours to set:

| Setting | Default | |
|---|---|---|
| `maxChangedLines` | `300` | Added plus deleted lines. |
| `maxFixRounds` | `1` | How often the agent may have needed a correction. |
| `sensitivePaths` | dependencies, project files, migrations, auth, Dockerfiles | A change here needs a person. Your list replaces the built-in one. `protectedPaths` always count as well. |
| `testPaths`, `allowDeletedTests` | usual test folders, `false` | Deleting a test needs a person. |
| `requireDifferentReviewModel` | `true` | The general review ran on another model. Set a `model` for both agents. Reviewers of your own may use any model. |
| `method` | `squash` | `squash`, `merge` or `rebase`. |

If a rule says no, the pull request waits for a person, and one comment names the reasons. Without `auto-merge` on the ticket or spec there is no comment; that is the normal case.

SpecSmelter merges one pull request of a project at a time. When several are ready, the one that waits longest is brought up to date with the base branch, tested and merged; the others wait for their turn, so CI does not run for nothing. One that is up to date already does not have to wait for its turn. As soon as one is merged, the next one follows in the same round. So the time between two merges is about the time that your CI takes. After a merge SpecSmelter watches CI on the base branch. Meanwhile the next pull request already takes in the new base branch, so both are tested at the same time; it is merged only when both are green. If it turns red before the result of the base branch is known, the agent does not start yet, because the failure may come from there. If the base branch is the reason, SpecSmelter takes in the repaired one and tests again.

A host sometimes refuses a merge only because it comes at the wrong moment, for example while it still works on the one before. SpecSmelter then looks at the pull request again and repeats the request, up to five times, before it tells a person. If the answer to a merge gets lost, nothing else is merged until it is clear what happened.

Hosts show a check only when it starts, so a pull request that looks green may still get more of them. SpecSmelter therefore collects which checks to expect. It merges as soon as all of these are there and everything is green:

- the checks that ran on an earlier commit of the same pull request, or else those of the last three merged pull requests (GitHub),
- the checks that the branch rules require (GitHub). They have to run in any case; after 30 minutes without them a person is asked. This needs a token that can read check runs; with a fine-grained token GitHub itself refuses a merge without them.

When it knows none, or one of them does not start, it waits two minutes after the push. After a merge it does the same with the checks on the base branch. Only the names come from other pull requests; whether a change is good is decided by its own checks. A check that is completely new and starts late can be missed; let the branch rules require it if that must never happen. On Azure DevOps SpecSmelter knows only the earlier commits of the same pull request.

If the base branch turns red, automatic merging switches itself off for the project and tells you on the ticket. Repair the branch, then switch it on again with `specsmelter resume --project <name>`.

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
- [T3 Code](https://t3.codes) with its service running (recommended; not needed with the `headless` runner)
- the tools your gates call, for example the .NET SDK
- `gh` (GitHub) or `az` (Azure DevOps) if you want SpecSmelter to borrow their login
- a git identity (`user.name`, `user.email`), because agents commit

## Commands

| Command | What it does |
|---|---|
| `specsmelter init [PATH] [--user LOGIN] [--branch NAME] [--yes]` | Prepare a repository in your clone: `factory.yaml` and labels. Safe to run again. |
| `specsmelter add [PATH or URL] [--branch NAME] [--headless]` | Bring a repository into the factory on this machine. A running factory takes it over without a restart. `--headless` writes the first machine config for a factory without T3 Code. |
| `specsmelter remove <NAME>` | Take a repository out of the factory on this machine. Refuses while it has open runs. |
| `specsmelter demo [PATH] [--count N] [--failing N] [--no-auto-merge] [--yes]` | Try the factory: create N tiny, independent tickets on GitHub (default 3) and release them. `--failing N` adds N that a review refuses every time, until the factory needs a person. At most 50 in one call. |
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
| `specsmelter logs [-n N] [-f]` | Show or follow the factory log. See [The log](#the-log). |
| `specsmelter config init\|path\|show\|edit\|validate` | Manage the config file. `path` lists every folder SpecSmelter uses. |
| `specsmelter version` | Version, runtime and folders. |

Every command takes `-c|--config <file>` to use another config file.

### The log

`specsmelter logs -f` shows what the factory does. With `up --foreground`, and in a container, the same lines are on the screen.

| `logging.level` | In the log |
|---|---|
| `info` (default) | one line per project and poll (tickets that are ready, open runs, what waits and why), every step of a run, every change on the tracker and the git host, commands that take longer than 10 seconds |
| `debug` | also every command with its exit code and every request with its status |
| `warn` | only warnings and errors |

`SPECSMELTER_LOG_LEVEL=debug specsmelter up` looks closer for one start, without a change of the config. The log never holds tokens, the environment of a command, its input or its output. The file is `logs/specsmelter.log` in the state folder; at 5 MB a new one begins, and five old ones are kept.

## Configuration

Project settings belong into `factory.yaml` in the repository; `specsmelter init` writes it. This section describes the machine config and all keys.

SpecSmelter keeps the machine config in the user config folder of your system and its state (run store, logs, run files) in the user state folder:

| System | Config file | State |
|---|---|---|
| Linux | `$XDG_CONFIG_HOME/specsmelter/config.yaml` (default `~/.config/specsmelter/`) | `$XDG_STATE_HOME/specsmelter/` (default `~/.local/state/specsmelter/`) |
| Windows | `%APPDATA%\SpecSmelter\config.yaml` | `%LOCALAPPDATA%\SpecSmelter\` |
| macOS | `~/Library/Application Support/SpecSmelter/config.yaml` | `~/Library/Application Support/SpecSmelter/state/` |

Overrides: `SPECSMELTER_CONFIG` (config file), `SPECSMELTER_CONFIG_DIR`, `SPECSMELTER_STATE_DIR`, `SPECSMELTER_LOG_LEVEL`, or `--config` on the command line. `specsmelter config show` prints the effective config: the machine config, the `factory.yaml` of each repository and all defaults.

**How the two files work together.** An entry under `projects:` in the machine config needs only the repository:

```yaml
projects:
  - repository:
      url: https://github.com/you/shop.git   # where to clone from, if the folder is missing
      localPath: ~/git/shop                  # without it, SpecSmelter keeps its own clone
```

`factory.yaml` holds the rest, with the same keys as a project entry (`gates`, `reviews`, `authorizedUsers`, `autoMerge`, `agents`, ...) at the top level. A key that the machine config sets wins over the same key in `factory.yaml`; a list replaces the whole list. Owner, name and base branch come from the git remote if no file names them. `enabled`, `repository.localPath`, `repository.url`, `repository.remote` and the API addresses can only be set in the machine config, so a repository cannot send your token to another server. The same goes for owner, name and project if they are not those of the git remote, for example when the tickets live in another repository. An empty key sets nothing. If a project names only a part of an agent, the rest comes from the machine config.

A complete machine config that sets everything itself, with one GitHub and one Azure DevOps project:

```yaml
server:
  bind: 127.0.0.1        # keep it on loopback; see the security model
  port: 7878
  publicHost: localhost  # the host name or IP address in all links to SpecSmelter and T3 Code

factory:
  pollIntervalSeconds: 60
  maxParallelRuns: 2
  runTimeoutMinutes: 60
  gateTimeoutMinutes: 20
  repairRounds: 2        # red gate or red CI on the draft -> back to the agent, at most this often
  checksWaitMinutes: 60  # wait this long for CI on the draft before publishing; 0 = do not wait
  reviewRounds: 3        # review with blocking findings -> fix round
  maxParallelReviews: 5  # review agents at once for one run, if the project names several reviews
  pullRequestRounds: 3   # red CI or feedback after publishing; 0 = off, also for conflicts
  conflictRounds: 5      # how often the agent resolves a conflict of one pull request
  usageLimitWaitMinutes: 30  # an agent at its usage limit: wait this long, then try again
  usageLimitRetries: 20      # after this many tries in a row, ask a person
  failuresBeforePause: 3 # circuit breaker per project
  shadowMode: false
  branchPrefix: specsmelter/
  implementSkill: .agents/skills/implement/SKILL.md   # used if it exists in the repo
  cleanupWorktrees: true

runner:
  kind: t3               # t3 (recommended) or headless
  t3:
    executable: t3
    port: 3773           # where the web page of T3 Code listens, for links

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

- **Spec and tickets:** an issue with sub-issues in the same repository; [Specs and tickets](#specs-and-tickets) describes what they need. An issue that only names its parent in the body, for example `Parent: #12` or `Part of #12`, needs `ready-for-agent` itself; the agent still gets the parent as its spec.
- **Token:** a fine-grained token on the target repositories with *Issues: read and write*, *Pull requests: read and write*, *Contents: read and write*, *Actions: read* and *Commit statuses: read*, or the login of `gh`. `specsmelter init` or the running factory creates the labels. The optional board mirror needs board access on top; see [below](#optional-a-github-projects-board).

The pull request body says `Closes #<ticket>`, so the merge closes the ticket.

### Optional: a GitHub Projects board

The factory works with issues and labels. A GitHub Projects board is optional, and there are two ways to use one. You can combine them.

**Let GitHub collect the issues (no SpecSmelter setting).** The board adds issues by itself:

1. Open the board, then *⋯ → Workflows → Auto-add to project*.
2. Choose the repository and a filter, for example `is:issue is:open`, or `is:issue label:ready-for-agent` for released work only.
3. *Enable* the workflow.

From then on, every new or updated issue that matches the filter lands on the board, including specs and tickets that a skill created. Issues that existed before are not added; add them once by hand (*Add item*, type `#`, pick the repository). The number of auto-add workflows per board depends on your GitHub plan; on the free plan expect one.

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

## Azure DevOps setup

- **Spec and tickets:** an item of the requirement category (Product Backlog Item, User Story, Issue or Requirement, depending on the process) with work items of `taskType` below it; [Specs and tickets](#specs-and-tickets) describes what they need and how a skill creates them.
- **Token:** a PAT with *Work Items: read and write*, *Code: read and write* and *Build: read*, or `az login` (SpecSmelter asks `az` for an Entra token).
- **Repository:** Azure Repos in the same project (`repository.kind: azure-repos`), or a GitHub repository.

- **CI:** the build and status policies of the base branch, and statuses on the pull request. Automatic merging needs at least one of them.

Tags are written read-merge-write with a revision check, so a parallel edit by a person is not overwritten. Commits carry `AB#<id>`, which links them to the work item.

## T3 Code and the agents

T3 Code is the recommended runner, and `specsmelter add` writes it into the first config. The factory runs headless only if you decide so: when `add` asks because T3 Code is missing, with `specsmelter add --headless`, or later under `runner.kind`. Where nobody can be asked, for example in a script, the config names T3 Code, and `specsmelter check` fails until it is installed or `runner.kind` is changed. With the `t3` runner, every agent run is a T3 Code thread:

```text
t3 thread start <repo> - --title "<project> #12 <title>" --worktree origin/main \
   --branch specsmelter/12-add-greeting-endpoint-a3f9 --json --provider claudeAgent --model claude-opus-5-5 < brief
```

T3 Code creates the worktree, runs the agent and keeps the thread. You see every run in T3 Code, can read along, answer questions and steer. SpecSmelter follows the thread with `t3 thread show --json` and sends follow-ups (gate logs, review findings, answers from the ticket) with `t3 thread send`. Each repository must be a T3 Code project; SpecSmelter registers it with `t3 project add` if needed (`runner.t3.autoAddProjects`).

T3 Code fetches the remote itself before it creates a worktree. If git has no login for the repository on that machine, for example on a server where only SpecSmelter has a token, every run fails with "Workspace preparation failed". Do not give T3 Code the token, because the agents would have it too. Switch the fetch off instead: set `"newWorktreesStartFromOrigin": false` in `~/.t3/userdata/settings.json` and restart T3 Code. SpecSmelter fetches before every run, so the worktrees still start from the current base branch.

**Links to T3 Code** lead to the T3 Code of this machine, not to its hosted web app. They go through SpecSmelter (`http://localhost:7878/t3/...`): it asks T3 Code for a new one-time token and sends the browser on, so you land in the thread signed in, with one click. The *T3 Code* button of the dashboard opens the start page the same way. Links on tickets and pull requests work alike and hold no token. If people reach the factory from other machines, set `server.publicHost` to its host name or IP address; without it, all links say `localhost`. T3 Code itself must listen there too (`t3 serve --host 0.0.0.0`), on `runner.t3.port`.

A ticket has one thread for its implementation. Red gates, review findings, red CI and your comments on the pull request go to that thread, so the agent keeps what it knows. Every review gets a thread of its own, because it has to look with fresh eyes. SpecSmelter settles a review thread as soon as the verdict is there, and the thread of the implementation when the pull request is merged or the run is cancelled. Settled threads leave the active list of T3 Code; they are not deleted, and the links to them keep working. A thread that waits for you stays in the list.

T3 Code cannot be told from outside to stop a thread. If you cancel a run or it times out, SpecSmelter asks you on the ticket to stop the thread, and keeps its run slot occupied until it ends.

The `headless` runner works without T3 Code, but you cannot watch or steer a running agent: you see its questions and results on the ticket and in the dashboard. `specsmelter check` therefore shows a warning if T3 Code is missing, which stops nothing. SpecSmelter creates the worktrees itself and starts the agent CLI directly (`claude -p`, `opencode run`, `copilot -p`, `codex exec`). Follow-ups start a new process in the same worktree, also after a restart. With Claude Code it also reports tokens and cost, which `specsmelter stats` shows; the other agents and T3 Code report none.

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

`blocker` and `major` findings block; `minor` and `nit` are posted on the pull request only. `criteria` names the proof for each acceptance criterion; it is in the pull request, and the reviewer checks it. `discoveries` are problems outside the ticket. With several reviews, each writes its own file in its own worktree. With `needsPerson` the reviewer says why a person should look before the merge; it can only stop an automatic merge, never cause one. `.specsmelter/` is excluded from git in every worktree. If the repository has `.agents/skills/implement/SKILL.md` (or the paths you configure), the brief tells the agent to follow it.

## Dashboard and API

The dashboard (default <http://127.0.0.1:7878/>) shows the pipeline with counts per state, what waits for a person, every active run on a line of its own with its steps, what happens now, why, and what comes next, for a run in review every review of the round with its state, agent and thread, projects with their health, the live event stream, recent runs and the result of `check`. Click a run to open its page (address `/#run/<run id>`, which you can bookmark or send to a colleague): what happens now, the summary of the agent, the reviews, the history, links to ticket, thread and pull request, and the log files. It stays up to date while it is open; `Esc` goes back. Poll, pause, resume and cancel work from the page.

### Factory view

*Factory view* in the top bar replaces the dashboard with an animated factory floor (address `/#factory`, for example for a screen on the wall). It is optional and only for looking: it shows the same runs, live.

![Factory view](docs/factory.png)

- Every slot of the factory (`maxParallelRuns`) is a lane with a bench, a CI gate and a review table. A free slot is an agent that sleeps.
- The floor has the size of the factory. A review table has a seat for every review agent that may work there at once: as many as `maxParallelReviews` allows, and no more than the project with the most reviews has. The parking area for pull requests and the desk for tickets that need you grow when more tickets arrive, and shrink again later. The view draws up to 40 lanes with 15 seats each; it says how many runs are beyond that.
- Every ticket is a box with its number. It stands where the state of its run says, and travels when the state changes: from the queue through the intake to a bench, on to CI and the reviewers, back to the bench if they found something, to *Published* until the merge, and then on the shelf.
- Tickets that need you stand at the front, with a question mark for `needs-info` and an exclamation mark for `needs-human`. A person at the barrier waves when a pull request waits for your merge.
- A ticket fills up step by step. The level stands for the step the run is in, not for how much work is left.
- Click a ticket for the page of its run. Drag to move, scroll to zoom, `0` shows everything again, `Esc` goes back to the dashboard.

The view needs WebGL 2. It stands still when the system asks for reduced motion.

### API

The same data is available as JSON:

| Endpoint | |
|---|---|
| `GET /api/health` | Liveness and version. |
| `GET /api/status` | Factory, projects, counts, signals, and the progress of each open run. |
| `GET /api/runs?scope=open` / `?limit=50` | Open or recent runs. |
| `GET /api/runs/{id}` | One run with events and file list. |
| `GET /api/runs/{id}/files/{name}` | A brief or gate log of the run. |
| `GET /api/metrics?days=30` | The numbers behind `specsmelter stats`. |
| `GET /api/checks?refresh=true` | Prerequisite checks. |
| `GET /api/config` | Effective config as YAML. |
| `GET /api/events` | Server-sent events. |
| `POST /api/poll`, `/api/pause`, `/api/resume`, `/api/lanes/{project}/resume`, `/api/runs/{id}/cancel`, `/api/shutdown` | Actions; need the `X-SpecSmelter-Token` header. |

`GET /t3` and `GET /t3/threads/{environment}/{thread}` open T3 Code with a new sign-in token.

The control token is created at every start and stored in `daemon.json` in the state folder, readable only by your user.

## Security model

An agent that writes code and runs it is powerful. SpecSmelter limits what can go wrong, but it does not replace isolation:

- **Run it on a machine or account set up for it.** Agents and gates execute code from the agent's branch. With the headless runner, the `claude` harness runs with `--dangerously-skip-permissions`. A VM, a container host or a separate user account keeps your personal files and credentials out of reach.
- **Agents get no tracker or push credentials.** SpecSmelter pushes with its own token. Git gets it for one command through the environment, so it is neither in a config file nor in the process list, and git hooks are off for that command. The variables that hold SpecSmelter's tokens are removed from the environment of agents and gates.
- **This is no wall between accounts.** Agents and gates run under the same account as SpecSmelter. A program that looks for them can read the files of that account, such as `~/.config/specsmelter/env` or the login of `gh`. So run the factory under an account of its own, without your personal logins, and give its token rights on the target repositories only.
- **Ticket text is untrusted.** Hidden content blocks intake; the text is cleaned and fenced in the brief.
- **Spec and tickets:** an item of the requirement category (Product Backlog Item, User Story, Issue or Requirement, depending on the process) with work items of `taskType` below it; [Specs and tickets](#specs-and-tickets) describes what they need and how a skill creates them.
- **Who can merge to the base branch controls the gates.** `factory.yaml` names commands that run on the factory's machine. Protect the base branch, and let the factory work only on repositories whose maintainers you trust with that machine.
- **Agents do not change their own gates.** Changes to protected paths stop the run before anything is pushed.
- **Two keys before a person looks:** the project's own checks, in CI or as gates, and an independent review, or [several](#several-reviews) if the project asks for them.
- **Merging needs a person's word.** People merge, or release a change for [automatic merging](#automatic-merging). SpecSmelter merges exactly the tested commit, never approves a pull request and never bypasses a branch rule.
- **The dashboard binds to loopback.** Actions need the control token; requests must name a loopback host or `server.publicHost` (against DNS rebinding); a strict Content Security Policy applies. On a network bind, other machines get a read-only dashboard.
- **Whoever can open the dashboard can sign in to T3 Code.** Its links hand out a token without asking who clicks, and T3 Code can run commands on the machine. SpecSmelter has no login of its own yet. So before you make the dashboard reachable from other machines, by `server.bind` or a proxy, let only people you trust through, for example with a VPN.
- **Budgets:** parallel runs, parallel reviews, run timeout, repair, review and follow-up rounds, waits for usage limits, circuit breaker.

## Development

```bash
dotnet build SpecSmelter.slnx
dotnet test --solution SpecSmelter.slnx
dotnet format SpecSmelter.slnx --verify-no-changes
dotnet run --project src/SpecSmelter.Cli -- up --foreground
```

To try a change together with T3 Code and Claude Code, start the [test environment in Docker](docker/README.md).

Layout:

```text
src/SpecSmelter.Core/        engine, state machine, trackers, runners, gates, run store (no UI)
  Domain/                    states, transitions, run record, result files
  Engine/                    FactoryEngine (the loop), intake check, briefs, script gate, merge rules, metrics
  Setup/                     what `specsmelter init` and `add` find and write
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

- Polling only; webhooks are not used.
- One factory per repository, on one machine. Run records do not move between machines. The runner interface is ready for isolated backends (containers, pods), none is implemented.
- The T3 provider id for GitHub Copilot is assumed to be `copilot`; set `harnesses.copilot.t3Provider` to the id in your T3 Code settings.
- No license has been chosen yet.
