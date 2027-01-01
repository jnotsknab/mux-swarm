import './migrate.js';
import { h, html, render, signal, effect, useLayoutEffect, useRef, useState } from 'mux';
import { connect, connection, rejected, signIn } from './connection.js';
import { api } from './api.js';
import { start, toasts, toast, send, cur, current, threads, sessions, commands, health, open, newThread, resume, session, stored } from './app.js';
import { onEvent } from './session.js';
import { Icon } from './ui/icons.js';
import { ThreadFace } from './ui/faces.js';
import { register, Part } from './ui/parts.js';
import { Workspace, lay, spaces, ws, act, verb, openPanel, closePanel, catalog, toggleSidebar, startLayout, isPhone } from './ui/workspace.js';
import { restartServe, checkUpdate } from './ui/panels.js';
import { RowMenu, needs, stateOf, sidebarHooks } from './ui/sidebar.js';
import { viewing } from './ui/chat.js';
import './ui/open-session.js';
import { LogButton } from './ui/logpanel.js';
import { copyText } from './ui/pop.js';
import { applyLook, startThemes, scheme, LookSettings } from './ui/look.js';
import { applyPrefs } from './ui/apply.js';
import { startAgentLook } from './ui/agentlook.js';
import { SAFE } from './ui/lookguard.js';
import { pref, setPref } from './prefs.js';
import { Slot, startExts, exts } from './ui/ext.js';
import { START, openStart } from './ui/start.js';
import { graph } from './ui/graph/store.js';
import { attachHost } from './ui/host.js';
import { rects, readSpace, panelsOf, clone } from './core/layout.js';

const LABELS = { connecting: 'connecting', connected: 'connected', offline: 'disconnected', signin: 'sign in' };
const state = () => (connection.value === 'connected' && cur().conn.value === 'closed' ? 'offline' : connection.value);

function SignIn() {
  const submit = (e: Event) => {
    e.preventDefault();
    const value = ((e.target as HTMLFormElement).elements.namedItem('token') as HTMLInputElement).value.trim();
    if (value) signIn(value);
  };
  return (
    <form class="signin" onSubmit={submit}>
      <p>This server requires an access token.</p>
      <input class="field" name="token" type="password" aria-label="Access token" placeholder="Access token" autocomplete="off" />
      <button class="btn main" type="submit">Connect</button>
      {rejected.value && <p class="error" role="alert">That token was not accepted.</p>}
    </form>
  );
}

// ---- menus: the platform's popover, so Esc, outside click and layering come for free
const opens = new Map<string, any>();
function openState(id: string) { if (!opens.has(id)) opens.set(id, signal(false)); return opens.get(id); }
const shut = (id: string) => (document.getElementById(id) as any)?.hidePopover();
function Menu({ id, icon, title, children }: any) {
  const el = useRef<any>(null), btn = useRef<any>(null), isOpen = openState(id);
  const place = (e: any) => { if (e.newState !== 'open') return; const b = btn.current.getBoundingClientRect(), m = el.current; m.style.top = b.bottom + 6 + 'px'; m.style.left = Math.max(8, Math.min(b.left, innerWidth - m.offsetWidth - 8)) + 'px'; };
  return html`<button ref=${btn} class="hb" popovertarget=${id} title=${title} aria-label=${title}><${Icon} name=${icon}/></button>
    <div id=${id} popover ref=${el} class="menu" onBeforeToggle=${(e: any) => { isOpen.value = e.newState === 'open'; }} onToggle=${place}>${isOpen.value && children()}</div>`;
}

