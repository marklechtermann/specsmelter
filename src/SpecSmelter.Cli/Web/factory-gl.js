// The renderer of the factory view: WebGL 2, no dependencies. It draws two things, both instanced:
// solids (boxes, cylinders, rounded parts) with light, one shadow map and drawn edges, and flat
// decals (text, glows, soft shadows, light lines). factory.js says what stands where.
//
// World axes: x along the flow, y up, z towards the viewer. Units are metres. The camera never
// turns: it looks from one fixed direction without perspective, and only pans and zooms.

const AZIMUTH = (35 * Math.PI) / 180;
const ELEVATION = (28 * Math.PI) / 180;
const ca = Math.cos(AZIMUTH), sa = Math.sin(AZIMUTH), ce = Math.cos(ELEVATION), se = Math.sin(ELEVATION);

export const RIGHT = [ca, 0, sa];
export const UP = [sa * se, ce, -ca * se];
export const TO_CAMERA = [-sa * ce, se, ca * ce];

/** Text on the floor stands upright on the screen when its height runs along this vector. */
export const FLOOR_UP = (() => {
  const k = Math.hypot(ca, sa * se) / (se / ca);
  return [(sa / ca) * k, 0, -k];
})();

const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

/** A point of the world on the screen plane, in metres, y up. */
export const project = (p) => [dot(p, RIGHT), dot(p, UP)];

// ---------- matrices: affine, three rows of four ----------

export const IDENTITY = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

export function move(m, x, y, z) {
  return [
    m[0], m[1], m[2], m[0] * x + m[1] * y + m[2] * z + m[3],
    m[4], m[5], m[6], m[4] * x + m[5] * y + m[6] * z + m[7],
    m[8], m[9], m[10], m[8] * x + m[9] * y + m[10] * z + m[11]];
}

export function scale(m, x, y, z) {
  return [m[0] * x, m[1] * y, m[2] * z, m[3], m[4] * x, m[5] * y, m[6] * z, m[7], m[8] * x, m[9] * y, m[10] * z, m[11]];
}

function turn(m, a, i, j) {
  const c = Math.cos(a), s = Math.sin(a), r = m.slice();
  for (const row of [0, 4, 8]) {
    r[row + i] = m[row + i] * c + m[row + j] * s;
    r[row + j] = m[row + j] * c - m[row + i] * s;
  }
  return r;
}

export const turnX = (m, a) => turn(m, a, 1, 2);
export const turnY = (m, a) => turn(m, a, 2, 0);
export const turnZ = (m, a) => turn(m, a, 0, 1);

// ---------- colours ----------

const colours = new Map();

