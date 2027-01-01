// The message box: send and steer, slash commands, file mentions and uploads, history, actions and folding away.
import { html, signal, useEffect, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { register } from './parts.js';
import { Slot } from './ext.js';
import { Popover, Menu, ask, overlayOpen } from './pop.js';
import { Pickers, ContextGauge, atMenu, leave, sure } from './pickers.js';
import { remote, remoteSocket } from './graph/remote.js';
import { shareDialog } from './export.js';
import { openStart } from './start.js';
import { copy } from './fold.js';
import { api } from '../api.js';
import { prefs } from '../prefs.js';
import { VoiceButtons, LiveLine } from './voice.js';
import { fileIndex, find, size, lookup, baseName, fileUrl } from './files/common.js';
import { openSettings } from './settings.js';
import { send, answer, asking, agents, commands, toast, cur } from '../app.js';
import { opt, onEvent, type Session } from '../session.js';

const stored = (key: string, fallback: any) => { try { return JSON.parse(localStorage.getItem(key) || 'null') ?? fallback; } catch { return fallback; } };
const keep = (key: string, value: any) => { try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* storage blocked */ } };

// ---- history: the classic page's own list, oldest first
const HISTORY = 'muxCmdHistory.v1';
const history = (): string[] => [stored(HISTORY, [])].flat().filter((x) => typeof x === 'string');
function remember(text: string) {
  const h = history();
  if (!text || h[h.length - 1] === text) return;
  h.push(text);
  keep(HISTORY, h.slice(-200));
}

// ---- folding the box away
export const collapsed = signal<boolean>(!!stored('muxComposer.v1', {}).collapsed);
export function setCollapsed(v: boolean, focus = false) {
  collapsed.value = v;
  keep('muxComposer.v1', { ...stored('muxComposer.v1', {}), collapsed: v });
  if (!v && focus) requestAnimationFrame(() => (document.querySelector('[data-mux=composer-input]') as HTMLElement | null)?.focus());
}

// ---- commands
/** Handled by the page or by the running session, so no session has to be ended for them. */
const CLIENT = new Set(['/clear-screen', '/cls', '/clear-ui', '/clear', '/copy', '/yank', '/skill', '/qc', '/exit']);
const FALLBACK_SAFE = new Set(['/compact', '/wipe', '/tokens', '/undo', '/retry']);
/** Commands the engine takes that its catalog does not list: Enter sends them instead of completing. */
const ALIASES = new Set(['/sub', '/psub', '/qc', '/exit']);

function local(session: Session, text: string): boolean {
  const cmd = text.split(/\s+/)[0].toLowerCase();
  if (cmd === '/copy' || cmd === '/yank') {
    const last = [...session.items.peek()].reverse().find((i) => i.kind === 'text');
    if (last) void copy(last.text.value, 'Copied the last reply.'); else toast('Nothing to copy yet.');
    return true;
  }
  if (cmd === '/clear-screen' || cmd === '/cls' || cmd === '/clear-ui') { session.clear(); return true; }
  // Alone it opens the panel; with a wish in a thread it goes to the main conversation, which hooks and tools belong to.
  if (text.toLowerCase() === '/onboard') { void openStart(); return true; }
  if (cmd === '/onboard' && session.id) { dispatchEvent(new CustomEvent('mux:onboard', { detail: text.slice(9) })); return true; }
  if (cmd === '/share') { shareDialog(session); return true; }
  if (cmd === '/clear') { toast('/clear is not available here. Ctrl+L clears the screen, /wipe clears the context.'); return true; }
  return false;
}
/** A command that does not run inside a session ends the session first (asking, unless that was turned off). */
async function prepare(session: Session, text: string): Promise<boolean> {
  const cmd = text.split(/\s+/)[0].toLowerCase();
  if (CLIENT.has(cmd)) return true;
  // Asked afresh: the status that is polled may be seconds old.
  let mode = String(session.info.peek().mode || 'interactive').toLowerCase();
  try { mode = String((await api('/api/status', {}, session.id)).mode || 'interactive').toLowerCase(); } catch { /* keep what is known */ }
  if (mode === 'interactive') return true;
  const known = commands.peek().find((c) => c.cmd === cmd);
  if (known ? known.inSessionSafe : FALLBACK_SAFE.has(cmd) || !commands.peek().length) return true;
  // /resume switches sessions itself; a stateless session is not saved, so it keeps the question.
  if (cmd === '/resume' && mode !== 'stateless') return true;
  if (!known && !ALIASES.has(cmd)) return true;
  if (!await sure('End the session?', `${cmd} runs outside a session. This one is ${mode === 'stateless' ? 'not saved' : 'saved and can be resumed with /resume'}.`)) return false;
  return leave(session);
}
/** Send a command the way typing it would: used by buttons and menus. */
export async function run(session: Session, text: string): Promise<boolean> {
  if (local(session, text)) return true;
  if (text === '/wipe' && !await ask({ title: 'Wipe the context?', text: 'The conversation so far is dropped from what the model sees.', ok: 'Wipe', danger: true })) return false;
  if (!await prepare(session, text)) return false;
  return send(text, session);
}

