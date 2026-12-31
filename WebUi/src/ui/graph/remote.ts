// The main chat can talk to another runtime (the old page's "navigate"). Chosen explicitly, kept for this tab only,
// and shown until the user goes back.
import { signal } from 'mux';

const KEY = 'muxui.graph.remote';
type Remote = { url: string; label: string; scheme: string } | null;
const read = (): Remote => { try { return JSON.parse(sessionStorage.getItem(KEY) || 'null'); } catch { return null; } };
export const remote = signal<Remote>(read());
export function setRemote(next: Remote) {
  remote.value = next;
  try { if (next) sessionStorage.setItem(KEY, JSON.stringify(next)); else sessionStorage.removeItem(KEY); } catch { /* storage blocked */ }
}
/** The socket address of the main thread when it points elsewhere. No token goes along. */
export const remoteSocket = (thread: string): string | null => {
  const r = remote.peek();
  return !thread && r ? `${r.scheme}://${r.url}/ws?replay=all` : null;
};
