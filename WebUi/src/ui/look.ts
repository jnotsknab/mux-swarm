// Theme, light or dark, custom colours and motion. Motion is "full" unless the user chooses otherwise in the app.
// The theme choice is kept under the old page's keys (mux-theme-state, mux-theme-variant.<id>), so it carries over.
import { html, signal, effect } from 'mux';
import { stored } from '../app.js';
import { api } from '../api.js';
import { exts } from './ext.js';
import { COLOUR_THEMES } from './themes.js';

const read = (key: string): string | null => { try { return localStorage.getItem(key); } catch { return null; } };
const write = (key: string, value: string) => { try { localStorage.setItem(key, value); } catch { /* storage blocked */ } };
const renamed = (id: string) => (id === 'broadsheet' ? 'gazette' : id);
function savedTheme(): { id: string; overrides: Record<string, string> } {
  try {
    const s = JSON.parse(read('mux-theme-state') || 'null');
    if (s?.id) return { id: renamed(String(s.id)), overrides: s.overrides || {} };
    const own = JSON.parse(read('muxui.theme') || 'null');
    if (own) return { id: renamed(String(own)), overrides: {} };
  } catch { /* unreadable: the default */ }
  return { id: 'gazette', overrides: {} };
}
const first = savedTheme();
export const theme = signal(first.id), overrides = signal<Record<string, string>>(first.overrides);
export const scheme = stored('scheme', read('mux-theme-variant.' + first.id) || 'system'), motion = stored('motion', 'full');
/** Choosing a theme drops the custom colours, and brings back the light or dark choice made for it. */
export function chooseTheme(id: string) {
  overrides.value = {};
  theme.value = renamed(id);
  // The choice made for this theme before, or the one its author asks for.
  const v = read('mux-theme-variant.' + theme.peek()) || listed.peek()[theme.peek()]?.defaultVariant;
  if (v) scheme.value = v;
}
const BUILT_IN: [string, string][] = [['gazette', 'Gazette'], ['bench', 'Bench'], ...COLOUR_THEMES.map((t): [string, string] => [t.id, t.name])];
export const themes = signal<[string, string][]>(BUILT_IN);
/** Themes with one fixed palette: light or dark has nothing to choose there. */
export const fixedScheme = signal(false);
const dark = matchMedia('(prefers-color-scheme: dark)'), less = matchMedia('(prefers-reduced-motion: reduce)'), sys = signal(0);
dark.onchange = less.onchange = () => { sys.value++; };

