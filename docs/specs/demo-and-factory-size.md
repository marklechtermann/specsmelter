# Spec: Demos of any size, with tickets that need a person, and a factory view that grows

Status: implemented. The README describes the features under "Try it with a demo" and "Factory view".

## Problem

`specsmelter demo` created exactly three tickets that write `test1.txt` to `test3.txt`, and refused to start while one of them was open. Three things were missing:

- Several demos at once, or one with more tickets, to see the factory under load.
- A way to see what happens when the factory needs a person. Every ticket of the demo went through.
- A factory view that shows all of it. It drew at most 12 lanes, 3 reviewers per lane, 8 published pull requests and 6 tickets that need a person, whatever the factory was allowed to do.

## Solution

`--count N` sets how many tickets go through to the merge (default 3). `--failing N` adds tickets that a review refuses in every round, so that they end in `needs-human`. Demos may overlap. The floor of the factory view is computed from the limits of the factory and from its open runs.

## User stories

1. As a new user, I call `specsmelter demo` twice in a row and get six tickets that do not get in each other's way.
2. As a maintainer, I create as many tickets as I need to see how the factory behaves with full slots and a queue.
3. As a maintainer, I create tickets that surely end with a person, so that I can try out and show that part.
4. As a person whose ticket needs me, I read on the ticket which ways I have.
5. As a viewer, I see every slot and every possible reviewer of my factory, and every ticket that waits.

## Decisions

### Tickets and files

- A new ticket takes the lowest file number that no open ticket of a demo uses. The titles of the open issues say which ones are in use. Files of finished demos are used again, so a repository does not fill up.
- One call creates at most 50 tickets. Every one costs tokens, and a larger number is more likely a typing error.
- `--failing` comes on top of `--count`. `--count 0` is allowed together with it.

### Tickets that fail

- The refusal comes from a named review of the project, `demo-refuse`, with `paths: ['refused*.txt']`. The engine has no special case for demos and no switch that decides a verdict. The review can only refuse, so a forgotten entry lets nothing through.
- The review needs a reason that no fix can remove. A wrong format would not do: the implementer repairs it, and the second round approves. The rule is therefore that the time in the file is at most five seconds old. Between the commit and the start of a review lie the push and the start of an agent, so the rule can be checked and is never met.
- The ticket says that the refusal is intended, and asks the implementer to write the time again in each round instead of reporting `blocked`. The run then uses all its review rounds.
- A language model gives the verdict, as in every review. If it approved against its instructions, the change would go through. This has not happened in the trial runs, but it is not impossible.
- The demo writes the review into the clone, and the person commits it, as with the other settings.

### Settings before a start

The factory reads changed project settings every five minutes. Somebody who pushed the review and started the demo right afterwards could have seen a ticket pass without it. The factory now also reads the settings before it starts a ticket. This holds for every project and every setting: whoever pushes a gate and then releases a ticket means that ticket too.

### What a person can do

- The comment for `needs-human` named only a fresh run. When the run has an open pull request, it now also says that a person can mark it as ready and merge it.
- A comment such as "you may merge this" does not merge anything: SpecSmelter does not interpret free text. The signal `accept-findings` does it, see [accept-findings.md](accept-findings.md).

### Factory view

- Lanes: `maxParallelRuns`, or more when more runs are in them.
- Seats per review table: the smaller one of `maxParallelReviews` and the number of reviews of the project with the most. The status of the API has both, `maxParallelReviews` and `reviews` per project. Five seats are in a row; the lanes move apart for more rows.
- Lamps per review table: one for each review.
- Parking area and desk grow in blocks when tickets need them, and shrink late, so that the floor does not move with every ticket.
- Tickets keep their place when the floor changes, also those on their way.
- The camera shows the whole floor beside the texts. On a very large floor the list of events makes room.
- The view draws up to 40 lanes with 15 seats, 48 published pull requests and 30 tickets that need a person. It counts what is beyond that.

## Out of scope

- A demo for Azure Boards.
- Tickets that fail in another way, for example with red CI or a question of the agent.

## Acceptance criteria

- `specsmelter demo` creates three tickets, also while an earlier demo is open, and no two open tickets write into the same file.
- `--count` and `--failing` create exactly the numbers that were asked for. Negative numbers, no ticket at all and more than 50 are refused before anything is created.
- The first call with `--failing` adds the review to `factory.yaml` without changing anything else in the file, or says what to add by hand.
- A ticket of `--failing` ends in `needs-human` after `reviewRounds` rounds, and its pull request is not published.
- When a person merges that pull request, the run is done.
- A ticket that is released right after a change of the settings starts with the new settings.
- The factory view shows a lane for every slot, a seat for every possible review agent, and every open run, and adapts while it is open.
