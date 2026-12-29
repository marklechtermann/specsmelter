// What the factory view is built from: colours of both themes, the floor plan, belts and machines,
// and the figures. Nothing here knows a run; factory.js decides what happens.

import { FLOOR_UP, IDENTITY, colour, mix, move, scale, turnX, turnY, turnZ } from "/factory-gl.js";

// ---------- colours and light ----------

const DARK = {
  background: "#0e1014", floor: "#282d36", floorLine: "#8c96a6", edge: "#a9b2c0", text: "#e7eaf0", muted: "#8c96a6",
  body: "#4a5261", bodyDark: "#303642", bodyLight: "#626c7d", deck: "#1b1f27", roller: "#8a94a3", ticket: "#4a5160", built: "#ece6d8",
  sun: [2.0, 1.86, 1.62], sky: [0.62, 0.7, 0.86], ground: [0.2, 0.2, 0.27], shadow: 0.55, glow: 1, addsLight: true,
};
const LIGHT = {
  background: "#f5f6f8", floor: "#dde2e9", floorLine: "#5a6473", edge: "#525c6b", text: "#1a1e24", muted: "#5a6473",
  body: "#b4bdc9", bodyDark: "#8893a3", bodyLight: "#cfd6df", deck: "#5f6979", roller: "#a7b1bf", ticket: "#7b8698", built: "#fffaf0",
  sun: [0.66, 0.63, 0.56], sky: [0.62, 0.65, 0.7], ground: [0.36, 0.35, 0.36], shadow: 0.24, glow: 0.8, addsLight: false,
};

const STATES = ["ready", "claimed", "running", "review", "published", "done", "needsinfo", "needshuman", "cancelled"];

/** The colours of the theme that the page shows now. States take theirs from the style sheet. */
export function palette() {
  const style = getComputedStyle(document.documentElement);
  const base = style.colorScheme === "light" ? LIGHT : DARK;
  const c = {};
  for (const [key, value] of Object.entries(base)) c[key] = typeof value === "string" ? colour(value) : value;
  for (const state of STATES) c[state] = colour(style.getPropertyValue("--" + state).trim());
  return Object.assign(c, {
    melt: colour("#ff7a1a"), hot: colour("#ffd166"), light: colour("#22d3ee"), agent: colour("#1b9db8"), reviewer: colour("#8259d6"), person: colour("#6f9a26"),
    visor: colour("#111a22"), helmet: colour("#f4f1e8"), good: colour("#3ecf8e"), bad: colour("#ff5d5d"), warn: colour("#f5c242"), black: [0.004, 0.004, 0.006],
  });
}

// ---------- floor plan ----------

/** Height of the belts, size of a ticket. */
export const BELT = 0.72, CUBE = 0.86;
export const RACK_LEVELS = [0.42, 1.5, 2.58];
export const FURNACE = [9.7, -4.3];

/** Places along the flow that never move. */
const AT = {
  ready: [6.2, 5.05, 3.9, 2.75, 1.6], claim: [10.85, 9.5, 8.15], split: 12.6, bay: 16.3, ci: 20.2, review: 23.8, join: 27.2,
  desk: [10.4, 8.9, 7.4, 5.9, 4.4, 2.9],
};
const PARKING = { columns: 4, step: 1.3, rows: [-1.15, 1.15] }, SEATS_IN_ROW = 5, SEAT_ROW = 0.85;

/** Tickets that fit into one block of the parking area and into one row of the desk. The floor grows by these. */
export const PARKING_BLOCK = PARKING.columns * PARKING.rows.length, DESK_ROW = AT.desk.length;

/**
 * The floor of a factory of this size. Every slot has a lane of its own, from the bench to the review, with a
 * seat for each review agent that may work there at once and a lamp for each review. `parking` counts blocks
 * of the parking area, `desks` rows of the desk.
 */
