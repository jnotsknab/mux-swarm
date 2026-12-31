import { html, useState, useEffect, useRef, useMemo, useEvent, Icon } from 'mux';
import { W, H, pageSVG, themeOf, forgetWidths } from './render.js';
import { Area } from './area.js';
import { THEMES } from './themes.js';
import { createStore, uid } from './sync.js';
import { Canvas, bounds } from './canvas.js';
import { LAYOUTS, newPage } from './layouts.js';

const ROW = 92;
const svgKeys = new WeakMap();
let svgSeq = 0, fonts = 0;
const keyOf = (o) => { if (!svgKeys.has(o)) svgKeys.set(o, ++svgSeq); return svgKeys.get(o); };

function Thumb({ doc, page, urls, width = 132 }) {
  const sig = `${keyOf(page)} ${fonts} ` + doc.theme + page.els.map((e) => (e.type === 'image' && urls[e.src] ? 1 : '')).join('');
  const __html = useMemo(() => pageSVG(doc, page, urls), [sig]);
  return html`<div class="st-thumb" style=${`width:${width}px;height:${(width * H) / W}px`} dangerouslySetInnerHTML=${{ __html }}></div>`;
}

/** Only the thumbnails on screen exist, so 40 or 400 pages cost the same. */
function Strip({ doc, urls, current, go, apply, flash, row }) {
  const el = useRef(), [scroll, setScroll] = useState(0), [h, setH] = useState(600), [drop, setDrop] = useState(null);
  useEffect(() => { const ro = new ResizeObserver(() => setH(el.current.clientHeight)); ro.observe(el.current); return () => ro.disconnect(); }, []);
  useEffect(() => {
    const n = el.current, i = doc.pages.findIndex((p) => p.id === current), top = i * ROW;
    if (top < n.scrollTop) n.scrollTop = top; else if (top + ROW > n.scrollTop + n.clientHeight) n.scrollTop = top + ROW - n.clientHeight;
  }, [current, doc.pages.length]);
  const from = Math.max(0, Math.floor(scroll / ROW) - 3), to = Math.min(doc.pages.length, Math.ceil((scroll + h) / ROW) + 3);
  const down = (e, id, index) => {
    if (e.button !== 0 || row) return;
    go(id);
    const n = el.current, y0 = e.clientY, target = e.currentTarget;
    target.setPointerCapture(e.pointerId);
    let at = null;
    const move = (m) => {
      if (at === null && Math.abs(m.clientY - y0) < 6) return;
      const r = n.getBoundingClientRect();
      if (m.clientY < r.top + 30) n.scrollTop -= 18; else if (m.clientY > r.bottom - 30) n.scrollTop += 18;
      at = Math.max(0, Math.min(doc.pages.length, Math.round((m.clientY - r.top + n.scrollTop) / ROW)));
      setDrop(at);
    };
    const up = () => {
      target.removeEventListener('pointermove', move); target.removeEventListener('pointerup', up); target.removeEventListener('pointercancel', up);
      setDrop(null);
      if (at !== null && at !== index && at !== index + 1) apply([{ t: 'page.move', id, at: at > index ? at - 1 : at }]);
    };
    target.addEventListener('pointermove', move); target.addEventListener('pointerup', up); target.addEventListener('pointercancel', up);
  };
  return html`<div class="st-strip scroll" ref=${el} onScroll=${(e) => setScroll(e.target.scrollTop)} role="listbox" aria-label="Slides">
    <div style=${row ? '' : `height:${doc.pages.length * ROW + 8}px;position:relative`}>
      ${(row ? doc.pages : doc.pages.slice(from, to)).map((p, k) => { const i = row ? k : from + k; return html`<div key=${p.id} role="option" aria-selected=${p.id === current}
          class=${'st-row' + (p.id === current ? ' on' : '') + (flash === p.id ? ' flash' : '')} style=${row ? '' : `top:${i * ROW}px`}
          onPointerDown=${(e) => down(e, p.id, i)} onClick=${() => go(p.id)}>
        <span class="st-num">${i + 1}</span><${Thumb} doc=${doc} page=${p} urls=${urls} width=${row ? 96 : 132}/></div>`; })}
      ${drop !== null && html`<div class="st-drop" style=${`top:${drop * ROW + 2}px`}></div>`}
    </div></div>`;
}

