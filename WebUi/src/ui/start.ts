// "Get started" (Runtime/gallery/onboarding): the quiet offer on the start page, the ways to open it, and what it asks the
// page to do. The extension itself has no access to the conversation's commands.
import { html, signal, useEffect } from 'mux';
import { api } from '../api.js';
import { open, session, sessions, stored, toast } from '../app.js';
import { exts, extInfo, layoutHook, openPanel, post, refreshExts, tell } from './ext.js';
import { ask } from './pop.js';
import { run } from './composer.js';

export const START = 'onboarding';
/** Changes with each release that has news to show. */
const NEWS = '0.16.0';
const seen = stored('startSeen', ''), there = signal(false);

/** Open the panel beside the conversation, on a part of it if one is named. */
export async function openStart(tab = ''): Promise<void> {
  seen.value = NEWS;
  if (tab) { try { localStorage.setItem(`ext.${START}.view.tab`, JSON.stringify(tab)); } catch { /* storage blocked */ } dispatchEvent(new CustomEvent('mux:start-tab', { detail: tab })); }
  if (!extInfo.value.enabled) {
    if (!await ask({ title: 'Turn extensions on?', text: 'Get started is an extension, and extensions are off. Turning them on also gives your agent the tools to build and open them.', ok: 'Turn them on' })) return;
    if (!await tell(post('/api/extensions-on'))) return;
    await refreshExts();
  }
  const id = START + '/view', placed = JSON.stringify(layoutHook.read()).includes(`"${id}"`);
  // One the user installed for good has no copy to open.
  if (exts.value.some((x) => x.name === START && x.state === 'on')) openPanel(id); else if (!await tell(post(`/api/gallery/${START}/open`))) return;
  // At the edge of the window it stays in view while the tour opens other panels. A phone shows a dock over the chat, so not there.
  if (!placed && innerWidth >= 760) layoutHook.apply([{ op: 'dock', panel: id, side: 'right' }]);
}

/** On the start page until it was opened or closed once. Someone with saved sessions is not new here, but this version is. */
export function Offer() {
  useEffect(() => { if (seen.value !== NEWS) api('/api/gallery').then((l) => { there.value = Array.isArray(l) && l.some((a: any) => a.name === START); }, () => {}); }, []);
  if (seen.value === NEWS || !there.value) return null;
  const known = sessions.value.length > 0;
  return html`<div class="ext-tell start-offer" style="margin: 0 0 18px" role="region" aria-label="Get started"><span class="grow">${known ? 'Mux has a new page, and it can be made yours.' : 'New here? Set Mux up with your agent, or look around.'}</span>
    <button type="button" class="btn main" onClick=${() => openStart(known ? 'new' : 'make')}>${known ? 'See what is new' : 'Get started'}</button>
    <button type="button" class="btn quiet" onClick=${() => { seen.value = NEWS; toast('It stays under Extensions and /onboard.'); }}>No thanks</button></div>`;
}

// The setup runs in the main conversation: hooks, tools and extensions belong to that process, not to a thread.
addEventListener('mux:onboard', (e: any) => {
  const wish = String(e.detail || '').replace(/\s+/g, ' ').trim(), main = session('');
  if (!wish) return;
  open(''); openPanel('chat');
  if (main.working.peek()) { toast('The main conversation is still working. Stop it or wait, then press the button again.'); return; }
  void run(main, '/onboard ' + wish);   // asks first when a session is open
});
