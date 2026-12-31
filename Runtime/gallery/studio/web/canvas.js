// The canvas: zoom and pan, select, box select, move, resize, rotate, snapping, text editing on the page.
import { html, useState, useRef, useEffect, useLayoutEffect } from 'mux';
import { Area } from './area.js';
import { W, H, elInner, place, backdrop, themeOf, family, paint } from './render.js';

const rad = (d) => (d * Math.PI) / 180;
export const turn = (x, y, d) => { const c = Math.cos(rad(d)), s = Math.sin(rad(d)); return [x * c - y * s, x * s + y * c]; };
export function bounds(els) {
  let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
  for (const e of els) {
    const cx = e.x + e.w / 2, cy = e.y + e.h / 2;
    for (const [dx, dy] of [[-1, -1], [1, -1], [1, 1], [-1, 1]]) {
      const [px, py] = turn((dx * e.w) / 2, (dy * e.h) / 2, e.rot || 0);
      x0 = Math.min(x0, cx + px); y0 = Math.min(y0, cy + py); x1 = Math.max(x1, cx + px); y1 = Math.max(y1, cy + py);
    }
  }
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}
export const withGroups = (els, ids) => { const g = new Set(els.filter((e) => ids.includes(e.id) && e.group).map((e) => e.group)); return els.filter((e) => ids.includes(e.id) || g.has(e.group)).map((e) => e.id); };

function snapper(others, limit) {
  const xs = [0, 80, W / 2, W - 80, W], ys = [0, H / 2, H];
  for (const e of others) { const b = bounds([e]); xs.push(b.x, b.x + b.w / 2, b.x + b.w); ys.push(b.y, b.y + b.h / 2, b.y + b.h); }
  const best = (mine, lines) => {
    let hit = null;
    for (const m of mine) for (const l of lines) if (Math.abs(l - m) <= limit && (!hit || Math.abs(l - m) < Math.abs(hit.d))) hit = { d: l - m, at: l };
    return hit;
  };
  return { x: (mine) => best(mine, xs), y: (mine) => best(mine, ys) };
}

const HANDLES = [[-1, -1], [0, -1], [1, -1], [1, 0], [1, 1], [0, 1], [-1, 1], [-1, 0]];