/** "#rrggbb" as linear light. */
export function colour(hex) {
  let c = colours.get(hex);
  if (!c) {
    const n = parseInt(hex.slice(1), 16);
    c = [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((v) => Math.pow(v / 255, 2.2));
    colours.set(hex, c);
  }
  return c;
}

export const mix = (a, b, k) => [a[0] + (b[0] - a[0]) * k, a[1] + (b[1] - a[1]) * k, a[2] + (b[2] - a[2]) * k];

// ---------- shapes: all fit into the cube from -0.5 to 0.5 ----------

function boxShape() {
  const v = [];
  for (const [n, a, b] of [[[0, 1, 0], [0, 0, 1], [1, 0, 0]], [[0, -1, 0], [1, 0, 0], [0, 0, 1]], [[0, 0, 1], [1, 0, 0], [0, 1, 0]],
    [[0, 0, -1], [0, 1, 0], [1, 0, 0]], [[1, 0, 0], [0, 1, 0], [0, 0, 1]], [[-1, 0, 0], [0, 0, 1], [0, 1, 0]]]) {
    for (const [s, t] of [[-1, -1], [1, -1], [1, 1], [-1, -1], [1, 1], [-1, 1]]) {
      for (let i = 0; i < 3; i++) v.push((n[i] + a[i] * s + b[i] * t) / 2);
      v.push(...n);
    }
  }
  return v;
}

/** A turned part. The profile is a list of [radius, height, normal outwards, normal upwards]. */
function turned(profile, segments) {
  const v = [];
  const at = ([r, y, nr, ny], i) => {
    const a = (i / segments) * 2 * Math.PI, c = Math.cos(a), s = Math.sin(a);
    return [r * c, y, r * s, nr * c, ny, nr * s];
  };
  for (let k = 0; k + 1 < profile.length; k += 1) {
    if (profile[k].skip) continue;
    for (let i = 0; i < segments; i++) {
      const a = at(profile[k], i), b = at(profile[k], i + 1), c = at(profile[k + 1], i + 1), d = at(profile[k + 1], i);
      v.push(...a, ...c, ...b, ...a, ...d, ...c);
    }
  }
  return v;
}

function cylinderShape() {
  const profile = [[0, -0.5, 0, -1], [0.5, -0.5, 0, -1], [0.5, -0.5, 1, 0], [0.5, 0.5, 1, 0], [0.5, 0.5, 0, 1], [0, 0.5, 0, 1]];
  profile[1].skip = profile[3].skip = true;
  return turned(profile, 24);
}

/** There are more than a thousand rollers, and nobody sees their ends. */
const rollerShape = () => turned([[0.5, -0.5, 1, 0], [0.5, 0.5, 1, 0]], 10);

/** Between a ball (power 2) and a cylinder (high power). */
function roundedShape(power, rings, segments) {
  const profile = [];
  for (let i = 0; i <= rings; i++) {
    const a = -Math.PI / 2 + (i / rings) * Math.PI;
    const c = Math.max(0, Math.cos(a)), s = Math.sin(a);
    const r = Math.pow(c, 2 / power) / 2, y = (Math.sign(s) * Math.pow(Math.abs(s), 2 / power)) / 2;
    const nr = Math.pow(2 * r, power - 1), ny = Math.sign(y) * Math.pow(Math.abs(2 * y), power - 1), l = Math.hypot(nr, ny) || 1;
    profile.push([r, y, nr / l, ny / l]);
  }
  return turned(profile, segments);
}

// ---------- shaders ----------

const SOLID_IN = `#version 300 es
  precision highp float;
  layout(location=0) in vec3 aPosition; layout(location=1) in vec3 aNormal;
  layout(location=2) in vec4 iRow0; layout(location=3) in vec4 iRow1; layout(location=4) in vec4 iRow2;
  layout(location=5) in vec4 iColour; layout(location=6) in vec4 iEdge; layout(location=7) in vec4 iKind;
  vec3 world() { vec4 p = vec4(aPosition, 1.0); return vec3(dot(iRow0, p), dot(iRow1, p), dot(iRow2, p)); }
`;

const SOLID_VS = SOLID_IN + `
  uniform mat4 uView, uSunView;
  out vec3 vLocal, vLocalNormal, vNormal, vWorld, vSun;
  flat out vec3 vSize; flat out vec4 vColour, vEdge, vKind;
  void main() {
    vec3 x = vec3(iRow0.x, iRow1.x, iRow2.x), y = vec3(iRow0.y, iRow1.y, iRow2.y), z = vec3(iRow0.z, iRow1.z, iRow2.z);
    vWorld = world();
    vNormal = x * (aNormal.x / dot(x, x)) + y * (aNormal.y / dot(y, y)) + z * (aNormal.z / dot(z, z));
    vLocal = aPosition; vLocalNormal = aNormal; vSize = vec3(length(x), length(y), length(z));
    vColour = iColour; vEdge = iEdge; vKind = iKind;
    vSun = (uSunView * vec4(vWorld + normalize(vNormal) * 0.03, 1.0)).xyz * 0.5 + 0.5;
    gl_Position = uView * vec4(vWorld, 1.0);
  }`;

// Kinds: 0 box, 1 cylinder, 2 rounded part, 3 floor, 4 roller of a belt, 5 ticket.
const SOLID_FS = `#version 300 es
  precision highp float; precision highp sampler2DShadow;
  uniform sampler2DShadow uShadow;
  uniform vec3 uSunDirection, uToCamera, uSun, uSky, uGround, uBuilt, uMelt;
  uniform float uLight, uBelt, uTime, uTexel;
  in vec3 vLocal, vLocalNormal, vNormal, vWorld, vSun;
  flat in vec3 vSize; flat in vec4 vColour, vEdge, vKind;
  out vec4 result;

  float sunlight() {
    if (vSun.x < 0.0 || vSun.x > 1.0 || vSun.y < 0.0 || vSun.y > 1.0) return 1.0;
    float s = 0.0;
    for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) s += texture(uShadow, vec3(vSun.xy + vec2(i, j) * uTexel, vSun.z - 0.0012));
    return s / 9.0;
  }
  // 1 on the edge, 0 away from it. Small faces fade out, or a distant shelf would be nothing but lines.
  float edge(float distance, float extent) {
    float pixel = max(fwidth(distance), 1e-5);
    return (1.0 - smoothstep(0.6, 1.5, distance / pixel)) * smoothstep(3.0, 9.0, extent / pixel);
  }
  float grid(vec2 p, float cell) {
    vec2 d = abs(fract(p / cell + 0.5) - 0.5) * cell, w = fwidth(p);
    vec2 l = 1.0 - smoothstep(vec2(0.0), w * 1.2, d);
    return max(l.x, l.y);
  }

  void main() {
    int kind = int(vKind.x + 0.5);
    vec3 normal = normalize(vNormal), albedo = vColour.rgb, extra = vec3(0.0);
    float line = 0.0, high = 1.0;

    if (kind == 0 || kind == 5) {
      vec3 d = (0.5 - abs(vLocal)) * vSize, n = abs(vLocalNormal);
      if (n.y > 0.5) line = max(edge(d.x, vSize.x), edge(d.z, vSize.z));
      else {
        float top = vLocal.y > 0.0 ? edge(d.y, vSize.y) : 0.0, foot = vLocal.y < 0.0 ? edge(d.y, vSize.y) : 0.0;
        float side = n.x > 0.5 ? edge(d.z, vSize.z) : edge(d.x, vSize.x);
        line = max(top, max(side, foot)); high = top > 0.0 ? 1.0 : 0.6;
        albedo *= mix(0.74, 1.05, vLocal.y + 0.5);
      }
    } else if (kind == 1) {
      if (abs(vLocalNormal.y) > 0.5) line = edge((0.5 - length(vLocal.xz)) * vSize.x, vSize.x);
      else { line = vLocal.y > 0.0 ? edge((0.5 - vLocal.y) * vSize.y, vSize.y) : 0.0; albedo *= mix(0.72, 1.05, vLocal.y + 0.5); }
    } else if (kind == 2) {
      albedo *= mix(0.42, 1.0, smoothstep(0.0, 0.42, dot(normal, uToCamera)));
    } else if (kind == 3) {
      if (vLocalNormal.y > 0.5) {
        albedo = mix(albedo, vEdge.rgb, 0.10 * grid(vWorld.xz, 1.0) + 0.16 * grid(vWorld.xz, 5.0));
        line = max(edge((0.5 - abs(vLocal.x)) * vSize.x, vSize.x), edge((0.5 - abs(vLocal.z)) * vSize.z, vSize.z));
      }
    } else if (kind == 4) {
      albedo *= 0.8 + 0.35 * smoothstep(0.55, 0.95, cos(atan(vLocal.z, vLocal.x) + uBelt));
    }

    if (kind == 5) {
      // The ticket fills from below: dark is the ticket, light is the change that the agent made of it.
      float h = vLocal.y + 0.5, level = vKind.y;
      if (abs(vLocalNormal.y) < 0.5) level += 0.02 * sin((vWorld.x + vWorld.z) * 9.0 + uTime * 3.0) * vKind.z;
      float built = smoothstep(level + 0.01, level - 0.01, h);
      albedo = mix(albedo, uBuilt * mix(0.74, 1.05, h), built);
      extra = uMelt * vKind.z * (exp(-abs(h - level) * 26.0) + 0.35 * built * exp(-(level - h) * 6.0));
    }

    float lit = max(dot(normal, uSunDirection), 0.0);
    if (lit > 0.0) lit *= sunlight();
    vec3 light = (mix(uGround, uSky, normal.y * 0.5 + 0.5) + uSun * lit) * uLight;
    vec3 c = albedo * light;
    c = mix(c, vEdge.rgb * high * mix(uLight, 1.0, vKind.z), line * vEdge.a);
    c = mix(c + extra, vColour.rgb, vColour.a);
    result = vec4(pow(c, vec3(1.0 / 2.2)), 1.0);
  }`;

const SHADOW_VS = SOLID_IN + `
  uniform mat4 uSunView;
  void main() { gl_Position = iKind.w > 0.5 ? vec4(2.0, 2.0, 2.0, 1.0) : uSunView * vec4(world(), 1.0); }`;
const SHADOW_FS = `#version 300 es
  precision mediump float; void main() {}`;

const DECAL_VS = `#version 300 es
  precision highp float;
  layout(location=0) in vec2 aCorner;
  layout(location=2) in vec3 iCentre; layout(location=3) in vec3 iU; layout(location=4) in vec3 iV;
  layout(location=5) in vec4 iColour; layout(location=6) in vec4 iCell; layout(location=7) in vec4 iKind;
  uniform mat4 uView;
  out vec2 vAt, vCell; flat out vec2 vHalf; flat out vec4 vColour, vKind;
  void main() {
    vAt = aCorner; vCell = mix(iCell.xy, iCell.zw, vec2(aCorner.x, -aCorner.y) * 0.5 + 0.5);
    vHalf = vec2(length(iU), length(iV)); vColour = iColour; vKind = iKind;
    gl_Position = uView * vec4(iCentre + iU * aCorner.x + iV * aCorner.y, 1.0);
  }`;

// Kinds: 0 text, 1 soft shadow of a rectangle, 2 round glow, 3 dashes that run along a line, 4 ring,
// 5 beam that fades out, 6 plain, 7 flame or smoke. iKind.w: 1 adds light, 0 covers.
const DECAL_FS = `#version 300 es
  precision highp float;
  uniform sampler2D uAtlas; uniform float uTime;
  in vec2 vAt, vCell; flat in vec2 vHalf; flat in vec4 vColour, vKind;
  out vec4 result;
  float hash(vec2 p) { p = fract(p * vec2(123.34, 456.21)); p += dot(p, p + 45.32); return fract(p.x * p.y); }
  float noise(vec2 p) {
    vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y);
  }
  void main() {
    int kind = int(vKind.x + 0.5); float a = 1.0, r = length(vAt);
    if (kind == 0) a = texture(uAtlas, vCell).a;
    else if (kind == 1) {
      vec2 d = abs(vAt) * vHalf - (vHalf - vKind.y);
      a = 1.0 - smoothstep(-vKind.y * 0.4, vKind.y, length(max(d, 0.0)) + min(max(d.x, d.y), 0.0));
    }
    else if (kind == 2) { a = max(0.0, 1.0 - r); a = a * a * (0.55 + 0.9 * a * a); }
    else if (kind == 3) {
      float along = (vAt.x * 0.5 + 0.5) * vHalf.x * 2.0 + vKind.y - uTime * vKind.z;
      a = smoothstep(0.5, 0.42, abs(fract(along / 0.9) - 0.5) * 1.55) * smoothstep(1.0, 0.55, abs(vAt.y));
    }
    else if (kind == 4) { float w = max(fwidth(r) * 1.5, 0.05); a = smoothstep(w, 0.0, abs(r - 0.92)); }
    else if (kind == 5) a = (1.0 - (vAt.y * 0.5 + 0.5)) * smoothstep(1.0, 0.7, abs(vAt.x));
    else if (kind == 7) {
      float h = vAt.y * 0.5 + 0.5, n = noise(vec2(vAt.x * 2.2 + vKind.y, h * 2.6 - uTime * vKind.z)) - 0.5;
      float w = 1.15 * sqrt(h) * (1.0 - h) + 0.02; a = smoothstep(w, w * 0.1, abs(vAt.x + n * h * 1.3)) * (1.0 - h * h);
    }
    a *= vColour.a;
    if (a < 0.003) discard;
    result = vec4(pow(vColour.rgb, vec3(1.0 / 2.2)) * a, a * (1.0 - vKind.w));
  }`;

// ---------- batches ----------

const SOLID_LAYOUT = [4, 4, 4, 4, 4, 4];
const DECAL_LAYOUT = [3, 3, 3, 4, 4, 4];

class Batch {
  constructor(gl, shape, shapeSizes, layout) {
    this.gl = gl;
    this.stride = layout.reduce((a, b) => a + b, 0);
    this.data = new Float32Array(this.stride * 64);
    this.count = 0;
    this.capacity = 0;
    const width = shapeSizes.reduce((a, b) => a + b, 0);
    this.vertices = shape.length / width;
    this.vao = gl.createVertexArray();
    gl.bindVertexArray(this.vao);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(shape), gl.STATIC_DRAW);
    let offset = 0;
    shapeSizes.forEach((size, i) => {
      gl.enableVertexAttribArray(i);
      gl.vertexAttribPointer(i, size, gl.FLOAT, false, width * 4, offset * 4);
      offset += size;
    });
    this.buffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, this.buffer);
    offset = 0;
    layout.forEach((size, i) => {
      gl.enableVertexAttribArray(i + 2);
      gl.vertexAttribPointer(i + 2, size, gl.FLOAT, false, this.stride * 4, offset * 4);
      gl.vertexAttribDivisor(i + 2, 1);
      offset += size;
    });
    gl.bindVertexArray(null);
  }

  clear() { this.count = 0; }

  /** Where the next instance goes; the caller fills in `stride` numbers. */
  next() {
    const at = this.count++ * this.stride;
    if (at + this.stride > this.data.length) {
      const larger = new Float32Array(this.data.length * 2);
      larger.set(this.data);
      this.data = larger;
    }
    return at;
  }

  upload() {
    const gl = this.gl;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.buffer);
    if (this.capacity < this.data.length) {
      this.capacity = this.data.length;
      gl.bufferData(gl.ARRAY_BUFFER, this.data, gl.DYNAMIC_DRAW);
    } else if (this.count > 0) {
      gl.bufferSubData(gl.ARRAY_BUFFER, 0, this.data, 0, this.count * this.stride);
    }
  }

  draw() {
    if (this.count === 0) return;
    this.gl.bindVertexArray(this.vao);
    this.gl.drawArraysInstanced(this.gl.TRIANGLES, 0, this.vertices, this.count);
  }
}

