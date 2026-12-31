// The conversation: turns, streaming text, reasoning, tool rows, diffs, sub-agents and prompt cards.
import { html, signal, useEffect, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { Markdown } from './md.js';
import { Thumbs, Sent, pathText } from './files/chips.js';
import { pref } from '../prefs.js';
import { register } from './parts.js';
import { Composer, submit } from './composer.js';
import { targetOf, type Session, type Item } from '../session.js';
import { Above, Mount, toolCard } from './ext.js';
import { cur, send, resume, threads, maxThreads, toast } from '../app.js';
import { openSettings } from './settings.js';

/** The saved session being read (from the sidebar), or null. */
export const viewing = signal<{ name: string; title: string; parts: any[] | null } | null>(null);

const secs = (ms: number | null) => (ms == null ? '' : ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1)} s`);
const Fold = ({ open, children }: any) => html`<div class="fold" data-open=${open}><div inert=${!open}>${children}</div></div>`;

const isDiff = (t: string) => /^@@ |\n@@ /.test(t) || /(^|\n)--- .*\n\+\+\+ /.test(t) || /(^|\n)\s*\d* ?[+-] .*\n\s*\d* ?[+-] /.test(t) && /(^|\n)(diff|Index:|Edited|Updated|Applied)/i.test(t);
const Diff = ({ text }: { text: string }) => html`<div class="diff">${text.trimEnd().split('\n').slice(0, 600).map((l) =>
  html`<span class=${/^\+(?!\+\+)/.test(l) ? 'add' : /^-(?!--)/.test(l) ? 'del' : l.startsWith('@@') ? 'hunk' : ''}>${l || ' '}</span>`)}</div>`;

/** A long block shows a few lines until asked for, when "Fold long blocks" is on. */
function Clamp({ size, skip, children }: any) {
  const [pick, set] = useState<boolean | null>(null);
  const long = !skip && pref('collapseCardsByDefault') && size > pref<number>('collapseThreshold');
  if (!long) return children;
  const open = pick ?? false;
  return html`<div class="clamp" data-open=${open}><div>${children}</div><button type="button" class="link" aria-expanded=${open} onClick=${() => set(!open)}>${open ? 'Show less' : 'Show all'}</button></div>`;
}
const diffOf = (tool: string, args: any, r: any): string | null => (r && !r.error ? (isDiff(r.text) ? r.text : editDiff(tool, args)) : null);

/** What an edit changed, from the call's own arguments, when the result carries no diff. */
function editDiff(tool: string, a: any): string | null {
  if (!/edit|replace|patch/i.test(tool)) return null;
  const before = a.oldText ?? a.old_string ?? a.search, after = a.newText ?? a.new_string ?? a.replace;
  if (typeof before !== 'string' || typeof after !== 'string') return null;
  return [...before.split('\n').map((l) => '-' + l), ...after.split('\n').map((l) => '+' + l)].join('\n');
}

/** The server a tool comes from is in the row's tooltip: the name alone says what happened. */
const short = (tool: string) => tool.replace(/^[A-Z][A-Za-z0-9-]*_(?=[a-z])/, '');
const Tool = register('tool.card', function StockTool({ tool, args, result, sub }: any) {
  const [open, set] = useState(false), r = result;
  const text: string = r ? r.text : '';
  const diff = diffOf(tool, args, r);
  const hasCode = typeof args.code === 'string';
  return html`<div class=${'tool' + (sub ? ' sub' : '')} data-mux="tool"><button class="tool-row" aria-expanded=${open} title=${tool} onClick=${() => set(!open)}>
      <span class=${'mark ' + (!r ? 'run' : r.error ? 'bad' : 'ok')} role="img" aria-label=${!r ? 'running' : r.error ? 'failed' : 'done'}></span><b>${short(tool)}</b><span class="target">${targetOf(args)}</span>
      <small>${sub && pref('showAgentBadge') ? sub + ' · ' : ''}${!r ? 'running' : r.error ? 'failed' : secs(r.ms)}</small><${Icon} name="chevron" size=${14}/></button>
    ${diff && html`<${Clamp} size=${diff.length}><${Diff} text=${diff}/><//>`}
    <${Fold} open=${open}>${open && Object.keys(args).length > 0 && html`<pre class="args">${hasCode ? args.code : JSON.stringify(args, null, 2)}</pre>`}
      ${open && r && html`<pre class=${'out' + (r.error ? ' bad' : '')}>${text.length > 20000 ? text.slice(0, 20000) + '\n... ' + (text.length - 20000) + ' more characters' : text}</pre>`}<//></div>`;
});

