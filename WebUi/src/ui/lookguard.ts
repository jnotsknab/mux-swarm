// Keeps a theme or an app's style from making the page unusable, and measures whether its text can be read.
import { effect } from 'mux';
import { connection } from '../connection.js';

/** Safe mode (?safe=1): the standard look and layout, without the styles of extensions. */
export const SAFE = new URLSearchParams(location.search).get('safe') === '1';

const NEEDED: [string, string][] = [['[data-mux=composer-input]', 'the message box'], ['[data-mux=header]', 'the top bar']];
/** Can it be seen and clicked? */
function usable(el: Element): boolean {
  const r = el.getBoundingClientRect();
  if (r.width < 40 || r.height < 10 || !(el as any).checkVisibility?.({ opacityProperty: true, visibilityProperty: true })) return false;
  for (let e: Element | null = el, o = 1; e; e = e.parentElement) if ((o *= Number(getComputedStyle(e).opacity)) < 0.25) return false;
  const at = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
  return !!at && el.contains(at);
}
/** What a style sheet takes away, or ''. Compared with the page without it: what is closed anyway is not its fault. */
export function harm(links: HTMLLinkElement[]): string {
  const now = () => NEEDED.filter(([s]) => { const el = document.querySelector(s); return !!el && usable(el); }).map(([, name]) => name);
  const withIt = now();
  const without = apart(links, now);
  const lost = without.filter((n) => !withIt.includes(n));
  return lost.length ? `it hides or covers ${lost.join(' and ')} (an overlay needs pointer-events: none)` : '';
}

