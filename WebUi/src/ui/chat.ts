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
import { cur, send, resume, threads, maxThreads } from '../app.js';

/** The saved session being read (from the sidebar), or null. */
export const viewing = signal<{ name: string; title: string; parts: any[] | null } | null>(null);

const secs = (ms: number | null) => (ms == null ? '' : ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1)} s`);
const Fold = ({ open, children }: any) => html`<div class="fold" data-open=${open}><div inert=${!open}>${children}</div></div>`;

const isDiff = (t: string) => /^@@ |\n@@ /.test(t) || /(^|\n)--- .*\n\+\+\+ /.test(t) || /(^|\n)\s*\d* ?[+-] .*\n\s*\d* ?[+-] /.test(t) && /(^|\n)(diff|Index:|Edited|Updated|Applied)/i.test(t);
const Diff = ({ text }: { text: string }) => html`<div class="diff">${text.trimEnd().split('\n').slice(0, 600).map((l) =>
  html`<span class=${/^\+(?!\+\+)/.test(l) ? 'add' : /^-(?!--)/.test(l) ? 'del' : l.startsWith('@@') ? 'hunk' : ''}>${l || ' '}</span>`)}</div>`;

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
  const diff = r && !r.error ? (isDiff(text) ? text : editDiff(tool, args)) : null;
  const hasCode = typeof args.code === 'string';
  return html`<div class=${'tool' + (sub ? ' sub' : '')} data-mux="tool"><button class="tool-row" aria-expanded=${open} title=${tool} onClick=${() => set(!open)}>
      <span class=${'mark ' + (!r ? 'run' : r.error ? 'bad' : 'ok')} role="img" aria-label=${!r ? 'running' : r.error ? 'failed' : 'done'}></span><b>${short(tool)}</b><span class="target">${targetOf(args)}</span>
      <small>${sub ? sub + ' · ' : ''}${!r ? 'running' : r.error ? 'failed' : secs(r.ms)}</small><${Icon} name="chevron" size=${14}/></button>
    ${diff && html`<${Diff} text=${diff}/>`}
    <${Fold} open=${open}>${open && Object.keys(args).length > 0 && html`<pre class="args">${hasCode ? args.code : JSON.stringify(args, null, 2)}</pre>`}
      ${open && r && html`<pre class=${'out' + (r.error ? ' bad' : '')}>${text.length > 20000 ? text.slice(0, 20000) + '\n... ' + (text.length - 20000) + ' more characters' : text}</pre>`}<//></div>`;
});

/** An extension's card for this tool if there is one; it receives the stock card and can put it anywhere. */
function ToolCard(props: any) {
  const e = toolCard(props.tool), Stock = (p: any) => html`<${Tool} ...${props} ...${p}/>`, stock = useRef<any>(Stock);
  return e ? html`<${Mount} entry=${e} props=${{ ...props, state: !props.result ? 'running' : props.result.error ? 'failed' : 'done', Stock: stock.current }} fallback=${html`<${Tool} ...${props}/>`}/>` : html`<${Tool} ...${props}/>`;
}
const Reasoning = register('message.reasoning', function StockReasoning({ it }: { it: Item }) {
  const [pick, set] = useState<boolean | null>(null), done = it.done.value, open = pick ?? !done;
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
const AgentMessage = register('message.agent', ({ it }: { it: Item }) => html`<div class=${it.done.value ? '' : 'streaming'} data-mux="msg-agent"><${Markdown} text=${it.text.value} chips=${it.done.value && pref('fileChips')}/>${it.done.value && html`<${Thumbs} text=${it.text.value}/>`}</div>`);
const time = (d: Date) => d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });

function View({ it, session, lead }: { it: any; session?: Session; lead?: string }) {
  switch (it.kind) {
    case 'user': return html`<${UserMessage} it=${it}/>`;
    case 'turn': return html`<div class="dateline"><b>${it.agent}</b><time>${time(it.at)}</time></div>`;
    case 'text': return html`<${AgentMessage} it=${it}/>`;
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
      return html`<div>${parts.map((p: any) => html`<div class="item" key=${p.key}><${View} it=${p}/></div>`)}<p class="divider"><span>Resumed here</span></p></div>`;
    }
  }
  return null;
}
const Row = ({ it, session, lead }: any) => html`<div class=${'item' + (it.fresh ? ' fresh' : '')}><${View} it=${it} session=${session} lead=${lead}/></div>`;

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
    <div class="transcript" role="log"><div class="column">${!v.parts ? html`<p class="note info">Loading…</p>` : v.parts.map((p: any) => html`<div class="item" key=${p.key}><${View} it=${p}/></div>`)}</div></div></div>`;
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
  const fresh = !items.some((i) => i.kind !== 'note' || (i.level !== 'info' && i.level !== 'success'));
  const from = Math.max(0, n - shown), lead = session.info.value.agent || session.agent.value;
  return html`<div class="transcript" ref=${box} onScroll=${scroll} role="log" aria-label="Conversation" data-mux="transcript"><div class="column" ref=${col}>
      ${fresh && html`<${Welcome} session=${session}/>`}
      ${from > 0 && html`<button class="btn quiet" onClick=${() => { const el = col.current.querySelector('.item'); hold.current = { el, y: el.getBoundingClientRect().top }; stick.current = false; setShown(shown + PAGE); }}>Show ${Math.min(PAGE, from)} earlier items</button>`}
      ${!fresh && items.slice(from).map((it) => html`<${Row} key=${it.key} it=${it} session=${session} lead=${lead}/>`)}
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
