// The node graph panel: the canvas, the selected node, linked peers and another runtime's own page.
import { html, useEffect, useLayoutEffect, useRef, useState, signal } from 'mux';
import { ask as askFirst } from '../pop.js';
import { Icon } from '../icons.js';
import { toast, session } from '../../app.js';
import { graph, statuses, selected, nodeOf, addNode, updateNode, deleteNode, setMain, setActive, setView, addEdge, deleteEdge, peersOf, probe, probeAll, seed, httpUrl, wsScheme, normalizeUrl, NODE_W, NODE_H, type Node } from './store.js';
import { remote, setRemote } from './remote.js';
import { peerToken, peerKept, setPeerToken, peersChanged } from './peers.js';
import { Bridge } from './bridge.js';
import { running } from './flows.js';

const SIDE = 'mux.nodeGraph.side';
const readSide = (): { width: number; collapsed: boolean } => {
  try { const s = JSON.parse(localStorage.getItem(SIDE) || '{}'); return { width: +s.width || 280, collapsed: !!s.collapsed }; } catch { return { width: 280, collapsed: false }; }
};
const side = signal(readSide());
const setSide = (s: { width: number; collapsed: boolean }) => { side.value = s; try { localStorage.setItem(SIDE, JSON.stringify(s)); } catch { /* storage blocked */ } };
const viewing = signal<string | null>(null);
const open = (panel: string) => dispatchEvent(new CustomEvent('mux:open-panel', { detail: panel }));
const clamp = (k: number) => Math.min(2.4, Math.max(0.35, k));

function center(svg: SVGSVGElement) {
  const ns = graph.peek().nodes, r = svg.getBoundingClientRect();
  if (!ns.length || r.width < 1 || r.height < 1) return;
  const x0 = Math.min(...ns.map((n) => n.x)), y0 = Math.min(...ns.map((n) => n.y)), x1 = Math.max(...ns.map((n) => n.x)) + NODE_W, y1 = Math.max(...ns.map((n) => n.y)) + NODE_H;
  const pad = Math.min(60, r.width / 10), k = clamp(Math.min(1, (r.width - pad * 2) / (x1 - x0), (r.height - pad * 2) / (y1 - y0)));
  setView({ x: r.width / 2 - ((x0 + x1) / 2) * k, y: r.height / 2 - ((y0 + y1) / 2) * k, k });
}
function autoLayout(svg: SVGSVGElement) {
  const g = graph.peek(), r = svg.getBoundingClientRect(), cx = r.width / 2, cy = r.height / 2;
  const main = g.nodes.find((n) => n.id === g.mainId), others = g.nodes.filter((n) => n !== main);
  const radius = Math.max(NODE_W * 1.2, Math.min(r.width, r.height) * 0.32);
  if (main) updateNode(main.id, { x: cx - NODE_W / 2, y: cy - NODE_H / 2 });
  others.forEach((n, i) => { const a = (i / others.length) * Math.PI * 2; updateNode(n.id, { x: cx + Math.cos(a) * radius - NODE_W / 2, y: cy + Math.sin(a) * radius - NODE_H / 2 }); });
  center(svg);
}
const curve = (a: { x: number; y: number }, b: { x: number; y: number }) => {
  // A target that is not to the right is joined top to bottom, so the line does not loop behind the two cards.
  if (b.x < a.x + NODE_W && Math.abs(b.y - a.y) > NODE_H) {
    const down = b.y > a.y, x1 = a.x + NODE_W / 2, y1 = a.y + (down ? NODE_H : 0), x2 = b.x + NODE_W / 2, y2 = b.y + (down ? 0 : NODE_H), dy = (y2 - y1) / 2;
    return `M ${x1} ${y1} C ${x1} ${y1 + dy} ${x2} ${y2 - dy} ${x2} ${y2}`;
  }
  // To the left at about the same height: under both cards.
  if (b.x < a.x + NODE_W) {
    const low = Math.max(a.y, b.y) + NODE_H + 48;
    return `M ${a.x + NODE_W / 2} ${a.y + NODE_H} C ${a.x + NODE_W / 2} ${low} ${b.x + NODE_W / 2} ${low} ${b.x + NODE_W / 2} ${b.y + NODE_H}`;
  }
  const ax = a.x + NODE_W, ay = a.y + NODE_H / 2, by = b.y + NODE_H / 2, dx = Math.max(40, Math.abs(b.x - ax) / 2);
  return `M ${ax} ${ay} C ${ax + dx} ${ay} ${b.x - dx} ${by} ${b.x} ${by}`;
};
const cut = (s: string, n: number) => (s.length > n ? s.slice(0, n - 1) + '…' : s);

