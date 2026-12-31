// What the file parts share: addresses, lookups in the sandbox, the fuzzy index and the small actions on a path.
import { token, expired } from '../../connection.js';
import { api } from '../../api.js';
import { toast, cur } from '../../app.js';
import { addSettings } from '../../prefs.js';

addSettings('editor', 'Editor and files', 60, [
  { key: 'editorTheme', label: 'Editor theme', hint: 'Auto follows the colours of the page.', def: 'auto', options: [['auto', 'Match the page'], ['vs-dark', 'Dark'], ['vs', 'Light']] },
  { key: 'fileChips', label: 'File chips and image previews', hint: 'File paths in replies become chips (preview, download, copy path); images are shown.', def: true },
]);

export const encPath = (p: string) => String(p).split(/[\\/]/).map(encodeURIComponent).join('/');
export const baseName = (p: string) => String(p).split(/[\\/]/).filter(Boolean).pop() || String(p);
export const size = (n: number) => (n < 1024 ? n + ' B' : n < 1048576 ? (n / 1024).toFixed(1) + ' KB' : (n / 1048576).toFixed(1) + ' MB');

/** For addresses a browser loads by itself (img, frame, download link): those cannot send the header. */
export function authUrl(path: string): string {
  const t = token();
  return t ? path + (path.includes('?') ? '&' : '?') + 'token=' + encodeURIComponent(t) : path;
}
export const fileUrl = (path: string, download = false) => authUrl('/api/file?path=' + encodeURIComponent(path) + (download ? '&as=download' : ''));

export async function authFetch(path: string, headers: Record<string, string> = {}): Promise<Response> {
  const t = token();
  const r = await fetch(path, { headers: t ? { ...headers, Authorization: `Bearer ${t}` } : headers, cache: 'no-store' });
  if (r.status === 401) expired();
  return r;
}
/** At most this much of a file is read for the page. */
export const MAX_READ = 1_500_000;
export async function fileText(path: string): Promise<{ text: string; truncated: boolean }> {
  const r = await authFetch('/api/file?path=' + encodeURIComponent(path), { Range: `bytes=0-${MAX_READ - 1}` });
  if (r.status === 416) return { text: '', truncated: false };   // empty file
  if (!r.ok) throw new Error(r.status === 404 ? 'File not found' : r.statusText);
  const total = Number(r.headers.get('content-range')?.split('/')[1] || 0);
  return { text: await r.text(), truncated: total > MAX_READ };
}

export interface Meta { path: string; name: string; size: number; mtime: string; mime: string; kind: string }
const metas = new Map<string, { at: number; p: Promise<Meta | null> }>();
/** The server's word on a path (absolute, or relative to the sandbox); null when it is not there or not servable.
 *  A miss is asked again after a few seconds: a path is often named before the file exists. */
export function lookup(path: string, fresh = false): Promise<Meta | null> {
  let hit = metas.get(path);
  if (!hit || fresh) {
    const p = authFetch('/api/file/meta?path=' + encodeURIComponent(path)).then((r) => (r.ok ? r.json() : null), () => null);
    hit = { at: Date.now(), p };
    metas.set(path, hit);
    const mine = hit;
    void p.then((m) => { if (!m) setTimeout(() => { if (metas.get(path) === mine) metas.delete(path); }, 5000); });
  }
  return hit.p;
}

const rels = new Map<string, Promise<string | null>>();
let root = '';   // the sandbox folder, once a file in it has been resolved
/** Where an absolute path lies inside the sandbox (only sandbox files can be edited), or null. The server resolves a
 *  relative path against the sandbox, so the right tail of the path is the one that resolves to the same file. */
export function sandboxRel(abs: string): Promise<string | null> {
  let p = rels.get(abs);
  if (!p) {
    p = (async () => {
      if (root && abs.startsWith(root)) return abs.slice(root.length).replace(/\\/g, '/');
      const parts = abs.split(/[\\/]/).filter(Boolean);
      for (let i = 1; i < parts.length; i++) {
        const rel = parts.slice(i).join('/'), m = await lookup(rel);
        if (m && m.path === abs) {
          if (abs.replace(/\\/g, '/').endsWith(rel)) root = abs.slice(0, abs.length - rel.length);
          return rel;
        }
      }
      return null;
    })();
    rels.set(abs, p);
  }
  return p;
}

export function copyText(text: string, done = 'Path copied.') {
  const ok = () => toast(done);
  if (navigator.clipboard && window.isSecureContext) { navigator.clipboard.writeText(text).then(ok, () => toast('Copy failed.')); return; }
  // Plain http on another host has no clipboard API.
  const ta = document.createElement('textarea');
  ta.value = text; ta.style.position = 'fixed'; ta.style.opacity = '0';
  document.body.appendChild(ta); ta.select();
  try { if (document.execCommand('copy')) ok(); else toast('Copy failed.'); } catch { toast('Copy failed.'); }
  ta.remove();
}

