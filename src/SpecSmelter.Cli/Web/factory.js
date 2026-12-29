// The factory view: the runs of the dashboard as a factory floor. app.js loads it on demand and hands it
// the same data it renders itself. Every ticket on the floor is a run, and it stands where its state and
// phase say. The figures around it are decoration: they show who works, not how far the work is.

import { IDENTITY, Layer, RIGHT, Renderer, UP, move, mix, project, scale, turnX, turnY } from "/factory-gl.js";
import {
  BELT, CUBE, DESK_ROW, FURNACE, PARKING_BLOCK, belt, bench, figure, floorLine, floorPlan, furnace, lampY, network, paint, palette, portal, rack,
  reviewTable, route, signFront, signSide, trackerBoard,
} from "/factory-parts.js";

/** The floor grows with the factory, up to what people can still tell apart. What is beyond it is counted, not drawn. */
const MOST = { lanes: 40, seats: 15, lamps: 15, parking: 6, desks: 5 };

const norm = (s) => String(s || "").toLowerCase();
const clamp = (v, lo = 0, hi = 1) => Math.min(hi, Math.max(lo, v));
const near = (from, to, dt, rate) => from + (to - from) * (1 - Math.exp(-rate * dt));
const count = (n, one, many) => `${n} ${n === 1 ? one : many}`;

/** Which part of the factory a run belongs to, or null when it has none. */
function area(run) {
  const state = norm(run.state);
  if (state === "claimed") return "claim";
  if (state === "running" || state === "review") return "lane";
  if (state === "published" || state === "done") return state;
  return state === "needsinfo" || state === "needshuman" ? "desk" : null;
}

/** The place of a run inside its area. */
function placeOf(run, spot) {
  const where = area(run), phase = norm(run.phase);
  if (where !== "lane") return where + spot;
  if (norm(run.state) === "running") return "bay" + spot;
  return (phase === "openingpullrequest" || (phase === "waitingforchecks" && !run.verdict) ? "ci" : "review") + spot;
}

/** How full a ticket is drawn. It stands for the step, nobody knows how much work is left. */
function levelOf(run) {
  const state = norm(run.state);
  if (state === "published" || state === "done") return 1;
  if (state === "review") return 0.86;
  if (state === "needshuman") return 0.35;
  if (state !== "running") return 0.04;
  return { implementing: 0.42, repairing: 0.55, gating: 0.66, fixing: 0.62, followingup: 0.7, waitingforlimit: 0.35 }[norm(run.phase)] ?? 0.3;
}

const FORGING = new Set(["implementing", "repairing", "fixing", "followingup"]);

/** How many of a part the tickets need. It shrinks late, so that the floor does not move with every single one. */
function blocks(now, tickets, size, most) {
  const need = clamp(Math.ceil(tickets / size), 1, most);
  return need > now || tickets <= (now - 1.5) * size ? need : now;
}

/** The floor for what the factory may do at once, and for the tickets that wait for people or for a merge. */
function sizeFor(s, runs, now) {
  const of = (where) => runs.filter((r) => area(r) === where).length;
  const active = s.projects.filter((p) => p.enabled), reviews = Math.max(1, ...active.map((p) => p.reviews.length), ...runs.map((r) => (r.currentReviews || []).length));
  return {
    lanes: clamp(Math.max(s.maxParallelRuns, of("lane")), 1, MOST.lanes),
    seats: clamp(Math.min(s.maxParallelReviews, reviews), 1, MOST.seats),
    lamps: clamp(reviews, 4, MOST.lamps),
    parking: blocks(now.parking, of("published"), PARKING_BLOCK, MOST.parking),
    desks: blocks(now.desks, of("desk"), DESK_ROW, MOST.desks),
  };
}

// ---------- figures that walk ----------

class Walker {
  constructor(x, z) { Object.assign(this, { x, z, heading: 0, phase: 0, walk: 0, presence: 1, blend: 0 }); }

  /** Walks towards a point, then turns to `heading`. True when it stands there. */
  go(x, z, heading, dt) {
    const dx = x - this.x, dz = z - this.z, left = Math.hypot(dx, dz), step = Math.min(left, 1.7 * dt);
    const walking = left > 0.02;
    if (walking) {
      this.x += (dx / left) * step;
      this.z += (dz / left) * step;
      this.phase += step * 4.6;
      heading = Math.atan2(dx, dz);
    }
    this.walk = near(this.walk, walking ? 1 : 0, dt, 9);
    const turn = Math.atan2(Math.sin(heading - this.heading), Math.cos(heading - this.heading));
    this.heading += turn * (1 - Math.exp(-9 * dt));
    return !walking;
  }

  matrix() { return turnY(move(IDENTITY, this.x, 0, this.z), this.heading); }
}

// ---------- the view ----------

/**
 * Builds the view inside `root`. `el` is the element helper of the dashboard, `openRun` opens the
 * details of a run, `describe` says in a few words what happens to it.
 */