function add(url: string, at?: { x: number; y: number }) {
  const n = addNode(url, at);
  selected.value = n.id;
  probe(n);
}

function Canvas({ svg, onAdd }: { svg: any; onAdd: (at: { x: number; y: number }) => void }) {
  const [wire, setWire] = useState<{ from: string; x: number; y: number } | null>(null);
  const pointers = useRef(new Map<number, { x: number; y: number }>()), act = useRef<any>(null);
  const g = graph.value, v = g.view;
  const local = (e: { clientX: number; clientY: number }) => { const r = svg.current.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; };
  const world = (p: { x: number; y: number }, view = graph.peek().view) => ({ x: (p.x - view.x) / view.k, y: (p.y - view.y) / view.k });
  const zoom = (at: { x: number; y: number }, k: number) => { const w = world(at); k = clamp(k); setView({ x: at.x - w.x * k, y: at.y - w.y * k, k }); };
  const two = () => { const [a, b] = [...pointers.current.values()]; return { d: Math.hypot(b.x - a.x, b.y - a.y) || 1, mid: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 } }; };
  const down = (e: any) => {
    if (e.button !== 0) return;
    pointers.current.set(e.pointerId, local(e));
    svg.current.setPointerCapture(e.pointerId);
    if (pointers.current.size === 2) { const p = two(), view = graph.peek().view; act.current = { pinch: p.d, k: view.k, at: world(p.mid, view) }; setWire(null); return; }
    if (pointers.current.size > 2) return;
    const port = e.target.closest('[data-port]'), card = e.target.closest('[data-node]');
    if (port) { act.current = { wire: port.dataset.port }; setWire({ from: port.dataset.port, ...world(local(e)) }); return; }
    if (card) {
      const n = nodeOf(card.dataset.node)!, w = world(local(e));
      selected.value = n.id;
      act.current = { node: n.id, dx: w.x - n.x, dy: w.y - n.y };
      return;
    }
    act.current = { pan: local(e), from: graph.peek().view };
  };
  const move = (e: any) => {
    const a = act.current;
    if (!a || !pointers.current.has(e.pointerId)) return;
    const p = local(e);
    pointers.current.set(e.pointerId, p);
    if (a.pinch && pointers.current.size >= 2) { const t = two(), k = clamp(a.k * (t.d / a.pinch)); setView({ x: t.mid.x - a.at.x * k, y: t.mid.y - a.at.y * k, k }); }
    else if (a.wire) setWire({ from: a.wire, ...world(p) });
    else if (a.node) { const w = world(p); updateNode(a.node, { x: w.x - a.dx, y: w.y - a.dy }); }
    else if (a.pan) setView({ x: a.from.x + p.x - a.pan.x, y: a.from.y + p.y - a.pan.y, k: a.from.k });
  };
  const up = (e: any) => {
    pointers.current.delete(e.pointerId);
    const a = act.current;
    if (a?.wire && e.type === 'pointerup') {
      const hit: any = document.elementFromPoint(e.clientX, e.clientY)?.closest('[data-node]');
      if (hit && hit.dataset.node !== a.wire) addEdge(a.wire, hit.dataset.node);
    }
    if (!pointers.current.size) act.current = null;
    setWire(null);
  };
  const from = wire && nodeOf(wire.from);
  return html`<svg ref=${svg} class="g-canvas" role="group" aria-label="Node graph" onPointerDown=${down} onPointerMove=${move} onPointerUp=${up} onPointerCancel=${up}
      onWheel=${(e: any) => { e.preventDefault(); zoom(local(e), graph.peek().view.k * (e.deltaY < 0 ? 1.12 : 1 / 1.12)); }}
      onDblClick=${(e: any) => { if (!e.target.closest('[data-node]')) { const w = world(local(e)); onAdd({ x: w.x - NODE_W / 2, y: w.y - NODE_H / 2 }); } }}>
    <defs><marker id="g-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto"><path d="M0 0L10 5L0 10z"/></marker></defs>
    <g transform=${`translate(${v.x},${v.y}) scale(${v.k})`}>
      ${g.edges.map((e) => { const a = nodeOf(e.from), b = nodeOf(e.to); return a && b && html`<g key=${e.id} class="g-edge" onContextMenu=${(ev: any) => { ev.preventDefault(); deleteEdge(e.id); }}>
        <path class="hit" d=${curve(a, b)}><title>Right-click to remove the link</title></path><path class=${'line' + (e.kind === 'auto' ? ' auto' : '')} d=${curve(a, b)} marker-end="url(#g-arrow)"/></g>`; })}
      ${from && html`<path class="g-wire" d=${curve(from, { x: wire!.x, y: wire!.y - NODE_H / 2 })}/>`}
      ${g.nodes.map((n) => html`<g key=${n.id} data-node=${n.id} transform=${`translate(${n.x},${n.y})`} tabindex="0" role="button" aria-label=${`${n.label}, ${statuses.value[n.id] || 'unknown'}`}
          class=${'g-node' + (selected.value === n.id ? ' selected' : '') + (g.mainId === n.id ? ' main' : '') + (g.activeId === n.id ? ' active' : '')}
          onKeyDown=${(e: any) => { const d = ({ ArrowLeft: [-20, 0], ArrowRight: [20, 0], ArrowUp: [0, -20], ArrowDown: [0, 20] } as any)[e.key]; if (d && !e.altKey) { e.preventDefault(); updateNode(n.id, { x: n.x + d[0], y: n.y + d[1] }); } else if (e.key === 'Enter') selected.value = n.id; }}>
        <rect width=${NODE_W} height=${NODE_H} rx="3"/><circle class=${'g-dot ' + (statuses.value[n.id] || '').replace('needs sign-in', 'asks')} cx="11" cy="13" r="4"/>
        <text class="name" x="22" y="17">${cut(n.label, 17)}${g.mainId === n.id ? ' (main)' : ''}</text><text x="12" y="35">${cut(n.url || '—', 22)}</text>
        <text x="12" y="49">${n.kind}${g.activeId === n.id ? ' · active' : ''}</text><circle class="port" data-port=${n.id} cx=${NODE_W} cy=${NODE_H / 2} r="6"/></g>`)}
    </g></svg>`;
}

