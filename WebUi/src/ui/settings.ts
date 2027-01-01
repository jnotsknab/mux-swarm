// The Settings panel: every choice of this browser, the look, and the engine's files and updates. Other parts of the
// page add their own rows with addSettings() (../prefs.js).
import { html, signal, useEffect, useRef, useState } from 'mux';
import { ask } from './pop.js';
import { Icon } from './icons.js';
import { addSettings, sections, prefs, defaults, pref, setPref, writePrefs, type Row } from '../prefs.js';
import { theme, overrides, scheme, motion, themes, fixedScheme, chooseTheme, SCHEMES, MOTIONS } from './look.js';
import { fontError, installed, ownFonts } from './apply.js';
import { ConfigEditor } from './config-edit.js';
import { Updates, checkForUpdate } from './update.js';
import { config, health, commands, toast, cur } from '../app.js';
import { Access, NoToken, signIn } from './access.js';

// ---- controls of their own
const Seg = ({ label, value, pick, options }: any) => html`<div class="seg" role="group" aria-label=${label}>${options.map(([v, t]: any) => html`<button key=${v} type="button" aria-pressed=${value === v} onClick=${() => pick(v)}>${t}</button>`)}</div>`;

function Themes() {
  return html`<div class="swatches" role="group" aria-label="Theme">${themes.value.map(([id, name]) => html`<button key=${id} type="button" data-id=${id} aria-pressed=${theme.value === id} onClick=${() => chooseTheme(id)}>${name}</button>`)}</div>`;
}
const Scheme = () => (fixedScheme.value ? html`<span class="set-hint">This theme has one palette.</span>` : html`<${Seg} label="Light or dark" value=${scheme.value} pick=${(v: string) => { scheme.value = v; }} options=${SCHEMES}/>`);
const Motion = () => html`<${Seg} label="Motion" value=${motion.value} pick=${(v: string) => { motion.value = v; }} options=${MOTIONS}/>`;
const toHex = (c: string): string => {
  const x = document.createElement('canvas').getContext('2d')!;
  x.fillStyle = c; x.fillRect(0, 0, 1, 1);
  return '#' + [...x.getImageData(0, 0, 1, 1).data].slice(0, 3).map((v) => v.toString(16).padStart(2, '0')).join('');
};
function Colours() {
  const [now, set] = useState<Record<string, string>>({});
  const on = overrides.value;
  // The pickers show the colours in use, which follow the theme.
  useEffect(() => { const t = requestAnimationFrame(() => { const s = getComputedStyle(document.documentElement); set(Object.fromEntries(['--bg', '--text', '--accent'].map((k) => [k, toHex(s.getPropertyValue(k).trim())]))); }); return () => cancelAnimationFrame(t); }, [theme.value, scheme.value, on]);
  return html`<div class="row wrap">${[['--bg', 'Background'], ['--text', 'Text'], ['--accent', 'Accent']].map(([k, t]) => html`<label key=${k} class="colour"><input type="color" value=${on[k] || now[k] || '#000000'} onInput=${(e: any) => { overrides.value = { ...overrides.peek(), [k]: e.target.value }; }}/>${t}</label>`)}
    ${Object.keys(on).length > 0 && html`<button type="button" class="btn quiet" onClick=${() => { overrides.value = {}; }}>Use the theme's colours</button>`}</div>`;
}