const NO_EDGE = [0, 0, 0];

/** One list of things to draw. The still parts of the factory are one layer, what moves is another. */
export class Layer {
  constructor(renderer) {
    const { gl, shapes } = renderer;
    this.atlas = renderer.atlas;
    /** On a light page a glow cannot add light, there it covers with its colour. */
    this.addsLight = true;
    this.solids = Object.fromEntries(Object.entries(shapes).map(([name, shape]) => [name, new Batch(gl, shape, [3, 3], SOLID_LAYOUT)]));
    this.decals = new Batch(gl, [-1, -1, 1, -1, 1, 1, -1, -1, 1, 1, -1, 1], [2], DECAL_LAYOUT);
  }

  clear() {
    for (const batch of Object.values(this.solids)) batch.clear();
    this.decals.clear();
  }

  upload() {
    for (const batch of Object.values(this.solids)) batch.upload();
    this.decals.upload();
  }

  /**
   * A solid under a matrix that maps the unit cube to its place.
   * Options: glow 0..1 (light of its own), edge and edgeAlpha, kind, level and melt (tickets), noShadow.
   */
  solid(shape, m, c, o = {}) {
    const batch = this.solids[shape], at = batch.next(), d = batch.data, e = o.edge || NO_EDGE;
    d.set(m, at);
    d[at + 12] = c[0]; d[at + 13] = c[1]; d[at + 14] = c[2]; d[at + 15] = o.glow || 0;
    d[at + 16] = e[0]; d[at + 17] = e[1]; d[at + 18] = e[2]; d[at + 19] = o.edge ? o.edgeAlpha ?? 1 : 0;
    d[at + 20] = o.kind ?? { box: 0, cylinder: 1, roller: 4 }[shape] ?? 2;
    d[at + 21] = o.level || 0; d[at + 22] = o.melt || 0; d[at + 23] = o.noShadow ? 1 : 0;
  }