const Num = ({ label, value, onSet, step = 1 }) => html`<label class="st-num-field"><span>${label}</span><input class="field" type="number" step=${step} value=${Math.round(value * 10) / 10}
  onChange=${(e) => { const v = parseFloat(e.target.value); if (Number.isFinite(v)) onSet(v); }}/></label>`;
const Seg = ({ value, options, onSet, label }) => html`<div class="st-seg" role="group" aria-label=${label}>${options.map(([v, t, title]) => html`<button key=${v} class="chip" title=${title || t} aria-pressed=${value === v} onClick=${() => onSet(v)}>${t}</button>`)}</div>`;
function Swatches({ theme, value, keys, onSet, label }) {
  return html`<div class="st-swatches" role="group" aria-label=${label}>${keys.map((k) => html`<button key=${k} title=${k} aria-label=${label + ' ' + k} aria-pressed=${value === k}
    class=${k === 'none' ? 'none' : ''} style=${k === 'none' ? '' : `background:${theme[k] || k}`} onClick=${() => onSet(k)}></button>`)}</div>`;
}

// Outside Props on purpose: a component made during render is new every time, which drops the focus inside it.
const Sec = ({ title, children }) => html`<section><h4>${title}</h4>${children}</section>`;

function Props({ doc, page, sel, apply, act, store }) {
  const t = themeOf(doc), els = page.els.filter((e) => sel.includes(e.id)), one = els.length === 1 ? els[0] : null;
  const set = (patch, key) => apply(els.map((e) => ({ t: 'set', id: e.id, set: patch })), key);
  if (!els.length) return html`
    <${Sec} title="Theme"><div class="st-themes">${Object.entries(THEMES).map(([id, th]) => html`<button key=${id} aria-pressed=${doc.theme === id} onClick=${() => apply([{ t: 'doc.set', set: { theme: id } }])}>
      <span style=${`background:${th.bg};color:${th.ink}`}><b style=${`font-family:${th.head === 'serif' ? 'Newsreader' : 'IBM Plex Sans'}`}>Aa</b><i style=${`background:${th.accent}`}></i></span>${th.name}</button>`)}</div></${Sec}>
    <${Sec} title="Slide background"><${Swatches} theme=${t} label="Background" value=${page.bg || 'bg'} keys=${['bg', 'surface', 'accent', 'ink']} onSet=${(v) => apply([{ t: 'page.set', id: page.id, set: { bg: v === 'bg' ? null : v } }])}/></${Sec}>
    <${Sec} title="New slide from a layout"><div class="st-layouts">${LAYOUTS.map(([id, name]) => html`<button key=${id} class="btn" onClick=${() => act.addPage(id)}>${name}</button>`)}</div></${Sec}>
    <p class="muted">Select something on the slide to change it. Double-click text to type.</p>`;
  const text = els.every((e) => e.type === 'text'), shapes = els.every((e) => e.type === 'rect' || e.type === 'ellipse'), line = one?.type === 'line';
  const grouped = els.some((e) => e.group);
  return html`
    ${text && html`<${Sec} title="Text">
      ${one && html`<${Area} key=${one.id} name=${'side:' + one.id} store=${store} class="field st-text" rows="3" aria-label="Text" value=${one.text || ''} onText=${(text) => set({ text }, 'text:' + one.id)}/>`}
      <div class="row wrap"><${Num} label="Size" value=${els[0].size || 28} onSet=${(v) => set({ size: Math.max(6, v) })}/>
        <${Seg} label="Font" value=${els[0].font || 'body'} options=${[['head', 'Head'], ['body', 'Body'], ['mono', 'Mono']]} onSet=${(v) => set({ font: v })}/></div>
      <div class="row wrap"><button class="chip" aria-pressed=${!!els[0].bold} onClick=${() => set({ bold: !els[0].bold })}><b>Bold</b></button>
        <button class="chip" aria-pressed=${!!els[0].italic} onClick=${() => set({ italic: !els[0].italic })}><i>Italic</i></button>
        <button class="chip" aria-pressed=${!!els[0].bullets} onClick=${() => set({ bullets: !els[0].bullets })}>Bullets</button></div>
      <div class="row wrap"><${Seg} label="Align" value=${els[0].align || 'left'} options=${[['left', 'Left'], ['center', 'Centre'], ['right', 'Right']]} onSet=${(v) => set({ align: v })}/>
        <${Seg} label="Vertical" value=${els[0].valign || 'top'} options=${[['top', 'Top'], ['middle', 'Mid'], ['bottom', 'Btm']]} onSet=${(v) => set({ valign: v })}/></div>
      <${Swatches} theme=${t} label="Text colour" value=${els[0].color || 'ink'} keys=${['ink', 'muted', 'accent', 'accent2', 'bg']} onSet=${(v) => set({ color: v })}/></${Sec}>`}
    ${shapes && html`<${Sec} title="Fill"><${Swatches} theme=${t} label="Fill" value=${els[0].fill || 'surface'} keys=${['surface', 'accent', 'accent2', 'ink', 'bg', 'none']} onSet=${(v) => set({ fill: v })}/>
      <div class="row wrap"><${Num} label="Border" value=${els[0].strokeW || 0} onSet=${(v) => set({ strokeW: Math.max(0, v) })}/>${one?.type === 'rect' && html`<${Num} label="Corner" value=${one.radius || 0} onSet=${(v) => set({ radius: Math.max(0, v) })}/>`}</div></${Sec}>`}
    ${line && html`<${Sec} title="Line"><div class="row wrap"><${Num} label="Weight" value=${one.strokeW || 3} onSet=${(v) => set({ strokeW: Math.max(1, v) })}/><button class="chip" aria-pressed=${!!one.arrow} onClick=${() => set({ arrow: !one.arrow })}>Arrow</button></div>
      <${Swatches} theme=${t} label="Line colour" value=${one.color || 'ink'} keys=${['ink', 'muted', 'accent', 'accent2']} onSet=${(v) => set({ color: v })}/></${Sec}>`}
    ${one?.type === 'image' && html`<${Sec} title="Picture"><${Seg} label="Fit" value=${one.fit || 'cover'} options=${[['cover', 'Fill frame'], ['contain', 'Whole picture']]} onSet=${(v) => set({ fit: v })}/>
      <p class="muted">${one.iw} × ${one.ih} px. Shift while resizing stretches freely.</p></${Sec}>`}
    <${Sec} title="Position">
      ${one && html`<div class="st-grid4"><${Num} label="X" value=${one.x} onSet=${(v) => set({ x: v })}/><${Num} label="Y" value=${one.y} onSet=${(v) => set({ y: v })}/><${Num} label="W" value=${one.w} onSet=${(v) => set({ w: Math.max(1, v) })}/><${Num} label="H" value=${one.h} onSet=${(v) => set({ h: Math.max(1, v) })}/><${Num} label="Turn" value=${one.rot || 0} onSet=${(v) => set({ rot: v })}/></div>`}
      <div class="st-align" role="group" aria-label=${els.length > 1 ? 'Align to each other' : 'Align on the slide'}>${[['left', 'Left'], ['hcenter', 'Centre'], ['right', 'Right'], ['top', 'Top'], ['vcenter', 'Middle'], ['bottom', 'Bottom']].map(([k, n]) => html`<button key=${k} class="chip" title=${'Align ' + n.toLowerCase()} onClick=${() => act.align(k)}>${n}</button>`)}</div>
      ${els.length > 2 && html`<div class="row wrap"><button class="chip" onClick=${() => act.distribute('x')}>Space across</button><button class="chip" onClick=${() => act.distribute('y')}>Space down</button></div>`}
    </${Sec}>
    <${Sec} title="Layers">
      <div class="row wrap"><button class="chip" title="Ctrl+Shift+]" onClick=${() => act.order('front')}>To front</button><button class="chip" title="Ctrl+]" onClick=${() => act.order(1)}>Forward</button><button class="chip" title="Ctrl+[" onClick=${() => act.order(-1)}>Back</button><button class="chip" title="Ctrl+Shift+[" onClick=${() => act.order('back')}>To back</button></div>
      <div class="row wrap">${els.length > 1 && html`<button class="chip" onClick=${act.group}>Group</button>`}${grouped && html`<button class="chip" onClick=${act.ungroup}>Ungroup</button>`}<button class="chip" onClick=${act.duplicate}>Duplicate</button><button class="chip bad" onClick=${act.remove}>Delete</button></div>
    </${Sec}>`;
}