export function floorPlan({ lanes, seats, lamps, parking, desks }) {
  const rows = Math.ceil(seats / SEATS_IN_ROW), behind = (rows - 1) * SEAT_ROW, pitch = 3.4 + behind, half = ((lanes - 1) / 2) * pitch;
  const columns = PARKING.columns * parking, moved = (columns - PARKING.columns) * PARKING.step;
  const X = {
    ...AT, parking: Array.from({ length: columns }, (_, i) => 30.1 + i * PARKING.step), boom: 36.2 + moved,
    rack: [38.2, 39.5, 40.8, 42.1, 43.4].map((x) => x + moved), end: 44.2 + moved,
  };
  const Z = { parking: PARKING.rows, rack: -2.1, desk: Array.from({ length: desks }, (_, i) => 6.3 + i * 2.7) };

  // The first seat is in the middle, the next ones beside it, and all look at the turntable.
  const gap = Math.min(seats, SEATS_IN_ROW) > 3 ? 0.92 : 1.15;
  const seat = (_, i) => {
    const row = Math.floor(i / SEATS_IN_ROW), k = i % SEATS_IN_ROW, dx = Math.ceil(k / 2) * gap * (k % 2 ? -1 : 1), dz = -1.3 - row * SEAT_ROW;
    return { dx, dz, heading: Math.atan2(-dx, -dz) };
  };
  const wide = Math.floor(Math.min(seats, SEATS_IN_ROW) / 2) * gap;
  return {
    lanes, pitch, half, behind, X, Z, lamps, panel: AT.review + Math.max(1.35, wide + 0.6), seats: Array.from({ length: seats }, seat),
    laneZ: (lane) => lane * pitch - half,
    room: { claim: AT.claim.length, lane: lanes, published: columns * PARKING.rows.length, desk: DESK_ROW * desks, done: X.rack.length * RACK_LEVELS.length },
    /** The platform: a part with the tracker and the desk, one with the lanes, one with what is finished. */
    slabs: [
      { x0: -0.4, x1: 11.9, z0: -6.9, z1: Z.desk[desks - 1] + 3.3 },
      { x0: 11.9, x1: 28.3, z0: Math.min(-half - behind - 2.6, -5), z1: Math.max(half + 3.9, Z.desk[desks - 1] + 1.6) },
      { x0: 28.3, x1: 45 + moved, z0: -3.7, z1: 4.9 },
    ],
  };
}

/** Which places are connected, for tickets that travel. Keys are the places, lines are belts. */
export function network({ lanes, laneZ, X, Z }) {
  const nodes = new Map(), edges = new Map();
  const node = (key, x, y, z) => { nodes.set(key, [x, y, z]); edges.set(key, []); return key; };
  const connect = (keys) => {
    for (let i = 0; i + 1 < keys.length; i++) { edges.get(keys[i]).push(keys[i + 1]); edges.get(keys[i + 1]).push(keys[i]); }
  };
  const along = (axis, keys) => connect(keys.slice().sort((a, b) => nodes.get(a)[axis] - nodes.get(b)[axis]));

  const main = [node("split", X.split, BELT, 0), ...X.ready.map((x, i) => node("ready" + i, x, BELT, 0)), ...X.claim.map((x, i) => node("claim" + i, x, BELT, 0))];
  along(0, main);
  const split = ["split", ...Z.desk.map((z, row) => node("turn" + row, X.split, BELT, z))], join = [node("join", X.join, BELT, 0)];
  for (let i = 0; i < lanes; i++) {
    const z = laneZ(i);
    const lane = [node("in" + i, X.split, BELT, z), node("bay" + i, AT.bay, BELT, z), node("ci" + i, X.ci, BELT, z), node("review" + i, X.review, BELT, z), node("out" + i, X.join, BELT, z)];
    connect(lane);
    split.push(lane[0]);
    join.push(lane[4]);
  }
  along(2, split);
  along(2, join);
  Z.desk.forEach((z, row) => along(0, ["turn" + row, ...X.desk.map((x, i) => node("desk" + (row * X.desk.length + i), x, BELT, z))]));

  const out = ["join", node("boom", X.boom, BELT, 0)];
  X.parking.forEach((x, i) => {
    out.push(node("aisle" + i, x, BELT, 0));
    Z.parking.forEach((z, k) => connect(["aisle" + i, node("published" + (i * Z.parking.length + k), x, BELT, z)]));
  });
  X.rack.forEach((x, i) => {
    out.push(node("dock" + i, x, BELT, 0));
    RACK_LEVELS.forEach((y, k) => connect(["dock" + i, node(`lift${i}-${k}`, x, y + 0.12, Z.rack + 1.1), node("done" + (i * RACK_LEVELS.length + k), x, y, Z.rack)]));
  });
  along(0, out);
  return { nodes, edges };
}

