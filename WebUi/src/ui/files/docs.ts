// The open files and their unsaved text. This lives outside every component, so moving or closing a panel cannot
// lose an edit; unsaved text is also written to the browser's storage, so a reload cannot either.
import { signal } from 'mux';
import { ask } from '../pop.js';
import { api } from '../../api.js';
import { current, toast, stored } from '../../app.js';
import { onEvent } from '../../session.js';
import { authFetch, baseName, encPath, fileText, lookup, sandboxRel, download, fileUrl, resetIndex, type Meta } from './common.js';

export interface Doc {
  id: string; kind: 'file' | 'url'; name: string;
  meta?: Meta; rel?: string | null;
  mode: 'view' | 'edit';
  /** The text on disk when it was read, and the text being edited. */
  base?: string; text?: string;
  dirty: boolean; editable: boolean; why?: string; bom?: boolean;
  loading?: boolean; error?: string; saving?: boolean; status?: string;
  /** The file on disk is no longer the one the edit started from. */
  stale?: 'changed' | 'deleted' | null;
  compare?: string | null;
  version: number; auto?: boolean;
}

const MAX_TABS = 12;
const TEXTUAL = ['text', 'json', 'markdown', 'html', 'table'];
export const isText = (d: Doc) => !!d.meta && (TEXTUAL.includes(d.meta.kind) || /\.svg$/i.test(d.name));

const map = new Map<string, Doc>();
export const version = signal(0);
export const order = signal<string[]>([]);
export const active = signal<string>('');
export const doc = (id: string) => map.get(id);
export const activeDoc = () => (version.value, map.get(active.value));
export const dirtyDocs = () => [...map.values()].filter((d) => d.dirty);
const bump = () => { version.value++; };
export function set(d: Doc, patch: Partial<Doc>) { Object.assign(d, patch); bump(); }

const saved = stored<{ id: string; kind: 'file' | 'url'; mode: 'view' | 'edit' }[]>('files.tabs', []);
const savedActive = stored<string>('files.active', '');
function remember() {
  saved.value = order.peek().map((id) => map.get(id)!).filter(Boolean).map((d) => ({ id: d.id, kind: d.kind, mode: d.mode }));
  savedActive.value = active.peek();
}

// ---- drafts: one storage key per file, written while typing
const DRAFT = 'muxui.draft:';
let warned = false;
const pending = new Map<string, any>();
function writeDraft(d: Doc) {
  clearTimeout(pending.get(d.id));
  pending.delete(d.id);
  try {
    if (d.dirty) localStorage.setItem(DRAFT + d.id, JSON.stringify({ text: d.text, base: d.base, bom: d.bom, rel: d.rel }));
    else localStorage.removeItem(DRAFT + d.id);
  } catch {
    if (!warned) { warned = true; toast('This browser cannot keep a copy of unsaved changes. Save before you reload.'); }
  }
}
const readDraft = (id: string): { text: string; base: string; bom?: boolean; rel?: string | null } | null => {
  try { const v = JSON.parse(localStorage.getItem(DRAFT + id) || 'null'); return v && typeof v.text === 'string' ? v : null; } catch { return null; }
};
export function edited(d: Doc, text: string) {
  d.text = text;
  const dirty = text !== d.base;
  if (dirty !== d.dirty) { d.dirty = dirty; d.status = ''; bump(); }
  clearTimeout(pending.get(d.id));
  pending.set(d.id, setTimeout(() => writeDraft(d), 250));
}
// Every unsaved text is written again when the page goes: another tab may have removed a copy of the same file.
const flush = () => { dirtyDocs().forEach(writeDraft); };
addEventListener('pagehide', flush);
addEventListener('beforeunload', (e) => { flush(); if (dirtyDocs().length) { e.preventDefault(); e.returnValue = ''; } });

// ---- reading
async function readDisk(d: Doc): Promise<{ text: string; truncated: boolean }> {
  if (d.rel != null) {
    const r = await api('/api/read/sandbox/' + encPath(d.rel));
    return { text: r.content ?? '', truncated: !!r.truncated };
  }
  return fileText(d.meta!.path);
}
/** serve drops a byte-order mark when it reads; keep it when the file had one. */
async function hasBom(path: string) {
  try {
    const r = await authFetch('/api/file?path=' + encodeURIComponent(path), { Range: 'bytes=0-2' });
    const b = new Uint8Array(await r.arrayBuffer());
    return b[0] === 0xef && b[1] === 0xbb && b[2] === 0xbf;
  } catch { return false; }
}

