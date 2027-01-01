// Extensions in the page: load, replace while running, contain failures, tell the engine what happened.
import { html, signal, Component, useEffect, useMemo } from 'mux';
import { api } from '../api.js';
import { cur, send, toast, refreshCommands } from '../app.js';
import { onEvent } from '../session.js';
import { token } from '../connection.js';
import { Icon } from './icons.js';
import { claim, release } from './parts.js';
import { SAFE, guard } from './lookguard.js';

export interface Ext {
  name: string; kind: 'extension' | 'app'; state: string; rev: string; api?: number; version?: string; description?: string; errors: string[];
  components: { id: string; module: string; slot?: string; title: string; icon?: string; match?: string[]; replaces?: string }[];
  css: string[]; themes: { id: string; name: string }[]; commands: { name: string; description: string }[]; tools: string[];
  process: boolean; program?: string; pid?: number; reports: Record<string, { ok: boolean; message: string }>; log: string[];
}
interface Entry { id: string; ext: string; comp: Ext['components'][0]; rev: string; seen: string; C: any; error: string | null }

export const exts = signal<Ext[]>([]);
export const extInfo = signal<{ enabled: boolean; templates: string[]; ready: boolean; without: string[] }>({ enabled: false, templates: [], ready: false, without: [] });
/** The words of the activity line, in the order and rhythm of the terminal. An extension may replace them at any time. */
export const thinking = signal<{ words: string[]; intervalMs: number; suffix: string }>({ words: [], intervalMs: 2000, suffix: '' });
export const registry = signal<Record<string, Entry>>({});
/** Filled in by the workspace; an extension reads and changes the layout through its host. */
export const layoutHook = { read: (): any => null, apply: (_ops: any[]): void => {} };
export const openPanel = (id: string) => dispatchEvent(new CustomEvent('mux:open-panel', { detail: id }));

export const post = (path: string, json: any = {}, thread = '') => api(path, { json }, thread);
/** Runs an action of the extensions panel; a refusal by the engine is shown, not thrown. */
export async function tell(p: Promise<any>): Promise<any> {
  try { const r = await p; if (r && r.ok === false) { toast(r.message); return null; } return r ?? true; } catch (e: any) { toast(e.message); return null; }
}

export function compose(text: string) {
  const d = cur().draft;
  d.value = d.peek() ? d.peek().replace(/\s*$/, '\n') + text : text;
  openPanel('chat');
}

