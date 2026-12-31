// The runtimes this browser knows and how they are linked. Kept in the old page's own storage key and shape, so
// layouts saved there open here.
import { signal } from 'mux';
import { token } from '../../connection.js';
import { peerToken } from './peers.js';

export interface Node { id: string; label: string; url: string; scheme: 'ws' | 'wss' | null; kind: string; x: number; y: number }
export interface Edge { id: string; from: string; to: string; kind: string }
export interface Graph { nodes: Node[]; edges: Edge[]; mainId: string | null; activeId: string | null; view: { x: number; y: number; k: number } }
export type Status = 'unknown' | 'checking' | 'online' | 'offline' | 'needs sign-in';

const KEY = 'mux.nodeGraph.v1';
export const NODE_W = 170, NODE_H = 58;
const uid = () => 'n_' + Math.random().toString(36).slice(2, 9);
export const normalizeUrl = (s: string) => String(s || '').trim().replace(/^(wss?|https?):\/\//i, '').replace(/\/+$/, '').replace(/\/ws$/i, '');

function load(): Graph {
  let s: any = null;
  try { s = JSON.parse(localStorage.getItem(KEY) || 'null'); } catch { /* damaged or blocked */ }
  const nodes: Node[] = (Array.isArray(s?.nodes) ? s.nodes : []).filter(Boolean).map((n: any) => ({
    id: n.id || uid(), label: n.label || n.url || 'Node', url: normalizeUrl(n.url), scheme: n.scheme === 'ws' || n.scheme === 'wss' ? n.scheme : null,
    kind: n.kind || 'runtime', x: +n.x || 0, y: +n.y || 0,
  }));
  const edges: Edge[] = (Array.isArray(s?.edges) ? s.edges : []).filter((e: any) => e?.from && e.to && e.from !== e.to)
    .map((e: any) => ({ id: e.id || uid(), from: e.from, to: e.to, kind: e.kind || 'manual' }));
  const v = s?.view || {};
  return { nodes, edges, mainId: s?.mainId ?? null, activeId: s?.activeId ?? null, view: { x: +v.x || 0, y: +v.y || 0, k: +v.k || 1 } };
}

export const graph = signal<Graph>(load());
export const statuses = signal<Record<string, Status>>({});
export const selected = signal<string | null>(null);

function commit(patch: Partial<Graph>) {
  const g = graph.value = { ...graph.peek(), ...patch };
  try { localStorage.setItem(KEY, JSON.stringify(g)); } catch { /* blocked or full */ }
}
addEventListener('storage', (e) => { if (e.key === KEY) graph.value = load(); });

export const nodeOf = (id: string | null) => graph.value.nodes.find((n) => n.id === id) || null;
export function addNode(url: string, at?: { x: number; y: number }, label?: string): Node {
  const g = graph.peek();
  // The first free place below the others, so a new node never lies on one.
  const free = (x: number, y: number) => g.nodes.every((o) => Math.abs(o.x - x) > 190 || Math.abs(o.y - y) > 80);
  let place = { x: 80, y: 80 };
  while (!free(place.x, place.y)) place = place.y > 600 ? { x: place.x + 220, y: 80 } : { ...place, y: place.y + 100 };
  const n: Node = { id: uid(), url: normalizeUrl(url), label: label || normalizeUrl(url) || 'Node', scheme: /^(wss|https):/i.test(url.trim()) ? 'wss' : null, kind: 'runtime', x: at?.x ?? place.x, y: at?.y ?? place.y };
  commit({ nodes: [...g.nodes, n], mainId: g.mainId || n.id });
  return n;
}
export const updateNode = (id: string, patch: Partial<Node>) => commit({ nodes: graph.peek().nodes.map((n) => (n.id === id ? { ...n, ...patch } : n)) });
export function deleteNode(id: string) {
  const g = graph.peek(), nodes = g.nodes.filter((n) => n.id !== id);
  commit({ nodes, edges: g.edges.filter((e) => e.from !== id && e.to !== id), mainId: g.mainId === id ? nodes[0]?.id ?? null : g.mainId, activeId: g.activeId === id ? null : g.activeId });
}
export const setMain = (id: string) => commit({ mainId: id });
export const setActive = (id: string | null) => commit({ activeId: id });
export const setView = (view: Graph['view']) => commit({ view });
export function addEdge(from: string, to: string) {
  const g = graph.peek();
  if (from !== to && !g.edges.some((e) => e.from === from && e.to === to)) commit({ edges: [...g.edges, { id: uid(), from, to, kind: 'manual' }] });
}
export const deleteEdge = (id: string) => commit({ edges: graph.peek().edges.filter((e) => e.id !== id) });
export function peersOf(id: string): Node[] {
  const ids = new Set(graph.value.edges.flatMap((e) => (e.from === id ? [e.to] : e.to === id ? [e.from] : [])));
  return graph.value.nodes.filter((n) => ids.has(n.id));
}

export const wsScheme = (n: Node) => n.scheme || (location.protocol === 'https:' ? 'wss' : 'ws');
/** The peer's socket. This serve's token goes to this serve only; another runtime gets the token typed for it. */
export function wsUrl(n: Node, query = ''): string | null {
  if (!n.url) return null;
  const q = new URLSearchParams(query), held = n.url === location.host ? token() : peerToken(n.url);
  if (held) q.set('token', held);
  const tail = q.toString();
  return `${wsScheme(n)}://${n.url}/ws${tail ? '?' + tail : ''}`;
}
export const httpUrl = (n: Node) => (n.url ? `${wsScheme(n) === 'wss' ? 'https' : 'http'}://${n.url}/` : null);

const probing = new Set<string>();
export function probe(n: Node): Promise<Status> {
  const url = wsUrl(n, 'replay=0');
  if (!url || probing.has(n.id)) return Promise.resolve(statuses.peek()[n.id] || 'unknown');
  probing.add(n.id);
  const set = (s: Status) => { statuses.value = { ...statuses.peek(), [n.id]: s }; };
  // A repeat test keeps what was found last until it knows more.
  if (!statuses.peek()[n.id] || statuses.peek()[n.id] === 'unknown') set('checking');
  return new Promise((resolve) => {
    let ws: WebSocket | null = null, done = false;
    const finish = (s: Status) => {
      if (done) return;
      done = true; probing.delete(n.id); clearTimeout(timer); set(s); resolve(s);
      try { ws?.close(); } catch { /* already closed */ }
    };
    // A browser does not say why a socket was refused. A runtime that answers over HTTP is there and wants a sign-in.
    let refused = false;
    const why = () => {
      if (done || refused) return;
      refused = true;
      fetch(httpUrl(n)! + 'api/health', { mode: 'no-cors', credentials: 'omit', cache: 'no-store' }).then(() => finish('needs sign-in'), () => finish('offline'));
    };
    const timer = setTimeout(() => finish('offline'), 4000);
    try {
      ws = new WebSocket(url);
      ws.onopen = () => finish('online');
      ws.onerror = ws.onclose = why;
    } catch { finish('offline'); }
  });
}
export const probeAll = () => graph.peek().nodes.forEach(probe);

/** The first visit starts with this serve as the main node. */
export function seed() {
  if (!graph.peek().nodes.length) {
    const n = addNode(location.host, { x: 60, y: 60 }, 'Main');
    commit({ mainId: n.id, activeId: n.id });
    selected.value = n.id;
  } else if (!graph.peek().activeId) {
    const me = graph.peek().nodes.find((n) => n.url === location.host);
    if (me) setActive(me.id);
  }
}