  /** A box from its corner with the smallest coordinates. */
  box(x, y, z, dx, dy, dz, c, o) {
    this.solid("box", [dx, 0, 0, x + dx / 2, 0, dy, 0, y + dy / 2, 0, 0, dz, z + dz / 2], c, o);
  }

  /** A standing cylinder on the point (x, y, z). */
  cylinder(x, y, z, radius, height, c, o) {
    this.solid("cylinder", [radius * 2, 0, 0, x, 0, height, 0, y + height / 2, 0, 0, radius * 2, z], c, o);
  }

  /** A flat picture: centre, half axes, colour, opacity. Kinds are listed at the shader. */
  decal(kind, p, u, v, c, alpha, o = {}) {
    const batch = this.decals, at = batch.next(), d = batch.data, cell = o.cell;
    d.set(p, at); d.set(u, at + 3); d.set(v, at + 6); d.set(c, at + 9); d[at + 12] = alpha;
    d[at + 13] = cell ? cell.u0 : 0; d[at + 14] = cell ? cell.v0 : 0; d[at + 15] = cell ? cell.u1 : 0; d[at + 16] = cell ? cell.v1 : 0;
    d[at + 17] = kind; d[at + 18] = o.a || 0; d[at + 19] = o.b || 0; d[at + 20] = o.add && this.addsLight ? 1 : 0;
  }

