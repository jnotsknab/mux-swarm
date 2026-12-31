// Show a saved session in the conversation panel, asked for by an app:
// dispatchEvent(new CustomEvent('mux:open-session', { detail: { name, title } })). Reading only; the open session goes on.
import { current, toast } from '../app.js';
import { loadHistory } from '../session.js';
import { viewing } from './chat.js';

addEventListener('mux:open-session', async (e: any) => {
  const name = String(e.detail?.name || ''), title = String(e.detail?.title || name);
  if (!name) return;
  viewing.value = { name, title, parts: null };
  dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'chat' }));
  try {
    const parts = await loadHistory(name, current.peek());
    if (viewing.peek()?.name === name) viewing.value = { name, title, parts };
  } catch (err: any) { toast('Could not load the session: ' + err.message); if (viewing.peek()?.name === name) viewing.value = null; }
});