let sending = false;
export async function submit(session: Session): Promise<boolean> {
  if (sending) return false;
  const raw = session.draft.peek(), text = raw.trim();
  const files = session.files.peek();
  if (!text && !files.length) return false;
  const command = text.startsWith('/') && !text.includes('\n') && !files.length;
  // The box is free for the next message at once; what could not be sent comes back in front of what was typed since.
  const take = () => { session.draft.value = ''; session.files.value = []; };
  const giveBack = () => { const now = session.draft.peek(); session.draft.value = now ? raw.replace(/\s*$/, '\n') + now : raw; session.files.value = [...files, ...session.files.peek()]; };
  if (command && local(session, text)) { remember(text); take(); return true; }
  const full = [...files.map((f) => `[file: ${f.path}]`), text].join('\n').trim();
  let ok = false;
  sending = true;
  take();
  try {
    if (session.working.peek()) return ok = send('__STEER__ ' + full, session);
    const known = command && commands.peek().some((c) => c.cmd === text.split(/\s+/)[0].toLowerCase());
    if (known && asking(session)) return false;
    if (command && !session.ask.peek()) { if (!await prepare(session, text)) return false; }
    // Another runtime cannot be asked over HTTP; its replayed history says whether a session is open there.
    else if (session.ask.peek()) { /* the text is the answer */ }
    else if (remoteSocket(session.id) ? !session.mode.peek() : await atMenu(session)) send('/agent', session);
    const question = session.ask.peek();
    ok = question ? answer(question, full, session) : send(full, session);
    if (!ok && remoteSocket(session.id)) toast(`Not sent: ${remote.peek()!.label} is not connected. Sign in to it under Graph, or go back to this server.`);
    return ok;
  } finally { sending = false; if (ok) remember(text); else giveBack(); }
}

export async function upload(session: Session, list: FileList | File[]) {
  for (const file of Array.from(list)) {
    const form = new FormData();
    form.append('file', file, file.name);
    try {
      const r = await api('/api/upload?dir=uploads', { method: 'POST', body: form }, session.id);
      if (!r.filename) throw new Error('Upload failed');
      session.files.value = [...session.files.peek(), { path: r.filename, name: r.name || file.name }];
      toast('Attached ' + (r.name || file.name));
    } catch (e: any) { toast('Upload failed: ' + e.message); }
  }
}

/** Attach a file of the sandbox. The engine reads an absolute path, which serve knows. */
async function attach(session: Session, rel: string) {
  const m = await lookup(rel), path = m?.path || rel;
  if (!session.files.peek().some((f) => f.path === path)) session.files.value = [...session.files.peek(), { path, name: m?.name || baseName(rel) }];
}

// ---- suggestions
let skills: any[] | null = null;
/** How well typed letters match a name: the start of the word counts most, then letters that follow each other. */
export function score(query: string, target: string): number {
  if (!query) return 1;
  const q = query.toLowerCase(), t = target.toLowerCase();
  if (t.startsWith(q)) return 1000 - t.length;
  let at = 0, total = 0, streak = 0;
  for (const c of q) {
    const found = t.indexOf(c, at);
    if (found === -1) return -1;
    streak = found === at ? streak + 1 : 1;
    total += streak;
    at = found + 1;
  }
  return total;
}
interface Suggestion { key: string; label: string; text: string; from: string; value: string; file?: boolean }
const ranked = (q: string, list: [string, Suggestion][]) => list.map(([name, s]) => [score(q, name), s] as [number, Suggestion]).filter((x) => x[0] >= 0).sort((a, b) => b[0] - a[0]).map((x) => x[1]);

