// Tool calls: one row per call with status and time, its arguments and result laid out, coloured diffs with
// counts, and groups of calls that follow each other.
import { html, useState } from 'mux';
import { Icon } from './icons.js';
import { register } from './parts.js';
import { Mount, toolCard } from './ext.js';
import { Clamp, CopyButton, anchor, folds, over, previewLines } from './fold.js';
import { labelOf, targetOf, opt } from '../session.js';

/** Of one result, at most this much is put on the page; Copy still takes all of it. */
export const CAP = 100_000;
const DIFF_LINES = 2000;

export const secs = (ms: number | null) => (ms == null || ms < 100 ? '' : ms < 10_000 ? `${(ms / 1000).toFixed(1)}s` : ms < 60_000 ? `${Math.round(ms / 1000)}s` : `${Math.floor(ms / 60_000)}m ${Math.round(ms / 1000) % 60}s`);
/** The server a tool comes from is in the row's tooltip: the name alone says what happened. */
export const short = (tool: string) => labelOf(tool).replace(/^[A-Z][A-Za-z0-9-]*_(?=[a-z])/, '').replace(/_/g, ' ');

const isDiff = (t: string) => /(^|\n)@@ /.test(t) || /(^|\n)--- (?!STD)\S.*\n\+\+\+ \S/.test(t);
/** What an edit changed, from the call's own arguments, when the result carries no diff. */
function editDiff(tool: string, a: any): string | null {
  if (!/edit|replace|patch/i.test(tool)) return null;
  const before = a.oldText ?? a.old_string ?? a.search, after = a.newText ?? a.new_string ?? a.replace;
  if (typeof before !== 'string' || typeof after !== 'string') return null;
  return [...before.split('\n').map((l) => '-' + l), ...after.split('\n').map((l) => '+' + l)].join('\n');
}
/** Tool servers wrap their answer in an envelope: take the text out of it. */
function unwrap(text: string): { text: string; json: boolean; failed?: boolean } {
  const c = text.trimStart()[0];
  if ((c !== '{' && c !== '[') || text.length > 8_000_000) return { text, json: false };
  try {
    const p = JSON.parse(text);
    if (p && Array.isArray(p.content)) {
      const parts = p.content.filter((x: any) => x.type === 'text').map((x: any) => x.text);
      if (parts.length) { const inner = unwrap(parts.join('\n')); return p.isError === true ? { ...inner, failed: true } : inner; }
    }
    if (p && typeof p.content === 'string') return unwrap(p.content);
    if (p && typeof p.result === 'string') return unwrap(p.result);
    return { text: text.length > CAP ? text : JSON.stringify(p, null, 2), json: true };
  } catch { return { text, json: false }; }
}

/** A tool can answer properly and still report that what it ran has failed: the status a command ended with, or an error
 *  in place of the result. Only the start counts, a file that is read may contain such words anywhere. */