/** The old page's "navigate": a new tab, or a reload when the node is this page. */
async function newTab(n: Node) {
  const href = httpUrl(n);
  if (!href) return;
  setActive(n.id);
  let u: URL;
  try { u = new URL(href + '?ui=next'); } catch { return toast('That address is not valid.'); }
  if (u.host === location.host && u.protocol === location.protocol) { location.reload(); return; }
  if (location.protocol === 'https:' && u.protocol === 'http:' && !await askFirst({ title: 'Open it anyway?', text: 'This page uses HTTPS and the target plain HTTP. The browser may block it.', ok: 'Open' })) return;
  // With noopener, open() returns null even when it worked, so detach by hand and keep the blocked case visible.
  const w = window.open('about:blank', '_blank');
  if (!w) return toast('Popup blocked. Allow popups to open the node in a new tab: ' + u);
  w.opener = null; w.location.replace(u.toString());
}
async function chatHere(n: Node | null) {
  if (n && n.url !== location.host && await probe(n) !== 'online') {
    selected.value = n.id;
    return toast(statuses.peek()[n.id] === 'needs sign-in' ? `${n.label} needs sign-in: enter its access token first.` : `${n.label} cannot be reached.`);
  }
  setRemote(n && n.url !== location.host ? { url: n.url, label: n.label, scheme: wsScheme(n) } : null);
  if (n) setActive(n.id);
  session('').connect();
  if (n) { open('chat'); toast(`The main chat now talks to ${n.label}.`); }
}