const FONTS: Record<string, string[]> = {
  fontMono: ['JetBrains Mono', 'Cascadia Code', 'Fira Code', 'SF Mono', 'Menlo', 'Consolas', 'Source Code Pro', 'IBM Plex Mono', 'ui-monospace'],
  fontSans: ['IBM Plex Sans', 'Inter', 'SF Pro Text', 'Segoe UI', 'Roboto', 'Helvetica Neue', 'system-ui'],
  fontSerif: ['Newsreader', 'Source Serif 4', 'Literata', 'Georgia', 'Iowan Old Style', 'Times New Roman'],
};
function FontPick({ row }: { row: Row }) {
  const custom = ownFonts().map((f) => f.name), value = pref<string>(row.key);
  const list = [...new Set([...FONTS[row.key], ...custom, value])];
  return html`<select class="field" aria-label=${row.label} value=${value} onChange=${(e: any) => setPref(row.key, e.target.value)}>${list.map((n) => html`<option key=${n} value=${n}>${n}${custom.includes(n) || installed(n) ? '' : ' (downloaded)'}</option>`)}</select>`;
}
function FontUpload() {
  const pick = useRef<any>(null), list = ownFonts();
  const add = async (files: FileList) => {
    for (const file of Array.from(files)) {
      const ext = (file.name.split('.').pop() || '').toLowerCase();
      if (!['woff', 'woff2', 'ttf', 'otf'].includes(ext)) { toast(`${file.name} is not a font file.`); continue; }
      const dataUrl = await new Promise<string>((ok, no) => { const r = new FileReader(); r.onload = () => ok(String(r.result)); r.onerror = no; r.readAsDataURL(file); });
      const name = file.name.replace(/\.(woff2?|ttf|otf)$/i, ''), format = ext === 'ttf' ? 'truetype' : ext === 'otf' ? 'opentype' : ext;
      fontError.value = '';
      if (!setPref('customFonts', [...ownFonts().filter((f) => f.name !== name), { name, dataUrl, format }])) toast('The browser has no room to keep this font: it is gone after a reload.');
    }
  };
  const remove = (name: string) => {
    const next: Record<string, any> = { ...prefs.peek(), customFonts: list.filter((f) => f.name !== name) };
    for (const key of Object.keys(FONTS)) if (next[key] === name) delete next[key];
    writePrefs(next);
  };
  return html`<div class="fonts">${list.map((f) => html`<span key=${f.name}><span style=${`font-family:"${f.name.replace(/["\\;]/g, '')}"`}>${f.name}</span><button type="button" class="ib" aria-label=${'Remove the font ' + f.name} onClick=${() => remove(f.name)}><${Icon} name="x" size=${14}/></button></span>`)}
    <button type="button" class="btn" onClick=${() => pick.current.click()}>Upload a font</button>
    <input ref=${pick} type="file" multiple hidden accept=".woff,.woff2,.ttf,.otf" onChange=${(e: any) => { void add(e.target.files); e.target.value = ''; }}/>
    ${fontError.value && html`<p class="set-hint bad" role="alert">${fontError.value}</p>`}</div>`;
}

export const DEFAULT_ACTIONS = ['/compact', '/prune', '/undo', '/retry', '/copy'];
function Actions() {
  const [q, set] = useState('');
  const chosen = pref<string[]>('composerActions'), put = (a: string[]) => setPref('composerActions', a);
  const move = (i: number, d: number) => { const a = chosen.slice(); [a[i], a[i + d]] = [a[i + d], a[i]]; put(a); };
  const rest = commands.value.filter((c) => !chosen.includes(c.cmd) && (c.cmd + ' ' + c.desc).toLowerCase().includes(q.trim().toLowerCase())).slice(0, q.trim() ? 40 : 6);
  return html`<div class="actpick">
    <ol>${chosen.map((cmd, i) => html`<li key=${cmd}><code>${cmd}</code><span class="grow"></span>
      <button type="button" class="ib up" aria-label=${'Move up ' + cmd} title="Move up" disabled=${i === 0} onClick=${() => move(i, -1)}><${Icon} name="chevron" size=${14}/></button>
      <button type="button" class="ib" aria-label=${'Move down ' + cmd} title="Move down" disabled=${i === chosen.length - 1} onClick=${() => move(i, 1)}><${Icon} name="chevron" size=${14}/></button>
      <button type="button" class="ib" aria-label=${'Remove ' + cmd} title="Remove" onClick=${() => put(chosen.filter((c) => c !== cmd))}><${Icon} name="x" size=${14}/></button></li>`)}
      ${!chosen.length && html`<li class="set-hint">No actions: the menu says so.</li>`}</ol>
    <input class="field" type="search" aria-label="Add a command" placeholder="Add a command (type to filter)" value=${q} onInput=${(e: any) => set(e.target.value)}/>
    <div class="row wrap">${rest.map((c) => html`<button key=${c.cmd} type="button" class="btn" title=${c.desc} onClick=${() => { put([...chosen, c.cmd]); set(''); }}>+ ${c.cmd}</button>`)}</div>
    <button type="button" class="btn quiet" onClick=${() => put(DEFAULT_ACTIONS.slice())}>Restore the standard actions</button></div>`;
}