// ---- extension themes. With "api": 1 the extension's own stylesheet does the work under its plain id. Older ones
// bring colour variables for the classic page, which map to the tokens used here.
const listed = signal<Record<string, any>>({});
const SAME = ['--text', '--muted', '--accent', '--green', '--amber', '--red', '--blue'];
const rgb = (c: string): number[] | null => {
  const h = /^#([0-9a-f]{6})$/i.exec(c), f = /^rgba?\(\s*([\d.]+)[ ,]+([\d.]+)[ ,]+([\d.]+)(?:[ ,/]+([\d.]+))?/i.exec(c);
  return h ? [0, 2, 4].map((i) => parseInt(h[1].slice(i, i + 2), 16)).concat(1) : f ? [+f[1], +f[2], +f[3], f[4] === undefined ? 1 : +f[4]] : null;
};
/** Panels lie over each other, so a see-through colour is laid on the page colour first. */
const solid = (c: string, under: string) => { const a = rgb(c), b = rgb(under); return a && b && a[3] < 1 ? `rgb(${[0, 1, 2].map((i) => Math.round(a[i] * a[3] + b[i] * (1 - a[3]))).join(' ')})` : c; };
const hex = (c: string) => { const m = /^rgb\((\d+) (\d+) (\d+)\)$/.exec(c); return m ? '#' + m.slice(1).map((x) => (+x).toString(16).padStart(2, '0')).join('') : c; };
const light = (c: string) => { const v = rgb(c); return !!v && (0.299 * v[0] + 0.587 * v[1] + 0.114 * v[2]) / 255 > 0.55; };
const lum = (c: number[]) => { const [r, g, b] = c.map((x) => { const s = x / 255; return s <= 0.04 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
/** Small text needs a contrast of 4.5: a paler colour moves towards the text colour until it has it. */
function legible(c: string, text: string, on: string): string {
  const a = rgb(c), t = rgb(text), b = rgb(on);
  if (!a || !t || !b) return c;
  for (let k = 0; k <= 1; k += 0.1) {
    const m = [0, 1, 2].map((i) => Math.round(a[i] * (1 - k) + t[i] * k)), x = lum(m), y = lum(b);
    if ((Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05) >= 4.6) return `rgb(${m.join(' ')})`;
  }
  return text;
}
function tokens(v: Record<string, string>): string {
  const bg = v['--bg'], out: Record<string, string> = {};
  if (!bg) return '';
  for (const k of SAME) if (v[k]) out[k] = v[k];
  out['--bg'] = solid(bg, bg); out['--card'] = solid(v['--bg-card'] || bg, bg); out['--input'] = solid(v['--bg-input'] || v['--bg-card'] || bg, bg);
  if (v['--muted'] && v['--text']) out['--muted'] = legible(v['--muted'], v['--text'], v['--bg-card'] ? hex(out['--card']) : bg);
  if (v['--border']) out['--border'] = v['--border'];
  out['--edge'] = 'color-mix(in srgb, var(--text) 28%, transparent)'; out['--tint'] = 'color-mix(in srgb, var(--text) 7%, transparent)';
  if (v['--accent']) out['--on-accent'] = light(v['--accent']) ? '#14161a' : '#ffffff';
  return `:root{${Object.entries(out).map(([k, x]) => k + ':' + x).join(';')}}`;
}
let last = '';
export function startThemes(on: (fn: (s: any, e: any) => void) => void) {
  const load = () => api('/api/themes').then((r) => { listed.value = Object.fromEntries((r.items || []).map((t: any) => [t.id, t])); }, () => {});
  on((s, e) => { if (e.type === 'ui_themes_changed' && s.id === '') void load(); });
  effect(() => {
    const own = exts.value.filter((x) => x.state === 'on' && x.themes.length > 0), key = own.map((x) => x.name + x.rev).join();
    if (key !== last) { last = key; void load(); }
    const mine = own.filter((x) => x.api === 1).flatMap((x) => x.themes.map((t): [string, string] => [t.id, t.name]));
    // An extension often brings terminal themes next to its web theme (claude-dark, claude-light, Claude): the web theme covers them.
    const web = Object.values(listed.value).filter((t: any) => t.source).map((t: any) => t.id + '-');
    const older = Object.values(listed.value).filter((t: any) => t.source || !web.some((w) => t.id.startsWith(w))).filter((t: any) => !mine.some(([id]) => 'ext-' + id === t.id)).map((t: any): [string, string] => [t.id, t.name]);
    themes.value = [...BUILT_IN, ...[...mine, ...older].filter(([id]) => !BUILT_IN.some(([b]) => b === id))];
  });
}

/** Background, text and accent of one's own, over whatever theme is on. */
function custom(o: Record<string, string>): string {
  const out: string[] = [];
  if (o['--bg']) out.push(`--bg:${o['--bg']}`, '--card:color-mix(in srgb, var(--bg) 94%, var(--text))', `--input:color-mix(in srgb, var(--bg) 90%, var(--text))`);
  if (o['--text']) out.push(`--text:${o['--text']}`);
  if (o['--accent']) out.push(`--accent:${o['--accent']}`, `--on-accent:${light(o['--accent']) ? '#14161a' : '#ffffff'}`);
  return out.length ? `:root:root{${out.join(';')}}` : '';
}
const COLOR = /^#[0-9a-f]{6}$/i;
export function applyLook() {
  const sheet = document.head.appendChild(document.createElement('style'));
  let was = '';
  effect(() => {
    sys.value;
    const root = document.documentElement, id = theme.value, want = scheme.value === 'system' ? (dark.matches ? 'dark' : 'light') : scheme.value;
    const plain = COLOUR_THEMES.find((t) => t.id === id), old = plain ? null : listed.value[id];
    const v = plain || (old && (old.variants?.[want] || Object.values(old.variants || {})[0] as any || old));
    const fixed = !!plain || (!!old && !old.variants?.[want]);
    fixedScheme.value = fixed;
    const own = Object.fromEntries(Object.entries(overrides.value).filter(([, c]) => COLOR.test(String(c))));
    root.dataset.scheme = fixed ? (plain ? (light(plain.vars['--bg']) ? 'light' : 'dark') : old.isLight ? 'light' : 'dark') : want;
    root.dataset.theme = id;
    root.dataset.motion = motion.value === 'system' ? (less.matches ? 'less' : 'full') : motion.value;
    const faces = (old?.fonts || []).filter((f: any) => /^\/ext\/[a-z0-9-]+\//.test(f.url))
      .map((f: any) => `@font-face{font-family:'${String(f.family).replace(/['\\\n\r]/g, '')}';src:url('${String(f.url).replace(/['\\\n\r]/g, '')}');font-weight:${parseInt(f.weight, 10) || 400};font-display:swap}`).join('');
    sheet.textContent = faces + (v ? tokens(v.vars || {}) : '') + custom(own);
    const detail = { id, scheme: root.dataset.scheme, bg: getComputedStyle(root).getPropertyValue('--bg').trim(), changed: was !== id + root.dataset.scheme };
    was = id + root.dataset.scheme;
    dispatchEvent(new CustomEvent('mux:theme-changed', { detail }));
  });
  effect(() => { write('mux-theme-state', JSON.stringify({ id: theme.value, overrides: overrides.value })); write('muxui.theme', JSON.stringify(theme.value)); });
  effect(() => { write('mux-theme-variant.' + theme.peek(), scheme.value); });
}
const Choice = ({ label, value, pick, options }: any) => html`<fieldset class="seg"><legend>${label}</legend>${options.map(([v, t]: any) => html`<button key=${v} type="button" aria-pressed=${value === v} onClick=${() => pick(v)}>${t}</button>`)}</fieldset>`;
export const SCHEMES: [string, string][] = [['system', 'System'], ['light', 'Light'], ['dark', 'Dark']];
export const MOTIONS: [string, string][] = [['full', 'Full'], ['less', 'Reduced'], ['system', 'Follow system']];
/** The quick menu in the header. Everything else about the look is in Settings. */
export const LookSettings = () => html`<label class="look-theme"><span>Theme</span><select class="field" value=${theme.value} onChange=${(e: any) => chooseTheme(e.target.value)}>${themes.value.map(([v, t]) => html`<option key=${v} value=${v}>${t}</option>`)}</select></label>
  ${!fixedScheme.value && html`<${Choice} label="Light or dark" value=${scheme.value} pick=${(v: string) => { scheme.value = v; }} options=${SCHEMES}/>`}
  <${Choice} label="Motion" value=${motion.value} pick=${(v: string) => { motion.value = v; }} options=${MOTIONS}/>
  <button type="button" class="btn" onClick=${(e: any) => { e.target.closest('[popover]')?.hidePopover(); dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' })); }}>All settings</button>`;
