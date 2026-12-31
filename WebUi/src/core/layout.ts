// Layout engine: plain data in, plain data out. No DOM, no framework, no clock: the terminal UI ports these rules
// line by line, and MuxSwarm.Tests/Fixtures/layout-vectors.json holds both to the same results.
//
// layout = { v: 1, next, cur, ws: [ Workspace x 4 ], docks: { left, right, bottom } }
// Workspace = { root, floats, max, focus }
// root   = { split: 'row'|'col', sizes: [..], kids: [..] }  |  { id, tabs: [panel ids], active }
// floats = [ { panel, x, y, w, h } ]        fractions of the workspace, so pixels and terminal cells both work
// dock   = { tabs: [panel ids], active, size, open }   shared by all workspaces; size is a fraction of the width
//                                                      (left, right) or height (bottom) of the whole area
// A panel is in exactly one place: a tile, a float or a dock. focus may name a docked panel.
export type Side = 'left' | 'right' | 'bottom';
export interface Leaf { id: string; tabs: string[]; active: string }
export interface Split { split: 'row' | 'col'; sizes: number[]; kids: Node[] }
export type Node = Leaf | Split;
export interface Float { panel: string; x: number; y: number; w: number; h: number }
export interface Workspace { root: any; floats: Float[]; max: string | null; focus: string | null }
export interface Dock { tabs: string[]; active: string | null; size: number; open: boolean }
export interface Layout { v: 1; next: number; cur: number; ws: Workspace[]; docks: Record<Side, Dock> }
export interface Rect { x: number; y: number; w: number; h: number }

export const MIN = 0.08;
export const DOCK_MIN = 0.1, DOCK_MAX = 0.6;
export const SIDES: Side[] = ['left', 'right', 'bottom'];
const dockSize: Record<Side, number> = { left: 0.22, right: 0.28, bottom: 0.3 };
export const clone = <T = any>(o: T): T => JSON.parse(JSON.stringify(o));
const r4 = (x: number) => Math.floor(x * 10000 + 0.5) / 10000;
const total = (a: number[]) => a.reduce((s, x) => s + x, 0);

const newDock = (side: Side): Dock => ({ tabs: [], active: null, size: dockSize[side], open: false });
export function empty(): Layout {
  return { v: 1, next: 1, cur: 0, ws: [0, 1, 2, 3].map(() => ({ root: null, floats: [], max: null, focus: null })),
    docks: { left: newDock('left'), right: newDock('right'), bottom: newDock('bottom') } };
}
const within = (v: any, min: number, max: number, or: number) => (!Number.isFinite(v) ? or : v < min ? min : v > max + 1e-6 ? max : v);
/** Every layout from outside comes through here (saved in the browser, sent by an extension or the agent, a template).
 *  A sound one is returned unchanged. From a damaged one the panels that are named stay, each in one place, and what is
 *  missing is filled in; null when no panel is left. */