function Instance({ n }: { n: Node }) {
  const [k, set] = useState(0), href = httpUrl(n)! + '?ui=next';
  return html`<div class="g-instance"><div class="row"><button class="btn quiet" onClick=${() => { viewing.value = null; }}>Back to the graph</button><b>${n.label}</b><small class="grow">${n.url}</small>
      <button class="ib" title="Reload this view" aria-label="Reload this view" onClick=${() => set(k + 1)}><${Icon} name="refresh" size=${14}/></button>
      <button class="ib" title="Open in a new tab" aria-label="Open in a new tab" onClick=${() => window.open(href, '_blank', 'noopener,noreferrer')}><${Icon} name="external" size=${14}/></button></div>
    <iframe key=${k} src=${href} title=${'Runtime ' + n.label} sandbox="allow-scripts allow-forms allow-same-origin allow-popups allow-modals"></iframe></div>`;
}
function view(n: Node) {
  const href = httpUrl(n);
  if (!href) return;
  if (location.protocol === 'https:' && href.startsWith('http:')) return toast('This page is HTTPS, so the browser blocks an embedded HTTP page. Use "New tab".');
  setActive(n.id);
  viewing.value = n.id;
}

/** Another runtime that asks for sign-in: its token, kept for this tab unless asked for longer. */
function SignIn({ n }: { n: Node }) {
  const [value, set] = useState(''), [keep, setKeep] = useState(peerKept(n.url));
  peersChanged.value;
  const state = statuses.value[n.id], held = !!peerToken(n.url), box = useRef<any>(null);
  // In a low tile the form would sit below the fold.
  useEffect(() => { if (state === 'needs sign-in') box.current?.scrollIntoView({ block: 'nearest' }); }, [state]);
  if (n.url === location.host || (state !== 'needs sign-in' && !held)) return null;
  const use = (e: any) => { e.preventDefault(); if (!value.trim()) return; setPeerToken(n.url, value.trim(), keep); set(''); statuses.value = { ...statuses.peek(), [n.id]: 'unknown' }; void probe(n); };
  return html`<form class="g-signin" ref=${box} onSubmit=${use}>
    ${state === 'needs sign-in' && html`<p class="set-hint" role="alert">${held ? 'It did not accept the token. Enter it again.' : 'It runs, but asks for sign-in. Enter its access token.'} The token is sent to ${n.url} only.</p>`}
    ${state === 'needs sign-in' && html`<div class="row"><input class="field grow" type="password" autocomplete="off" aria-label=${'Access token of ' + n.label} placeholder="Access token" value=${value} onInput=${(e: any) => set(e.target.value)}/><button class="btn main">Sign in</button></div>
      <label class="g-keep"><input type="checkbox" checked=${keep} onChange=${(e: any) => setKeep(e.target.checked)}/> Keep it in this browser (otherwise until the tab closes)</label>`}
    ${held && html`<button type="button" class="btn quiet" onClick=${() => { setPeerToken(n.url, ''); void probe(n); }}>Forget its token</button>`}</form>`;
}