function useSuggestions(session: Session, value: string): Suggestion[] {
  const [, redraw] = useState(0);
  const mention = /(^|\s)@([^\s@]*)$/.exec(value);
  const skill = /^\/skill(?:\s+(\S*))?$/i.exec(value), agent = /^\/agent\s+(\S*)$/i.exec(value);
  useEffect(() => { if (skill && !skills) { skills = []; api('/api/skills', {}, session.id).then((r) => { skills = r.items || r || []; redraw((n) => n + 1); }, () => { skills = null; }); } }, [!!skill]);
  // '@' finds files anywhere in the sandbox; picking one attaches it like an upload.
  if (mention) {
    const q = mention[2], head = value.slice(0, value.length - q.length - 1);
    const ix = fileIndex(() => redraw((n) => n + 1));
    return find(ix.entries.filter((e) => !e.isDir), q, 30).map((f) => ({ key: f.path, label: '@' + f.path, text: size(f.size), from: 'file', value: head, file: true }));
  }
  if (!opt('cmdPaletteEnabled', true) || !value.startsWith('/') || value.includes('\n')) return [];
  if (agent) return ranked(agent[1], agents.value.map((a) => [a.name, { key: a.name, label: '/agent ' + a.name, text: a.role || '', from: 'agent', value: '/agent ' + a.name }]));
  if (skill && value.includes(' ')) return ranked(skill[1] || '', (skills || []).map((s: any) => [s.name, { key: s.name, label: '/skill ' + s.name, text: s.description || s.desc || '', from: 'skill', value: '/skill ' + s.name + ' ' }]));
  // A command of several words (an extension's subcommand) stays listed while its words are typed.
  if (value.includes(' ') && !commands.value.some((c) => c.cmd.includes(' ') && c.cmd.startsWith(value))) return [];
  return ranked(value.slice(1), commands.value.map((c) => [c.cmd.slice(1), { key: c.cmd, label: c.cmd, text: c.desc, from: c.scope === 'repl' ? 'menu' : 'session', value: c.cmd + ' ' }])).slice(0, 60);
}

// ---- actions
const ACTION_NAMES: Record<string, string> = { '/compact': 'Compact', '/prune': 'Prune context', '/undo': 'Undo last exchange', '/retry': 'Retry last message', '/copy': 'Copy last reply', '/wipe': 'Wipe context…' };
export const DEFAULT_ACTIONS = ['/compact', '/prune', '/undo', '/retry', '/copy'];
function Actions({ session }: { session: Session }) {
  const unread = session.logUnread.value;
  const inside = !!session.mode.value || (!!session.info.value.mode && session.info.value.mode !== 'interactive');
  const chosen = prefs.value.composerActions, list: string[] = Array.isArray(chosen) ? chosen : DEFAULT_ACTIONS;
  return html`<${Popover} class=${'pick actions' + (unread ? ' unread' : '')} label="Session actions" title="Session actions" button=${html`<${Icon} name="more" size=${16}/>`}>${(close: any) => html`<div class="pop-head">Actions</div>
    <${Menu} label="Actions" empty="No actions. Choose some in Settings." items=${[...list.map((cmd) => {
      const c = commands.value.find((x) => x.cmd === cmd), off = c?.scope === 'session' && !inside;
      return { value: cmd, label: ACTION_NAMES[cmd] || String(c?.desc || cmd).split(/\s[([]|[;.:,]\s/)[0], note: cmd, disabled: off, title: off ? 'Needs a running session' : c?.desc };
    }),  { value: ':log', label: 'Log', hint: unread ? `${unread} new warnings or errors` : 'What the engine reported' }, { value: ':clear', label: 'Clear the screen', note: 'Ctrl L' }, { value: ':choose', label: 'Choose actions', hint: 'In Settings' }]} onPick=${(v: string) => {
      close();
      if (v === ':log') dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'log' })); else if (v === ':clear') session.clear(); else if (v === ':choose') openSettings('composer'); else void run(session, v);
    }}/>`}<//>`;
}

