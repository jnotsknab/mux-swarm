// The main chat can talk to another runtime (the old page's "navigate"). Chosen explicitly, kept for this tab only,
// and shown until the user goes back.
import { signal } from 'mux';
import { peerToken } from './peers.js';

const KEY = 'muxui.graph.remote';
type Remote = { url: string; label: string; scheme: string } | null;
const read = (): Remote => { try { return JSON.parse(sessionStorage.getItem(KEY) || 'null'); } catch { return null; } };
export const remote = signal<Remote>(read());
export function setRemote(next: Remote) {
  remote.value = next;
  try { if (next) sessionStorage.setItem(KEY, JSON.stringify(next)); else sessionStorage.removeItem(KEY); } catch { /* storage blocked */ }
}
/** The socket address of the main thread when it points elsewhere, with that runtime's own token if one was given. */
export const remoteSocket = (thread: string): string | null => {
  const r = remote.peek();
  if (thread || !r) return null;
  const held = peerToken(r.url);
  return `${r.scheme}://${r.url}/ws?replay=all${held ? '&token=' + encodeURIComponent(held) : ''}`;
};