function NodeForm({ n }: { n: Node }) {
  const g = graph.value, peers = peersOf(n.id), links = g.edges.filter((e) => e.from === n.id || e.to === n.id);
  const free = g.nodes.filter((o) => o.id !== n.id && !peers.includes(o));
  const here = remote.value?.url === n.url;
  return html`<section class="g-section"><h3>Selected node <small>${statuses.value[n.id] || 'not tested'}</small></h3>
    <input class="field" key=${'l' + n.id} aria-label="Label" placeholder="Label" value=${n.label} onChange=${(e: any) => updateNode(n.id, { label: e.target.value.trim() || n.label })}/>
    <input class="field" key=${'u' + n.id} aria-label="Address" placeholder="host:port" value=${n.url} onChange=${(e: any) => { updateNode(n.id, { url: normalizeUrl(e.target.value) }); probe(nodeOf(n.id)!); }}/>
    <${SignIn} key=${'s' + n.id} n=${n}/>
    <div class="row wrap"><button class="btn main" title="This runtime's full page, inside the panel" onClick=${() => view(n)}>Open</button><button class="btn" onClick=${() => newTab(n)}>New tab</button>
      <button class="btn" onClick=${() => probe(n)}>Test connection</button>
      ${here ? html`<button class="btn" onClick=${() => chatHere(null)}>Stop chatting with it</button>` : n.url !== location.host && html`<button class="btn" title="The main chat of this window talks to this runtime" onClick=${() => chatHere(n)}>Chat with it here</button>`}</div>
    <div class="row wrap"><button class="btn" disabled=${g.mainId === n.id} onClick=${() => setMain(n.id)}>${g.mainId === n.id ? 'Main node' : 'Set as main'}</button><span class="grow"></span>
      <button class="btn quiet g-danger" onClick=${async () => { if (await askFirst({ title: `Delete the node ${n.label}?`, text: 'Its links go too. The runtime itself is not touched.', ok: 'Delete', danger: true })) { deleteNode(n.id); selected.value = null; } }}>Delete</button></div>
    ${links.length > 0 && html`<div class="row wrap">${links.map((e) => { const o = nodeOf(e.from === n.id ? e.to : e.from); return o && html`<button key=${e.id} class="chip" title="Remove this link" aria-label=${'Unlink ' + o.label} onClick=${() => deleteEdge(e.id)}>${e.from === n.id ? 'to' : 'from'} ${o.label} ×</button>`; })}</div>`}
    ${free.length > 0 && html`<select class="field" aria-label="Link to another node" value="" onChange=${(e: any) => { if (e.target.value) addEdge(n.id, e.target.value); e.target.value = ''; }}><option value="">Link to…</option>${free.map((o) => html`<option key=${o.id} value=${o.id}>${o.label}</option>`)}</select>`}
  </section>`;
}