  /** Text whose height is `height` metres along v. Returns its width in metres. */
  text(text, p, uDirection, vDirection, height, c, alpha, align = "centre", weight = 700) {
    const cell = this.atlas.text(text, weight), width = height * cell.aspect, h = height / 2, w = width / 2;
    const shift = align === "left" ? w : align === "right" ? -w : 0;
    this.decal(0, [p[0] + uDirection[0] * shift, p[1] + uDirection[1] * shift, p[2] + uDirection[2] * shift],
      uDirection.map((q) => q * w), vDirection.map((q) => q * h), c, alpha, { cell });
    return width;
  }

  /** A soft shadow where a thing touches the floor. */
  contact(x, z, dx, dz, soft = 0.4, alpha = 0.5, y = 0.012) {
    this.decal(1, [x + dx / 2, y, z + dz / 2], [dx / 2 + soft, 0, 0], [0, 0, -dz / 2 - soft], NO_EDGE, alpha, { a: soft });
  }

  /** A glow or flame that always faces the viewer. `towards` lifts it in front of what it belongs to. */
  facing(kind, p, width, height, c, alpha, o = {}) {
    const t = o.towards ?? 0.6, lift = o.foot ? height / 2 : 0;
    this.decal(kind, [0, 1, 2].map((i) => p[i] + TO_CAMERA[i] * t + UP[i] * lift),
      RIGHT.map((q) => (q * width) / 2), UP.map((q) => (q * height) / 2), c, alpha, { add: true, ...o });
  }
}