/** An extension's card for this tool if there is one; it receives the stock card and can put it anywhere. */
function ToolCard(props: any) {
  const e = toolCard(props.tool), Stock = (p: any) => html`<${Tool} ...${props} ...${p}/>`, stock = useRef<any>(Stock);
  return e ? html`<${Mount} entry=${e} props=${{ ...props, state: !props.result ? 'running' : props.result.error ? 'failed' : 'done', Stock: stock.current }} fallback=${html`<${Tool} ...${props}/>`}/>` : html`<${Tool} ...${props}/>`;
}
const Reasoning = register('message.reasoning', function StockReasoning({ it }: { it: Item }) {
  const [pick, set] = useState<boolean | null>(null), done = it.done.value, mode = pref<string>('showReasoning');
  // "Show" keeps it open until it is long; "Folded" starts closed.
  const open = pick ?? (mode === 'show' && (!done || it.text.value.length <= pref<number>('reasoningCollapseAt')));
  return html`<div class="reasoning" data-mux="thinking"><button class="tool-row" aria-expanded=${open} onClick=${() => set(!open)}><b>${done ? 'Reasoning' : 'Thinking'}</b><${Icon} name="chevron" size=${14}/></button>
    <${Fold} open=${open}><p>${open ? it.text.value : ''}</p><//></div>`;
});

const Ask = register('prompt.card', function StockAsk({ it, session }: { it: Item; session: Session }) {
  const { type, prompt, choices = [], bailout, secret, delimiter } = it.ev, a = it.answer.value;
  const el = useRef<any>(null), [text, setText] = useState(''), [picked, setPicked] = useState<number[]>([]);
  const multi = type === 'multiselect_request';
  const opts: string[] = type === 'confirm_request' ? ['Yes', 'No'] : bailout && choices.length >= 2 ? choices.slice(0, -2) : choices;
  const reply = (v: string) => send(v, session);
  const custom = () => {
    const v = text.trim();
    if (type === 'input_request') {
      if (delimiter) { for (const l of text.split('\n')) reply(l || ' '); reply(delimiter); } else if (v) reply(text);
    } else if (v) reply((multi && picked.length ? picked.join(',') + ',' : '') + '=' + v);
  };
  const choose = (i: number) => {
    if (type === 'confirm_request') reply(i ? 'n' : 'y');
    else if (multi) setPicked((p) => (p.includes(i + 1) ? p.filter((x) => x !== i + 1) : [...p, i + 1].sort((x, y) => x - y)));
    else reply(String(i + 1));
  };
  useEffect(() => { const f = document.activeElement as any; if (a == null && !(f?.matches('input,textarea') && f.value)) el.current?.focus({ preventScroll: true }); }, []);
  if (a != null) {
    const label = type === 'confirm_request' ? (({ y: 'Yes', n: 'No' } as any)[a] || a) : /^[\d,]+$/.test(a) && opts.length ? a.split(',').map((n: string) => opts[+n - 1] || n).join(', ') : secret ? '(hidden)' : a.replace(/^=/, '');
    return html`<div class="ask done"><${Markdown} text=${prompt || ''} chips=${!!pref('fileChips')}/><p class="answer"><${Icon} name="check" size=${14}/> ${label}</p></div>`;
  }
  const key = (e: any) => {
    if (e.target.matches('input,textarea')) return;
    const n = +e.key;
    if (n >= 1 && n <= opts.length) { e.preventDefault(); choose(n - 1); }
    if (e.key === 'Escape' && bailout) { e.stopPropagation(); reply('cancel'); }
  };
  const free = type === 'input_request' || (bailout && type !== 'confirm_request');
  return html`<div class="ask" ref=${el} tabindex="-1" role="group" aria-label="The agent has a question" onKeyDown=${key}><${Markdown} text=${prompt || 'The agent needs an answer.'}/>
    ${opts.length > 0 && html`<div class="opts">${opts.map((o, i) => html`<button key=${i} class="opt" aria-pressed=${multi ? picked.includes(i + 1) : undefined} onClick=${() => choose(i)}><kbd>${i + 1}</kbd>${o}</button>`)}</div>`}
    <div class="row wrap">${multi && html`<button class="btn main" onClick=${() => reply(picked.join(',') || (bailout ? 'cancel' : '1'))}>Send ${picked.length} selected</button>`}
      ${free && html`<form class="row grow" onSubmit=${(e: any) => { e.preventDefault(); custom(); }}>
        ${delimiter ? html`<textarea class="field" rows="3" aria-label="Your answer" value=${text} onInput=${(e: any) => setText(e.target.value)}></textarea>`
          : html`<input class="field" type=${secret ? 'password' : 'text'} aria-label="Your answer" placeholder=${type === 'input_request' ? it.ev.default || 'Your answer' : 'Or write your own answer'} value=${text} onInput=${(e: any) => setText(e.target.value)}/>`}
        <button class="btn">Send</button></form>`}
      ${bailout && html`<button class="btn quiet" onClick=${() => reply('cancel')}>Cancel</button>`}</div></div>`;
});