// ---- layouts
const savedLayouts = stored<{ name: string; layout: any }[]>('layouts', []);
savedLayouts.value = [savedLayouts.peek()].flat().flatMap((l) => { const layout = readSpace(l?.layout); return layout && typeof l.name === 'string' ? [{ name: l.name, layout }] : []; });
const leaf = (id: string, ...tabs: string[]) => ({ id, tabs, active: tabs[0] });
const TEMPLATES = [
  { name: 'Focus', hint: 'the conversation alone', layout: { root: leaf('a', 'chat'), floats: [] } },
  { name: 'Work', hint: 'chat beside your files', layout: { root: { split: 'row', sizes: [0.62, 0.38], kids: [leaf('a', 'chat'), leaf('b', 'files')] }, floats: [] } },
  { name: 'Monitor', hint: 'chat, tools and extensions', layout: { root: { split: 'row', sizes: [0.6, 0.4], kids: [leaf('a', 'chat'), { split: 'col', sizes: [0.5, 0.5], kids: [leaf('b', 'extensions'), leaf('c', 'tools', 'skills')] }] }, floats: [] } },
];
function Thumb({ layout }: any) {
  const g = rects(layout.root, { x: 1, y: 1, w: 46, h: 30 }, 2);
  return html`<svg width="48" height="32" viewBox="0 0 48 32" aria-hidden="true">${g.frames.map((f: any) => html`<rect x=${f.x} y=${f.y} width=${f.w} height=${f.h} rx="1" class=${f.leaf.tabs.includes('chat') ? 'main' : ''}/>`)}</svg>`;
}
const useLayout = (layout: any) => act('apply', clone(layout));
function saveLayout(name: string) {
  const w = ws();
  savedLayouts.value = [...savedLayouts.peek().filter((l) => l.name !== name), { name, layout: clone({ root: w.root, floats: w.floats }) }];
  toast('Layout saved.');
}
function LayoutMenu() {
  const [name, set] = useState('');
  return html`<div class="tpls">${[...TEMPLATES, ...savedLayouts.value.map((l) => ({ ...l, hint: 'saved by you' }))].map((l) => html`<button key=${l.name} class="tpl" onClick=${() => { useLayout(l.layout); shut('m-layout'); }}><${Thumb} layout=${l.layout}/><b>${l.name}</b><small>${l.hint}</small></button>`)}</div>
    <h3 class="sub-head">Arrange what is open</h3><div class="row wrap">${[['dwindle', 'Spiral'], ['master', 'Main + stack'], ['columns', 'Columns'], ['grid', 'Grid']].map(([k, t]) => html`<button class="btn" key=${k} onClick=${() => act('arrange', k)}>${t}</button>`)}</div>
    <form class="row" onSubmit=${(e: any) => { e.preventDefault(); if (name.trim()) { saveLayout(name.trim().slice(0, 40)); set(''); } }}><input class="field" aria-label="Layout name" placeholder="Save this layout as" value=${name} onInput=${(e: any) => set(e.target.value)}/><button class="btn">Save</button></form>
    ${savedLayouts.value.length > 0 && html`<div class="row wrap saved-layouts">${savedLayouts.value.map((l) => html`<button class="btn" key=${l.name} title=${'Forget the saved layout ' + l.name} onClick=${() => { savedLayouts.value = savedLayouts.peek().filter((x) => x.name !== l.name); }}>${l.name} <${Icon} name="x" size=${12}/></button>`)}</div>`}
    <button class="btn quiet" onClick=${() => { lay.value = startLayout(); shut('m-layout'); }}>Reset everything</button>`;
}
const PanelMenu = () => html`<ul class="plain">${catalog().map((c) => { const at = lay.value.ws.findIndex((w) => panelsOf(w).includes(c.id)); return html`<li key=${c.id}><button onClick=${() => { shut('m-panels'); openPanel(c.id); }}><${Icon} name=${c.icon}/><span>${c.title}</span><small>${at >= 0 ? `on ${at + 1}` : c.from || ''}</small></button></li>`; })}</ul>`;