function Server() {
  const h = health.value, serve = config.value.serve || {};
  const restart = () => import('./panels.js').then((m) => m.restartServe());
  return html`<div class="server"><p>Version ${h.version || '?'} · port ${serve.port || h.port || '?'} · sign-in ${{ on: 'on', off: 'off', 'no-token': 'not active' }[signIn()]} · sandbox files ${serve.editable ? 'editable' : 'read only'}</p>
    <${NoToken}/><span class="row wrap"><button type="button" class="btn" onClick=${() => cur().connect()}>Reconnect this thread</button><button type="button" class="btn" onClick=${restart}>Restart serve</button></span>
    <${Access} kind="editable" off=${true}/>${serve.configExposed && html`<${Access} kind="configExposed" off=${true}/>`}</div>`;
}

// ---- the rows
const px = (v: number) => v + 'px', percent = (v: number) => Math.round(v * 100) + '%';
addSettings('look', 'Theme and colours', 10, [
  { key: 'theme', label: 'Theme', words: 'colour color dark light classic extension', C: Themes, wide: true },
  { key: 'scheme', label: 'Light or dark', C: Scheme },
  { key: 'colours', label: 'Your own colours', hint: 'Background, text and accent over the theme.', words: 'custom color', C: Colours, wide: true },
  { key: 'motion', label: 'Motion', words: 'animation reduce', C: Motion },
  { key: 'hideHeader', label: 'Hide the top bar', hint: 'A small button in the middle of the top edge brings it back.', words: 'header collapse', def: false },
  { key: 'noGlass', label: 'Flat surfaces', hint: 'No shadows or frosted glass under menus and pop-ups.', def: false },
  { key: 'menuOpacity', label: 'Menu opacity', hint: 'How solid menus are. 100% is easiest to read.', def: 1, min: 0.6, max: 1, step: 0.05, unit: percent },
]);
addSettings('text', 'Text', 20, [
  { key: 'uiFontSize', label: 'Font size', def: 14, min: 11, max: 22, step: 1, unit: px },
  { key: 'uiLineHeight', label: 'Line height', def: 1.6, min: 1.2, max: 2.2, step: 0.05, unit: (v) => v.toFixed(2) },
  { key: 'readingWidth', label: 'Reading width', hint: 'Width of the conversation on large screens.', def: 'comfortable', options: [['narrow', 'Narrow'], ['comfortable', 'Comfortable'], ['wide', 'Wide']] },
  { key: 'fontSerif', label: 'Reading font', hint: 'The text of the page and of replies.', def: 'Newsreader', C: FontPick },
  { key: 'fontSans', label: 'Interface font', hint: 'Buttons, labels and headings. The standard choice follows the theme.', words: 'sans', def: 'IBM Plex Sans', C: FontPick },
  { key: 'fontMono', label: 'Code font', hint: 'Code, paths and tool calls.', words: 'monospace', def: 'JetBrains Mono', C: FontPick },
  { key: 'customFonts', label: 'Your own fonts', hint: '.woff2, .woff, .ttf or .otf, kept in this browser.', def: [], C: FontUpload, wide: true },
]);
addSettings('chat', 'Conversation', 30, [
  { key: 'showTimestamps', label: 'Message times', def: true },
  { key: 'showAgentBadge', label: 'Agent names', def: true },
  { key: 'uiSpacingScale', label: 'Spacing between blocks', def: 1, min: 0.5, max: 2, step: 0.1, unit: (v) => v.toFixed(1) + 'x' },
  { key: 'collapseCardsByDefault', label: 'Fold long blocks', hint: 'Long diffs and earlier long replies start folded. The newest reply stays open.', words: 'collapse cards', def: true },
  { key: 'collapseThreshold', label: 'Fold when longer than', def: 200, min: 40, max: 1000, step: 20, unit: (v) => v + ' characters', when: () => !!pref('collapseCardsByDefault') },
  { key: 'streamPreviewLines', label: 'Lines shown when folded', def: 2, min: 1, max: 6, step: 1, unit: (v) => v + (v === 1 ? ' line' : ' lines'), when: () => !!pref('collapseCardsByDefault') },
  { key: 'showReasoning', label: 'Reasoning', hint: "The model's thinking: shown until long, always folded, or not at all.", def: 'show', options: [['show', 'Show'], ['collapsed', 'Folded'], ['hide', 'Hide']] },
  { key: 'reasoningCollapseAt', label: 'Fold reasoning after', def: 600, min: 100, max: 4000, step: 100, unit: (v) => v + ' characters', when: () => pref('showReasoning') === 'show' },
  { key: 'pathMode', label: 'Paths in "Session saved"', words: 'privacy redact user name', def: 'full', options: [['full', 'Full'], ['compact', 'Short'], ['redacted', 'Hide user name']] },
]);
addSettings('activity', 'Tool calls and status lines', 40, [
  { key: 'toolGrouping', label: 'Group tool calls', hint: 'Calls that follow each other fold into one line.', def: true },
  { key: 'toolGroupAutoCollapse', label: 'Fold groups by themselves', def: true, when: () => !!pref('toolGrouping') },
  { key: 'toolGroupCollapseAt', label: 'Fold a group from', def: 1, min: 1, max: 20, step: 1, unit: (v) => v + (v === 1 ? ' call (always)' : ' calls'), when: () => !!pref('toolGrouping') && !!pref('toolGroupAutoCollapse') },
  { key: 'hideToolCalls', label: 'Hide tool calls', hint: 'Only the written replies.', def: false },
  { key: 'hideSubRoster', label: 'Hide sub-agent activity', words: 'roster delegation', def: false },
  { key: 'rosterCollapsed', label: 'Fold sub-agent activity', hint: 'New sub-agent blocks start folded.', words: 'roster', def: false, when: () => !pref('hideSubRoster') },
  { key: 'showTokens', label: 'Token count after a turn', def: true },
  { key: 'showSavedBanner', label: '"Session saved" line', hint: 'Where the conversation was saved, after a turn.', def: false },
  { key: 'showReady', label: '"Ready" in the status bar', hint: 'Working, a waiting question and a lost connection always show.', words: 'footer green dot idle', def: false },
  { key: 'hideStatusUpdates', label: 'Hide status updates', hint: 'Background info and success lines. Errors and replies to your commands always show.', def: true },
  { key: 'hideTaskStatusPills', label: 'Hide task start and finish lines', def: false },
  { key: 'hideTaskCompletePills', label: 'Hide "agent completed" summaries', def: false },
  { key: 'hideCompactingPills', label: 'Hide "compacting" lines', def: true },
  { key: 'hideCapabilityHints', label: 'Hide the sub-agent hint', hint: 'The offer to turn delegation on.', words: 'capability', def: false },
  { key: 'showDebugLines', label: 'Debug and warning lines', def: false },
  { key: 'hideAllPills', label: 'Hide every status line', hint: 'All of the above at once. Errors always show.', def: false },
]);
addSettings('composer', 'Message box and commands', 50, [
  { key: 'sendOnEnter', label: 'Send with', hint: 'With Ctrl+Enter, Enter starts a new line.', words: 'shortcut keyboard', def: 'enter', options: [['enter', 'Enter'], ['ctrl', 'Ctrl+Enter']] },
  { key: 'showUpload', label: 'Attach button', words: 'upload', def: true },
  { key: 'composerActions', label: 'Actions menu', hint: 'Commands in the Actions menu of the message box, in this order.', def: DEFAULT_ACTIONS, C: Actions, wide: true },
  { key: 'cmdPaletteEnabled', label: 'Suggest commands', hint: 'A list when a message starts with /.', words: 'slash palette', def: true },
  { key: 'cmdPaletteOpacity', label: 'Suggestion and search opacity', words: 'command palette', def: 1, min: 0.6, max: 1, step: 0.05, unit: percent },
  { key: 'composerOpacity', label: 'Message box opacity', hint: 'How solid the message box is against the panel behind it. A slight difference in most themes.', def: 1, min: 0.3, max: 1, step: 0.02, unit: percent },
]);
addSettings('sessions', 'Sessions', 90, [
  { key: 'warnSessionSwitch', label: 'Ask before a session is ended', hint: 'When a command or a mode change has to end the open session first. It is always saved.', def: true },
]);
addSettings('engine', 'Server and updates', 100, [
  { key: 'server', label: 'This server', words: 'version port restart auth editing editable read only turn on off config editing configExposed', C: Server, wide: true },
  { key: 'updates', label: 'Updates', words: 'upgrade version', C: Updates, wide: true },
  { key: 'files', label: 'Config.json and Swarm.json', words: 'configuration agents models editor config editing configExposed turn on', C: ConfigEditor, wide: true },
]);