export function read(value: any): Layout | null {
  if (!value || value.v !== 1 || !Array.isArray(value.ws) || value.ws.length !== 4) return null;
  const v = clone(value), panels = new Set<string>(), ids = new Set<string>(), s = empty();
  const names = (list: any): string[] => (Array.isArray(list) ? list.filter((p) => typeof p === 'string' && p && !panels.has(p) && panels.add(p)) : []);
  const number = (id: any) => (/^n\d+$/.test(id) ? +id.slice(1) : 0);
  s.next = Math.max(Number.isSafeInteger(v.next) ? v.next : 1, 1, ...v.ws.flatMap((w: any) => nodes(w?.root)).map((n: any) => number(n.id) + 1));
  const node = (n: any): any => {
    if (Array.isArray(n?.tabs)) {
      const tabs = names(n.tabs), id = typeof n.id === 'string' && n.id && !ids.has(n.id) ? n.id : 'n' + s.next++;
      ids.add(id);
      return tabs.length ? { id, tabs, active: tabs.includes(n.active) ? n.active : tabs[tabs.length - 1] } : null;
    }
    if (!Array.isArray(n?.kids)) return null;
    const all = n.kids.map(node), kids = all.filter(Boolean), good = kids.length === all.length && Array.isArray(n.sizes) && n.sizes.length === all.length && n.sizes.every((x: any) => Number.isFinite(x) && x > 0);
    return kids.length < 2 ? kids[0] || null : { split: n.split === 'col' ? 'col' : 'row', sizes: good ? n.sizes : kids.map(() => r4(1 / kids.length)), kids };
  };
  s.ws = v.ws.map((w: any) => ({ root: node(w?.root), max: w?.max, focus: w?.focus,
    floats: (Array.isArray(w?.floats) ? w.floats : []).filter((f: any) => names([f?.panel]).length).map((f: any) => {
      const fw = within(f.w, 0.05, 1, 0.5), fh = within(f.h, 0.05, 1, 0.6);
      return { panel: f.panel, x: within(f.x, 0, 1 - fw, (1 - fw) / 2), y: within(f.y, 0, 1 - fh, (1 - fh) / 2), w: fw, h: fh };
    }) }));
  for (const side of SIDES) {
    const d = v.docks?.[side], tabs = names(d?.tabs);
    s.docks[side] = { tabs, active: tabs.includes(d?.active) ? d.active : tabs[tabs.length - 1] || null, size: within(d?.size, DOCK_MIN, DOCK_MAX, dockSize[side]), open: d?.open === true && tabs.length > 0 };
  }
  s.ws = s.ws.map((w) => ({ root: w.root, floats: w.floats, max: panelsOf(w).includes(w.max!) ? w.max : null, focus: w.focus == null || panels.has(w.focus) ? w.focus ?? null : firstPanel(w) }));
  s.cur = s.ws[v.cur] && Number.isInteger(v.cur) ? v.cur : 0;
  // Nothing open is a layout too, when it says so in full.
  return panels.size || v.ws.every((w: any) => w?.root === null && Array.isArray(w.floats)) ? s : null;
}
const nodes = (n: any): any[] => (n ? [n, ...(Array.isArray(n.kids) ? n.kids.flatMap(nodes) : [])] : []);
/** One workspace of its own: a template, a layout saved by name. */
export function readSpace(value: any): Workspace | null {
  const none = { root: null, floats: [] };
  return read({ v: 1, ws: [value, none, none, none] })?.ws[0] || null;
}
export const dockOf = (s: Layout, panel: string): Side | null => SIDES.find((side) => s.docks[side].tabs.includes(panel)) || null;

export function leaves(n: any, out: Leaf[] = []): Leaf[] {
  if (!n) return out;
  if (n.tabs) out.push(n); else n.kids.forEach((k: Node) => leaves(k, out));
  return out;
}
const firstPanel = (w: Workspace): string | null => leaves(w.root)[0]?.active || w.floats[0]?.panel || null;
export const leafOf = (ws: Workspace, panel: string) => leaves(ws.root).find((l) => l.tabs.includes(panel)) || null;
export const floatOf = (ws: Workspace, panel: string) => ws.floats.find((f) => f.panel === panel) || null;
export const panelsOf = (ws: Workspace) => [...leaves(ws.root).flatMap((l) => l.tabs), ...ws.floats.map((f) => f.panel)];
export const wsOf = (s: Layout, panel: string) => s.ws.findIndex((w) => panelsOf(w).includes(panel));

function tidy(n: any): any {
  if (!n) return null;
  if (n.tabs) {
    if (!n.tabs.length) return null;
    if (!n.tabs.includes(n.active)) n.active = n.tabs[n.tabs.length - 1];
    return n;
  }
  const kids: any[] = [], sizes: number[] = [];
  n.kids.forEach((k: any, i: number) => {
    const t = tidy(k), s = n.sizes[i];
    if (!t) return;
    if (t.split === n.split) { const sum = total(t.sizes); t.kids.forEach((c: any, j: number) => { kids.push(c); sizes.push(s * t.sizes[j] / sum); }); }
    else { kids.push(t); sizes.push(s); }
  });
  if (!kids.length) return null;
  if (kids.length === 1) return kids[0];
  const sum = total(sizes);
  return { split: n.split, sizes: sizes.map((s) => r4(s / sum)), kids };
}
const swapNode = (n: any, id: string, make: (n: any) => any): any => (n.tabs ? (n.id === id ? make(n) : n) : { ...n, kids: n.kids.map((k: any) => swapNode(k, id, make)) });
const newLeaf = (s: Layout, tabs: string[], active?: string) => ({ id: 'n' + s.next++, tabs, active: active || tabs[0] });