// ---------- text ----------

const ATLAS = 2048;
const FONT = 'system-ui, -apple-system, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif';

/** Every text that is drawn, once, in one texture. */
class Atlas {
  constructor(gl) {
    this.gl = gl;
    this.canvas = document.createElement("canvas");
    this.canvas.width = this.canvas.height = ATLAS;
    this.context = this.canvas.getContext("2d", { willReadFrequently: true });
    this.texture = gl.createTexture();
    this.reset();
  }

  reset() {
    this.context.clearRect(0, 0, ATLAS, ATLAS);
    this.cells = new Map();
    this.x = this.y = this.row = 0;
    this.full = false;
    this.changed = true;
  }

  text(text, weight) {
    const key = weight + text;
    const known = this.cells.get(key);
    if (known) return known;
    const c = this.context, size = 72, pad = 10, height = size + pad * 2;
    c.font = `${weight} ${size}px ${FONT}`;
    const width = Math.min(ATLAS, Math.ceil(c.measureText(text).width) + pad * 2);
    if (this.x + width > ATLAS) { this.x = 0; this.y += this.row; this.row = 0; }
    if (this.y + height > ATLAS) {
      // The scene clears the atlas and builds itself again before the next frame.
      this.full = true;
      return { u0: 0, v0: 0, u1: 0, v1: 0, aspect: width / height };
    }
    c.fillStyle = "#fff";
    c.textBaseline = "middle";
    c.fillText(text, this.x + pad, this.y + height / 2 + size * 0.04, ATLAS - pad * 2);
    const cell = { u0: this.x / ATLAS, v0: this.y / ATLAS, u1: (this.x + width) / ATLAS, v1: (this.y + height) / ATLAS, aspect: width / height };
    this.x += width;
    this.row = Math.max(this.row, height);
    this.cells.set(key, cell);
    this.changed = true;
    return cell;
  }