// ---- the panel
/** The section to show when the panel is next opened or already open. */
export const jump = signal('');
export function openSettings(section = '') { jump.value = section; dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' })); }
export function updateCheck() { openSettings('engine'); void checkForUpdate(); }

function exportAll() {
  const data = { ...defaults, ...prefs.peek(), muxTheme: { id: theme.peek(), overrides: overrides.peek(), scheme: scheme.peek(), motion: motion.peek() } };
  const a = document.createElement('a');
  a.href = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }));
  a.download = 'mux-settings.json';
  document.body.appendChild(a); a.click(); a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}
/** Files of the old page are the settings themselves; files of this one also carry the look. */
async function importFile(file: File) {
  let data: any;
  try { data = JSON.parse(await file.text()); } catch { data = null; }
  if (!data || typeof data !== 'object' || Array.isArray(data)) return toast('That is not a settings file.');
  const { muxTheme, statusStyle, ...rest } = data;
  // A value of the wrong kind is left out: the standard applies.
  for (const [k, v] of Object.entries(rest)) if (defaults[k] !== undefined && (typeof v !== typeof defaults[k] || Array.isArray(v) !== Array.isArray(defaults[k]))) delete rest[k];
  if (Array.isArray(rest.customFonts)) rest.customFonts = rest.customFonts.filter((f: any) => typeof f?.name === 'string' && typeof f?.dataUrl === 'string');
  if (Array.isArray(rest.composerActions)) rest.composerActions = rest.composerActions.filter((c: any) => typeof c === 'string');
  if (!writePrefs(rest)) toast('The browser could not keep the settings.');
  if (muxTheme && typeof muxTheme === 'object') {
    chooseTheme(String(muxTheme.id || 'gazette'));
    if (muxTheme.overrides && typeof muxTheme.overrides === 'object') overrides.value = muxTheme.overrides;
    if (SCHEMES.some(([v]) => v === muxTheme.scheme)) scheme.value = muxTheme.scheme;
    if (MOTIONS.some(([v]) => v === muxTheme.motion)) motion.value = muxTheme.motion;
  }
  toast('Settings imported.');
}
async function resetAll() {
  if (!await ask({ title: 'Reset every setting?', text: 'All settings of this browser go back to the standard. Uploaded fonts and your own colours are removed. Config.json and Swarm.json are not touched.', ok: 'Reset', danger: true })) return;
  writePrefs({}); overrides.value = {}; chooseTheme('gazette'); scheme.value = 'system'; motion.value = 'full';
  toast('Settings reset.');
}