const UserMessage = register('message.user', function StockUser({ it }: { it: Item }) {
  const long = it.text.length > 900 || it.text.split('\n').length > 14, [all, set] = useState(false);
  return html`<div class="user" data-mux="msg-user"><${Sent} text=${it.text}>${(t: string) => html`<p class=${long && !all ? 'cut' : ''}>${pathText(t)}</p>`}<//>
    ${long && html`<button class="link" onClick=${() => set(!all)}>${all ? 'Show less' : 'Show all'}</button>`}${it.steer && html`<span class="steer">sent while the agent was working</span>`}</div>`;
});
const AgentMessage = register('message.agent', ({ it, last }: { it: Item; last?: boolean }) => html`<div class=${it.done.value ? '' : 'streaming'} data-mux="msg-agent"><${Clamp} size=${it.text.value.length} skip=${last || !it.done.value}><${Markdown} text=${it.text.value} chips=${it.done.value && pref('fileChips')}/><//>${it.done.value && html`<${Thumbs} text=${it.text.value}/>`}</div>`);
const time = (d: Date) => d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });

const delegated = (it: any, lead?: string) => !!(it.agent && lead && it.agent !== lead && (it.kind === 'tool' || it.kind === 'text' || it.kind === 'reasoning'));
/** What the settings leave on screen. Errors and the answer to a command the user sent always show. */
function shown_(it: any, lead?: string): boolean {
  if (delegated(it, lead) && pref('hideSubRoster')) return false;
  switch (it.kind) {
    case 'tool': return !pref('hideToolCalls');
    case 'reasoning': return pref('showReasoning') !== 'hide';
    case 'delegation': return !pref('hideSubRoster') && !pref('hideAllPills');
    case 'hint': return !pref('hideCapabilityHints') && !pref('hideAllPills');
    case 'tokens': return !!pref('showTokens') && !pref('hideAllPills');
    case 'saved': return !!pref('showSavedBanner') && !pref('hideAllPills');
    case 'note': {
      if (it.level === 'error' || it.reply || !it.cat) return true;
      if (pref('hideAllPills')) return false;
      if (it.cat === 'important') return true;
      if (it.cat === 'warn' || it.cat === 'debug') return !!pref('showDebugLines');
      if (it.cat === 'compact') return !pref('hideCompactingPills');
      if (it.cat === 'done') return !pref('hideTaskCompletePills');
      if (it.cat === 'task') return !pref('hideTaskStatusPills') && !pref('hideStatusUpdates');
      return !pref('hideStatusUpdates');
    }
  }
  return true;
}

