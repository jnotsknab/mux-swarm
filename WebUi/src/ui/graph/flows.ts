// Workflows, schedules and daemon activity: the same endpoints the old page's Flows lane used.
import { html, signal, effect, useEffect, useState } from 'mux';
import { ask } from '../pop.js';
import { Icon } from '../icons.js';
import { Markdown } from '../md.js';
import { api } from '../../api.js';
import { connection } from '../../connection.js';
import { toast, send, current, agents } from '../../app.js';
import { addSettings, pref } from '../../prefs.js';
import { jobs, removeJob, clearFinished, announce } from './daemon.js';
import { ScriptEditor, scriptRun } from './script.js';

addSettings('automation', 'Automation', 80, [
  { key: 'flowsAutoActivity', label: 'Open Activity when a workflow starts', hint: 'Off: stay on the current tab.', words: 'workflows runs flows', def: true },
]);
announce.run = (text) => toast(text);

const view = signal<'saved' | 'triggers' | 'activity'>('saved');
const sub = signal<'runs' | 'jobs'>('runs');
const data = signal<any>(null);
const failed = signal('');
export const running = signal(0);
const openTasks = signal<Set<string>>(new Set()), outputs = signal<Record<string, { text: string; final: boolean }>>({});
const hidden = signal<Set<string>>(new Set()), folded = signal<Set<string>>(new Set()), savedFolded = signal(false);

const enc = encodeURIComponent;
/** Runs belong to the thread on screen. */
const call = (path: string, opts: any = {}) => api(path, opts, current.peek());
const post = (path: string, json: any = {}) => call(path, { json });
/** The daemon belongs to the main serve process, whatever thread is on screen. */
const daemonPost = (path: string, json: any = {}) => api(path, { json });
const flip = (s: typeof hidden, id: string) => { const n = new Set(s.peek()); if (!n.delete(id)) n.add(id); s.value = n; };

// ---- runs are watched even with the panel closed, so a finished one is announced
const before = new Map<string, string>();
let seeded = '', timer: any = 0, loading = false;
async function load() {
  if (loading || connection.peek() !== 'connected') return;
  loading = true;
  const thread = current.peek();
  try {
    const d = await api('/api/workflows', {}, thread);
    if (thread !== current.peek()) return;
    for (const r of d.items || []) {
      const was = before.get(r.id);
      if (seeded === thread + '.' && was && was !== r.state && r.state !== 'running') toast(`Workflow ${r.state}: ${r.name || r.id}`);
      before.set(r.id, r.state);
    }
    seeded = thread + '.';
    data.value = d; failed.value = ''; running.value = d.running || 0;
    await readOutputs(d);
  } catch (e: any) { failed.value = e.message; }
  finally {
    loading = false;
    clearTimeout(timer);
    timer = setTimeout(load, running.peek() ? 1500 : 10000);
  }
}
async function readOutputs(d: any) {
  for (const key of openTasks.peek()) {
    if (outputs.peek()[key]?.final) continue;
    const [run, task] = key.split('::');
    const status = d?.items.find((r: any) => r.id === run)?.sections.flatMap((s: any) => s.tasks).find((t: any) => t.id === task)?.status;
    try {
      const r = await call(`/api/workflows/${enc(run)}/task/${enc(task)}/output`);
      outputs.value = { ...outputs.peek(), [key]: { text: r.output || '', final: !!status && status !== 'running' && status !== 'pending' } };
    } catch { if (!outputs.peek()[key]) outputs.value = { ...outputs.peek(), [key]: { text: '', final: false } }; }
  }
}
effect(() => { if (connection.value === 'connected') { current.value; queueMicrotask(load); } });

function started() {
  if (pref<boolean>('flowsAutoActivity')) { view.value = 'activity'; sub.value = 'runs'; }
  void load();
}
const attempt = async (what: string, fn: () => Promise<any>) => { try { await fn(); return true; } catch (e: any) { toast(`${what} failed: ${e.message}`); return false; } };

const DOT: Record<string, string> = { done: 'online', failed: 'offline', running: 'checking', cancelled: 'warn' };
const Dot = ({ s }: { s: string }) => html`<span class=${'g-dot ' + (DOT[s] || '')} title=${s}></span>`;