// ---- what a component receives
const shared = new Map<string, any>();
const full = new Set<string>();
function connect(ext: string, on: (event: string, data: any, bytes: Uint8Array | null) => void) {
  let ws: WebSocket | null = null, done = false, timer: any;
  const waiting: string[] = [], text = new TextDecoder();
  const open = () => {
    const url = new URL(`/api/ext/${ext}/ws`, location.href), held = token();
    url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
    if (held) url.searchParams.set('token', held);
    ws = new WebSocket(url); ws.binaryType = 'arraybuffer';
    ws.onopen = () => { for (const m of waiting.splice(0)) ws!.send(m); };
    ws.onmessage = (m) => {
      if (typeof m.data === 'string') { const e = JSON.parse(m.data); if (e.event) on(e.event, e.data, null); return; }
      const n = new DataView(m.data).getUint32(0, true), e = JSON.parse(text.decode(new Uint8Array(m.data, 4, n)));
      on(e.event, e.data, new Uint8Array(m.data, 4 + n));
    };
    ws.onclose = () => { if (!done) timer = setTimeout(open, 1500); };
  };
  open();
  return { send(method: string, params?: any) { const m = JSON.stringify({ method, params }); if (ws?.readyState === 1) ws.send(m); else if (waiting.length < 32) waiting.push(m); }, close() { done = true; clearTimeout(timer); ws?.close(); } };
}
// A file dropped beside an app's drop zone must not replace the whole page with that file.
for (const type of ['dragover', 'drop']) addEventListener(type, (e: any) => { if (e.dataTransfer?.types.includes('Files') && !e.defaultPrevented) { e.preventDefault(); e.dataTransfer.dropEffect = 'none'; } });
const storage = (scope?: string) => (scope === 'session' ? sessionStorage : localStorage);
function makeHost(ext: string, comp: string) {
  const offs = new Set<() => void>(), key = (k: string) => `ext.${ext}.${comp}.${k}`;
  return {
    name: ext, component: comp,
    /** 'ext:<extension>/<event>' for what a process sends, or the type of any engine event of the open thread. */
    on(type: string, fn: (e: any) => void) {
      const off = onEvent((s, e) => {
        if (e.type === 'ext_event') { if (s.id === '' && type === `ext:${e.extension}/${e.event}`) fn({ data: e.data, base64: e.base64 }); } else if (e.type === type && s === cur()) fn(e);
      });
      offs.add(off);
      return () => { off(); offs.delete(off); };
    },
    api: (path: string, opts?: any) => api(path, opts), send: (line: string) => send(line), toast: (t: string) => toast(t, ext),
    /** Ask the app's process. A long job (a render, an export) says how long it may take. */
    call: async (method: string, params?: any, opts: { timeoutMs?: number } = {}) => (await post(`/api/ext/${ext}/call`, { method, params, ...opts })).result,
    /** A direct line to the process for pictures and high rates: on(event, data, bytes); send() needs no answer. */
    connect(on: (event: string, data: any, bytes: Uint8Array | null) => void) { const c = connect(ext, on); offs.add(c.close); return { send: c.send, close() { c.close(); offs.delete(c.close); } }; },
    /** Address of a file the process keeps in its data folder. */
    dataUrl: (path: string) => { const x = exts.peek().find((e) => e.name === ext); return `/ext/${ext}/@${x?.rev || ''}/~data/${path.split('/').map(encodeURIComponent).join('/')}`; },
    /** Address of a program shown with frame/open. */
    frameUrl: (f: { port: number; ticket: string }, path = '/') => `${location.protocol}//${location.hostname}:${f.port}/~mux/${f.ticket}?to=${encodeURIComponent(path)}`,
    compose,
    open: (panel: string) => openPanel(panel.includes('/') ? panel : `${ext}/${panel}`),
    signal(name: string, init: any) { if (!shared.has(name)) shared.set(name, signal(init)); return shared.get(name); },
    state: {
      get(k: string, d: any, scope?: string) { try { const v = storage(scope).getItem(key(k)); return v === null ? d : JSON.parse(v); } catch { return d; } },
      /** Browser storage, about 5 MB for everything. False (and one message) when it did not fit: keep files in the process. */
      set(k: string, v: any, scope?: string): boolean {
        try { storage(scope).setItem(key(k), JSON.stringify(v)); return true; } catch { if (!full.has(ext)) { full.add(ext); toast('This browser could not store it: its storage is full or blocked. It is lost when the page closes.', ext); } return false; }
      },
    },
    layout: { read: () => layoutHook.read(), apply: (ops: any[]) => layoutHook.apply(ops) },
    dispose() { for (const off of offs) off(); offs.clear(); },
  };
}