export const reportsFailure = (text: string): boolean => {
  const head = text.slice(0, 600).split(/\n\s*\n|\n--- STD/)[0].trimStart();
  return /^(\[(ERROR|BLOCKED|SANDBOX ERROR)\]|Error:|Exception:|FAILED: |Traceback \()/i.test(head) || /^(Job ID: .*\n)?Status: (failed|error|dead)\b/.test(head) || /^(Process exited with |Exit )code:? *-?[1-9]/i.test(head);
};
export interface Info { full: string; shown: string; more: number; kind: 'diff' | 'shell' | 'json' | 'text'; diff: string; add: number; del: number; file: string; lines: number; stat: string; bad: boolean }
const cache = new WeakMap<object, Info>();
/** What a call shows, worked out once per result: a result of megabytes is not read on every redraw. */
export function info(tool: string, args: any, result: any): Info {
  const key = result || args;
  let out = cache.get(key);
  if (out) return out;
  const u: ReturnType<typeof unwrap> = result ? unwrap(String(result.text)) : { text: '', json: false };
  const full = u.text, shown = full.length > CAP ? full.slice(0, CAP) : full;
  const fromResult = !!result && !result.error && !u.json && isDiff(shown);
  const diff = fromResult ? shown : !result?.error ? editDiff(tool, args) || '' : '';
  let add = 0, del = 0, file = '';
  if (diff) {
    for (const l of diff.split('\n')) {
      if (/^\+(?!\+\+)/.test(l)) add++;
      else if (/^-(?!--)/.test(l)) del++;
      else if (!file && /^\+\+\+ /.test(l)) file = l.slice(4).split('\t')[0].replace(/^b\//, '');
    }
  }
  const tests = /Failed:\s*(\d+),\s*Passed:\s*(\d+)/i.exec(shown);
  out = {
    full, shown, more: full.length - shown.length,
    kind: fromResult ? 'diff' : u.json ? 'json' : /(^|\n)(Status: |Job ID: |--- STD(OUT|ERR) ---)/.test(shown) ? 'shell' : 'text',
    diff, add, del, file: file || String(args.path || args.file_path || ''), lines: full ? full.split('\n').length : 0,
    stat: tests ? (+tests[1] > 0 ? tests[1] + ' failed' : tests[2] + ' passed') : '', bad: !!result && (!!result.error || !!u.failed || (!!tests && +tests[1] > 0) || (!fromResult && reportsFailure(full))),
  };
  cache.set(key, out);
  return out;
}

const Counts = ({ add, del }: { add: number; del: number }) => (add || del) ? html`<span class="counts">${add > 0 && html`<b class="add">+${add}</b>`}${del > 0 && html`<b class="del">−${del}</b>`}</span>` : null;

export function Diff({ text }: { text: string }) {
  const lines = text.trimEnd().split('\n');
  return html`<div class="diff">${lines.slice(0, DIFF_LINES).map((l) => html`<span class=${/^\+(?!\+\+)/.test(l) ? 'add' : /^-(?!--)/.test(l) ? 'del' : l.startsWith('@@') ? 'hunk' : /^(\+\+\+|---) /.test(l) ? 'name' : ''}>${l || ' '}</span>`)}${lines.length > DIFF_LINES && html`<span class="hunk">… ${lines.length - DIFF_LINES} more lines are not drawn</span>`}</div>`;
}
const size = (n: number) => (n >= 1e6 ? (n / 1e6).toFixed(1) + ' MB' : n >= 1e3 ? Math.round(n / 1e3) + ' KB' : n + ' B');

function Args({ args }: { args: any }) {
  const entries = Object.entries(args || {});
  if (!entries.length) return null;
  return html`<dl class="kv">${entries.map(([k, v]) => {
    let t = typeof v === 'string' ? v : JSON.stringify(v, null, 2) ?? String(v);
    const block = t.includes('\n') || t.length > 90 || k === 'code' || k === 'command';
    const all = t;
    if (t.length > 20_000) t = t.slice(0, 20_000) + `\n… ${t.length - 20_000} more characters`;
    return html`<div class=${block ? 'block' : ''} key=${k}><dt>${k}</dt><dd>${block ? html`<pre>${t}</pre><${CopyButton} text=${all} label=${'Copy ' + k}/>` : html`<code>${t}</code>`}</dd></div>`;
  })}</dl>`;
}
function Output({ d, error }: { d: Info; error: boolean }) {
  if (!d.full) return html`<p class="muted">No output.</p>`;
  return html`<div class="result"><div class="code-head"><span>${error ? 'Error' : 'Result'} · ${d.lines} ${d.lines === 1 ? 'line' : 'lines'} · ${size(d.full.length)}</span><${CopyButton} text=${d.full} label="Copy result" what="Result copied."/></div>
    ${d.kind === 'diff' ? html`<${Diff} text=${d.diff}/>`
      : d.kind === 'shell' ? html`<pre class=${'out shell' + (error ? ' bad' : '')}>${d.shown.split('\n').map((l) => (/^--- STD(OUT|ERR) ---/.test(l) ? html`<b>${l.replace(/---/g, '').trim()}</b>` : /^(Status|Job ID|Command): /.test(l) ? html`<i>${l + '\n'}</i>` : l + '\n'))}</pre>`
      : html`<pre class=${'out' + (error ? ' bad' : '')}>${d.shown}</pre>`}
    ${d.more > 0 && html`<p class="truncated">Truncated: ${d.more.toLocaleString()} more characters are not shown. Copy takes all of it.</p>`}</div>`;
}

const Tool = register('tool.card', function StockTool({ tool, args, result, sub }: any) {
  const [open, set] = useState(false), [seen, setSeen] = useState(false), r = result;
  const d = info(tool, args, r);
  const toggle = (e: any) => { anchor(e.currentTarget); setSeen(true); set(!open); };
  return html`<div class=${'tool' + (open ? ' open' : '')} data-mux="tool"><button type="button" class="tool-row" aria-expanded=${open} title=${tool} onClick=${toggle}>
      <${Icon} name="chevron" size=${12}/><span class=${'mark ' + (!r ? 'run' : d.bad ? 'bad' : 'ok')} role="img" aria-label=${!r ? 'running' : d.bad ? 'failed' : 'done'}></span><b>${short(tool)}</b><span class="target">${targetOf(args)}</span>
      <${Counts} add=${d.add} del=${d.del}/><small class=${d.bad ? 'bad' : ''}>${[sub, !r ? 'running' : d.stat || (d.bad && 'failed'), r && secs(r.ms)].filter(Boolean).join(' · ')}</small></button>
    <div class="fold" data-open=${open}><div inert=${!open}>${(open || seen) && html`<div class="tool-body">
      <${Args} args=${d.diff && !d.kind.startsWith('diff') ? omit(args) : args}/>
      ${d.diff && d.kind !== 'diff' && html`<${Diff} text=${d.diff}/>`}
      ${r ? html`<${Output} d=${d} error=${d.bad}/>` : html`<p class="muted">Still running.</p>`}</div>`}</div></div></div>`;
});
/** The two sides of an edit are shown as the diff, not again as text. */
const omit = (a: any) => { const { oldText: _1, newText: _2, old_string: _3, new_string: _4, search: _5, replace: _6, ...rest } = a || {}; return rest; };

/** An extension's card for this tool if there is one; it receives the stock card and can put it anywhere. */
export function ToolCard(props: any) {
  const e = toolCard(props.tool);
  if (!e) return html`<${Tool} ...${props}/>`;
  const Stock = (p: any) => html`<${Tool} ...${props} ...${p}/>`;
  return html`<${Mount} entry=${e} props=${{ ...props, state: !props.result ? 'running' : info(props.tool, props.args, props.result).bad ? 'failed' : 'done', Stock }} fallback=${html`<${Tool} ...${props}/>`}/>`;
}

/** A call on its own: when it changed a file, the change is shown under its row. */
export function Single({ it, sub }: { it: any; sub?: string }) {
  const r = it.result.value, d = info(it.tool, it.args, r);
  return html`<${ToolCard} tool=${it.tool} args=${it.args} result=${r} sub=${sub || ''}/>
    ${d.diff && !toolCard(it.tool) && html`<div class="change">${d.file && html`<div class="code-head"><span title=${d.file}>${d.file.split(/[\\/]/).pop()}</span><${CopyButton} text=${d.diff} label="Copy diff"/></div>`}
      <${Clamp} lines=${previewLines(4, 6)} fold=${folds() && over(d.diff.length)} more=${`Show the whole change`}><${Diff} text=${d.diff}/><//></div>`}`;
}

/** Calls that follow each other, as one line with their count, state and time. */
export function Group({ run }: { run: any[] }) {
  const auto = !(opt('toolGroupAutoCollapse', true) && run.length >= opt('toolGroupCollapseAt', 1));
  const [pick, set] = useState<boolean | null>(null);
  const open = pick ?? auto, [seen, setSeen] = useState(open);
  if (open && !seen) setSeen(true);
  let failed = 0, running = 0, add = 0, del = 0, first = 0, last = 0;
  for (const it of run) {
    const r = it.result.value;
    const d = info(it.tool, it.args, r);
    if (!r) running++; else if (d.bad) failed++;
    add += d.add; del += d.del;
    if (it.at) { if (!first) first = it.at; if (r?.ms != null) last = Math.max(last, it.at + r.ms); }
  }
  const tail = run[run.length - 1];
  return html`<div class=${'tgroup' + (open ? ' open' : '')} data-mux="tool-group"><button type="button" class="tool-row" aria-expanded=${open} onClick=${(e: any) => { anchor(e.currentTarget); set(!open); }}>
      <${Icon} name="chevron" size=${12}/><span class=${'mark ' + (running ? 'run' : failed ? 'bad' : 'ok')} role="img" aria-label=${running ? 'running' : failed ? 'failed' : 'done'}></span><b>${run.length} tool calls</b><span class="target">${open ? '' : short(tail.tool) + ' ' + targetOf(tail.args)}</span>
      <${Counts} add=${add} del=${del}/><small class=${failed ? 'bad' : ''}>${[running && running + ' running', failed && failed + ' failed', !running && first && last && secs(last - first)].filter(Boolean).join(' · ')}</small></button>
    <div class="fold" data-open=${open}><div inert=${!open}>${seen && html`<div class="group-body">${run.map((i) => html`<${ToolCard} key=${i.key} tool=${i.tool} args=${i.args} result=${i.result.value} sub=""/>`)}</div>`}</div></div></div>`;
}
