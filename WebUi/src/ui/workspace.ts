// Draws the layout engine: every panel is a sibling that only changes position, so moving one never reloads it.
// Tiles and floats belong to a workspace; docks (left, right, bottom) stay when the workspace changes.
import { computed, effect, html, signal, useLayoutEffect, useMemo, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { register, Part, Safe } from './parts.js';
import { panels, type Panel } from './panels.js';
import { SidebarPanel, collapsed, sidebarHooks, stateOf } from './sidebar.js';
import { ThreadFace } from './faces.js';
import { DeclView } from './decl.js';
import { ExtPanel, exts, layoutHook } from './ext.js';
import { api } from '../api.js';
import { empty, ops, read, readSpace, rects, go, leaves, panelsOf, floatOf, dockOf, clone, SIDES, type Layout, type Side } from '../core/layout.js';
import { cur, current, stored } from '../app.js';

const GAP = 8, HEAD = 34, RAIL = 52;
export const box = signal({ w: 0, h: 0 });
const phone = computed(() => box.value.w > 0 && box.value.w < 760);
export const isPhone = () => phone.value;
export const drawer = signal<Side | null>(null);
const closing = signal(new Set<string>()), drag = signal<any>(null);

export function startLayout(): Layout {
  let s = empty();
  s = ops.open(s, 'chat');
  s = ops.dock(s, 'sessions', 'left');
  s.ws[0].focus = 'chat';
  return s;
}
const saved = stored<any>('layout', null);
function restore(): Layout {
  try {
    const s = read(saved.peek()) || startLayout();
    // Settings used to open over the whole workspace, with nothing on screen that led back to the conversation.
    for (const w of s.ws) if (w.max === 'settings') w.max = null;
    return s;
  } catch { return startLayout(); }
}
export const lay = signal<Layout>(location.search.includes('safe=1') ? startLayout() : restore());
/** Kept when it stands: a drag changes the layout with every frame and is written once, at its end. */
effect(() => { if (!drag.value) saved.value = lay.value; });

export const ws = () => lay.value.ws[lay.value.cur];
/** For what does not depend on sizes: these stay the same while a border moves, so nothing that uses them is drawn again. */
export const maxed = computed(() => ws().max);
const used = computed(() => lay.value.ws.map((w) => (panelsOf(w).length ? 1 : 0)).join('')), here = computed(() => lay.value.cur);
export const spaces = () => [...used.value].map((u, i) => ({ used: u === '1', current: i === here.value }));

/** A dock at the side is at least this wide, and until somebody sizes it at most DOCK_START. */
const DOCK_W = 220, DOCK_START = 520, READABLE = 360;
/** What a drag leaves to the tiles: the conversation stays readable, or they have half of the window. */
function tilesKeep(s: Layout) {
  const w = s.ws[s.cur], chat = w.max ? null : rects(w.root, { x: 0, y: 0, w: 1, h: 1 }).frames.find((f) => f.leaf.tabs.includes('chat'));
  return Math.min(READABLE / (chat?.w || 1), Math.max(READABLE, box.value.w / 2)) + 2 * GAP;
}
const isRail = (s: Layout, side: Side) => side === 'left' && collapsed.value && s.docks.left.tabs.join() === 'sessions';
/** How wide the docks at the sides are drawn. When the window has no room for both, the right one gives way first. */
function sideWidths(s: Layout): { left: number; right: number } {
  const total = box.value.w, out = { left: 0, right: 0 };
  for (const side of ['left', 'right'] as const) {
    const d = s.docks[side], untouched = d.size === (side === 'left' ? 0.22 : 0.28);
    if (d.open && d.tabs.length) out[side] = isRail(s, side) ? RAIL : Math.max(DOCK_W, Math.min(untouched ? DOCK_START : total, total * d.size));
  }
  let over = out.left + out.right + READABLE + 2 * GAP - total;
  for (const side of ['right', 'left'] as const) if (over > 0 && out[side] > DOCK_W) { const cut = Math.min(over, out[side] - DOCK_W); out[side] -= cut; over -= cut; }
  return { left: Math.round(out.left), right: Math.round(out.right) };
}
/** The layout with the sizes that are drawn, so that the next step starts where the border is. */
function asDrawn(s: Layout): Layout {
  if (isPhone()) return s;
  const w = sideWidths(s);
  for (const side of ['left', 'right'] as const) if (w[side] && !isRail(s, side) && Math.abs(w[side] - s.docks[side].size * box.value.w) > 1) s = ops.dockSize(s, side, w[side] / box.value.w);
  return s;
}
/** A dock at this many pixels, as far as there is room. */
function dockTo(s: Layout, side: Side, px: number): Layout {
  if (side === 'bottom') return ops.dockSize(s, side, px / box.value.h);
  const w = sideWidths(s), room = Math.max(box.value.w - tilesKeep(s) - w[side === 'left' ? 'right' : 'left'], isRail(s, side) ? 0 : w[side]);
  return ops.dockSize(s, side, Math.max(DOCK_W, Math.min(room, px)) / box.value.w);
}
const drawnSize = (s: Layout, side: Side) => (side === 'bottom' ? Math.round(box.value.h * s.docks.bottom.size) : sideWidths(s)[side]);

/** The area left for tiles, and where each open dock sits. */
function areas(s: Layout) {
  const all = { x: 0, y: 0, ...box.value }, docks: Partial<Record<Side, any>> = {};
  const area = { ...all };
  if (isPhone()) return { area, docks };
  const widths = sideWidths(s);
  for (const side of SIDES) {
    const d = s.docks[side];
    if (!d.open || !d.tabs.length) continue;
    const rail = isRail(s, side);
    if (side === 'bottom') {
      const h = Math.round(all.h * d.size);
      docks[side] = { x: area.x + GAP, y: all.h - h, w: area.w - 2 * GAP, h: h - 2 };
      area.h -= h;
    } else {
      const w = widths[side];
      docks[side] = { x: side === 'left' ? area.x : area.x + area.w - w, y: 0, w, h: all.h, rail };
      if (side === 'left') area.x += w;
      area.w -= w;
    }
  }
  // The same gutter around the tiles as between them; docks lie against the window.
  return { area: { x: area.x + GAP, y: GAP, w: area.w - 2 * GAP, h: area.h - GAP - (docks.bottom ? GAP : 2) }, docks };
}
const frames = () => rects(ws().root, areas(lay.value).area, GAP).frames;
export function act(name: string, ...args: any[]) { lay.value = ops[name](lay.value, ...args); }

/** Smaller than this an app or a panel is not usable. */
const USABLE = { w: 360, h: 280 };
/** Where a newly opened panel goes: beside the focused tile; when that half would be too small, a split of the
 *  largest other tile, and when no tile has room, a tab in the largest one. The conversation is not squeezed. */
function roomFor(s: Layout, id: string): Layout {
  const f = frames().find((x) => x.leaf.tabs.includes(s.ws[s.cur].focus));
  const beside = ops.open(s, id, f && f.w < f.h * 1.25 ? 'bottom' : 'right');
  if (isPhone() || !box.value.w || dockOf(beside, id) || panelsOf(s.ws[s.cur]).includes(id) || beside.cur !== s.cur) return beside;
  const fits = (next: Layout) => {
    const t = rects(next.ws[next.cur].root, areas(next).area, GAP).frames.find((x) => x.leaf.tabs.includes(id));
    return !t || (t.w >= USABLE.w && t.h >= USABLE.h);
  };
  if (fits(beside)) return beside;
  const all = frames().sort((a, b) => b.w * b.h - a.w * a.h), others = all.filter((x) => !x.leaf.tabs.includes('chat'));
  const into = others[0] || all[0];
  if (!into) return beside;
  if (others.length) {
    const split = ops.move(beside, id, into.leaf.id, into.w >= into.h ? 'right' : 'bottom');
    if (fits(split)) return split;
  }
  return ops.move(beside, id, into.leaf.id, 'center');
}
export function openPanel(id: string) {
  if (typeof id !== 'string' || !id) return;
  lay.value = roomFor(lay.value, id);
  const side = dockOf(lay.value, id);
  if (side) { if (id === 'sessions') collapsed.value = false; if (isPhone()) drawer.value = side; }
  else drawer.value = null;
  grab(id);
}
export function closePanel(id: string) {
  if (closing.value.has(id)) return;
  closing.value = new Set([...closing.value, id]);
  setTimeout(() => { act('close', id); closing.value = new Set([...closing.value].filter((x) => x !== id)); }, document.documentElement.dataset.motion === 'less' ? 0 : 140);
}
export function toggleSidebar() {
  const side = dockOf(lay.value, 'sessions');
  if (!side) { if (panelsOf(ws()).includes('sessions')) { closePanel('sessions'); return; } act('dock', 'sessions', 'left'); collapsed.value = false; if (isPhone()) drawer.value = 'left'; return; }
  if (isPhone()) { drawer.value = drawer.value === side ? null : side; return; }
  if (!lay.value.docks[side].open) { act('toggleDock', side, true); collapsed.value = false; }
  else if (side === 'left' && lay.value.docks[side].tabs.length === 1) collapsed.value = !collapsed.value;
  else act('toggleDock', side, false);
}
sidebarHooks.toggle = toggleSidebar;
/** A thread or saved session was picked: the conversation comes to the front, wherever it is. */
sidebarHooks.close = () => { lay.value = roomFor(lay.value, 'chat'); drawer.value = isPhone() ? dockOf(lay.value, 'chat') : null; };
export function verb(kind: string, dir: string) { const s = lay.value, dock = kind === 'resize' && ws().focus && dockOf(s, ws().focus!); lay.value = dock ? asDrawn(go(asDrawn(s), frames(), kind, dir)) : go(s, frames(), kind, dir); grab(ws().focus!); }
function grab(id: string) {
  requestAnimationFrame(() => {
    const p: any = document.querySelector(`.pane[data-panel="${CSS.escape(id || '')}"]`);
    if (p && !p.contains(document.activeElement) && !isPhone()) (p.querySelector('[data-autofocus]') || p).focus({ preventScroll: true });
  });
}
addEventListener('mux:open-panel', (e: any) => openPanel(e.detail));
addEventListener('mux:close-panel', (e: any) => closePanel(e.detail));

/** Everything that can be opened: built-in panels and the extension panels of the current thread. */
export function catalog(): Panel[] {
  const out = panels.slice();
  for (const x of exts.value) if (x.state === 'on') for (const c of x.components) if (c.slot === 'panel') out.push({ id: `${x.name}/${c.id}`, title: c.title, icon: c.icon || 'puzzle', from: x.name, C: viewOf(`${x.name}/${c.id}`) });
  for (const [id, d] of Object.entries<any>(cur().decl.value)) if (!out.some((p) => p.id === id)) out.push({ id, title: d.title || d.id, icon: 'puzzle', from: d.extension, C: viewOf(id) });
  return out;
}
/** One component per panel id, kept: a new function each time would rebuild the panel and lose what was typed in it. */
const views = new Map<string, any>();
function viewOf(id: string) {
  if (!views.has(id)) views.set(id, () => {
    const [name, part] = id.split('/'), d = cur().decl.value[id];
    return d && !exts.value.find((x) => x.name === name)?.components.some((c) => c.id === part) ? html`<${DeclView} panel=${d}/>` : html`<${ExtPanel} id=${id}/>`;
  });
  return views.get(id);
}
export const titleOf = (id: string): Panel => catalog().find((c) => c.id === id) || { id, title: id.split('/').pop()!, icon: 'puzzle', C: null };

function Body({ id, rail }: { id: string; rail?: boolean }) {
  if (id === 'sessions') return html`<${SidebarPanel} rail=${rail}/>`;
  const p = catalog().find((c) => c.id === id);
  const C = p ? p.C : id.includes('/') ? viewOf(id) : null;
  if (C) return html`<${C}/>`;
  return html`<div class="blank"><p>This panel no longer exists.</p><div class="row"><button class="btn" onClick=${() => closePanel(id)}>Close it</button></div></div>`;
}
/** The same element as long as the panel is the same: a new size or place never draws what is inside again. */
const Content = ({ id, rail }: { id: string; rail?: boolean }) => useMemo(() => html`<${Safe} raw=${() => titleOf(id).title + ': this panel could not be drawn. Reload the page to try again.'}><${Body} id=${id} rail=${rail}/><//>`, [id, rail]);

// ---- layout operations from extensions, their processes and the agent. A panel may stand for the tile it is in.
const leafId = (s: Layout, v: any): string | null => { const ls = leaves(s.ws[s.cur].root); return (ls.find((l) => l.id === v) || ls.find((l) => l.tabs.includes(v)))?.id || null; };
const DO: Record<string, (s: Layout, o: any) => Layout> = {
  open: (s, o) => { const n = ops.open(s, o.panel, o.side === 'bottom' ? 'bottom' : 'right'), at = leafId(n, o.target ?? s.ws[s.cur].focus); return (o.target || o.side) && !dockOf(n, o.panel) && at && at !== leafId(n, o.panel) ? ops.move(n, o.panel, at, o.side || 'right') : n; },
  close: (s, o) => ops.close(s, o.panel), focus: (s, o) => ops.open(s, o.panel), max: (s, o) => (s.ws[s.cur].max === o.panel ? s : ops.max(s, o.panel)),
  float: (s, o) => (floatOf(s.ws[s.cur], o.panel) ? (o.box ? ops.floatBox(s, o.panel, o.box) : s) : ops.float(ops.open(s, o.panel), o.panel, o.box)),
  move: (s, o) => ops.move(s, o.panel, leafId(s, o.target), o.where || 'center'),
  swap: (s, o) => ops.swap(s, leafId(s, o.a), leafId(s, o.b)),
  resize: (s, o) => {
    if (o.path) return ops.resize(s, o.path, o.index, o.delta);
    const side = dockOf(s, o.panel);
    if (side) return ops.dockSize(s, side, o.size);
    let found: any = null;
    const walk = (n: any, path: number[]) => { if (n?.kids) n.kids.forEach((k: any, i: number) => { if (k.tabs?.includes(o.panel)) found = { path, i, n }; else walk(k, [...path, i]); }); };
    walk(s.ws[s.cur].root, []);
    if (!found) return s;
    const { path, i, n } = found, last = i === n.kids.length - 1;
    return ops.resize(s, path, last ? i - 1 : i, (o.size - n.sizes[i]) * (last ? -1 : 1));
  },
  dock: (s, o) => ops.dock(s, o.panel, o.side), toggleDock: (s, o) => ops.toggleDock(s, o.side, o.open), dockSize: (s, o) => ops.dockSize(s, o.side, o.size),
  workspace: (s, o) => ops.workspace(s, o.n), send: (s, o) => ops.send(s, o.panel, o.n), arrange: (s, o) => ops.arrange(s, o.preset),
  apply: (s, o) => {
    const layout = o.layout ? read(o.layout) : null, space = o.layout ? null : readSpace(o.space);
    if (!layout && !space) throw new Error('not a layout');
    return layout || ops.apply(s, space);
  },
};
/** These work on a tile, a dock or the workspace; every other one needs the name of a panel. */
const NO_PANEL = ['swap', 'toggleDock', 'dockSize', 'workspace', 'arrange', 'apply'];
layoutHook.read = () => lay.peek();
layoutHook.apply = (list) => {
  let s = lay.peek();
  // One bad operation must not lose the others or leave a broken layout behind.
  for (const o of list) try {
    if (!NO_PANEL.includes(o.op) && !(o.op === 'resize' && o.path) && (typeof o.panel !== 'string' || !o.panel)) throw new Error('panel must be the name of a panel');
    if ((o.op === 'resize' || o.op === 'dockSize') && !Number.isFinite(o.path ? o.delta : o.size)) throw new Error('the size must be a number');
    const n = DO[o.op]?.(s, o);
    s = (n && read(n)) || s;
  } catch (e) { console.warn('layout', o, e); }
  lay.value = s;
};
let saving: any;
saved.subscribe(() => {
  clearTimeout(saving);
  saving = setTimeout(() => { const body = { layout: lay.peek(), panels: catalog().map((c) => ({ id: c.id, title: c.title })) }; for (const t of new Set(['', cur().id])) api('/api/layout/state', { json: body }, t).catch(() => {}); }, 600);
});

/** On whole pixels: from half a pixel on, the content of a panel is drawn over the frame's right or lower edge. */
const whole = (r: any) => { const x = Math.round(r.x), y = Math.round(r.y); return { x, y, w: Math.round(r.x + r.w) - x, h: Math.round(r.y + r.h) - y }; };
const px = (r: any) => `left:${r.x}px;top:${r.y}px;width:${Math.max(0, r.w)}px;height:${Math.max(0, r.h)}px;`;
const within = (r: any, x: number, y: number) => x >= r.x && y >= r.y && x < r.x + r.w && y < r.y + r.h;

// Where a dragged panel would land: the outer edge of the window = a dock, a tile's title bar or middle = tab,
// its outer quarter = split. A floating panel only docks: over a tile it floats.
function edgeAt(x: number, y: number): any {
  const { w, h } = box.value, EDGE = 28;
  return x < EDGE ? { dock: 'left', r: { x: 0, y: 0, w: w * 0.22, h } } : x > w - EDGE ? { dock: 'right', r: { x: w * 0.7, y: 0, w: w * 0.3, h } }
    : y > h - EDGE ? { dock: 'bottom', r: { x: 0, y: h * 0.7, w, h: h * 0.3 } } : null;
}
function dropAt(x: number, y: number, panel: string): any {
  const edge = edgeAt(x, y);
  if (edge) return edge;
  const f = frames().find((r) => within(r, x, y));
  if (!f) return null;
  const u = (x - f.x) / f.w, v = (y - f.y) / f.h, d: any = { left: u, right: 1 - u, top: v, bottom: 1 - v };
  let side = Object.keys(d).reduce((a, b) => (d[b] < d[a] ? b : a));
  if (y - f.y < HEAD || d[side] > 0.27) side = 'center';
  if (f.leaf.tabs.length === 1 && f.leaf.tabs[0] === panel) return null;
  const r = { x: f.x, y: f.y, w: f.w, h: f.h };
  if (side === 'left' || side === 'right') { r.w /= 2; if (side === 'right') r.x += r.w; }
  if (side === 'top' || side === 'bottom') { r.h /= 2; if (side === 'bottom') r.y += r.h; }
  return { id: f.leaf.id, side, r };
}

/** At most one call per frame, with the newest event. `now` runs what still waits. */
function perFrame(fn: (e: any) => void) {
  let id = 0, last: any;
  const now = () => { if (!id) return; cancelAnimationFrame(id); id = 0; fn(last); };
  return { on: (e: any) => { last = e; id ||= requestAnimationFrame(now); }, now, drop: () => { cancelAnimationFrame(id); id = 0; } };
}
/** One drag, from the press to its end: let go (also outside the window), lost to the system, or given up with Esc.
 *  The window listens, because an element that is taken off the page during the drag hears nothing of its end. */
function follow(e: any, move: (m: any) => void, done: (how: 'up' | 'lost' | 'esc') => void) {
  const step = perFrame(move), ends = ['pointerup', 'pointercancel', 'lostpointercapture'], mine = (m: any) => m.pointerId === e.pointerId;
  const on = (m: any) => { if (mine(m)) step.on(m); };
  const end = (how: 'up' | 'lost' | 'esc') => {
    removeEventListener('pointermove', on, true); removeEventListener('keydown', esc, true);
    for (const t of ends) removeEventListener(t, stop, true);
    if (how === 'esc') step.drop(); else step.now();
    done(how);
  };
  const stop = (u: any) => { if (!mine(u)) return; if (u.type === 'pointerup') step.on(u); end(u.type === 'pointerup' ? 'up' : 'lost'); };
  const esc = (k: any) => { if (k.key === 'Escape') { k.preventDefault(); k.stopPropagation(); end('esc'); } };
  e.currentTarget.setPointerCapture(e.pointerId);
  addEventListener('pointermove', on, true); addEventListener('keydown', esc, true);
  for (const t of ends) addEventListener(t, stop, true);
}
function startDrag(e: any, panel: string) {
  if (e.button !== 0 || isPhone()) return;
  const host = document.querySelector('.ws')!.getBoundingClientRect(), sx = e.clientX, sy = e.clientY, fl = floatOf(ws(), panel);
  const f0 = fl && { ...fl };
  let moved = false;
  follow(e, (m) => {
    if (!moved && Math.hypot(m.clientX - sx, m.clientY - sy) < 6) return;
    moved = true;
    const x = m.clientX - host.left, y = m.clientY - host.top;
    if (f0) { const a = areas(lay.value).area; const drop = edgeAt(x, y); drag.value = { still: true, panel: drop && panel, x, y, drop }; act('floatBox', panel, { ...f0, x: f0.x + (m.clientX - sx) / a.w, y: f0.y + (m.clientY - sy) / a.h }); }
    else drag.value = { panel, x, y, drop: dropAt(x, y, panel) };
  }, (how) => {
    const d = drag.value, ok = how === 'up';
    if (how === 'esc' && moved && f0) act('floatBox', panel, f0);
    drag.value = null;
    if (ok && d && d.drop) { if (d.drop.dock) act('dock', panel, d.drop.dock); else act('move', panel, d.drop.id, d.drop.side); }
    else if (ok && !moved) { if (dockOf(lay.value, panel)) act('open', panel); else act('focus', panel); grab(panel); }
  });
}
/** Separators and the float corner. `apply` may say how far along its axis it really got: what the pointer moved past
 *  a limit does not count, so the border answers at once when the drag turns back. Esc puts everything back. */
function pull(e: any, apply: (dx: number, dy: number) => number | void, row = true) {
  e.preventDefault();
  const was = lay.value, folded = collapsed.value;
  let sx = e.clientX, sy = e.clientY;
  follow(e, (m) => {
    const dx = m.clientX - sx, dy = m.clientY - sy, got = apply(dx, dy), past = got === undefined ? 0 : (row ? dx : dy) - got;
    if (Math.abs(past) > 1.5) { if (row) sx += past; else sy += past; }     // less is only rounding
  }, (how) => { if (how === 'esc') { lay.value = was; collapsed.value = folded; } drag.value = null; });
  drag.value = { still: true };
}

function Sash({ s }: any) {
  const from = useRef<any>(null);
  const down = (e: any) => {
    from.current = clone(lay.value);
    const size = (l: Layout) => { let n: any = l.ws[l.cur].root; for (const p of s.path) n = n?.kids?.[p]; return n?.sizes?.[s.i] || 0; }, was = size(from.current);
    pull(e, (dx, dy) => { lay.value = ops.resize(from.current, s.path, s.i, (s.row ? dx : dy) / s.span); return (size(lay.value) - was) * s.span; }, s.row);
  };
  const key = (e: any) => {
    const d = ({ ArrowLeft: -1, ArrowUp: -1, ArrowRight: 1, ArrowDown: 1 } as any)[e.key];
    if (d && !e.altKey) { e.preventDefault(); act('resize', s.path, s.i, d * 0.03); }
  };
  let n: any = ws().root; for (const p of s.path) n = n?.kids?.[p];
  return html`<div role="separator" tabindex="0" aria-orientation=${s.row ? 'vertical' : 'horizontal'} aria-label="Resize panels"
    aria-valuenow=${Math.round((n?.sizes?.[s.i] || 0) * 100)} class=${'sash ' + (s.row ? 'v' : 'h')} style=${px(s)} onPointerDown=${down} onKeyDown=${key}
    onDblClick=${() => { const a = n.sizes[s.i], b = n.sizes[s.i + 1]; act('resize', s.path, s.i, (b - a) / 2); }}></div>`;
}
function DockSash({ side, r }: { side: Side; r: any }) {
  const grow = side === 'left' ? 1 : -1;
  const down = (e: any) => {
    const from = asDrawn(lay.value), start = drawnSize(from, side), folds = side === 'left' && from.docks.left.tabs.join() === 'sessions';
    pull(e, (dx, dy) => {
      const want = start + (side === 'bottom' ? -dy : dx * grow);
      // Only its own border folds the sidebar away or brings it back.
      if (folds) { collapsed.value = want < 170; if (collapsed.value) { lay.value = from; return; } }
      lay.value = dockTo(from, side, want);
      const got = drawnSize(lay.value, side);
      return folds && want < got ? undefined : (got - start) * grow;
    }, side !== 'bottom');
  };
  const at = side === 'left' ? { x: r.x + r.w, y: r.y, w: 8, h: r.h } : side === 'right' ? { x: r.x - 8, y: r.y, w: 8, h: r.h } : { x: r.x, y: r.y - 8, w: r.w, h: 8 };
  return html`<div role="separator" tabindex="0" aria-label=${'Resize the ' + side + ' dock'} class=${'sash ' + (side === 'bottom' ? 'h' : 'v')} style=${px(at) + 'z-index:8'} onPointerDown=${down}
    onKeyDown=${(e: any) => { const d = ({ ArrowLeft: -1, ArrowRight: 1, ArrowUp: 1, ArrowDown: -1 } as any)[e.key]; if (d && !e.altKey) { e.preventDefault(); const s = asDrawn(lay.value); lay.value = dockTo(s, side, drawnSize(s, side) + d * 0.02 * (side === 'bottom' ? box.value.h : box.value.w * grow)); } }}
    onDblClick=${() => { if (side === 'left' && lay.value.docks.left.tabs.join() === 'sessions') collapsed.value = !collapsed.value; else act('dockSize', side, side === 'left' ? 0.22 : side === 'right' ? 0.28 : 0.3); }}></div>`;
}

function Frame({ tabs, active, rect, z, focused, floating, maxed, dock }: any) {
  const tabKey = (e: any, id: string) => {
    const i = tabs.indexOf(id), n = e.key === 'ArrowRight' ? tabs[i + 1] : e.key === 'ArrowLeft' ? tabs[i - 1] : null;
    if (n && !e.altKey) { e.preventDefault(); act(dock ? 'open' : 'focus', n); }
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); act(dock ? 'open' : 'focus', id); grab(id); }
  };
  return html`<div class=${'frame' + (focused ? ' focused' : '') + (floating ? ' afloat' : '') + (closing.value.has(active) && tabs.length === 1 ? ' leaving' : '')} style=${px(rect) + `z-index:${z}`}>
    <div class="bar" onPointerDown=${(e: any) => { if (e.target === e.currentTarget) startDrag(e, active); }} onDblClick=${(e: any) => { if (e.target === e.currentTarget && !dock) act('max', active); }}>
      <div class="tabs" role="tablist">${tabs.map((id: string) => { const t = titleOf(id); return html`<button key=${id} role="tab" class="tab" data-tab=${id} aria-selected=${id === active} tabindex=${id === active ? 0 : -1}
        onPointerDown=${(e: any) => startDrag(e, id)} onKeyDown=${(e: any) => tabKey(e, id)} onAuxClick=${(e: any) => e.button === 1 && closePanel(id)}>${id === 'chat' ? html`<${ThreadFace} id=${current.value} state=${stateOf(cur())} size=${18} label=""/>` : html`<${Icon} name=${t.icon} size=${14}/>`}<span class="marked">${t.title}</span></button>`; })}</div>
      <div class="acts">
        ${dock ? html`<button class="ib" title="Move to a tile" aria-label="Move to a tile" onClick=${() => { const l = leaves(ws().root); act('move', active, l.length ? l[l.length - 1].id : null, 'right'); }}><${Icon} name="layout" size=${14}/></button>`
          : html`<button class="ib" title="Dock to the right" aria-label="Dock to the right" onClick=${() => act('dock', active, 'right')}><${Icon} name="dock" size=${14}/></button>
        <button class="ib" title=${floating ? 'Tile this panel (Alt+V)' : 'Float this panel (Alt+V)'} aria-label="Float" aria-pressed=${floating} onClick=${() => act('float', active)}><${Icon} name="float" size=${14}/></button>
        <button class="ib" title="Fill the workspace (Alt+F)" aria-label="Maximise" aria-pressed=${maxed} onClick=${() => act('max', active)}><${Icon} name="max" size=${14}/></button>`}
        <button class="ib" title="Close (Alt+Q)" aria-label="Close" onClick=${() => closePanel(active)}><${Icon} name="x" size=${14}/></button>
      </div>
    </div></div>`;
}