// ---- saved definitions
function Saved() {
  const [busy, set] = useState(''), saved: string[] = data.value?.saved || [];
  if (!saved.length) return html`<p class="muted">No saved workflows. Start one with New, then save a run from Activity to reuse it here.</p>`;
  const run = async (name: string) => { set(name); if (await attempt('Run', () => post(`/api/workflows/saved/${enc(name)}/run`))) started(); set(''); };
  const drop = async (name: string) => {
    if (!await ask({ title: `Delete ${name}?`, text: 'The saved workflow is removed from disk.', ok: 'Delete', danger: true })) return;
    await attempt('Delete', () => call('/api/workflows/saved/' + enc(name), { method: 'DELETE' }));
    void load();
  };
  return html`<section class="g-card"><button class="g-head" aria-expanded=${!savedFolded.value} onClick=${() => { savedFolded.value = !savedFolded.value; }}><${Icon} name="chevron" size=${14}/><b>Saved definitions</b><small>${saved.length}</small></button>
    ${!savedFolded.value && saved.map((s) => html`<div key=${s} class="row" data-saved=${s}><span class="grow">${s}</span><button class="btn" disabled=${busy === s} onClick=${() => run(s)}>${busy === s ? 'Running…' : 'Run'}</button>
      <button class="ib" title="Delete saved workflow" aria-label=${'Delete ' + s} onClick=${() => drop(s)}><${Icon} name="trash" size=${14}/></button></div>`)}</section>`;
}

function NewWorkflow({ close }: { close: () => void }) {
  const [name, setName] = useState(''), [goal, setGoal] = useState(''), [mode, setMode] = useState('dynamic');
  const [note, setNote] = useState<{ text: string; bad?: boolean }>({ text: '' }), [since, setSince] = useState(0), [, tick] = useState(0);
  const ready = async (): Promise<boolean> => {
    if (mode !== 'dynamic') { setNote({ text: '' }); return true; }
    setNote({ text: 'Checking dynamic mode…' });
    try {
      const pf = await call('/api/workflows/preflight');
      if (pf.ready) { setNote({ text: '' }); return true; }
      setNote({ text: pf.message || (pf.installable ? 'The SDK is installed on start.' : 'Dynamic mode is unavailable.'), bad: !pf.installable });
      return !!pf.installable;
    } catch { setNote({ text: '' }); return true; } // the start request decides
  };
  useEffect(() => { void ready(); }, [mode]);
  useEffect(() => { if (!since) return; const t = setInterval(() => tick((n) => n + 1), 1000); return () => clearInterval(t); }, [since]);
  const submit = async (e: any) => {
    e.preventDefault();
    if (!goal.trim()) return setNote({ text: 'A goal is required.', bad: true });
    if (!(await ready())) return;
    setSince(Date.now());
    try {
      const r = await post('/api/workflows', { name: name.trim(), goal: goal.trim(), mode });
      if (r.dispatch === 'goal') send(goal.trim());
      close(); started();
    } catch (err: any) { setSince(0); setNote({ text: err.message, bad: true }); }
  };
  return html`<form class="g-card g-form" onSubmit=${submit} onKeyDown=${(e: any) => { if (e.key === 'Escape') { e.stopPropagation(); close(); } }}><h3>New workflow</h3>
    <label>Name<input class="field" name="name" placeholder="release-audit" value=${name} onInput=${(e: any) => setName(e.target.value)}/></label>
    <label>Goal<textarea class="field" name="goal" rows="3" placeholder="Audit the repo for unused dependencies and remove them." value=${goal} onInput=${(e: any) => setGoal(e.target.value)}></textarea></label>
    <label>Mode<select class="field" name="mode" value=${mode} onChange=${(e: any) => setMode(e.target.value)}><option value="dynamic">dynamic: an agent writes a driver script</option><option value="static">static: run as a goal in this session</option></select></label>
    ${(since > 0 || note.text) && html`<p class=${'note' + (note.bad ? ' error' : '')} role="status">${since ? (mode === 'dynamic' ? `Writing the driver script… ${Math.round((Date.now() - since) / 1000)}s (this can take a few minutes)` : 'Starting…') : note.text}</p>`}
    <div class="row"><span class="grow"></span><button type="button" class="btn quiet" onClick=${close}>Cancel</button><button class="btn main" disabled=${since > 0}>Start</button></div></form>`;
}

