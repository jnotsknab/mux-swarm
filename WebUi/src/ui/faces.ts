// One small character per thread, cut like a printer's ornament: a solid figure whose eyes and badge say what the
// thread is doing. The figure comes from the thread's id and is remembered, so it survives a reload and a rename.
import { html, signal } from 'mux';

/** The states a face can show, and the word each one is read out as. */
export const FACE_WORDS: Record<string, string> = { idle: 'Quiet', working: 'Working', waiting: 'Needs you', unread: 'New reply', failed: 'Failed', done: 'Done' };

/** Outline on a 24 grid, height of the eyes, half the distance between them. */
type Figure = [path: string, eyes: number, apart?: number];
const FIGURES: Record<string, Figure> = {
  cat: ['M4.5 3.2 9 6.2a10 10 0 0 1 6 0l4.5-3v9.6c1 5.4-2.6 8.7-7.5 8.7s-8.5-3.3-7.5-8.7z', 12.6],
  ghost: ['M4 20.8V11a8 8 0 0 1 16 0v9.8l-2.7-2-2.6 2-2.7-2-2.7 2-2.6-2z', 10.8],
  drop: ['M12.6 1.8c.5 4 7.4 6.4 7.4 12.2a8 7.6 0 0 1-16 0c0-5.2 5.6-6.4 8.6-12.2z', 13.8],
  hare: ['M7.4 1.8c2.3 0 3 3.8 3.2 6.5h2.8c.2-2.7.9-6.5 3.2-6.5 2.6 0 1.9 5 1 8.2 1.5 1.3 2.2 3 2.2 5 0 4-3.3 6.5-7.8 6.5S4.2 19 4.2 15c0-2 .7-3.7 2.2-5-.9-3.2-1.6-8.2 1-8.2z', 14.4],
  robot: ['M11.2 6V4.5a2 2 0 1 1 1.6 0V6h4.7a2 2 0 0 1 2 2v2.6h1.7v5h-1.7V19a2 2 0 0 1-2 2h-11a2 2 0 0 1-2-2v-3.4H2.8v-5h1.7V8a2 2 0 0 1 2-2z', 12.4],
  mushroom: ['M12 2.5c5.8 0 10 3.9 10 8.3 0 2.2-1.7 3-4.3 3l.9 7.7H5.4l.9-7.7c-2.6 0-4.3-.8-4.3-3 0-4.4 4.2-8.3 10-8.3z', 9.4],
  cloud: ['M7 20a5 5 0 0 1-2.4-9.3 4.6 4.6 0 0 1 4.7-5.6 5.2 5.2 0 0 1 9 2.3 4.3 4.3 0 0 1 1.6 5.4A4 4 0 0 1 17 20z', 13.2],
  heart: ['M12 21.6C5 16.8 1.5 13 1.5 8.4A5.6 5.6 0 0 1 12 5.9a5.6 5.6 0 0 1 10.5 2.5c0 4.6-3.5 8.4-10.5 13.2z', 10.4],
  fish: ['M22 12c-2.2-4.7-5.8-7.5-9.8-7.5-3.3 0-5.7 1.7-7.3 4.4L1 5.7c.8 4.2.8 8.4 0 12.6l3.9-3.2c1.6 2.7 4 4.4 7.3 4.4 4 0 7.6-2.8 9.8-7.5z', 11, 2.8],
  bell: ['M12 1.8a2 2 0 0 1 1.9 2.6c3 .9 4.9 3.5 4.9 6.9 0 3.6 1 5 2.7 6.7H2.5c1.7-1.7 2.7-3.1 2.7-6.7 0-3.4 1.9-6 4.9-6.9A2 2 0 0 1 12 1.8zM9.3 19.3h5.4a2.7 2.7 0 0 1-5.4 0z', 11.6],
  frog: ['M6.6 4.2a3.9 3.9 0 0 1 3.7 2.6 12 12 0 0 1 3.4 0 3.9 3.9 0 1 1 6.5 4c1.2 1.3 1.9 2.9 1.9 4.5 0 3.7-4.4 5.7-10.1 5.7S1.9 19 1.9 15.3c0-1.6.7-3.2 1.9-4.5a3.9 3.9 0 0 1 2.8-6.6z', 8.3, 5.3],
  house: ['M15.8 6V3.2h2.9v5.5L22 12h-2.4v9.3H4.4V12H2l10-9.7z', 13.4],
  crown: ['M2.6 4.2l5 4.1L12 2.2l4.4 6.1 5-4.1L19.6 20.5H4.4z', 14.2],
  bird: ['M3.5 12.5C3.5 7.5 7 4 11.6 4c4 0 6.7 2.3 7.3 5.7l3.6 1.6-3.6 1.7c-.1 5-3.4 8-7.6 8-2 0-3.6-.6-4.9-1.7L2 21l1.9-5a10 10 0 0 1-.4-3.5z', 10.2, 2.8],
  cup: ['M4 6h15.5v2.2h.4a3.6 3.6 0 0 1 0 7.2h-1.2A6.3 6.3 0 0 1 13 20.5h-2.5A6.5 6.5 0 0 1 4 14zM19.5 10.2v3.2h.4a1.6 1.6 0 0 0 0-3.2z', 11.6, 2.9],
};
/** Kept for the main conversation: no thread is ever given it. */
const MAIN: Figure = ['M12 1.5l2.3 3.3 3.9-1 .1 4 3.7 1.7-2.2 3.3 1.9 3.6-3.9 1.1-.8 4-3.8-1.3L12 23l-2.4-2.8-3.8 1.3-.8-4-3.9-1.1L3 12.8.9 9.5l3.7-1.7.1-4 3.9 1z', 12.4];
const NAMES = Object.keys(FIGURES), CUTS = 2;

