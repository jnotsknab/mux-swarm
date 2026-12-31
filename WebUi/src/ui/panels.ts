// The built-in panels. Features that are not ported yet open today's page inside a panel, so nothing is a dead end.
import { html, useRef, useState } from 'mux';
import { register } from './parts.js';
import { Extensions, Source } from './apps.js';
import { Chat } from './chat.js';
import { SidebarPanel } from './sidebar.js';
import { Settings, updateCheck } from './settings.js';
import { Files } from './files/browser.js';
import { Tools, Skills, Output } from './files/catalog.js';
import { WorkspacePanel } from './files/editor.js';
import { api, withThread } from '../api.js';
import { cur, commands, toast } from '../app.js';

export interface Panel { id: string; title: string; icon: string; from?: string; C: any; hidden?: boolean }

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

const own = (id: string, title: string, icon: string, C: any, extra: Partial<Panel> = {}): Panel => ({ id, title, icon, C: register('panel:' + id, C), ...extra });

export const panels: Panel[] = [
  own('chat', 'Chat', 'chat', Chat),
  own('sessions', 'Threads and sessions', 'list', () => html`<${SidebarPanel}/>`),
  own('files', 'Files', 'folder', Files),
  own('workspace', 'Editor', 'edit', WorkspacePanel),
  own('output', 'Tool output', 'terminal', Output),
  own('tools', 'Tools', 'terminal', Tools),
  own('skills', 'Skills', 'book', Skills),
  own('extensions', 'Extensions', 'puzzle', Extensions),
  own('source', 'Extension source', 'code', Source),
  own('commands', 'Commands', 'terminal', Commands),
  own('settings', 'Settings', 'gauge', Settings),
  classic('graph', 'Node graph and runtimes', 'grid', (w) => w.MuxNodeGraph.open()),
  classic('workflows', 'Workflows and schedules', 'activity', (w) => { w.MuxNodeGraph.open(); w.MuxFlows.show(); }),
  classic('browser', 'Browser panel', 'columns', (w) => w.MuxBrowser.open()),
  classic('voice', 'Voice input and live voice', 'activity'),
  classic('page', 'The whole classic page', 'layout'),
];

export async function restartServe() {
  if (!confirm('Restart the serve process? Running turns stop.')) return;
  try { await api('/api/restart', { method: 'POST' }); toast('Restarting. The page reconnects by itself.'); } catch (e: any) { toast(e.message); }
}
export const checkUpdate = updateCheck;
