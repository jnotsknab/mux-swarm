// State shared by the whole page: the threads, the one on screen, saved sessions, toasts and settings.
import { signal, effect } from 'mux';
import { api } from './api.js';
import { Session, onEvent, type Item } from './session.js';
import { connection } from './connection.js';
import { seat } from './ui/faces.js';

export const stored = <T>(key: string, initial: T) => {
  let v = initial;
  try { const s = localStorage.getItem('muxui.' + key); if (s !== null) v = JSON.parse(s); if (initial !== null && (v === null || typeof v !== typeof initial || Array.isArray(v) !== Array.isArray(initial))) v = initial; } catch { /* storage blocked */ }
  const sig = signal<T>(v);
  sig.subscribe((x) => { try { localStorage.setItem('muxui.' + key, JSON.stringify(x)); } catch { /* storage blocked */ } });
  return sig;
};

export const threads = signal<{ id: string; agent: string; name: string | null }[]>([]);
export const maxThreads = signal(3);
export const current = stored<string>('thread', '');
export const sessions = signal<any[]>([]);
export const agents = signal<any[]>([]);
export const commands = signal<any[]>([]);
export const status = signal<any>({});
export const config = signal<any>({});
export const health = signal<any>({});
export const pins = stored<string[]>('pins', []);
export const names = stored<Record<string, string>>('names', {});

const map = new Map<string, Session>();
export const mapVersion = signal(0);
export function session(id: string): Session {
  let s = map.get(id);
  if (!s) { s = new Session(id); map.set(id, s); queueMicrotask(() => { mapVersion.value++; }); }
  return s;
}
export const cur = () => session(current.value);

let toastId = 0;
export const toasts = signal<any[]>([]);
export function toast(text: string, from?: string) {
  const t = { id: ++toastId, text, from };
  toasts.value = [...toasts.peek().slice(-3), t];
  setTimeout(() => { toasts.value = toasts.peek().map((x) => (x.id === t.id ? { ...x, leaving: true } : x)); }, 5200);
  setTimeout(() => { toasts.value = toasts.peek().filter((x) => x.id !== t.id); }, 5500);
}
/** One quiet notice about a change the agent made, with a way back: in the bottom line, where it covers nothing (on a phone,
 *  which has none, as a toast). A later one takes its place. */
export function notice(text: string, label: string, run: () => void) {
  const id = ++toastId, drop = () => { toasts.value = toasts.peek().filter((x) => x.id !== id); };
  toasts.value = [...toasts.peek().filter((x) => !x.act), { id, text, act: { label, run: () => { drop(); run(); } } }];
  setTimeout(drop, 30000);
}
const fail = (e: any) => toast(String(e?.message || e));

export function send(line: string, s: Session = cur()): boolean {
  // Serve hands the next line to whoever asked: a command would become the answer.
  if (line.startsWith('/') && asking(s)) return false;
  return deliver(line, s);
}
/** True, and says so, while the agent waits for an answer. */
export function asking(s: Session): boolean {
  if (!s.ask.peek()) return false;
  toast('The agent has a question. Answer or cancel it first.');
  return true;
}
function deliver(line: string, s: Session): boolean {
  if (s.send(line)) return true;
  toast('Not connected. Trying again.');
  return false;
}

/** Answer a question, once: a second line would wait in serve and answer the agent's next question. What comes right
 *  after an answer was meant for the old card too: the rest of a double click, a key pressed again. */
export function answer(it: Item, lines: string | string[], s: Session): boolean {
  if (it.sent.peek() || it.answer.peek() != null || Date.now() - s.answeredAt < 500) return false;
  for (const line of [lines].flat()) if (!deliver(line, s)) return false; else { it.sent.value = true; s.answeredAt = Date.now(); }
  return true;
}

export async function refreshThreads() {
  const r = await api('/api/threads');
  if (!Array.isArray(r?.items)) return;
  maxThreads.value = r.max;
  seat(r.items.map((t: any) => t.id));
  threads.value = r.items;
  r.items.forEach((t: any) => session(t.id));
  for (const [id, s] of map) if (id && !r.items.some((t: any) => t.id === id)) { s.close(); map.delete(id); mapVersion.value++; }
  if (current.peek() && !r.items.some((t: any) => t.id === current.peek())) current.value = '';
}
export async function refreshStatus() {
  const id = current.peek();
  const s = await api('/api/status', {}, id);
  if (id === current.peek()) status.value = s;
  const sess = session(id);
  sess.info.value = s;
  if (!sess.agent.peek() && s.agent) sess.agent.value = s.agent;
}
export async function refreshSessions() { sessions.value = (await api('/api/sessions')).items || []; }

export async function refreshCommands() { try { commands.value = (await api('/api/commands')).items || []; } catch { /* older server */ } }

export async function newThread(agent?: string) {
  try {
    const r = await api('/api/threads', { method: 'POST', json: agent ? { agent } : {} });
    if (r.warning) toast(r.warning);
    await refreshThreads();
    open(r.thread.id);
    return r.thread.id as string;
  } catch (e) { fail(e); return null; }
}
export async function closeThread(id: string) {
  try { await api('/api/threads/' + id, { method: 'DELETE' }); if (current.peek() === id) open(''); await refreshThreads(); } catch (e) { fail(e); }
}
export async function renameThread(id: string, name: string) {
  try { await api('/api/threads/' + id, { method: 'PATCH', json: { name } }); await refreshThreads(); } catch (e) { fail(e); }
}
export function open(id: string) {
  current.value = id;
  const s = session(id);
  s.unread.value = false;
  refreshStatus().catch(() => {});
}

/** Run a command that needs no open session first, or one that does. */
export async function resume(name: string, inNewThread = false) {
  try {
    const d = await api('/api/sessions/' + encodeURIComponent(name));
    if (d && d.resumable === false) return toast('Only single-agent sessions can be resumed.');
  } catch { /* let /resume decide */ }
  if (inNewThread) {
    const id = await newThread();
    if (!id) return;
    const s = session(id);
    const wait = () => (s.conn.peek() === 'open' ? send('/resume ' + name, s) : setTimeout(wait, 300));
    setTimeout(wait, 600);
    return;
  }
  send('/resume ' + name);
}

let timer: any;
export function start() {
  const load = () => {
    api('/api/agents').then((a) => { if (Array.isArray(a)) agents.value = a; }).catch(() => {});
    void refreshCommands();
    api('/api/config').then((c) => { config.value = c; }).catch(() => {});
    api('/api/health').then((c) => { health.value = c; }).catch(() => {});
    refreshThreads().catch(() => {});
    refreshSessions().catch(() => {});
    refreshStatus().catch(() => {});
  };
  let started = false;
  effect(() => {
    if (connection.value !== 'connected') return;
    if (!started) { started = true; session(''); queueMicrotask(load); } else queueMicrotask(load);
  });
  let n = 0;
  timer = setInterval(() => {
    if (connection.peek() !== 'connected' || document.hidden) return;
    refreshStatus().catch(() => {});
    refreshThreads().catch(() => {});
    if (++n % 5 === 0) refreshSessions().catch(() => {});
  }, 3000);
  onEvent((s, e) => {
    if (s.id !== current.peek()) return;
    if (e.type === 'ext_toast') toast(e.text, e.extension);
    if (e.type === 'prompt' || e.type === 'model_changed') { refreshStatus().catch(() => {}); if (e.type === 'prompt') refreshSessions().catch(() => {}); }
  });
  effect(() => {
    const id = current.value;
    mapVersion.value;
    for (const [k, s] of map) s.visible = k === id;
  });
  return () => clearInterval(timer);
}