export function download(href: string) {
  const a = document.createElement('a');
  a.href = href; a.download = ''; a.rel = 'noopener';
  document.body.appendChild(a); a.click(); a.remove();
}

/** The desktop shell can open a file with its own program; a browser cannot. */
export const canOpenNative = () => { const h = (window as any).muxHost; return !!(h && typeof h.openPath === 'function' && (h.capabilities || []).includes('openPath')); };
export const openNative = (path: string) => Promise.resolve((window as any).muxHost.openPath(path)).catch((e: any) => toast(String(e?.message || e || 'Could not open the file')));

/** Upload into a sandbox folder and attach to the message being written, as the old page did. */
export async function uploadTo(list: ArrayLike<File>, dir = 'uploads'): Promise<number> {
  const session = cur();
  let done = 0;
  for (const file of Array.from(list)) {
    const form = new FormData();
    form.append('file', file, file.name);
    try {
      const r = await api('/api/upload?dir=' + encodeURIComponent(dir), { method: 'POST', body: form }, session.id);
      if (!r.filename) throw new Error('Upload failed');
      session.files.value = [...session.files.peek(), { path: r.filename, name: r.name || file.name }];
      toast('Uploaded and attached: ' + (r.name || file.name));
      done++;
    } catch (e: any) { toast('Upload failed: ' + e.message); }
  }
  if (done) { rels.clear(); resetIndex(); dispatchEvent(new CustomEvent('mux:files-changed')); }
  return done;
}

export function mention(path: string) {
  const s = cur();
  s.draft.value += (s.draft.peek() && !s.draft.peek().endsWith(' ') ? ' ' : '') + '@' + path + ' ';
  toast('Added to the message box.');
}

// ---- fuzzy find: a bounded breadth-first index over /api/list, filled while you type
export interface Entry { name: string; path: string; isDir: boolean; size: number }
const SKIP = new Set(['.git', 'node_modules', '__pycache__', '.venv', 'venv', 'obj', 'bin', 'dist', '.cache', 'chroma-db', '.idea', '.vs']);
const MAX_DIRS = 400, MAX_ENTRIES = 8000, MAX_DEPTH = 6, TTL = 120000;
export interface Index { entries: Entry[]; dirs: number; complete: boolean; building: boolean; at: number; on: Set<() => void> }
let index: Index | null = null;
export function resetIndex() { index = null; }
export function fileIndex(onProgress?: () => void): Index {
  if (!index || (!index.building && Date.now() - index.at > TTL)) index = { entries: [], dirs: 0, complete: false, building: false, at: Date.now(), on: new Set() };
  const ix = index;
  if (!ix.complete && onProgress) ix.on.add(onProgress);
  if (!ix.complete && !ix.building) void build(ix);
  return ix;
}
async function build(ix: Index) {
  ix.building = true;
  const queue = [{ p: '', d: 0 }];
  const visit = async (node: { p: string; d: number }) => {
    let data: any;
    try { data = await api('/api/list/sandbox' + (node.p ? '/' + encPath(node.p) : '')); } catch { return; }
    ix.dirs++;
    for (const it of data.items || []) {
      if (ix.entries.length >= MAX_ENTRIES) return;
      ix.entries.push({ name: it.name, path: it.path, isDir: !!it.isDir, size: it.size || 0 });
      if (it.isDir && node.d < MAX_DEPTH && ix.dirs + queue.length < MAX_DIRS && !SKIP.has(String(it.name).toLowerCase())) queue.push({ p: it.path, d: node.d + 1 });
    }
  };
  while (queue.length && index === ix && ix.entries.length < MAX_ENTRIES) {
    await Promise.all(queue.splice(0, 5).map(visit));
    ix.on.forEach((f) => f());
  }
  ix.complete = true; ix.building = false; ix.at = Date.now();
  ix.on.forEach((f) => f());
  ix.on.clear();
}

export function fuzzyScore(query: string, target: string): number {
  if (!query) return 1;
  const q = query.toLowerCase(), t = target.toLowerCase();
  if (t.startsWith(q)) return 1000 - t.length;
  let at = 0, score = 0, streak = 0;
  for (const c of q) {
    const found = t.indexOf(c, at);
    if (found === -1) return -1;
    streak = found === at ? streak + 1 : 1;
    score += streak;
    at = found + 1;
  }
  return score;
}
export function find(entries: Entry[], q: string, max: number): Entry[] {
  const scored: [number, Entry][] = [];
  for (const e of entries) {
    const n = fuzzyScore(q, e.name), p = fuzzyScore(q, e.path);
    if (n >= 0 || p >= 0) scored.push([(n >= 0 ? n * 3 + 50 : 0) + (p >= 0 ? p : 0), e]);
  }
  return scored.sort((a, b) => b[0] - a[0]).slice(0, max).map((x) => x[1]);
}
