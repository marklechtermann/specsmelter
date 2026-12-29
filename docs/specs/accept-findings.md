# Spec: A person accepts what the reviews refused

Status: implemented. The README describes it under "When the reviews refuse a change".

## Problem

When the reviews still have blocking findings after the last round, the ticket goes to `needs-human`. A person who found the change good had only one way: mark the pull request as ready and merge it by hand. That skips what SpecSmelter checks before a merge (CI for exactly this commit, the current base branch, one merge at a time), and nothing says who decided against the review. A comment on the ticket had no effect.

## Solution

A new inbound signal, `accept-findings`, on the ticket. It replaces the missing approval of the reviews for the refused commit. The pull request is published and goes on like any other.

## User stories

1. As a maintainer, I overrule a review that is wrong or too strict, without leaving the tracker.
2. As a maintainer, I see on the ticket what I would accept before I decide.
3. As somebody who merges, I see on the pull request that the reviews did not approve it, and who accepted that.
4. As the owner of a project, I can rely on CI, the branch rules and `do-not-merge` also for accepted changes.

## Decisions

- **A signal, not a comment.** SpecSmelter would have to interpret free text, and no language model decides anything inside it. The tracker's history says who set a label and when.
- **Only after the refusal.** The signal counts when it was set after the run went to `needs-human`. Otherwise people could put it on every ticket in advance, and the reviews would mean nothing. SpecSmelter never removes the signal, because it belongs to people; an old one simply does not count for a later refusal.
- **Only for the refused commit.** The run record keeps the commit and the change by content (`ReviewRefusal`). A newer commit on the pull request makes the signal void. Taking in the base branch keeps the acceptance as long as the change itself stays the same, as with an approval.
- **Who may set it.** The same rule as for the other signals: with `authorizedUsers` only those people, without a list everybody whom the tracker lets set it. The maintainer decided against making the list mandatory here.
- **CI still counts.** Red CI stops the publishing, and SpecSmelter says so once. It does not send the change back to the agent, because the acceptance would then be void. While CI runs again, SpecSmelter waits, at most `checksWaitMinutes`.
- **Automatic merging.** `auto-merge` is still needed, and all rules apply, with two exceptions that follow from the decision itself. A reviewer who asked for a person got one. And the fix rounds until the refusal do not count against `maxFixRounds`: a change that was refused in the last of three rounds has two of them, more than the default limit of one, so it could never be merged otherwise.
- **On record.** The ticket and the pull request get a comment with the name of the person and the accepted findings; the one on the ticket links to the other.

## Out of scope

- Accepting single findings.
- Accepting findings before the last round.
- Reviews that cannot be overruled. A project that needs this can protect the branch with a rule on the host.

## Acceptance criteria

- The comment for `needs-human` lists the blocking findings and names the three ways a person has.
- With the signal, the pull request is published at the next poll, and no agent starts.
- With `auto-merge` and passing rules, SpecSmelter merges it; without, it waits for a person.
- The signal has no effect when it was set before the refusal, by somebody who is not allowed to, for another commit, on a closed pull request or while CI is red. The ticket says why, once.
- The comments and the dashboard never say that a review approved an accepted change.
