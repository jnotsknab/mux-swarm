// The sidebar (Wire): threads on top, saved sessions below. Every thread says what it is doing in one line.
import { html, signal, useLayoutEffect, useEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { ThreadFace, FACE_WORDS as WORD } from './faces.js';
import { register } from './parts.js';
import { viewing } from './chat.js';
import { copy } from './fold.js';
import { api } from '../api.js';
import { loadHistory, type Session } from '../session.js';
import { threads, maxThreads, current, sessions, agents, session, mapVersion, open, newThread, closeThread, renameThread, resume, answer, pins, names, stored, toast } from '../app.js';
import { saveSession, shareDialog } from './export.js';

export const collapsed = stored('collapsed', false);
export const sidebarHooks: { close: () => void; toggle: () => void; foot: (what: string) => void } = { close: () => {}, toggle: () => {}, foot: () => {} };
const query = signal(''), renaming = signal<string | null>(null), menu = signal<any>(null), shown = signal(40), tick = signal(0);
setInterval(() => { if (!document.hidden) tick.value++; }, 1000);
const titles = stored<Record<string, string>>('titles', {});

interface Row { id: string; name: string; state: string; now: string; since: number; agent: string; model: string; ctx: number; subs: any[]; s: Session }

export const stateOf = (s: Session) => (s.ask.value ? 'waiting' : s.working.value ? 'working' : s.failed.value ? 'failed' : s.unread.value ? 'unread' : s.finished.value ? 'done' : 'idle');

export function rows(): Row[] {
  mapVersion.value;
  return [{ id: '', agent: '', name: null as string | null }, ...threads.value].map((t) => {
    const s = session(t.id), info = s.info.value;
    const state = stateOf(s);
    return { id: t.id, s, state, name: t.name || s.title.value || (t.id ? 'New thread' : 'Main'), now: s.now.value, since: s.since.value,
      agent: s.agent.value || info.agent || t.agent || '', model: info.model || '', ctx: Math.round(info.tokenPct || 0), subs: s.subs.value };
  });
}
export const needs = () => rows().filter((t) => t.state === 'waiting' || t.state === 'failed').length;

const when = (t: Row) => {
  tick.value;
  const s = Math.max(0, Math.round((Date.now() - t.since) / 1000));
  if (t.state === 'working') return s < 60 ? `${s}s` : `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
  return s < 60 ? 'now' : s < 3600 ? `${Math.round(s / 60)} min` : `${Math.floor(s / 3600)} h`;
};
const pick = (id: string) => { viewing.value = null; open(id); sidebarHooks.close(); };

async function view(x: any) {
  sidebarHooks.close();
  viewing.value = { name: x.name, title: titleOf(x), parts: null };
  try {
    const parts = await loadHistory(x.name, current.peek());
    if (viewing.peek()?.name === x.name) viewing.value = { name: x.name, title: titleOf(x), parts };
  } catch (e: any) { toast('Could not load the session: ' + e.message); viewing.value = null; }
}

function Rename({ value, label, done }: any) {
  const el = useRef<any>(null), over = useRef(false);
  useLayoutEffect(() => { el.current.focus(); el.current.select(); }, []);
  const end = (save: boolean) => { if (over.current) return; over.current = true; done(save ? el.current.value.trim() : null); };
  return html`<input class="rename" ref=${el} defaultValue=${value} aria-label=${label} maxlength="120" onBlur=${() => end(true)} onClick=${(e: any) => e.stopPropagation()}
    onKeyDown=${(e: any) => { e.stopPropagation(); if (e.key === 'Enter') end(true); if (e.key === 'Escape') end(false); }}/>`;
}
function openMenu(e: any, what: any) {
  e.preventDefault(); e.stopPropagation();
  const b = e.currentTarget.getBoundingClientRect();
  menu.value = { ...what, x: Math.min(b.right - 8, innerWidth - 232), y: b.bottom + 4 };
}

const Thread = register('sidebar.thread', function StockThread({ t }: { t: Row }) {
  // Reading a saved session takes the highlight away, but not the row's lines: the list must not move under a double click.
  const here = current.value === t.id, on = here && !viewing.value, editing = renaming.value === 't:' + t.id;
  const [answers, setAnswers] = useState(false), [text, setText] = useState('');
  const key = (e: any) => {
    if (e.target !== e.currentTarget) return;
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick(t.id); }
    if (e.key === 'F2' && t.id) { e.preventDefault(); renaming.value = 't:' + t.id; }
  };
  const ask = t.s.ask.value?.ev;
  const opts: string[] = !ask ? [] : ask.type === 'confirm_request' ? ['Yes', 'No'] : ask.type === 'select_request' ? (ask.bailout ? (ask.choices || []).slice(0, -2) : ask.choices || []) : [];
  const busy = t.subs.filter((a) => !a.done).length;
  const more = [here && [t.agent, t.model].filter(Boolean).join(' · '), t.ctx >= 75 && `context ${t.ctx}% full`, !here && busy > 0 && `${busy} sub-agent${busy > 1 ? 's' : ''} at work`].filter(Boolean);
  const stop = (e: any) => e.stopPropagation();
  return html`<div class=${`thr wire is-${t.state}${on ? ' on' : ''}`} data-row=${t.id} data-nav role="button" tabindex="0" aria-current=${on} aria-label=${`${t.name}. ${WORD[t.state]}. ${t.now}`}
    onClick=${() => !editing && pick(t.id)} onDblClick=${() => { if (t.id) renaming.value = 't:' + t.id; }} onKeyDown=${key} onContextMenu=${(e: any) => openMenu(e, { thread: t.id })}>
    <div class="l1"><${ThreadFace} id=${t.id} state=${t.state}/>${editing ? html`<${Rename} value=${t.name} label="Thread name" done=${(v: string | null) => { renaming.value = null; if (v !== null) renameThread(t.id, v); }}/>` : html`<span class="name marked" title=${t.name}>${t.name}</span>`}<time>${when(t)}</time></div>
    ${t.now && html`<div class="l2"><span key=${t.now} class="roll">${t.state === 'waiting' ? html`<b>Asks:</b> ` : t.state === 'failed' ? html`<b>Failed:</b> ` : t.state === 'unread' ? html`<b>New:</b> ` : ''}${t.now}</span></div>`}
    ${more.length > 0 && html`<div class="l3">${more.join(' · ')}</div>`}
    ${here && (busy > 0 || (t.subs.length > 0 && t.state === 'working')) && html`<ul class="subs" aria-label="Sub-agents">${t.subs.map((a) => html`<li key=${a.key}><span class=${'sign ' + (!a.done ? 'working' : a.how === 'bad' ? 'failed' : a.how === 'ok' ? 'done' : '')}></span><b>${a.agent.replace(/Agent(?= \d+$|$)/, '')}</b><span>${a.now}</span></li>`)}</ul>`}
    ${ask && !on && html`<div class="answer-here" onClick=${stop} onDblClick=${stop} onKeyDown=${stop}>
      <button class="ans" aria-expanded=${answers} onClick=${() => setAnswers(!answers)}>${answers ? 'Hide' : 'Answer here'}</button>
      ${answers && html`<div class="choices">${opts.map((c, i) => html`<button key=${c} disabled=${t.s.ask.value!.sent.value} onClick=${() => answer(t.s.ask.value!, ask.type === 'confirm_request' ? (i ? 'n' : 'y') : String(i + 1), t.s)}><kbd>${i + 1}</kbd><span>${c}</span></button>`)}
        <form class="row" onSubmit=${(e: any) => { e.preventDefault(); if (text.trim() && answer(t.s.ask.value!, ask.type === 'input_request' ? text : '=' + text, t.s)) setText(''); }}><input class="field" aria-label="Your answer" placeholder="Your own answer" value=${text} onInput=${(e: any) => setText(e.target.value)}/></form></div>`}</div>`}
    <button class="more" aria-label=${'Actions for ' + t.name} title="Actions" onClick=${(e: any) => openMenu(e, { thread: t.id })}>···</button></div>`;
});

const day = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
function bucket(at: string) {
  const d = new Date(at), diff = Math.round((day(new Date()) - day(d)) / 864e5);
  return diff <= 0 ? 'Today' : diff === 1 ? 'Yesterday' : diff < 7 ? 'This week' : d.toLocaleDateString('en-US', { month: 'long', year: d.getFullYear() === new Date().getFullYear() ? undefined : 'numeric' });
}
const titleOf = (x: any): string => names.value[x.name] || x.tag || titles.value[x.name] || new Date(x.mtime).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) + ' session';

const fetching = new Set<string>();
async function fetchTitle(x: any) {
  if (names.peek()[x.name] || x.tag || titles.peek()[x.name] !== undefined || fetching.has(x.name) || x.sizeBytes > 3_000_000 || fetching.size >= 4) return;
  fetching.add(x.name);
  try {
    const parts = await loadHistory(x.name, '');
    const first = parts.find((p) => p.kind === 'user');
    titles.value = { ...titles.peek(), [x.name]: first ? first.text.replace(/\[file:[^\]]*\]\s*/g, '').split('\n')[0].slice(0, 300) : '' };
  } catch { titles.value = { ...titles.peek(), [x.name]: '' }; }
  fetching.delete(x.name);
}
const togglePin = (name: string) => { pins.value = pins.peek().includes(name) ? pins.peek().filter((p) => p !== name) : [...pins.peek(), name]; };

const SessionRow = register('sidebar.session', function StockSession({ x, group, snippet }: any) {
  useEffect(() => { fetchTitle(x); }, [x.name, titles.value]);
  const on = viewing.value?.name === x.name, editing = renaming.value === 's:' + x.name, pinned = pins.value.includes(x.name), d = new Date(x.mtime), title = titleOf(x);
  const at = group === 'Today' || group === 'Yesterday' ? d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : d.toLocaleDateString('en-US', { month: 'short', day: 'numeric' });
  return html`<div class=${'ses' + (on ? ' on' : '')} data-row=${x.name} data-nav role="button" tabindex="0" aria-current=${on} aria-label=${`${title}, ${at}, ${x.turnCount} messages`}
    onClick=${() => !editing && view(x)} onDblClick=${(e: any) => { if (editing || e.target.closest('button, input')) return; viewing.value = null; resume(x.name); }} onContextMenu=${(e: any) => openMenu(e, { saved: x.name })}
    onKeyDown=${(e: any) => { if (e.target !== e.currentTarget) return; if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); view(x); } if (e.key === 'F2') { e.preventDefault(); renaming.value = 's:' + x.name; } if (e.key === 'p') togglePin(x.name); }}>
    ${editing ? html`<${Rename} value=${title} label="Session name" done=${(v: string | null) => { renaming.value = null; if (v !== null) names.value = { ...names.peek(), [x.name]: v }; }}/>` : html`<span class="name marked" title=${title}>${title}</span>`}
    <time>${at}</time>
    <span class="acts"><button class=${pinned ? 'pinned' : ''} aria-label=${pinned ? 'Unpin' : 'Pin'} title=${pinned ? 'Unpin (P)' : 'Pin (P)'} onClick=${(e: any) => { e.stopPropagation(); togglePin(x.name); }}><${Icon} name="pin" size=${14}/></button>
      <button aria-label="Actions" title="Actions" onClick=${(e: any) => openMenu(e, { saved: x.name })}>···</button></span>
    ${snippet && html`<small class="snip">${snippet}</small>`}</div>`;
});

const Threads = register('sidebar.section:threads', function StockThreads() {
  const all = rows(), q = query.value.trim().toLowerCase(), list = q ? all.filter((t) => (t.name + ' ' + t.agent).toLowerCase().includes(q)) : all;
  const asking = all.filter((t) => t.state === 'waiting').length, full = threads.value.length >= maxThreads.value;
  return html`<section class="threads d-wire" aria-label="Threads"><h2>Threads${asking > 0 && html`<em>${asking} asking</em>`}<small>${q ? `${list.length} match` : `${all.length} open${full ? ', at limit' : ''}`}</small></h2>
    ${list.map((t) => html`<${Thread} key=${t.id} t=${t}/>`)}
    ${!q && all.length === 1 && html`<p class="empty">One thread is open. Start another to run a second job while this one works.</p>`}</section>`;
});
const Sessions = register('sidebar.section:sessions', function StockSessions() {
  const q = query.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
  // What is open above is not "previous": a conversation appears here once its thread moves on.
  mapVersion.value;
  const live = new Set(['', ...threads.value.map((t) => t.id)].map((id) => (session(id).info.value.session as string) || session(id).saved.value));
  // Titles answer at once; what was said is searched by serve, a moment after the typing stops.
  const words = q.join(' '), [deep, setDeep] = useState<{ q: string; found: Record<string, string>; complete: boolean }>({ q: '', found: {}, complete: true });
  useEffect(() => {
    if (words.length < 2) return;
    let live = true;
    const t = setTimeout(() => api('/api/session-search?q=' + encodeURIComponent(words)).then((r) => { if (live) setDeep({ q: words, found: Object.fromEntries(r.items.map((i: any) => [i.name, i.snippet])), complete: r.complete }); }, () => {}), 250);
    return () => { live = false; clearTimeout(t); };
  }, [words]);
  const text = deep.q === words && words.length >= 2 ? deep.found : {};
  const hit = sessions.value.filter((x) => !live.has(x.name) && (x.name in text || q.every((w) => (titleOf(x) + ' ' + x.name).toLowerCase().includes(w))));
  const pinned = hit.filter((x) => pins.value.includes(x.name)), rest = hit.filter((x) => !pins.value.includes(x.name)), page = shown.value;
  const groups: [string, any[]][] = [];
  for (const x of rest.slice(0, page)) { const g = bucket(x.mtime); if (groups[groups.length - 1]?.[0] !== g) groups.push([g, []]); groups[groups.length - 1][1].push(x); }
  return html`<section class="prev" aria-label="Previous sessions"><h2>Previous sessions<small>${q.length ? `${hit.length} found` : hit.length}</small></h2>
    ${!hit.length && !q.length && html`<p class="empty">Nothing saved yet.</p>`}
    ${pinned.length > 0 && html`<h3><${Icon} name="pin" size=${14}/> Pinned</h3>${pinned.map((x) => html`<${SessionRow} key=${x.name} x=${x} group="Pinned" snippet=${text[x.name]}/>`)}`}
    ${groups.map(([g, list]) => html`<h3 key=${'h' + g}>${g}</h3>${list.map((x) => html`<${SessionRow} key=${x.name} x=${x} group=${g} snippet=${text[x.name]}/>`)}`)}
    ${q.length > 0 && deep.q === words && !deep.complete && html`<p class="empty">Older sessions were not all searched. Add a word to narrow it.</p>`}
    ${rest.length > page && html`<button class="btn quiet showmore" data-nav onClick=${() => { shown.value += 100; }}>Show ${Math.min(100, rest.length - page)} older</button>`}</section>`;
});

export function RowMenu() {
  const m = menu.value, el = useRef<any>(null);
  useEffect(() => {
    if (!m) return;
    setTimeout(() => el.current?.querySelector('button:not(:disabled)')?.focus(), 0);
    const out = (e: any) => { if (!el.current?.contains(e.target)) menu.value = null; };
    addEventListener('pointerdown', out, true);
    return () => removeEventListener('pointerdown', out, true);
  }, [m]);
  if (!m) return null;
  const run = (fn: () => void) => () => { menu.value = null; fn(); };
  const t = m.thread !== undefined ? rows().find((r) => r.id === m.thread) : null;
  const x = m.saved ? sessions.value.find((s) => s.name === m.saved) : null;
  if (!t && !x) return null;
  return html`<div class="rowmenu" role="menu" ref=${el} onKeyDown=${(e: any) => { if (e.key === 'Escape') { e.stopPropagation(); menu.value = null; } }} style=${`left:${Math.max(8, m.x - 200)}px;top:${Math.max(8, Math.min(m.y, innerHeight - 350))}px`}>
    ${t && html`<p><b>${t.name}</b>${[t.agent, t.model].filter(Boolean).join(' · ')} ${t.ctx ? ` · context ${t.ctx}%` : ''}</p>
      ${t.id && html`<button role="menuitem" onClick=${run(() => { renaming.value = 't:' + t.id; })}>Rename<kbd>F2</kbd></button>`}
      <button role="menuitem" disabled=${t.state !== 'working' && t.state !== 'waiting'} onClick=${run(() => t.s.stop())}>Stop the current turn<kbd>Esc</kbd></button>
      <button role="menuitem" onClick=${run(() => shareDialog(t.s))}>Save as Markdown or HTML…</button>
      ${t.id && html`<button role="menuitem" class="danger" onClick=${run(() => closeThread(t.id))}>Close, keep the session</button>`}`}
    ${x && html`<p><b>${titleOf(x)}</b>${x.turnCount} messages</p>
      <button role="menuitem" onClick=${run(() => { viewing.value = null; resume(x.name); sidebarHooks.close(); })}>Resume here</button>
      <button role="menuitem" disabled=${threads.value.length >= maxThreads.value} onClick=${run(() => { viewing.value = null; resume(x.name, true); sidebarHooks.close(); })}>Resume in a new thread</button>
      <button role="menuitem" onClick=${run(() => { void copy(x.name, 'Session ID copied.'); })}>Copy ID</button>
      <button role="menuitem" onClick=${run(() => togglePin(x.name))}>${pins.value.includes(x.name) ? 'Unpin' : 'Pin'}<kbd>P</kbd></button>
      <button role="menuitem" onClick=${run(() => { renaming.value = 's:' + x.name; })}>Rename<kbd>F2</kbd></button>
      <button role="menuitem" onClick=${run(() => { void saveSession('md', x.name, titleOf(x)); })}>Save as Markdown</button>
      <button role="menuitem" onClick=${run(() => { void saveSession('html', x.name, titleOf(x)); })}>Save as HTML</button>
      <button role="menuitem" onClick=${run(async () => { try { const j = await api(`/api/download/sessions/${encodeURIComponent(x.name)}/agent_session.json`); const a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([typeof j === 'string' ? j : JSON.stringify(j)], { type: 'application/json' })); a.download = x.name + '.json'; a.click(); } catch (e: any) { toast(e.message); } })}>Download raw (JSON)</button>`}</div>`;
}

function NewThread({ rail }: { rail?: boolean }) {
  const full = threads.value.length >= maxThreads.value, [choose, set] = useState(false);
  if (rail) return html`<button class="rb" disabled=${full} title="New thread" aria-label="New thread" onClick=${() => newThread()}><${Icon} name="plus"/></button>`;
  return html`<div class="newt"><button class="btn main" disabled=${full} title=${full ? 'Thread limit reached' : ''} onClick=${() => { viewing.value = null; newThread(); sidebarHooks.close(); }}><${Icon} name="plus" size=${14}/> New thread</button>
    <button class="btn main pickagent" disabled=${full} aria-label="Choose the agent for a new thread" aria-expanded=${choose} onClick=${() => set(!choose)}><${Icon} name="chevron" size=${14}/></button>
    ${choose && !full && html`<div class="rowmenu agents" role="menu" onKeyDown=${(e: any) => e.key === 'Escape' && (e.stopPropagation(), set(false))}>${agents.value.map((a) => html`<button role="menuitem" key=${a.name} onClick=${() => { set(false); newThread(a.name); sidebarHooks.close(); }}>${a.name}</button>`)}</div>`}</div>`;
}

function Rail() {
  const all = rows();
  return html`<div class="rail">
    <button class="rb" aria-label="Open the sidebar" title="Open the sidebar (Ctrl+B)" onClick=${() => sidebarHooks.toggle()}><${Icon} name="chevron"/></button>
    <${NewThread} rail/><span class="rule"></span>
    ${all.map((t) => html`<button key=${t.id} class=${`rb chip-t is-${t.state}`} aria-current=${current.value === t.id} aria-label=${`${t.name}: ${WORD[t.state]}`} title=${`${t.name}\n${WORD[t.state]}: ${t.now}`} onClick=${() => pick(t.id)}><${ThreadFace} id=${t.id} state=${t.state} label=""/></button>`)}
    <span class="rule"></span><button class="rb" aria-label="Previous sessions" title="Previous sessions" onClick=${() => { collapsed.value = false; }}><${Icon} name="list"/></button></div>`;
}

function Sidebar({ rail }: { rail?: boolean }) {
  const el = useRef<any>(null);
  // Scroll bars take room on some systems and none on others; the rows end where the search box does on all of them.
  useLayoutEffect(() => { if (el.current) el.current.style.setProperty('--bar', Math.max(0, ...[...el.current.querySelectorAll('.dock-scroll, .dock-scroll > section')].map((e: any) => e.offsetWidth - e.clientWidth)) + 'px'); }, [rail]);
  if (rail) return html`<${Rail}/>`;
  const nav = (e: any) => {
    if ((e.key !== 'ArrowDown' && e.key !== 'ArrowUp') || e.altKey || e.target.matches('.rename')) return;
    const list: any[] = [...e.currentTarget.querySelectorAll('[data-nav]')], i = list.indexOf(e.target);
    if (i < 0 && !e.target.matches('.dock-search input')) return;
    e.preventDefault();
    const next = list[i + (e.key === 'ArrowDown' ? 1 : -1)];
    if (next) next.focus(); else if (e.key === 'ArrowUp') e.currentTarget.querySelector('.dock-search input').focus();
  };
  return html`<div class="dock-in" ref=${el} onKeyDown=${nav} data-mux="sidebar">
    <div class="dock-top"><${NewThread}/><button class="ib" aria-label="Collapse the sidebar" title="Ctrl+B" onClick=${() => sidebarHooks.toggle()}><span class="flip"><${Icon} name="chevron"/></span></button></div>
    <label class="dock-search"><${Icon} name="search" size=${14}/><input type="search" aria-label="Search threads and sessions" placeholder="Search" value=${query.value} onInput=${(e: any) => { query.value = e.target.value; }} onKeyDown=${(e: any) => { if (e.key === 'Escape' && query.value) { e.stopPropagation(); query.value = ''; } }}/></label>
    <div class="dock-scroll scroll"><${Threads}/><${Sessions}/></div>
    <nav class="dock-foot" aria-label="Mux">${[['extensions', 'Extensions', 'puzzle'], ['panels', 'Panels', 'panels'], ['settings', 'Settings', 'settings'], ['commands', 'Commands', 'slash']].map(([k, label, icon]) => html`<button key=${k} title=${label} onClick=${() => sidebarHooks.foot(k)}><${Icon} name=${icon}/><span>${label}</span></button>`)}</nav>
  </div>`;
}
export const SidebarPanel = register('sidebar', Sidebar);