export function createFactory({ root, el, openRun, describe }) {
  const canvas = el("canvas", { class: "factory-canvas", role: "img", tabindex: "0" });
  const tags = el("div", { class: "factory-tags" });
  const headline = el("h2", { class: "factory-headline", text: "Looking at the factory" });
  const subline = el("div", { class: "factory-sub" });
  const list = el("ol", { class: "factory-runs" });
  const ticker = el("ol", { class: "factory-events", "aria-label": "Last events" });
  const zoom = (factor) => () => zoomAt(root.clientWidth / 2, root.clientHeight / 2, factor);
  const panel = el("div", { class: "factory-panel" }, headline, subline, list);
  root.replaceChildren(canvas, tags,
    panel,
    ticker,
    el("div", { class: "factory-tools" },
      el("button", { class: "btn btn-icon", title: "Zoom in", "aria-label": "Zoom in", onclick: zoom(1.4), text: "+" }),
      el("button", { class: "btn btn-icon", title: "Zoom out", "aria-label": "Zoom out", onclick: zoom(1 / 1.4), text: "−" }),
      el("button", { class: "btn", title: "Show the whole factory (0)", onclick: () => fit(false), text: "Fit" })));

  const calm = matchMedia("(prefers-reduced-motion: reduce)");
  let renderer = new Renderer(canvas), still = new Layer(renderer), live = new Layer(renderer);
  let floor = { lanes: 1, seats: 1, lamps: 4, parking: 1, desks: 1 }, plan = floorPlan(floor), { X, Z } = plan, laid = false;
  let colours = palette(), net = null, data = null, tickets = new Map(), first = true, stale = true;
  let time = 0, beltRun = 0, before = 0, frame = 0, open = false, light = 1, boom = 0, pollPulse = 9, lastPoll = null, hidden = 0, slow = 0, arrivals = 0, size = "";
  let builders = [], reviewers = [], people = [], waiting = [], particles = [], events = [];
  const keeper = new Walker(X.boom - 0.9, -1.75), sweeper = new Walker(3, 2.6);
  const camera = { x: 0, y: 0, scale: 20, goal: null, own: false };

  // ---------- still parts ----------

  function build() {
    const c = colours, g = still, { lanes, half, behind } = plan, lastDesk = Z.desk[Z.desk.length - 1];
    g.clear();
    for (const s of plan.slabs) g.box(s.x0, -0.35, s.z0, s.x1 - s.x0, 0.35, s.z1 - s.z0, c.floor, { kind: 3, edge: c.floorLine, edgeAlpha: 0.55 });

    // Coloured mats under the stations.
    const mat = (x0, x1, z0, z1, col) => {
      g.decal(6, [(x0 + x1) / 2, 0.006, (z0 + z1) / 2], [(x1 - x0) / 2, 0, 0], [0, 0, (z0 - z1) / 2], col, 0.09);
      floorLine(g, [[x0, z1], [x1, z1]], 0.07, col, 0.75);
    };
    mat(0.4, 7, -1.4, 1.5, c.ready);
    mat(7.1, 11.8, -1.4, 1.5, c.claimed);
    mat(14, 18.7, -half - behind - 2.1, half + 1.4, c.running);
    mat(18.9, 26, -half - behind - 2.1, half + 1.4, c.review);
    mat(28.9, X.boom + 0.7, -2.2, 2.3, c.published);
    mat(X.boom + 1.2, X.end + 0.1, -2.9, 2.3, c.done);
    mat(1.8, 11.6, Z.desk[0] - 1.9, lastDesk + 1.1, c.needsinfo);

    belt(g, c, "x", 0.7, X.split - 0.6, 0);
    const reach = Math.max(half + 0.6, 0.6);
    belt(g, c, "z", -reach, Math.max(reach, lastDesk + 0.6), X.split, 1.0);
    for (const z of Z.desk) belt(g, c, "x", 2.1, X.split - 0.6, z);
    belt(g, c, "z", -reach, reach, X.join, 1.0);
    belt(g, c, "x", X.join + 0.6, 29.2, 0);
    belt(g, c, "x", 29.2, X.boom - 1.3, 0, 3.6);
    belt(g, c, "x", X.boom - 1.3, X.end, 0);
    for (let i = 0; i < lanes; i++) {
      const z = plan.laneZ(i);
      belt(g, c, "x", X.split + 0.6, X.bay - 1.25, z);
      bench(g, c, z);
      belt(g, c, "x", X.bay + 1.25, X.review - 0.9, z);
      reviewTable(g, c, z, plan);
      belt(g, c, "x", X.review + 0.9, X.join - 0.6, z);
      portal(g, c, X.ci, z, "CI", c.text);
      paint(g, String(i + 1), 14.25, z + 1.05, 0.5, c.muted, 0.8);
    }
    portal(g, c, X.claim[0], 0, "INTAKE", c.text);
    trackerBoard(g, c);
    furnace(g, c);
    rack(g, c, plan);

    // The console at the barrier, and the seat at the desk.
    const edge = { edge: c.edge };
    g.box(X.boom - 0.35, 0, 0.75, 0.4, 1.05, 0.4, c.body, edge);
    g.contact(X.boom - 0.35, 0.75, 0.4, 0.4, 0.3, c.shadow);
    g.box(X.boom - 0.6, 0, -1.35, 0.9, 1.0, 0.35, c.body, edge);
    g.box(X.boom - 0.66, 1.0, -1.4, 1.02, 0.08, 0.45, c.bodyLight, edge);

    // Where the light runs from the smelter to the lanes, and to the tracker.
    for (const way of [...Array(lanes).keys()].map(feed)) floorLine(g, way, 0.09, c.melt, 0.22);
    floorLine(g, link(), 0.09, c.ready, 0.25);
    renderer.setBounds(corners(true));
    stale = false;
  }

  const trunk = X.split + 1.2;
  function feed(lane) {
    const z = plan.laneZ(lane) - 1.85;
    return [[FURNACE[0] + 2.4, FURNACE[1]], [trunk, FURNACE[1]], [trunk, z], [X.bay + 1.2, z]].filter((p, i, all) => i === 0 || Math.hypot(p[0] - all[i - 1][0], p[1] - all[i - 1][1]) > 0.05);
  }
  const link = () => [[FURNACE[0] - 2, FURNACE[1] + 0.6], [3.9, FURNACE[1] + 0.6], [3.9, -2.4]];

  function corners(high) {
    const points = [];
    for (const s of plan.slabs) for (const x of [s.x0, s.x1]) for (const z of [s.z0, s.z1]) points.push([x, -0.35, z]);
    points.push([FURNACE[0] - 1.6, 5.6, FURNACE[1]], [FURNACE[0] + 1.6, 5.6, FURNACE[1]], [X.rack[4] + 0.6, 4.4, Z.rack - 0.5], [1, 3.6, -2.3]);
    if (high) points.push([X.review, Math.max(3, lampY(0, plan.lamps) + 0.5), plan.laneZ(0) - 1]);
    return points;
  }

  // ---------- what the dashboard knows ----------

  function update(next) {
    const back = data && !data.online && next.online;
    data = next;
    if (!data.status) return;
    const s = data.status, runs = data.openRuns;
    if (s.lastPollAt !== lastPoll) { if (lastPoll && !back) pollPulse = 0; lastPoll = s.lastPollAt; }

    const wanted = sizeFor(s, runs, floor);
    if (!laid || Object.keys(wanted).some((k) => wanted[k] !== floor[k])) relayout(wanted);

    if (data.online) {
      const finished = data.history.filter((r) => norm(r.state) === "done").sort((a, b) => new Date(b.finishedAt || b.updatedAt) - new Date(a.finishedAt || a.updatedAt)).slice(0, plan.room.done);
      const shown = new Map([...finished.reverse(), ...runs].filter(area).map((r) => [r.runId, r]));
      const over = new Map(data.history.map((r) => [r.runId, r]));
      for (const ticket of tickets.values()) if (!shown.has(ticket.run.runId)) leave(ticket, over.get(ticket.run.runId));
      hidden = 0;
      for (const run of shown.values()) place(run);
      first = false;
    }
    renderPanel(runs, s);
    if (calm.matches) settle();
    requestDraw();
  }

  /** Builds the floor in another size. A run keeps its place, however many others come and go around it. */
  function relayout(size) {
    const old = net;
    floor = size;
    plan = floorPlan(size);
    ({ X, Z } = plan);
    net = network(plan);
    stale = true;
    laid = true;
    builders = Array.from({ length: size.lanes }, (_, i) => Object.assign(builders[i] || new Walker(X.bay - 1.75, 0), { z: plan.laneZ(i) - 1.25 }));
    reviewers = builders.map((_, i) => plan.seats.map((seat, k) => Object.assign(new Walker(X.review + seat.dx, plan.laneZ(i) + seat.dz), { presence: reviewers[i]?.[k]?.presence ?? 0 })));
    for (const t of [...tickets.values()]) {
      if (t.leaving) continue;
      if (t.spot >= plan.room[t.area]) {
        // Its place is gone, so it moves up to a free one.
        const spot = freeSpot(t.area);
        if (spot < 0) { drop(t); continue; }
        t.spot = spot;
        t.target = placeOf(t.run, spot);
        jump(t);
      } else if (!stretch(t, old)) jump(t);
    }
    if (!camera.own) fit(first || calm.matches);
  }

  /** Keeps a ticket where it is on its way, although the floor has moved below it. */
  function stretch(ticket, old) {
    const [from, to] = [ticket.node, ticket.way[0] || ticket.node], ways = [ticket.node, ...ticket.way];
    if (!old || !ways.every((key) => net.nodes.has(key) && old.nodes.has(key))) return false;
    const [a, b] = [old.nodes.get(from), old.nodes.get(to)], [c, d] = [net.nodes.get(from), net.nodes.get(to)], apart = (p, q) => Math.hypot(...p.map((v, i) => v - q[i]));
    const done = clamp(apart(ticket.at, a) / (apart(a, b) || 1));
    ticket.at = c.map((v, i) => v + (d[i] - v) * done);
    return true;
  }

  function jump(ticket) {
    ticket.node = ticket.target;
    ticket.at = net.nodes.get(ticket.target).slice();
    ticket.way = [];
    ticket.speed = 0;
  }

  function freeSpot(where) {
    const taken = new Set([...tickets.values()].filter((t) => t.area === where).map((t) => t.spot));
    for (let i = 0; i < plan.room[where]; i++) if (!taken.has(i)) return i;
    return -1;
  }

  function place(run) {
    let ticket = tickets.get(run.runId);
    const where = area(run);
    if (!ticket || ticket.area !== where || ticket.leaving) {
      let spot = freeSpot(where);
      if (spot < 0 && where === "done") {
        // The shelf is full: the oldest one makes room.
        const oldest = [...tickets.values()].filter((t) => t.area === "done").sort((a, b) => a.order - b.order)[0];
        spot = oldest.spot;
        drop(oldest);
      }
      if (spot < 0) { hidden++; if (ticket) drop(ticket); return; }
      if (!ticket) {
        const tag = el("button", { class: "factory-tag", onclick: () => openRun(run.runId) });
        ticket = { size: first ? 1 : 0, level: levelOf(run), tag, at: null, order: 0 };
        tickets.set(run.runId, ticket);
        tags.append(tag);
      }
      Object.assign(ticket, { area: where, spot, leaving: false, order: ++arrivals });
    }
    ticket.run = run;
    const target = placeOf(run, ticket.spot);
    if (target !== ticket.target) {
      ticket.target = target;
      if (!ticket.at) {
        // A new run comes out of the queue, unless the page has just been opened.
        ticket.node = first ? target : "ready0";
        ticket.at = net.nodes.get(ticket.node).slice();
        ticket.speed = 0;
        ticket.way = first ? [] : route(net, ticket.node, target);
      } else {
        // A ticket between two places first reaches the next one.
        const from = ticket.way[0] || ticket.node;
        ticket.way = [...(ticket.way.length ? [from] : []), ...route(net, from, target)];
      }
    }
    const text = `${run.workItemId}`, state = norm(run.state), detail = where === "lane" || where === "claim" ? describe(run) : "";
    ticket.tag.replaceChildren(el("b", { text: text.length > 10 ? text.slice(0, 9) + "…" : text }), detail ? el("span", { text: detail }) : "");
    ticket.tag.style.setProperty("--sc", `var(--${state})`);
    ticket.tag.title = `${run.project} ${run.workItemId}: ${run.workItemTitle || "(untitled)"}`;
  }

  /** The run is over, or no longer known. Merged ones go to the shelf by themselves. */
  function leave(ticket, run) {
    if (ticket.leaving) return;
    if (run) ticket.run = run;
    ticket.leaving = true;
    ticket.area = null;
    ticket.tag.remove();
    if (first || calm.matches || !run || norm(run.state) !== "cancelled") return;
    for (let i = 0; i < 10; i++) smoke(ticket.at[0], ticket.at[1] + 0.5, ticket.at[2]);
  }

  function drop(ticket) {
    ticket.tag.remove();
    tickets.delete(ticket.run.runId);
  }

  function renderPanel(runs, s) {
    const of = (...states) => runs.filter((r) => states.includes(norm(r.state))).length;
    const yours = runs.filter((r) => norm(r.state) === "published" && s.progress[r.runId]?.needsPerson).length;
    const stuck = of("needsinfo", "needshuman"), merging = of("published") - yours;
    const parts = [
      of("claimed") && count(of("claimed"), "ticket was just taken", "tickets were just taken"),
      of("running") && count(of("running"), "agent is building", "agents are building"),
      of("review") && count(of("review"), "change is in review", "changes are in review"),
      merging && count(merging, "pull request is about to be merged", "pull requests are about to be merged"),
      yours && count(yours, "pull request waits for your merge", "pull requests wait for your merge"),
      stuck && count(stuck, "ticket needs you", "tickets need you"),
    ].filter(Boolean);
    headline.textContent = !data.online ? "The factory does not answer"
      : parts.length === 0 ? "Nothing in flight" : parts.length === 1 ? parts[0] : parts.slice(0, -1).join(", ") + " and " + parts[parts.length - 1];
    canvas.setAttribute("aria-label", "Factory floor. " + headline.textContent + ".");
    const ready = s.projects.reduce((sum, p) => sum + (p.readyCount || 0), 0);
    subline.textContent = [
      s.paused ? "Paused, no new tickets are taken" : s.shadowMode ? "Shadow mode, nothing is claimed" : null,
      `${s.activeRuns} of ${s.maxParallelRuns} slots busy`, floor.seats > 1 ? `up to ${floor.seats} reviewers each` : null, count(ready, "ticket waits", "tickets wait"),
      hidden > 0 ? count(hidden, "run is not drawn", "runs are not drawn") : null,
    ].filter(Boolean).join(" · ");

    const order = ["needshuman", "needsinfo", "running", "review", "claimed", "published"];
    const rows = runs.slice().sort((a, b) => order.indexOf(norm(a.state)) - order.indexOf(norm(b.state)));
    list.replaceChildren(...rows.slice(0, 6).map((r) => el("li", {}, el("button", { onclick: () => openRun(r.runId), "--sc": `var(--${norm(r.state)})` },
      el("b", { text: r.workItemId }), el("span", { class: "factory-run-title", text: r.workItemTitle || "(untitled)" }), el("span", { class: "sub", text: describe(r) })))),
      rows.length > 6 ? el("li", { class: "sub", text: `and ${rows.length - 6} more` }) : "");
  }

  function event(e) {
    events.push(e);
    events = events.slice(-4);
    ticker.replaceChildren(...events.map((x) => el("li", { class: "ev-" + norm(x.level) },
      el("span", { class: "ev-time", text: new Date(x.at).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", hour12: false }) }), el("span", { class: "ev-msg", text: x.message }))));
  }

  // ---------- motion ----------

  function travel(ticket, dt) {
    let left = 0, from = ticket.at;
    for (const key of ticket.way) { const to = net.nodes.get(key); left += Math.hypot(to[0] - from[0], to[1] - from[1], to[2] - from[2]); from = to; }
    // Long ways go faster, so that the floor never lags far behind the factory.
    const top = left > 18 ? 6.5 : 3.6;
    ticket.speed = Math.min(top, ticket.speed + 5 * dt, Math.sqrt(8 * left) + 0.05);
    let step = ticket.speed * dt;
    while (step > 0 && ticket.way.length > 0) {
      const to = net.nodes.get(ticket.way[0]), d = to.map((v, i) => v - ticket.at[i]), length = Math.hypot(...d);
      if (length <= step) { ticket.at = to.slice(); ticket.node = ticket.way.shift(); step -= length; }
      else { ticket.at = ticket.at.map((v, i) => v + (d[i] / length) * step); step = 0; }
    }
    if (ticket.way.length === 0) ticket.speed = 0;
  }

  const spark = (x, y, z, power = 1, col = null) => {
    if (particles.length > 400 || calm.matches) return;
    const a = Math.random() * 2 * Math.PI, out = (0.6 + Math.random() * 1.9) * power;
    particles.push({ kind: "spark", x, y, z, vx: Math.cos(a) * out, vy: 1.2 + Math.random() * 2.6 * power, vz: Math.sin(a) * out, age: 0, life: 0.35 + Math.random() * 0.5, col });
  };
  const smoke = (x, y, z, size = 0.5) => {
    if (particles.length > 400 || calm.matches) return;
    particles.push({ kind: "smoke", x: x + (Math.random() - 0.5) * 0.4, y, z: z + (Math.random() - 0.5) * 0.4, vx: 0.25, vy: 0.6 + Math.random() * 0.5, vz: 0, age: 0, life: 1.8 + Math.random() * 1.4, size });
  };

  /** Everything at once where it belongs, for people who asked for less motion. */
  function settle() {
    if (!data || !data.status) return;
    for (const t of [...tickets.values()]) { if (t.leaving) drop(t); else { jump(t); t.size = 1; t.level = levelOf(t.run); } }
    particles = [];
    pollPulse = 9;
    simulate(0, true);
    requestDraw();
  }

  function simulate(dt, atOnce = false) {
    const s = data.status, live = data.online, stand = atOnce ? 60 : dt;
    light = near(light, live ? 1 : 0.3, stand, 3);
    if (!live) dt = 0;
    time += dt;
    beltRun += dt * 5;
    pollPulse += dt;

    let passing = false;
    for (const t of [...tickets.values()]) {
      if (t.leaving) {
        t.size -= dt * 1.6;
        if (t.size <= 0) drop(t);
        continue;
      }
      t.size = Math.min(1, t.size + dt * 2.5);
      if (t.way.length > 0) travel(t, dt);
      t.level = near(t.level, levelOf(t.run), stand, 0.7);
      if (t.area === "done" && Math.abs(t.at[0] - X.boom) < 2.2 && t.at[2] === 0 && t.way.length > 0) passing = true;
    }
    boom = near(boom, passing ? 1 : 0, stand, 6);

    // The queue: tickets that wait in the trackers have a number, not a face.
    const ready = Math.min(X.ready.length, s.projects.reduce((sum, p) => sum + (p.readyCount || 0), 0));
    while (waiting.length > ready) waiting.shift();
    while (waiting.length < ready) waiting.push({ x: atOnce ? X.ready[waiting.length] : 0.9, size: atOnce ? 1 : 0 });
    waiting.forEach((w, i) => {
      const d = X.ready[i] - w.x;
      w.x += Math.sign(d) * Math.min(Math.abs(d), 1.5 * dt);
      w.size = Math.min(1, w.size + dt * 2);
    });

    for (let i = 0; i < plan.lanes; i++) {
      const ticket = laneTicket(i), z = plan.laneZ(i), b = builders[i];
      const here = ticket && ticket.way.length === 0 ? ticket : null, phase = ticket ? norm(ticket.run.phase) : "";
      b.asleep = !ticket || (phase === "waitingforlimit" && norm(ticket.run.state) === "running");
      b.busy = !!here && norm(here.run.state) === "running" && FORGING.has(phase);
      if (atOnce) { b.x = ticket ? X.bay : X.bay - 1.75; b.z = z - 1.25; b.heading = 0; b.walk = 0; }
      const there = b.go(ticket ? X.bay : X.bay - 1.75, z - 1.25, ticket && !here ? 0.5 : 0, dt);
      b.blend = near(b.blend, b.busy && there ? 1 : 0, stand, 6);
      b.sit = near(b.sit ?? 1, b.asleep && there ? 1 : 0, stand, 5);
      b.cell = near(b.cell ?? 0, ticket && norm(ticket.run.state) === "running" ? 1 : 0, stand, 4);
      if (b.busy && there && dt > 0) {
        const weld = phase !== "implementing", beat = (time * 0.95 + i * 0.37) % 1;
        const height = BELT + CUBE * clamp(ticket.level, 0.1, 1);
        if (weld) { if (Math.random() < dt * 60) spark(X.bay - 0.1, height, z - 0.44, 0.7); }
        else if (b.beat > beat) for (let k = 0; k < 14; k++) spark(X.bay, BELT + CUBE + 0.02, z - 0.1);
        b.beat = beat;
      }

      const looking = here && norm(here.run.state) === "review" && here.target.startsWith("review") && phase !== "waitingforlimit" ? here : null;
      // With more reviews than seats, those that are done make room for the others.
      const all = looking ? looking.run.currentReviews || [] : [], reviews = all.length > plan.seats.length ? [...all].sort((a, b) => !!a.result - !!b.result) : all;
      reviewers[i].forEach((r, k) => {
        r.on = !!looking && k < Math.max(1, reviews.length);
        r.looks = r.on && !(reviews[k] && reviews[k].result) && phase !== "waitingforchecks" && phase !== "publishing";
        r.presence = near(r.presence, r.on ? 1 : 0, stand, r.on ? 5 : 8);
      });
    }

    const stuck = [...tickets.values()].filter((t) => t.area === "desk").sort((a, b) => a.spot - b.spot);
    const crew = clamp(stuck.length, 1, 3);
    while (people.length < crew) people.push(new Walker(4 - people.length, Z.desk[0] - 1.35));
    people.forEach((p, i) => {
      const t = stuck[i], [x, , z] = t ? net.nodes.get(t.target) : [i === 0 ? 5.8 : 1.1, 0, Z.desk[0]], tx = x + 0.1, tz = z - 1.25;
      if (atOnce) { p.x = tx; p.z = tz; }
      p.task = t && t.way.length === 0 ? t : null;
      p.there = p.go(tx, tz, 0, dt);
      p.presence = near(p.presence, i < crew ? 1 : 0, stand, 5);
    });
    keeper.go(X.boom - 0.15, -1.85, 0, dt);

    // The sweeper goes round between the belts.
    const round = [[1.4, 2.7], [10.9, 2.7], [10.9, 3.5], [1.4, 3.5]];
    sweeper.leg = sweeper.leg ?? 0;
    if (dt > 0 && Math.hypot(round[sweeper.leg][0] - sweeper.x, round[sweeper.leg][1] - sweeper.z) < 0.06) sweeper.leg = (sweeper.leg + 1) % round.length;
    const [sx, sz] = round[sweeper.leg], dx = sx - sweeper.x, dz = sz - sweeper.z, far = Math.hypot(dx, dz) || 1, pace = Math.min(far, 0.55 * dt);
    sweeper.x += (dx / far) * pace;
    sweeper.z += (dz / far) * pace;

    if (dt > 0) {
      const busy = clamp(s.activeRuns / Math.max(1, s.maxParallelRuns));
      if (Math.random() < dt * (1 + 4 * busy)) smoke(FURNACE[0], 6.2, FURNACE[1], 0.8);
      if (Math.random() < dt * (2 + 16 * busy)) spark(FURNACE[0] + (Math.random() - 0.5) * 1.6, 4.2, FURNACE[1] + (Math.random() - 0.5) * 1.6, 0.6);
    }
    for (const p of particles) {
      p.age += dt;
      p.x += p.vx * dt; p.y += p.vy * dt; p.z += p.vz * dt;
      if (p.kind === "spark") { p.vy -= 7.5 * dt; if (p.y < 0.03) { p.y = 0.03; p.vy *= -0.35; } }
    }
    particles = particles.filter((p) => p.age < p.life);
  }

  const laneTicket = (lane) => { for (const t of tickets.values()) if (t.area === "lane" && t.spot === lane) return t; return null; };

  // ---------- moving parts ----------

  function drawTicket(g, x, y, z, size, o) {
    const c = colours, h = CUBE * size;
    if (h < 0.02) return;
    g.solid("box", scale(move(IDENTITY, x, y + h / 2, z), h, h, h), c.ticket, { kind: 5, level: o.level, melt: o.melt || 0, edge: o.edge || c.edge });
    if (!o.text) return;
    const text = o.text.length > 7 ? "…" + o.text.slice(-6) : o.text, height = h * (text.length < 4 ? 0.5 : text.length < 6 ? 0.36 : 0.27);
    // The number stands on a dark plate, because the ticket changes its colour behind it.
    const wide = height * 0.42 * (text.length < 2 ? 1.1 : 0.62 * text.length + 0.35) * 0.72, high = height * 0.5;
    g.decal(6, [x, y + h * 0.5, z + h / 2 + 0.003], [wide, 0, 0], [0, high, 0], c.visor, 0.9);
    g.decal(6, [x - h / 2 - 0.003, y + h * 0.5, z], [0, 0, wide], [0, high, 0], c.visor, 0.9);
    signFront(g, text, x, y + h * 0.5, z + h / 2, height, c.helmet);
    signSide(g, text, x - h / 2, y + h * 0.5, z, height, c.helmet);
    if (o.check) g.text("✓", [x, y + h + 0.006, z], [1, 0, 0], [0, 0, -1], h * 0.8, c.done, 1);
  }

  function lamp(g, x, y, z, col, on, size = 0.17) {
    g.solid("cylinder", scale(move(IDENTITY, x, y, z), size, size * 1.5, size), on > 0.05 ? mix(colours.bodyDark, col, 0.25 + 0.75 * on) : colours.bodyDark, { glow: on > 0.05 ? 1 : 0, noShadow: true });
    if (on > 0.05) g.facing(2, [x, y, z], 1.5, 1.5, col, 0.55 * on * colours.glow);
  }

  function scene() {
    const c = colours, g = live, s = data.status, on = data.online;
    g.addsLight = c.addsLight;
    const pulse = 0.5 + 0.5 * Math.sin(time * 4), blink = Math.sin(time * 5) > 0 ? 1 : 0.15;
    g.clear();

    // Names of the stations, painted on the floor, with the count that the pipeline shows.
    const counted = (key) => { for (const [k, v] of Object.entries(s.counts || {})) if (norm(k) === key) return v; return 0; };
    const ready = s.projects.reduce((sum, p) => sum + (p.readyCount || 0), 0), { half } = plan;
    const name = (x, z, n, text, col) => {
      const w = paint(g, String(n), x, z, 1.15, n > 0 ? col : c.muted, n > 0 ? 1 : 0.6);
      paint(g, text, x + w + 0.1, z + 0.12, 0.68, c.text, n > 0 ? 0.95 : 0.5);
    };
    name(0.5, 2.35, ready, "READY", c.ready);
    name(7.1, 2.35, counted("claimed"), "CLAIMED", c.claimed);
    name(14, half + 2.55, counted("running"), "RUNNING", c.running);
    name(20.4, half + 2.55, counted("review"), "REVIEW", c.review);
    name(28.9, 3.4, counted("published"), "PUBLISHED", c.published);
    name(X.boom + 1.2, 3.4, counted("done"), "MERGED", c.done);
    const stuck = counted("needsinfo") + counted("needshuman");
    name(1.8, Z.desk[Z.desk.length - 1] + 2.2, stuck, "NEEDS YOU", counted("needshuman") ? c.needshuman : c.needsinfo);

    // The board of the tracker.
    signFront(g, "TRACKER", 1.45, 3.07, -2.12, 0.38, c.helmet, 0.9, "left");
    signFront(g, count(ready, "ticket ready", "tickets ready"), 6.35, 3.07, -2.12, 0.34, ready ? c.ready : c.muted, 1, "right");
    for (let i = 0; i < 12; i++) {
      const lit = i < Math.min(12, ready);
      g.box(1.5 + (i % 4) * 1.28, 2.38 - Math.floor(i / 4) * 0.36, -2.11, 0.94, 0.24, 0.012, lit ? c.ready : c.body, { glow: lit ? 0.85 : 0, noShadow: true });
    }
    
    // The smelter burns higher the more slots are busy. A poll sends a pulse to the tracker.
    const busy = clamp(s.activeRuns / Math.max(1, s.maxParallelRuns)), fire = on ? 0.35 + 0.65 * busy : 0.05, [fx, fz] = FURNACE;
    const melt = mix(c.melt, c.hot, 0.25 + 0.2 * Math.sin(time * 2.3) * fire);
    g.cylinder(fx, 4.12, fz, 1.45, 0.05, mix(c.bodyDark, melt, on ? 0.6 + 0.4 * busy : 0.1), { glow: 1, noShadow: true });
    for (let i = 0; i < 7; i++) {
      const a = i * 2.4, r = 0.95 * Math.sqrt(i / 7), high = (0.9 + 1.5 * fire) * (1 - 0.25 * (i / 7));
      g.facing(7, [fx + Math.cos(a) * r, 4.15, fz + Math.sin(a) * r], 1.3, high, i % 2 ? c.melt : c.hot, 0.7 * fire, { foot: true, towards: 1.6 - i * 0.1, a: i * 3.1, b: 2.2 });
    }
    g.facing(2, [fx, 4.5, fz], 7, 6, c.melt, 0.4 * fire * c.glow, { towards: 2 });
    for (let i = 0; i < 5; i++) {
      const a = Math.PI * (0.32 + i * 0.2), wx = fx + Math.cos(a) * 1.37, wz = fz + Math.sin(a) * 1.37;
      g.solid("box", scale(turnY(move(IDENTITY, wx, 2.0, wz), Math.PI / 2 - a), 0.2, 0.95, 0.08), mix(c.bodyDark, melt, 0.25 + 0.75 * fire), { glow: 1, noShadow: true });
      g.facing(2, [wx, 2, wz], 1.3, 2.1, c.melt, 0.28 * fire * c.glow, { towards: 0.4 });
    }
    if (on && pollPulse < 2.6) {
      const k = 1 - pollPulse / 2.6;
      floorLine(g, link(), 0.12, c.ready, k, 4);
      const r = 1.5 + pollPulse * 3;
      g.decal(4, [fx, 0.03, fz], [r, 0, 0], [0, 0, -r], c.ready, 0.6 * k, { add: true });
      g.facing(2, [3.9, 2.4, -2.1], 7, 4, c.ready, 0.25 * k * c.glow);
    }

    // Intake.
    const [ix] = X.claim, claimed = [...tickets.values()].some((t) => t.area === "claim" && t.way.length === 0);
    if (s.paused) {
      g.box(ix - 0.28, 1.32, -0.9, 0.1, 0.14, 1.8, blink > 0.5 ? c.warn : c.bodyDark, { glow: blink });
      lamp(g, ix, 2.8, 0, c.warn, blink, 0.22);
    } else {
      lamp(g, ix, 2.8, 0, c.claimed, claimed ? 0.4 + 0.6 * pulse : 0.2, 0.22);
      if (claimed) scan(g, ix, 0, c.claimed, 0.55 + 0.5 * Math.sin(time * 2.2));
    }

    waiting.forEach((w) => drawTicket(g, w.x, BELT, 0, w.size, { level: 0, edge: mix(c.edge, c.ready, 0.7) }));
    for (const t of tickets.values()) {
      const state = norm(t.run.state), col = c[state] || c.muted, working = t.area === "lane" && state === "running" && FORGING.has(norm(t.run.phase));
      drawTicket(g, t.at[0], t.at[1], t.at[2], Math.max(0, t.size), {
        text: t.run.workItemId, level: t.level, melt: working ? 0.75 + 0.25 * pulse : t.area === "lane" ? 0.25 : 0,
        edge: state === "done" ? mix(c.edge, col, 0.5) : col, check: state === "done" || state === "published",
      });
      if (t.leaving) continue;
      if (state !== "done") g.contact(t.at[0] - 0.4, t.at[2] - 0.4, 0.8, 0.8, 0.12, 0.35, t.at[1] + 0.012);
      if (t.area === "desk") {
        const bob = 0.1 * Math.sin(time * 2.4 + t.spot);
        g.text(state === "needsinfo" ? "?" : "!", [t.at[0], t.at[1] + 1.55 + bob, t.at[2]], RIGHT, UP, 0.95, col, 1);
        g.facing(2, [t.at[0], t.at[1] + 0.8, t.at[2]], 2.6, 2.6, col, (0.2 + 0.2 * pulse) * c.glow);
      }
    }

    for (let i = 0; i < plan.lanes; i++) lane(g, i, pulse, blink);
    crew(g, pulse, blink);

    for (const p of particles) {
      const k = 1 - p.age / p.life;
      if (p.kind === "smoke") {
        const w = p.size * (0.7 + 1.6 * (1 - k));
        g.facing(2, [p.x, p.y, p.z], w * 2, w * 2, c.muted, 0.2 * k * Math.min(1, p.age * 3), { add: false });
      } else {
        const [vx, vy] = project([p.vx, p.vy, p.vz]), v = Math.hypot(vx, vy) || 1, long = 0.05 + 0.022 * v, wide = 0.035;
        const u = RIGHT.map((q, j) => ((q * vx + UP[j] * vy) / v) * long), w = RIGHT.map((q, j) => ((-q * vy + UP[j] * vx) / v) * wide);
        g.decal(2, [p.x, p.y, p.z], u, w, p.col || mix(c.melt, c.hot, k), Math.min(1, k * 2.4), { add: true });
      }
    }
  }

  /** A plane of light that goes up and down around a ticket. */
  function scan(g, x, z, col, at) {
    const y = BELT + clamp(at, 0, 1.05) * CUBE;
    g.decal(6, [x, y, z], [0.62, 0, 0], [0, 0, -0.62], col, 0.32, { add: true });
    for (const [px, pz, u, v] of [[0, 0.62, [0.62, 0, 0], [0, 0.02, 0]], [-0.62, 0, [0, 0, 0.62], [0, 0.02, 0]]]) g.decal(6, [x + px, y, z + pz], u, v, col, 1, { add: true });
  }

  function lane(g, i, pulse, blink) {
    const c = colours, z = plan.laneZ(i), ticket = laneTicket(i), b = builders[i], run = ticket && ticket.run;
    const state = run ? norm(run.state) : "", phase = run ? norm(run.phase) : "", here = ticket && ticket.way.length === 0;
    const forging = b.blend, beat = (time * 0.95 + i * 0.37) % 1, weld = b.busy && phase !== "implementing";
    const limited = phase === "waitingforlimit";

    // Light from the smelter runs to every lane whose agent works.
    if (run && state === "running" && !limited) floorLine(g, feed(i), 0.12, c.melt, 0.9 * c.glow, 2.6);

    // The worktree: a cell of its own around the bench while the ticket is in it.
    if (b.cell > 0.02) {
      const x0 = X.bay - 1.95, x1 = X.bay + 1.75, z0 = z - 1.72, z1 = z + 0.98, h = 2.75 * b.cell, t = 0.028, col = mix(c.floor, c.light, 0.7), o = { glow: 0.9, noShadow: true };
      for (const x of [x0, x1]) for (const q of [z0, z1]) g.box(x - t / 2, 0, q - t / 2, t, h, t, col, o);
      for (const y of [0.03, h]) {
        for (const q of [z0, z1]) g.box(x0, y - t / 2, q - t / 2, x1 - x0, t, t, col, o);
        for (const x of [x0, x1]) g.box(x - t / 2, y - t / 2, z0, t, t, z1 - z0, col, o);
      }
      g.decal(6, [(x0 + x1) / 2, 0.018, (z0 + z1) / 2], [(x1 - x0) / 2, 0, 0], [0, 0, (z0 - z1) / 2], c.light, 0.07 * b.cell, { add: true });
    }

    lamp(g, X.bay + 1.02, BELT + 1.02, z - 0.5, limited ? c.warn : state === "review" ? c.review : c.running, !run ? 0 : limited ? blink : b.busy ? 0.6 + 0.4 * pulse : 0.45);

    // The agent of this lane.
    const sleepy = b.sit, breath = Math.sin(time * 1.6 + i) * 0.03;
    const strike = beat < 0.62 ? beat / 0.62 : 1 - (beat - 0.62) / 0.38;           // slowly up, quickly down
    const hammer = weld ? [-1.0 + 0.05 * Math.sin(time * 9), 0.75, 0.12] : [-0.75 - 1.75 * strike, 0.5 + 0.5 * strike, 0.05];
    const rest = [-0.1 + breath, 0.3, 0.12], blend3 = (a, d, k) => a.map((v, j) => v + (d[j] - v) * k);
    const m = move(b.matrix(), 0, 0, -0.12 * sleepy);
    if (sleepy > 0.05) g.cylinder(b.x, 0, b.z - 0.14, 0.26, 0.44 * sleepy, c.bodyDark, { edge: c.edge });
    g.contact(b.x - 0.2, b.z - 0.16, 0.4, 0.32, 0.25, c.shadow * 0.8, 0.02);
    const hands = figure(g, c, m, false, mix(c.agent, c.body, 0.5 * sleepy), {
      walk: b.walk, phase: b.phase, sit: sleepy, lean: 0.22 * forging - 0.02 * sleepy, eyes: 1 - sleepy,
      look: [forging ? 0 : 0.5 * Math.sin(time * 0.5 + i * 2) * (1 - sleepy), 0.32 * forging + 0.4 * sleepy + breath], lamp: limited ? c.warn : run ? c.running : c.muted,
      arms: [blend3(rest, weld ? [-0.95, 0.7, 0.15] : [-0.8, 0.55, 0.2], forging), blend3(rest, hammer, forging)],
    });
    if (forging > 0.3) {
      const tool = turnX(hands[1], -Math.PI / 2 + 0.35);
      if (weld) {
        g.solid("cylinder", scale(move(tool, 0, -0.14, 0), 0.05, 0.34, 0.05), c.bodyLight);
        const flicker = 0.6 + 0.4 * Math.sin(time * 47 + i) * Math.sin(time * 31), y = BELT + CUBE * clamp(ticket.level, 0.1, 1);
        g.facing(2, [X.bay - 0.1, y, z - 0.44], 1.3, 1.3, c.hot, 0.95 * flicker, { towards: 1 });
        g.facing(2, [X.bay - 0.1, y, z - 0.44], 3.4, 3, c.melt, 0.35 * flicker * c.glow, { towards: 1 });
      } else {
        g.solid("cylinder", scale(move(tool, 0, -0.2, 0), 0.045, 0.52, 0.045), c.roller);
        g.solid("box", scale(move(tool, 0, -0.46, 0), 0.17, 0.17, 0.36), c.bodyLight, { edge: c.edge });
        if (beat > 0.93 || beat < 0.1) g.facing(2, [X.bay, BELT + CUBE, z], 2.6, 2, c.melt, 0.75 * c.glow, { towards: 1 });
      }
    }
    if (sleepy > 0.8) {
      for (let k = 0; k < 3; k++) {
        const q = (time * 0.28 + k / 3 + i * 0.21) % 1;
        g.text("z", [b.x + 0.25 + q * 0.5 + 0.08 * Math.sin(q * 9), 1.45 + q * 1.1, b.z], RIGHT, UP, 0.22 + 0.24 * q, limited ? c.warn : c.muted, Math.sin(q * Math.PI) * 0.85);
      }
    }
    if (here && state === "running" && phase === "gating") scan(g, X.bay, z, c.running, 0.55 + 0.5 * Math.sin(time * 2.4));

    // CI: runs beside the reviews, or before them.
    const testing = state === "review" && (phase === "waitingforchecks" || phase === "reviewing" || phase === "openingpullrequest");
    const past = state === "review" && phase === "publishing", red = state === "running" && (phase === "repairing" || phase === "fixing") && !!run.checksNote;
    const ci = red ? c.bad : past ? c.good : c.ready, strength = red ? blink : past ? 1 : testing ? 0.35 + 0.65 * pulse : 0;
    for (const side of [-1, 1]) g.box(X.ci - 0.15, 0.95, z + side * 0.71 - 0.015, 0.3, 1.1, 0.03, strength ? mix(c.bodyDark, ci, 0.3 + 0.7 * strength) : c.bodyDark, { glow: strength ? 1 : 0, noShadow: true });
    if (strength) g.facing(2, [X.ci, 1.4, z], 3.2, 3, ci, 0.3 * strength * c.glow, { towards: 0.9 });
    if (here && ticket.target.startsWith("ci")) scan(g, X.ci, z, c.ready, 0.55 + 0.5 * Math.sin(time * 2.6));

    // Reviewers come with fresh eyes, and leave when the change does.
    const reviews = run && state === "review" ? run.currentReviews || [] : [];
    for (let k = 0; k < plan.lamps; k++) {
      const review = reviews[k], result = review && review.result ? norm(review.result.verdict) : "";
      const col = result === "approve" ? c.good : result ? c.bad : c.review, lit = result ? 1 : review && here ? 0.3 + 0.5 * pulse : 0;
      g.box(plan.panel - 0.15, lampY(k, plan.lamps), z - 0.885, 0.3, 0.14, 0.02, lit ? mix(c.bodyDark, col, 0.3 + 0.7 * lit) : c.deck, { glow: lit ? 1 : 0, noShadow: true });
    }
    reviewers[i].forEach((r, k) => {
      if (r.presence < 0.03) return;
      const wave = Math.sin(time * 1.5 + k * 2), { heading } = plan.seats[k];
      g.contact(r.x - 0.2, r.z - 0.16, 0.4, 0.32, 0.25, c.shadow * 0.8 * r.presence, 0.02);
      const [, hand] = figure(g, c, turnY(move(IDENTITY, r.x, 0, r.z), heading), false, c.reviewer, {
        size: r.presence, lean: r.looks ? 0.16 : 0, look: [0.12 * wave, r.looks ? 0.3 + 0.08 * wave : 0], lamp: c.review,
        arms: [r.looks ? [-0.5, 1.3, 0.1] : [0, 0.2, 0.1], r.looks ? [-1.15 + 0.12 * wave, 0.35, -0.12] : [0, 0.2, 0.1]],
      });
      if (r.looks && r.presence > 0.8) {
        g.solid("cylinder", scale(turnX(move(hand, 0, -0.12, 0.05), -0.5), 0.26, 0.05, 0.26), c.review, { glow: 0.8, noShadow: true });
        const from = [hand[3], hand[7], hand[11]], y = BELT + CUBE * (0.5 + 0.4 * wave), to = [X.review + (r.x - X.review) * 0.25, y, z - 0.44], mid = from.map((v, j) => (v + to[j]) / 2);
        g.decal(5, mid, [0.26, 0, 0.1], to.map((v, j) => (v - from[j]) / 2), c.review, 0.5, { add: true });
      }
    });
    if (here && ticket.target.startsWith("review")) g.decal(4, [X.review, BELT + 0.02, z], [0.8, 0, 0], [0, 0, -0.8], c.review, 0.5 + 0.4 * pulse, { add: true });
  }

  /** People: at the desk for tickets that need an answer, and at the barrier before the merge. */
  function crew(g, pulse, blink) {
    const c = colours, shade = (w, k = 1) => g.contact(w.x - 0.2, w.z - 0.16, 0.4, 0.32, 0.25, c.shadow * 0.8 * k, 0.02);
    const mug = (hand) => { const h = move(hand, 0, -0.04, 0.07); g.solid("cylinder", scale(turnX(h, 1.2), 0.11, 0.14, 0.11), c.helmet); };
    const sip = clamp(Math.sin(time * 0.6) * 4 - 2.6);
    people.forEach((p, i) => {
      if (p.presence < 0.03) return;
      shade(p, p.presence);
      const busy = p.task && p.there, wave = Math.sin(time * 7) * 0.22;
      const hands = figure(g, c, p.matrix(), true, c.person, {
        size: p.presence, walk: p.walk, phase: p.phase, look: [busy ? 0.1 * Math.sin(time) : 0.4 * Math.sin(time * 0.4 + i), busy ? 0.2 : 0],
        arms: busy ? [[-0.2, 0.4, 0.15], [-2.9, 0.1, 0.55 + wave]] : [[0, 0.15, 0.1], [-0.35 - 0.7 * sip, 1.35 + 0.5 * sip, 0.02]],
      });
      if (!busy && p.walk < 0.2) mug(hands[1]);
    });

    const published = [...tickets.values()].filter((t) => t.area === "published"), asks = published.some((t) => data.status.progress[t.run.runId]?.needsPerson);
    shade(keeper);
    const hands = figure(g, c, keeper.matrix(), true, c.person, {
      look: [boom > 0.3 ? 0.5 : 0.35 * Math.sin(time * 0.35), 0.1],
      arms: boom > 0.3 ? [[-0.9, 0.5, 0], [-0.9, 0.5, 0]] : asks ? [[-0.75, 0.6, 0], [-2.9, 0.1, 0.5 + 0.22 * Math.sin(time * 6)]] : [[0, 0.15, 0.1], [-0.35 - 0.7 * sip, 1.35 + 0.5 * sip, 0.02]],
    });
    if (!asks && boom < 0.3) mug(hands[1]);

    // The barrier. Amber: a person has to merge. Green: open.
    const arm = turnX(move(IDENTITY, X.boom - 0.15, 1.12, 0.95), 1.35 * boom), col = boom > 0.3 ? c.good : asks ? c.warn : c.published;
    g.solid("box", scale(move(arm, 0, 0, -1), 0.1, 0.12, 2.2), c.helmet, { edge: c.edge });
    for (let k = 0; k < 4; k++) g.solid("box", scale(move(arm, 0, 0, -0.25 - k * 0.52), 0.112, 0.132, 0.24), mix(c.bad, c.helmet, 0.1));
    lamp(g, X.boom - 0.15, 1.35, 0.95, col, boom > 0.3 ? 1 : asks ? blink : published.length ? 0.5 : 0.15, 0.2);

    // The sweeper, always on its round.
    const lit = data.online ? 0.5 + 0.5 * pulse : 0;
    g.cylinder(sweeper.x, 0.05, sweeper.z, 0.34, 0.16, c.bodyLight, { edge: c.edge });
    g.cylinder(sweeper.x, 0.21, sweeper.z, 0.13, 0.05, mix(c.bodyDark, c.light, lit), { glow: lit > 0.1 ? 1 : 0, noShadow: true });
    g.contact(sweeper.x - 0.26, sweeper.z - 0.26, 0.52, 0.52, 0.16, c.shadow, 0.02);
  }

  // ---------- camera ----------

  /** The whole factory, beside the panel on wide screens and below it on narrow ones. */
  function fit(atOnce) {
    if (!laid || root.clientWidth === 0) return;
    const points = corners(false).map(project), xs = points.map((p) => p[0]), ys = points.map((p) => p[1]);
    const x0 = Math.min(...xs), x1 = Math.max(...xs), y0 = Math.min(...ys), y1 = Math.max(...ys);
    const width = root.clientWidth, height = root.clientHeight, narrow = width < 900, top = narrow ? 120 : 24, foot = narrow ? 70 : 24, side = narrow ? 12 : 28;
    // The view with the floor at a place between the margins: 0 is left or top, 1 is right or bottom.
    const most = Math.min((width - side * 2) / (x1 - x0), (height - top - foot) / (y1 - y0));
    const view = (scale, across, down) => {
      const left = side + (width - side * 2 - (x1 - x0) * scale) * across, over = top + (height - top - foot - (y1 - y0) * scale) * down;
      return { x: x0 + (width / 2 - left) / scale, y: y1 - (height / 2 - over) / scale, scale };
    };
    camera.own = false;
    camera.goal = (!narrow && beside(view, most)) || view(most, 0.5, 0.5);
    if (atOnce) { Object.assign(camera, camera.goal); camera.goal = null; }
    if (calm.matches) { if (camera.goal) Object.assign(camera, camera.goal); camera.goal = null; requestDraw(); }
  }

  /** The largest view in which the floor does not run below the texts, or null when it would get too small. */
  function beside(view, most) {
    const page = root.getBoundingClientRect(), texts = (nodes) => nodes.map((n) => n.getBoundingClientRect()).filter((b) => b.width > 0 && b.height > 0)
      .map((b) => [b.left - page.left - 8, b.top - page.top - 8, b.right - page.left + 8, b.bottom - page.top + 8]);
    const places = [0.5, 1, 0.75, 0.25, 0];
    root.classList.remove("factory-full");
    for (const [blocks, least, full] of [[texts([panel, ticker]), 0.72, false], [texts([panel]), 0.6, true]]) {
      for (let k = 1; k >= least; k -= 0.02) {
        for (const across of places) for (const down of places) {
          const v = view(most * k, across, down);
          if (blocks.some((b) => plan.slabs.some((s) => under(v, s, b)))) continue;
          // A large floor needs the corner of the events. The dashboard still shows them.
          root.classList.toggle("factory-full", full);
          return v;
        }
      }
    }
    return null;
  }

  /** Whether a part of the platform, or what stands on it, is behind a rectangle of the screen. */
  function under(v, s, [left, top, right, bottom]) {
    return [0, 2.4].some((high) => {
      const quad = [[s.x0, s.z0], [s.x1, s.z0], [s.x1, s.z1], [s.x0, s.z1]].map(([x, z]) => { const [px, py] = project([x, high, z]); return [root.clientWidth / 2 + (px - v.x) * v.scale, root.clientHeight / 2 - (py - v.y) * v.scale]; });
      const box = [[left, top], [right, top], [right, bottom], [left, bottom]], edge = (a, b) => [b[1] - a[1], a[0] - b[0]];
      // Two convex shapes are apart when a line fits between them.
      return [[1, 0], [0, 1], edge(quad[0], quad[1]), edge(quad[1], quad[2])].every((n) => {
        const on = (shape) => shape.map((p) => p[0] * n[0] + p[1] * n[1]), a = on(quad), b = on(box);
        return Math.max(...a) > Math.min(...b) && Math.max(...b) > Math.min(...a);
      });
    });
  }

  function zoomAt(px, py, factor) {
    const x = px - root.clientWidth / 2, y = root.clientHeight / 2 - py, to = clamp(camera.scale * factor, 6, 260), k = 1 / camera.scale - 1 / to;
    Object.assign(camera, { x: camera.x + x * k, y: camera.y + y * k, scale: to, goal: null, own: true });
    requestDraw();
  }

  const fingers = new Map();
  let dragged = 0;
  canvas.addEventListener("pointerdown", (e) => { canvas.setPointerCapture(e.pointerId); fingers.set(e.pointerId, [e.offsetX, e.offsetY]); if (fingers.size === 1) dragged = 0; });
  canvas.addEventListener("pointermove", (e) => {
    const was = fingers.get(e.pointerId);
    if (!was) return;
    const spread = () => { const [a, b] = [...fingers.values()]; return Math.hypot(a[0] - b[0], a[1] - b[1]); };
    const wide = fingers.size === 2 ? spread() : 0;
    fingers.set(e.pointerId, [e.offsetX, e.offsetY]);
    const dx = (e.offsetX - was[0]) / fingers.size, dy = (e.offsetY - was[1]) / fingers.size;
    dragged += Math.abs(dx) + Math.abs(dy);
    if (dragged < 4) return;
    Object.assign(camera, { x: camera.x - dx / camera.scale, y: camera.y + dy / camera.scale, goal: null, own: true });
    if (wide > 0) { const [a, b] = [...fingers.values()]; zoomAt((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, spread() / wide); }
    requestDraw();
  });
  const lift = (e) => fingers.delete(e.pointerId);
  canvas.addEventListener("pointerup", (e) => { const click = fingers.has(e.pointerId) && dragged < 4; lift(e); if (click) pick(e.offsetX, e.offsetY); });
  canvas.addEventListener("pointercancel", lift);
  canvas.addEventListener("wheel", (e) => { e.preventDefault(); zoomAt(e.offsetX, e.offsetY, Math.exp(-e.deltaY * (e.deltaMode ? 0.05 : 0.0016))); }, { passive: false });
  canvas.addEventListener("keydown", (e) => {
    const step = 60 / camera.scale, by = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, step], ArrowDown: [0, -step] }[e.key];
    if (by) { e.preventDefault(); Object.assign(camera, { x: camera.x + by[0], y: camera.y + by[1], goal: null, own: true }); requestDraw(); }
    else if (e.key === "0") fit(false);
    else if (e.key === "+") zoom(1.25)();
    else if (e.key === "-") zoom(0.8)();
  });

  const toScreen = (p) => { const [x, y] = project(p); return [root.clientWidth / 2 + (x - camera.x) * camera.scale, root.clientHeight / 2 - (y - camera.y) * camera.scale]; };

  function pick(px, py) {
    let best = null, reach = Math.max(18, camera.scale * CUBE * 0.75);
    for (const t of tickets.values()) {
      const [x, y] = toScreen([t.at[0], t.at[1] + CUBE / 2, t.at[2]]), d = Math.hypot(x - px, y - py);
      if (d < reach) { reach = d; best = t; }
    }
    if (best) openRun(best.run.runId);
  }

  function placeTags() {
    root.classList.toggle("factory-near", camera.scale > 34);
    root.classList.toggle("factory-far", camera.scale < 15);
    for (const t of tickets.values()) {
      if (t.leaving) continue;
      // What stands on the shelf shows its number on the ticket itself.
      // So does what is parked when it is too small and too much for a sign each.
      t.tag.hidden = (t.area === "done" && t.way.length === 0) || (t.area === "published" && camera.scale < 15 && floor.parking > 1);
      if (t.tag.hidden) continue;
      // In front of the belt, where it hides neither the ticket nor who works on it. The back row of parked
      // tickets has others in front of it, so there the tag goes on top.
      const above = t.area === "published" && t.at[2] < -0.5;
      const [x, y] = toScreen(above ? [t.at[0], BELT + CUBE + 0.15, t.at[2]] : [t.at[0], 0.62, t.at[2] + 0.72]);
      t.tag.style.transform = `translate(-50%, ${above ? "-100%" : "0"}) translate(${x.toFixed(1)}px, ${y.toFixed(1)}px)`;
    }
  }

  // ---------- frames ----------

  function requestDraw() { if (open && !frame) frame = requestAnimationFrame(draw); }

  function draw(now) {
    frame = 0;
    if (!open || !data || !data.status) return;
    const dt = Math.min(0.1, Math.max(0, (now - before) / 1000));
    // Without a graphics card every frame is hard work: rather a plainer picture than a page that hangs.
    slow = now - before > 65 ? slow + 1 : 0;
    if (slow > 12 && renderer.detail > 0) { renderer.setDetail(renderer.detail - 1); slow = 0; }
    before = now;
    if (!calm.matches) simulate(dt);
    if (camera.goal) {
      for (const k of ["x", "y", "scale"]) camera[k] = near(camera[k], camera.goal[k], dt, 3.2);
      if (Math.abs(camera.scale - camera.goal.scale) < 0.01) { Object.assign(camera, camera.goal); camera.goal = null; }
    }
    if (stale) { build(); still.upload(); }
    scene();
    if (renderer.atlas.full) {
      // Too many different texts for the texture: start it again with those in use.
      renderer.atlas.reset();
      build();
      still.upload();
      scene();
    }
    live.upload();
    renderer.render([still, live], camera, { background: colours.background, sun: colours.sun, sky: colours.sky, ground: colours.ground, built: colours.built, melt: colours.melt, light }, time, beltRun);
    placeTags();
    if (!calm.matches) requestDraw();
  }

  canvas.addEventListener("webglcontextlost", (e) => e.preventDefault());
  canvas.addEventListener("webglcontextrestored", () => {
    renderer = new Renderer(canvas);
    still = new Layer(renderer);
    live = new Layer(renderer);
    stale = true;
    requestDraw();
  });
  calm.addEventListener("change", () => { if (calm.matches) settle(); requestDraw(); });
  const measure = () => root.clientWidth + "x" + root.clientHeight;
  new ResizeObserver(() => {
    if (!open || size === measure()) return;
    size = measure();
    if (!camera.own) fit(true);
    requestDraw();
  }).observe(root);

  return {
    update,
    event,
    /** The colours changed, by the button or by the system. */
    theme() { colours = palette(); stale = true; requestDraw(); },
    show(on) {
      open = on;
      if (!on) { cancelAnimationFrame(frame); frame = 0; return; }
      before = performance.now();
      size = measure();
      if (laid) {
        // What happened while the view was closed is over: everything starts where it is now.
        for (const t of [...tickets.values()]) { if (t.leaving) drop(t); else jump(t); }
        fit(true);
        // Starts at the smelter and pulls back to the whole floor.
        if (!calm.matches) { camera.goal = { x: camera.x, y: camera.y, scale: camera.scale }; const [x, y] = project([13, 1, 0]); Object.assign(camera, { x, y, scale: camera.scale * 2.4 }); }
      }
      canvas.focus({ preventScroll: true });
      requestDraw();
    },
  };
}