// ---- triggers
type Arg = [key: string, type: string, initial: any, label: string, min?: number, max?: number];
const at = (time: string, rest: string) => { const [h, m] = String(time).split(':'); return `${+m} ${+h} ${rest}`; };
const PRESETS: { label: string; args: Arg[]; build: ((a: any) => string) | null }[] = [
  { label: 'Every N minutes', args: [['n', 'number', 15, 'Minutes', 1, 59]], build: (a) => `*/${a.n} * * * *` },
  { label: 'Every hour, at minute', args: [['m', 'number', 0, 'Minute', 0, 59]], build: (a) => `${a.m} * * * *` },
  { label: 'Every day at', args: [['t', 'time', '03:00', 'Time']], build: (a) => at(a.t, '* * *') },
  { label: 'Every weekday (Mon-Fri) at', args: [['t', 'time', '09:00', 'Time']], build: (a) => at(a.t, '* * 1-5') },
  { label: 'Every week on', args: [['d', 'dow', '1', 'Day'], ['t', 'time', '09:00', 'Time']], build: (a) => at(a.t, `* * ${a.d}`) },
  { label: 'Every month on day', args: [['d', 'number', 1, 'Day', 1, 28], ['t', 'time', '09:00', 'Time']], build: (a) => at(a.t, `${a.d} * *`) },
  { label: 'Custom cron expression', args: [], build: null },
];
const DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