function StockShell() {
  const el = useRef<any>(null), order = useRef<string[]>([]), [still, setStill] = useState(true);
  useLayoutEffect(() => {
    let t: any;
    const ro = new ResizeObserver(([e]) => { box.value = { w: e.contentRect.width, h: e.contentRect.height }; setStill(true); clearTimeout(t); t = setTimeout(() => setStill(false), 120); });
    ro.observe(el.current);
    return () => ro.disconnect();
  }, []);
  const s = lay.value, w = ws(), small = isPhone(), at: Record<string, any> = {}, chrome: any[] = [], dockSashes: any[] = [];
  const { area, docks } = areas(s);
  let sashes: any[] = [];
  const open = panelsOf(w);
  if (box.value.w && small) {
    const id = open.includes(w.focus!) ? w.focus! : open[0];
    if (id) at[id] = { ...area, z: 2 };
    if (drawer.value && s.docks[drawer.value].active) at[s.docks[drawer.value].active!] = { x: 0, y: 0, w: Math.min(330, box.value.w * 0.88), h: box.value.h, z: 100, drawer: true };
  } else if (box.value.w) {
    const g = rects(w.root, area, GAP);
    const put = (tabs: string[], active: string, r: any, z: number, extra: any = {}) => {
      const max = !!w.max && tabs.includes(w.max), rect = whole(max ? area : r);
      chrome.push({ key: extra.key, tabs, active, rect, z: max ? 60 : z, focused: tabs.includes(w.focus!), maxed: max, ...extra });
      at[active] = { x: rect.x + 1, y: rect.y + HEAD, w: rect.w - 2, h: rect.h - HEAD - 1, z: (max ? 60 : z) + 1 };
    };
    g.frames.forEach((f: any) => put(f.leaf.tabs, f.leaf.active, f, 1, { key: f.leaf.id }));
    w.floats.forEach((f, i) => put([f.panel], f.panel, { x: area.x + f.x * area.w, y: area.y + f.y * area.h, w: f.w * area.w, h: f.h * area.h }, 10 + i * 2, { key: 'f:' + f.panel, floating: true }));
    if (!w.max) sashes = g.sashes;
    for (const side of SIDES) {
      const r = docks[side], d = s.docks[side];
      if (!r || !d.active) continue;
      // The sidebar on its own needs no title bar.
      if (d.tabs.length === 1 && d.active === 'sessions') at.sessions = { x: r.x, y: r.y, w: r.w - (side === 'left' ? 1 : 0), h: r.h, z: 3, bare: true, rail: r.rail, side };
      else put(d.tabs, d.active, side === 'bottom' ? r : { x: side === 'left' ? GAP : r.x, y: GAP, w: r.w - GAP, h: r.h - GAP - 2 }, 2, { key: 'd:' + side, dock: side });
      dockSashes.push({ side, r });
    }
  }
  const all = [...new Set([...s.ws.flatMap(panelsOf), ...SIDES.flatMap((side) => s.docks[side].tabs)])];
  order.current = [...order.current.filter((id) => all.includes(id)), ...all.filter((id) => !order.current.includes(id))];
  const d = drag.value;
  const altDrag = (e: any) => {                      // Alt+drag anywhere in a panel, like a tiling window manager
    const p = e.target.closest?.('.pane');
    if (!p) return;
    if (e.altKey && e.button === 0) { e.preventDefault(); e.stopPropagation(); startDrag({ button: 0, clientX: e.clientX, clientY: e.clientY, pointerId: e.pointerId, currentTarget: p }, p.dataset.panel); }
    else if (w.focus !== p.dataset.panel && (open.includes(p.dataset.panel) || dockOf(s, p.dataset.panel)) && p.dataset.panel !== 'sessions') act('focus', p.dataset.panel);
  };
  return html`<main class=${'ws' + (d || still ? ' still' : '') + (d ? ' held' : '') + (d?.panel ? ' dragging' : '')} ref=${el} onPointerDownCapture=${altDrag}>
    ${chrome.map((c) => html`<${Frame} ...${c}/>`)}
    ${small && drawer.value && html`<div class="drawer-scrim" onClick=${() => { drawer.value = null; }}></div>`}
    ${order.current.map((id) => html`<section key=${id} class=${'pane' + (closing.value.has(id) ? ' leaving' : '') + (at[id]?.bare ? ' docked' : '') + (at[id]?.drawer ? ' drawer' : '')} data-panel=${id} data-mux="panel" tabindex="-1" aria-label=${titleOf(id).title}
        style=${at[id] ? px(at[id]) + `z-index:${at[id].z};` + (at[id].bare ? `border-${at[id].side === 'right' ? 'left' : 'right'}:1px solid var(--edge);` : '') : 'display:none'}><${Content} id=${id} rail=${at[id]?.rail}/></section>`)}
    ${sashes.map((x) => html`<${Sash} key=${x.path.join('.') + ':' + x.i} s=${x}/>`)}
    ${dockSashes.map((x) => html`<${DockSash} key=${x.side} ...${x}/>`)}
    ${!small && w.floats.filter((f) => !w.max && at[f.panel]).map((f) => html`<div key=${'g' + f.panel} class="corner" style=${`left:${area.x + (f.x + f.w) * area.w - 16}px;top:${area.y + (f.y + f.h) * area.h - 16}px;z-index:${at[f.panel].z + 1}`}
        onPointerDown=${(e: any) => { const f0 = { ...f }; pull(e, (dx, dy) => act('floatBox', f.panel, { ...f0, w: f0.w + dx / area.w, h: f0.h + dy / area.h })); }}></div>`)}
    ${d?.drop && html`<div class="drop" style=${px(d.drop.r)}></div>`}
    ${d?.panel && html`<div class="ghost" style=${`transform:translate(${d.x + 12}px,${d.y + 12}px)`}><${Icon} name=${titleOf(d.panel).icon} size=${14}/> ${titleOf(d.panel).title}<small>${d.drop ? (d.drop.dock ? 'dock ' + d.drop.dock : d.drop.side === 'center' ? 'add as a tab' : 'split ' + d.drop.side) : ''}</small></div>`}
    ${box.value.w > 0 && !open.length && html`<div class="blank center" style=${px(area) + 'position:absolute'}><p>Workspace ${s.cur + 1} is empty.</p><div class="row wrap">${catalog().filter((c) => c.id !== 'sessions').slice(0, 4).map((c) => html`<button class="btn" key=${c.id} onClick=${() => openPanel(c.id)}><${Icon} name=${c.icon} size=${14}/> ${c.title}</button>`)}</div></div>`}
  </main>
  ${small && open.length > 1 && html`<nav class="phone-tabs" role="tablist" aria-label="Open panels">${open.map((id) => { const t = titleOf(id); return html`<button key=${id} role="tab" aria-selected=${at[id] !== undefined} onClick=${() => act('focus', id)}><${Icon} name=${t.icon}/><span class="marked">${t.title}</span></button>`; })}</nav>`}`;
}
const Shell = register('shell', StockShell);
export const Workspace = () => html`<${Shell}/>`;
export { Part };
