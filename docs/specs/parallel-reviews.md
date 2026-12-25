# Spec: Several independent reviews per pull request

Status: implemented. The README describes the feature under "Several reviews".

## Problem

SpecSmelter started one independent review per round. A project that wants a second look with a special focus, for example at its web API or its frontend, had one way: `factory.reviewSkill` names a skill that tells the review agent to start subagents. That has three gaps:

- A language model decides which reviews run. SpecSmelter cannot tell whether one was left out.
- The setting is in the machine config, so a laptop and a server can review the same repository differently.
- A missing skill file is skipped without a word.

A quality gate must not depend on that. The project should name its reviews, and SpecSmelter should start them, wait for all of them and act on the result.

## Solution

A project lists additional reviews in `factory.yaml`:

```yaml
reviews:
  - name: web-api
    skill: .agents/skills/web-api-review/SKILL.md
    paths: [src/Api/]
  - name: frontend
    skill: .agents/skills/frontend-review/SKILL.md
    paths: [src/Web/, '**/*.css']
  - name: security
    skill: .agents/skills/security-review/SKILL.md   # no paths: runs for every change
```

The review that exists today stays and always runs. It is called `general` and checks the change against the ticket and the spec. After a green script gate, SpecSmelter compares the changed files with `paths` and starts every review that matches, each as its own agent with fresh context and its own worktree. The pull request is published only when all of them approve. Otherwise the findings of all reviews go to the implementer in one fix round.

What a script can check (build, tests, linters, breaking changes of an API description) still belongs in `gates`. They run first and use no tokens.

## User stories

1. As a maintainer, I name the reviews of my project in the repository, so that every factory applies the same ones.
2. As a maintainer, I limit a review to certain paths, so that a change of the backend does not pay for a frontend review.
3. As a maintainer, I can rely on it that a pull request was not published while a review that applies to it is missing.
4. As a reviewer, I see on the pull request which reviews ran, for which commit, and which one a finding comes from.
5. As an implementing agent, I get all findings of a round together, so that I do not fix one review and break another.
6. As the owner of a machine, I limit how many review agents run at once for one ticket.

## Decisions

### Settings

- `reviews` is a project setting. As with every project setting, the same key in the machine config wins.
- `name` and `skill` are required. `name` uses lower-case letters, digits and `-`, is unique within the project and is not `general`.
- `skill` is a relative path of a file inside the repository.
- `paths` uses the same rules as `protectedPaths`: prefixes, file names or globs. Without `paths` the review runs for every change.
- Every skill file named in `reviews` is a protected path, whatever `protectedPaths` says, just like `factory.yaml` itself. A `SKILL.md` stands for its whole folder, which holds the files it refers to. An agent cannot change the review that judges it.
- `factory.reviewSkill` keeps its meaning and applies to the `general` review only.
- `factory.maxParallelReviews` in the machine config limits the review agents that run at once for one run. The default is 5. The run keeps one run slot, however many reviews it has. The upper limit of review agents on a machine is therefore `maxParallelRuns` times `maxParallelReviews`.

### Which reviews run

- SpecSmelter decides this in plain code when a review round starts, from the complete change against the base branch, not only from the last commit. A moved file counts with its old and its new path. The list is stored in the run record.
- Each round selects again and starts all matching reviews, also those that approved before. A verdict is about one commit; a fix for one review can break what another one accepted. This costs tokens, and `reviewRounds` limits it.
- Follow-ups after publishing, and a new review before an automatic merge, use the same rules.

### Verdict

- The round is approved when every review approves by the rules that exist today: no blocking finding, and not "changes" without any finding.
- SpecSmelter waits for all reviews of the round, also when one of them already has blocking findings. The implementer then gets everything at once.
- Findings are put together without a judgement by a model. Two reviews may report the same problem; it is then listed twice, each with the name of its review.
- A round counts once against `reviewRounds` and once in the statistics, however many reviews it has.
- A review that ends without a readable result is never an approval. The run goes to `needs-human`, and the reason names the review.
- The reviewer reads the skill as it is on the base branch. A skill file that is missing there stops the run in the same way, before any review of the round starts.
- `needsPerson` from any review stops an automatic merge, as today.

### Brief

- `general` keeps its brief. A named review gets its own: read and follow the skill, judge only that field, leave the acceptance criteria to `general`. The rules about untrusted text, severities, the result file and not changing anything are the same for all.
- A review sees the earlier findings of the same name, not those of the others.

### State

- Each review of a round has its own entry in the run record: name, skill, agent, thread, worktree, process, result, and its state for usage limits and lost processes. Nothing about it is kept only in memory.
- While one review waits for a usage limit, no other starts, because all use the same agent.
- The state machine and the signals do not change. The ticket is in `agent-review` while any review of the round is open.

### Principles

