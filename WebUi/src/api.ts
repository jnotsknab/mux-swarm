// The HTTP side of serve: one helper that carries the access token and the thread parameter.
import { token, expired } from './connection.js';

export function withThread(path: string, thread: string): string {
  return thread ? path + (path.includes('?') ? '&' : '?') + 'thread=' + encodeURIComponent(thread) : path;
}

export async function api(path: string, opts: any = {}, thread = ''): Promise<any> {
  const held = token();
  const headers: Record<string, string> = { ...(opts.headers || {}) };
  if (held) headers.Authorization = `Bearer ${held}`;
  let body = opts.body;
  if (opts.json !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(opts.json); }
  const r = await fetch(withThread(path, thread), { method: opts.method || (opts.json !== undefined ? 'POST' : 'GET'), headers, body });
  if (r.status === 401) expired();
  const type = r.headers.get('content-type') || '';
  const data = type.includes('json') ? await r.json() : await r.text();
  if (r.ok && type.includes('text/html')) throw new Error('This server has no ' + path.split('?')[0]);
  if (!r.ok) throw new Error((data && data.error) || (typeof data === 'string' && data) || r.statusText);
  return data;
}
