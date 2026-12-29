// SpecSmelter dashboard. Plain DOM, no dependencies, no innerHTML: every value from the
// trackers (titles, questions, comments) is untrusted and only ever set as text.
"use strict";

const STAGES = [
  { key: "ready", label: "Ready", sub: "waiting in trackers" },
  { key: "claimed", label: "Claimed", sub: "intake passed" },
  { key: "running", label: "Running", sub: "agent at work" },
  { key: "review", label: "Review", sub: "CI and reviews" },
  { key: "published", label: "Published", sub: "PR waits for merge" },
  { key: "done", label: "Done", sub: "merged" },
];

const STATE_LABEL = {
  ready: "ready", claimed: "claimed", running: "running", review: "review", published: "published",
  done: "done", needsinfo: "needs-info", needshuman: "needs-human", cancelled: "cancelled",
};

const PHASE_LABEL = {
  intake: "Checking the ticket",
  preparing: "Preparing the worktree",
  implementing: "Agent is implementing",
  awaitinganswer: "Waiting for an answer",
  gating: "Running the script gate",
  repairing: "Repairing after a red check",
  openingpullrequest: "Opening the draft pull request",
  waitingforchecks: "CI is testing the change",
  reviewing: "Independent review",
  fixing: "Fixing review findings",
  publishing: "Publishing the pull request",
  waitingformerge: "Waiting for the merge",
  waitingforlimit: "Waiting for the agent's usage limit",
  followingup: "Working on CI, feedback or a conflict",
};

const STEP_LABEL = { todo: "not started", active: "now", done: "done", person: "needs a person" };

const BUSY_PHASES = new Set(["intake", "preparing", "implementing", "gating", "repairing", "openingpullrequest", "waitingforchecks", "reviewing", "fixing", "publishing", "followingup"]);
const OPEN_STATES = new Set(["ready", "claimed", "running", "review", "published", "needsinfo", "needshuman"]);

const state = { token: null, status: null, openRuns: [], history: [], drawerRun: null, drawerFile: null, online: false, events: [] };

// ---------- helpers ----------