const pen = document.createElement('canvas').getContext('2d', { willReadFrequently: true })!;
/** Any CSS colour as red, green, blue, alpha. */
function rgba(c: string): number[] {
  pen.clearRect(0, 0, 1, 1); pen.fillStyle = '#000'; pen.fillStyle = c; pen.fillRect(0, 0, 1, 1);
  const d = pen.getImageData(0, 0, 1, 1).data;
  return [d[0], d[1], d[2], d[3] / 255];
}
export const hexOf = (c: string) => '#' + rgba(c).slice(0, 3).map((v) => v.toString(16).padStart(2, '0')).join('');
const over = (a: number[], b: number[]) => [0, 1, 2].map((i) => a[i] * a[3] + b[i] * (1 - a[3])).concat(1);
const lum = (c: number[]) => { const [r, g, b] = c.map((x) => { const s = x / 255; return s <= 0.04 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
const ratio = (a: number[], b: number[]) => { const x = lum(a), y = lum(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); };
function behind(el: Element): number[] {
  const layers: number[][] = [];
  for (let e: Element | null = el; e; e = e.parentElement) { const c = rgba(getComputedStyle(e).backgroundColor); if (c[3] > 0) layers.push(c); if (c[3] > 0.99) break; }
  return layers.reverse().reduce((under, c) => over(c, under), [255, 255, 255, 1]);
}
/** The page's text on its background: below 2 nobody can read it. */
export function textContrast(): number { const s = getComputedStyle(document.documentElement), v = (k: string) => rgba(s.getPropertyValue(k).trim()); return ratio(v('--text'), v('--bg')); }
const READ: [string, string][] = [['.prose', 'replies'], ['[data-mux=msg-user]', 'your messages'], ['[data-mux=composer-input]', 'the message box'], ['.tool-row b', 'tool calls'], ['.tool-row .target', 'tool targets'],
  ['.dateline time', 'times'], ['.thr .name', 'thread names'], ['.thr .l2', 'thread lines'], ['.ses .name', 'session names'], ['.tab[aria-selected=true]', 'tab titles'], ['.btn.main', 'main buttons'], ['footer', 'the bottom line'], ['.prose code', 'code']];
/** Text that is hard to read: below 4.5 to 1. `own`: also the colours of parts not on screen, for a look someone just made. */
export function faint(own: boolean): string[] {
  const out: string[] = [];
  for (const [sel, name] of READ) {
    const el = [...document.querySelectorAll(sel)].find((e) => e.getClientRects().length > 0);
    if (!el) continue;
    const under = behind(el), n = ratio(over(rgba(getComputedStyle(el).color), under), under);
    if (n < 4.5) out.push(`${name} ${n.toFixed(1)}`);
  }
  if (!own) return out;
  const s = getComputedStyle(document.documentElement), v = (k: string) => rgba(s.getPropertyValue(k).trim() || '#000'), bg = v('--bg');
  for (const [a, b] of [['--text', '--bg'], ['--text', '--card'], ['--text', '--input'], ['--muted', '--card'], ['--accent', '--card'], ['--on-accent', '--accent'], ['--red', '--card'], ['--amber', '--card'], ['--green', '--card']]) {
    const under = over(v(b), bg), n = ratio(over(v(a), under), under), want = a === '--text' || a === '--muted' || a === '--on-accent' ? 4.5 : 3;
    if (n < want) out.push(`${a} on ${b} ${n.toFixed(1)}`);
  }
  return out;
}

// ---- While the page runs: a style that takes away a question of the agent or the way back to the normal look is turned
// off, also when it does so later. The sign-in form never has styles of apps. An app's own script is not covered by this.
type Sheet = HTMLLinkElement | HTMLStyleElement;
interface Guarded { off: (why: string) => void; ban: boolean }
const guarded = new Map<Sheet, Guarded>(), banned = new Set<string>();
const hrefOf = (el: Sheet) => el.getAttribute('href') || '';
const put = (el: Sheet) => { el.media = connection.peek() === 'signin' || banned.has(hrefOf(el)) ? 'not all' : ''; };
/** Watch a style of an app or theme. `off` tells the user and undoes it; `ban`: this very file stays off, an edited one gets a new chance. */
export function guard(el: Sheet, off: (why: string) => void, ban = false) { guarded.set(el, { off, ban }); put(el); }
export function unguard(el: Sheet) { guarded.delete(el); el.media = ''; }
effect(() => { connection.value; for (const el of guarded.keys()) put(el); });

/** Runs fn with a rule on every element that no other style can beat: !important in the first layer wins. */
function forced<T>(rule: string, fn: () => T): T {
  const s = document.head.appendChild(document.createElement('style'));
  s.textContent = `@layer base{*,*::before,*::after{${rule}!important}}`;
  try { return fn(); } finally { void document.documentElement.offsetWidth; s.remove(); }
}
/** Runs fn as if these styles were not there. Nothing is painted in between. */
const apart = <T,>(els: Sheet[], fn: () => T): T => forced('transition:none', () => {
  const was = els.map((el) => el.media);
  for (const el of els) el.media = 'not all';
  try { return fn(); } finally { els.forEach((el, i) => { el.media = was[i]; }); }
});

const dim = (filter: string) => [...filter.matchAll(/(opacity|brightness|contrast|blur)\(([\d.]+)/g)].some(([, f, n]) => (f === 'blur' ? +n >= 3 : +n < 0.3));
/** Does what lies over the page hide what is under it? Lines and grain with gaps do not. */
function hides(el: Element, pseudo?: string): boolean {
  const s = getComputedStyle(el, pseudo);
  if (pseudo && (s.content === 'none' || s.content === 'normal')) return false;
  const o = Number(s.opacity), image = s.backgroundImage;
  if (o < 0.5 || s.visibility !== 'visible') return false;
  if (rgba(s.backgroundColor)[3] * o > 0.5 || dim((s as any).backdropFilter || '')) return true;
  return image !== 'none' && ![...image.matchAll(/(?:rgba\([^)]*,|\/)\s*([\d.]+)\)/g)].some((m) => +m[1] < 0.6);
}
/** Scrolled out of view by the user: not hidden. */
function away(el: Element, x: number, y: number): boolean {
  for (let e = el.parentElement; e; e = e.parentElement) {
    if (e.scrollHeight <= e.clientHeight || !/auto|scroll/.test(getComputedStyle(e).overflowY)) continue;
    const r = e.getBoundingClientRect(), at = y - r.top + e.scrollTop;
    if ((y < r.top || y > r.bottom) && x >= r.left && x <= r.right && at >= 0 && at <= e.scrollHeight) return true;
  }
  return false;
}
function lost(el: Element, r: DOMRect | undefined, click: boolean): boolean {
  if (!r || r.width < 3 || r.height < 7 || !(el as any).checkVisibility({ opacityProperty: true, visibilityProperty: true })) return true;
  for (let e: Element | null = el, o = 1; e; e = e.parentElement) { const s = getComputedStyle(e); if ((o *= Number(s.opacity)) < 0.25 || dim(s.filter)) return true; }
  const x = r.left + Math.min(r.width / 2, 8), y = r.top + r.height / 2;
  if (away(el, x, y)) return false;
  if (click) return !el.contains(document.elementFromPoint(x, y));
  const s = getComputedStyle(el), under = behind(el);
  if (ratio(over(rgba((s as any).webkitTextFillColor || s.color), under), under) < 1.5) return true;
  // What lets clicks through is left out by the browser here, so everything takes clicks while this looks (see broken).
  for (const top of document.elementsFromPoint(x, y)) {
    if (top === el || el.contains(top)) return false;
    if (top.contains(el) ? hides(top, '::before') || hides(top, '::after') : hides(top) || hides(top, '::before') || hides(top, '::after')) return true;
  }
  return true;
}
/** What the user needs and cannot see, read or press now: each element or text, and the name of its part. */
function broken(): Map<Node, string> {
  const out = new Map<Node, string>(), menu = document.querySelector('#m-look:popover-open');
  if (!menu && document.querySelector('dialog[open], :popover-open')) return out;
  const parts: [string, Element | null][] = menu ? [['the menu Look and motion', menu]]
    : [['the question of the agent', document.querySelector('[data-mux=ask]')], ['the button Look and motion', document.querySelector('[popovertarget=m-look]')]];
  for (const [name, box] of parts) {
    if (!box) continue;
    const press = [box, ...box.querySelectorAll('*')].filter((e) => e.matches('button, input, textarea, select'));
    for (const e of press) if (lost(e, e.getBoundingClientRect(), true)) out.set(e, name);
    const texts: Text[] = [], walk = document.createTreeWalker(box, NodeFilter.SHOW_TEXT);
    while (walk.nextNode() && texts.length < 60) { const t = walk.currentNode as Text; if (t.data.trim() && !t.parentElement!.closest('.keys, kbd, option, svg')) texts.push(t); }
    forced('pointer-events:auto', () => {
      for (const t of texts) { const g = document.createRange(); g.selectNodeContents(t); if (lost(t.parentElement!, g.getClientRects()[0], false)) out.set(t, name); }
      for (const e of press) if (lost(e, e.getBoundingClientRect(), false)) out.set(e, name);
    });
  }
  return out;
}
let before = new Set<Node>(), harmless = 0;
function watch() {
  for (const el of guarded.keys()) if (!el.isConnected) guarded.delete(el);
  const on = [...guarded.keys()].filter((el) => el.media !== 'not all');
  if (!on.length || document.hidden || Date.now() < harmless) return;
  // Twice in a row: not a card that is just fading in.
  const seen = broken(), now = [...seen.keys()].filter((n) => before.has(n));
  before = new Set(seen.keys());
  if (!now.length) return;
  // Compared with the page without the style: what is hidden anyway (a label for screen readers) is not its fault.
  const taken = (els: Sheet[]) => { const left = apart(els, broken); return now.filter((n) => !left.has(n)); };
  const all = taken(on);
  if (!all.length) { harmless = Date.now() + 3000; return; }
  const guilty = on.filter((el) => taken([el]).length), why = `it hides or covers ${[...new Set(all.map((n) => seen.get(n)))].join(' and ')}`;
  for (const el of guilty.length ? guilty : on) {
    const g = guarded.get(el);
    if (!g) continue;
    if (g.ban) { banned.add(hrefOf(el)); put(el); } else guarded.delete(el);
    g.off(why);
  }
}
setInterval(watch, 1000);