The design keeps the principles in `AGENTS.md`. The selection and the combined verdict are plain code (1), the entries survive a restart (9), `maxParallelReviews` is a new explicit budget (10), and the reviews are read from the base branch (11). Principle 7 becomes stricter: the second key is now every review that applies.

## Out of scope

- Another harness or model per review. All reviews use `agents.review`.
- Optional reviews that only advise.
- Removing duplicate findings.
- Running only the reviews that had findings after a fix.
- Moving `signals`, `reviewRounds` or `reviewSkill` to `factory.yaml`.

## Tickets

| | Ticket | Blocked by |
|---|---|---|
| 1 | Keep the reviews of a round as a list in the run record | - |
| 2 | Read and check `reviews` from `factory.yaml` | - |
| 3 | Run all matching reviews and combine their verdicts | 1, 2 |
| 4 | Handle interruptions for each review | 3 |
| 5 | Show every review in the dashboard and the command line | 3 |
| 6 | Document `reviews` and offer it in `init` | 4, 5 |

### 1. Keep the reviews of a round as a list in the run record

The run record has single fields for the one review (`ReviewThreadId`, `ReviewWorktreePath`, `ReviewProcess` and others). Replace them by a list with one entry per review. The list has exactly one entry, `general`, for now. Nothing changes for people.

#### Acceptance criteria

- The engine starts, watches and cleans up the review through its entry in the list, and the existing engine tests pass without a change of what they expect.
- An open run that an older version stored during a review continues after the update: its review is taken over as `general` and is not started a second time.
- A stored run that has ended can still be read and shows its reviews.
- Used tokens are counted once per agent turn, separately for each entry.

### 2. Read and check `reviews` from `factory.yaml`

The settings are read, merged and validated. They have no effect on runs yet.

#### Acceptance criteria

- `reviews` is read from `factory.yaml`; the same key in the machine config replaces it.
- An invalid, missing, reserved or repeated name is reported as a mistake that names the project and the entry.
- A missing `skill`, an absolute path and a path that leads out of the repository are reported as mistakes.
- Every skill file named in `reviews` is a protected path, also when the project sets its own `protectedPaths`.
- `factory.maxParallelReviews` is read from the machine config, is 5 by default and must be at least 1.
- `specsmelter check` reports a skill file that does not exist on the base branch.

### 3. Run all matching reviews and combine their verdicts

After a green script gate, SpecSmelter selects the reviews, starts them within the limit and acts on the combined result.

#### Acceptance criteria

- `general` always runs; a named review runs when it has no `paths` or when a changed, deleted or moved file matches them.
- No more than `maxParallelReviews` reviews of a run work at the same time; the others start as soon as one ends.
- The pull request is published only when every selected review approved the same commit.
- When one or more reviews have blocking findings, SpecSmelter waits for the rest and sends all findings to the implementer in one fix round, each with the name of its review. The round counts once against `reviewRounds`.
- After a fix, the reviews are selected again from the complete change, and all of them run.
- A missing skill file or a review without a readable result leads to `needs-human` with the name of the review, and never to a published pull request.
- The pull request gets one comment per round with the verdict and the findings of each review, and `needsPerson` from any of them stops an automatic merge.

### 4. Handle interruptions for each review

With several agents at work, one can fail while the others go on.

#### Acceptance criteria

- After a restart in the middle of a round, finished reviews keep their result, running ones are found again and only missing ones are started.
- When starting one of several reviews fails, the ones already started are not started again.
- A usage limit or a lost process affects only the review it hits; it starts again within the existing limits, and finished reviews are not repeated.
- Cancelling a run, the run timeout and the move to `needs-human` stop every review agent that still works.
- When some of these agents cannot be stopped, all of them are remembered, and the run keeps its slot until the last one ends.
- The worktrees of all reviews are removed after the round, as far as `cleanupWorktrees` allows it.

### 5. Show every review in the dashboard and the command line

#### Acceptance criteria

- The run details in the dashboard list every review of the current round with name, state, verdict and a link to its thread.
- `specsmelter show <run>` lists the same reviews.
- Earlier rounds show the findings together with the name of the review they come from.
- `specsmelter stats` counts rounds until publishing, not single reviews, and keeps the numbers of older runs.
- Names and findings are written into the page as text, never as HTML.

### 6. Document `reviews` and offer it in `init`

#### Acceptance criteria

- The README explains `reviews` with an example, says which checks belong in `gates` instead, and says what additional reviews cost.
- The README describes the default and the effect of `maxParallelReviews`, and that `reviewSkill` applies to `general` only.
- `specsmelter init` writes a commented example of `reviews` into a new `factory.yaml`, and the file stays valid when the example is uncommented.
- The machine config template contains `maxParallelReviews`.
- Principle 7 and principle 10 in `AGENTS.md` name the additional reviews and their limit.