// ---- palette
const paletteOpen = signal(false);
const copyLast = () => {
  const last = [...cur().items.peek()].reverse().find((i) => i.kind === 'text');
  if (!last) return toast('Nothing to copy yet.');
  void copyText(last.text.value).then((ok) => toast(ok ? 'Copied the last reply.' : 'Copy failed.'));
};
const toChat = () => openPanel('chat');
const resumeEntry = (group: string, s: any) => ({ group, text: 'Resume ' + (s.tag || s.name), run: () => { viewing.value = null; resume(s.name); toChat(); } });
function entries() {
  const f = ws().focus;
  const run = (line: string) => () => { send(line); toChat(); };
  const all: any[] = [
    ...sessions.value.slice(0, 3).map((s) => resumeEntry('Recent sessions', s)),
    ...catalog().map((c) => ({ group: 'Panel', text: 'Open ' + c.title, hint: c.from, run: () => openPanel(c.id) })),
    ...(exts.value.some((x) => x.name === START && x.state === 'on') ? [] : [{ group: 'Panel', text: 'Open Get started', hint: 'set up, tour, what is new', run: () => void openStart() }]),
    { group: 'Session', text: 'New thread', run: () => { newThread(); toChat(); } },
    ...[['', 'Main'] as [string, string], ...threads.value.map((t) => [t.id, t.name || session(t.id).title.value || 'Thread ' + t.agent] as [string, string])].map(([id, name]) => ({ group: 'Thread', text: 'Switch to ' + name, face: id, run: () => { viewing.value = null; open(id); toChat(); } })),
    { group: 'Session', text: 'Stop the current turn', hint: 'Esc', run: () => cur().stop() },
    { group: 'Session', text: 'Copy the last reply', run: copyLast },
    { group: 'Session', text: 'Compact the context', run: run('/compact') },
    { group: 'Session', text: 'Prune the context', run: run('/prune') },
    { group: 'Session', text: 'Undo the last exchange', run: run('/undo') },
    { group: 'Session', text: 'Retry the last message', run: run('/retry') },
    { group: 'Session', text: 'End the session', run: run('/qc') },
    ...TEMPLATES.map((l) => ({ group: 'Layout', text: 'Use layout ' + l.name, run: () => useLayout(l.layout) })),
    ...savedLayouts.value.map((l) => ({ group: 'Layout', text: 'Use layout ' + l.name, run: () => useLayout(l.layout) })),
    ...[0, 1, 2, 3].map((i) => ({ group: 'Workspace', text: 'Go to workspace ' + (i + 1), hint: 'Alt+' + (i + 1), run: () => act('workspace', i) })),
    { group: 'Panel', text: 'Show or hide the sidebar', hint: 'Ctrl+B', run: toggleSidebar },
    ...(f ? [['Float or tile this panel', 'Alt+V', () => act('float', f)], ['Fill the workspace', 'Alt+F', () => act('max', f)], ['Close this panel', 'Alt+Q', () => closePanel(f)],
      ['Dock this panel left', '', () => act('dock', f, 'left')], ['Dock this panel right', '', () => act('dock', f, 'right')], ['Dock this panel at the bottom', '', () => act('dock', f, 'bottom')]].map(([text, hint, r]: any) => ({ group: 'Panel', text, hint, run: r })) : []),
    ...commands.value.map((c) => ({ group: 'Command', text: `${c.cmd}: ${c.desc}`, run: () => { cur().draft.value = c.cmd + ' '; toChat(); requestAnimationFrame(() => (document.querySelector('[data-mux=composer-input]') as any)?.focus()); } })),
    ...[['light', 'Light'], ['dark', 'Dark'], ['system', 'System']].map(([v, t]) => ({ group: 'Look', text: t + ' colours', run: () => { scheme.value = v; } })),
    { group: 'Engine', text: 'Check for updates', run: checkUpdate },
    { group: 'Engine', text: 'Restart serve', run: restartServe },
    ...sessions.value.slice(3, 80).map((s) => resumeEntry('Older sessions', s)),
  ];
  // Entries of a group stand together, groups in the order they first appear.
  const order = [...new Set(all.map((c) => c.group))];
  return all.sort((a, b) => order.indexOf(a.group) - order.indexOf(b.group));
}
function StockPalette() {
  const el = useRef<any>(null), [q, setQ] = useState(''), [sel, setSel] = useState(0), isOpen = paletteOpen.value;
  // layout effect: the dialog must have focus before the next key arrives, or fast typing loses its first letter
  useLayoutEffect(() => { if (isOpen) { setQ(''); setSel(0); el.current.showModal(); } else if (el.current.open) el.current.close(); }, [isOpen]);
  const words = q.toLowerCase().split(/\s+/).filter(Boolean), list: any[] = isOpen ? entries().filter((c: any) => words.every((w) => (c.group + ' ' + c.text + ' ' + (c.hint || '')).toLowerCase().includes(w))).slice(0, 160) : [];
  const go = (c?: any) => { paletteOpen.value = false; if (c) c.run(); };
  // The list ends between two rows, never through one.
  const listBox = useRef<any>(null);
  useLayoutEffect(() => {
    const box = listBox.current;
    if (!box) return;
    box.style.maxHeight = '';
    if (box.scrollHeight <= box.clientHeight) return;
    const top = box.getBoundingClientRect().top - box.scrollTop, limit = box.clientHeight;
    const whole = [...box.children].map((c: any) => c.getBoundingClientRect().bottom - top).filter((b) => b <= limit);
    if (whole.length) box.style.maxHeight = Math.ceil(whole[whole.length - 1]) + 'px';
  }, [isOpen, q]);
  const key = (e: any) => {
    const d = ({ ArrowDown: 1, ArrowUp: -1 } as any)[e.key];
    if (d && list.length) { e.preventDefault(); const n = (sel + d + list.length) % list.length; setSel(n); requestAnimationFrame(() => el.current.querySelector('[aria-selected=true]')?.scrollIntoView({ block: 'nearest' })); }
    if (e.key === 'Enter') { e.preventDefault(); go(list[sel]); }
  };
  return html`<dialog class="palette" ref=${el} aria-label="Command palette" data-mux="palette" onClose=${() => { paletteOpen.value = false; }} onClick=${(e: any) => e.target === el.current && go()}>
    <div class="p-in"><${Icon} name="search"/><input aria-label="Search commands" placeholder="Search panels, threads and commands" value=${q} onInput=${(e: any) => { setQ(e.target.value); setSel(0); }} onKeyDown=${key}/></div>
    <div class="p-list" role="listbox" ref=${listBox}>${list.map((c, i) => [c.group !== list[i - 1]?.group && html`<div key=${'g' + c.group} class="p-group" role="presentation">${c.group}</div>`,
      html`<button key=${c.group + c.text + i} role="option" tabindex="-1" aria-selected=${i === sel} onMouseMove=${() => i !== sel && setSel(i)} onClick=${() => go(c)}>${c.face !== undefined && html`<${ThreadFace} id=${c.face} state=${stateOf(session(c.face))} size=${18}/>`}<span class="p-text"><span class="marked">${c.text}</span></span><small>${c.hint || ''}</small></button>`])}
      ${isOpen && !list.length && html`<p class="muted">Nothing matches "${q}".</p>`}</div></dialog>`;
}
const Palette = register('palette', StockPalette);
sidebarHooks.foot = (what) => {
  if (what === 'commands') paletteOpen.value = true;
  else if (what === 'panels') (document.getElementById('m-panels') as any)?.showPopover();
  else openPanel(what);
};

