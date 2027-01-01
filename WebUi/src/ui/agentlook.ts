// The agent's ui_look tool in the page: it reads and changes the look and nothing else. Whatever an agent changes in one
// turn, the look and the panels, can be taken back in one step: by the notice, in Settings, or by asking the agent.
import { html } from 'mux';
import { api } from '../api.js';
import { notice, stored, toast, toasts, mapVersion, threads, session } from '../app.js';
import { onEvent } from '../session.js';
import { addSettings, defaults, pref, prefs, sections, writePrefs, type Row } from '../prefs.js';
import { theme, overrides, scheme, motion, themes, fixedScheme, chooseTheme, themeSettled, loadThemes, ownerOf, problem, SCHEMES, MOTIONS } from './look.js';
import { COLOUR_THEMES } from './themes.js';
import { installed, fontError, type Font } from './apply.js';
import { layoutHook, refreshExts } from './ext.js';
import { faint, hexOf, textContrast } from './lookguard.js';

// ---- the settings it may touch: the agent's word, and the row in Settings that says which values are allowed
const KEYS: Record<string, string> = {
  readingFont: 'fontSerif', interfaceFont: 'fontSans', codeFont: 'fontMono', fontSize: 'uiFontSize', lineHeight: 'uiLineHeight', spacing: 'uiSpacingScale', readingWidth: 'readingWidth',
  flat: 'noGlass', menuOpacity: 'menuOpacity', messageBoxOpacity: 'composerOpacity', messageTimes: 'showTimestamps', agentNames: 'showAgentBadge', topBar: 'hideHeader',
};
const COLOURS: Record<string, string> = { background: '--bg', text: '--text', accent: '--accent' };
const row = (key: string): Row | undefined => sections.peek().flatMap((s) => s.rows).find((r) => r.key === key);

// ---- the page as it was before a turn changed it
interface Before { turn: string; theme: string; overrides: any; scheme: string; motion: string; prefs: Record<string, any>; layout: any; after?: string }
const history = stored<Before[]>('agentUndo', []);
const turns = new Map<string, number>();
const plain = (layout: any) => JSON.stringify(layout, (k, v) => (['focus', 'next', 'cur'].includes(k) ? undefined : v));
const panelsIn = (layout: any): string[] => [...JSON.stringify(layout || {}).matchAll(/"(?:tabs":\[([^\]]*)\]|panel":("[^"]*"))/g)].flatMap((m) => JSON.parse(`[${m[1] ?? m[2]}]`));
const now = (turn: string): Before => ({ turn, theme: theme.peek(), overrides: overrides.peek(), scheme: scheme.peek(), motion: motion.peek(),
  prefs: Object.fromEntries(Object.values(KEYS).map((k) => [k, prefs.peek()[k]])), layout: layoutHook.read() });
function remember(id: string) {
  const turn = `${id}:${turns.get(id) || 0}`;
  if (history.peek()[history.peek().length - 1]?.turn === turn) return;
  history.value = [...history.peek().slice(-4), now(turn)];
}
export function undoAgent(): boolean {
  const list = history.peek(), b = list[list.length - 1];
  if (!b) return false;
  history.value = list.slice(0, -1);
  goBack(b);
  return true;
}
function goBack(b: Before, look = true) {
  if (look) {
    if (theme.peek() !== b.theme) chooseTheme(b.theme);
    overrides.value = b.overrides; scheme.value = b.scheme; motion.value = b.motion;
    writePrefs({ ...prefs.peek(), ...b.prefs });
  }
  // Panels the user moved since then stay where they are; only what the agent opened goes.
  const at = layoutHook.read();
  if (!b.after || plain(at) === b.after) layoutHook.apply([{ op: 'apply', layout: b.layout }]);
  else { const old = panelsIn(b.layout), added = panelsIn(JSON.parse(b.after)).filter((p) => !old.includes(p)); if (added.length) layoutHook.apply(added.map((panel) => ({ op: 'close', panel }))); }
}

// ---- /onboard: its way back covers the look too, which the server does not know. A look the user chose since then stays.
const setups = stored<(Before & { look?: string })[]>('onboardUndo', []);
const lookNow = () => { const { theme: t, overrides: o, scheme: s, motion: m, prefs: p } = now(''); return JSON.stringify([t, o, s, m, p]); };
function setup(e: any) {
  if (!e.id) return;
  const list = setups.peek(), b = list.find((x) => x.turn === e.id);
  if (e.state === 'start') setups.value = [...list.slice(-4), now(e.id)];
  else if (b && e.state === 'end') setups.value = list.map((x) => (x === b ? { ...b, look: lookNow(), after: plain(layoutHook.read()) } : x));
  else if (b && e.state === 'undone') { setups.value = list.filter((x) => x !== b); goBack(b, !b.look || b.look === lookNow()); }
}
addSettings('look', 'Theme and colours', 10, [{
  key: 'agentUndo', label: 'Last change by the agent', hint: 'The look and the panels as they were before it.', words: 'undo back restore', when: () => history.value.length > 0,
  C: () => html`<button type="button" class="btn" onClick=${() => { if (undoAgent()) toast('The look from before is back.'); }}>Undo it</button>`,
}]);