export function Canvas({ doc, page, urls, sel, setSel, editing, setEditing, apply, view, setView, onFiles, readOnly, api, store }) {
  const box = useRef(), [size, setSize] = useState({ w: 0, h: 0 }), [draft, setDraft] = useState(null), [marquee, setMarquee] = useState(null), [guides, setGuides] = useState([]);
  const space = useRef(false);
  useLayoutEffect(() => {
    const el = box.current, ro = new ResizeObserver(() => setSize({ w: el.clientWidth, h: el.clientHeight }));
    ro.observe(el); setSize({ w: el.clientWidth, h: el.clientHeight });
    return () => ro.disconnect();
  }, []);
  const fit = Math.max(0.05, Math.min((size.w - (readOnly ? 12 : 56)) / W, (size.h - (readOnly ? 12 : 56)) / H));
  const z = view.z || fit, ox = (size.w - W * z) / 2 + view.x, oy = (size.h - H * z) / 2 + view.y;
  api.current = { zoom: z, zoomBy: (k, cx = size.w / 2, cy = size.h / 2) => {
    const nz = Math.max(0.1, Math.min(8, z * k)), px = (cx - ox) / z, py = (cy - oy) / z;
    setView({ z: nz, x: cx - px * nz - (size.w - W * nz) / 2, y: cy - py * nz - (size.h - H * nz) / 2 });
  } };
  useEffect(() => {
    const el = box.current;
    const wheel = (e) => {
      if (readOnly) return;
      e.preventDefault();
      const r = el.getBoundingClientRect();
      if (e.ctrlKey || e.metaKey) api.current.zoomBy(Math.exp(-e.deltaY * 0.0015), e.clientX - r.left, e.clientY - r.top);
      else setView((v) => ({ ...v, x: v.x - (e.shiftKey ? e.deltaY : e.deltaX), y: v.y - (e.shiftKey ? 0 : e.deltaY) }));
    };
    el.addEventListener('wheel', wheel, { passive: false });
    const key = (e) => { if (e.code === 'Space') space.current = e.type === 'keydown'; };
    addEventListener('keydown', key); addEventListener('keyup', key);
    return () => { el.removeEventListener('wheel', wheel); removeEventListener('keydown', key); removeEventListener('keyup', key); };
  }, [readOnly]);

  const els = draft ? page.els.map((e) => (draft[e.id] ? { ...e, ...draft[e.id] } : e)) : page.els;
  const chosen = els.filter((e) => sel.includes(e.id));
  const at = (ev) => { const r = box.current.getBoundingClientRect(); return [(ev.clientX - r.left - ox) / z, (ev.clientY - r.top - oy) / z]; };

  function drag(ev, move, done) {
    const el = box.current;
    el.setPointerCapture(ev.pointerId);
    let moved = false;
    const sx = ev.clientX, sy = ev.clientY;
    const m = (e) => { if (!moved && Math.hypot(e.clientX - sx, e.clientY - sy) < 3) return; moved = true; move(e); };
    const end = (e) => {
      el.removeEventListener('pointermove', m); el.removeEventListener('pointerup', end); el.removeEventListener('pointercancel', end); removeEventListener('keydown', esc, true);
      done?.(moved && e.type === 'pointerup', moved);
      setDraft(null); setGuides([]); setMarquee(null);
    };
    const esc = (k) => { if (k.key === 'Escape') { k.stopPropagation(); end({ type: 'cancel' }); } };
    el.addEventListener('pointermove', m); el.addEventListener('pointerup', end); el.addEventListener('pointercancel', end); addEventListener('keydown', esc, true);
  }
  const commit = (patch) => { const ops = Object.entries(patch).map(([id, set]) => ({ t: 'set', id, set })); if (ops.length) apply(ops); };
  const round = (n) => Math.round(n * 10) / 10;

  function down(ev) {
    if (ev.target.closest('textarea')) return;
    const root = box.current.closest('.studio');
    root.focus({ preventScroll: true });
    if (ev.button === 1 || (ev.button === 0 && space.current)) {
      ev.preventDefault();
      const sx = ev.clientX - view.x, sy = ev.clientY - view.y;
      return drag(ev, (e) => setView((v) => ({ ...v, x: e.clientX - sx, y: e.clientY - sy })));
    }
    if (ev.button !== 0 || readOnly) return;
    ev.preventDefault();
    const h = ev.target.getAttribute('data-handle'), hit = ev.target.closest('[data-id]')?.getAttribute('data-id');
    if (editing) setEditing(null);
    if (h === 'rot') return rotate(ev);
    if (h) return resize(ev, h.split(',').map(Number));
    if (hit) {
      const unit = withGroups(page.els, [hit]);
      let next = sel;
      if (ev.shiftKey) next = sel.includes(hit) ? sel.filter((i) => !unit.includes(i)) : [...sel, ...unit];
      else if (!sel.includes(hit)) next = unit;
      setSel(next);
      if (next.includes(hit)) return move(ev, next, hit);
      return;
    }
    const [x0, y0] = at(ev), base = ev.shiftKey ? sel : [];
    if (!ev.shiftKey) setSel([]);
    let found = base;
    drag(ev, (e) => {
      const [x1, y1] = at(e), r = { x: Math.min(x0, x1), y: Math.min(y0, y1), w: Math.abs(x1 - x0), h: Math.abs(y1 - y0) };
      setMarquee(r);
      const inside = page.els.filter((el) => { const b = bounds([el]); return b.x < r.x + r.w && b.x + b.w > r.x && b.y < r.y + r.h && b.y + b.h > r.y && !(b.x < r.x && b.y < r.y && b.x + b.w > r.x + r.w && b.y + b.h > r.y + r.h); }).map((el) => el.id);
      found = [...new Set([...base, ...withGroups(page.els, inside)])];
      setSel(found);
    });
  }
  function move(ev, ids, hit) {
    const [x0, y0] = at(ev), items = page.els.filter((e) => ids.includes(e.id)), b = bounds(items);
    const snap = snapper(page.els.filter((e) => !ids.includes(e.id)), 6 / z);
    let patch = {};
    drag(ev, (e) => {
      let [x, y] = at(e), dx = x - x0, dy = y - y0;
      if (e.shiftKey) { if (Math.abs(dx) > Math.abs(dy)) dy = 0; else dx = 0; }
      const g = [];
      if (!e.ctrlKey) {
        const sx = snap.x([b.x + dx, b.x + b.w / 2 + dx, b.x + b.w + dx]), sy = snap.y([b.y + dy, b.y + b.h / 2 + dy, b.y + b.h + dy]);
        if (sx) { dx += sx.d; g.push({ x: sx.at }); }
        if (sy) { dy += sy.d; g.push({ y: sy.at }); }
      }
      patch = Object.fromEntries(items.map((i) => [i.id, { x: round(i.x + dx), y: round(i.y + dy) }]));
      setDraft(patch); setGuides(g);
    }, (ok, moved) => {
      if (ok) commit(patch);
      else if (!moved && !ev.shiftKey && ids.length > 1) setSel(withGroups(page.els, [hit]));
    });
  }
  function resize(ev, [hx, hy]) {
    const items = page.els.filter((e) => sel.includes(e.id)), one = items.length === 1 ? items[0] : null, rot = one?.rot || 0;
    const f = one ? { x: one.x, y: one.y, w: one.w, h: one.h } : bounds(items), cx = f.x + f.w / 2, cy = f.y + f.h / 2;
    const [ax0, ay0] = turn((-hx * f.w) / 2, (-hy * f.h) / 2, rot), ax = cx + ax0, ay = cy + ay0;
    const snap = snapper(page.els.filter((e) => !sel.includes(e.id)), 6 / z), corner = hx && hy;
    let patch = {};
    drag(ev, (e) => {
      let [px, py] = at(e);
      const g = [];
      if (!rot && !e.ctrlKey) {
        const sx = hx && snap.x([px]), sy = hy && snap.y([py]);
        if (sx) { px += sx.d; g.push({ x: sx.at }); }
        if (sy) { py += sy.d; g.push({ y: sy.at }); }
      }
      const [dx, dy] = turn(px - ax, py - ay, -rot);
      let w = hx ? Math.max(8, dx * hx) : f.w, h = hy ? Math.max(one?.type === 'line' ? 1 : 8, dy * hy) : f.h;
      const locked = corner && (one?.type === 'image' ? !e.shiftKey : e.shiftKey);
      if (locked) { const k = Math.max(w / f.w, h / f.h); w = f.w * k; h = f.h * k; }
      const [ox2, oy2] = turn((hx * w) / 2, (hy * h) / 2, rot), ncx = ax + ox2, ncy = ay + oy2, kx = w / f.w, ky = h / f.h;
      patch = Object.fromEntries(items.map((i) => {
        if (one) return [i.id, { x: round(ncx - w / 2), y: round(ncy - h / 2), w: round(w), h: round(h) }];
        const p = { x: round(ncx - w / 2 + (i.x - f.x) * kx), y: round(ncy - h / 2 + (i.y - f.y) * ky), w: round(i.w * kx), h: round(i.h * ky) };
        if (locked && i.type === 'text') p.size = round((i.size || 28) * kx);
        return [i.id, p];
      }));
      setDraft(patch); setGuides(g);
    }, (ok) => ok && commit(patch));
  }
  function rotate(ev) {
    const items = page.els.filter((e) => sel.includes(e.id)), b = bounds(items), cx = b.x + b.w / 2, cy = b.y + b.h / 2;
    const angle = (e) => { const [x, y] = at(e); return (Math.atan2(y - cy, x - cx) * 180) / Math.PI; };
    const a0 = angle(ev);
    let patch = {};
    drag(ev, (e) => {
      let d = angle(e) - a0;
      if (e.shiftKey) d = items.length === 1 ? Math.round(((items[0].rot || 0) + d) / 15) * 15 - (items[0].rot || 0) : Math.round(d / 15) * 15;
      else if (items.length === 1) { const t = (items[0].rot || 0) + d, near = Math.round(t / 90) * 90; if (Math.abs(t - near) < 3) d = near - (items[0].rot || 0); }
      patch = Object.fromEntries(items.map((i) => {
        const [mx, my] = turn(i.x + i.w / 2 - cx, i.y + i.h / 2 - cy, d);
        return [i.id, { x: round(cx + mx - i.w / 2), y: round(cy + my - i.h / 2), rot: round((((i.rot || 0) + d) % 360 + 360) % 360) }];
      }));
      setDraft(patch);
    }, (ok) => ok && commit(patch));
  }
  const dbl = (ev) => {
    if (readOnly) return;
    const hit = document.elementsFromPoint(ev.clientX, ev.clientY).map((n) => n.closest?.('[data-id]')?.getAttribute('data-id')).find(Boolean);
    const e = page.els.find((x) => x.id === hit);
    if (!e) return;
    setSel([e.id]);
    if (e.type === 'text') setEditing(e.id);
  };

  const scr = (x, y) => [ox + x * z, oy + y * z];
  let frame = null;
  if (chosen.length && !editing && !readOnly) {
    const one = chosen.length === 1 ? chosen[0] : null, f = one ? one : bounds(chosen), rot = one?.rot || 0;
    const [cx, cy] = scr(f.x + f.w / 2, f.y + f.h / 2), w = f.w * z, h = f.h * z, line = one?.type === 'line';
    frame = html`<g transform=${`translate(${cx} ${cy}) rotate(${rot})`}>
      <rect class="st-sel" x=${-w / 2} y=${-h / 2} width=${w} height=${h}/>
      <line class="st-sel" x1="0" y1=${-h / 2} x2="0" y2=${-h / 2 - 24}/><circle class="st-h st-rot" data-handle="rot" cx="0" cy=${-h / 2 - 24} r="6"/>
      ${HANDLES.filter(([x, y]) => (line ? !y : (x && y) || (x ? h > 28 : w > 28))).map(([x, y]) => html`<rect key=${x + ',' + y} class="st-h" data-handle=${x + ',' + y} data-dir=${x + ',' + y} x=${(x * w) / 2 - 5} y=${(y * h) / 2 - 5} width="10" height="10"/>`)}</g>
      ${chosen.length > 1 && chosen.map((e) => { const [ex, ey] = scr(e.x + e.w / 2, e.y + e.h / 2); return html`<rect key=${e.id} class="st-each" transform=${`rotate(${e.rot || 0} ${ex} ${ey})`} x=${ex - (e.w * z) / 2} y=${ey - (e.h * z) / 2} width=${e.w * z} height=${e.h * z}/>`; })}`;
  }
  const t = themeOf(doc), ed = editing && els.find((e) => e.id === editing);
  return html`<div class=${'st-canvas' + (readOnly ? ' ro' : '')} ref=${box} onPointerDown=${down} onDblClick=${dbl}
      onDragOver=${(e) => { if (e.dataTransfer.types.includes('Files')) { e.preventDefault(); e.currentTarget.classList.add('drop'); } }}
      onDragLeave=${(e) => e.currentTarget.classList.remove('drop')}
      onDrop=${(e) => { e.preventDefault(); e.stopPropagation(); e.currentTarget.classList.remove('drop'); onFiles([...e.dataTransfer.files], at(e)); }}>
    <svg class="st-page" data-page=${page.id} style=${`left:${ox}px;top:${oy}px`} width=${W * z} height=${H * z} viewBox=${`0 0 ${W} ${H}`}>
      <g dangerouslySetInnerHTML=${{ __html: backdrop(doc, page) }}></g>
      ${els.map((e) => html`<g key=${e.id} data-id=${e.id} transform=${place(e)} opacity=${e.id === editing ? 0 : 1} dangerouslySetInnerHTML=${{ __html: elInner(doc, e, urls, true) }}></g>`)}
    </svg>
    <svg class="st-over" width=${size.w} height=${size.h}>
      ${guides.map((g) => (g.x !== undefined ? html`<line class="st-guide" x1=${scr(g.x, 0)[0]} x2=${scr(g.x, 0)[0]} y1="0" y2=${size.h}/>` : html`<line class="st-guide" y1=${scr(0, g.y)[1]} y2=${scr(0, g.y)[1]} x1="0" x2=${size.w}/>`))}
      ${frame}
      ${marquee && html`<rect class="st-marquee" x=${scr(marquee.x, marquee.y)[0]} y=${scr(marquee.x, marquee.y)[1]} width=${marquee.w * z} height=${marquee.h * z}/>`}
    </svg>
    ${ed && html`<${Area} key=${ed.id} name=${'edit:' + ed.id} store=${store} select=${ed.id !== store.ui.kept} class="st-edit" aria-label="Text of the element" spellcheck="true" value=${ed.text || ''}
      style=${`left:${ox + ed.x * z}px;top:${oy + ed.y * z}px;width:${ed.w * z}px;height:${ed.h * z}px;font:${ed.italic ? 'italic ' : ''}${ed.bold ? 700 : 400} ${(ed.size || 28) * z}px/${(ed.size || 28) > 40 ? 1.12 : 1.38} ${family(t, ed)};color:${paint(t, ed.color, 'ink')};background:${paint(t, page.bg, 'bg')};text-align:${ed.align || 'left'};transform:rotate(${ed.rot || 0}deg);padding-left:${ed.bullets ? (ed.size || 28) * 1.1 * z : 0}px`}
      onText=${(text) => apply([{ t: 'set', id: ed.id, set: { text } }], 'text:' + ed.id)}
      onKeyDown=${(e) => { e.stopPropagation(); if (e.key === 'Escape' || (e.key === 'Enter' && (e.ctrlKey || e.metaKey))) { setEditing(null); e.currentTarget.closest('.studio').focus(); } }}
      onBlur=${(e) => { if (e.currentTarget.isConnected && document.hasFocus()) setEditing(null); }}/>`}
  </div>`;
}