// ---- reports: the agent that wrote an app learns whether it was drawn
/** Apps opened by an agent in another thread: that thread's process waits for the report under its own revision. */
const askedBy = new Map<string, { thread: string; rev: string }>();
function report(ext: string, component: string, rev: string, ok: boolean, message = '') {
  post(`/api/ext/${ext}/report`, { component, rev, ok, message }).catch(() => {});
  const by = askedBy.get(ext);
  if (by) { askedBy.delete(ext); post(`/api/ext/${ext}/report`, { component, rev: by.rev, ok, message }, by.thread).catch(() => {}); }
}
const where = (e: any): string => { const m = /\/ext\/[^/]+\/@[^/]+\/([^\s)]+)/.exec(e?.stack || ''); return m ? `${e.message} (${m[1]})` : e?.message || String(e); };
/** import() hides the line of a syntax error; a module script tag reports it. */
function locate(url: string, e: any): Promise<string> {
  if (!(e instanceof SyntaxError)) return Promise.resolve(where(e));
  return new Promise((done) => {
    const s = document.createElement('script');
    const finish = (m: string) => { removeEventListener('error', seen); s.remove(); done(m); };
    const seen = (ev: ErrorEvent) => { if (ev.filename?.includes(url)) { ev.preventDefault(); finish(`${ev.message} (${url.split('/').pop()}:${ev.lineno})`); } };
    addEventListener('error', seen);
    s.type = 'module'; s.src = url + '?why'; s.onload = s.onerror = () => { setTimeout(finish, 30, e.message); };
    document.head.append(s);
  });
}

// ---- loading
const loading = new Map<string, string>(), links = new Map<string, HTMLLinkElement>(), claimed = new Set<string>();
async function load(x: Ext, c: Ext['components'][0]) {
  const id = `${x.name}/${c.id}`, url = `/ext/${x.name}/@${x.rev}/${c.module}`;
  loading.set(id, x.rev);
  let C: any = null, error: string | null = null;
  try {
    const m = await import(url);
    C = m.default?.component || m.default;
    if (typeof C !== 'function') throw new Error(`${c.module} must export default { component }`);
  } catch (e) { C = null; error = await locate(url, e); }
  if (loading.get(id) !== x.rev) return;
  const old = registry.peek()[id];
  // A broken edit keeps the last version that worked on screen; the message says what is wrong.
  registry.value = { ...registry.peek(), [id]: { id, ext: x.name, comp: c, rev: error && old?.C ? old.rev : x.rev, seen: x.rev, C: C || old?.C || null, error } };
  if (error) report(x.name, c.id, x.rev, false, error);
  if (c.replaces && !SAFE && !c.replaces.startsWith('tool.card') && !claimed.has(id)) { claimed.add(id); claim(c.replaces, (props: any) => replace(id, props), x.name); }
}
function replace(id: string, props: any) {
  const e = registry.value[id], Stock = props.Stock, stock = html`<${Stock} ...${props}/>`;
  return e?.C ? html`<${Mount} entry=${e} props=${props} fallback=${stock}/>` : stock;
}
function sync() {
  const want = new Set<string>(), css = new Set<string>();
  for (const x of exts.peek()) {
    if (x.state !== 'on') continue;
    // Stylesheets without "api": 1 were written for the classic page's elements and would break this one.
    if (x.api === 1 && !SAFE) for (const f of x.css) {
      const href = `/ext/${x.name}/@${x.rev}/${f}`, k = `${x.name}/${f}`, old = links.get(k);
      css.add(k);
      if (old?.getAttribute('href') === href) continue;
      const l = document.createElement('link');
      l.rel = 'stylesheet'; l.href = href; l.onload = l.onerror = () => old?.remove();
      guard(l, (why) => toast(`Its style is off until the extension changes: ${why}.`, x.name), true);
      document.head.append(l); links.set(k, l);
    }
    for (const c of x.components) {
      const id = `${x.name}/${c.id}`;
      want.add(id);
      if (registry.peek()[id]?.seen !== x.rev && loading.get(id) !== x.rev) void load(x, c);
    }
  }
  for (const [k, l] of links) if (!css.has(k)) { l.remove(); links.delete(k); }
  const gone = Object.keys(registry.peek()).filter((id) => !want.has(id));
  // What an extension keeps outside its panels (a player) hears that it was closed or turned off.
  for (const name of new Set(gone.map((id) => id.split('/')[0]))) if (!exts.peek().some((x) => x.name === name && x.state === 'on')) dispatchEvent(new CustomEvent('mux:ext-off', { detail: name }));
  for (const id of gone) {
    const part = registry.peek()[id].comp.replaces;
    loading.delete(id);
    if (part && claimed.delete(id)) release(part, id.split('/')[0]);
  }
  if (gone.length) registry.value = Object.fromEntries(Object.entries(registry.peek()).filter(([id]) => want.has(id)));
}
export async function refreshExts() {
  try {
    const r = await api('/api/ext');
    exts.value = r.extensions || [];         // first the list: "ready" with an old list would look as if everything were gone
    extInfo.value = { enabled: !!r.enabled, templates: r.templates || [], ready: true, without: r.withoutTools || [] };
    const t = r.thinking;
    if (t?.words?.length && JSON.stringify(t) !== JSON.stringify(thinking.peek())) thinking.value = t;
    sync();
  } catch { extInfo.value = { ...extInfo.peek(), ready: true }; }
}

