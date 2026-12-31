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
take('muxPinnedSessions.v1', 'muxui.pins', (v) => v.filter((x: any) => typeof x === 'string'));
take('muxSessionTitles.v2', 'muxui.titles', (v) => Object.fromEntries(v));
take('muxCmdHistory.v1', 'muxui.history', (v) => v.slice(-50).reverse());