const amount = (s: string) => { const n = +s.replace(/\D/g, ''); return n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e3 ? (n / 1e3).toFixed(n >= 1e4 ? 0 : 1) + 'k' : String(n); };
function Saved_({ path }: { path: string }) {
  const mode = pref<string>('pathMode');
  const text = mode === 'compact' ? path.split(/[\\/]/).slice(-3).join('/') : mode === 'redacted' ? path.replace(/^([A-Za-z]:\\Users\\|\/(?:home|Users)\/)[^\\/]+/, '$1••••') : path;
  return html`<p class="note saved"><span>Session saved</span> <code title=${mode === 'full' ? path : undefined}>${text}</code>
    <button type="button" class="link" onClick=${() => navigator.clipboard?.writeText(path).then(() => toast('Path copied.'), () => toast('Copy failed.'))}>Copy path</button></p>`;
}
function Hint({ agent, session }: { agent: string; session?: Session }) {
  const [gone, set] = useState(false);
  if (gone) return null;
  const on = (cmd: string) => { if (session) send(cmd, session); set(true); };
  return html`<p class="hint"><span><b>${agent}</b> can delegate to sub-agents. Delegation is off.</span>
    <button type="button" class="btn" onClick=${() => on('/sub')}>Turn on</button><button type="button" class="btn" onClick=${() => on('/psub')}>In parallel</button>
    <button type="button" class="btn quiet" onClick=${() => set(true)}>Dismiss</button><button type="button" class="link" onClick=${() => openSettings('activity')}>Never show</button></p>`;
}
/** Calls that follow each other, as one line. */
function Group({ run, lead }: { run: any[]; lead?: string }) {
  const [pick, set] = useState<boolean | null>(null);
  const sub = delegated(run[0], lead), last = run[run.length - 1];
  const open = pick ?? (sub ? !pref('rosterCollapsed') : !(pref('toolGroupAutoCollapse') && run.length >= pref<number>('toolGroupCollapseAt')));
  const running = run.some((i) => !i.result.value), failed = run.filter((i) => i.result.value?.error).length;
  return html`<div class="tgroup" data-mux="tool-group"><button type="button" class="tool-row" aria-expanded=${open} onClick=${() => set(!open)}>
      <span class=${'mark ' + (running ? 'run' : failed ? 'bad' : 'ok')}></span><b>${sub ? (pref('showAgentBadge') ? run[0].agent : 'Sub-agent') + ': ' : ''}${run.length} tool calls</b><span class="target">${open ? '' : short(last.tool) + ' ' + targetOf(last.args)}</span>
      <small>${failed ? failed + ' failed' : running ? 'running' : ''}</small><${Icon} name="chevron" size=${14}/></button>
    <${Fold} open=${open}>${open && run.map((i) => html`<${ToolCard} key=${i.key} tool=${i.tool} args=${i.args} result=${i.result.value} sub=${delegated(i, lead) ? i.agent : ''}/>`)}<//></div>`;
}
/** The visible items, with runs of tool calls (without a change to show) gathered into groups. */
function arrange(items: any[], lead?: string): any[] {
  const out: any[] = [], visible = items.filter((it) => shown_(it, lead));
  const plainCall = (it: any) => it.kind === 'tool' && it.tool !== 'ask_user' && !diffOf(it.tool, it.args, it.result.value);
  for (let i = 0; i < visible.length; i++) {
    const it = visible[i];
    let j = i + 1;
    if (plainCall(it) && (delegated(it, lead) || pref('toolGrouping'))) while (j < visible.length && plainCall(visible[j]) && visible[j].agent === it.agent) j++;
    if (j - i > 1) { out.push({ kind: 'group', key: it.key, fresh: it.fresh, run: visible.slice(i, j) }); i = j - 1; } else out.push(it);
  }
  return out;
}