export async function load(d: Doc) {
  if (d.kind !== 'file') return;
  set(d, { loading: !d.meta, error: '' });
  const meta = await lookup(d.meta?.path || d.id, true);
  if (!meta) {
    if (d.dirty) return set(d, { loading: false, stale: 'deleted' });
    return set(d, { loading: false, error: 'The file is not there any more, or may not be shown.' });
  }
  d.meta = meta; d.name = meta.name;
  d.rel = await sandboxRel(meta.path);
  if (!isText(d)) return set(d, { loading: false, editable: false, why: 'Not a text file', version: d.version + 1 });
  try {
    const [disk, config, bom] = await Promise.all([readDisk(d), api('/api/config'), hasBom(meta.path)]);
    const why = !config.serve?.editable ? 'Read-only: serve.editable is off' : d.rel == null ? 'Read-only: outside the sandbox'
      : disk.truncated ? 'Read-only: large file, only the start is shown' : disk.text.includes('\ufffd') ? 'Read-only: not UTF-8 text' : '';
    Object.assign(d, { editable: !why, why, loading: false });
    if (d.dirty) set(d, { stale: disk.text === d.base ? null : 'changed' });
    else if (disk.text !== d.base || d.text == null) set(d, { base: disk.text, text: disk.text, bom, stale: null, version: d.version + 1 });
    else set(d, { stale: null, bom });
  } catch (e: any) {
    // Serve refuses binary content whatever the name says.
    set(d, { loading: false, editable: false, why: e.message, ...(d.dirty ? {} : { error: /binary/i.test(e.message) ? '' : e.message, meta: /binary/i.test(e.message) ? { ...meta, kind: 'binary' } : meta }) });
  }
}

function add(d: Doc) {
  map.set(d.id, d);
  let ids = [...order.peek(), d.id];
  // The oldest tab without unsaved text makes room; one with unsaved text is never dropped.
  while (ids.length > MAX_TABS) {
    const i = ids.findIndex((id) => id !== d.id && id !== active.peek() && !map.get(id)?.dirty);
    if (i < 0) break;
    map.delete(ids[i]);
    ids.splice(i, 1);
  }
  order.value = ids;
}

export function select(id: string) {
  active.value = id;
  const d = map.get(id);
  if (d) { d.auto = false; bump(); void load(d); }
  remember();
}

/** Open a file (sandbox-relative or absolute) and bring the workspace panel up. */
export async function showFile(path: string, mode: 'view' | 'edit' = 'view') {
  if (await openFile(path, mode)) panelHook.show(true);
}

export function setMode(d: Doc, mode: 'view' | 'edit') { set(d, { mode, auto: false }); remember(); }

/** Open a file by absolute or sandbox-relative path. auto = opened by Follow, not by the user. */
export async function openFile(path: string, mode: 'view' | 'edit' = 'view', auto = false): Promise<boolean> {
  const meta = await lookup(path, true);
  if (!meta) { if (!auto) toast('The file is not there, or may not be shown.'); return false; }
  if (meta.kind === 'binary' && !auto) { download(fileUrl(meta.path, true)); return false; }
  const id = meta.path;
  let d = map.get(id);
  if (!d) {
    d = { id, kind: 'file', name: meta.name, meta, mode, dirty: false, editable: false, version: 0, auto };
    add(d);
  } else if (!auto) d.mode = mode;
  // Follow never takes the screen from a file being edited.
  const at = map.get(active.peek());
  if (!auto || !at || !(at.dirty || at.mode === 'edit') || at.id === id) { active.value = id; d.auto = auto; }
  remember();
  bump();
  await load(d);
  return true;
}