function StockComposer({ session }: { session: Session }) {
  const el = useRef<any>(null), pick = useRef<any>(null), [sel, setSel] = useState(0), [dismissed, setDismissed] = useState('');
  const hist = useRef<{ at: number; draft: string }>({ at: -1, draft: '' }), moved = useRef(false);
  const v = session.draft.value, working = session.working.value, small = collapsed.value;
  const all = useSuggestions(session, v), list = dismissed === v ? [] : all;
  const at = list.length ? sel % list.length : 0;
  const ctrl = opt('sendOnEnter', 'enter') === 'ctrl';
  useLayoutEffect(() => { const t = el.current; if (!t || small) return; t.style.height = '0'; t.style.height = Math.min(t.scrollHeight, 220) + 'px'; }, [v, small]);
  const take = (c: Suggestion) => {
    session.draft.value = c.value; setSel(0); moved.current = false; setDismissed(c.value); el.current.focus();
    if (c.file) void attach(session, c.key);
  };
  const recall = (e: any, step: number) => {
    const h = history(), s = hist.current;
    if (v.includes('\n') || !h.length || (step > 0 && s.at < 0)) return;
    if (s.at < 0) s.draft = v;
    const next = s.at < 0 ? h.length - 1 : s.at + step;
    if (next < 0) return;
    e.preventDefault();
    s.at = next >= h.length ? -1 : next;
    session.draft.value = s.at < 0 ? s.draft : h[s.at];
    setDismissed(session.draft.peek());
  };
  const key = (e: any) => {
    if (e.isComposing || e.keyCode === 229) return;
    const open = list.length > 0, plain = !e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey;
    const sends = e.key === 'Enter' && (ctrl ? e.ctrlKey || e.metaKey : !e.shiftKey && !e.altKey);
    if (open && (e.key === 'ArrowDown' || e.key === 'ArrowUp') && !e.altKey) { e.preventDefault(); moved.current = true; setSel((at + (e.key === 'ArrowDown' ? 1 : list.length - 1)) % list.length); return; }
    if (open && e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); take(list[at]); return; }
    if (sends) {
      e.preventDefault();
      // A file suggestion is only taken when it was picked with the arrows: "cc @alice" must send.
      if (open && !e.ctrlKey && !e.metaKey && (list[at].file ? moved.current : !list.some((c) => c.value.trim() === v.trim()) && !ALIASES.has(v.trim()))) { take(list[at]); return; }
      hist.current.at = -1;
      void submit(session);
    } else if (e.key === 'Escape') {
      if (open) { e.preventDefault(); e.stopPropagation(); setDismissed(v); }
    } else if (!open && plain && e.key === 'ArrowUp') recall(e, -1);
    else if (!open && plain && e.key === 'ArrowDown') recall(e, 1);
  };
  const empty = !v.trim() && !session.files.value.length;
  const offline = session.conn.value !== 'open';
  return html`<div class=${'composer' + (small ? ' small' : '') + (working ? ' busy' : '')} data-mux="composer">
    ${small && html`<button type="button" class="cbar" aria-label="Open the message box" onClick=${() => setCollapsed(false, true)}><${Icon} name="chevron" size=${14}/><span>${working ? 'Working' : v.trim() ? v.split('\n')[0] : 'Message'}</span><kbd>/</kbd></button>
      ${working && html`<button type="button" class="btn stop" onClick=${() => session.stop()}><${Icon} name="stop" size=${14}/> Stop</button>`}`}
    ${list.length > 0 && html`<div class="suggest" role="listbox" aria-label="Suggestions">${list.map((c, i) => html`<button type="button" key=${c.key} role="option" tabindex="-1" aria-selected=${i === at} ref=${(n: any) => i === at && n?.scrollIntoView({ block: 'nearest' })} onMouseDown=${(e: any) => { e.preventDefault(); take(c); }} onClick=${() => take(c)}><b class="marked">${c.label}</b><span>${c.text}</span><small>${c.from}</small></button>`)}</div>`}
    ${session.files.value.length > 0 && html`<div class="files-strip">${session.files.value.map((f, i) => html`<span key=${f.path + i} title=${f.path}>${/\.(png|jpe?g|gif|webp|bmp|avif|svg)$/i.test(f.name) ? html`<img class="f-thumb" src=${fileUrl(f.path)} alt=""/>` : html`<${Icon} name="file" size=${14}/>`}${f.name}<button type="button" class="ib" aria-label=${'Remove ' + f.name} onClick=${() => { session.files.value = session.files.value.filter((_, j) => j !== i); }}><${Icon} name="x" size=${14}/></button></span>`)}</div>`}
    <div class="composer-body" inert=${small}>
    <${LiveLine}/>
    <button type="button" class="fold-box" title="Fold the message box away (Ctrl+Shift+Space)" aria-label="Fold the message box away" onClick=${() => setCollapsed(true)}><${Icon} name="down" size=${14}/></button>
    <textarea ref=${el} data-autofocus data-mux="composer-input" rows="1" aria-label="Message" placeholder=${(working ? 'Steer while it works. Esc stops.' : 'Ask anything. / commands, @ files') + (ctrl ? ' Ctrl+Enter sends.' : '')} value=${v}
      onFocus=${() => { if (collapsed.peek()) setCollapsed(false); }}
      onBlur=${() => { if (list.length) setDismissed(v); }}
      onInput=${(e: any) => { hist.current.at = -1; moved.current = false; session.draft.value = e.target.value; setSel(0); setDismissed(''); }} onKeyDown=${key}></textarea>
    <div class="row extra"><${Slot} name="composer.actions"/></div>
    <div class="row mbar" data-mux="composer-actions">
      <input ref=${pick} type="file" multiple hidden onChange=${(e: any) => { void upload(session, e.target.files); e.target.value = ''; }}/>
      ${opt('showUpload', true) && html`<button type="button" class="ib" title="Attach files" aria-label="Attach files" onClick=${() => pick.current.click()}><${Icon} name="paperclip"/></button>`}
      <${Pickers} session=${session}/><span class="grow"></span>
      <${ContextGauge} session=${session} run=${(c: string) => void run(session, c)}/><${Actions} session=${session}/>
      <${VoiceButtons} session=${session} send=${() => submit(session)}/>
      ${working && html`<button type="button" class="btn stop" title="Stop (Esc)" onClick=${() => session.stop()}><${Icon} name="stop" size=${14}/> <span>Stop</span></button>`}
      ${(!working || !empty) && html`<button type="button" class="btn main send" aria-label=${working ? 'Steer' : 'Send'} disabled=${empty || offline} title=${offline ? 'Not connected' : ctrl ? 'Ctrl+Enter' : 'Enter'} onClick=${() => void submit(session)}><${Icon} name="send" size=${14}/> <span>${working ? 'Steer' : 'Send'}</span></button>`}</div></div></div>`;
}
export const Composer = register('composer', StockComposer);