function View({ it, session, lead, last }: { it: any; session?: Session; lead?: string; last?: boolean }) {
  switch (it.kind) {
    case 'user': return html`<${UserMessage} it=${it}/>`;
    case 'turn': return html`<div class="dateline"><b>${it.agent}</b><time>${time(it.at)}</time></div>`;
    case 'text': return html`<${AgentMessage} it=${it} last=${last}/>`;
    case 'group': return html`<${Group} run=${it.run} lead=${lead}/>`;
    case 'tokens': return html`<p class="note tokens" title=${`Session tokens ${it.total}${it.cached ? ', cached ' + it.cached : ''}`}>${[it.ms >= 1000 && 'worked ' + Math.round(it.ms / 1000) + 's', amount(it.total) + ' tokens', it.cached && amount(it.cached) !== '0' && amount(it.cached) + ' cached'].filter(Boolean).join(' · ')}</p>`;
    case 'saved': return html`<${Saved_} path=${it.path}/>`;
    case 'hint': return html`<${Hint} agent=${it.agent} session=${session}/>`;
    case 'reasoning': return html`<${Reasoning} it=${it}/>`;
    // The question card says it all; only a failed ask is worth a row. A saved session has no card, so it keeps the row.
    case 'tool': if (it.tool === 'ask_user' && it.at && !it.result.value?.error) return null; return html`<${ToolCard} tool=${it.tool} args=${it.args} result=${it.result.value} sub=${it.agent && lead && it.agent !== lead ? it.agent : ''}/>`;
    case 'ask': return html`<${Ask} it=${it} session=${session}/>`;
    case 'note': return html`<p class=${'note ' + it.level}>${pathText(it.text)}</p>`;
    case 'divider': return html`<p class="divider"><span>${it.text}</span></p>`;
    case 'command': return html`<p class="command">${it.text}</p>`;
    case 'delegation': return html`<p class="delegation"><b>${it.from}</b> asked <b>${it.to}</b>: ${String(it.task).slice(0, 400)}</p>`;
    case 'out': return html`<div class="out">${it.title && html`<h3>${it.title}</h3>`}<pre>${it.text}</pre></div>`;
    case 'table': return html`<div class="prose"><div class="table-wrap"><table><thead><tr>${it.columns.map((c: any) => html`<th>${String(c)}</th>`)}</tr></thead><tbody>${it.rows.map((r: any) => html`<tr>${(Array.isArray(r) ? r : Object.values(r)).map((c: any) => html`<td>${String(c)}</td>`)}</tr>`)}</tbody></table></div></div>`;
    case 'history': {
      const parts = it.parts.value;
      if (!parts) return html`<p class="note info">Loading the saved conversation…</p>`;
      return html`<div>${arrange(parts).map((p: any) => html`<div class="item" key=${p.key}><${View} it=${p}/></div>`)}<p class="divider"><span>Resumed here</span></p></div>`;
    }
  }
  return null;
}
const Row = ({ it, session, lead, last }: any) => html`<div class=${'item' + (it.fresh ? ' fresh' : '')}><${View} it=${it} session=${session} lead=${lead} last=${last}/></div>`;

const STARTERS = [['What is in this workspace?', 'The agent reads the folder and tells you'],
  ['Write a small script, run it, and show me the output', 'Tool calls, a file, a result'], ['Summarize every file here in one table', 'Reading, then a formatted answer']];
function Welcome({ session }: { session: Session }) {
  return html`<div class="welcome" data-mux="splash"><h1 data-mux="splash-title">What are we working on?</h1>
    <p>${session.mode.value ? 'This session is ready.' : 'Type a message to start a session with the lead agent. Mode, agent and model are in the message box.'}</p>
    <div class="starters">${STARTERS.map(([t, s]) => html`<button key=${t} onClick=${() => { session.draft.value = t; submit(session); }}><b>${t}</b><small>${s}</small></button>`)}</div></div>`;
}