let again: any;
export function startExts() {
  onEvent(async (s, e) => {
    if (e.type === 'ui_apps_changed' && s.id === '') { clearTimeout(again); again = setTimeout(() => { void refreshExts(); void refreshCommands(); }, 60); }
    else if (e.type === 'app_open') {
      if (s.id !== '') {                   // each thread is its own process: the main one serves the page, so it loads the app too
        askedBy.set(e.name, { thread: s.id, rev: e.rev });
        await tell(post(`/api/ext/${e.name}/reload`));
      }
      await refreshExts();
      if (e.component) openPanel(`${e.name}/${e.component}`);
    } else if (e.type === 'ext_layout') layoutHook.apply(e.ops || []);
    else if (e.type === 'replay_end') {
      if (s.id === '') void refreshExts();
      // Panels an extension opened before this page's history begins.
      api('/api/ext/panels', {}, s.id).then((list) => { if (Array.isArray(list)) s.decl.value = Object.fromEntries(list.map((p: any) => [p.extension + '/' + p.id, p])); }, () => {});
    } else if (e.type === 'ext_panel' && e.op === 'open' && s === cur()) openPanel(e.extension + '/' + e.id);
  });
}

// Errors in event handlers and promises do not reach a boundary; name the extension they came from.
const blame = (e: any) => { const m = /\/ext\/([^/]+)\/@/.exec(e?.stack || ''); if (m) toast(where(e), m[1]); };
addEventListener('error', (e) => blame(e.error));
addEventListener('unhandledrejection', (e) => blame(e.reason));

// ---- drawing
class Boundary extends Component<any, { error: any }> {
  state = { error: null as any };
  componentDidCatch(error: any) { this.setState({ error }); this.props.onError(where(error)); }
  componentDidMount() { if (!this.state.error) this.props.onReady(); }
  render() { return this.state.error ? this.props.fallback(where(this.state.error), () => this.setState({ error: null })) : (this.props.children as any); }
}
export function Failure({ name, message, retry }: { name: string; message: string; retry: () => void }) {
  return html`<div class="failure" role="alert"><p><${Icon} name="alert"/> <strong>${name}</strong> stopped with an error. The rest of Mux keeps running.</p>
    <pre>${message}</pre><div class="row wrap"><button class="btn" onClick=${retry}>Reload it</button>
      <button class="btn" onClick=${() => compose(`The extension "${name}" fails in the web UI: ${message}\nPlease fix it.`)}>Ask the agent to fix it</button>
      <button class="btn quiet" onClick=${() => tell(post(`/api/ext/${name}/enable`, { on: false }))}>Turn off</button></div></div>`;
}
/** One mounted contribution: its own host, its own error boundary. fallback replaces the failure card where a stock part exists. */
export function Mount({ entry, props, fallback }: { entry: Entry; props?: any; fallback?: any }) {
  const host = useMemo(() => makeHost(entry.ext, entry.comp.id), [entry.ext, entry.comp.id, entry.rev]);
  useEffect(() => () => host.dispose(), [host]);
  const reload = () => tell(post(`/api/ext/${entry.ext}/reload`));
  if (!entry.C) return fallback || html`<${Failure} name=${entry.ext} message=${entry.error} retry=${reload}/>`;
  return html`<${Boundary} key=${entry.rev} onReady=${() => !entry.error && report(entry.ext, entry.comp.id, entry.rev, true)}
      onError=${(m: string) => report(entry.ext, entry.comp.id, entry.rev, false, m)}
      fallback=${(m: string, retry: () => void) => fallback || html`<${Failure} name=${entry.ext} message=${m} retry=${retry}/>`}>
    <${entry.C} ...${props} host=${host}/><//>`;
}
const bySlot = (slot: string) => Object.values(registry.value).filter((e) => e.comp.slot === slot && e.C).sort((a, b) => (a.id < b.id ? -1 : 1));
export const Slot = ({ name }: { name: string }) => html`${bySlot(name).map((e) => html`<${Mount} key=${e.id} entry=${e} fallback=${html`<span class="chip bad" title="This control failed to load">${e.ext}</span>`}/>`)}`;

