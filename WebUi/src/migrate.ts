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
take('muxRail.v1', 'muxui.collapsed', (v) => !v.open);
take('muxPinnedSessions.v1', 'muxui.pins', (v) => v.filter((x: any) => typeof x === 'string'));
take('muxSessionTitles.v2', 'muxui.titles', (v) => Object.fromEntries(v));
take('muxCmdHistory.v1', 'muxui.history', (v) => v.slice(-50).reverse());
