// Saved state of the old page, taken over once into the keys of this one. Imported first, before anything reads
// them. The old keys stay, so the old page keeps working.
const get = (k: string): any => { try { const s = localStorage.getItem(k); return s === null ? null : JSON.parse(s); } catch { return null; } };
function take(from: string, to: string, map: (v: any) => any) {
  try {
    if (localStorage.getItem(to) !== null) return;
    const v = get(from);
    if (v !== null) localStorage.setItem(to, JSON.stringify(map(v)));
  } catch { /* storage blocked or a value of another shape */ }
}
try {
  if (localStorage.getItem('mux.headerCollapsed.v1') === '1') {
    const s = JSON.parse(localStorage.getItem('muxSettings.v1') || '{}');
    if (s.hideHeader === undefined) localStorage.setItem('muxSettings.v1', JSON.stringify({ ...s, hideHeader: true }));
  }
} catch { /* storage blocked */ }
// The old page stores every setting as soon as one is changed, so its "Session saved" = on is only the old standard.
// That line is off now; whoever had switched it off, or switches it on from here on, keeps that.
try {
  if (localStorage.getItem('muxui.savedline') === null) {
    const s = JSON.parse(localStorage.getItem('muxSettings.v1') || '{}');
    if (s.showSavedBanner === true && 'showCharCounter' in s) { delete s.showSavedBanner; localStorage.setItem('muxSettings.v1', JSON.stringify(s)); }
    localStorage.setItem('muxui.savedline', '1');
  }
} catch { /* storage blocked */ }
// The same for how solid the lists, menus and the message box are: the old page saves 62% for its message box, and what is
// behind a list must not show through it. Once; what is chosen in this page afterwards stays.
try {
  if (localStorage.getItem('muxui.solid') === null) {
    const s = JSON.parse(localStorage.getItem('muxSettings.v1') || '{}');
    if ('showCharCounter' in s) { for (const k of ['cmdPaletteOpacity', 'menuOpacity', 'composerOpacity']) if (s[k] < 1) delete s[k]; localStorage.setItem('muxSettings.v1', JSON.stringify(s)); }
    localStorage.setItem('muxui.solid', '1');
  }
} catch { /* storage blocked */ }
// A dock at the side was never drawn wider than 520 pixels, while its saved size went on growing. It keeps the width it had.
try {
  if (localStorage.getItem('muxui.dockwidth') === null) {
    const l = JSON.parse(localStorage.getItem('muxui.layout') || 'null');
    for (const side of ['left', 'right']) { const d = l?.docks?.[side]; if (d?.size * innerWidth > 520) d.size = Math.round(520 / innerWidth * 10000) / 10000; }
    if (l) localStorage.setItem('muxui.layout', JSON.stringify(l));
    localStorage.setItem('muxui.dockwidth', '1');
  }
} catch { /* storage blocked */ }
take('muxRail.v1', 'muxui.collapsed', (v) => !v.open);
take('muxPinnedSessions.v1', 'muxui.pins', (v) => v.filter((x: any) => typeof x === 'string'));
take('muxSessionTitles.v2', 'muxui.titles', (v) => Object.fromEntries(v));
take('muxCmdHistory.v1', 'muxui.history', (v) => v.slice(-50).reverse());