const hits = (tool: string) => (p: string) => (p.endsWith('*') ? tool.startsWith(p.slice(0, -1)) : tool === p);
/** The extension card for a tool, if one is installed: the last one by name wins. */
export function toolCard(tool: string): Entry | null {
  const all = Object.values(registry.value).filter((e) => e.C && ((e.comp.slot === 'tool.card' && e.comp.match?.some(hits(tool)))
    || (e.comp.replaces?.startsWith('tool.card') && hits(tool)(e.comp.replaces.slice(10) || '*'))));
  return all.sort((a, b) => (a.id < b.id ? -1 : 1)).pop() || null;
}

/** A panel that belongs to an extension, in whatever state the extension is. */
export function ExtPanel({ id }: { id: string }) {
  const entry = registry.value[id], name = id.split('/')[0], x = exts.value.find((e) => e.name === name);
  if (entry) return html`${entry.error && entry.C && html`<p class="note error ext-stale">The last change does not load: ${entry.error}</p>`}<${Mount} entry=${entry}/>`;
  const known = x?.components.some((c) => `${name}/${c.id}` === id);
  if (!extInfo.value.ready || (known && x!.state === 'on')) return html`<div class="blank"><p class="muted">Loading…</p></div>`;
  const turnOn = () => tell(x!.kind === 'app' ? post(`/api/apps/${name}/open`) : post(`/api/ext/${name}/enable`, { on: true, trust: x!.state === 'untrusted' }));
  return html`<div class="blank"><p>${!x ? `${name} is not installed.` : known ? `${name} is not running.` : `${name} has no panel open right now.`}</p>
    ${x?.state === 'untrusted' && x.program && html`<p class="muted">It runs this on your computer:</p><pre>${x.program}</pre>`}
    <div class="row">${known && x!.state !== 'on' && html`<button class="btn main" onClick=${turnOn}>${x!.state === 'untrusted' ? 'Trust and turn on' : 'Turn on'}</button>`}<button class="btn" onClick=${() => openPanel('extensions')}>Extensions</button></div></div>`;
}

const later = signal<string[]>([]);
/** Above the message box: slot components, and one card per new extension when a sandbox or gate wants the user's yes. */
export function Above() {
  const waiting = exts.value.filter((x) => x.state === 'waiting' && !later.value.includes(x.name));
  return html`<${Slot} name="composer.above"/>${waiting.map((x) => html`<div class="turn-on" key=${x.name}><${Icon} name="puzzle"/><span class="grow"><b>${x.name}</b> ${x.description || 'A new extension.'} It wants to run in this page.</span>
    <button class="btn quiet" onClick=${() => { later.value = [...later.value, x.name]; }}>Not now</button><button class="btn main" onClick=${() => tell(post(`/api/apps/${x.name}/open`))}>Turn it on</button></div>`)}`;
}
