// Theme, light or dark, custom colours and motion. Motion is "full" unless the user chooses otherwise in the app.
// The theme choice is kept under the old page's keys (mux-theme-state, mux-theme-variant.<id>), so it carries over.
import { html, signal, effect } from 'mux';
import { stored, toast } from '../app.js';
import { api } from '../api.js';
import { exts, extInfo } from './ext.js';
import { SAFE, guard, harm, unguard } from './lookguard.js';
import { COLOUR_THEMES } from './themes.js';

const read = (key: string): string | null => { try { return localStorage.getItem(key); } catch { return null; } };
const write = (key: string, value: string) => { try { localStorage.setItem(key, value); } catch { /* storage blocked */ } };
const renamed = (id: string) => (id === 'broadsheet' ? 'gazette' : id);
function savedTheme(): { id: string; overrides: Record<string, string> } {
  if (SAFE) return { id: 'gazette', overrides: {} };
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
  // A theme of an app or extension can go away again: remember what was on before it.
  if (ownerOf(renamed(id)) && !ownerOf(theme.peek())) before.value = { id: theme.peek(), overrides: overrides.peek(), scheme: scheme.peek() };
  else if (!ownerOf(renamed(id))) before.value = null;
  overrides.value = {};
  theme.value = renamed(id);
  // The choice made for this theme before, or the one its author asks for.
  const v = read('mux-theme-variant.' + theme.peek()) || entry(theme.peek())?.defaultVariant;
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
const before = stored<{ id: string; overrides: Record<string, string>; scheme: string } | null>('themeBefore', null);
/** What /api/themes says about a theme; with "api": 1 it is listed under its plain id here. */
const entry = (id: string): any => listed.value[id] || listed.value['ext-' + id];
/** The extension or mini app a theme comes from, when it was made for this page. */
export const ownerOf = (id: string) => (BUILT_IN.some(([b]) => b === id) ? undefined : exts.value.find((x) => x.state === 'on' && x.api === 1 && entry(id)?.source === 'extension:' + x.name));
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
/** Themes made for this page may set every token by its own name; what they leave out is derived. */
function tokens(v: Record<string, string>, own = false): string {
  const bg = v['--bg'], out: Record<string, string> = {}, card = (own && v['--card']) || v['--bg-card'];
  if (!bg) return '';
  for (const k of SAME) if (v[k]) out[k] = v[k];
  out['--bg'] = solid(bg, bg); out['--card'] = solid(card || bg, bg); out['--input'] = solid(v['--bg-input'] || card || bg, bg);
  if (v['--muted'] && v['--text']) out['--muted'] = legible(v['--muted'], v['--text'], card ? hex(out['--card']) : bg);
  if (v['--border']) out['--border'] = v['--border'];
  out['--edge'] = 'color-mix(in srgb, var(--text) 28%, transparent)'; out['--tint'] = 'color-mix(in srgb, var(--text) 7%, transparent)';
  if (v['--accent']) out['--on-accent'] = light(v['--accent']) ? '#14161a' : '#ffffff';
  if (own) { const { '--muted': _, ...rest } = v; Object.assign(out, rest); }
  return `:root{${Object.entries(out).map(([k, x]) => k + ':' + x).join(';')}}`;
}
let last = '';
/** The set of extensions the theme list was last read for. */
const loaded = signal('');
export async function loadThemes() {
  const key = last;
  try { const r = await api('/api/themes'); listed.value = Object.fromEntries((r.items || []).map((t: any) => [t.id, t])); loaded.value = key; } catch { /* the list before stays */ }
}
/** Back to what was on before an app's theme. */
export function leaveTheme(why: string) {
  const b = before.peek();
  problem.value = why;
  chooseTheme(b?.id || 'gazette');
  if (b) { overrides.value = b.overrides || {}; scheme.value = b.scheme || 'system'; }
  before.value = null;
  toast(why);
}
/** Why the page last took a theme off by itself; the agent's look tool reports it once. */
export const problem = signal('');
let seen = '';
export function startThemes(on: (fn: (s: any, e: any) => void) => void) {
  const load = loadThemes;
  on((s, e) => { if (e.type === 'ui_themes_changed' && s.id === '') void load(); });
  effect(() => {
    const own = exts.value.filter((x) => x.state === 'on' && x.themes.length > 0), key = 'for:' + own.map((x) => x.name + x.rev).join();
    if (extInfo.value.ready && key !== last) { last = key; void load(); }
    const mine = own.filter((x) => x.api === 1).flatMap((x) => x.themes.map((t): [string, string] => [BUILT_IN.some(([b]) => b === t.id) ? 'ext-' + t.id : t.id, t.name]));
    // An extension often brings terminal themes next to its web theme (claude-dark, claude-light, Claude): the web theme covers them.
    const web = Object.values(listed.value).filter((t: any) => t.source).map((t: any) => t.id + '-');
    const older = Object.values(listed.value).filter((t: any) => t.source || !web.some((w) => t.id.startsWith(w))).filter((t: any) => !mine.some(([id]) => id === t.id || 'ext-' + id === t.id)).map((t: any): [string, string] => [t.id, t.name]);
    themes.value = [...BUILT_IN, ...[...mine, ...older].filter(([id]) => !BUILT_IN.some(([b]) => b === id))];
    // Its app was closed or deleted: the look from before comes back.
    const id = theme.value;
    if (themes.peek().some(([t]) => t === id)) seen = id;
    else if (extInfo.value.ready && extInfo.value.enabled && loaded.value === key && (seen === id || before.peek())) leaveTheme('The theme is gone with its app. The look from before is back.');
  });
}

// ---- the style sheet of a theme is on the page only while the theme is on. It stands outside the layers, after
// everything else, so it wins without !important; the user's own size, font and colour choices win over it.
let sheets: HTMLLinkElement[] = [], wanted = '';
const takenOff = (id: string, why: string) => `The theme ${id} was taken off: ${why}.`;
/** A theme has several styles; the first one that does harm takes the whole theme off. */
const leaveOnce = (id: string, why: string) => { if (theme.peek() === id) leaveTheme(takenOff(id, why)); };
let settled: Promise<string> = Promise.resolve('');
/** Resolves when the theme on now is fully loaded: '' or why it was taken off again. */
export const themeSettled = () => settled;
function wear(id: string, urls: string[]) {
  const key = id + urls.join();
  if (key === wanted) return;
  wanted = key;
  const old = sheets, mine = sheets = urls.map((u) => Object.assign(document.createElement('link'), { rel: 'stylesheet', href: u }));
  settled = Promise.all(mine.map((l) => new Promise((done) => { l.onload = l.onerror = done; document.head.append(l); }))).then(() => {
    for (const l of old) l.remove();
    if (wanted !== key || !mine.length) return '';
    const why = harm(mine);
    if (why) leaveTheme(takenOff(id, why));
    else for (const l of mine) guard(l, (later) => leaveOnce(id, later));
    return why;
  });
}

/** Background, text and accent of one's own, over whatever theme is on. */
function custom(o: Record<string, string>): string {
  const out: string[] = [];
  if (o['--bg']) out.push(`--bg:${o['--bg']}`, '--card:color-mix(in srgb, var(--bg) 94%, var(--text))', `--input:color-mix(in srgb, var(--bg) 90%, var(--text))`);
  if (o['--text']) out.push(`--text:${o['--text']}`);
  if (o['--accent']) out.push(`--accent:${o['--accent']}`, `--on-accent:${light(o['--accent']) ? '#14161a' : '#ffffff'}`);
  return out.length ? `:root:root:root:root{${out.join(';')}}` : '';
}
const COLOR = /^#[0-9a-f]{6}$/i;
export function applyLook() {
  const sheet = document.head.appendChild(document.createElement('style'));
  let was = '';
  effect(() => {
    sys.value;
    const root = document.documentElement, id = theme.value, want = scheme.value === 'system' ? (dark.matches ? 'dark' : 'light') : scheme.value;
    const plain = COLOUR_THEMES.find((t) => t.id === id), owner = ownerOf(id), told = plain ? null : owner ? entry(id) : listed.value[id];
    // A theme that only brings a style sheet has no palette here and follows light and dark by itself.
    const old = owner && !told.variants && !told.vars?.['--bg'] ? null : told;
    const v = plain || (old && (old.variants?.[want] || Object.values(old.variants || {})[0] as any || old));
    const fixed = !!plain || (!!old && !old.variants?.[want]);
    fixedScheme.value = fixed;
    const own = Object.fromEntries(Object.entries(overrides.value).filter(([, c]) => COLOR.test(String(c))));
    root.dataset.scheme = fixed ? (plain ? (light(plain.vars['--bg']) ? 'light' : 'dark') : old.isLight ? 'light' : 'dark') : want;
    root.dataset.theme = id;
    root.dataset.motion = motion.value === 'system' ? (less.matches ? 'less' : 'full') : motion.value;
    const at = (u: string) => (owner ? String(u).replace(/^\/ext\/[^/]+\/(@[^/]+\/)?/, `/ext/${owner.name}/@${owner.rev}/`) : String(u));
    wear(id, owner ? (told.css || []).map(at) : []);
    const faces = (told?.fonts || []).filter((f: any) => /^\/ext\/[a-z0-9-]+\//.test(f.url))
      .map((f: any) => `@font-face{font-family:'${String(f.family).replace(/['\\\n\r]/g, '')}';src:url('${at(f.url).replace(/['\\\n\r]/g, '')}');font-weight:${parseInt(f.weight, 10) || 400};font-display:swap}`).join('');
    // A palette from an extension is watched like its style sheet: text in the colour of the page hides as well.
    if (told) guard(sheet, (why) => leaveOnce(id, why)); else unguard(sheet);
    sheet.textContent = faces + (v ? tokens(v.vars || {}, !!owner) : '') + custom(own);
    const detail = { id, scheme: root.dataset.scheme, bg: getComputedStyle(root).getPropertyValue('--bg').trim(), changed: was !== id + root.dataset.scheme };
    was = id + root.dataset.scheme;
    dispatchEvent(new CustomEvent('mux:theme-changed', { detail }));
  });
  // Safe mode shows the standard look without forgetting the chosen one; a choice made there is kept.
  let keep = !SAFE;
  effect(() => { const s = JSON.stringify({ id: theme.value, overrides: overrides.value }), t = JSON.stringify(theme.value); if (keep) { write('mux-theme-state', s); write('muxui.theme', t); } });
  effect(() => { const v = scheme.value; if (keep) write('mux-theme-variant.' + theme.peek(), v); });
  keep = true;
}
const Choice = ({ label, value, pick, options }: any) => html`<fieldset class="seg"><legend>${label}</legend>${options.map(([v, t]: any) => html`<button key=${v} type="button" aria-pressed=${value === v} onClick=${() => pick(v)}>${t}</button>`)}</fieldset>`;
export const SCHEMES: [string, string][] = [['system', 'System'], ['light', 'Light'], ['dark', 'Dark']];
export const MOTIONS: [string, string][] = [['full', 'Full'], ['less', 'Reduced'], ['system', 'Follow system']];
/** The quick menu in the header. Everything else about the look is in Settings. */
export const LookSettings = () => html`<label class="look-theme"><span>Theme</span><select class="field" value=${theme.value} onChange=${(e: any) => chooseTheme(e.target.value)}>${themes.value.map(([v, t]) => html`<option key=${v} value=${v}>${t}</option>`)}</select></label>
  ${!fixedScheme.value && html`<${Choice} label="Light or dark" value=${scheme.value} pick=${(v: string) => { scheme.value = v; }} options=${SCHEMES}/>`}
  <${Choice} label="Motion" value=${motion.value} pick=${(v: string) => { motion.value = v; }} options=${MOTIONS}/>
  <button type="button" class="btn" onClick=${(e: any) => { e.target.closest('[popover]')?.hidePopover(); dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' })); }}>All settings</button>`;