function Present({ doc, urls, start, onClose }) {
  const [i, setI] = useState(start), [notes, setNotes] = useState(false), [t0] = useState(Date.now()), [, tick] = useState(0), el = useRef();
  const n = doc.pages.length, at = Math.min(i, n - 1), page = doc.pages[at];
  const go = (d) => setI((v) => Math.max(0, Math.min(n - 1, v + d)));
  useEffect(() => {
    const node = el.current;
    node.parentElement.showPopover();                          // above everything, also when the browser refuses full screen
    node.focus();
    node.requestFullscreen?.().catch(() => {});
    let was = false;
    const full = () => { if (document.fullscreenElement === node) was = true; else if (was) onClose(); };
    document.addEventListener('fullscreenchange', full);
    const timer = setInterval(() => tick((x) => x + 1), 1000);
    return () => { document.removeEventListener('fullscreenchange', full); clearInterval(timer); if (document.fullscreenElement) document.exitFullscreen().catch(() => {}); };
  }, []);
  const key = (e) => {
    e.stopPropagation();
    if (['ArrowRight', 'ArrowDown', 'PageDown', ' ', 'Enter'].includes(e.key)) go(1);
    else if (['ArrowLeft', 'ArrowUp', 'PageUp', 'Backspace'].includes(e.key)) go(-1);
    else if (e.key === 'Home') setI(0); else if (e.key === 'End') setI(n - 1);
    else if (e.key === 'n') setNotes((v) => !v);
    else if (e.key === 'Escape') onClose();
    else return;
    e.preventDefault();
  };
  const sec = Math.floor((Date.now() - t0) / 1000);
  return html`<div class="st-top" popover="manual"><div class="st-present" ref=${el} tabindex="0" role="dialog" aria-label="Presentation" onKeyDown=${key} onClick=${(e) => go(e.clientX < innerWidth / 3 ? -1 : 1)}>
    <div class="st-show" dangerouslySetInnerHTML=${{ __html: pageSVG(doc, page, urls) }}></div>
    ${notes && html`<div class="st-shownotes">${page.notes || 'No notes on this slide.'}</div>`}
    <div class="st-bar" onClick=${(e) => e.stopPropagation()}><button onClick=${() => go(-1)} aria-label="Previous">‹</button><span>${at + 1} / ${n}</span><button onClick=${() => go(1)} aria-label="Next">›</button>
      <span>${Math.floor(sec / 60)}:${String(sec % 60).padStart(2, '0')}</span><button onClick=${() => setNotes((v) => !v)}>Notes (n)</button><button onClick=${onClose}>End (Esc)</button></div>
  </div></div>`;
}

