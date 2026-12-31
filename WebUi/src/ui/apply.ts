// Puts the appearance choices on the page. A choice left at its default sets nothing, so a theme keeps its say.
import { effect, signal } from 'mux';
import { pref, defaults } from '../prefs.js';

export interface Font { name: string; dataUrl: string; format?: string }
export const fontError = signal('');
/** The uploaded fonts; an entry an old export or a hand edit left incomplete is skipped. */
export const ownFonts = (): Font[] => { const l = pref<any>('customFonts'); return Array.isArray(l) ? l.filter((f) => typeof f?.name === 'string' && typeof f.dataUrl === 'string') : []; };
const loaded = new Map<string, any>();
/** Uploaded fonts are registered from their bytes: the page's policy does not let a style sheet load data: fonts. */
function loadFonts(list: Font[]) {
  const set = (document as any).fonts;
  for (const [key, face] of loaded) if (!list.some((f) => f.name + f.dataUrl.length === key)) { set.delete(face); loaded.delete(key); }
  for (const f of list) {
    const key = f.name + f.dataUrl.length;
    if (loaded.has(key)) continue;
    try {
      const bytes = Uint8Array.from(atob(f.dataUrl.slice(f.dataUrl.indexOf(',') + 1)), (c) => c.charCodeAt(0));
      const face = new (window as any).FontFace(f.name, bytes.buffer);
      loaded.set(key, face); set.add(face);
      face.load().catch(() => { fontError.value = `"${f.name}" is not a readable font file.`; });
    } catch { fontError.value = `"${f.name}" could not be read.`; }
  }
}
const fetched = new Set<string>();
/** Text set in an installed font measures differently from the fallback. */
export function installed(name: string): boolean {
  if (['JetBrains Mono', 'IBM Plex Sans', 'Newsreader', 'system-ui'].includes(name) || name.startsWith('ui-')) return true;
  const x = document.createElement('canvas').getContext('2d')!;
  const width = (family: string) => { x.font = `32px ${family}`; return x.measureText('mmmmmmiiiiWW@0').width; };
  return ['monospace', 'serif'].some((f) => width(`"${name}", ${f}`) !== width(f));
}
/** A picked font that is neither here nor uploaded is fetched from the web font service. */
function fetchFont(name: string, own: Font[]) {
  if (!name || fetched.has(name) || own.some((f) => f.name === name) || installed(name)) return;
  fetched.add(name);
  const link = document.createElement('link');
  link.rel = 'stylesheet';
  link.href = 'https://fonts.googleapis.com/css2?family=' + encodeURIComponent(name).replace(/%20/g, '+') + ':wght@400;600&display=swap';
  link.onerror = () => { fontError.value = `"${name}" is not on this computer and could not be downloaded.`; };
  document.head.appendChild(link);
}
const quoted = (name: string) => `"${String(name).replace(/["\\\n\r]/g, '')}"`;

export function applyPrefs() {
  effect(() => {
    const root = document.documentElement, style = root.style;
    const set = (name: string, value: string | null) => { if (value === null) style.removeProperty(name); else style.setProperty(name, value); };
    loadFonts(ownFonts());
    for (const key of ['fontMono', 'fontSans', 'fontSerif']) if (pref(key) !== defaults[key]) fetchFont(pref<string>(key), ownFonts());
    const size = pref<number>('uiFontSize') / defaults.uiFontSize, sized = size !== 1;
    set('--ui-size', sized ? `${15 * size}px` : null); set('--small', sized ? `${13 * size}px` : null);
    set('--prose-size', sized ? `${17 * size}px` : null); set('--code', sized ? `${13 * size}px` : null);
    set('--scale', String(size));
    set('--lh', String(pref<number>('uiLineHeight') / defaults.uiLineHeight));
    set('--space', String(pref<number>('uiSpacingScale')));
    set('--preview-lines', String(pref<number>('streamPreviewLines')));
    set('--menu-opacity', pref<number>('menuOpacity') * 100 + '%');
    set('--composer-opacity', pref<number>('composerOpacity') * 100 + '%');
    set('--palette-opacity', pref<number>('cmdPaletteOpacity') * 100 + '%');
    const font = (key: string, fallback: string) => (pref(key) !== defaults[key] ? `${quoted(pref(key))}, ${fallback}` : null);
    set('--mono', font('fontMono', '"JetBrains Mono", "Cascadia Code", monospace'));
    set('--serif', font('fontSerif', 'Newsreader, "Iowan Old Style", Georgia, serif'));
    set('--ui', font('fontSans', '"IBM Plex Sans", system-ui, sans-serif'));
    // Some themes read replies in the interface font; a picked reading font still wins there.
    set('--prose', font('fontSerif', 'Newsreader, "Iowan Old Style", Georgia, serif'));
    root.dataset.width = pref('readingWidth');
    root.dataset.flat = String(!!pref('noGlass'));
    root.dataset.times = String(!!pref('showTimestamps'));
    root.dataset.names = String(!!pref('showAgentBadge'));
  });
}
