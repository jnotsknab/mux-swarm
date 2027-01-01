// The conversation: turns, streaming text, reasoning, tool calls, sub-agents and prompt cards.
import { Offer } from './start.js';
import { html, signal, useEffect, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { Markdown } from './md.js';
import { register, Safe } from './parts.js';
import { Composer, submit, run } from './composer.js';
import { labelOf, opt, type Session, type Item, type SubRow } from '../session.js';
import { Above, thinking } from './ext.js';
import { Clamp, CopyButton, anchor, folds, over, previewLines } from './fold.js';
import { Group, Single, ToolCard, secs } from './tools.js';
import { cur, answer, resume, threads, maxThreads, sessions, health } from '../app.js';
import { setPref } from '../prefs.js';
import { Thumbs, Sent, pathText } from './files/chips.js';
import { remote, setRemote } from './graph/remote.js';

/** The saved session being read (from the sidebar), or null. */
export const viewing = signal<{ name: string; title: string; parts: any[] | null } | null>(null);

const time = (at: any) => (at ? new Date(at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '');
const amount = (n: number) => (n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e3 ? (n / 1e3).toFixed(n >= 1e4 ? 0 : 1) + 'k' : String(n));

const Reasoning = register('message.reasoning', function StockReasoning({ it }: { it: Item }) {
  const [pick, set] = useState<boolean | null>(null), done = it.done.value, mode = opt('showReasoning', 'show');
  const text: string = it.text.value;
  // "Show" keeps it open until it is long; "Collapsed" starts folded. A click wins over both.
  const open = pick ?? (mode === 'show' && text.length < opt('reasoningCollapseAt', 600));
  const flat = open ? '' : text.slice(-400).replace(/\s+/g, ' ').trim();
  return html`<div class=${'reasoning' + (open ? ' open' : '')} data-mux="thinking"><button type="button" class="tool-row" aria-expanded=${open} onClick=${(e: any) => { anchor(e.currentTarget); set(!open); }}>
      <${Icon} name="chevron" size=${12}/><b>${done ? 'Reasoning' : 'Thinking'}</b><span class="target">${done && flat ? text.slice(0, 200).replace(/\s+/g, ' ') : flat.slice(-110)}</span></button>
    <div class="fold" data-open=${open}><div inert=${!open}><div class="think">${open ? html`<${Markdown} text=${text}/>` : null}</div></div></div></div>`;
});

/** A question; what it allows (a program, files) as plain text, letter by letter, never as Markdown. Long ones fold, and say so. */
const Question = ({ ev, chips }: { ev: any; chips?: boolean }) => !Array.isArray(ev.exact) ? html`<${Markdown} text=${ev.prompt || ''} chips=${chips}/>`
  : html`<div class="exact"><p>${ev.question}</p>${ev.exact.map((t: any, i: number) => html`<${Clamp} key=${i} lines=${14} fold=${true} more=${`Show all of it (${String(t).length} characters)`}><pre>${String(t)}</pre><//>`)}</div>`;

const Ask = register('prompt.card', function StockAsk({ it, session }: { it: Item; session: Session }) {
  const { type, prompt, choices = [], bailout, secret, delimiter } = it.ev, a = it.answer.value, sent = it.sent.value;
  const el = useRef<any>(null), [text, setText] = useState(''), [picked, setPicked] = useState<number[]>([]);
  const multi = type === 'multiselect_request';
  const opts: string[] = type === 'confirm_request' ? ['Yes', 'No'] : bailout && choices.length >= 2 ? choices.slice(0, -2) : choices;
  const reply = (v: string | string[]) => answer(it, v, session);
  const custom = () => {
    const v = text.trim();
    if (type === 'input_request') {
      if (delimiter) { reply([...text.split('\n').map((l) => l || ' '), delimiter]); } else if (v) reply(text); else if (it.ev.default) reply(it.ev.default);
    } else if (v) reply((multi && picked.length ? picked.join(',') + ',' : '') + '=' + v);
  };
  const submitMulti = () => reply(picked.join(',') || (bailout ? 'cancel' : '1'));
  const choose = (i: number) => {
    if (type === 'confirm_request') reply(i ? 'n' : 'y');
    else if (multi) setPicked((p) => (p.includes(i + 1) ? p.filter((x) => x !== i + 1) : [...p, i + 1].sort((x, y) => x - y)));
    else reply(String(i + 1));
  };
  // The card takes the focus for its number keys, but never from a field someone is typing in.
  useEffect(() => { const f = document.activeElement as any; if (a == null && !(f?.matches('input,textarea') && f.value)) el.current?.focus({ preventScroll: true }); }, []);
  if (a != null) {
    const label = a === '(closed)' ? 'Closed without an answer' : a === 'cancel' ? 'Cancelled' : type === 'confirm_request' ? (({ y: 'Yes', n: 'No' } as any)[a] || a)
      : secret ? '(hidden)' : opts.length ? a.split(',').map((n: string) => (/^\d+$/.test(n) ? opts[+n - 1] || n : n.replace(/^=/, ''))).join(', ') : a.replace(/^=/, '');
    return html`<div class="ask done"><${Question} ev=${it.ev} chips=${opt('fileChips', true)}/><p class="answer"><${Icon} name=${a === '(closed)' || a === 'cancel' ? 'x' : 'check'} size=${14}/> ${label}</p></div>`;
  }
  const key = (e: any) => {
    if (e.target.matches('input,textarea') || e.ctrlKey || e.metaKey || e.altKey || e.repeat) return;
    const n = +e.key;
    if (n >= 1 && n <= Math.min(9, opts.length)) { e.preventDefault(); choose(n - 1); }
    else if (e.key === 'Enter' && multi && e.target === el.current) { e.preventDefault(); submitMulti(); }
    else if (e.key === 'Escape' && bailout) { e.preventDefault(); e.stopPropagation(); reply('cancel'); }
  };
  const free = type === 'input_request' || (bailout && type !== 'confirm_request');
  return html`<div class="ask" ref=${el} tabindex="-1" role="group" aria-label="The agent has a question" data-mux="ask" onKeyDown=${key}><${Question} ev=${prompt ? it.ev : { prompt: 'The agent needs an answer.' }}/>
    ${opts.length > 0 && html`<div class="opts">${opts.map((o, i) => html`<button type="button" key=${i} class="opt" aria-pressed=${multi ? picked.includes(i + 1) : undefined} disabled=${sent} onClick=${() => choose(i)}>${i < 9 && html`<kbd>${i + 1}</kbd>`}<span>${o}</span></button>`)}</div>`}
    <div class="row wrap">${multi && html`<button type="button" class="btn main" disabled=${sent} onClick=${submitMulti}>Send ${picked.length} selected</button>`}
      ${free && html`<form class="row grow" onSubmit=${(e: any) => { e.preventDefault(); custom(); }}>
        ${delimiter ? html`<textarea class="field" rows="3" aria-label="Your answer" value=${text} onInput=${(e: any) => setText(e.target.value)}></textarea>`
          : html`<input class="field" type=${secret ? 'password' : 'text'} autocomplete="off" aria-label="Your answer" placeholder=${type === 'input_request' ? it.ev.default || 'Your answer' : 'Or write your own answer'} value=${text} onInput=${(e: any) => setText(e.target.value)}/>`}
        <button class="btn" disabled=${sent}>Send</button></form>`}
      ${bailout && html`<button type="button" class="btn quiet" disabled=${sent} onClick=${() => reply('cancel')}>Cancel</button>`}</div>
    <p class="keys">${opts.length > 0 && html`<span><kbd>1</kbd>–<kbd>${Math.min(9, opts.length)}</kbd> ${multi ? 'toggle' : 'pick'}</span>`}${multi && html`<span><kbd>Enter</kbd> send</span>`}${bailout && html`<span><kbd>Esc</kbd> cancel</span>`}</p></div>`;
});

const inSession = (s?: Session) => !!s && !!s.mode.value;
const UserMessage = register('message.user', function StockUser({ it, session }: { it: Item; session?: Session }) {
  const files = [...String(it.text).matchAll(/\[file:\s*(.+?)\]/g)].map((m) => m[1]);
  const text = String(it.text).replace(/\[file:\s*.+?\]\n?/g, '').trim();
  const lines = text.split('\n').length, long = text.length > 900 || lines > 14;
  const chips = opt('fileChips', true), paragraphs = text.split(/\n(?:[ \t]*\n)+/).map((t, i) => html`<p key=${i}>${pathText(t)}</p>`);
  return html`<div class=${'user' + (it.undone ? ' undone' : '')} data-mux="msg-user">
    ${chips && files.length > 0 && html`<${Sent} text=${String(it.text)}>${() => null}<//>`}
    ${!chips && files.length > 0 && html`<p class="attached">${files.map((f) => html`<span key=${f} title=${f}><${Icon} name="file" size=${12}/>${f.split(/[\\/]/).pop()}</span>`)}</p>`}
    <div class="said"><div class="meta">${it.at > 0 && opt('showTimestamps', true) && html`<time>${time(it.at)}</time>`}
      <span class="acts"><${CopyButton} text=${text} label="Copy message" what="Message copied."/>
      ${session && html`<button type="button" class="act" title="Put into the message box" aria-label="Put into the message box" onClick=${() => { session.draft.value = text; focusComposer(); }}><${Icon} name="edit" size=${14}/></button>`}</span></div>
    ${text && html`<div class="bubble">${long ? html`<${Clamp} lines=${10} fold=${true} more=${lines > 10 ? `Show all ${lines} lines` : 'Show all'}>${paragraphs}<//>` : paragraphs}</div>`}
      ${(it.steer || it.undone) && html`<p class="how">${[it.steer && 'sent while the agent worked', it.undone && 'undone'].filter(Boolean).join(' · ')}</p>`}</div></div>`;
});
export const focusComposer = () => requestAnimationFrame(() => (document.querySelector('[data-mux=composer-input]') as HTMLElement | null)?.focus());

const AgentMessage = register('message.agent', function StockAgent({ it, session, newest, fold }: { it: Item; session?: Session; newest?: boolean; fold?: boolean }) {
  const done = it.done.value, text: string = it.text.value;
  const body = html`<${Markdown} text=${text} chips=${done && opt('fileChips', true)}/>`;
  return html`<div class=${'agent' + (done ? '' : ' streaming') + (it.undone ? ' undone' : '')} data-mux="msg-agent">
    <${Clamp} lines=${previewLines()} fold=${!!fold} off=${!(done && folds() && over(text.length))} more=${`Show the whole reply (${text.split('\n').length} lines)`}>${body}<//>
    ${done && opt('fileChips', true) && html`<${Thumbs} text=${text}/>`}
    ${done && text && html`<div class=${'meta' + (newest ? ' on' : '')}><span class="acts"><${CopyButton} text=${text} label="Copy reply" what="Reply copied."/>
      ${newest && inSession(session) && !session!.working.value && html`<button type="button" class="act" title="Retry: send your last message again" aria-label="Retry" onClick=${() => run(session!, '/retry')}><${Icon} name="refresh" size=${14}/></button>
        <button type="button" class="act" title="Undo this exchange" aria-label="Undo" onClick=${() => run(session!, '/undo')}><${Icon} name="undo" size=${14}/></button>`}</span></div>`}</div>`;
});

// ---- cards
function TurnEnd({ it, latest }: { it: any; latest: boolean }) {
  it.v.value;
  const tokens = opt('showTokens', true) && !opt('hideAllPills', false) && it.tokens > 0;
  const banner = latest && it.path && opt('showSavedBanner', false) && !opt('hideAllPills', false);
  if (!tokens && !banner && !(it.ms >= 1000)) return null;
  const mode = opt('pathMode', 'full'), path: string = it.path;
  const shown = mode === 'compact' ? path.split(/[\\/]/).slice(-3).join('/') : mode === 'redacted' ? path.replace(/^([A-Za-z]:\\Users\\|\/(?:home|Users)\/)[^\\/]+/, '$1••••') : path;
  return html`<p class="turn-end">${[it.ms >= 1000 && 'Worked ' + secs(it.ms), tokens && amount(it.tokens) + ' tokens in context', tokens && it.cached > 0 && amount(it.cached) + ' cached'].filter(Boolean).join(' · ')}
    ${banner && html`<span class="saved">Session saved <code title=${mode === 'full' ? path : undefined}><bdi dir="ltr">${shown}</bdi></code><${CopyButton} text=${path} label="Copy the session folder" what="Path copied."/></span>`}</p>`;
}
function Compaction({ it }: { it: any }) {
  it.v.value;
  return html`<div class=${'compaction ' + it.state} role="status">${it.state === 'running' ? html`<span class="mark run"></span> Compacting the conversation…`
    : html`<${Icon} name=${it.state === 'done' ? 'check' : 'alert'} size=${14}/> ${it.state === 'done' ? 'Context compacted' : 'Compaction ended without a result'}${it.from > 0 && html`<small>${amount(it.from)} → ${amount(it.to)} tokens</small>`}`}</div>`;
}
function Done({ it }: { it: any }) {
  return html`<div class="done-card"><h3><${Icon} name="check" size=${14}/> ${it.agent} completed</h3>
    <${Clamp} lines=${previewLines(2, 3)} fold=${folds() && over(it.summary.length)} more="Show the summary"><${Markdown} text=${it.summary}/><//></div>`;
}
function SubAgent({ row, shut }: { row: SubRow; shut: boolean }) {
  row.v.value;      // the row object stays the same, so this is what draws it again
  const [open, set] = useState(false), preview = row.parts.length ? row.parts[row.parts.length - 1] : null;
  const last = !preview ? row.summary || row.task : preview.kind === 'text' ? preview.buf.slice(-160) : labelOf(preview.tool);
  return html`<div class=${'sub' + (open ? ' open' : '')}><button type="button" class="tool-row" aria-expanded=${open} onClick=${(e: any) => { anchor(e.currentTarget); set(!open); }}>
      <${Icon} name="chevron" size=${12}/><span class=${'mark ' + (row.state === 'done' ? (row.how === 'off' ? '' : row.how) : 'run')}></span><b>${row.agent}</b><span class="label">${row.label}</span><span class="target">${open ? '' : String(last).replace(/[#>*_`-]/g, ' ').replace(/\s+/g, ' ')}</span></button>
    <div class="fold" data-open=${open}><div inert=${!open || shut}>${open && html`<div class="sub-body">
      ${row.summary && html`<div class="sub-summary"><h4>Completion summary</h4><${Markdown} text=${row.summary}/></div>`}
      ${row.task && html`<div><h4>Task</h4><${Clamp} lines=${3} fold=${over(row.task.length)}><p>${row.task}</p><//></div>`}
      ${row.parts.map((p: any, i: number) => (p.kind === 'text' ? html`<${Markdown} key=${'t' + i} text=${p.buf}/>` : html`<${ToolCard} key=${p.key} tool=${p.tool} args=${p.args} result=${p.result.value} sub=""/>`))}</div>`}</div></div></div>`;
}
function Roster({ it }: { it: any }) {
  it.v.value;
  const [pick, set] = useState<boolean | null>(null), open = pick ?? !opt('rosterCollapsed', false);
  const rows: SubRow[] = it.rows, running = rows.filter((r) => r.state !== 'done').length, done = rows.length - running, bad = rows.filter((r) => r.how === 'bad').length;
  return html`<div class=${'roster' + (open ? ' open' : '')} data-mux="sub-agents"><button type="button" class="tool-row" aria-expanded=${open} onClick=${(e: any) => { anchor(e.currentTarget); set(!open); }}>
      <${Icon} name="chevron" size=${12}/><b>Sub-agents</b><span class="count">${rows.length}</span><span class="target"></span><small>${[running && running + ' running', done && (running ? done - bad && done - bad + ' done' : !bad && 'all done'), bad && bad + ' failed', !running && bad && done - bad && done - bad + ' done'].filter(Boolean).join(' · ')}</small></button>
    <div class="fold" data-open=${open}><div inert=${!open}>${rows.map((r) => html`<${SubAgent} key=${r.key} row=${r} shut=${!open}/>`)}</div></div></div>`;
}
function Hint({ it, session }: { it: any; session?: Session }) {
  const [gone, set] = useState(false);
  if (gone || !session) return null;
  const on = (cmd: string) => { set(true); run(session, cmd); };
  return html`<p class="cap-hint"><span><b>${it.agent}</b> can delegate to sub-agents. Delegation is off.</span>
    <button type="button" class="btn" onClick=${() => on('/sub')}>Turn on</button><button type="button" class="btn" onClick=${() => on('/psub')}>In parallel</button>
    <button type="button" class="btn quiet" onClick=${() => set(true)}>Dismiss</button><button type="button" class="link" onClick=${() => { setPref('hideCapabilityHints', true); set(true); }}>Never show</button></p>`;
}

/** What the settings leave on screen. Errors and the answer to a command the user sent always show. */
function visible(it: any): boolean {
  const quiet = () => opt('hideAllPills', false);
  switch (it.kind) {
    // The question card says it all; only a failed ask is worth a row. A saved session has no card, so it keeps the row.
    case 'tool': return !opt('hideToolCalls', false) && !(it.tool === 'ask_user' && it.at !== undefined && !it.result.value?.error);
    case 'reasoning': return opt('showReasoning', 'show') !== 'hide';
    case 'roster': return !opt('hideSubRoster', false) && !quiet();
    case 'hint': return !opt('hideCapabilityHints', false) && !quiet();
    case 'done': return !opt('hideTaskCompletePills', false) && !quiet();
    case 'compact': return it.state === 'running' || !quiet();
    case 'note': {
      if (it.level === 'error') return true;
      if (it.cat === 'compact') return !opt('hideCompactingPills', true) && !quiet();
      if (it.reply || !it.cat) return true;
      if (quiet()) return false;
      if (it.cat === 'important' || it.cat === 'stopped') return true;
      if (it.cat === 'warn' || it.cat === 'debug') return opt('showDebugLines', false);
      if (it.cat === 'task') return !opt('hideTaskStatusPills', false) && !opt('hideStatusUpdates', true);
      return !opt('hideStatusUpdates', true);
    }
  }
  return true;
}
/** The visible items, with tool calls that follow each other gathered into one group. */
function arrange(items: any[]): any[] {
  const out: any[] = [], list = items.filter(visible), grouping = opt('toolGrouping', true);
  for (let i = 0; i < list.length; i++) {
    const it = list[i];
    let j = i + 1;
    // Lines that are not drawn must not split a burst of calls.
    if (grouping && it.kind === 'tool') while (j < list.length && (list[j].kind === 'tool' && list[j].agent === it.agent || list[j].kind === 'turnend' && list[j + 1]?.kind === 'tool')) j++;
    const calls = list.slice(i, j).filter((x) => x.kind === 'tool');
    if (calls.length > 1) { out.push({ kind: 'group', key: it.key, fresh: it.fresh, run: calls }); i = j - 1; } else out.push(it);
  }
  return out;
}

function View({ it, session, ctx }: { it: any; session?: Session; ctx?: { newest: number; asked: number; ended: number } }) {
  switch (it.kind) {
    case 'user': return html`<${UserMessage} it=${it} session=${session}/>`;
    case 'turn': return html`<div class="dateline"><b>${opt('showAgentBadge', true) ? it.agent : 'Reply'}</b>${opt('showTimestamps', true) && html`<time>${time(it.at)}</time>`}</div>`;
    // Replies of earlier exchanges start folded; what answers the latest message stays open.
    case 'text': return html`<${AgentMessage} it=${it} session=${session} newest=${it.key === ctx?.newest} fold=${!!ctx && it.key < ctx.asked}/>`;
    case 'reasoning': return html`<${Reasoning} it=${it}/>`;
    case 'tool': return html`<${Single} it=${it}/>`;
    case 'group': return html`<${Group} run=${it.run}/>`;
    case 'ask': return html`<${Ask} it=${it} session=${session}/>`;
    case 'note': return it.level === 'error' ? html`<div class="note error" role="alert"><${Icon} name="alert" size=${14}/><span>${pathText(it.text)}</span><${CopyButton} text=${it.text} label="Copy error"/></div>` : html`<p class=${'note ' + it.level + (it.reply ? ' reply' : '')}>${pathText(it.text)}</p>`;
    case 'divider': return html`<p class="divider"><span>${it.text}</span></p>`;
    case 'command': return html`<p class="command">${it.text}</p>`;
    case 'turnend': return html`<${TurnEnd} it=${it} latest=${it.key === ctx?.ended}/>`;
    case 'compact': return html`<${Compaction} it=${it}/>`;
    case 'done': return html`<${Done} it=${it}/>`;
    case 'roster': return html`<${Roster} it=${it}/>`;
    case 'hint': return html`<${Hint} it=${it} session=${session}/>`;
    case 'cleared': return html`<p class="cleared"><span>${it.why}</span>${it.stash.length > 0 && session && html`<button type="button" class="btn" onClick=${() => session.restore(it)}><${Icon} name="undo" size=${14}/> Undo</button>`}<kbd>Ctrl L</kbd></p>`;
    case 'out': return html`<div class="out-card">${it.title && html`<h3>${it.title}</h3>`}<${CopyButton} text=${it.text}/><${Clamp} lines=${18} fold=${folds() && it.text.split('\n').length > 24} more="Show all"><pre>${it.text}</pre><//></div>`;
    case 'listing': return html`<div class="out-card listing"><h3>${it.title}</h3>${it.note && html`<p class="muted">${it.note}</p>`}<${CopyButton} text=${it.text}/>
      <${Clamp} lines=${18} fold=${folds() && it.text.split('\n').length > 24} more="Show all">${it.groups.map((g: any) => html`<section>${g.title && html`<h4>${g.title}</h4>`}
        ${g.rows.length > 0 && html`<dl>${g.rows.map(([k, v]: [string, string]) => html`<dt>${k}</dt><dd>${v}</dd>`)}</dl>`}${g.pre.length > 0 && html`<pre>${g.pre.join('\n')}</pre>`}</section>`)}<//></div>`;
    case 'table': return html`<div class="prose"><div class="table-wrap"><table><thead><tr>${it.columns.map((c: any) => html`<th>${String(c)}</th>`)}</tr></thead><tbody>${it.rows.map((r: any) => html`<tr>${(Array.isArray(r) ? r : Object.values(r)).map((c: any) => html`<td>${String(c)}</td>`)}</tr>`)}</tbody></table></div></div>`;
    case 'history': {
      const parts = it.parts.value;
      if (!parts) return html`<p class="note info">Loading the saved conversation…</p>`;
      return html`<div><${Past} parts=${parts} asked=${Infinity}/><p class="divider"><span>Resumed here</span></p></div>`;
    }
  }
  return null;
}
/** The words of an item, for the case that it cannot be drawn. */
const words = (it: any) => () => String(it.text?.value ?? it.text ?? it.summary ?? it.ev?.prompt ?? it.tool ?? 'This part could not be drawn.');
const Row = ({ it, session, ctx }: any) => html`<div class=${'item' + (it.fresh ? ' fresh' : '')}><${Safe} raw=${words(it)}><${View} it=${it} session=${session} ctx=${ctx}/><//></div>`;

const STARTERS = [['What is in this workspace?', 'The agent reads the folder and tells you'],
  ['Write a small script, run it, and show me the output', 'Tool calls, a file, a result'], ['Summarize every file here in one table', 'Reading, then a formatted answer']];
function Welcome({ session }: { session: Session }) {
  const last = sessions.value[0], tip = health.value.tip?.text;
  return html`<div class="welcome" data-mux="splash"><h1 data-mux="splash-title">What are we working on?</h1>
    <p>${session.mode.value ? 'This session is ready.' : 'Type a message to start a session with the lead agent. Mode, agent and model are in the message box.'}</p>
    <${Offer}/><div class="starters">${STARTERS.map(([t, s]) => html`<button type="button" key=${t} onClick=${() => { session.draft.value = t; void submit(session); }}><b>${t}</b><small>${s}</small></button>`)}</div>
    <div class="row wrap">${!session.mode.value && html`<button type="button" class="btn" onClick=${() => run(session, '/agent')}>New session</button>`}
      ${last && html`<button type="button" class="btn" onClick=${() => resume(last.name)}>Resume last</button>`}</div>
    ${tip && html`<p class="tip">${tip}</p>`}
    <p class="keys"><span><kbd>/</kbd> commands</span><span><kbd>@</kbd> files</span><span><kbd>↑</kbd> history</span><span><kbd>Esc</kbd> stop</span><span><kbd>Ctrl L</kbd> clear the screen</span></p></div>`;
}

/** A saved conversation: the end first, earlier parts on request. What is being read stays in place. */
function Past({ parts, asked }: { parts: any[]; asked: number }) {
  const [shown, setShown] = useState(200), top = useRef<any>(null), held = useRef<any>(null), from = Math.max(0, parts.length - shown);
  useLayoutEffect(() => { const h = held.current; if (!h) return; held.current = null;
    const box = h.el.closest('.transcript'); let n = 0;
    const fix = () => { box.scrollTop += h.el.getBoundingClientRect().top - h.y; if (++n < 6) requestAnimationFrame(fix); }; fix(); }, [shown]);
  const more = () => { const el = top.current.querySelector('.item'); held.current = { el, y: el.getBoundingClientRect().top }; setShown(shown + 200); };
  return html`<div ref=${top}>${from > 0 && html`<button type="button" class="btn quiet" onClick=${more}>Show ${Math.min(200, from)} earlier items</button>`}
    ${arrange(parts.slice(from)).map((p: any) => html`<div class="item" key=${p.key}><${Safe} raw=${words(p)}><${View} it=${p} ctx=${{ newest: 0, asked, ended: 0 }}/><//></div>`)}</div>`;
}

function Saved() {
  const v = viewing.value!;
  // Esc leaves the saved session, like Back. A menu, dialog or field with text takes it first.
  useEffect(() => {
    const esc = (e: KeyboardEvent) => {
      const at = e.target as any;
      if (e.key !== 'Escape' || e.defaultPrevented || (at?.matches?.('input, textarea') && at.value) || document.querySelector(':popover-open, dialog[open], .rowmenu')) return;
      e.preventDefault(); e.stopPropagation();
      viewing.value = null;
    };
    addEventListener('keydown', esc, true);
    return () => removeEventListener('keydown', esc, true);
  }, []);
  return html`<div class="chat"><div class="thead saved"><span class="nm">${v.title}</span><small>Saved session</small><span class="grow"></span>
      <button class="btn main" onClick=${() => { viewing.value = null; void resume(v.name); }}>Resume here</button>
      ${threads.value.length < maxThreads.value && html`<button class="btn" onClick=${() => { viewing.value = null; void resume(v.name, true); }}>In a new thread</button>`}
      <${CopyButton} text=${v.name} label="Copy session ID" what="Session ID copied."/>
      <button class="btn quiet" onClick=${() => { viewing.value = null; }}>Back</button></div>
    <div class="transcript" role="log"><div class="column">${!v.parts ? html`<p class="note info">Loading…</p>` : html`<${Past} parts=${v.parts} asked=${0}/>`}</div></div></div>`;
}

const PAGE = 150;
const scrolls = new Map<string, number>();
function Transcript() {
  const session = cur();
  const box = useRef<any>(null), col = useRef<any>(null), stick = useRef(!scrolls.has(session.id)), last = useRef(0), [away, setAway] = useState(!stick.current), [shown, setShown] = useState(PAGE), held = useRef<any>(null);
  // Earlier items are added above: what was being read stays where it is.
  useLayoutEffect(() => { const h = held.current; if (!h) return; held.current = null;
    // Rows above get their real height only when drawn, so the correction runs for a few frames.
    let n = 0; const fix = () => { if (!box.current) return; box.current.scrollTop += h.el.getBoundingClientRect().top - h.y; if (++n < 6) requestAnimationFrame(fix); }; fix(); }, [shown]);
  useLayoutEffect(() => {
    const b = box.current, ro = new ResizeObserver(() => { if (stick.current) b.scrollTop = b.scrollHeight; });
    ro.observe(col.current); ro.observe(b);
    // Something was opened or folded by hand, or the wheel went up: stop following.
    const hold = () => { stick.current = false; };
    const wheel = (e: WheelEvent) => { if (e.deltaY < 0 && b.scrollHeight > b.clientHeight) hold(); };
    b.addEventListener('mux:hold', hold);
    b.addEventListener('wheel', wheel, { passive: true });
    if (!stick.current) b.scrollTop = scrolls.get(session.id)!;
    return () => { ro.disconnect(); b.removeEventListener('mux:hold', hold); b.removeEventListener('wheel', wheel); if (stick.current) scrolls.delete(session.id); else scrolls.set(session.id, last.current); };
  }, []);
  const scroll = () => {
    const b = box.current;
    if (!b) return; // a scroll event can arrive after the conversation was taken off the page
    const gap = b.scrollHeight - b.scrollTop - b.clientHeight;
    if (b.scrollTop < last.current - 2 && gap > 2) stick.current = false; else if (gap < 48) stick.current = true;
    last.current = b.scrollTop;
    setAway(gap >= 48);
  };
  const items = session.items.value, n = items.length;
  let asked = 0, newest = 0, ended = 0, lastUser = 0;
  for (let i = n - 1; i >= 0 && !(asked && newest && ended); i--) {
    const it = items[i];
    if (it.kind === 'user') { if (!asked && !it.steer) asked = it.key; if (!lastUser) lastUser = it.key; }
    else if (it.kind === 'text' && !newest && !asked) newest = it.key;
    else if (it.kind === 'turnend' && !ended) ended = it.key;
  }
  // Sending a message goes to the end again.
  const seen = useRef(lastUser);
  useLayoutEffect(() => { if (lastUser > seen.current) { stick.current = true; box.current.scrollTop = box.current.scrollHeight; setAway(false); } seen.current = lastUser; }, [lastUser]);
  // The engine's start-up notices are not a conversation: until one starts, show the welcome.
  const fresh = !items.some((i) => !['note', 'hint', 'turnend'].includes(i.kind) || i.level === 'error');
  const from = Math.max(0, n - shown), ctx = { newest, asked, ended };
  return html`<div class="transcript" ref=${box} onScroll=${scroll} role="log" aria-label="Conversation" data-mux="transcript"><div class="column" ref=${col}>
      ${fresh && html`<${Welcome} session=${session}/>`}
      ${from > 0 && html`<button type="button" class="btn quiet" onClick=${() => { const el = col.current.querySelector('.item'); held.current = { el, y: el.getBoundingClientRect().top }; stick.current = false; setShown(shown + PAGE); }}>Show ${Math.min(PAGE, from)} earlier items</button>`}
      ${arrange(items.slice(from)).filter((i) => !fresh || i.kind === 'note' || i.kind === 'hint').map((it) => html`<${Row} key=${it.key} it=${it} session=${session} ctx=${ctx}/>`)}
      <${Status} session=${session}/>
    </div></div>
    ${away && html`<div class="latest-at"><button type="button" class="btn latest" onClick=${() => { stick.current = true; box.current.scrollTo({ top: box.current.scrollHeight }); setAway(false); }}><${Icon} name="down" size=${14}/> Jump to latest</button></div>`}`;
}
/** When the words of a thread began, so that they go on where they were after a look at another thread. */
const began = new WeakMap<Session, number>();
/** The words the terminal shows while the agent thinks or writes, one after the other. A screen reader hears one word once. */
function Words({ session }: { session: Session }) {
  const { words, intervalMs, suffix } = thinking.value, [, tick] = useState(0), plain = session.status.value || 'Working';
  if (!began.has(session)) began.set(session, Date.now());
  const ran = Date.now() - began.get(session)!, n = Math.floor(ran / intervalMs);
  useEffect(() => { if (!words.length) return; const t = setTimeout(() => tick((x) => x + 1), intervalMs - (ran % intervalMs) + 5); return () => clearTimeout(t); });
  if (!words.length) return plain;
  return html`<span class="sr">Working</span><span class="word" aria-hidden="true" key=${n}>${words[n % words.length] + suffix}</span>`;
}
/** The line under the last item while the agent works. It has its own part so that each change redraws only it. */
function Status({ session }: { session: Session }) {
  if (!session.working.value) began.delete(session);
  if (session.compacting.value || session.conn.value !== 'open') return null;
  const busy = session.subs.value.filter((s) => !s.done).length;
  // They work on in the background while the agent waits for the next message.
  if (!session.working.value) return busy ? html`<p class="status" role="status"><span class="mark run"></span>${busy === 1 ? '1 sub-agent is' : busy + ' sub-agents are'} at work</p>` : null;
  return html`<p class="status" role="status"><span class="mark run"></span>${/^(thinking|writing|working)?$/i.test(session.status.value) ? html`<${Words} session=${session}/>` : session.status.value}</p>`;
}
const Body = register('transcript', Transcript);

export function Chat() {
  if (viewing.value) return html`<${Saved}/>`;
  const session = cur();
  return html`<div class="chat" key=${session.id}><${Body} key=${session.id}/><div class="above">${!session.id && remote.value && session.conn.value !== 'open' && html`<div class="turn-on" data-mux="remote-off"><span class="grow"><b>${remote.value.label}</b> does not let this page in, or is not running.</span>
      <button class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'graph' }))}>Sign in under Graph</button><button class="btn quiet" onClick=${() => { setRemote(null); session.connect(); }}>Back to this server</button></div>`}<${Above}/></div><${Composer} session=${session}/></div>`;
}
