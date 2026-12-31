// The choices under the message box (session, agent, model, effort) and the context gauge, each a labelled button
// with its own menu.
import { html, signal, useEffect, useState } from 'mux';
import { Icon } from './icons.js';
import { Popover, Menu, ask } from './pop.js';
import { api } from '../api.js';
import { send, asking, agents, status, toast } from '../app.js';
import { opt, type Session } from '../session.js';
import { setPref } from '../prefs.js';

export const MODES: [string, string, string][] = [['agent', 'Single agent', 'One agent, keeps the conversation'], ['swarm', 'Swarm', 'An orchestrator hands the goal to several agents'],
  ['pswarm', 'Parallel swarm', 'Agents work on sub-goals at the same time'], ['stateless', 'Stateless', 'One agent, forgets after each message and is not saved']];
const EXTRAS: [string, string, string][] = [['plan', 'Plan', 'Shows a plan and waits for your approval'], ['ultra', 'Ultra', 'Most reasoning, plan and parallel sub-agents'],
  ['giga', 'Giga', 'Ultra plus teams that are formed as needed'], ['sub', 'Sub-agents', 'The agent may delegate to others'], ['psub', 'Parallel sub-agents', 'It may delegate to several at once']];
export const EFFORTS: [string, string, string][] = [['low', 'Low', 'Quick answers'], ['med', 'Medium', 'A balance of speed and care'], ['high', 'High', 'Thinks longer'], ['xhigh', 'Extra high', 'Thinks much longer'], ['max', 'Max', 'As long as the model allows']];
const MODE_SHORT: Record<string, string> = { agent: 'Agent', swarm: 'Swarm', pswarm: 'Parallel', stateless: 'Stateless' };
const SHORT_EXTRA: Record<string, string> = { 'Sub-agents': 'subs', 'Parallel sub-agents': 'psubs' };
const effortName = (v: string) => EFFORTS.find((e) => e[0] === v)?.[1] || (v === 'medium' ? 'Medium' : v);

const models = signal<string[]>([]);
let asked = '';
export function loadModels(thread: string) {
  if (asked === thread + ':ok') return;
  asked = thread + ':ok';
  api('/api/models', {}, thread).then((r) => { models.value = r.items || []; }, () => { asked = ''; });
}

/** Wait until serve reports what was asked for (commands run one after another, at their own speed). */
async function until(session: Session, ok: (s: any) => boolean): Promise<boolean> {
  for (let i = 0; i < 40; i++) {
    await new Promise((r) => setTimeout(r, 250));
    try { const s = await api('/api/status', {}, session.id); if (ok(s)) { session.info.value = s; return true; } } catch { /* try again */ }
  }
  toast('The engine did not answer in time.');
  return false;
}
/** True when serve is at its main menu, so a plain message needs a session started first. */
export async function atMenu(session: Session): Promise<boolean> {
  if (session.ask.peek()) return false;
  try { return (await api('/api/status', {}, session.id)).mode === 'interactive'; } catch { return false; }
}
/** Ask before a session is ended, unless the user turned the question off. */
export async function sure(title: string, text: string): Promise<boolean> {
  if (!opt('warnSessionSwitch', true)) return true;
  const a = await ask({ title, text, ok: 'Continue', remember: 'Do not ask again' });
  if (a && !a.again) setPref('warnSessionSwitch', false);
  return !!a;
}
/** End the open session, if any. True when serve is back at its main menu. */
export async function leave(session: Session): Promise<boolean> {
  if (asking(session)) return false;
  if (await atMenu(session)) return true;
  session.sendQuietly('/qc');
  return until(session, (s) => s.mode === 'interactive');
}
async function setMode(session: Session, mode: string) {
  if (await leave(session) && mode) send('/' + mode, session);
}
/** Plan, ultra, giga and the sub-agent modes are set at serve's main menu: an open session is ended and started again. */
async function toggleExtra(session: Session, k: string) {
  const menu = await atMenu(session);
  if (!menu && !await sure('Start a new session?', 'Changing this starts a new session. The current one is saved.')) return;
  const before = session.info.peek(), mode = menu ? '' : String(before.mode || 'agent').toLowerCase(), was = !!before[k];
  if (!await leave(session)) return;
  send('/' + k, session);
  if (await until(session, (s) => !!s[k] !== was) && mode) send('/' + mode, session);
}