/** The shortest way from one place to another, without the start. */
export function route({ nodes, edges }, from, to) {
  const length = new Map([[from, 0]]), before = new Map(), open = new Set([from]);
  while (open.size > 0) {
    let here = null;
    for (const key of open) if (here === null || length.get(key) < length.get(here)) here = key;
    if (here === to) break;
    open.delete(here);
    for (const next of edges.get(here)) {
      const a = nodes.get(here), b = nodes.get(next), total = length.get(here) + Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
      if (total < (length.get(next) ?? Infinity)) { length.set(next, total); before.set(next, here); open.add(next); }
    }
  }
  const way = [];
  for (let key = to; key !== from; key = before.get(key)) {
    if (key === undefined) return [to];
    way.unshift(key);
  }
  return way;
}

// ---------- belts and machines ----------

/** A roller belt along x or z. */
export function belt(g, c, axis, from, to, across, width = 1.02) {
  const length = to - from, edge = { edge: c.edge, edgeAlpha: 0.75 }, w = width / 2, rail = 0.09;
  const put = (a, b, da, db, y, dy, col, o) => (axis === "x" ? g.box(a, y, b, da, dy, db, col, o) : g.box(b, y, a, db, dy, da, col, o));
  put(from, across - w - rail, length, rail, BELT - 0.24, 0.28, c.body, edge);
  put(from, across + w, length, rail, BELT - 0.24, 0.28, c.body, edge);
  put(from, across - w, length, width, BELT - 0.22, 0.08, c.deck);
  const count = Math.max(1, Math.round(length / 0.24)), r = 0.17;
  for (let i = 0; i < count; i++) {
    const a = from + (length * (i + 0.5)) / count, y = BELT - r / 2;
    const m = axis === "x" ? turnX(move(IDENTITY, a, y, across), Math.PI / 2) : turnZ(move(IDENTITY, across, y, a), Math.PI / 2);
    g.solid("roller", scale(m, r, width, r), c.roller, { noShadow: true });
  }
  const legs = Math.max(2, Math.round(length / 2.4) + 1);
  for (let i = 0; i < legs; i++) {
    const a = from + 0.15 + ((length - 0.42) * i) / (legs - 1);
    for (const b of [across - w - rail, across + w]) put(a, b, 0.12, rail, 0, BELT - 0.24, c.bodyDark, edge);
  }
  if (axis === "x") g.contact(from, across - w, length, width, 0.35, c.shadow); else g.contact(across - w, from, width, length, 0.35, c.shadow);
}

/** A line painted on the floor, or light that runs along it when `flow` is given. */
export function floorLine(g, points, width, col, alpha, flow = null) {
  let done = 0;
  for (let i = 0; i + 1 < points.length; i++) {
    const [x0, z0] = points[i], [x1, z1] = points[i + 1], length = Math.hypot(x1 - x0, z1 - z0);
    const ux = (x1 - x0) / 2, uz = (z1 - z0) / 2, k = width / length;
    g.decal(flow ? 3 : 6, [(x0 + x1) / 2, flow ? 0.022 : 0.016, (z0 + z1) / 2], [ux, 0, uz], [-uz * k, 0, ux * k], col, alpha, flow ? { a: done, b: flow, add: true } : {});
    done += length;
  }
}