function detach(s: Layout, panel: string) {
  for (const w of s.ws) {
    const l = leafOf(w, panel);
    if (l) l.tabs = l.tabs.filter((t) => t !== panel);
    w.floats = w.floats.filter((f) => f.panel !== panel);
    w.root = tidy(w.root);
    if (w.max === panel) w.max = null;
    if (w.focus === panel) w.focus = firstPanel(w);
  }
  for (const side of SIDES) {
    const d = s.docks[side];
    if (!d.tabs.includes(panel)) continue;
    d.tabs = d.tabs.filter((t) => t !== panel);
    if (d.active === panel) d.active = d.tabs[d.tabs.length - 1] || null;
    if (!d.tabs.length) d.open = false;
  }
}
function showDocked(s: Layout, side: Side, panel: string): Layout {
  const d = s.docks[side];
  d.active = panel; d.open = true; s.ws[s.cur].focus = panel;
  return s;
}
function place(s: Layout, w: Workspace, panel: string, leafId: string | null, side: string) {
  const target = leaves(w.root).find((l) => l.id === leafId) || leaves(w.root)[0];
  if (!target) w.root = newLeaf(s, [panel]);
  else if (side === 'center') { target.tabs.push(panel); target.active = panel; }
  else {
    const fresh = newLeaf(s, [panel]), first = side === 'left' || side === 'top';
    w.root = tidy(swapNode(w.root, target.id, (n) => ({
      split: side === 'left' || side === 'right' ? 'row' : 'col', sizes: [0.5, 0.5], kids: first ? [fresh, n] : [n, fresh] })));
  }
  w.focus = panel;
  w.max = null;
}