function NewTrigger({ close, done }: { close: () => void; done: () => void }) {
  const [type, setType] = useState('cron'), [preset, setPreset] = useState(0), [args, setArgs] = useState<any>({});
  const [f, setF] = useState<any>({ id: '', schedule: '', path: '', check: '', goal: '', mode: 'agent', agent: '', interval: '30' });
  const [note, setNote] = useState<{ text: string; bad?: boolean }>({ text: '' });
  const p = PRESETS[preset], values: any = Object.fromEntries(p.args.map(([k, , d]) => [k, args[k] ?? d]));
  const cron = p.build ? p.build(values) : f.schedule.trim();
  const bind = (k: string) => {
    const on = (e: any) => setF((old: any) => ({ ...old, [k]: e.target.value }));
    return { name: k, value: f[k], onInput: on, onChange: on };
  };
  const submit = async (e: any) => {
    e.preventDefault();
    const body: any = { id: f.id.trim(), type, mode: f.mode };
    if (type === 'cron') body.schedule = cron;
    if (type === 'watch') body.path = f.path.trim();
    if (type === 'status') { body.check = f.check.trim(); if (+f.interval > 0) body.interval = +f.interval; }
    else { body.goal = f.goal.trim(); if (f.mode === 'agent' && f.agent) body.agent = f.agent; }
    setNote({ text: 'Creating…' });
    try { await daemonPost('/api/daemon/trigger', body); close(); done(); } catch (err: any) { setNote({ text: err.message, bad: true }); }
  };
  return html`<form class="g-card g-form" onSubmit=${submit} onKeyDown=${(e: any) => { if (e.key === 'Escape') { e.stopPropagation(); close(); } }}><h3>New trigger</h3>
    <div class="seg" role="group" aria-label="Trigger type">${[['cron', 'Cron'], ['watch', 'Watch'], ['status', 'Status']].map(([t, label]) => html`<button type="button" key=${t} aria-pressed=${type === t} onClick=${() => setType(t)}>${label}</button>`)}</div>
    <label>Id<input class="field" placeholder="nightly-audit" ...${bind('id')}/></label>
    ${type === 'cron' && html`<label>When<select class="field" name="preset" value=${preset} onChange=${(e: any) => { setPreset(+e.target.value); setArgs({}); }}>${PRESETS.map((x, i) => html`<option key=${i} value=${i}>${x.label}</option>`)}</select></label>
      ${p.args.length > 0 && html`<div class="row">${p.args.map(([k, t, , label, min, max]) => html`<label class="grow" key=${preset + k}>${label}${t === 'dow'
        ? html`<select class="field" value=${values[k]} onChange=${(e: any) => setArgs({ ...args, [k]: e.target.value })}>${DAYS.map((d, i) => html`<option key=${d} value=${String(i)}>${d}</option>`)}</select>`
        : html`<input class="field" type=${t} min=${min} max=${max} value=${values[k]} onInput=${(e: any) => setArgs({ ...args, [k]: e.target.value })}/>`}</label>`)}</div>`}
      ${!p.build && html`<label>Cron expression <small>min hour day month weekday</small><input class="field" placeholder="0 3 * * *" ...${bind('schedule')}/></label>`}
      ${cron && html`<p class="muted">cron: <code>${cron}</code></p>`}`}
    ${type === 'watch' && html`<label>Path glob<input class="field" placeholder="src/**/*.cs" ...${bind('path')}/></label>`}
    ${type === 'status' && html`<label>Check <small>http:// · process:name · tcp:host:port</small><input class="field" placeholder="https://example.com/health" ...${bind('check')}/></label>`}
    ${type !== 'status' && html`<label>Goal<textarea class="field" rows="2" placeholder="Summarise what changed and post it." ...${bind('goal')}></textarea></label>`}
    <div class="row wrap"><label class="grow">Mode<select class="field" ...${bind('mode')}><option value="agent">agent</option><option value="swarm">swarm</option><option value="pswarm">pswarm</option></select></label>
      ${f.mode === 'agent' && type !== 'status' && html`<label class="grow">Agent<select class="field" ...${bind('agent')}><option value="">(default)</option>${agents.value.map((a: any) => html`<option key=${a.name} value=${a.name}>${a.role ? `${a.name}: ${a.role}` : a.name}</option>`)}</select></label>`}
      ${type === 'status' && html`<label>Interval (s)<input class="field" type="number" min="5" ...${bind('interval')}/></label>`}</div>
    ${note.text && html`<p class=${'note' + (note.bad ? ' error' : '')} role="status">${note.text}</p>`}
    <div class="row"><span class="grow"></span><button type="button" class="btn quiet" onClick=${close}>Cancel</button><button class="btn main">Create</button></div></form>`;
}

const ago = (iso: string) => {
  const s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000));
  return s < 45 ? 'just now' : s < 3600 ? Math.round(s / 60) + 'm ago' : s < 86400 ? Math.round(s / 3600) + 'h ago' : Math.round(s / 86400) + 'd ago';
};
const when = (iso: string) => new Date(iso).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });

const ELSEWHERE = 'runs in another Mux process';
/** Whether a trigger is waiting for its time, here or in another Mux process on this install. */
const here = (t: any) => t.enabled && (!t.state || t.state === 'on' || t.state === ELSEWHERE);
/** What the engine says beyond "on": muted, run by another process, not running and why, not saved. */
const signs = (t: any): string[] => [!t.enabled ? 'muted' : t.state && t.state !== 'on' && t.state !== 'the daemon is off' ? t.state : '', t.saved === false ? 'this session only' : ''].filter(Boolean);

function Triggers({ stamp }: { stamp: number }) {
  const [d, set] = useState<any>(null), [n, again] = useState(0), [busy, setBusy] = useState(''), [wide, setWide] = useState<Set<string>>(new Set());
  useEffect(() => {
    const read = () => api('/api/daemon').then(set, (e) => set({ error: e.message }));
    void read();
    const t = setInterval(() => { if (!document.hidden) void read(); }, 5000);
    return () => clearInterval(t);
  }, [n, stamp]);
  if (!d) return html`<p class="muted">Loading…</p>`;
  if (d.error) return html`<p class="note error">Could not load the daemon: ${d.error}</p>`;
  const act = async (key: string, what: string, fn: () => Promise<any>) => { setBusy(key); await attempt(what, fn); setBusy(''); again((x) => x + 1); };
  const widen = (id: string) => { const s = new Set(wide); if (!s.delete(id)) s.add(id); setWide(s); };
  return html`<section class="g-card g-line"><${Dot} s=${d.enabled ? 'running' : 'idle'}/><b class="grow">Daemon ${d.enabled ? 'running' : 'stopped'}</b>
      <button class="btn" disabled=${busy === 'daemon'} onClick=${() => act('daemon', d.enabled ? 'Stop' : 'Start', () => daemonPost('/api/daemon', { enabled: !d.enabled }))}>${d.enabled ? 'Stop' : 'Start'}</button></section>
    ${!d.items.length && html`<p class="muted">No triggers. Use New to add a schedule.</p>`}
    ${d.items.map((t: any) => html`<section key=${t.id} class=${'g-card g-trigger' + (t.enabled ? '' : ' off')} data-trigger=${t.id}>
      <div class="row wrap"><${Dot} s=${here(t) ? 'done' : 'idle'}/><b class="g-mono">${t.id}</b><small>${[t.type, ...signs(t)].join(' · ')}</small><span class="grow"></span>
        <small>${[t.lastFired ? 'last fired ' + ago(t.lastFired) : 'not fired yet', d.enabled && t.nextFire ? 'next ' + when(t.nextFire) : ''].filter(Boolean).join(' · ')}</small></div>
      <small class="g-mono">${[t.schedule, t.path, t.check, t.mode, t.agent].filter(Boolean).join(' · ')}</small>
      ${t.goal && html`<p class=${'g-goal' + (wide.has(t.id) ? '' : ' clamp')}>${t.goal}</p>`}
      <div class="row wrap">${t.goal && html`<button class="btn" disabled=${!d.enabled || busy === t.id} title=${d.enabled ? 'Run the goal now' : 'Start the daemon first'} onClick=${() => act(t.id, 'Fire', async () => { await daemonPost(`/api/daemon/${enc(t.id)}/fire`); toast('Fired ' + t.id); })}><${Icon} name="play" size=${14}/> Fire now</button>`}
        <button class="btn" disabled=${busy === t.id} onClick=${() => act(t.id, 'Change', () => daemonPost(`/api/daemon/${enc(t.id)}/toggle`, { enabled: !t.enabled }))}>${t.enabled ? 'Mute' : 'Unmute'}</button>
        ${t.goal && t.goal.length > 120 && html`<button class="chip" aria-expanded=${wide.has(t.id)} onClick=${() => widen(t.id)}>${wide.has(t.id) ? 'Show less' : 'Show more'}</button>`}<span class="grow"></span>
        <button class="btn quiet g-danger" onClick=${async () => { if (await ask({ title: `Delete the trigger ${t.id}?`, text: 'This changes Config.json.', ok: 'Delete', danger: true })) void act(t.id, 'Delete', () => api('/api/daemon/' + enc(t.id), { method: 'DELETE' })); }}>Delete</button></div></section>`)}`;
}

// ---- runs
function Task({ run, t }: { run: any; t: any }) {
  const key = run.id + '::' + t.id, open = openTasks.value.has(key), out = outputs.value[key];
  const meta = [t.agent, t.model, t.secs != null && t.secs + 's', t.tools != null && t.tools + ' tools', t.tokens != null && Number(t.tokens).toLocaleString() + ' tok'].filter(Boolean);
  return html`<div class="g-task" data-task=${t.id}><button class="g-head" aria-expanded=${open} onClick=${() => { flip(openTasks, key); if (!open) void readOutputs(data.peek()); }}><${Dot} s=${t.status}/><b>${t.label || t.id}</b></button>
    ${meta.length > 0 && html`<small>${meta.join(' · ')}</small>`}${t.detail && html`<small>${String(t.detail).slice(0, 120)}</small>`}
    ${open && html`<pre class="g-out" ref=${(el: any) => { if (el && !out?.final) el.scrollTop = el.scrollHeight; }}>${out ? out.text.trim() ? out.text : '(no output captured)' : 'loading output…'}</pre>`}</div>`;
}
function Run({ r }: { r: any }) {
  const tasks = r.sections.flatMap((s: any) => s.tasks), done = tasks.filter((t: any) => t.status === 'done').length;
  const live = r.state === 'running', shut = folded.value.has(r.id);
  const [naming, setNaming] = useState<string | null>(null), [busy, setBusy] = useState(false);
  const act = async (what: string, fn: () => Promise<any>) => { setBusy(true); const ok = await attempt(what, fn); setBusy(false); void load(); return ok; };
  const save = async (e: any) => {
    e.preventDefault();
    if (!naming?.trim()) return;
    if (await act('Save', async () => { const s = await post(`/api/workflows/${enc(r.id)}/save`, { name: naming.trim() }); toast('Saved as ' + s.saved); })) setNaming(null);
  };
  const stage = (s: any) => {
    const d = s.tasks.filter((t: any) => t.status === 'done').length;
    return s.tasks.some((t: any) => t.status === 'failed') ? 'failed' : s.tasks.some((t: any) => t.status === 'running') ? 'running' : d && d === s.tasks.length ? 'done' : 'idle';
  };
  return html`<section class=${'g-card g-run ' + r.state} data-run=${r.id}>
    <div class="row wrap"><${Dot} s=${r.state}/><b class="grow">${r.name || r.id}</b><small>${r.mode} · ${r.state} · ${done}/${tasks.length}</small>
      <button class="ib g-fold" title=${shut ? 'Expand' : 'Collapse'} aria-label="Collapse" aria-expanded=${!shut} onClick=${() => flip(folded, r.id)}><${Icon} name="chevron" size=${14}/></button>
      <button class="ib" title="Hide this run" aria-label="Hide this run" onClick=${() => flip(hidden, r.id)}><${Icon} name="x" size=${14}/></button></div>
    <progress max="100" value=${tasks.length ? Math.round((done / tasks.length) * 100) : 0} aria-label="progress"></progress>
    <div class="row wrap">${live && html`<button class="btn" disabled=${busy} onClick=${() => act('Cancel', () => post(`/api/workflows/${enc(r.id)}/cancel`))}>Cancel run</button>`}
      ${r.mode === 'dynamic' && html`<button class="btn" disabled=${live || busy} onClick=${() => act('Re-run', () => post(`/api/workflows/${enc(r.id)}/rerun`))}>Re-run</button>
        <button class="btn" onClick=${() => setNaming(naming === null ? r.id.replace(/^\d{8}-\d{6}-/, '') : null)}>Save</button>
        <button class="btn" onClick=${() => { scriptRun.value = r.id; }}>Script</button>`}</div>
    ${naming !== null && html`<form class="row" onSubmit=${save} onKeyDown=${(e: any) => { if (e.key === 'Escape') { e.stopPropagation(); setNaming(null); } }}><input class="field" aria-label="Save this workflow as" value=${naming} onInput=${(e: any) => setNaming(e.target.value)}/><button class="btn main" disabled=${busy}>Save as</button></form>`}
    ${r.error && html`<p class="note error">${r.error}</p>`}
    ${!shut && (!tasks.length ? html`<p class="muted">${live ? 'Starting… the driver is writing its task plan.' : 'No tasks recorded for this run.'}</p>`
      : r.sections.map((s: any, i: number) => html`<div key=${i} class="g-stage-list">
          <h4><${Dot} s=${stage(s)}/>${s.name || 'Stage ' + (i + 1)} · ${s.tasks.filter((t: any) => t.status === 'done').length}/${s.tasks.length}</h4>
          <div class="g-tasks">${s.tasks.map((t: any) => html`<${Task} key=${t.id} run=${r} t=${t}/>`)}</div></div>`))}</section>`;
}
function Runs() {
  const items = (data.value?.items || []).filter((r: any) => !hidden.value.has(r.id));
  if (!items.length) return html`<p class="muted">No workflow runs yet. Start one from the Workflows tab.</p>`;
  return html`${items.map((r: any) => html`<${Run} key=${r.id} r=${r}/>`)}`;
}

// ---- daemon jobs
function Jobs() {
  const [open, set] = useState<Set<string>>(new Set());
  if (!jobs.value.length) return html`<p class="muted">No daemon jobs since this page connected.</p>`;
  const flipJob = (key: string) => { const s = new Set(open); if (!s.delete(key)) s.add(key); set(s); };
  return html`${jobs.value.map((j) => html`<section key=${j.key} class=${'g-card g-job ' + j.state} data-job=${j.label}>
    <div class="row"><button class="g-head grow" aria-expanded=${open.has(j.key)} onClick=${() => flipJob(j.key)}><${Dot} s=${j.state === 'done' ? 'done' : j.state ? 'failed' : 'running'}/><b>${j.label}</b><small>${j.status}</small></button>
      <button class="ib" title="Remove this job" aria-label=${'Remove ' + j.label} onClick=${() => removeJob(j.key)}><${Icon} name="x" size=${14}/></button></div>
    ${!open.has(j.key) && j.lines.some((l) => l.kind === 'md') && html`<div class="g-text g-answer"><${Markdown} text=${j.lines.filter((l) => l.kind === 'md').pop()!.text}/></div>`}
    ${open.has(j.key) && html`<div class="g-log scroll">${j.lines.map((l, i) => l.kind === 'md' ? html`<div key=${i} class="g-text"><${Markdown} text=${l.text}/></div>`
      : l.kind === 'tool' ? html`<details key=${i} class="g-call"><summary>${l.text} <small>${l.summary}</small></summary>${l.detail && html`<pre>${l.detail.slice(0, 20000)}</pre>`}</details>`
      : html`<p key=${i} class=${'g-sys ' + (l.cls || '')}>${l.text}</p>`)}</div>`}</section>`)}`;
}

export function FlowsPanel() {
  const [composing, set] = useState(false), [stamp, again] = useState(0), v = view.value;
  useEffect(() => { void load(); }, []);
  const tab = (k: 'saved' | 'triggers' | 'activity', label: string, badge = 0) => html`<button role="tab" aria-selected=${v === k} aria-pressed=${v === k} onClick=${() => {
      // Activity opens on the side where something happened.
      if (k === 'activity' && view.peek() !== k) { if (jobs.peek().length && !(data.value?.items || []).some((r: any) => !hidden.value.has(r.id))) sub.value = 'jobs'; else if (!jobs.peek().length) sub.value = 'runs'; }
      view.value = k; set(false); void load(); }}>${label}${badge > 0 && html`<span class="g-badge">${badge}</span>`}</button>`;
  const active = jobs.value.filter((j) => !j.state).length || jobs.value.length;
  return html`<div class="g-panel"><div class="g-bar"><div class="seg" role="tablist">${tab('saved', 'Workflows')}${tab('triggers', 'Schedules')}${tab('activity', 'Activity', running.value)}</div><span class="grow"></span>
      ${v !== 'activity' && html`<button class="btn" aria-expanded=${composing} onClick=${() => set(!composing)}><${Icon} name="plus" size=${14}/> New</button>`}
      <button class="ib" title="Refresh" aria-label="Refresh" onClick=${() => { again((n) => n + 1); void load(); }}><${Icon} name="refresh" size=${14}/></button></div>
    <div class="scroll g-flows">
      ${composing && v === 'saved' && html`<${NewWorkflow} close=${() => set(false)}/>`}
      ${composing && v === 'triggers' && html`<${NewTrigger} close=${() => set(false)} done=${() => again((n) => n + 1)}/>`}
      ${failed.value && v !== 'triggers' && html`<p class="note error">Could not load workflows: ${failed.value}</p>`}
      ${v === 'saved' && html`<${Saved}/>`}
      ${v === 'triggers' && html`<${Triggers} stamp=${stamp}/>`}
      ${v === 'activity' && html`<div class="row wrap"><div class="seg" role="tablist"><button role="tab" aria-pressed=${sub.value === 'runs'} onClick=${() => { sub.value = 'runs'; }}>Workflow runs</button>
          <button role="tab" aria-pressed=${sub.value === 'jobs'} onClick=${() => { sub.value = 'jobs'; }}>Daemon jobs${active > 0 && html`<span class="g-badge">${active}</span>`}</button></div><span class="grow"></span>
          ${sub.value === 'jobs' && html`<button class="btn quiet" onClick=${clearFinished}>Clear finished</button>`}</div>
        ${sub.value === 'runs' ? html`<${Runs}/>` : html`<${Jobs}/>`}`}
    </div>${scriptRun.value && html`<${ScriptEditor} run=${scriptRun.value} rerun=${() => { view.value = 'activity'; sub.value = 'runs'; void load(); }}/>`}</div>`;
}