export const stateOf = (session: Session) => {
  const s = session.info.value.mode ? session.info.value : status.value;
  const mode = s.mode && s.mode !== 'interactive' ? String(s.mode).toLowerCase() : '';
  return { s, mode, single: !mode || mode === 'agent' || mode === 'stateless', effort: String(s.effort || '').toLowerCase(), extras: EXTRAS.filter(([k]) => s[k]).map((e) => e[1]) };
};

async function setAgent(session: Session, name: string, mode: string) {
  try {
    await api('/api/agent', { json: { name } }, session.id);
    session.agent.value = name;
    if (mode) { void setMode(session, mode); toast('Restarted the session with ' + name + '.'); } else toast('The next session uses ' + name + '.');
  } catch (e: any) { toast(e.message); }
}
async function setModel(session: Session, slot: string, model: string) {
  try { await api('/api/model', { json: { slot, model } }, session.id); toast(`${slot} now uses ${model}.`); asked = ''; } catch (e: any) { toast(e.message); }
}

function SessionMenu({ session, close }: any) {
  const { s, mode } = stateOf(session);
  return html`<div class="pop-head">Session</div>
    <${Menu} label="Mode" items=${[...MODES.map(([v, t, h]) => ({ value: v, label: mode === v ? t + ' (running)' : 'Start ' + t.toLowerCase(), hint: h, current: mode === v })),
      ...(mode ? [{ value: '', label: 'End the session', hint: 'It is saved and can be resumed' }] : [])]} onPick=${(v: string) => { close(); if (v !== mode) void setMode(session, v); }}/>
    <div class="pop-head">Extras</div>
    ${EXTRAS.map(([k, t, h]) => {
      const forced = (k === 'plan' && (s.ultra || s.giga)) || (k === 'ultra' && s.giga);
      return html`<button type="button" key=${k} class="sw-row" role="switch" aria-checked=${!!s[k]} disabled=${!!forced} onClick=${() => { close(); void toggleExtra(session, k); }}>
        <span class="pm-text"><b>${t}</b><small>${forced ? 'On with ' + (s.giga ? 'Giga' : 'Ultra') : h}</small></span><i class="sw"></i></button>`;
    })}
    ${mode && html`<p class="pop-foot">Changing an extra ends this session and starts a new one.</p>`}`;
}
function AgentMenu({ session, close }: any) {
  const { s, mode } = stateOf(session);
  const list = agents.value.map((a) => ({ value: a.name, label: a.name, hint: a.role || '', note: String(a.model || '').split('/').pop(), current: a.name === s.agent }));
  if (s.agent && !list.some((i) => i.value === s.agent)) list.unshift({ value: s.agent, label: s.agent, hint: '', note: s.model, current: true });
  return html`<div class="pop-head">Agent</div><${Menu} label="Agent" search=${list.length > 7 ? 'Search agents' : ''} items=${list} onPick=${(v: string) => { close(); if (v !== s.agent) void setAgent(session, v, mode); }}/>
    ${mode && html`<p class="pop-foot">Another agent starts a new session. This one is saved.</p>`}`;
}
/** The family a model id belongs to, to group the list. */
const family = (m: string) => {
  const slash = m.indexOf('/');
  if (slash > 0) return m.slice(0, slash);
  const f = /^[a-z]+/i.exec(m)?.[0] || 'Other';
  return f.length < 2 ? 'Other' : f.length <= 3 ? f.toUpperCase() : f[0].toUpperCase() + f.slice(1);
};
export function ModelList({ session, close }: any) {
  const { s } = stateOf(session);
  const [slot, setSlot] = useState<string>(''), [choosing, setChoosing] = useState(false);
  useEffect(() => loadModels(session.id), []);
  const who = slot || s.agent || 'MuxAgent';
  const now = who === s.agent ? s.model : agents.value.find((a) => a.name === who)?.model;
  if (choosing) return html`<div class="pop-head">Change the model of</div><${Menu} search="Search agents" items=${[s.agent, ...agents.value.map((a) => a.name).filter((n) => n !== s.agent)].filter(Boolean).map((n: string) => ({ value: n, label: n, current: n === who }))} onPick=${(v: string) => { setSlot(v); setChoosing(false); }}/>`;
  const items = models.value.map((m) => ({ value: m, label: m, group: family(m), current: m === now })).sort((a, b) => a.group.localeCompare(b.group) || a.value.localeCompare(b.value));
  if (now && !items.some((i) => i.value === now)) items.unshift({ value: now, label: now, group: 'In use', current: true });
  return html`<div class="pop-head">Model of ${who}${agents.value.length > 0 && html`<button type="button" class="link" onClick=${() => setChoosing(true)}>Other agent</button>`}</div>
    <${Menu} search="Search models" custom=${true} items=${items} empty="The provider lists no models. Type an id." onPick=${(v: string) => { close(); if (v !== now) void setModel(session, who, v); }}/>`;
}
function EffortMenu({ session, close }: any) {
  const { effort } = stateOf(session);
  return html`<div class="pop-head">Reasoning effort</div><${Menu} label="Reasoning effort" items=${EFFORTS.map(([v, t, h]) => ({ value: v, label: t, hint: h, current: effort === v || (v === 'med' && effort === 'medium') }))}
    onPick=${(v: string) => { close(); send('/effort ' + v, session); session.info.value = { ...session.info.peek(), effort: v }; }}/>`;
}