// Every operation returns a new state.
export const ops: Record<string, (s: Layout, ...a: any[]) => Layout> = {
  // side comes from the caller: 'right' when the focused tile is wide, else 'bottom' (dwindle)
  open(s, panel, side = 'right') {
    s = clone(s);
    const docked = dockOf(s, panel);
    if (docked) return showDocked(s, docked, panel);
    const at = wsOf(s, panel);
    if (at >= 0) { s.cur = at; return ops.focus(s, panel); }
    const w = s.ws[s.cur], f = w.focus && leafOf(w, w.focus);
    place(s, w, panel, f ? f.id : null, side);
    return s;
  },
  close(s, panel) { s = clone(s); detach(s, panel); return s; },
  focus(s, panel) {
    s = clone(s);
    const docked = dockOf(s, panel);
    if (docked) return showDocked(s, docked, panel);
    const w = s.ws[s.cur], l = leafOf(w, panel);
    if (l) l.active = panel;
    else if (floatOf(w, panel)) w.floats = [...w.floats.filter((f) => f.panel !== panel), floatOf(w, panel)!];
    else return s;
    if (w.max && w.max !== panel) w.max = null;
    w.focus = panel;
    return s;
  },
  move(s, panel, leafId, side) {
    s = clone(s);
    const w = s.ws[s.cur], home = leafOf(w, panel);
    if (home && home.id === leafId && (side === 'center' || home.tabs.length === 1)) return s;
    detach(s, panel);
    place(s, w, panel, leafId, side);
    return s;
  },
  swap(s, a, b) {                                                       // a, b: leaf ids
    s = clone(s);
    const w = s.ws[s.cur], la = leaves(w.root).find((l) => l.id === a), lb = leaves(w.root).find((l) => l.id === b);
    if (!la || !lb) return s;
    const t = { ...la };
    Object.assign(la, lb); Object.assign(lb, t);
    return s;
  },
  dock(s, panel, side: Side) {                                          // move a panel into a dock and open it
    if (!SIDES.includes(side)) return s;
    s = clone(s);
    if (dockOf(s, panel) !== side) { detach(s, panel); s.docks[side].tabs.push(panel); }
    return showDocked(s, side, panel);
  },
  toggleDock(s, side: Side, open?: boolean) {
    s = clone(s);
    const d = s.docks[side], w = s.ws[s.cur];
    if (!d || !d.tabs.length || d.open === open) return s;
    d.open = !d.open;
    if (d.open) w.focus = d.active;
    else if (d.tabs.includes(w.focus!)) w.focus = firstPanel(w);
    return s;
  },
  dockSize(s, side: Side, size: number) {
    s = clone(s);
    const d = s.docks[side];
    if (d) d.size = r4(Math.max(DOCK_MIN, Math.min(DOCK_MAX, size)));
    return s;
  },
  resize(s, path, i, delta) {                                           // delta: fraction of that split
    s = clone(s);
    let n = s.ws[s.cur].root;
    for (const p of path) n = n && n.kids && n.kids[p];
    if (!n || !n.kids || i + 1 >= n.kids.length) return s;
    const pair = n.sizes[i] + n.sizes[i + 1], min = Math.min(MIN, pair / 2);
    const a = Math.max(min, Math.min(pair - min, n.sizes[i] + delta));
    n.sizes[i] = r4(a); n.sizes[i + 1] = r4(pair - a);
    return s;
  },
  float(s, panel, box) {                                                // toggles
    s = clone(s);
    const w = s.ws[s.cur], f = floatOf(w, panel);
    if (f) { detach(s, panel); const l = leaves(w.root); place(s, w, panel, l.length ? l[l.length - 1].id : null, 'right'); return s; }
    if (!leafOf(w, panel) && !dockOf(s, panel)) return s;
    detach(s, panel);
    w.floats.push({ panel, ...(box || { x: 0.2, y: 0.16, w: 0.5, h: 0.6 }) });
    w.focus = panel;
    return s;
  },
  floatBox(s, panel, box) {
    s = clone(s);
    const f = floatOf(s.ws[s.cur], panel);
    if (f) {
      const w = r4(Math.max(0.12, Math.min(1, box.w))), h = r4(Math.max(0.12, Math.min(1, box.h)));
      Object.assign(f, { w, h, x: r4(Math.max(0, Math.min(1 - w, box.x))), y: r4(Math.max(0, Math.min(1 - h, box.y))) });
    }
    return s;
  },
  max(s, panel) { s = clone(s); if (dockOf(s, panel)) return s; const w = s.ws[s.cur]; w.max = w.max === panel ? null : panel; w.focus = panel; return s; },
  workspace(s, n) { s = clone(s); if (s.ws[n]) s.cur = n; return s; },
  send(s, panel, n) {                                                   // move a panel to workspace n and follow it
    s = clone(s);
    if (!s.ws[n] || wsOf(s, panel) === n) return s;
    detach(s, panel);
    const w = s.ws[n], l = leaves(w.root);
    s.cur = n;
    place(s, w, panel, l.length ? l[l.length - 1].id : null, 'right');
    return s;
  },
  apply(s, layout) {                                                    // template -> current workspace
    s = clone(s);
    const t = clone(layout), w = s.ws[s.cur];
    const ids = [...leaves(t.root).flatMap((l) => l.tabs), ...(t.floats || []).map((f: Float) => f.panel)];
    ids.forEach((id) => detach(s, id));
    leaves(t.root).forEach((l) => { l.id = 'n' + s.next++; });
    w.root = tidy(t.root); w.floats = t.floats || []; w.max = null; w.focus = ids[0] || null;
    return s;
  },
  arrange(s, kind) {                                                    // 'dwindle' | 'master' | 'columns' | 'grid'
    s = clone(s);
    const w = s.ws[s.cur], ls = leaves(w.root), k = ls.length, even = (n: number) => Array(n).fill(1);
    if (k < 2) return s;
    const dwindle = (list: any[], dir: 'row' | 'col'): any => (list.length === 1 ? list[0]
      : { split: dir, sizes: [0.5, 0.5], kids: [list[0], dwindle(list.slice(1), dir === 'row' ? 'col' : 'row')] });
    if (kind === 'dwindle') w.root = tidy(dwindle(ls, 'row'));
    else if (kind === 'columns') w.root = tidy({ split: 'row', sizes: even(k), kids: ls });
    else if (kind === 'master') w.root = tidy({ split: 'row', sizes: [0.6, 0.4], kids: [ls[0], { split: 'col', sizes: even(k - 1), kids: ls.slice(1) }] });
    else {
      const cols = Math.ceil(Math.sqrt(k)), rows = [];
      for (let i = 0; i < k; i += cols) rows.push({ split: 'row', sizes: even(ls.slice(i, i + cols).length), kids: ls.slice(i, i + cols) });
      w.root = tidy({ split: 'col', sizes: even(rows.length), kids: rows });
    }
    w.max = null;
    return s;
  },
};

// Tree -> rectangles. frames: one per leaf. sashes: one per gap between two kids.
export function rects(root: any, box: Rect, gap = 0): { frames: any[]; sashes: any[] } {
  const frames: any[] = [], sashes: any[] = [];
  const walk = (n: any, r: Rect, path: number[]) => {
    if (n.tabs) { frames.push({ leaf: n, ...r }); return; }
    const row = n.split === 'row', span = (row ? r.w : r.h) - gap * (n.kids.length - 1), sum = total(n.sizes);
    let at = row ? r.x : r.y;
    n.kids.forEach((k: any, i: number) => {
      const len = span * n.sizes[i] / sum;
      walk(k, row ? { x: at, y: r.y, w: len, h: r.h } : { x: r.x, y: at, w: r.w, h: len }, [...path, i]);
      at += len;
      if (i < n.kids.length - 1) sashes.push({ path, i, row, span, x: row ? at : r.x, y: row ? r.y : at, w: row ? gap : r.w, h: row ? r.h : gap });
      at += gap;
    });
  };
  if (root) walk(root, box, []);
  return { frames, sashes };
}

