// The 3D view: plain WebGL2, no library. Z is up, one unit is one millimetre.
const VS = `#version 300 es
layout(location = 0) in vec3 pos; layout(location = 1) in vec3 normal; uniform mat4 mvp; out vec3 world; out vec3 facing;
void main() { world = pos; facing = normal; gl_Position = mvp * vec4(pos, 1.0); }`;
const FS = `#version 300 es
precision highp float;
in vec3 world; in vec3 facing; uniform vec3 color; uniform vec3 eye; uniform float lit; out vec4 frag;
void main() {
  if (lit < 0.5) { frag = vec4(color, 1.0); return; }
  vec3 n = normalize(facing);
  vec3 v = normalize(eye - world);
  float key = max(dot(n, normalize(vec3(0.5, -0.6, 0.7))), 0.0);
  float fill = max(dot(n, normalize(vec3(-0.8, 0.3, 0.2))), 0.0);
  float rim = pow(1.0 - max(dot(n, v), 0.0), 3.0);
  frag = vec4(color * (0.42 + 0.75 * key + 0.3 * fill) + 0.2 * rim, 1.0);
}`;

const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const unit = (a) => { const l = Math.hypot(...a) || 1; return a.map((v) => v / l); };
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
function mul(a, b) {
  const o = new Float32Array(16);
  for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) for (let k = 0; k < 4; k++) o[c * 4 + r] += a[k * 4 + r] * b[c * 4 + k];
  return o;
}
/** One normal per corner: smooth over the walls, sharp at the rim and the base. A normal per triangle draws every edge as a fine line. */
function shaded({ vertices: v, triangles: t }) {
  const faces = new Float32Array(t.length), around = Array.from({ length: v.length / 3 }, () => []), out = new Float32Array(t.length * 6);
  const at = (i) => [v[i * 3], v[i * 3 + 1], v[i * 3 + 2]];
  for (let f = 0; f < t.length; f += 3) {
    const a = at(t[f]), n = cross(sub(at(t[f + 1]), a), sub(at(t[f + 2]), a));     // its length is the area: big triangles count more
    faces.set(n, f);
    for (let k = 0; k < 3; k++) around[t[f + k]].push(f);
  }
  const face = (f) => [faces[f], faces[f + 1], faces[f + 2]];
  for (let c = 0; c < t.length; c++) {
    const own = unit(face(c - (c % 3))), sum = [0, 0, 0];
    for (const f of around[t[c]]) { const n = face(f); if (dot(own, unit(n)) > 0.7) for (let k = 0; k < 3; k++) sum[k] += n[k]; }
    out.set(at(t[c]), c * 6); out.set(unit(sum), c * 6 + 3);
  }
  return out;
}
export const HOME = { yaw: -0.9, pitch: 0.42, zoom: 1, pan: [0, 0, 0] };