const chip = (key: string, value: string) => html`<small>${key}</small><span>${value}</span><${Icon} name="chevron" size=${12}/>`;
export function Pickers({ session }: { session: Session }) {
  const { s, mode, single, effort, extras } = stateOf(session);
  const modeName = mode ? MODES.find((m) => m[0] === mode)?.[1] || mode : 'No session';
  const model = String(s.model || 'none').split('/').pop()!.replace(/^claude-/, '');
  const [tab, setTab] = useState('model');
  const tabs: [string, string, any][] = [['session', 'Session', SessionMenu], ...(single ? [['agent', 'Agent', AgentMenu] as [string, string, any]] : []), ['model', 'Model', ModelList], ...(effort ? [['effort', 'Effort', EffortMenu] as [string, string, any]] : [])];
  return html`<div class="pickers">
    <${Popover} class="pick p-session" label="Session mode" title=${[modeName, ...extras].join(' + ')} button=${chip('Mode', (mode ? MODE_SHORT[mode] || modeName : 'None') + (extras.length === 1 ? ' + ' + (SHORT_EXTRA[extras[0]] || extras[0].toLowerCase()) : extras.length ? ` + ${extras.length} extras` : ''))}>${(close: any) => html`<${SessionMenu} session=${session} close=${close}/>`}<//>
    ${single && html`<${Popover} class="pick p-agent" label="Agent" title="Which agent answers" button=${chip('Agent', s.agent || 'Agent')}>${(close: any) => html`<${AgentMenu} session=${session} close=${close}/>`}<//>`}
    <${Popover} class="pick p-model" label="Model" title=${s.model || 'Model'} boxClass="wide" button=${chip('Model', model)}>${(close: any) => html`<${ModelList} session=${session} close=${close}/>`}<//>
    ${effort && html`<${Popover} class="pick p-effort" label="Reasoning effort" title="How long the model thinks before it answers" button=${chip('Effort', effortName(effort))}>${(close: any) => html`<${EffortMenu} session=${session} close=${close}/>`}<//>`}
    <${Popover} class="pick p-setup" label="Session, agent, model and effort" title="Mode, agent, model and effort" boxClass="wide" button=${html`<span>${model}${effort && html`<em> · ${effortName(effort)}</em>`}</span><${Icon} name="chevron" size=${12}/>`}>${(close: any) => {
      const [id, , C] = tabs.find((t) => t[0] === tab) || tabs[0];
      return html`<div class="pseg" role="tablist">${tabs.map(([k, t]) => html`<button type="button" key=${k} role="tab" aria-selected=${k === id} onClick=${() => setTab(k)}>${t}</button>`)}</div><${C} key=${id} session=${session} close=${close}/>`;
    }}<//>
  </div>`;
}

const amount = (n: number) => (n >= 1e6 ? +(n / 1e6).toFixed(2) + 'M' : n >= 1e3 ? +(n / 1e3).toFixed(n >= 1e5 ? 0 : 1) + 'k' : String(n || 0));
export function ContextGauge({ session, run }: { session: Session; run: (cmd: string) => void }) {
  const { s, mode } = stateOf(session);
  const total = Number(s.tokenThreshold) || 0, used = Number(s.tokens) || 0;
  if (!total || (!mode && !used)) return null;
  const pct = Math.min(100, Math.max(0, Number(s.tokenPct) || 0)), level = pct >= 85 ? 'high' : pct >= 65 ? 'mid' : '';
  const percent = pct > 0 && pct < 1 ? '<1%' : Math.round(pct) + '%';
  const items = session.items.value;
  let turn: any, compacted: any;
  for (let i = items.length - 1; i >= 0 && !(turn && compacted); i--) {
    if (!turn && items[i].kind === 'turnend' && items[i].tokens) turn = items[i];
    if (!compacted && items[i].kind === 'compact' && items[i].from) compacted = items[i];
  }
  const cached = Math.min(used, turn?.cached || 0);
  return html`<${Popover} class=${'gauge ' + level} label=${`Context ${percent} used`} title="How full the context is" button=${html`<span class="ring" style=${`--pct:${Math.max(pct, used ? 3 : 0)}`}></span><small>Context</small><span>${percent}</span>`}>${(close: any) => html`
    <div class="pop-head">Context</div>
    <div class="ctx-body"><p class="ctx-big"><b>${amount(used)}</b> of ${amount(total)} tokens</p>
      <div class=${'meter ' + level} role="meter" aria-valuemin="0" aria-valuemax=${total} aria-valuenow=${used}><i class="cached" style=${`width:${cached / total * 100}%`}></i><i style=${`width:${Math.max(0, used - cached) / total * 100}%`}></i></div>
      <dl class="ctx-list"><div><dt>In use</dt><dd>${used.toLocaleString()} (${percent})</dd></div>
        ${cached > 0 && html`<div><dt><i class="ckey cached"></i>From the provider's cache</dt><dd>${cached.toLocaleString()}</dd></div><div><dt><i class="ckey"></i>New</dt><dd>${(used - cached).toLocaleString()}</dd></div>`}
        <div><dt>Free before compaction</dt><dd>${Math.max(0, total - used).toLocaleString()}</dd></div>
        <div><dt>Compaction starts at</dt><dd>${total.toLocaleString()}</dd></div>
        ${compacted && html`<div><dt>Last compaction</dt><dd>${amount(compacted.from)} → ${amount(compacted.to)}</dd></div>`}</dl>
      <p class="muted">At the limit the older part of the conversation is summarised by itself.</p>
      <div class="row wrap"><button type="button" class="btn main" disabled=${!mode} title=${mode ? '' : 'Needs a running session'} onClick=${() => { close(); run('/compact'); }}>Compact now</button>
        <button type="button" class="btn" disabled=${!mode} onClick=${() => { close(); run('/tokens'); }}>Ask the engine</button></div></div>`}<//>`;
}
