// Keeps a theme from making the page unusable, and measures whether its text can be read.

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
  for (const l of links) l.disabled = true;
  const without = now();
  for (const l of links) l.disabled = false;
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