const hash = (s: string) => { let h = 2166136261; for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619); h ^= h >>> 15; h = Math.imul(h, 2246822519); return (h ^ (h >>> 13)) >>> 0; };

/** Which figure each open thread has: figure + 15 * cut. The id decides; a figure that is taken goes to the next free
 *  one. All figures are used once before the outlined cut of one appears. */
export function assign(ids: string[], held: Record<string, number>): Record<string, number> {
  const next: Record<string, number> = {}, used = new Set<number>(), all = NAMES.length * CUTS;
  for (const id of ids) { const h = held[id]; if (Number.isInteger(h) && h >= 0 && h < all && !used.has(h)) { next[id] = h; used.add(h); } }
  for (const id of ids) {
    if (id in next) continue;
    const first = hash(id) % NAMES.length;
    let at = first;
    for (let cut = 0; cut < CUTS && used.has(at); cut++) for (let i = 0; i < NAMES.length; i++) { at = cut * NAMES.length + (first + i) % NAMES.length; if (!used.has(at)) break; }
    next[id] = at; used.add(at);
  }
  return next;
}
const KEY = 'muxui.faces';
const read = (): Record<string, number> => { try { const v = JSON.parse(localStorage.getItem(KEY) || '{}'); return v && typeof v === 'object' ? v : {}; } catch { return {}; } };
const faces = signal<Record<string, number>>(read());
/** Called with the open threads whenever that list changes. */
export function seat(ids: string[]) {
  const now = faces.peek(), next = assign(ids, now);
  if (ids.length === Object.keys(now).length && ids.every((id) => now[id] === next[id])) return;
  faces.value = next;
  try { localStorage.setItem(KEY, JSON.stringify(next)); } catch { /* storage blocked: the id alone decides next time */ }
}

const EYES: Record<string, (l: number, r: number, y: number) => any> = {
  idle: (l, r, y) => html`<path class="line" d=${`M${l - 1.6} ${y}q1.6 1.5 3.2 0M${r - 1.6} ${y}q1.6 1.5 3.2 0`}/>`,
  working: (l, r, y) => html`<ellipse cx=${l} cy=${y} rx="1.4" ry="2"/><ellipse cx=${r} cy=${y} rx="1.4" ry="2"/>`,
  waiting: (l, r, y) => html`<circle cx=${l} cy=${y} r="2.5"/><circle cx=${r} cy=${y} r="2.5"/><circle class="ink" cx=${l} cy=${y - .6} r="1.1"/><circle class="ink" cx=${r} cy=${y - .6} r="1.1"/>`,
  failed: (l, r, y) => html`<path class="line" d=${`M${l - 1.5} ${y - 1.5}l3 3m0-3l-3 3M${r - 1.5} ${y - 1.5}l3 3m0-3l-3 3`}/>`,
  done: (l, r, y) => html`<path class="line" d=${`M${l - 1.7} ${y + .9}q1.7-2.8 3.4 0M${r - 1.7} ${y + .9}q1.7-2.8 3.4 0`}/>`,
};
/** It has something to say: the same open eyes over an open mouth. */
EYES.unread = (l, r, y) => html`<ellipse cx=${l} cy=${y - .8} rx="1.3" ry="1.7"/><ellipse cx=${r} cy=${y - .8} rx="1.3" ry="1.7"/><ellipse cx=${(l + r) / 2} cy=${y + 3.4} rx="1.9" ry="1.5"/>`;
/** The badge at the lower right: dots, a question mark, a letter, an exclamation mark, a tick. */
const BADGE: Record<string, any> = {
  working: html`<path d="M3 6h.01M6 6h.01M9 6h.01"/>`, waiting: html`<path d="M4.3 4.6a1.8 1.8 0 1 1 2.6 1.7q-.9.4-.9 1.1M6 9.2h.01"/>`,
  unread: html`<path d="M1.6 2.6L6 6.8l4.4-4.2"/>`, failed: html`<path d="M6 2.9v3.7M6 9h.01"/>`, done: html`<path d="M3.5 6.3l1.8 1.8 3.3-3.9"/>`,
};

/**
 * The face of a thread: `id` picks the figure ('' is the main conversation), `state` one of FACE_WORDS. It is an
 * image named by its state; pass `label=""` where the state is already said in words next to it.
 */
export function ThreadFace({ id = '', state = 'idle', size = 26, label }: { id?: string; state?: string; size?: number; label?: string }) {
  const n = faces.value[id] ?? hash(id) % NAMES.length, s = EYES[state] ? state : 'idle';
  const [path, y, apart = 3.1] = id ? FIGURES[NAMES[n % NAMES.length]] : MAIN, cut = id ? Math.floor(n / NAMES.length) : 0;
  const word = label ?? FACE_WORDS[s];
  return html`<span class=${`face is-${s} cut-${cut}${size === 26 ? '' : ' sized'}`} style=${size === 26 ? undefined : `--face:${size}px`} role=${word ? 'img' : undefined} aria-label=${word || undefined} aria-hidden=${word ? undefined : 'true'} title=${word || undefined} data-face=${id ? NAMES[n % NAMES.length] : 'main'}>
    <svg class="fig" viewBox="0 0 24 24"><path d=${path}/></svg>
    <svg class="eyes" viewBox="0 0 24 24">${EYES[s](12 - apart, 12 + apart, y)}</svg>
    ${BADGE[s] && html`<svg class="tell" viewBox="0 0 12 12">${BADGE[s]}</svg>`}</span>`;
}