// ---- keyboard
const DIR: Record<string, string> = { ArrowLeft: 'left', ArrowRight: 'right', ArrowUp: 'up', ArrowDown: 'down', KeyH: 'left', KeyL: 'right', KeyK: 'up', KeyJ: 'down' };
/** On a Mac, Option writes characters (@ on some layouts) and moves by words: in a field it belongs to the person typing. */
const mac = /^(Mac|iP)/.test(navigator.platform);
const inField = (t: any) => !!t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName) || !!t.closest?.('.monaco-editor, [data-keys=page]'));
addEventListener('keydown', (e) => {
  if ((e.ctrlKey || e.metaKey) && (e.target as Element).closest?.('[data-keys=page]')) return; // typed into the browser panel's page
  if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.code === 'KeyK') { e.preventDefault(); paletteOpen.value = !paletteOpen.value; return; }
  if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.code === 'KeyB') { e.preventDefault(); toggleSidebar(); return; }
  if (!e.altKey || e.getModifierState('AltGraph') || paletteOpen.value || (mac && inField(e.composedPath()[0]))) return;
  const f = ws().focus, d = DIR[e.code], n = /^Digit([1-4])$/.exec(e.code);
  if (d) verb(e.ctrlKey ? 'resize' : e.shiftKey ? 'move' : 'focus', d);
  else if (n) { if (e.shiftKey && f) act('send', f, +n[1] - 1); else act('workspace', +n[1] - 1); }
  else if (e.code === 'KeyF' && f) act('max', f);
  else if (e.code === 'KeyV' && f) act('float', f);
  else if (e.code === 'KeyQ' && f) closePanel(f);
  else return;
  e.preventDefault();
}, true);

