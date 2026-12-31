// The built-in panels. Features that are not ported yet open today's page inside a panel, so nothing is a dead end.
import { html, useEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { register, partNames } from './parts.js';
import { Chat } from './chat.js';
import { SidebarPanel } from './sidebar.js';
import { Markdown } from './md.js';
import { LookSettings } from './look.js';
import { api, withThread } from '../api.js';
import { cur, send, commands, health, config, toast } from '../app.js';

export interface Panel { id: string; title: string; icon: string; from?: string; C: any; hidden?: boolean }

function Loaded({ path, children }: { path: string; children: (d: any) => any }) {
  const [d, set] = useState<any>(null), id = cur().id;
  useEffect(() => { set(null); api(path, {}, id).then(set, (e) => set({ error: e.message })); }, [path, id]);
  return d === null ? html`<p class="muted pad">Loading…</p>` : d.error && !d.items ? html`<p class="pad note error">${d.error}</p>` : children(d);
}

function Files() {
  const [path, setPath] = useState(''), [file, setFile] = useState<any>(null), id = cur().id;
  const enc = (p: string) => p.split('/').map(encodeURIComponent).join('/');
  const show = (f: any) => {
    if (f.isDir) { setPath(f.path); return; }
    setFile({ path: f.path, text: 'Loading…' });
    api('/api/read/sandbox/' + enc(f.path), {}, id).then((r) => setFile({ path: f.path, text: typeof r === 'string' ? r : r.content ?? r.text ?? JSON.stringify(r, null, 2) }), (e) => setFile({ path: f.path, text: e.message }));
  };
  if (file) return html`<div class="pad scroll"><div class="row"><button class="btn quiet" onClick=${() => setFile(null)}>Back</button><b>${file.path}</b><span class="grow"></span>
      <button class="btn" onClick=${() => { cur().draft.value += (cur().draft.peek() ? ' ' : '') + '@' + file.path + ' '; toast('Added to the message box.'); }}>Mention</button></div>
    ${/\.(md|markdown)$/i.test(file.path) ? html`<${Markdown} text=${file.text}/>` : html`<pre>${String(file.text).slice(0, 100000)}</pre>`}</div>`;
  return html`<div class="pad scroll"><div class="row"><h3>${path || 'Sandbox'}</h3><span class="grow"></span>${path && html`<button class="btn quiet" onClick=${() => setPath(path.split('/').slice(0, -1).join('/'))}>Up</button>`}</div>
    <${Loaded} path=${'/api/list/sandbox' + (path ? '/' + enc(path) : '')}>${(d: any) => html`<div class="filelist">${d.items.map((f: any) => html`<button key=${f.path} onClick=${() => show(f)}><${Icon} name=${f.isDir ? 'folder' : 'file'} size=${14}/><span>${f.name}</span><small>${f.isDir ? '' : f.size > 1024 ? Math.round(f.size / 1024) + ' KB' : f.size + ' B'}</small></button>`)}${!d.items.length && html`<p class="muted">Empty.</p>`}</div>`}<//></div>`;
}

const Catalog = ({ path, title }: { path: string; title: string }) => html`<div class="pad scroll"><h2>${title}</h2><${Loaded} path=${path}>${(d: any) => html`<ul class="plain d-list">${d.items.map((t: any) => html`<li key=${t.name}><b>${t.name}</b> <small>${t.server || ''}</small><p class="muted">${String(t.description || '').slice(0, 220)}</p></li>`)}</ul>`}<//></div>`;
const Tools = () => html`<${Catalog} path="/api/tools" title="Tools"/>`;
const Skills = () => html`<${Catalog} path="/api/skills" title="Skills"/>`;

function Extensions() {
  const session = cur(), decl = session.decl.value;
  const run = (c: string) => { send(c, session); toast('Sent ' + c + '. The reply appears in the chat.'); };
  return html`<div class="pad scroll"><h2>Extensions</h2>
    <div class="row wrap"><button class="btn" onClick=${() => run('/extensions')}>List extensions</button><button class="btn" onClick=${() => run('/refresh')}>Reload</button></div>
    <h3>Open extension panels</h3>${Object.keys(decl).length ? html`<ul class="plain">${Object.entries(decl).map(([id, d]: any) => html`<li key=${id}><button class="link" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: id }))}>${d.title || id}</button></li>`)}</ul>` : html`<p class="muted">None right now. A panel opened by an extension appears here and in the panel menu.</p>`}
    <h3>Parts an extension can replace</h3><p class="muted">${partNames().join(', ')}</p></div>`;
}

function Settings() {
  const h = health.value, c = config.value;
  return html`<div class="pad scroll"><h2>Look</h2><${LookSettings}/>
    <h2>Engine</h2><p class="muted">Version ${h.version || '?'} · port ${h.port || '?'} · sign-in ${c.serve?.authRequired ? 'on' : 'off'}</p>
    <div class="row wrap"><button class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'classic:settings' }))}>All other settings (classic)</button>
      <button class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'classic:config' }))}>Edit Config.json and Swarm.json (classic)</button></div></div>`;
}

function Commands() {
  const [q, set] = useState('');
  const list = commands.value.filter((c) => (c.cmd + ' ' + c.desc).toLowerCase().includes(q.toLowerCase()));
  return html`<div class="pad scroll"><h2>Commands</h2><input class="field" aria-label="Filter commands" placeholder="Filter commands" value=${q} onInput=${(e: any) => set(e.target.value)}/>
    <ul class="plain d-list">${list.map((c) => html`<li key=${c.cmd}><button onClick=${() => { cur().draft.value = c.cmd + ' '; dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'chat' })); }}><b>${c.cmd}</b> <small>${c.desc}</small></button></li>`)}</ul></div>`;
}