/** Upright text painted on the floor. Returns its width. */
export const paint = (g, text, x, z, height, col, alpha, weight) => g.text(text, [x, 0.024, z], [1, 0, 0], FLOOR_UP, height, col, alpha, "left", weight);

/** The sign faces of things: towards the viewer's right (+z) and left (-x). */
export const signFront = (g, text, x, y, z, height, col, alpha = 1, align = "centre") => g.text(text, [x, y, z + 0.006], [1, 0, 0], [0, 1, 0], height, col, alpha, align);
export const signSide = (g, text, x, y, z, height, col, alpha = 1) => g.text(text, [x - 0.006, y, z], [0, 0, 1], [0, 1, 0], height, col, alpha);

/** A gate over a belt that runs along x. */
export function portal(g, c, x, z, title, col) {
  const edge = { edge: c.edge };
  for (const s of [-1, 1]) {
    const pz = z + s * 0.86 - 0.14;
    g.box(x - 0.2, 0, pz - 0.06, 0.4, 0.1, 0.4, c.bodyDark, edge);
    g.box(x - 0.14, 0.1, pz, 0.28, 2.05, 0.28, c.body, edge);
    g.contact(x - 0.2, pz - 0.06, 0.4, 0.4, 0.3, c.shadow);
  }
  g.box(x - 0.2, 2.15, z - 1.02, 0.4, 0.5, 2.04, c.bodyLight, edge);
  signSide(g, title, x - 0.2, 2.4, z, 0.42, col);
}

/** The bench of a lane, with the pole for its lamp. */
export function bench(g, c, z) {
  const edge = { edge: c.edge };
  g.box(AT.bay - 1.15, 0, z - 0.62, 2.3, BELT - 0.1, 1.24, c.body, edge);
  g.box(AT.bay - 1.22, BELT - 0.1, z - 0.7, 2.44, 0.1, 1.4, c.bodyLight, edge);
  for (const x of [-0.38, 0.38]) g.box(AT.bay + x - 0.01, 0.06, z + 0.62, 0.02, BELT - 0.22, 0.012, c.bodyDark);
  g.contact(AT.bay - 1.15, z - 0.62, 2.3, 1.24, 0.45, c.shadow);
  g.cylinder(AT.bay + 1.02, BELT, z - 0.5, 0.035, 0.95, c.bodyLight);
}

/** The turntable on which reviewers look at a change, and the panel with one lamp per review. */
export function reviewTable(g, c, z, { panel, lamps }) {
  const edge = { edge: c.edge }, x = AT.review;
  g.cylinder(x, 0, z, 0.55, BELT - 0.1, c.bodyDark, edge);
  g.cylinder(x, BELT - 0.1, z, 0.88, 0.1, c.bodyLight, edge);
  g.contact(x - 0.6, z - 0.6, 1.2, 1.2, 0.5, c.shadow);
  g.cylinder(panel, 0, z - 0.95, 0.05, 1.5, c.bodyLight);
  g.box(panel - 0.22, 1.5, z - 1.02, 0.44, 0.12 + lamps * LAMP, 0.14, c.bodyDark, edge);
}

/** The height of one lamp on the panel, and where the lamp of a review is: the first one on top. */
const LAMP = 0.22;
export const lampY = (lamp, lamps) => 1.58 + (lamps - 1 - lamp) * LAMP;

/** The board of the tracker, behind the queue. */
export function trackerBoard(g, c) {
  const edge = { edge: c.edge }, x = 1.1, z = -2.3;
  for (const px of [x + 0.4, x + 5]) g.box(px, 0, z - 0.12, 0.16, 1.2, 0.16, c.bodyDark, edge);
  g.box(x, 1.1, z, 5.6, 2.5, 0.16, c.body, edge);
  g.box(x + 0.12, 1.22, z + 0.16, 5.36, 2.26, 0.02, c.deck);
  g.contact(x, z - 0.1, 5.6, 0.4, 0.5, c.shadow);
  for (let i = 0; i < 4; i++) g.box(x + 0.3 + i * 1.28, 1.4, z + 0.18, 1.14, 1.3, 0.01, c.bodyDark);
}

