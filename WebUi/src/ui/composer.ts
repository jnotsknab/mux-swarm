// The message box: send, steer, slash commands, file mentions and uploads, mode, model, effort and context use.
import { html, signal, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { register } from './parts.js';
import { Slot } from './ext.js';
import { VoiceButtons, LiveLine } from './voice.js';
import { api } from '../api.js';
import { send, agents, commands, status, toast, cur } from '../app.js';
import { fileIndex, find, size, lookup, baseName, fileUrl } from './files/common.js';
import type { Session } from '../session.js';
import { pref } from '../prefs.js';
import { openSettings } from './settings.js';

/** "Ask before a session is ended" can be turned off in Settings. */
const sure = (question: string) => !pref('warnSessionSwitch') || confirm(question + ' (Settings, Sessions, turns this question off.)');

const MODES: [string, string][] = [['agent', 'Single agent'], ['swarm', 'Swarm'], ['pswarm', 'Parallel swarm'], ['stateless', 'Stateless']];
const TOGGLES: [string, string][] = [['plan', 'Plan'], ['ultra', 'Ultra'], ['giga', 'Giga'], ['sub', 'Sub-agents']];
const IDLE_SAFE = new Set(['/setmodel', '/effort', '/plan', '/ultra', '/giga', '/sub', '/psub', '/compact', '/qc', '/exit', '/resume']);

/** Commands the engine takes that its catalog does not list: Enter sends them instead of completing. */
const ALIASES = new Set(['/sub', '/psub', '/qc', '/exit']);
const models = signal<string[]>([]);
let asked = false;
function loadModels(thread: string) {
  if (asked) return;
  asked = true;
  api('/api/models', {}, thread).then((r) => { models.value = r.items || []; }, () => { asked = false; });
}

/** Wait until serve reports what was asked for (commands run one after another, at their own speed). */
async function until(session: Session, ok: (s: any) => boolean): Promise<boolean> {
  for (let i = 0; i < 40; i++) {
    await new Promise((r) => setTimeout(r, 250));
    try { const s = await api('/api/status', {}, session.id); if (ok(s)) { session.info.value = s; return true; } } catch { /* try again */ }
  }
  toast('The engine did not answer in time.');
  return false;
}
/** End the open session, if any. True when serve is back at its main menu. */
async function leave(session: Session): Promise<boolean> {
  if (await atMenu(session)) return true;
  send('/qc', session);
  return until(session, (s) => s.mode === 'interactive');
}
async function setMode(session: Session, mode: string) {
  if (await leave(session) && mode) send('/' + mode, session);
}
/** Plan, ultra, giga and sub-agents are set at serve's main menu: an open session is ended and started again. */
async function toggleMode(session: Session, k: string) {
  const menu = await atMenu(session);
  if (!menu && !sure('Changing this starts a new session. The current one is saved. Continue?')) return;
  const before = session.info.peek(), mode = menu ? '' : String(before.mode || 'agent').toLowerCase(), was = !!before[k];
  if (!await leave(session)) return;
  send('/' + k, session);
  if (await until(session, (s) => !!s[k] !== was) && mode) send('/' + mode, session);
}

/** Commands the page handles itself, and the ones that need the session ended first. */
function local(session: Session, text: string): 'done' | 'wait' | null {
  const cmd = text.split(/\s+/)[0].toLowerCase();
  if (cmd === '/copy' || cmd === '/yank') {
    const last = [...session.items.peek()].reverse().find((i) => i.kind === 'text');
    if (last) navigator.clipboard?.writeText(last.text.value).then(() => toast('Copied the last reply.'), () => toast('Copy failed.'));
    else toast('Nothing to copy yet.');
    return 'done';
  }
  if (cmd === '/clear' || cmd === '/cls' || cmd === '/clear-screen') { toast('Not available here. Use /wipe to clear the context.'); return 'done'; }
  const known = commands.peek().find((c) => c.cmd === cmd);
  if (known && known.scope === 'repl' && !known.inSessionSafe && !IDLE_SAFE.has(cmd) && (session.info.peek().mode || 'interactive') !== 'interactive') {
    if (!sure(`${cmd} runs outside a session. End this session first? It is saved.`)) return 'wait';
    leave(session).then((ok) => { if (ok) send(text, session); });
    return 'done';
  }
  return null;
}

/** True when serve is at its main menu, so a plain message needs a session started first. */
async function atMenu(session: Session): Promise<boolean> {
  if (session.ask.peek()) return false;
  try { return (await api('/api/status', {}, session.id)).mode === 'interactive'; } catch { return false; }
}

let sending = false;
export async function submit(session: Session): Promise<boolean> {
  if (sending) return false;
  const text = session.draft.peek().trim();
  const files = session.files.peek();
  if (!text && !files.length) return false;
  if (text.startsWith('/') && !text.includes('\n') && !session.working.peek()) {
    const handled = local(session, text);
    if (handled === 'done') session.draft.value = '';
    if (handled) return handled === 'done';
  }
  const full = [...files.map((f) => `[file: ${f.path}]`), text].join('\n').trim();
  let ok: boolean;
  if (session.working.peek()) ok = send('__STEER__ ' + full, session);
  else {
    sending = true;
    if (!text.startsWith('/') && await atMenu(session)) send('/agent', session);
    sending = false;
    ok = send(full, session);
  }
  if (ok) {
    session.draft.value = ''; session.files.value = [];
    try { const h = JSON.parse(localStorage.getItem('muxui.history') || '[]'); localStorage.setItem('muxui.history', JSON.stringify([text, ...h.filter((x: string) => x !== text)].slice(0, 50))); } catch { /* storage blocked */ }
  }
  return ok;
}

async function attachSandbox(session: Session, rel: string) {
  // The engine reads an absolute path.
  const m = await lookup(rel);
  session.files.value = [...session.files.peek(), { path: m?.path || rel, name: m?.name || baseName(rel) }];
}

export async function upload(session: Session, list: FileList | File[]) {
  for (const file of Array.from(list)) {
    const form = new FormData();
    form.append('file', file, file.name);
    try {
      const r = await api('/api/upload?dir=uploads', { method: 'POST', body: form }, session.id);
      if (!r.filename) throw new Error('Upload failed');
      session.files.value = [...session.files.peek(), { path: r.filename, name: r.name || file.name }];
    } catch (e: any) { toast('Upload failed: ' + e.message); }
  }
}

function useSuggestions(value: string) {
  const [, tick] = useState(0);
  const mention = /(^|\s)@([^\s@]*)$/.exec(value);
  if (mention) {
    // '@' finds files anywhere in the sandbox; picking one attaches it like an upload.
    const q = mention[2], head = value.slice(0, value.length - q.length - 1);
    const ix = fileIndex(() => tick((n) => n + 1));
    return find(ix.entries.filter((e) => !e.isDir), q, 30).map((f) => ({ key: f.path, label: '@' + f.path, text: size(f.size), from: 'file', value: head, attach: f.path }));
  }
  if (pref('cmdPaletteEnabled') && value.startsWith('/') && !value.includes('\n') && !value.includes(' ')) {
    return commands.value.filter((c) => c.cmd.startsWith(value)).slice(0, 40).map((c) => ({ key: c.cmd, label: c.cmd, text: c.desc, from: c.scope === 'repl' ? 'menu' : 'session', value: c.cmd + ' ' }));
  }
  return [];
}

/** Opens a menu above the button before it: the message box sits at the bottom of the window. */
const above = (e: any) => {
  if (e.newState !== 'open' || e.target !== e.currentTarget) return;
  const b = document.querySelector(`[popovertarget="${e.target.id}"]`)!.getBoundingClientRect(), m = e.target;
  m.style.top = Math.max(8, b.top - m.offsetHeight - 6) + 'px'; m.style.left = Math.max(8, Math.min(b.left, innerWidth - m.offsetWidth - 8)) + 'px';
};
const ACTION_NAMES: Record<string, string> = { '/compact': 'Compact', '/prune': 'Prune context', '/undo': 'Undo last exchange', '/retry': 'Retry last message', '/copy': 'Copy last reply', '/wipe': 'Wipe context…' };
/** The commands chosen in Settings, one click away. */
function ActionMenu({ session }: { session: Session }) {
  const inSession = !!(session.info.value.mode && session.info.value.mode !== 'interactive');
  const run = (e: any, cmd: string) => {
    e.target.closest('[popover]').hidePopover();
    if (cmd === '/wipe' && !confirm('Wipe the current session context? The conversation so far is dropped.')) return;
    if (!local(session, cmd)) send(cmd, session);
  };
  return html`<button type="button" class="chip" popovertarget="m-actions" title="Session actions">Actions</button>
    <div id="m-actions" popover class="menu actions-menu" onToggle=${above}><ul class="plain">${pref<string[]>('composerActions').map((cmd) => {
      const c = commands.value.find((x) => x.cmd === cmd), off = c?.scope === 'session' && !inSession;
      return html`<li key=${cmd}><button type="button" disabled=${off} title=${off ? 'Needs a running session' : c?.desc || cmd} onClick=${(e: any) => run(e, cmd)}><span>${ACTION_NAMES[cmd] || String(c?.desc || cmd).split(/\s[([]|[;.:,]\s/)[0]}</span><small>${cmd}</small></button></li>`;
    })}</ul>${!pref<string[]>('composerActions').length && html`<p class="muted">No actions yet.</p>`}
      <button type="button" class="link" onClick=${(e: any) => { e.target.closest('[popover]').hidePopover(); openSettings('composer'); }}>Choose actions</button></div>`;
}
function Toolbar({ session }: { session: Session }) {
  const s = session.info.value.mode ? session.info.value : status.value;
  const mode = s.mode && s.mode !== 'interactive' ? String(s.mode).toLowerCase() : '';
  const single = !mode || mode === 'agent' || mode === 'stateless';
  const pct = Math.min(100, s.tokenPct || 0);
  const setAgent = async (name: string) => {
    try {
      await api('/api/agent', { json: { name } }, session.id);
      session.agent.value = name;
      if (mode) { setMode(session, mode); toast('Restarted the session with ' + name + '.'); } else toast('The next session uses ' + name + '.');
    } catch (e: any) { toast(e.message); }
  };
  const setModel = async (model: string) => {
    try { await api('/api/model', { json: { slot: s.agent, model } }, session.id); toast(`${s.agent} now uses ${model}.`); } catch (e: any) { toast(e.message); }
  };
  const effort = String(s.effort || '').toLowerCase(), on = TOGGLES.filter(([k]) => s[k]).map(([, t]) => t);
  // In a narrow box the choices fold into one button that opens the same controls as a menu.
  return html`<div class="toolbar">
    <button type="button" class="chip fold-b" popovertarget="m-setup" title="Mode, agent, model and effort"><span>${[...on, (s.model || 'Setup').replace(/^claude-/, ''), effort].filter(Boolean).join(' · ')}</span><${Icon} name="chevron" size=${12}/></button>
    <div id="m-setup" popover class="setup" onToggle=${above}>
    <label><span>Mode</span><select aria-label="Mode" title="Mode" value=${mode} onChange=${(e: any) => setMode(session, e.target.value)}>
      <option value="">${mode ? 'End session' : 'No session'}</option>${MODES.map(([v, t]) => html`<option key=${v} value=${v}>${t}</option>`)}
      ${mode && !MODES.some(([v]) => v === mode) && html`<option value=${mode}>${mode}</option>`}</select></label>
    ${single && html`<label><span>Agent</span><select aria-label="Agent" title="Agent" value=${s.agent || ''} onChange=${(e: any) => setAgent(e.target.value)}>
      ${!agents.value.some((a) => a.name === s.agent) && html`<option value=${s.agent || ''}>${s.agent || 'Agent'}</option>`}
      ${agents.value.map((a) => html`<option key=${a.name} value=${a.name}>${a.name}</option>`)}</select></label>`}
    <label><span>Model</span><select aria-label="Model" title="Model" value=${s.model || ''} onPointerDown=${() => loadModels(session.id)} onFocus=${() => loadModels(session.id)} onChange=${(e: any) => setModel(e.target.value)}>
      ${!models.value.includes(s.model) && html`<option value=${s.model || ''}>${s.model || 'model'}</option>`}
      ${models.value.map((m) => html`<option key=${m} value=${m}>${m}</option>`)}</select></label>
    <label><span>Effort</span><select aria-label="Reasoning effort" title="Reasoning effort" value=${effort} onChange=${(e: any) => send('/effort ' + e.target.value, session)}>
      <option value="">Effort</option>${['low', 'medium', 'high', 'max'].map((v) => html`<option key=${v} value=${v}>${v}</option>`)}
      ${s.effort && !['low', 'medium', 'high', 'max'].includes(String(s.effort).toLowerCase()) && html`<option value=${effort}>${s.effort}</option>`}</select></label>
    <label><span>Extras</span><button type="button" class="chip modes" popovertarget="m-modes" data-on=${on.length > 0} title="Plan, ultra, giga and sub-agent modes">${on.join(' + ') || 'Modes'}<${Icon} name="chevron" size=${12}/></button></label>
    <div id="m-modes" popover class="menu modes-menu" onToggle=${above}>
      ${TOGGLES.map(([k, t]) => html`<label key=${k}><input type="checkbox" checked=${!!s[k]} onClick=${(e: any) => { e.preventDefault(); toggleMode(session, k); }}/> ${t}</label>`)}</div>
    </div>
    ${s.tokenThreshold > 0 && html`<span class=${'ctx' + (pct >= 75 ? ' full' : '')} title=${`${s.tokens} of ${s.tokenThreshold} tokens before compaction`}><i><b style=${`width:${pct}%`}></b></i>${Math.round(pct)}%</span>`}
  </div>`;
}

/** The message box can be folded to a slim bar; the old page's key keeps the choice. */
const folded = signal((() => { try { return !!JSON.parse(localStorage.getItem('muxComposer.v1') || '{}').collapsed; } catch { return false; } })());
function fold(v: boolean) {
  folded.value = v;
  try { localStorage.setItem('muxComposer.v1', JSON.stringify({ collapsed: v })); } catch { /* storage blocked */ }
  if (!v) requestAnimationFrame(() => (document.querySelector('[data-mux=composer-input]') as any)?.focus());
}
addEventListener('keydown', (e) => {
  const typing = (e.target as any)?.matches?.('input,textarea,select,[contenteditable]');
  if (e.ctrlKey && e.shiftKey && e.code === 'Space') { e.preventDefault(); fold(!folded.peek()); }
  else if (folded.peek() && e.key === '/' && !e.ctrlKey && !e.metaKey && !e.altKey && !typing) fold(false);
});
function StockComposer({ session }: { session: Session }) {
  const el = useRef<any>(null), pick = useRef<any>(null), [sel, setSel] = useState(0), [dismissed, setDismissed] = useState(''), hist = useRef(-1);
  const v = session.draft.value, working = session.working.value;
  const all = useSuggestions(v), list = dismissed === v ? [] : all;
  const shut = folded.value && !session.ask.value;
  useLayoutEffect(() => { const t = el.current; if (!t) return; t.style.height = '0'; t.style.height = Math.min(t.scrollHeight, 220) + 'px'; }, [v, shut]);
  const ctrl = pref('sendOnEnter') === 'ctrl';
  const take = (c: any) => { session.draft.value = c.value; setSel(0); el.current.focus(); if (c.attach) void attachSandbox(session, c.attach); };
  const key = (e: any) => {
    const open = list.length > 0;
    if (open && (e.key === 'ArrowDown' || e.key === 'ArrowUp') && !e.altKey) { e.preventDefault(); setSel((s) => (s + (e.key === 'ArrowDown' ? 1 : list.length - 1)) % list.length); }
    else if (open && (e.key === 'Tab' || (e.key === 'Enter' && !e.shiftKey && !list.some((c) => c.value.trim() === v.trim()) && !ALIASES.has(v.trim())))) { e.preventDefault(); take(list[sel % list.length]); }
    else if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && (!ctrl || e.ctrlKey || e.metaKey)) { e.preventDefault(); hist.current = -1; submit(session); }
    else if (e.key === 'Escape') { if (open) { e.stopPropagation(); setDismissed(v); } else if (working) session.stop(); }
    else if ((e.key === 'ArrowUp' && (!v || hist.current >= 0)) || (e.key === 'ArrowDown' && hist.current >= 0)) {
      try {
        const h = JSON.parse(localStorage.getItem('muxui.history') || '[]');
        hist.current = Math.max(-1, Math.min(h.length - 1, hist.current + (e.key === 'ArrowUp' ? 1 : -1)));
        session.draft.value = hist.current < 0 ? '' : h[hist.current]; e.preventDefault();
      } catch { /* storage blocked */ }
    }
  };
  if (shut) return html`<div class="composer folded" data-mux="composer"><button type="button" class="chip" onClick=${() => fold(false)}>${working ? 'Working. ' : ''}${v.trim() ? 'Show the message box (draft kept)' : 'Show the message box'}</button></div>`;
  return html`<div class="composer" data-mux="composer" onDragOver=${(e: any) => e.preventDefault()} onDrop=${(e: any) => { e.preventDefault(); if (e.dataTransfer.files.length) upload(session, e.dataTransfer.files); }}>
    ${list.length > 0 && html`<div class="suggest" role="listbox" aria-label="Suggestions">${list.map((c, i) => html`<button key=${c.key} role="option" aria-selected=${i === sel % list.length} ref=${(n: any) => i === sel % list.length && n?.scrollIntoView({ block: 'nearest' })} onClick=${() => take(c)}><b>${c.label}</b><span>${c.text}</span><small>${c.from}</small></button>`)}</div>`}
    ${session.files.value.length > 0 && html`<div class="files-strip">${session.files.value.map((f, i) => html`<span key=${f.path}>${/\.(png|jpe?g|gif|webp|bmp|avif|svg)$/i.test(f.name) ? html`<img class="f-thumb" src=${fileUrl(f.path)} alt=""/>` : html`<${Icon} name="file" size=${14}/>`}${f.name}<button class="ib" aria-label=${'Remove ' + f.name} onClick=${() => { session.files.value = session.files.value.filter((_, j) => j !== i); }}><${Icon} name="x" size=${14}/></button></span>`)}</div>`}
    <${LiveLine}/>
    <textarea ref=${el} data-autofocus data-mux="composer-input" rows="1" aria-label="Message" placeholder=${(working ? 'Steer while it works. Esc stops.' : 'Ask anything. / for commands, @ for files') + (ctrl ? ' Ctrl+Enter sends.' : '')} value=${v}
      onPaste=${(e: any) => { if (e.clipboardData.files.length) { e.preventDefault(); upload(session, e.clipboardData.files); } }}
      onInput=${(e: any) => { session.draft.value = e.target.value; setSel(0); setDismissed(''); }} onKeyDown=${key}></textarea>
    <div class="row extra"><${Slot} name="composer.actions"/></div>
    <div class="row" data-mux="composer-actions">
      <input ref=${pick} type="file" multiple hidden onChange=${(e: any) => { upload(session, e.target.files); e.target.value = ''; }}/>
      ${pref('showUpload') && html`<button class="ib" title="Attach files" aria-label="Attach files" onClick=${() => pick.current.click()}><${Icon} name="paperclip"/></button>`}
      <${Toolbar} session=${session}/><${ActionMenu} session=${session}/><span class="grow"></span>
      <${VoiceButtons} session=${session} send=${() => submit(session)}/>
      <button type="button" class="ib fold-composer" title="Fold the message box (Ctrl+Shift+Space)" aria-label="Fold the message box" onClick=${() => fold(true)}><${Icon} name="chevron" size=${14}/></button>
      ${working && html`<button class="btn" onClick=${() => session.stop()}><${Icon} name="stop" size=${14}/> Stop</button>`}
      ${(!working || v.trim() || session.files.value.length > 0) && html`<button class="btn main" disabled=${(!v.trim() && !session.files.value.length) || session.conn.value !== 'open'} onClick=${() => submit(session)}><${Icon} name="send" size=${14}/> ${working ? 'Steer' : 'Send'}</button>`}</div></div>`;
}
export const Composer = register('composer', StockComposer);
// the Voice panel has no message box of its own to send from
addEventListener('mux:submit', (e: any) => { if (e.detail === cur().id) submit(cur()); });