  bind() {
    const gl = this.gl;
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    if (!this.changed) return;
    this.changed = false;
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, this.canvas);
    gl.generateMipmap(gl.TEXTURE_2D);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
  }
}

// ---------- renderer ----------

function program(gl, vertex, fragment) {
  const p = gl.createProgram();
  for (const [type, source] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
    const s = gl.createShader(type);
    gl.shaderSource(s, source);
    gl.compileShader(s);
    if (!gl.getShaderParameter(s, gl.COMPILE_STATUS) && !gl.isContextLost()) throw new Error(gl.getShaderInfoLog(s));
    gl.attachShader(p, s);
  }
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS) && !gl.isContextLost()) throw new Error(gl.getProgramInfoLog(p));
  const uniforms = {};
  for (let i = 0; i < gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS); i++) {
    const { name } = gl.getActiveUniform(p, i);
    uniforms[name] = gl.getUniformLocation(p, name);
  }
  return { p, uniforms };
}

/** Column-major matrix of a view without perspective: scales and offsets along three axes. */
function viewMatrix(x, y, z, sx, sy, sz, ox, oy, oz) {
  return new Float32Array([x[0] * sx, y[0] * sy, z[0] * sz, 0, x[1] * sx, y[1] * sy, z[1] * sz, 0, x[2] * sx, y[2] * sy, z[2] * sz, 0, ox, oy, oz, 1]);
}

const unit = (v) => { const l = Math.hypot(...v); return v.map((q) => q / l); };
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

const SUN = unit([-0.42, 1, 0.5]);

export class Renderer {
  /** Throws when the browser has no WebGL 2. */
  constructor(canvas) {
    const gl = canvas.getContext("webgl2", { antialias: true, alpha: false, powerPreference: "low-power" });
    if (!gl) throw new Error("This browser does not offer WebGL 2, which the factory view needs.");
    this.canvas = canvas;
    this.gl = gl;
    this.solid = program(gl, SOLID_VS, SOLID_FS);
    this.shadow = program(gl, SHADOW_VS, SHADOW_FS);
    this.decal = program(gl, DECAL_VS, DECAL_FS);
    this.shapes = { box: boxShape(), cylinder: cylinderShape(), roller: rollerShape(), rounded: roundedShape(3.2, 10, 16), ball: roundedShape(2, 8, 14) };
    this.atlas = new Atlas(gl);

    this.shadowTarget = gl.createFramebuffer();
    this.setDetail(2);
    this.setBounds([[0, 0, 0], [10, 5, 10]]);
  }