/** The smelter: the orchestrator of the factory. Its fire and its windows are drawn by the scene. */
export function furnace(g, c) {
  const [x, z] = FURNACE, edge = { edge: c.edge };
  g.box(x - 2, 0, z - 1.9, 4, 0.35, 3.8, c.bodyDark, edge);
  g.contact(x - 2, z - 1.9, 4, 3.8, 0.8, c.shadow);
  g.cylinder(x, 0.35, z, 1.6, 0.35, c.body, edge);
  g.cylinder(x, 0.7, z, 1.38, 2.3, c.bodyDark, edge);
  for (const y of [1.0, 2.7]) g.cylinder(x, y, z, 1.46, 0.16, c.bodyLight, edge);
  for (const [y, r] of [[3.0, 1.02], [3.2, 1.16], [3.4, 1.3], [3.6, 1.42], [3.8, 1.5]]) g.cylinder(x, y, z, r, 0.2, c.body, y > 3.7 ? edge : {});
  g.cylinder(x, 4.0, z, 1.62, 0.14, c.bodyLight, edge);
  g.box(x - 1.5, 0.35, z + 1.55, 3, 0.75, 0.2, c.body, edge);
  signFront(g, "SPECSMELTER", x, 0.73, z + 1.75, 0.4, c.text);
  // Pipes to the lanes.
  g.box(x + 1.3, 0.35, z - 0.25, 1.25, 0.5, 0.5, c.body, edge);
}

/** The shelf for what is merged. */
export function rack(g, c, { X, Z }) {
  const edge = { edge: c.edge }, x0 = X.rack[0] - 0.65, x1 = X.rack[4] + 0.65, z0 = Z.rack - 0.55, depth = 1.1;
  for (const y of RACK_LEVELS) g.box(x0, y - 0.1, z0, x1 - x0, 0.1, depth, c.body, edge);
  for (const x of [x0 - 0.06, (x0 + x1) / 2 - 0.06, x1 - 0.06]) for (const z of [z0, z0 + depth - 0.1]) if (z === z0 || x !== (x0 + x1) / 2 - 0.06) g.box(x, 0, z, 0.12, 3.75, 0.1, c.bodyDark, edge);
  g.box(x0 - 0.06, 3.75, z0, x1 - x0 + 0.12, 0.62, 0.16, c.body, edge);
  signFront(g, "MERGED", (x0 + x1) / 2, 4.06, z0 + 0.16, 0.42, c.text);
  g.contact(x0, z0, x1 - x0, depth, 0.6, c.shadow);
}

// ---------- figures ----------

const cos = Math.cos, sin = Math.sin;

/**
 * An agent or a person. `m` stands on the floor and looks along +z.
 * Pose: walk 0..1 with phase, sit 0..1, arms [[shoulder, elbow, outwards], ...] for right and left,
 * lean, look [sideways, down], lamp (colour of the chest lamp), eyes 0..1, size.
 */
