// The built-in panels.
import { html, useState } from 'mux';
import { ask } from './pop.js';
import { register } from './parts.js';
import { Extensions, Source } from './apps.js';
import { Chat } from './chat.js';
import { LogPanel } from './logpanel.js';
import { SidebarPanel } from './sidebar.js';
import { Settings, updateCheck } from './settings.js';
import { Files } from './files/browser.js';
import { Tools, Skills, Output } from './files/catalog.js';
import { WorkspacePanel } from './files/editor.js';
import { GraphPanel } from './graph/panel.js';
import { FlowsPanel } from './graph/flows.js';
import { BrowserPanel } from './browser.js';
import { VoicePanel } from './voice.js';
import { api } from '../api.js';
import { cur, commands, toast, session, send } from '../app.js';

export interface Panel { id: string; title: string; icon: string; from?: string; C: any; hidden?: boolean }

function Commands() {
  const [q, set] = useState('');
  const list = commands.value.filter((c) => (c.cmd + ' ' + c.desc).toLowerCase().includes(q.toLowerCase()));
  return html`<div class="pad scroll"><h2>Commands</h2><input class="field" aria-label="Filter commands" placeholder="Filter commands" value=${q} onInput=${(e: any) => set(e.target.value)}/>
    <ul class="plain d-list">${list.map((c) => html`<li key=${c.cmd}><button onClick=${() => { cur().draft.value = c.cmd + ' '; dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'chat' })); }}><b>${c.cmd}</b> <small>${c.desc}</small></button></li>`)}</ul></div>`;
}

const own = (id: string, title: string, icon: string, C: any, extra: Partial<Panel> = {}): Panel => ({ id, title, icon, C: register('panel:' + id, C), ...extra });

export const panels: Panel[] = [
  own('chat', 'Chat', 'chat', Chat),
  own('log', 'Log', 'lines', () => html`<${LogPanel}/>`),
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
  own('graph', 'Node graph', 'grid', GraphPanel),
  own('workflows', 'Workflows', 'activity', FlowsPanel),
  own('browser', 'Browser', 'globe', BrowserPanel),
  own('voice', 'Voice', 'mic', VoicePanel),
];

export async function restartServe() {
  if (!await ask({ title: 'Restart the server?', text: 'Running turns stop. The page reconnects by itself.', ok: 'Restart', danger: true })) return;
  try {
    // The new server starts with an empty history: note the conversation that is live, and resume it there.
    const main = session(''), live: string | undefined = (await api('/api/status', {}, ''))?.session;
    await api('/api/restart', { method: 'POST' });
    toast('Restarting. The page reconnects by itself.');
    if (!live) return;
    let down = false;
    const stop = main.conn.subscribe((state) => {
      if (state !== 'open') { down = true; return; }
      if (!down) return;
      stop();
      // Nothing was saved if no turn ran: then there is nothing to resume.
      api('/api/sessions/' + encodeURIComponent(live), {}, '').then(() => send('/resume ' + live, main), () => {});
    });
  } catch (e: any) { toast(e.message); }
}
export const checkUpdate = updateCheck;