function el(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (value === null || value === undefined || value === false) continue;
    if (key === "class") node.className = value;
    else if (key === "text") node.textContent = value;
    else if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else if (key.startsWith("--")) node.style.setProperty(key, value);
    else node.setAttribute(key, value === true ? "" : String(value));
  }
  for (const child of children.flat(Infinity)) {
    if (child === null || child === undefined || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

const $ = (id) => document.getElementById(id);
const norm = (s) => String(s || "").toLowerCase();

function safeUrl(url) {
  try {
    const parsed = new URL(url, location.href);
    return parsed.protocol === "http:" || parsed.protocol === "https:" ? parsed.href : null;
  } catch {
    return null;
  }
}

function link(url, text) {
  const href = safeUrl(url);
  if (!href) return el("span", { class: "sub", text: text });
  return el("a", { href, target: "_blank", rel: "noopener noreferrer", onclick: (e) => e.stopPropagation(), text });
}

// Threads open through this page, which signs the browser in to T3 Code. Older runs still hold a link to T3's hosted app.
function threadLink(url, text) {
  const thread = /\/threads\/[^/?#]+\/[^/?#]+$/.exec(url);
  return link(thread ? "/t3" + thread[0] : "/t3", text);
}

function ago(iso) {
  if (!iso) return "never";
  const seconds = (Date.now() - new Date(iso).getTime()) / 1000;
  if (seconds < 0) return "in " + span(-seconds);
  return span(seconds) + " ago";
}

function span(seconds) {
  seconds = Math.max(0, Math.round(seconds));
  if (seconds < 60) return seconds + "s";
  if (seconds < 3600) return Math.floor(seconds / 60) + "m " + (seconds % 60) + "s";
  if (seconds < 86400) return Math.floor(seconds / 3600) + "h " + Math.floor((seconds % 3600) / 60) + "m";
  return Math.floor(seconds / 86400) + "d " + Math.floor((seconds % 86400) / 3600) + "h";
}

function clock(iso) {
  const d = new Date(iso);
  return d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
}

function stamp(iso) {
  const d = new Date(iso);
  return d.toLocaleString([], { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
}

function stateChip(s) {
  const key = norm(s);
  return el("span", { class: "state s-" + key, text: STATE_LABEL[key] || key });
}

function rounds(used, max, label) {
  const boxes = [];
  for (let i = 0; i < Math.max(max, used); i++) boxes.push(el("span", { class: "round" + (i < used ? " used" : "") }));
  return el("span", { class: "rounds", title: `${label} ${used} of ${max}` }, el("span", { text: label + " " }), boxes);
}

function percent(value) {
  return value === null || value === undefined ? "–" : Math.round(value * 100) + " %";
}

function money(usd) {
  return usd === null || usd === undefined ? null : "$" + Number(usd).toFixed(2);
}

function usageText(u) {
  if (!u) return null;
  const tokens = `${(u.inputTokens + u.cachedInputTokens).toLocaleString("en-US")} tokens in, ${u.outputTokens.toLocaleString("en-US")} out`;
  return [tokens, money(u.costUsd)].filter(Boolean).join(", ");
}

/** What a published pull request waits for, in one line. */
function mergeNote(r) {
  if (r.pullRequestNote) return r.pullRequestNote;
  const a = r.autoMerge;
  if (!a) return null;
  if (a.merged) return "Merged by SpecSmelter.";
  const verdict = norm(a.verdict);
  if (verdict === "passed") return "Every rule for automatic merging passed.";
  return (verdict === "waiting" ? "Automatic merge waits: " : "A person merges: ") + a.reasons.join(" ");
}

/** Where the run is: the steps, what happens now and why, and what comes next. */
function progressView(r) {
  const p = state.status && state.status.progress && state.status.progress[r.runId];
  if (!p) return null;
  const wait = p.until ? [p.until, "at most "] : p.atNextPoll && !p.looksOften && !state.status.paused ? [state.status.nextPollAt, "next check in at most "] : null;
  return el("div", { class: "progress" + (p.needsPerson ? " needs-person" : "") },
    el("ol", { class: "steps" }, p.steps.map((s) =>
      el("li", { class: "step step-" + norm(s.state), title: `${s.name}: ${STEP_LABEL[norm(s.state)]}`, "aria-current": norm(s.state) === "active" || norm(s.state) === "person" ? "step" : null }, s.name))),
    el("dl", { class: "now-next" },
      el("dt", { text: "Now" }),
      el("dd", {},
        el("div", { class: "now" }, p.needsPerson ? null : el("span", { class: "spinner" }),
          el("div", {}, el("strong", { text: p.now }), " ",
            wait ? el("span", { class: "sub countdown", "data-until": wait[0], "data-before": wait[1], text: countdownText(wait[0], wait[1]) })
              : p.looksOften ? el("span", { class: "sub", text: "checked every few seconds" }) : null)),
        p.detail ? el("div", { class: "sub", text: p.detail }) : null,
        r.lastError ? el("div", { class: "warn problem", title: r.lastError, text: "The last try failed, SpecSmelter tries again: " + r.lastError }) : null),
      p.reviews ? [el("dt", { text: "Reviews" }), el("dd", {}, reviewList(p.reviews))] : null,
      p.next ? [el("dt", { text: "Next" }), el("dd", { text: p.next })] : null));
}

/** Every review of the round on a line of its own: what it does now, who does it, and its thread. */
function reviewList(reviews) {
  return el("ul", { class: "reviews" }, reviews.map((v) => {
    const [mark, tone, text] = {
      running: [el("span", { class: "spinner" }), "running", "running"],
      approved: ["✓", "ok", v.findings ? `approved, ${v.findings} small ${v.findings === 1 ? "finding" : "findings"}` : "approved"],
      refused: ["✗", "err", v.findings ? `refused, ${v.findings} ${v.findings === 1 ? "finding" : "findings"}` : "refused"],
      usagelimit: ["‖", "warn", "usage limit, next try "],
      waiting: ["○", "sub", "waits to start"],
    }[norm(v.state)] || ["", "sub", v.state];
    return el("li", { class: "review review-" + norm(v.state) },
      el("span", { class: "review-mark " + tone, "aria-hidden": "true" }, mark),
      el("span", { class: "review-name", title: v.name, text: v.name }),
      el("span", { class: "review-state " + tone }, text,
        v.until ? el("span", { class: "countdown", "data-until": v.until, "data-before": "in ", text: countdownText(v.until, "in ") }) : null),
      el("span", { class: "review-agent sub", title: v.agent, text: v.agent }),
      v.threadLink ? threadLink(v.threadLink, "thread") : null);
  }));
}

function countdownText(iso, before) {
  const seconds = (new Date(iso).getTime() - Date.now()) / 1000;
  return seconds <= 0 ? "any moment" : before + span(seconds);
}

function toast(message, isError) {
  const node = $("toast");
  node.textContent = message;
  node.className = "toast" + (isError ? " error" : "");
  node.hidden = false;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => (node.hidden = true), 3500);
}

async function getJson(path) {
  const response = await fetch(path, { cache: "no-store" });
  if (!response.ok) throw new Error(`${path}: ${response.status}`);
  return response.json();
}

async function action(path, button) {
  if (button) button.disabled = true;
  try {
    if (!state.token) state.token = (await getJson("/api/session")).token;
    if (!state.token) throw new Error("Read-only: actions work only from the machine the factory runs on.");
    const response = await fetch(path, { method: "POST", headers: { "X-SpecSmelter-Token": state.token, "Content-Type": "application/json" }, body: "{}" });
    const body = await response.json().catch(() => ({ message: response.statusText }));
    toast(body.message || response.statusText, !response.ok);
    await refresh();
  } catch (error) {
    toast(error.message, true);
  } finally {
    if (button) button.disabled = false;
  }
}

// ---------- rendering ----------

function renderHeader(s) {
  const pill = $("state-pill");
  if (!state.online) {
    pill.className = "pill pill-error";
    pill.textContent = "offline";
    return;
  }
  if (s.paused) { pill.className = "pill pill-paused"; pill.textContent = "paused"; }
  else if (s.shadowMode) { pill.className = "pill pill-shadow"; pill.textContent = "shadow mode"; }
  else { pill.className = "pill pill-running"; pill.textContent = "running"; }

  $("meta").textContent = `v${s.version} · pid ${s.pid} · ${s.host} · ${s.projects.length} project(s)`;
  $("btn-t3").hidden = s.runner !== "t3";
  $("btn-pause").textContent = s.paused ? "Resume" : "Pause";
  $("btn-pause").title = s.paused ? "Take new tickets again" : "Stop taking new tickets";
  $("sig-approved").textContent = s.signals.specApproved;
  $("sig-ready").textContent = s.signals.ready;
  $("sig-merge").textContent = s.signals.autoMerge;
  $("footer-version").textContent = `SpecSmelter ${s.version}`;
  $("footer-config").textContent = s.configFile;
  document.title = (s.activeRuns > 0 ? `(${s.activeRuns}) ` : "") + "SpecSmelter";
}

function renderStats(s) {
  $("slots-used").textContent = s.activeRuns;
  $("slots-max").textContent = s.maxParallelRuns;
  $("slots-bar").style.width = Math.min(100, (100 * s.activeRuns) / Math.max(1, s.maxParallelRuns)) + "%";
  $("done-count").textContent = countOf(s, "done");
  $("runner").textContent = s.runner === "t3" ? "T3 Code" : s.runner;
  $("uptime").textContent = "up " + span(s.uptimeSeconds);
  $("last-poll").textContent = "last poll " + ago(s.lastPollAt) + ` · every ${s.pollIntervalSeconds}s`;
  tickCountdown();
}

function tickCountdown() {
  for (const node of document.querySelectorAll("[data-until]")) node.textContent = countdownText(node.dataset.until, node.dataset.before);
  const s = state.status;
  if (!s) return;
  if (s.paused) { $("next-poll").textContent = "paused"; return; }
  const seconds = (new Date(s.nextPollAt).getTime() - Date.now()) / 1000;
  $("next-poll").textContent = seconds <= 0 ? "now" : span(seconds);
}

function countOf(s, key) {
  for (const [k, v] of Object.entries(s.counts || {})) if (norm(k) === key) return v;
  return 0;
}

function renderPipeline(s) {
  const readyInTrackers = s.projects.reduce((sum, p) => sum + (p.readyCount || 0), 0);
  const nodes = STAGES.map((stage) => {
    const count = stage.key === "ready" ? readyInTrackers : countOf(s, stage.key);
    return el("div", { class: "stage" + (count > 0 ? " lit" : ""), "--stage-color": `var(--${stage.key})` },
      el("div", { class: "stage-count", text: count }),
      el("div", { class: "stage-name", text: stage.label }),
      el("div", { class: "stage-sub", text: stage.sub }));
  });
  $("pipeline").replaceChildren(...nodes);

  const back = [
    { key: "needsinfo", label: s.signals.needsInfo, sub: "ticket is not ready" },
    { key: "needshuman", label: s.signals.needsHuman, sub: "agent stuck or limit hit" },
    { key: "cancelled", label: "cancelled", sub: "stopped by a person" },
  ].map((r) => {
    const count = countOf(s, r.key);
    return el("div", { class: "return" + (count > 0 && r.key !== "cancelled" ? " lit" : ""), "--stage-color": `var(--${r.key})` },
      el("b", { text: count }), el("span", {}, el("span", { class: "tag", text: r.label }), " " + r.sub));
  });
  $("returns").replaceChildren(...back);
}

function renderAttention(runs) {
  const waiting = runs.filter((r) => ["needsinfo", "needshuman"].includes(norm(r.state)));
  $("attention-card").hidden = waiting.length === 0;
  $("attention").replaceChildren(...waiting.map((r) =>
    el("div", { class: "attention", "--sc": `var(--${norm(r.state)})`, onclick: () => openRun(r.runId) },
      stateChip(r.state),
      el("div", {},
        el("div", {}, el("strong", { text: `${r.project} ${r.workItemId}` }), " ", r.workItemTitle),
        el("div", { class: "attention-question", text: r.question || r.lastError || "See the ticket comment." }),
        el("div", { class: "run-links" },
          r.workItemUrl ? link(r.workItemUrl, "ticket") : null,
          r.pullRequestUrl ? link(r.pullRequestUrl, `PR #${r.pullRequestNumber ?? ""}`) : null,
          r.threadLink ? threadLink(r.threadLink, "agent thread") : null)),
      el("div", { class: "attention-since", text: ago(r.waitingSince || r.updatedAt) }))));
}

function renderActive(runs, s) {
  const active = runs.filter((r) => !["needsinfo", "needshuman"].includes(norm(r.state)));
  $("active-hint").textContent = active.length ? `${active.length} run(s) in flight` : "";
  if (active.length === 0) {
    const reason = s.paused ? "The factory is paused. Resume it to take new tickets."
      : s.projects.length === 0 ? "No projects yet. Run 'specsmelter add' in your repository."
      : `Nothing in flight. Label a spec or a ticket "${s.signals.ready}" and it shows up here after the next poll.`;
    $("active").replaceChildren(el("div", { class: "empty", text: reason }));
    return;
  }

  $("active").replaceChildren(...active.map((r) => {
    const phase = norm(r.phase);
    const st = norm(r.state);
    const progress = progressView(r);
    return el("div", { class: "run", "--sc": `var(--${st})`, onclick: () => openRun(r.runId) },
      el("div", { class: "run-what" },
        el("div", { class: "run-top" }, stateChip(r.state), el("span", { class: "run-id", text: r.runId })),
        el("div", { class: "run-title", text: r.workItemTitle || "(untitled)" }),
        el("div", { class: "run-ticket", text: `${r.project} · ${r.workItemId}` })),
      el("div", { class: "run-now" },
        progress || el("div", { class: "run-phase" },
          BUSY_PHASES.has(phase) ? el("span", { class: "spinner" }) : null,
          el("span", { text: PHASE_LABEL[phase] || r.phase })),
        !progress && phase === "waitingforlimit" && r.retryAt ? el("div", { class: "run-note", text: "Next try " + ago(r.retryAt) }) : null,
        !progress && st === "published" && mergeNote(r) ? el("div", { class: "run-note", text: mergeNote(r) }) : null),
      el("div", { class: "run-side" },
        el("div", { class: "run-meta" },
          el("span", { text: [r.harness, r.model].filter(Boolean).join(" ") || "" }),
          el("span", { text: "started " + ago(r.startedAt || r.createdAt) })),
        el("div", { class: "run-meta" },
          rounds(r.repairRound, s.repairRounds, "repair"),
          rounds(r.reviewRound, s.reviewRounds, "review"),
          r.publishedAt && s.pullRequestRounds ? rounds(r.pullRequestRound, s.pullRequestRounds, "follow-up") : null),
        el("div", { class: "run-links" },
          r.threadLink ? threadLink(r.threadLink, "agent thread") : null,
          ...(reviewsShown(r) ? [] : r.currentReviews || []).filter((v) => v.threadLink).map((v) => threadLink(v.threadLink, reviewLabel(r, v) + " thread")),
          r.pullRequestUrl ? link(r.pullRequestUrl, `PR #${r.pullRequestNumber ?? ""}`) : null,
          r.workItemUrl ? link(r.workItemUrl, "ticket") : null)));
  }));
}

/** Whether the progress of the run lists its reviews, with their threads. */
function reviewsShown(r) {
  const p = state.status && state.status.progress && state.status.progress[r.runId];
  return !!(p && p.reviews);
}

function reviewLabel(r, v) {
  return r.currentReviews.length > 1 ? v.name : "review";
}

function reviewState(v) {
  if (v.result) return v.result.verdict;
  if (v.retryAt) return "waits for the usage limit, next try " + ago(v.retryAt);
  return v.threadId ? "at work" : "waits to start";
}

function renderNotices(s) {
  const waiting = s.projects.filter((p) => p.enabled && p.settingsWarning);
  $("notices").hidden = waiting.length === 0;
  $("notices").replaceChildren(...waiting.map((p) =>
    el("div", { class: "callout callout-warn" },
      el("strong", { text: `${p.name}: the project settings need you` }),
      el("div", { text: p.settingsWarning }),
      el("div", { class: "sub", text: "The factory looks again at every poll. This note goes away by itself." }))));
}

function renderProjects(s) {
  if (s.projects.length === 0) {
    $("projects").replaceChildren(el("div", { class: "empty" }, "No projects yet. Run ", el("code", { text: "specsmelter add" }), " in your repository."));
    return;
  }

  const rows = s.projects.map((p) => {
    let health;
    if (!p.enabled) health = el("span", { class: "sub", text: "disabled" });
    else if (p.lanePaused) health = el("span", {}, el("span", { class: "warn", text: "lane paused " }),
      el("button", { class: "btn btn-small", onclick: (e) => action(`/api/lanes/${encodeURIComponent(p.name)}/resume`, e.currentTarget), text: "Resume" }));
    else if (p.lastError) health = el("span", { class: "err", title: p.lastError, text: p.lastError.length > 70 ? p.lastError.slice(0, 69) + "…" : p.lastError });
    else if (p.settingsProblem) health = el("span", { class: "warn", title: p.settingsProblem, text: "old settings in use: " + p.settingsProblem });
    else health = el("span", { class: "ok", text: p.lastPollAt ? "polled " + ago(p.lastPollAt) : "waiting for first poll" });

    const merge = p.autoMergeOff
      ? el("span", {}, el("span", { class: "warn", title: p.autoMergeOff, text: "switched off " }),
        el("button", { class: "btn btn-small", onclick: (e) => action(`/api/lanes/${encodeURIComponent(p.name)}/resume`, e.currentTarget), text: "Resume" }),
        el("div", { class: "sub", text: p.autoMergeOff }))
      : el("span", { text: { on: "automatic", shadow: "people (shadow mode)" }[p.autoMerge] || "people" });

    return el("tr", {},
      el("td", {}, el("strong", { text: p.name }), el("div", { class: "sub", text: p.localPath }),
        el("div", { class: p.settingsWarning ? "warn" : "sub", title: p.settingsWarning, text: "settings: " + (p.settingsSource || "machine config") + (p.settingsWarning ? ", see the note above" : "") })),
      el("td", {}, link(p.trackerUrl, p.trackerTarget), el("div", { class: "sub", text: (p.tracker === "azure-devops" ? "Azure Boards" : "GitHub Issues") + (p.board ? ` + board (${p.board})` : "") })),
      el("td", {}, el("span", { text: p.repository }), el("div", { class: "sub", text: `${p.repositoryKind} · ${p.baseBranch}` })),
      el("td", {}, el("span", { text: p.implement.harness }), el("span", { class: "sub", text: " → " + p.review.harness }),
        el("div", { class: "sub", text: p.gates.length ? p.gates.join(", ") : "no gates" })),
      el("td", {}, merge),
      el("td", {}, el("strong", { text: p.readyCount }), p.waiting.map((w) => el("div", { class: "sub", text: w }))),
      el("td", {}, health));
  });

  $("projects").replaceChildren(el("table", {},
    el("thead", {}, el("tr", {}, ["Project", "Tracker", "Repository", "Agents / gates", "Merge", "Ready", "Health"].map((h) => el("th", { text: h })))),
    el("tbody", {}, rows)));
}

function renderMetrics(metrics) {
  $("metrics-card").hidden = metrics.length === 0;
  const hours = (h) => (h === null || h === undefined ? "–" : span(h * 3600));
  $("metrics").replaceChildren(el("table", {},
    el("thead", {}, el("tr", {}, ["Project", "Runs", "Merged", "Merge rate", "Reviews until published", "Time to PR / merge", "Usage", "Automatic merge rules"].map((h) => el("th", { text: h })))),
    el("tbody", {}, metrics.map((m) => el("tr", {},
      el("td", {}, el("strong", { text: m.project })),
      el("td", {}, m.runs, el("div", { class: "sub", text: `${m.open} open` })),
      el("td", {}, m.merged, el("div", { class: "sub", text: `${m.mergedAutomatically} automatically` })),
      el("td", {}, percent(m.mergeRate), el("div", { class: "sub", text: `${m.notMerged} not merged` })),
      el("td", {}, m.reviewsToPublish ? m.reviewsToPublish.toFixed(1) : "–", el("div", { class: "sub", text: `${percent(m.firstReviewRate)} with the first one` })),
      el("td", {}, `${hours(m.hoursToPublish)} / ${hours(m.hoursToMerge)}`, el("div", { class: "sub", text: "median" })),
      el("td", {}, usageText(m.usage) || "not reported", m.costPerMerge ? el("div", { class: "sub", text: `${money(m.costPerMerge)} per merge` }) : null),
      el("td", {}, m.autoMergePassed ? `passed for ${m.autoMergePassed}` : "–", m.autoMergePassed ? el("div", { class: "sub", text: `wrong for ${m.autoMergeWrong}` }) : null))))));
}

function renderHistory(runs) {
  if (runs.length === 0) {
    $("history").replaceChildren(el("div", { class: "empty", text: "No runs yet." }));
    return;
  }

  $("history").replaceChildren(el("table", {},
    el("thead", {}, el("tr", {}, ["Run", "Ticket", "State", "Rounds", "Agent", "Updated", "Links"].map((h) => el("th", { text: h })))),
    el("tbody", {}, runs.map((r) => el("tr", { class: "clickable", onclick: () => openRun(r.runId) },
      el("td", {}, el("span", { class: "mono", text: r.runId }), el("div", { class: "sub", text: r.project })),
      el("td", {}, el("span", { text: `${r.workItemId} ` }), el("span", { text: r.workItemTitle })),
      el("td", {}, stateChip(r.state)),
      el("td", { class: "sub", text: `${r.repairRound} / ${r.reviewRound}` }),
      el("td", { class: "sub", text: r.harness || "–" }),
      el("td", { class: "sub", text: ago(r.updatedAt) }),
      el("td", {}, el("span", { class: "run-links" },
        r.pullRequestUrl ? link(r.pullRequestUrl, `PR #${r.pullRequestNumber ?? ""}`) : null,
        r.workItemUrl ? link(r.workItemUrl, "ticket") : null)))))));
}

function renderChecks(data) {
  const icon = { ok: ["✔", "ok"], warn: ["!", "warn"], fail: ["✘", "err"], skip: ["–", "sub"] };
  const nodes = [];
  let group = null;
  for (const r of data.results) {
    if (r.category !== group) {
      group = r.category;
      nodes.push(el("div", { class: "check-group", text: group }));
    }
    const [symbol, cls] = icon[norm(r.status)] || ["?", "sub"];
    nodes.push(el("div", { class: "check" },
      el("span", { class: cls, text: symbol }),
      el("div", {},
        el("div", { text: r.name }),
        el("div", { class: "check-detail", text: r.detail }),
        r.hint && norm(r.status) !== "ok" ? el("div", { class: "check-hint", text: "→ " + r.hint }) : null)));
  }
  $("checks").replaceChildren(...nodes);
  const failed = data.results.filter((r) => norm(r.status) === "fail").length;
  const warned = data.results.filter((r) => norm(r.status) === "warn").length;
  $("checks-hint").textContent = `${failed} failed, ${warned} warning(s), checked ${ago(data.checkedAt)}`;
}

// ---------- run drawer ----------

async function openRun(runId) {
  state.drawerRun = runId;
  state.drawerFile = null;
  $("drawer").classList.add("open");
  $("drawer").setAttribute("aria-hidden", "false");
  await renderDrawer();
}

function closeDrawer() {
  state.drawerRun = null;
  $("drawer").classList.remove("open");
  $("drawer").setAttribute("aria-hidden", "true");
}

async function renderDrawer() {
  const runId = state.drawerRun;
  if (!runId) return;
  let detail;
  try {
    detail = await getJson(`/api/runs/${encodeURIComponent(runId)}`);
  } catch (error) {
    $("drawer-body").replaceChildren(el("div", { class: "callout callout-error", text: error.message }));
    return;
  }
  if (state.drawerRun !== runId) return;

  const r = detail.run;
  $("drawer-kicker").textContent = `${r.runId} · ${r.project} ${r.workItemId}`;
  $("drawer-title").textContent = r.workItemTitle || "(untitled)";

  const kv = el("dl", { class: "kv" });
  const add = (key, value) => { if (value) kv.append(el("dt", { text: key }), el("dd", {}, value)); };
  add("State", el("span", {}, stateChip(r.state), el("span", { class: "sub", text: "  " + (PHASE_LABEL[norm(r.phase)] || r.phase) })));
  add("Ticket", r.workItemUrl ? link(r.workItemUrl, `${r.workItemId} ${r.workItemTitle}`) : r.workItemId);
  add("Parent spec", r.parentId);
  add("Branch", r.branch ? el("code", { text: r.branch }) : null);
  add("Worktree", r.worktreePath ? el("code", { text: r.worktreePath }) : null);
  add("Implementer", [r.harness, r.model].filter(Boolean).join(" ") + (r.runner ? ` via ${r.runner}` : ""));
  add("Reviewer", [r.reviewHarness, r.reviewModel].filter(Boolean).join(" "));
  add("Rounds", `repair ${r.repairRound}, review ${r.reviewRound}, follow-up ${r.pullRequestRound}, conflicts ${r.conflictRound || 0}`);
  add("Script gate", r.gateSummary);
  add("Agent thread", r.threadLink ? threadLink(r.threadLink, r.threadId || r.threadLink) : r.threadId);
  add("Pull request", r.pullRequestUrl ? link(r.pullRequestUrl, `#${r.pullRequestNumber ?? ""} ${r.pullRequestUrl}`) : null);
  add("Merge", mergeNote(r));
  add("Usage", usageText(r.usage));
  add("Created", stamp(r.createdAt));
  add("Finished", r.finishedAt ? stamp(r.finishedAt) : null);

  const parts = [progressView(r), kv].filter(Boolean);
  if (r.question) parts.push(el("div", { class: "callout callout-warn", text: r.question }));
  if (r.lastError) parts.push(el("div", { class: "callout callout-error", text: r.lastError }));
  if (r.summary) parts.push(el("div", {}, el("div", { class: "section-title", text: "Agent summary" }), el("div", { class: "callout", text: r.summary })));

  const list = (title, items) => {
    if (items && items.length) parts.push(el("div", {}, el("div", { class: "section-title", text: title }), el("ul", { class: "plain" }, items.map((i) => el("li", {}, i)))));
  };
  list("Acceptance criteria", (r.proofs || []).map((p) => [el("span", { text: p.criterion }), el("div", { class: "sub", text: p.proof || "no proof given" })]));
  if (!reviewsShown(r)) list("Current round of reviews", (r.currentReviews || []).map((v) => [
    el("strong", { text: v.name + " " }), reviewState(v),
    v.harness ? el("span", { class: "sub", text: " " + [v.harness, v.model].filter(Boolean).join(" ") }) : null,
    v.threadLink ? el("span", {}, " ", threadLink(v.threadLink, "thread")) : null]));
  list("Reviews", (r.reviews || []).map((v) => [
    el("strong", { text: `${v.number}. ${v.name}: ${v.verdict} ` }), v.summary,
    v.findings.map((f) => el("div", { class: "sub", text: f })),
    v.needsPerson ? el("div", { class: "warn", text: "Asks for a person: " + v.needsPerson }) : null]));
  list("Noticed outside the ticket", r.discoveries);

  if (OPEN_STATES.has(norm(r.state))) {
    parts.push(el("div", {}, el("button", {
      class: "btn btn-danger",
      text: "Cancel run",
      onclick: (e) => {
        if (confirm(`Cancel ${r.runId}? The factory removes its labels from the ticket.`)) action(`/api/runs/${encodeURIComponent(r.runId)}/cancel`, e.currentTarget).then(renderDrawer);
      },
    })));
  }

  parts.push(el("div", {}, el("div", { class: "section-title", text: "History" }),
    el("ol", { class: "timeline" }, detail.events.map((e) => el("li", { "--sc": e.to ? `var(--${norm(e.to)})` : null },
      el("div", { class: "when", text: `${stamp(e.at)} · ${e.kind}` }),
      e.from ? el("div", {}, stateChip(e.from), " → ", stateChip(e.to)) : null,
      el("div", { text: e.message }))))));

  if (detail.logs.length) {
    const viewer = el("pre", { class: "log", text: "Pick a file." });
    const buttons = detail.logs.map((file) => el("button", {
      class: "btn btn-small file-btn" + (file === state.drawerFile ? " active" : ""),
      text: file,
      onclick: async (e) => {
        state.drawerFile = file;
        for (const b of buttons) b.classList.toggle("active", b === e.currentTarget);
        await loadFile(r.runId, file, viewer);
      },
    }));
    parts.push(el("div", {}, el("div", { class: "section-title", text: "Files and logs" }), el("div", { class: "files" }, buttons)), viewer);
    if (state.drawerFile) loadFile(r.runId, state.drawerFile, viewer);
  }

  $("drawer-body").replaceChildren(...parts);
}

async function loadFile(runId, file, viewer) {
  viewer.textContent = "Loading…";
  try {
    const response = await fetch(`/api/runs/${encodeURIComponent(runId)}/files/${encodeURIComponent(file)}`, { cache: "no-store" });
    viewer.textContent = response.ok ? await response.text() : `Could not load ${file}: ${response.status}`;
    viewer.scrollTop = viewer.scrollHeight;
  } catch (error) {
    viewer.textContent = error.message;
  }
}

// ---------- live events ----------

function addEvent(e, fresh) {
  state.events = [...state.events, e].slice(-4);
  if (factory) factory.event(e);
  const list = $("events");
  const item = el("li", { class: `ev-${norm(e.level)}` + (fresh ? " new" : "") },
    el("span", { class: "ev-time", text: clock(e.at) }),
    el("span", { class: "ev-kind", text: e.kind }),
    el("span", { class: "ev-msg", text: e.message }));
  if (e.runId) {
    item.classList.add("clickable");
    item.addEventListener("click", () => openRun(e.runId));
  }
  list.prepend(item);
  while (list.children.length > 200) list.lastElementChild.remove();
}

function connectEvents() {
  const source = new EventSource("/api/events");
  let initial = true;
  source.onopen = () => {
    $("live-dot").classList.add("on");
    $("events").replaceChildren();
    initial = true;
    setTimeout(() => (initial = false), 500);
  };
  source.onmessage = (message) => {
    let e;
    try { e = JSON.parse(message.data); } catch { return; }
    addEvent(e, !initial);
    if (!initial) {
      scheduleRefresh();
      if (e.runId && e.runId === state.drawerRun) renderDrawer();
    }
  };
  source.onerror = () => $("live-dot").classList.remove("on");
}

// ---------- factory view ----------

// The same runs as an animated factory floor, in place of the dashboard. The address says which one is
// open (#factory), so it can be bookmarked and the back button works. The code is loaded on first use.
let factory = null;

async function showView() {
  const open = location.hash === "#factory";
  document.body.classList.toggle("factory-open", open);
  $("factory").hidden = !open;
  $("btn-factory").textContent = open ? "Dashboard" : "Factory view";
  $("btn-factory").href = open ? "#" : "#factory";
  $("btn-factory").title = open ? "Back to the dashboard (Esc)" : "Show the runs as an animated factory floor";
  if (open && !factory) {
    try {
      const { createFactory } = await import("/factory.js");
      if (!factory) {
        factory = createFactory({ root: $("factory"), el, openRun, describe: shortPhase });
        state.events.forEach(factory.event);
        factory.update(state);
      }
    } catch (error) {
      $("factory").replaceChildren(el("div", { class: "factory-panel" }, el("h2", { class: "factory-headline", text: "The factory view does not work here" }), el("div", { class: "factory-sub", text: error.message })));
      return;
    }
  }
  if (factory) factory.show(location.hash === "#factory");
}

/** What happens to a run, in a few words. */
function shortPhase(r) {
  const s = norm(r.state);
  if (s === "published") {
    const p = state.status && state.status.progress && state.status.progress[r.runId];
    return p && p.needsPerson ? "waits for your merge" : "waits for the merge";
  }
  return { needsinfo: "needs an answer", needshuman: "needs a person", done: "merged" }[s] || {
    preparing: "preparing", implementing: "implementing", gating: "gates", repairing: "repairing", openingpullrequest: "draft PR", waitingforchecks: "CI",
    reviewing: "review", fixing: "fixing findings", publishing: "publishing", waitingforlimit: "usage limit", followingup: "follow-up",
  }[norm(r.phase)] || STATE_LABEL[s] || s;
}

// ---------- refresh loop ----------

let refreshTimer = null;
function scheduleRefresh() {
  clearTimeout(refreshTimer);
  refreshTimer = setTimeout(refresh, 400);
}

async function refresh() {
  try {
    const [status, open, history, metrics] = await Promise.all([
      getJson("/api/status"),
      getJson("/api/runs?scope=open"),
      getJson("/api/runs?limit=25"),
      getJson("/api/metrics?days=30"),
    ]);
    state.online = true;
    state.status = status;
    state.openRuns = open;
    state.history = history;
    $("offline").hidden = true;
    renderHeader(status);
    renderStats(status);
    renderPipeline(status);
    renderAttention(open);
    renderActive(open, status);
    renderNotices(status);
    renderProjects(status);
    renderMetrics(metrics);
    renderHistory(history);
  } catch {
    state.online = false;
    $("offline").hidden = false;
    renderHeader(state.status || {});
  }
  if (factory) factory.update(state);
}

async function loadChecks(force) {
  $("btn-checks").disabled = true;
  $("checks-hint").textContent = "checking…";
  try {
    renderChecks(await getJson("/api/checks" + (force ? "?refresh=true" : "")));
  } catch (error) {
    $("checks-hint").textContent = error.message;
  } finally {
    $("btn-checks").disabled = false;
  }
}

function applyTheme(theme) {
  if (theme) document.documentElement.setAttribute("data-theme", theme);
  else document.documentElement.removeAttribute("data-theme");
  if (factory) factory.theme();
}

function init() {
  applyTheme(localStorage.getItem("specsmelter-theme"));
  $("btn-theme").addEventListener("click", () => {
    const current = document.documentElement.getAttribute("data-theme")
      || (matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark");
    const next = current === "light" ? "dark" : "light";
    localStorage.setItem("specsmelter-theme", next);
    applyTheme(next);
  });
  $("btn-poll").addEventListener("click", (e) => action("/api/poll", e.currentTarget));
  $("btn-pause").addEventListener("click", (e) => action(state.status && state.status.paused ? "/api/resume" : "/api/pause", e.currentTarget));
  $("btn-checks").addEventListener("click", () => loadChecks(true));
  $("drawer-close").addEventListener("click", closeDrawer);
  $("drawer").addEventListener("click", (e) => { if (e.target === $("drawer")) closeDrawer(); });
  document.addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    if (state.drawerRun) closeDrawer();
    else if (location.hash === "#factory") location.hash = "";
  });
  window.addEventListener("hashchange", showView);
  matchMedia("(prefers-color-scheme: light)").addEventListener("change", () => factory && factory.theme());
  showView();

  refresh();
  loadChecks(false);
  connectEvents();
  setInterval(refresh, 5000);
  setInterval(tickCountdown, 1000);
}

document.addEventListener("DOMContentLoaded", init);