function StockHeader() {
  const st = state(), calls = needs();
  if (pref('hideHeader')) return html`<button type="button" class="show-header" title="Show the top bar" aria-label="Show the top bar" onClick=${() => setPref('hideHeader', false)}><${Icon} name="chevron" size=${12}/></button>`;
  return html`<header data-mux="header">
    ${isPhone() && html`<button class="hb" aria-label=${'Threads and sessions' + (calls ? `, ${calls} need you` : '')} onClick=${toggleSidebar}><${Icon} name="menu"/>${calls > 0 && html`<span class="sign waiting"></span>`}</button>`}
    <h1 class="logo">MUX</h1>
    <nav class="spaces" aria-label="Workspaces">${spaces().map((w, i) => html`<button key=${i} aria-current=${w.current} class=${w.used ? 'used' : ''} title=${`Workspace ${i + 1} (Alt+${i + 1})`} onClick=${() => act('workspace', i)}>${i + 1}</button>`)}</nav>
    ${isPhone() ? html`<${ThreadFace} id=${current.value} state=${stateOf(cur())} size=${20}/><span class="grow where">${viewing.value?.title || threads.value.find((t) => t.id === current.value)?.name || cur().title.value || (current.value ? 'New thread' : 'Main')}</span>` : html`<span class="grow"></span>`}
    <span class=${'conn' + (st === 'connected' ? ' sr' : '')} role="status" data-mux="connection" data-state=${st}>${LABELS[st]}</span>
    <${Slot} name="header.actions"/>
    <button class="hb" title="Search everything (Ctrl+K)" aria-label="Search everything" onClick=${() => { paletteOpen.value = true; }}><${Icon} name="search"/></button>
    <${Menu} id="m-panels" icon="panels" title="Open a panel">${() => html`<${PanelMenu}/>`}<//>
    <${Menu} id="m-layout" icon="layout" title="Layout">${() => html`<${LayoutMenu}/>`}<//>
    <${Menu} id="m-look" icon="sun" title="Look and motion">${() => html`<${LookSettings}/>`}<//></header>`;
}
const Header = register('header', StockHeader);
function StockFooter() {
  const s = cur(), ok = state() === 'connected';
  // Nothing to report is nothing to read: "Ready" shows only when asked for. The height of the bar is fixed.
  const say = !ok ? ['bad', 'Reconnecting'] : s.ask.value ? ['wait', 'Needs your answer'] : s.working.value ? ['run', 'Working'] : pref('showReady') ? ['ok', 'Ready'] : null;
  return html`<footer data-mux="footer"><span class="fstate" role="status">${say && html`<span class=${'mark ' + say[0]}></span>${say[1]}`}</span>
    ${Object.entries(s.chips.value).map(([k, v]) => html`<span key=${k} class="fchip" title=${k}>${v}</span>`)}${!isPhone() && toasts.value.filter((t) => t.act).map((t) => html`<span key=${t.id} class="did" role="status">${t.text}<button type="button" class="link" onClick=${t.act.run}>${t.act.label}</button></span>`)}<span class="grow"></span><${LogButton}/>${graph.value.nodes.length > 1 && html`<button class="link" onClick=${() => openPanel('graph')}>${graph.value.nodes.length} runtimes</button>`}${health.value.version && html`<span class="fchip">${health.value.version}</span>`}<span class="keys fchip"><kbd>Ctrl K</kbd> search <kbd>Alt</kbd> + arrows to move around</span></footer>`;
}
const Footer = register('footer', StockFooter);
const Toasts = register('toast', () => html`<div class="toasts" role="status">${toasts.value.filter((t) => !t.act || isPhone()).map((t) => html`<div key=${t.id} class=${'toast' + (t.leaving ? ' leaving' : '')}>${t.from && html`<b>${t.from}</b>`} ${t.text}${t.act && html` <button type="button" class="link" onClick=${t.act.run}>${t.act.label}</button>`}</div>`)}</div>`);

function App() {
  if (connection.value === 'signin') return html`<header data-mux="header"><h1 class="logo">MUX</h1><span class="grow"></span><span class="conn" role="status" data-mux="connection" data-state="signin">sign in</span></header><${SignIn}/>`;
  return html`<${Header}/><${Workspace}/><${Footer}/><${Palette}/><${RowMenu}/><${Toasts}/>`;
}

applyLook();
applyPrefs();
startThemes(onEvent);
startAgentLook();   // before the extensions: it notes the page as it was before an agent's change
startExts();
if (SAFE) toast('Safe mode: the standard look, without styles and replaced parts of extensions. Open the page without safe=1 to leave it.');
render(h(App, null), document.getElementById('app')!);
attachHost();
start();
onEvent((s, e) => { if (s.id !== current.peek() && (e.type === 'select_request' || e.type === 'confirm_request' || e.type === 'multiselect_request' || e.type === 'input_request')) toast('A thread needs your answer. See the sidebar.'); });
effect(() => { const n = needs(); document.title = (n ? `(${n}) ` : '') + 'Mux-Swarm'; });
export { Part, api };
void connect();