// Nearest tile in a direction, judged by shared edge length, then distance. dir: left | right | up | down
export function neighbour(frames: any[], id: string, dir: string): string | null {
  const c = frames.find((f) => f.leaf.id === id);
  if (!c) return null;
  const horiz = dir === 'left' || dir === 'right';
  let best: any = null, score = Infinity;
  for (const f of frames) {
    if (f === c) continue;
    const dist = dir === 'left' ? c.x - (f.x + f.w) : dir === 'right' ? f.x - (c.x + c.w) : dir === 'up' ? c.y - (f.y + f.h) : f.y - (c.y + c.h);
    const shared = horiz ? Math.min(c.y + c.h, f.y + f.h) - Math.max(c.y, f.y) : Math.min(c.x + c.w, f.x + f.w) - Math.max(c.x, f.x);
    if (dist < -1 || shared <= 0) continue;
    const v = dist * 10 - shared / 1000;
    if (v < score) { score = v; best = f; }
  }
  return best && best.leaf.id;
}

// The sash that grows or shrinks a tile in a direction: [path, index, sign] or null.
export function sashFor(root: any, id: string, dir: string): [number[], number, number] | null {
  const want = dir === 'left' || dir === 'right' ? 'row' : 'col', grow = dir === 'right' || dir === 'down' ? 1 : -1;
  let found: any = null;
  const walk = (n: any, path: number[]): boolean => {
    if (n.tabs) return n.id === id;
    for (let i = 0; i < n.kids.length; i++) if (walk(n.kids[i], [...path, i])) {
      if (!found && n.split === want) found = [path, i < n.kids.length - 1 ? i : i - 1, grow];
      return true;
    }
    return false;
  };
  if (root) walk(root, []);
  return found;
}

// Keyboard verbs, shared by both UIs. frames come from rects(), in any unit.
export function go(s: Layout, frames: any[], verb: string, dir: string): Layout {
  const w = s.ws[s.cur], l = w.focus && leafOf(w, w.focus);
  const side = ({ left: 'left', right: 'right', up: 'top', down: 'bottom' } as Record<string, string>)[dir];
  const docked = w.focus && dockOf(s, w.focus);
  if (docked) {                                                         // a sidebar has the focus
    if (verb === 'resize') {
      const grow = { left: 'right', right: 'left', bottom: 'up' }[docked], shrink = { left: 'left', right: 'right', bottom: 'down' }[docked];
      return dir === grow || dir === shrink ? ops.dockSize(s, docked, s.docks[docked].size + (dir === grow ? 0.04 : -0.04)) : s;
    }
    const first = firstPanel(w);
    return verb === 'focus' && first ? ops.focus(s, first) : s;
  }
  if (!l) {
    const f = w.focus && floatOf(w, w.focus), d = 0.04, h = dir === 'left' || dir === 'right', k = dir === 'left' || dir === 'up' ? -d : d;
    if (!f) return leaves(w.root)[0] ? ops.focus(s, leaves(w.root)[0].active) : s;
    if (verb === 'focus') return leaves(w.root)[0] ? ops.focus(s, leaves(w.root)[0].active) : s;
    if (verb === 'move') return ops.floatBox(s, f.panel, { ...f, x: f.x + (h ? k : 0), y: f.y + (h ? 0 : k) });
    return ops.floatBox(s, f.panel, { ...f, w: f.w + (h ? k : 0), h: f.h + (h ? 0 : k) });
  }
  if (verb === 'resize') {
    const g = sashFor(w.root, l.id, dir);
    if (!g) return s;
    return ops.resize(s, g[0], g[1], g[2] * 0.04);
  }
  const n = neighbour(frames, l.id, dir);
  if (verb === 'focus') {
    if (n) return ops.focus(s, leaves(w.root).find((x) => x.id === n)!.active);
    const d = s.docks[(dir === 'down' ? 'bottom' : dir) as Side];       // past the last tile: the sidebar on that side
    return d && d.open ? ops.focus(s, d.active) : s;
  }
  if (l.tabs.length > 1) return ops.move(s, w.focus, l.id, side);       // pull a tab out of its group
  return n ? ops.swap(s, l.id, n) : s;
}