export function figure(g, c, m, person, col, pose) {
  const p = { walk: 0, phase: 0, sit: 0, lean: 0, look: [0, 0], arms: [[0, 0.15, 0.1], [0, 0.15, 0.1]], eyes: 1, size: 1, ...pose };
  const dark = mix(c.bodyDark, col, 0.18), soft = mix(col, c.black, 0.22);
  const base = scale(m, p.size, p.size, p.size);
  const hip = person ? 0.92 : 0.8, thigh = hip * 0.49, shin = hip * 0.45;
  const bounce = p.walk * Math.abs(sin(p.phase)) * 0.035;
  const pelvis = move(base, 0, hip + bounce - p.sit * (hip - 0.52), 0);
  const part = (shape, at, w, h, d, k, o) => g.solid(shape, scale(at, w, h, d), k, o);

  part("rounded", pelvis, 0.32, 0.22, 0.26, dark);
  const torso = turnX(pelvis, p.lean);
  if (person) {
    part("rounded", move(torso, 0, 0.32, 0), 0.44, 0.62, 0.28, col);
    part("rounded", move(torso, 0, 0.36, 0.02), 0.455, 0.34, 0.285, c.warn);
    part("box", move(torso, 0, 0.36, 0.158), 0.36, 0.05, 0.012, c.helmet);
  } else {
    part("rounded", move(torso, 0, 0.31, 0), 0.5, 0.52, 0.36, col);
    part("rounded", move(torso, 0, 0.32, 0.1), 0.34, 0.3, 0.2, dark);
    part("ball", move(torso, 0, 0.33, 0.2), 0.1, 0.1, 0.05, p.lamp || col, { glow: 1, noShadow: true });
  }

  const neck = turnX(turnY(move(torso, 0, person ? 0.72 : 0.62, 0), p.look[0]), p.look[1]);
  if (person) {
    part("ball", move(neck, 0, 0.1, 0.01), 0.24, 0.3, 0.27, col);
    part("ball", move(neck, 0, 0.18, -0.005), 0.28, 0.23, 0.31, c.helmet);
    part("cylinder", move(neck, 0, 0.18, 0.045), 0.28, 0.02, 0.36, c.helmet);
  } else {
    part("rounded", move(neck, 0, 0.17, 0), 0.46, 0.36, 0.4, col);
    part("rounded", move(neck, 0, 0.17, 0.13), 0.37, 0.21, 0.18, c.visor);
    for (const s of [-1, 1]) {
      part("ball", move(neck, s * 0.085, 0.18, 0.215), 0.07, 0.012 + 0.07 * p.eyes, 0.03, p.eyes > 0.3 ? c.helmet : soft, { glow: 0.95, noShadow: true });
      part("cylinder", turnZ(move(neck, s * 0.24, 0.17, 0), Math.PI / 2), 0.16, 0.05, 0.16, dark);
    }
    part("cylinder", move(neck, 0, 0.4, 0), 0.025, 0.14, 0.025, dark);
    part("ball", move(neck, 0, 0.49, 0), 0.075, 0.075, 0.075, p.lamp || col, { glow: 0.9, noShadow: true });
  }

  const arm = person ? 0.29 : 0.25, hands = [];
  [-1, 1].forEach((s, i) => {
    const [shoulder, elbow, out] = p.arms[i];
    const swing = p.walk * sin(p.phase + (s < 0 ? 0 : Math.PI)) * 0.55;
    const joint = turnX(turnZ(move(torso, s * (person ? 0.25 : 0.29), person ? 0.52 : 0.46, 0), s * out), shoulder + swing);
    part("ball", joint, 0.16, 0.16, 0.16, dark);
    part("rounded", move(joint, 0, -arm * 0.52, 0), 0.125, arm * 1.05, 0.135, person ? col : soft);
    const fore = turnX(move(joint, 0, -arm, 0), -elbow - p.walk * 0.3);
    part("rounded", move(fore, 0, -arm * 0.5, 0), 0.11, arm * 1.05, 0.12, col);
    const hand = move(fore, 0, -arm * 1.05, 0);
    part("ball", hand, 0.13, 0.13, 0.13, person ? col : dark);
    hands.push(hand);

    const step = p.walk * sin(p.phase + (s < 0 ? Math.PI : 0));
    const leg = turnX(move(pelvis, s * 0.105, -0.04, 0), -step * 0.55 - p.sit * 1.5);
    part("rounded", move(leg, 0, -thigh * 0.5, 0), 0.16, thigh * 1.08, 0.18, person ? c.bodyDark : soft);
    const knee = turnX(move(leg, 0, -thigh, 0), p.walk * Math.max(0, cos(p.phase + (s < 0 ? Math.PI : 0))) * 0.8 + p.sit * 1.45);
    part("rounded", move(knee, 0, -shin * 0.5, 0), 0.135, shin * 1.08, 0.15, person ? c.bodyDark : col);
    part("rounded", move(knee, 0, -shin - 0.02, 0.05), 0.15, 0.1, 0.28, dark);
  });
  return hands;
}