function Slides({ host }) {
  const store = useMemo(() => createStore(host), [host]), [, redraw] = useState(0);
  const [current, setCurrent] = useState(() => host.state.get('page', null)), [sel, setSel] = useState(store.ui.sel || []), [editing, setEditing] = useState(store.ui.editing || null);
  store.ui.sel = sel; store.ui.editing = editing;
  if (store.ui.kept !== editing) store.ui.kept = null;                         // a box that was open before a reload of the app: never select its text
  const [view, setView] = useState({ z: 0, x: 0, y: 0 }), [present, setPresent] = useState(null), [menu, setMenu] = useState(false), [flash, setFlash] = useState(null);
  const [width, setWidth] = useState(1000), [drawer, setDrawer] = useState(false);
  const root = useRef(), api = useRef(), file = useRef(), clip = useRef(null);

  useEffect(() => { const off = store.subscribe(() => redraw((n) => n + 1)); store.start(); const t = setInterval(() => store.check(), 4000); return () => { off(); clearInterval(t); store.stop(); }; }, [store]);
  useEvent(host, 'ext:studio/changed', (e) => store.remoteChange(e.data));
  useEvent(host, 'replay_end', () => store.check());
  useEffect(() => { Promise.all(['40px Newsreader', 'italic 40px Newsreader', '700 40px Newsreader', '40px "IBM Plex Sans"', '700 40px "IBM Plex Sans"', '40px "JetBrains Mono"'].map((f) => document.fonts.load(f))).then(() => { fonts++; forgetWidths(); redraw((n) => n + 1); }); }, []);
  useEffect(() => { if (!root.current) return; const ro = new ResizeObserver(() => setWidth(root.current.clientWidth)); ro.observe(root.current); return () => ro.disconnect(); }, [!!store.doc]);
  const doc = store.doc;
  const remote = store.remote;
  useEffect(() => { if (!remote) return; setFlash(remote.page); const t = setTimeout(() => setFlash(null), 2600); return () => clearTimeout(t); }, [remote]);
  const page = doc && (doc.pages.find((p) => p.id === current) || doc.pages[0]);
  useEffect(() => { if (page) { host.state.set('page', page.id); setSel((s) => s.filter((id) => page.els.some((e) => e.id === id))); } }, [page]);

  if (!doc) return html`<div class="pad"><p class="muted">${store.error ? 'The slide editor is not answering: ' + store.error : 'Opening the document…'}</p></div>`;
  const index = doc.pages.indexOf(page), phone = width < 620, narrow = width < 1000;
  const apply = (ops, key) => store.apply(ops, key);
  const chosen = () => page.els.filter((e) => sel.includes(e.id));
  const go = (id) => { if (id !== page.id) { setSel([]); setEditing(null); } setCurrent(id); };
  const addEl = (el, select = true) => { const full = { id: uid(), ...el }; apply([{ t: 'add', page: page.id, el: full }]); if (select) setSel([full.id]); return full; };
  const insert = {
    text: () => { const e = addEl({ type: 'text', x: 340, y: 320, w: 600, h: 80, text: 'New text', size: 32 }); setEditing(e.id); },
    rect: () => addEl({ type: 'rect', x: 500, y: 270, w: 280, h: 180, fill: 'surface' }),
    ellipse: () => addEl({ type: 'ellipse', x: 540, y: 260, w: 200, h: 200, fill: 'accent' }),
    line: () => addEl({ type: 'line', x: 440, y: 350, w: 400, h: 20, strokeW: 4, color: 'accent' }),
  };
  async function addFiles(files, pos) {
    let k = 0;
    for (const f of files) {
      try {
        const id = uid(), [cx, cy] = pos || [W / 2, H / 2];
        await store.addPicture(f, (img) => {
          const r = Math.min(1, 640 / img.iw, 480 / img.ih), w = Math.round(img.iw * r), h = Math.round(img.ih * r);
          return { t: 'add', page: page.id, el: { id, type: 'image', ...img, w, h, x: Math.round(Math.max(0, Math.min(W - w, cx - w / 2)) + k * 24), y: Math.round(Math.max(0, Math.min(H - h, cy - h / 2)) + k * 24) } };
        });
        setSel([id]);
        k++;
      } catch (e) { host.toast(`Could not add ${f.name || 'the image'}: ${e.message}`); }
    }
  }
  const act = {
    addPage(layout = 'bullets') { const p = newPage(layout); apply([{ t: 'page.add', page: p, at: index + 1 }]); setSel([]); setCurrent(p.id); },
    dupPage() { const g = {}, p = { ...page, id: uid('p'), els: page.els.map((e) => ({ ...e, id: uid(), ...(e.group ? { group: (g[e.group] ||= uid('g')) } : {}) })) }; apply([{ t: 'page.add', page: p, at: index + 1 }]); setSel([]); setCurrent(p.id); },
    delPage() { if (doc.pages.length < 2) return host.toast('A document keeps at least one slide.'); apply([{ t: 'page.del', id: page.id }]); setSel([]); setCurrent((doc.pages[index + 1] || doc.pages[index - 1]).id); },
    movePage(d) { const at = index + d; if (at >= 0 && at < doc.pages.length) apply([{ t: 'page.move', id: page.id, at }]); },
    remove() { apply(chosen().map((e) => ({ t: 'del', id: e.id }))); setSel([]); },
    paste(items, offset) {
      const g = {}, copies = items.map((e) => ({ ...e, id: uid(), x: e.x + offset, y: e.y + offset, ...(e.group ? { group: (g[e.group] ||= uid('g')) } : {}) }));
      apply(copies.map((el) => ({ t: 'add', page: page.id, el }))); setSel(copies.map((c) => c.id));
    },
    duplicate() { act.paste(chosen(), 20); },
    nudge(dx, dy) { apply(chosen().map((e) => ({ t: 'set', id: e.id, set: { x: e.x + dx, y: e.y + dy } })), 'nudge:' + sel.join()); },
    group() { const g = uid('g'); apply(chosen().map((e) => ({ t: 'set', id: e.id, set: { group: g } }))); },
    ungroup() { apply(chosen().filter((e) => e.group).map((e) => ({ t: 'set', id: e.id, set: { group: null } }))); },
    order(where) {
      const ids = page.els.map((e) => e.id), mine = ids.filter((id) => sel.includes(id));
      const list = where === 'back' || where === 1 ? [...mine].reverse() : mine;
      const ops = [];
      for (const id of list) {
        const i = ids.indexOf(id), at = where === 'front' ? ids.length - 1 : where === 'back' ? 0 : Math.max(0, Math.min(ids.length - 1, i + where));
        ids.splice(at, 0, ...ids.splice(i, 1)); ops.push({ t: 'order', id, at });
      }
      apply(ops);
    },
    units() { const m = new Map(); for (const e of chosen()) m.set(e.group || e.id, [...(m.get(e.group || e.id) || []), e]); return [...m.values()].map((els) => ({ els, b: bounds(els) })); },
    align(k) {
      const units = act.units(), ref = units.length > 1 ? bounds(chosen()) : { x: 0, y: 0, w: W, h: H };
      apply(units.flatMap(({ els, b }) => {
        const dx = k === 'left' ? ref.x - b.x : k === 'hcenter' ? ref.x + ref.w / 2 - (b.x + b.w / 2) : k === 'right' ? ref.x + ref.w - (b.x + b.w) : 0;
        const dy = k === 'top' ? ref.y - b.y : k === 'vcenter' ? ref.y + ref.h / 2 - (b.y + b.h / 2) : k === 'bottom' ? ref.y + ref.h - (b.y + b.h) : 0;
        return els.map((e) => ({ t: 'set', id: e.id, set: { x: Math.round((e.x + dx) * 10) / 10, y: Math.round((e.y + dy) * 10) / 10 } }));
      }));
    },
    distribute(axis) {
      const size = axis === 'x' ? 'w' : 'h', units = act.units().sort((a, b) => a.b[axis] - b.b[axis]);
      if (units.length < 3) return;
      const first = units[0].b, last = units[units.length - 1].b, gap = (last[axis] + last[size] - first[axis] - units.reduce((s, u) => s + u.b[size], 0)) / (units.length - 1);
      let at = first[axis];
      apply(units.flatMap(({ els, b }) => { const d = at - b[axis]; at += b[size] + gap; return els.map((e) => ({ t: 'set', id: e.id, set: { [axis]: Math.round((e[axis] + d) * 10) / 10 } })); }));
    },
  };
  async function exportAs(format) {
    setMenu(false);
    host.toast(`Making the ${format.toUpperCase()}…`);
    try { host.toast('Saved ' + (await store.exportFile(format, index + 1))); } catch (e) { host.toast('Export failed: ' + e.message); }
  }

  // Keys work only while the focus is inside the app. Alt and Ctrl+K belong to the shell.
  function keys(e) {
    if (e.altKey || /^(INPUT|TEXTAREA|SELECT)$/.test(e.target.tagName) || editing) return;
    const mod = e.ctrlKey || e.metaKey, k = e.key.toLowerCase(), step = e.shiftKey ? 10 : 1;
    if (mod && k === 'z') store.history(e.shiftKey ? 'redo' : 'undo');
    else if (mod && k === 'y') store.history('redo');
    else if (mod && k === 'a') setSel(page.els.map((x) => x.id));
    else if (mod && k === 'd') sel.length ? act.duplicate() : act.dupPage();
    else if (mod && k === 'g') e.shiftKey ? act.ungroup() : sel.length > 1 && act.group();
    else if (mod && (e.code === 'BracketRight' || e.code === 'BracketLeft')) act.order(e.code === 'BracketRight' ? (e.shiftKey ? 'front' : 1) : e.shiftKey ? 'back' : -1);
    else if (mod && k === '0') setView({ z: 0, x: 0, y: 0 });
    else if (mod && (k === '=' || k === '+')) api.current.zoomBy(1.2);
    else if (mod && k === '-') api.current.zoomBy(1 / 1.2);
    else if (mod) return;
    else if (k === 'delete' || k === 'backspace') sel.length && act.remove();
    else if (k === 'escape') { if (!sel.length) return; setSel([]); }
    else if (k.startsWith('arrow') && sel.length) act.nudge(k === 'arrowleft' ? -step : k === 'arrowright' ? step : 0, k === 'arrowup' ? -step : k === 'arrowdown' ? step : 0);
    else if (k === 'pagedown' || k === 'arrowdown' || k === 'arrowright') doc.pages[index + 1] && go(doc.pages[index + 1].id);
    else if (k === 'pageup' || k === 'arrowup' || k === 'arrowleft') doc.pages[index - 1] && go(doc.pages[index - 1].id);
    else if (k === 'enter' && sel.length === 1 && chosen()[0]?.type === 'text') setEditing(sel[0]);
    else if (k === 'f5') setPresent(index);
    else if (k === 't') insert.text(); else if (k === 'r') insert.rect(); else if (k === 'o') insert.ellipse(); else if (k === 'l') insert.line();
    else return;
    e.preventDefault(); e.stopPropagation();
  }
  const copy = (e, cut) => {
    if (editing || /^(INPUT|TEXTAREA)$/.test(e.target.tagName) || !sel.length) return;
    clip.current = { items: chosen(), n: 0, page: page.id };
    e.clipboardData.setData('text/plain', JSON.stringify({ studio: chosen() }));
    e.preventDefault();
    if (cut) act.remove();
  };
  const paste = (e) => {
    if (editing || /^(INPUT|TEXTAREA)$/.test(e.target.tagName)) return;
    e.preventDefault();
    const files = [...e.clipboardData.files];
    if (files.length) return void addFiles(files);
    const text = e.clipboardData.getData('text/plain');
    try {
      const data = JSON.parse(text);
      if (Array.isArray(data.studio)) { const c = clip.current; const n = c && c.page === page.id ? ++c.n : 0; return act.paste(data.studio, n * 20); }
    } catch { /* plain text */ }
    if (text.trim()) addEl({ type: 'text', x: 240, y: 280, w: 800, h: 160, text: text.slice(0, 5000), size: 30 });
  };

  const waits = store.unsaved(), late = waits && (store.error || store.late && !store.progress);
  const status = late ? html`<b>Not saved yet.</b><span> ${store.safe() ? 'Kept in this browser until it is.' : 'Keep this page open.'}</span>` : store.progress || (waits ? 'Saving…' : store.error ? 'Reconnecting…' : 'Saved');
  return html`<div class=${'studio' + (phone ? ' phone' : narrow ? ' narrow' : '')} ref=${root} tabindex="0" data-autofocus onKeyDown=${keys} onCopy=${(e) => copy(e)} onCut=${(e) => copy(e, true)} onPaste=${paste}>
    <div class="st-tools" role="toolbar" aria-label="Slides">
      <input class="st-title" aria-label="Document name" value=${doc.title} onInput=${(e) => apply([{ t: 'doc.set', set: { title: e.target.value } }], 'title')}/>
      ${!phone && html`<span class="st-group">
        <button class="btn quiet" title="Text (T)" onClick=${insert.text}>Text</button>
        <button class="btn quiet" title="Rectangle (R)" onClick=${insert.rect}>Box</button>
        <button class="btn quiet" title="Ellipse (O)" onClick=${insert.ellipse}>Circle</button>
        <button class="btn quiet" title="Line (L)" onClick=${insert.line}>Line</button>
        <button class="btn quiet" title="Picture: or drop or paste one" onClick=${() => file.current.click()}>Picture</button>
        <input ref=${file} type="file" accept="image/png,image/jpeg,image/gif,image/webp" multiple hidden onChange=${(e) => { addFiles([...e.target.files]); e.target.value = ''; }}/></span>
      <span class="st-group"><button class="btn quiet" title="Undo (Ctrl+Z)" onClick=${() => store.history('undo')}>Undo</button><button class="btn quiet" title="Redo (Ctrl+Shift+Z)" onClick=${() => store.history('redo')}>Redo</button></span>`}
      <span class="grow"></span>
      <span class=${'st-status' + (late ? ' late' : '')} role="status" title=${store.error}>${status}</span>
      ${narrow && !phone && html`<button class="btn quiet" aria-pressed=${drawer} onClick=${() => setDrawer(!drawer)}>Format</button>`}
      ${!phone && html`<div class="st-menu"><button class="btn" aria-expanded=${menu} onClick=${() => setMenu(!menu)}>Export</button>
        ${menu && html`<div class="st-pop">${[['pdf', 'PDF, all slides'], ['png', 'PNG, this slide'], ['pptx', 'PowerPoint']].map(([f, n]) => html`<button key=${f} onClick=${() => exportAs(f)}>${n}</button>`)}</div>`}</div>`}
      <button class="btn main" onClick=${() => setPresent(index)}><${Icon} name="play" size=${14}/> Present</button>
    </div>
    <div class="st-body">
      <aside class="st-left">
        <${Strip} doc=${doc} urls=${store.urls} current=${page.id} go=${go} apply=${apply} flash=${flash} row=${phone}/>
        ${!phone && html`<div class="st-pagebar">
          <button class="chip" title="New slide after this one" onClick=${() => act.addPage()}>Add</button>
          <button class="chip" title="Duplicate slide" onClick=${act.dupPage}>Copy</button>
          <button class="chip" title="Move slide up" onClick=${() => act.movePage(-1)}>↑</button><button class="chip" title="Move slide down" onClick=${() => act.movePage(1)}>↓</button>
          <button class="chip bad" title="Delete slide" onClick=${act.delPage}>Delete</button></div>`}
      </aside>
      <main class="st-middle">
        <${Canvas} doc=${doc} page=${page} urls=${store.urls} sel=${sel} setSel=${setSel} editing=${editing} setEditing=${setEditing} apply=${apply} view=${view} setView=${setView} onFiles=${addFiles} readOnly=${phone} api=${api} store=${store}/>
        ${!phone && html`<div class="st-zoom"><button class="chip" aria-label="Zoom out" onClick=${() => api.current.zoomBy(1 / 1.2)}>−</button><button class="chip" title="Fit (Ctrl+0)" onClick=${() => setView({ z: 0, x: 0, y: 0 })}>${view.z ? Math.round(view.z * 100) + '%' : 'Fit'}</button><button class="chip" aria-label="Zoom in" onClick=${() => api.current.zoomBy(1.2)}>+</button></div>`}
        ${phone && html`<div class="st-mobile">
          <p class="muted">Slide ${index + 1} of ${doc.pages.length}. This panel is narrow, so you can view, present and change text. Make it wider (or maximise it) to arrange things.</p>
          ${page.els.filter((e) => e.type === 'text').sort((a, b) => a.y - b.y || a.x - b.x).map((e, i) => html`<label key=${e.id}><small>${i ? 'Text ' + (i + 1) : 'Title'}</small><${Area} name=${'phone:' + e.id} store=${store} class="field" rows=${Math.min(4, e.text.split('\n').length + (e.text.length > 36 ? 1 : 0))} aria-label="Slide text" value=${e.text}
            onText=${(text) => apply([{ t: 'set', id: e.id, set: { text } }], 'text:' + e.id)}/></label>`)}
        </div>`}
        <div class="st-notes-at"><b>Notes</b><${Area} key=${page.id} name=${'notes:' + page.id} store=${store} class="st-notes" aria-label="Speaker notes" placeholder="Speaker notes for this slide" value=${page.notes || ''}
          onText=${(notes) => apply([{ t: 'page.set', id: page.id, set: { notes } }], 'notes:' + page.id)}/></div>
      </main>
      ${!phone && (!narrow || drawer) && html`<aside class="st-props scroll" aria-label="Properties"><${Props} doc=${doc} page=${page} sel=${sel} apply=${apply} act=${act} store=${store}/></aside>`}
    </div>
    ${present !== null && html`<${Present} doc=${doc} urls=${store.urls} start=${present} onClose=${() => { setPresent(null); root.current.focus(); }}/>`}
  </div>`;
}
export default { component: Slides };