// ---- keys that work anywhere on the page. A key someone is typing into a field is never taken.
const typing = (t: any) => !!t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName));
addEventListener('keydown', (e) => {
  const t = e.target as any;
  // Keys typed into the browser panel's page belong to that page, and those of an input method to the input method.
  if (e.defaultPrevented || e.isComposing || e.keyCode === 229 || t?.closest?.('[data-keys=page]')) return;
  if (e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'Space') { e.preventDefault(); setCollapsed(!collapsed.peek(), true); return; }
  if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'l') {
    if (t?.closest?.('.cm-editor, .monaco-editor, .xterm')) return;
    e.preventDefault(); cur().clear(); return;
  }
  if (e.key === '/' && collapsed.peek() && !e.ctrlKey && !e.metaKey && !e.altKey && !typing(t)) {
    e.preventDefault(); if (!cur().draft.peek()) cur().draft.value = '/'; setCollapsed(false, true); return;
  }
  // Esc stops the turn, unless something on top of the page, a list or another field has the key.
  if (e.key === 'Escape' && !overlayOpen() && !(typing(t) && t.dataset?.mux !== 'composer-input') && cur().working.peek()) { e.preventDefault(); cur().stop(); }
});
// the Voice panel has no message box of its own to send from
addEventListener('mux:submit', (e: any) => { if (e.detail === cur().id) void submit(cur()); });
// A question from the agent brings the box back.
onEvent((s, e) => { if (s.id === cur().id && /^(confirm|select|multiselect|input)_request$/.test(e.type) && collapsed.peek()) setCollapsed(false); });