export function GraphPanel() {
  const svg = useRef<any>(null), box = useRef<any>(null);
  const [adding, setAdding] = useState<{ at?: { x: number; y: number } } | null>(null), [url, setUrl] = useState('');
  useLayoutEffect(() => { seed(); }, []);
  useEffect(() => {
    probeAll();
    const t = setInterval(() => { if (!document.hidden) probeAll(); }, 12000);
    const r = setTimeout(() => svg.current && center(svg.current), 60);
    return () => { clearInterval(t); clearTimeout(r); };
  }, []);
  const ask = (at?: { x: number; y: number }) => { setUrl(location.host); setAdding({ at }); };
  const g = graph.value, n = nodeOf(selected.value), active = nodeOf(g.activeId), s = side.value;
  const shown = viewing.value ? nodeOf(viewing.value) : null;
  const resize = (e: any) => {
    e.preventDefault();
    const right = box.current.getBoundingClientRect().right, el = e.currentTarget;
    el.setPointerCapture(e.pointerId);
    el.onpointermove = (m: any) => setSide({ ...side.peek(), width: Math.round(Math.max(200, Math.min(box.current.clientWidth - 240, right - m.clientX))) });
    el.onpointerup = el.onpointercancel = () => { el.onpointermove = null; };
  };
  return html`<div class="g-panel" ref=${box}>
    <div class="g-bar"><span class="chip g-active" title="Active runtime">${active ? `${active.label} · ${active.url}` : 'no active runtime'}</span><span class="grow"></span>
      <button class="btn" onClick=${() => ask()}><${Icon} name="plus" size=${14}/> Add</button>
      <button class="btn quiet" title="Auto-layout" onClick=${() => svg.current && autoLayout(svg.current)}>Layout</button>
      <button class="btn quiet" title="Center the view" onClick=${() => svg.current && center(svg.current)}>Center</button>
      <button class="btn quiet" title="Workflows, schedules and daemon activity" onClick=${() => open('workflows')}>Workflows${running.value > 0 && html`<span class="g-badge">${running.value}</span>`}</button>
      <button class="ib" title=${s.collapsed ? 'Show the side panel' : 'Hide the side panel'} aria-label="Toggle side panel" aria-pressed=${!s.collapsed} onClick=${() => setSide({ ...s, collapsed: !s.collapsed })}><${Icon} name="dock" size=${14}/></button></div>
    ${remote.value && html`<div class="g-remote"><span class="grow">The main chat talks to <b>${remote.value.label}</b>.</span><button class="btn" onClick=${() => chatHere(null)}>Back to this server</button></div>`}
    ${adding && html`<form class="g-add" onSubmit=${(e: any) => { e.preventDefault(); if (url.trim()) { add(url.trim(), adding.at); setAdding(null); } }} onKeyDown=${(e: any) => { if (e.key === 'Escape') { e.stopPropagation(); setAdding(null); } }}>
      <input class="field" aria-label="New node address" placeholder="host:port, for example localhost:6724" value=${url} onInput=${(e: any) => setUrl(e.target.value)} ref=${(el: any) => { if (el && !el.dataset.seen) { el.dataset.seen = '1'; setTimeout(() => { el.focus(); el.select(); }); } }}/>
      <button class="btn main">Add node</button><button type="button" class="btn quiet" onClick=${() => setAdding(null)}>Cancel</button></form>`}
    ${shown ? html`<${Instance} n=${shown}/>` : html`<div class="g-body">
      <div class="g-stage"><${Canvas} svg=${svg} onAdd=${ask}/>${!g.nodes.length && html`<p class="g-empty muted">No nodes yet. Choose Add to register a runtime. The first node becomes the main node.</p>`}</div>
      ${!s.collapsed && html`<div class="g-sash" role="separator" aria-orientation="vertical" aria-label="Resize side panel" tabindex="0" onPointerDown=${resize}
          onKeyDown=${(e: any) => { const d = e.key === 'ArrowLeft' ? 20 : e.key === 'ArrowRight' ? -20 : 0; if (d && !e.altKey) { e.preventDefault(); setSide({ ...s, width: Math.max(200, s.width + d) }); } }}></div>
        <div class="g-side scroll" style=${`--g-side:${s.width}px`}>
          ${n ? html`<${NodeForm} n=${n}/>` : html`<p class="muted">Select a node on the canvas, or choose Add.</p>`}
          ${n && html`<${Bridge} key=${n.id} from=${n}/>`}
          <section class="g-section"><h3>Nodes</h3>${g.nodes.map((o) => html`<button key=${o.id} class="g-item" aria-current=${o.id === selected.value} title=${o.url} onClick=${() => { selected.value = o.id; }}>
            <span class=${'g-dot ' + (statuses.value[o.id] || '').replace('needs sign-in', 'asks')}></span><span class="marked ell">${o.label}</span>${g.mainId === o.id && html`<small>main</small>`}${g.activeId === o.id && html`<small>active</small>`}</button>`)}
            ${!g.nodes.length && html`<p class="muted">No nodes yet.</p>`}</section>
          <details class="g-section"><summary>Tips</summary><p class="muted">Drag nodes to move them. Drag from the port on the right edge to link two. Double-click empty space to add one. Scroll or pinch to zoom. Right-click a link to remove it.</p></details>
        </div>`}
    </div>`}</div>`;
}