export function createScene(canvas, onCamera) {
  const gl = canvas.getContext('webgl2', { antialias: true, alpha: true });
  if (!gl) return null;
  let program, model, grid, mesh = null, size = [70, 70, 90], colors = { model: [0.6, 0.4, 0.3], grid: [0.5, 0.5, 0.5] };
  let cam = { ...HOME }, queued = 0, frames = 0;

  function buffer(data, target) { const b = gl.createBuffer(); gl.bindBuffer(target, b); gl.bufferData(target, data, gl.STATIC_DRAW); return b; }
  function setup() {
    program = gl.createProgram();
    for (const [type, src] of [[gl.VERTEX_SHADER, VS], [gl.FRAGMENT_SHADER, FS]]) {
      const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s);
      if (!gl.getShaderParameter(s, gl.COMPILE_STATUS) && !gl.isContextLost()) throw new Error(gl.getShaderInfoLog(s));
      gl.attachShader(program, s);
    }
    gl.linkProgram(program);
    const lines = [];
    for (let i = -60; i <= 60; i += 10) lines.push(i, -60, -0.05, i, 60, -0.05, -60, i, -0.05, 60, i, -0.05);   // 10 mm squares
    grid = { v: buffer(new Float32Array(lines), gl.ARRAY_BUFFER), n: lines.length / 3 };
    if (mesh) upload();
  }
  function upload() {
    if (model) gl.deleteBuffer(model.v);
    model = { v: buffer(mesh, gl.ARRAY_BUFFER), n: mesh.length / 6 };
  }

  const axes = (yaw, pitch) => {
    const back = [Math.cos(pitch) * Math.cos(yaw), Math.cos(pitch) * Math.sin(yaw), Math.sin(pitch)], right = unit(cross([0, 0, 1], back));
    return { back, right, up: cross(back, right) };
  };
  /** The height to look at and the distance from which the pot and the whole plate fit, seen from the start position. */
  function fit(aspect) {
    const { back, right, up } = axes(HOME.yaw, HOME.pitch), f = 1 / Math.tan(0.32) / 0.92, points = [];
    for (const x of [-1, 1]) for (const y of [-1, 1]) points.push([x * 60, y * 60, 0], [(x * size[0]) / 2, (y * size[1]) / 2, 0], [(x * size[0]) / 2, (y * size[1]) / 2, size[2]]);
    let best = null;
    for (let k = 0; k <= 20; k++) {
      const z = (size[2] * k) / 20;
      const dist = Math.max(...points.map((p) => { const q = sub(p, [0, 0, z]); return dot(q, back) + f * Math.max(Math.abs(dot(q, up)), Math.abs(dot(q, right)) / aspect); }));
      if (!best || dist < best.dist) best = { z, dist };
    }
    return best;
  }
  function view() {
    const home = fit(canvas.width / Math.max(1, canvas.height)), dist = home.dist / cam.zoom;
    const target = [cam.pan[0], cam.pan[1], home.z + cam.pan[2]], { back, right, up } = axes(cam.yaw, cam.pitch);
    const eye = target.map((t, k) => t + back[k] * dist);
    return { eye, right, up, back, dist };
  }
  function draw() {
    queued = 0;
    if (gl.isContextLost() || !canvas.width) return;
    const { eye, right, up, back, dist } = view(), f = 1 / Math.tan(0.32), near = dist / 50, far = dist * 8;
    const aspect = canvas.width / canvas.height;
    const proj = new Float32Array([f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) / (near - far), -1, 0, 0, (2 * far * near) / (near - far), 0]);
    const look = new Float32Array([right[0], up[0], back[0], 0, right[1], up[1], back[1], 0, right[2], up[2], back[2], 0, -dot(right, eye), -dot(up, eye), -dot(back, eye), 1]);
    gl.viewport(0, 0, canvas.width, canvas.height);
    gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    gl.enable(gl.DEPTH_TEST);
    gl.useProgram(program);
    const at = (n) => gl.getUniformLocation(program, n);
    gl.uniformMatrix4fv(at('mvp'), false, mul(proj, look));
    gl.uniform3fv(at('eye'), eye);
    gl.enableVertexAttribArray(0);
    gl.bindBuffer(gl.ARRAY_BUFFER, grid.v); gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
    gl.uniform1f(at('lit'), 0); gl.uniform3fv(at('color'), colors.grid);
    gl.drawArrays(gl.LINES, 0, grid.n);
    if (model) {
      gl.bindBuffer(gl.ARRAY_BUFFER, model.v); gl.enableVertexAttribArray(1);
      gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 24, 0); gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 24, 12);
      gl.uniform1f(at('lit'), 1); gl.uniform3fv(at('color'), colors.model);
      gl.drawArrays(gl.TRIANGLES, 0, model.n);
      gl.disableVertexAttribArray(1);
    }
    canvas.dataset.frames = ++frames;
  }
  const redraw = () => { if (!queued) queued = requestAnimationFrame(draw); };     // only when something changed
  const move = (next) => { cam = next; onCamera(cam); canvas.dataset.cam = JSON.stringify(cam, (k, v) => (typeof v === 'number' ? Math.round(v * 1000) / 1000 : v)); redraw(); };

  const orbit = (dx, dy) => move({ ...cam, yaw: cam.yaw - dx * 0.008, pitch: Math.max(-1.45, Math.min(1.45, cam.pitch + dy * 0.008)) });
  const zoom = (factor) => move({ ...cam, zoom: Math.max(0.3, Math.min(8, cam.zoom * factor)) });
  function pan(dx, dy) {
    const { right, up, dist } = view(), k = (2 * dist * Math.tan(0.32)) / canvas.clientHeight;
    move({ ...cam, pan: cam.pan.map((p, i) => p - right[i] * dx * k + up[i] * dy * k) });
  }

  // Mouse: drag orbits, right/middle/Shift drag pans, wheel zooms. Touch: one finger orbits, two pinch and pan.
  const points = new Map();
  const mid = () => { const [a, b] = [...points.values()]; return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2, d: Math.hypot(a.x - b.x, a.y - b.y) }; };
  const on = {
    pointerdown(e) { canvas.setPointerCapture(e.pointerId); canvas.focus({ preventScroll: true }); points.set(e.pointerId, { x: e.clientX, y: e.clientY, pan: e.button > 0 || e.shiftKey }); },
    pointermove(e) {
      const p = points.get(e.pointerId);
      if (!p) return;
      const before = points.size === 2 ? mid() : null, dx = e.clientX - p.x, dy = e.clientY - p.y;
      p.x = e.clientX; p.y = e.clientY;
      if (before) { const after = mid(); pan(after.x - before.x, after.y - before.y); if (before.d > 0) zoom(after.d / before.d); }
      else if (p.pan) pan(dx, dy);
      else orbit(dx, dy);
    },
    pointerup(e) { points.delete(e.pointerId); },
    pointercancel(e) { points.delete(e.pointerId); },
    contextmenu(e) { e.preventDefault(); },
    wheel(e) { e.preventDefault(); zoom(Math.exp(-e.deltaY * (e.deltaMode ? 0.05 : 0.0015))); },
    keydown(e) {
      if (e.altKey || e.ctrlKey || e.metaKey) return;
      const k = { ArrowLeft: [-12, 0], ArrowRight: [12, 0], ArrowUp: [0, -12], ArrowDown: [0, 12] }[e.key];
      if (k) { if (e.shiftKey) pan(...k); else orbit(...k); }
      else if (e.key === '+' || e.key === '=') zoom(1.15);
      else if (e.key === '-') zoom(1 / 1.15);
      else if (e.key === '0') move({ ...HOME });
      else return;
      e.preventDefault();
    },
    webglcontextlost(e) { e.preventDefault(); canvas.dataset.lost = '1'; },
    webglcontextrestored() { model = null; setup(); delete canvas.dataset.lost; redraw(); },
  };
  for (const [type, fn] of Object.entries(on)) canvas.addEventListener(type, fn, { passive: false });
  const sizer = new ResizeObserver(() => {
    const r = Math.min(2, devicePixelRatio || 1), w = Math.round(canvas.clientWidth * r), h = Math.round(canvas.clientHeight * r);
    if (w && h && (w !== canvas.width || h !== canvas.height)) { canvas.width = w; canvas.height = h; }
    redraw();
  });
  sizer.observe(canvas);
  setup();

  return {
    setMesh(vertices, triangles, dims) { mesh = shaded({ vertices, triangles }); size = dims; upload(); redraw(); },
    setColors(next) { colors = next; redraw(); },
    setCamera(next) { move({ ...HOME, ...next }); },
    dispose() {                                    // a browser keeps only about 16 live 3D contexts per page
      sizer.disconnect(); cancelAnimationFrame(queued);
      for (const [type, fn] of Object.entries(on)) canvas.removeEventListener(type, fn);
      gl.getExtension('WEBGL_lose_context')?.loseContext();
    },
  };
}
