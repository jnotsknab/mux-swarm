// The page's link to serve: whether /ws is open, and the access token when serve.auth is on.
import { signal } from 'mux';

export type Connection = 'connecting' | 'connected' | 'offline' | 'signin';

export const connection = signal<Connection>('connecting');
export const rejected = signal(false);

// Same key as the classic page, so a tab that signed in there is signed in here (and the reverse).
const KEY = 'mux.auth.token';
let dropped = false;

export function token(): string {
  try { return sessionStorage.getItem(KEY) ?? ''; } catch { return ''; }
}

export function expired(): void {
  rejected.value = token() !== '';
  connection.value = 'signin';
}

export function signIn(value: string): void {
  try { sessionStorage.setItem(KEY, value); } catch { /* storage blocked: the sign-in form stays */ }
  connection.value = 'connecting';
  void connect();
}

function retry(): void {
  dropped = true;
  connection.value = 'offline';
  setTimeout(() => void connect(), 2000);
}

export async function connect(): Promise<void> {
  const held = token();
  try {
    // A browser cannot read why an upgrade was refused, so ask over HTTP first.
    const health = await fetch('/api/health', { headers: held ? { Authorization: `Bearer ${held}` } : {} });
    if (health.status === 401) {
      rejected.value = held !== '';
      connection.value = 'signin';
      return;
    }
    if (!health.ok) return retry();
    // After a restart the server may hold another build. This module's address names its build and stops resolving
    // then; reload rather than mix old and new files.
    if (dropped && (await fetch(import.meta.url, { method: 'HEAD', cache: 'no-store' })).status === 404) {
      location.reload();
      return;
    }
  } catch {
    return retry();
  }
  // This socket only says whether serve is there; each thread opens its own for events (session.ts).
  const url = new URL('/ws?replay=0', location.href);
  url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
  if (held) url.searchParams.set('token', held);
  const socket = new WebSocket(url);
  socket.onopen = () => { rejected.value = false; connection.value = 'connected'; };
  socket.onclose = retry;
}