  /** 2 is the best picture. 1 and 0 are for machines that draw without a graphics card. */
  setDetail(detail) {
    const { gl } = this;
    this.detail = detail;
    this.shadowSize = Math.min([1024, 2048, 4096][detail], gl.getParameter(gl.MAX_TEXTURE_SIZE));
    if (this.shadowMap) gl.deleteTexture(this.shadowMap);
    this.shadowMap = gl.createTexture();
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);
    gl.texStorage2D(gl.TEXTURE_2D, 1, gl.DEPTH_COMPONENT24, this.shadowSize, this.shadowSize);
    for (const [k, v] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE],
      [gl.TEXTURE_COMPARE_MODE, gl.COMPARE_REF_TO_TEXTURE], [gl.TEXTURE_COMPARE_FUNC, gl.LEQUAL]]) gl.texParameteri(gl.TEXTURE_2D, k, v);
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.shadowTarget);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.TEXTURE_2D, this.shadowMap, 0);
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
  }

  /** The corners of everything that can be seen. The shadow map covers exactly this. */
  setBounds(points) {
    const side = unit(cross([0, 0, 1], SUN)), up = cross(SUN, side);
    const range = (axis) => {
      const v = points.map((p) => dot(p, axis));
      const lo = Math.min(...v) - 0.5, hi = Math.max(...v) + 0.5;
      return [2 / (hi - lo), -(hi + lo) / (hi - lo)];
    };
    const [sx, ox] = range(side), [sy, oy] = range(up), [sz, oz] = range(SUN);
    this.sunView = viewMatrix(side, up, SUN, sx, sy, -sz, ox, oy, -oz);
    const depth = points.map((p) => dot(p, TO_CAMERA));
    this.depth = [Math.min(...depth) - 3, Math.max(...depth) + 3];
  }

  /**
   * Draws one frame. `camera` is { x, y, scale }: the point of the screen plane in the middle, and
   * how many CSS pixels one metre has. `look` holds the colours and lights of the theme.
   */
  render(layers, camera, look, time, belt) {
    const { gl, canvas } = this;
    if (gl.isContextLost()) return;
    const ratio = Math.min([0.75, 1, 2][this.detail], window.devicePixelRatio || 1);
    const width = Math.max(1, Math.round(canvas.clientWidth * ratio)), height = Math.max(1, Math.round(canvas.clientHeight * ratio));
    if (canvas.width !== width || canvas.height !== height) { canvas.width = width; canvas.height = height; }

    gl.enable(gl.DEPTH_TEST);
    gl.disable(gl.BLEND);
    gl.enable(gl.CULL_FACE);
    gl.depthMask(true);
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.shadowTarget);
    gl.viewport(0, 0, this.shadowSize, this.shadowSize);
    gl.clear(gl.DEPTH_BUFFER_BIT);
    gl.useProgram(this.shadow.p);
    gl.uniformMatrix4fv(this.shadow.uniforms.uSunView, false, this.sunView);
    for (const layer of layers) for (const batch of Object.values(layer.solids)) batch.draw();

    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, width, height);
    const [r, g, b] = look.background.map((v) => Math.pow(v, 1 / 2.2));
    gl.clearColor(r, g, b, 1);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    const sx = (2 * camera.scale) / canvas.clientWidth, sy = (2 * camera.scale) / canvas.clientHeight, [near, far] = this.depth;
    const view = viewMatrix(RIGHT, UP, TO_CAMERA, sx, sy, -2 / (far - near), -camera.x * sx, -camera.y * sy, (far + near) / (far - near));

    this.atlas.bind();
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);
    let u = this.solid.uniforms;
    gl.useProgram(this.solid.p);
    gl.uniformMatrix4fv(u.uView, false, view);
    gl.uniformMatrix4fv(u.uSunView, false, this.sunView);
    gl.uniform1i(u.uShadow, 0);
    gl.uniform3fv(u.uSunDirection, SUN);
    gl.uniform3fv(u.uToCamera, TO_CAMERA);
    for (const [name, value] of [["uSun", look.sun], ["uSky", look.sky], ["uGround", look.ground], ["uBuilt", look.built], ["uMelt", look.melt]]) gl.uniform3fv(u[name], value);
    gl.uniform1f(u.uLight, look.light);
    gl.uniform1f(u.uBelt, belt);
    gl.uniform1f(u.uTime, time);
    gl.uniform1f(u.uTexel, 1 / this.shadowSize);
    for (const layer of layers) for (const batch of Object.values(layer.solids)) batch.draw();

    u = this.decal.uniforms;
    gl.useProgram(this.decal.p);
    gl.uniformMatrix4fv(u.uView, false, view);
    gl.uniform1i(u.uAtlas, 1);
    gl.uniform1f(u.uTime, time);
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    gl.disable(gl.CULL_FACE);
    gl.depthMask(false);
    gl.enable(gl.POLYGON_OFFSET_FILL);
    gl.polygonOffset(-1, -2);
    for (const layer of layers) layer.decals.draw();
    gl.disable(gl.POLYGON_OFFSET_FILL);
    gl.bindVertexArray(null);
  }
}