export function openUrl(url: string) {
  const id = 'url:' + url;
  if (!map.has(id)) add({ id, kind: 'url', name: url.replace(/^https?:\/\//, '').slice(0, 40), mode: 'view', dirty: false, editable: false, version: 0 });
  active.value = id;
  remember();
  bump();
}

/** What was typed into the address bar: a web address, a file address of this server, or a path. */
export async function openAddress(input: string) {
  const t = input.trim();
  if (!t) return;
  if (/^(https?|data|blob):/i.test(t)) return openUrl(t);
  const served = /^\/api\/(?:download|read)\/sandbox\/([^?]+)/.exec(t) || /^\/api\/file\?path=([^&]+)/.exec(t);
  if (served) return void openFile(decodeURIComponent(served[1]));
  if (await lookup(t, true)) return void openFile(t);
  if (t.startsWith('/')) return openUrl(t);
  if (/^[\w-]+(\.[\w-]+)+(:\d+)?([/?#].*)?$/.test(t) && !t.includes('\\')) return openUrl('https://' + t);
  toast('No such file: ' + t);
}

export async function close(id: string, discard = false): Promise<boolean> {
  const d = map.get(id);
  if (!d) return true;
  if (d.dirty && !discard && !await ask({ title: 'Discard the changes?', text: `${d.name} has changes that are not saved.`, ok: 'Discard', danger: true })) return false;
  // Only a tab that had unsaved text touches the stored copy: it may belong to another browser tab.
  if (d.dirty) { d.dirty = false; writeDraft(d); }
  clearTimeout(pending.get(id));
  const ids = order.peek().filter((x) => x !== id), at = order.peek().indexOf(id);
  map.delete(id);
  order.value = ids;
  if (active.peek() === id) { active.value = ids[Math.min(at, ids.length - 1)] || ''; const n = map.get(active.peek()); if (n) void load(n); }
  remember();
  bump();
  return true;
}

export function revert(d: Doc) {
  d.dirty = false; d.text = undefined; d.base = undefined; d.stale = null; d.compare = null;
  writeDraft(d);
  return load(d);
}

/** Save. Unless forced, the disk is read first: a file that changed since it was opened is not overwritten. */
export async function save(d: Doc, force = false) {
  if (!d.editable || d.saving || (!d.dirty && !force)) return;
  const text = d.text!;
  set(d, { saving: true, status: 'Saving…' });
  try {
    if (!force) {
      let disk: string | null = null;
      try { disk = (await readDisk(d)).text; } catch (e: any) { if (!/not found/i.test(e.message)) throw e; }
      if (disk === null) return set(d, { saving: false, status: '', stale: 'deleted' });
      if (disk !== d.base && disk !== text) return set(d, { saving: false, status: '', stale: 'changed' });
    }
    const r = await api('/api/save/sandbox/' + encPath(d.rel!), { json: { content: (d.bom ? '\ufeff' : '') + text } });
    d.base = text;
    d.dirty = d.text !== text;
    writeDraft(d);
    resetIndex();
    set(d, { saving: false, stale: null, compare: null, status: `Saved ${r.sizeBytes} bytes at ${new Date().toLocaleTimeString()}` });
  } catch (e: any) { set(d, { saving: false, status: 'Save failed: ' + e.message }); toast('Save failed: ' + e.message); }
}

export async function compare(d: Doc) {
  try { set(d, { compare: (await readDisk(d)).text, mode: 'edit' }); } catch (e: any) { toast(e.message); }
}

// ---- follow the agent: open what it writes (serve reports file changes made during tool calls)
const OLD = 'muxWorkspace.v1';
const oldState = (): any => { try { return JSON.parse(localStorage.getItem(OLD) || '{}') || {}; } catch { return {}; } };
export const follow = signal<boolean>(!!oldState().follow);
export function setFollow(v: boolean) {
  follow.value = v;
  try { localStorage.setItem(OLD, JSON.stringify({ ...oldState(), follow: v })); } catch { /* storage blocked */ }
}
/** Brings the workspace panel up; set by the panel. byUser = the user asked for it, so it may take the focus. */
export const panelHook: { show: (byUser: boolean) => void } = { show: () => {} };

let timer: any;
onEvent((s, e) => {
  if (e.type !== 'file_changed' || !e.path) return;
  resetIndex();
  dispatchEvent(new CustomEvent('mux:files-changed'));
  const open = map.get(e.path);
  // Open tabs stay true to the disk; one with unsaved text is only marked.
  if (open) {
    // A page or drawing the agent just rewrote is shown as text until its tab is clicked: nothing runs unasked.
    if (open.meta?.kind === 'html' || /\.svg$/i.test(open.name)) open.auto = true;
    setTimeout(() => void load(open), 300);
  }
  if (s.id !== current.peek() || !follow.peek() || e.change === 'deleted') return;
  clearTimeout(timer);
  timer = setTimeout(async () => { if (await openFile(e.path, map.get(e.path)?.mode || 'view', true)) panelHook.show(false); }, 400);
});

// ---- what was open before the reload, unsaved text included
(function restore() {
  const list = saved.peek().filter((t) => typeof t?.id === 'string');
  try {
    for (let i = 0; i < localStorage.length; i++) {
      const k = localStorage.key(i)!;
      if (k.startsWith(DRAFT) && !list.some((t) => t.id === k.slice(DRAFT.length))) list.push({ id: k.slice(DRAFT.length), kind: 'file', mode: 'edit' });
    }
  } catch { /* storage blocked */ }
  for (const t of list) {
    if (t.kind === 'url') { map.set(t.id, { id: t.id, kind: 'url', name: t.id.slice(4).replace(/^https?:\/\//, '').slice(0, 40), mode: 'view', dirty: false, editable: false, version: 0 }); continue; }
    const d: Doc = { id: t.id, kind: 'file', name: baseName(t.id), mode: t.mode, dirty: false, editable: false, version: 0 };
    const draft = readDraft(t.id);
    if (draft) Object.assign(d, { text: draft.text, base: draft.base, bom: draft.bom, rel: draft.rel, editable: draft.rel != null, dirty: true, mode: 'edit', meta: { path: t.id, name: d.name, size: 0, mtime: '', mime: '', kind: 'text' } });
    map.set(t.id, d);
  }
  order.value = list.map((t) => t.id);
  active.value = map.has(savedActive.peek()) ? savedActive.peek() : order.peek()[0] || '';
  const unsaved = dirtyDocs();
  if (unsaved.length) setTimeout(() => toast(`Unsaved changes are still here: ${unsaved.map((d) => d.name).join(', ')}. See the file editor panel.`), 1200);
})();