// ---- reading
const kind = (id: string) => { const t = COLOUR_THEMES.find((x) => x.id === id); if (!t) return ''; const n = parseInt(t.vars['--bg'].slice(1, 3), 16); return n > 127 ? ' (light)' : ' (dark)'; };
function current(all: boolean) {
  const s = getComputedStyle(document.documentElement), d = document.documentElement.dataset, out: Record<string, any> = {
    theme: theme.peek(), scheme: scheme.peek(), shownAs: d.scheme, motion: motion.peek(),
    ...Object.fromEntries(Object.entries(COLOURS).map(([k, v]) => [k, hexOf(s.getPropertyValue(v).trim())])),
    ownColours: Object.keys(COLOURS).filter((k) => overrides.peek()[COLOURS[k]]),
    ...Object.fromEntries(Object.entries(KEYS).map(([k, p]) => [k, k === 'topBar' ? !pref(p) : pref(p)])),
  };
  if (all) out.themes = themes.peek().map(([id, name]) => `${id}: ${name}${kind(id)}`);
  return out;
}

/** A theme of an app or extension, or colours of one's own: what the agent can correct. */
const homemade = () => Object.keys(overrides.peek()).length > 0 || ownerOf(theme.peek()) !== undefined;

// ---- changing
const pause = (ms: number) => new Promise((r) => setTimeout(r, ms));
async function fontThere(name: string): Promise<boolean> {
  if (installed(name) || (pref<Font[]>('customFonts') || []).some((f) => f.name === name)) return true;
  // Settings fetches it from the web font service; wait until it can be used.
  for (let i = 0; i < 25; i++) {
    if ((await (document as any).fonts.load(`16px "${name}"`).catch(() => [])).length) return true;
    if (fontError.peek().includes(name)) return false;
    await pause(200);
  }
  return false;
}
function check(want: Record<string, any>): { bad: string[]; set: Record<string, any> } {
  const bad: string[] = [], set: Record<string, any> = {};
  for (const [k, v] of Object.entries(want)) {
    if (k === 'theme') {
      const t = v === null ? 'gazette' : themes.peek().find(([id, name]) => [id, 'ext-' + id, name.toLowerCase()].includes(String(v).toLowerCase()) || id === 'ext-' + v)?.[0];
      if (t) set.theme = t; else bad.push(`no theme "${v}". Themes: ${themes.peek().map(([id]) => id).join(', ')}`);
    } else if (k === 'scheme' || k === 'motion') {
      const allowed = (k === 'scheme' ? SCHEMES : MOTIONS).map(([x]) => x);
      if (v === null || allowed.includes(v)) set[k] = v ?? (k === 'scheme' ? 'system' : 'full'); else bad.push(`${k} is ${allowed.join(', ')}`);
    } else if (COLOURS[k]) {
      if (v === null || /^#[0-9a-f]{6}$/i.test(String(v))) set[k] = v; else bad.push(`${k} must look like #1a2b3c`);
    } else if (KEYS[k]) {
      const r = row(KEYS[k]);
      if (v === null) set[k] = undefined;
      else if (/Font$/.test(k)) { if (/^[\p{L}\p{N} ._-]{1,60}$/u.test(String(v))) set[k] = String(v).trim(); else bad.push(`${k} must be the name of one font`); }
      else if (r?.options) { if (r.options.some(([x]) => x === v)) set[k] = v; else bad.push(`${k} is ${r.options.map(([x]) => x).join(', ')}`); }
      else if (r?.min !== undefined) { if (typeof v === 'number' && v >= r.min && v <= r.max!) set[k] = k === 'fontSize' ? Math.round(v) : v; else bad.push(`${k} is a number from ${r.min} to ${r.max}`); }
      else if (typeof v === 'boolean') set[k] = k === 'topBar' ? !v : v; else bad.push(`${k} is true or false`);
    } else bad.push(`"${k}" is not a part of the look (use theme, scheme, motion, ${[...Object.keys(COLOURS), ...Object.keys(KEYS)].join(', ')})`);
  }
  return { bad, set };
}
async function change(want: any, from: string): Promise<{ ok: boolean; message: string; look?: any }> {
  if (want.undo === true) return undoAgent() ? { ok: true, message: 'the page is as it was before your last change', look: current(false) } : { ok: false, message: 'there is no change of yours to take back' };
  // A theme that was opened a moment ago may not be listed here yet.
  if (want.theme && !themes.peek().some(([id, name]) => id === want.theme || name === want.theme)) { await refreshExts(); await loadThemes(); }
  const { bad, set } = check(want);
  if (bad.length) return { ok: false, message: 'nothing was changed. ' + bad.join('; ') };
  if (!Object.keys(set).length) return { ok: false, message: 'no changes given' };
  const before = history.peek();
  remember(from);
  const mine = history.peek() !== before, was = { theme: theme.peek(), overrides: overrides.peek(), scheme: scheme.peek(), motion: motion.peek(), prefs: prefs.peek() };
  const back = () => { if (theme.peek() !== was.theme) chooseTheme(was.theme); overrides.value = was.overrides; scheme.value = was.scheme; motion.value = was.motion; writePrefs(was.prefs); if (mine) history.value = before; };
  problem.value = '';
  if (set.theme && set.theme !== theme.peek()) chooseTheme(set.theme);
  const colours = Object.keys(COLOURS).filter((k) => k in set);
  if (colours.length) { const o = { ...overrides.peek() }; for (const k of colours) if (set[k] === null) delete o[COLOURS[k]]; else o[COLOURS[k]] = set[k]; overrides.value = o; }
  if (set.scheme) scheme.value = set.scheme;
  if (set.motion) motion.value = set.motion;
  const keys = Object.keys(KEYS).filter((k) => k in set);
  if (keys.length) { const p = { ...prefs.peek() }; for (const k of keys) if (set[k] === undefined) delete p[KEYS[k]]; else p[KEYS[k]] = set[k]; writePrefs(p); }
  const said: string[] = [], why = await themeSettled();
  if (why) { back(); return { ok: false, message: `the theme was taken off again: ${why}` }; }
  for (const k of keys.filter((x) => /Font$/.test(x) && set[x])) {
    if (!await fontThere(set[k])) { back(); return { ok: false, message: `nothing was changed. "${set[k]}" is neither on the user's computer nor at the web font service` }; }
    if (set[k] === defaults[KEYS[k]]) said.push(`${k} "${set[k]}" is the standard choice, so the theme decides`);
  }
  await pause(260);       // colours fade over
  if (textContrast() < 2) { back(); return { ok: false, message: 'nothing was changed: text and background would be almost the same colour' }; }
  if (set.scheme && fixedScheme.peek()) said.push(`this theme has one palette, so scheme changes nothing now`);
  const hard = faint(homemade());
  if (hard.length) said.push(`hard to read (contrast, 4.5 is the aim): ${hard.join(', ')}. Correct it`); else if (homemade()) said.push('contrast checked: the text can be read');
  notice('The agent changed the look.', 'Undo', () => { undoAgent(); });
  return { ok: true, message: ['changed ' + Object.keys(set).join(', '), ...said].join('. '), look: current(false) };
}

/** The turn is over: note how it left the panels. If it only moved or opened some, the way back is offered now. */
function closeTurn(l: Before) {
  const after = plain(layoutHook.read());
  history.value = [...history.peek().slice(0, -1), { ...l, after }];
  if (after !== plain(l.layout) && !toasts.peek().some((t) => t.act)) notice('The agent changed the panels.', 'Undo', () => { undoAgent(); });
}

export function startAgentLook() {
  let queue = Promise.resolve();
  onEvent((s, e) => {
    if (e.run || e.origin === 'subagent') { if (/^agent_turn_/.test(e.type)) return; }
    if (e.type === 'onboard') setup(e);
    else if (e.type === 'agent_turn_start') turns.set(s.id, Date.now());
    else if (e.type === 'agent_turn_end') { const h = history.peek(), l = h[h.length - 1]; if (l && !l.after && l.turn.startsWith(s.id + ':')) closeTurn(l); }
    else if (e.type === 'ext_layout' && e.source === 'agent') remember(s.id);
    else if (e.type === 'app_open') {
      // Opened by an agent at work, not by a click. An app of a thread is announced by the main process.
      mapVersion.peek();
      const at = ['', ...threads.peek().map((t) => t.id)].find((id) => session(id).working.peek());
      if (at !== undefined) remember(at);
    } else if (e.type === 'ui_look') {
      const answer = (r: any) => api('/api/look', { json: { id: e.id, ...r } }, s.id).catch(() => {});
      queue = queue.then(async () => {
        try {
          if (e.changes) return void await answer(await change(e.changes, s.id));
          const said = [problem.peek() && 'note: ' + problem.peek(), faint(homemade()).length > 0 && 'hard to read: ' + faint(homemade()).join(', ')].filter(Boolean).join('. ');
          problem.value = '';
          await answer({ ok: true, message: said, look: current(true) });
        } catch (err: any) { await answer({ ok: false, message: String(err?.message || err) }); }
      });
    }
  });
}
