// The desktop shell's bridge (window.muxHost, docs/desktop.md): window buttons, dragging, native colours, outside links.
// The buttons live next to the app, not in its header, so they also work while signing in, with the header hidden and
// when an extension replaces it. Without a shell nothing here changes the page.
const root = document.documentElement;
const platformOf = (h: string) => (/win/i.test(h) ? 'windows' : /mac/i.test(h) ? 'macos' : /linux|gtk/i.test(h) ? 'linux' : '');
const hint = platformOf(new URLSearchParams(location.search).get('host') || '');
const host = () => { const h = (window as any).muxHost; return h && typeof h === 'object' ? h : null; };
const can = (h: any, what: string) => Array.isArray(h.capabilities) && h.capabilities.includes(what);

const PATHS: Record<string, string> = { min: 'M0 5h10', max: 'M.5.5h9v9h-9z', restore: 'M2.5.5h7v7M.5 2.5h7v7h-7z', close: 'M0 0l10 10M10 0L0 10' };
const icon = (name: string) => `<svg viewBox="0 0 10 10" width="10" height="10" fill="none" stroke="currentColor" aria-hidden="true"><path d="${PATHS[name]}"/></svg>`;

/** Any CSS colour as #rrggbb, the only form the shells take. */
function hex(color: string): string {
  const c = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
  if (!c || !color) return '';
  c.fillStyle = color;
  c.fillRect(0, 0, 1, 1);
  return '#' + [...c.getImageData(0, 0, 1, 1).data].slice(0, 3).map((n) => n.toString(16).padStart(2, '0')).join('');
}

function syncTheme(h: any) {
  const css = getComputedStyle(root), v = (n: string) => hex(css.getPropertyValue(n).trim());
  try { h.theme.set(root.dataset.scheme || 'dark', v('--bg'), { text: v('--text'), muted: v('--muted'), accent: v('--accent') }); } catch { /* the shell's own colours stay */ }
}

function windowControls(h: any) {
  const w = h.window, kind = w.controls || 'web';
  root.dataset.muxControls = kind;
  const quiet = (r: any) => Promise.resolve(r).catch(() => {});
  if (kind === 'web') {
    const box = document.createElement('div');
    box.className = 'host-controls';
    box.dataset.mux = 'titlebar-slot';
    const button = (name: string, title: string, run: () => any) => {
      const b = document.createElement('button');
      b.type = 'button'; b.className = name; b.title = title; b.setAttribute('aria-label', title); b.innerHTML = icon(name);
      b.onclick = () => { void quiet(run()).then(sync); };
      box.append(b);
      return b;
    };
    button('min', 'Minimize', () => w.minimize());
    const max = button('max', 'Maximize', () => w.toggleMaximize());
    button('close', 'Close', () => w.close());
    async function sync() {
      if (!w.isMaximized) return;
      try {
        const on = await w.isMaximized();
        max.innerHTML = icon(on ? 'restore' : 'max');
        max.title = on ? 'Restore' : 'Maximize';
        max.setAttribute('aria-label', max.title);
      } catch { /* keep what is shown */ }
    }
    document.body.append(box);
    void sync();
    try { w.onMaximizedChange?.(() => void sync()); } catch { /* resize covers it */ }
    addEventListener('resize', () => void sync());
  }
  // CSS app-region moves the window in WebView2; the other webviews ignore it.
  document.addEventListener('mousedown', (e) => {
    const t = e.target as Element;
    if (e.button !== 0 || !t.closest?.('#app > header') || t.closest('button, a, input, select, textarea, [contenteditable], [popover]')) return;
    if (e.detail === 2) void quiet(w.toggleMaximize?.());
    else if (typeof w.startDrag === 'function') void quiet(w.startDrag());
  });
}

let attached = false;
/** Take up the bridge. A shell that defines it late calls window.mux.attachHost(). */
export function attachHost() {
  const h = host();
  if (hint && !root.dataset.muxHost) root.dataset.muxHost = hint;
  if (!h || attached) return;
  attached = true;
  root.dataset.muxHost = h.platform || hint || 'unknown';
  if (can(h, 'window') && h.window) windowControls(h);
  if (can(h, 'theme') && typeof h.theme?.set === 'function') { addEventListener('mux:theme-changed', () => syncTheme(h)); syncTheme(h); }
  if (can(h, 'openExternal') && typeof h.openExternal === 'function')
    document.addEventListener('click', (e) => {
      const a = (e.target as Element).closest?.('a[href]') as HTMLAnchorElement | null;
      if (!a || e.defaultPrevented || a.origin === location.origin || !/^https?:$/.test(a.protocol)) return;
      e.preventDefault();
      h.openExternal(a.href);
    }, true);
  dispatchEvent(new CustomEvent('mux:host-ready', { detail: { platform: root.dataset.muxHost } }));
}

const link = document.createElement('link');
link.rel = 'stylesheet';
link.href = new URL('../host.css', import.meta.url).href;
document.head.append(link);
const mux = ((window as any).mux ||= {});
Object.defineProperties(mux, {
  theme: { get: () => ({ id: root.dataset.theme || '', scheme: root.dataset.scheme || '' }), configurable: true },
  host: { get: () => root.dataset.muxHost || '', configurable: true },
  attachHost: { value: attachHost, configurable: true },
});
