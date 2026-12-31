// Access tokens of linked runtimes, one per address. Kept for this tab, or on this computer when asked for.
// A token is only ever put into a request to the address it was typed for; this server's own token never is.
import { signal } from 'mux';

const KEY = 'muxui.peer.';
export const peersChanged = signal(0);
export function peerToken(url: string): string {
  try { return sessionStorage.getItem(KEY + url) || localStorage.getItem(KEY + url) || ''; } catch { return ''; }
}
export const peerKept = (url: string) => { try { return !!localStorage.getItem(KEY + url); } catch { return false; } };
export function setPeerToken(url: string, value: string, keep = false) {
  try {
    sessionStorage.removeItem(KEY + url);
    localStorage.removeItem(KEY + url);
    if (value) (keep ? localStorage : sessionStorage).setItem(KEY + url, value);
  } catch { /* storage blocked: the runtime stays signed out */ }
  peersChanged.value++;
}