function Control({ row }: { row: Row }) {
  if (row.C) return html`<${row.C} row=${row}/>`;
  const value = pref<any>(row.key);
  if (row.options) return html`<${Seg} label=${row.label} value=${value} pick=${(v: any) => setPref(row.key, v)} options=${row.options}/>`;
  if (row.min !== undefined) return html`<span class="slide"><input type="range" aria-label=${row.label} min=${row.min} max=${row.max} step=${row.step} value=${value} onInput=${(e: any) => setPref(row.key, Number(e.target.value))}/><output>${row.unit ? row.unit(value) : value}</output></span>`;
  return html`<button type="button" class="switch" role="switch" aria-label=${row.label} aria-checked=${!!value} onClick=${() => setPref(row.key, !value)}><i></i></button>`;
}
const SettingRow = ({ row }: { row: Row }) => html`<div class=${'set-row' + (row.wide ? ' wide' : '')} data-key=${row.key}><div class="set-label"><b>${row.label}</b>${row.hint && html`<small>${row.hint}</small>`}</div><div class="set-control"><${Control} row=${row}/></div></div>`;

export function Settings() {
  const [q, setQ] = useState(''), [at, setAt] = useState(jump.peek() || 'look'), box = useRef<any>(null);
  const words = q.toLowerCase().split(/\s+/).filter(Boolean);
  const all = sections.value;
  const hits = words.length
    ? all.map((s) => ({ ...s, rows: s.rows.filter((r) => words.every((w) => `${s.title} ${r.label} ${r.hint || ''} ${r.words || ''}`.toLowerCase().includes(w))) })).filter((s) => s.rows.length)
    : all.filter((s) => s.id === at);
  useEffect(() => { if (jump.value) { setAt(jump.value); setQ(''); jump.value = ''; } }, [jump.value]);
  useEffect(() => { if (box.current) box.current.scrollTop = 0; }, [at]);
  const file = useRef<any>(null);
  // Esc leaves Settings (only from inside it: the conversation beside it has its own use for the key), unless something is typed in a field or a menu or dialog is on top (they take it first).
  useEffect(() => {
    const esc = (e: KeyboardEvent) => {
      const at = e.target as any;
      if (e.key !== 'Escape' || e.defaultPrevented || !at?.closest?.('.pane[data-panel=settings]') || (at?.matches?.('input, textarea') && at.value) || document.querySelector(':popover-open, dialog[open]')) return;
      e.preventDefault(); e.stopPropagation();
      dispatchEvent(new CustomEvent('mux:close-panel', { detail: 'settings' }));
    };
    addEventListener('keydown', esc, true);
    return () => removeEventListener('keydown', esc, true);
  }, []);
  return html`<div class="settings" data-mux="settings">
    <div class="set-head">
      <label class="set-search"><${Icon} name="search" size=${14}/><input type="search" aria-label="Search settings" placeholder="Search settings" value=${q}
        onInput=${(e: any) => setQ(e.target.value)} onKeyDown=${(e: any) => { if (e.key === 'Escape' && q) { e.stopPropagation(); setQ(''); } }}/></label>
      <span class="grow"></span>
      <button type="button" class="btn quiet" onClick=${() => file.current.click()}>Import</button>
      <button type="button" class="btn quiet" onClick=${exportAll}>Export</button>
      <button type="button" class="btn quiet" onClick=${resetAll}>Reset</button>
      <input ref=${file} type="file" hidden accept=".json,application/json" onChange=${(e: any) => { if (e.target.files[0]) void importFile(e.target.files[0]); e.target.value = ''; }}/></div>
    <div class="set-body">
      <nav aria-label="Settings sections">${all.map((s) => html`<button key=${s.id} type="button" aria-current=${!words.length && s.id === at} onClick=${() => { setAt(s.id); setQ(''); }}><span class="marked">${s.title}</span></button>`)}</nav>
      <div class="set-page scroll" ref=${box}>${hits.map((s) => html`<section key=${s.id} aria-label=${s.title}><h2>${s.title}</h2>${s.rows.filter((r) => !r.when || r.when()).map((r) => html`<${SettingRow} key=${r.key} row=${r}/>`)}</section>`)}
        ${!hits.length && html`<p class="muted">No setting matches "${q}".</p>`}</div></div></div>`;
}