/** Today's page inside a panel, with one of its features opened. */
function Classic({ note, act }: { note: string; act?: (w: any) => void }) {
  const frame = useRef<any>(null), src = withThread('/', cur().id);
  const loaded = () => {
    if (!act) return;
    let tries = 0;
    const go = () => { try { act(frame.current.contentWindow); } catch { if (++tries < 10) setTimeout(go, 400); } };
    setTimeout(go, 700);
  };
  return html`<div class="frame-host"><p>${note} This part is still the classic UI. <a class="link" href=${src} target="_blank" rel="noopener">Open it in its own tab</a></p>
    <iframe ref=${frame} src=${src} title=${note} onLoad=${loaded}></iframe></div>`;
}
const classic = (id: string, title: string, icon: string, act?: (w: any) => void): Panel =>
  ({ id: 'classic:' + id, title, icon, from: 'classic', C: () => html`<${Classic} note=${title + '.'} act=${act}/>` });
const click = (id: string) => (w: any) => w.document.getElementById(id).click();

const own = (id: string, title: string, icon: string, C: any, extra: Partial<Panel> = {}): Panel => ({ id, title, icon, C: register('panel:' + id, C), ...extra });

export const panels: Panel[] = [
  own('chat', 'Chat', 'chat', Chat),
  own('sessions', 'Threads and sessions', 'list', () => html`<${SidebarPanel}/>`),
  own('files', 'Files', 'folder', Files),
  own('tools', 'Tools', 'terminal', Tools),
  own('skills', 'Skills', 'book', Skills),
  own('extensions', 'Extensions', 'puzzle', Extensions),
  own('commands', 'Commands', 'code', Commands),
  own('settings', 'Look and settings', 'sun', Settings),
  classic('workspace', 'File editor and workspace', 'edit', click('sidebarToggle')),
  classic('graph', 'Node graph and runtimes', 'grid', (w) => w.MuxNodeGraph.open()),
  classic('workflows', 'Workflows and schedules', 'activity', (w) => { w.MuxNodeGraph.open(); w.MuxFlows.show(); }),
  classic('browser', 'Browser panel', 'columns', (w) => w.MuxBrowser.open()),
  classic('voice', 'Voice input and live voice', 'activity'),
  classic('settings', 'All settings', 'gauge', (w) => w.MuxSettings.open()),
  classic('config', 'Config editor', 'edit', (w) => w.MuxEditor.open('config', 'config', 'Config.json')),
  classic('theme', 'Classic themes', 'sun', click('themeBtn')),
  classic('page', 'The whole classic page', 'layout'),
];

export async function restartServe() {
  if (!confirm('Restart the serve process? Running turns stop.')) return;
  try { await api('/api/restart', { method: 'POST' }); toast('Restarting. The page reconnects by itself.'); } catch (e: any) { toast(e.message); }
}
export async function checkUpdate() {
  try { const r = await api('/api/update'); toast(r.updateAvailable ? `Version ${r.latest} is available. Apply it from the classic settings.` : 'You are up to date.'); } catch (e: any) { toast(e.message); }
}