function Saved() {
  const v = viewing.value!;
  return html`<div class="chat"><div class="thead saved"><span class="nm">${v.title}</span><small>Saved session</small><span class="grow"></span>
      <button class="btn main" onClick=${() => { viewing.value = null; resume(v.name); }}>Resume here</button>
      ${threads.value.length < maxThreads.value && html`<button class="btn" onClick=${() => { viewing.value = null; resume(v.name, true); }}>In a new thread</button>`}
      <button class="btn quiet" onClick=${() => { viewing.value = null; }}>Back</button></div>
    <div class="transcript" role="log"><div class="column">${!v.parts ? html`<p class="note info">Loading…</p>` : arrange(v.parts).map((p: any) => html`<div class="item" key=${p.key}><${View} it=${p}/></div>`)}</div></div></div>`;
}

const PAGE = 150;
function Transcript() {
  const session = cur();
  const box = useRef<any>(null), col = useRef<any>(null), stick = useRef(true), last = useRef(0), [away, setAway] = useState(false), [shown, setShown] = useState(PAGE), hold = useRef<any>(null);
  // Earlier items are added above: what was being read stays where it is.
  useLayoutEffect(() => { const h = hold.current; if (!h) return; hold.current = null;
    // Rows above get their real height only when drawn, so the correction runs for a few frames.
    let n = 0; const fix = () => { if (!box.current) return; box.current.scrollTop += h.el.getBoundingClientRect().top - h.y; if (++n < 6) requestAnimationFrame(fix); }; fix(); }, [shown]);
  useLayoutEffect(() => {
    const b = box.current, ro = new ResizeObserver(() => { if (stick.current) b.scrollTop = b.scrollHeight; });
    ro.observe(col.current); ro.observe(b);
    return () => ro.disconnect();
  }, []);
  const scroll = () => {
    const b = box.current, end = b.scrollHeight - b.scrollTop - b.clientHeight < 48;
    if (end) stick.current = true; else if (b.scrollTop < last.current - 2) stick.current = false;
    last.current = b.scrollTop;
    setAway(!stick.current);
  };
  const items = session.items.value, n = items.length;
  useLayoutEffect(() => { if (items[n - 1]?.kind === 'user') { stick.current = true; box.current.scrollTop = box.current.scrollHeight; setAway(false); } }, [n]);
  // The engine's start-up notices are not a conversation: until one starts, show the welcome.
  const fresh = !items.some((i) => !['note', 'hint', 'saved', 'tokens'].includes(i.kind) || i.level === 'error' || i.level === 'warning');
  const from = Math.max(0, n - shown), lead = session.info.value.agent || session.agent.value;
  let newest = 0;
  for (let i = n - 1; i >= 0 && !newest; i--) if (items[i].kind === 'text') newest = items[i].key;
  return html`<div class="transcript" ref=${box} onScroll=${scroll} role="log" aria-label="Conversation" data-mux="transcript"><div class="column" ref=${col}>
      ${fresh && html`<${Welcome} session=${session}/>`}
      ${from > 0 && html`<button class="btn quiet" onClick=${() => { const el = col.current.querySelector('.item'); hold.current = { el, y: el.getBoundingClientRect().top }; stick.current = false; setShown(shown + PAGE); }}>Show ${Math.min(PAGE, from)} earlier items</button>`}
      ${!fresh && arrange(items.slice(from), lead).map((it) => html`<${Row} key=${it.key} it=${it} session=${session} lead=${lead} last=${it.key === newest}/>`)}
      ${session.working.value && html`<p class="status" role="status"><span class="mark run"></span>${session.status.value || 'Working'}</p>`}
    </div></div>
    ${away && html`<div class="latest-at"><button class="btn latest" onClick=${() => { stick.current = true; box.current.scrollTo({ top: box.current.scrollHeight }); }}>Jump to latest</button></div>`}`;
}
const Body = register('transcript', Transcript);

export function Chat() {
  if (viewing.value) return html`<${Saved}/>`;
  const session = cur();
  return html`<div class="chat" key=${session.id}><${Body} key=${session.id}/><div class="above"><${Above}/></div><${Composer} session=${session}/></div>`;
}
