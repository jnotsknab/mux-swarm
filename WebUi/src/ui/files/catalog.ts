// The Skills and Tools catalogs, and Tool Output: every tool result of the conversation, newest first.
import { html, signal, useEffect, useState } from 'mux';
import { Icon } from '../icons.js';
import { api } from '../../api.js';
import { cur } from '../../app.js';
import { pref } from '../../prefs.js';
import { info } from '../tools.js';

function Catalog({ kind }: { kind: 'tools' | 'skills' }) {
  const [d, set] = useState<any>(null), [q, setQ] = useState(''), [again, setAgain] = useState(0), id = cur().id;
  useEffect(() => { set(null); api('/api/' + kind, {}, id).then(set, (e) => set({ error: e.message })); }, [kind, id, again]);
  const all: any[] = d?.items || [], needle = q.trim().toLowerCase();
  const hits = all.filter((t) => (t.name + ' ' + (t.description || '')).toLowerCase().includes(needle));
  const groups = new Map<string, any[]>();
  for (const t of hits) { const g = kind === 'tools' ? t.server || 'Other' : ''; if (!groups.has(g)) groups.set(g, []); groups.get(g)!.push(t); }
  return html`<div class="cat" data-mux=${kind}><div class="fb-head"><input class="field" type="search" aria-label=${'Filter ' + kind} placeholder=${'Filter ' + kind} value=${q} onInput=${(e: any) => setQ(e.target.value)}
      onKeyDown=${(e: any) => { if (e.key === 'Escape' && q) { e.preventDefault(); e.stopPropagation(); setQ(''); } }}/>
    <small class="cat-n">${needle ? `${hits.length} of ${all.length}` : all.length}</small><button class="ib" title="Reload" aria-label="Reload" onClick=${() => setAgain(again + 1)}><${Icon} name="refresh"/></button></div>
    <div class="cat-body">${d === null ? html`<p class="muted pad">Loading…</p>` : d.error ? html`<p class="pad note error">Could not load ${kind}: ${d.error}</p>` : !all.length ? html`<p class="muted pad">No ${kind} available.</p>`
      : !hits.length ? html`<p class="muted pad">Nothing matches "${q}".</p>`
      : [...groups].map(([g, list]) => html`<section key=${g}>${g && html`<h3 class="cat-group">${g} <small>${list.length}</small></h3>`}
        <ul class="catalog">${list.map((t) => html`<li key=${t.name}><b>${t.name}</b><small>${t.kind === 'native' ? 'built-in' : ''}</small><p title=${t.description}>${t.description}</p></li>`)}</ul></section>`)}</div></div>`;
}
export const Tools = () => html`<${Catalog} kind="tools"/>`;
export const Skills = () => html`<${Catalog} kind="skills"/>`;

// ---- tool output
const cleared = signal<Record<string, number>>({});   // this page load only, like the rows
const flips = signal<Record<string, boolean>>({});

/** Results often come wrapped in JSON; show the text inside. */
function unwrap(text: string): string {
  if (!/^\s*[{[]/.test(text)) return text;
  try {
    const p = JSON.parse(text);
    if (Array.isArray(p?.content)) { const t = p.content.filter((c: any) => c.type === 'text').map((c: any) => c.text); if (t.length) return t.join('\n'); }
    if (typeof p?.content === 'string') return p.content;
    if (typeof p?.result === 'string') return p.result;
  } catch { /* not JSON */ }
  return text;
}
function classify(text: string) {
  if (/^\s*[{[]/.test(text)) { try { return { kind: 'JSON', body: JSON.stringify(JSON.parse(text), null, 2) }; } catch { /* plain text */ } }
  const lines = text.split('\n');
  const diff = lines.some((l) => l.startsWith('@@ ')) || (lines.some((l) => l.startsWith('--- ')) && lines.some((l) => l.startsWith('+++ ')));
  const shell = !diff && lines.some((l) => /^(Status: |Job ID: |Command: |--- STDOUT ---|--- STDERR ---)/.test(l));
  return { kind: diff ? 'DIFF' : shell ? 'SHELL' : 'TEXT', body: text };
}
const TOKEN = /("(?:\\.|[^"\\])*"(\s*:)?|\b(?:true|false|null)\b|-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)/g;
/** A line of JSON with its keys, strings, numbers and words coloured. */
function colour(line: string) {
  return line.split(TOKEN).map((part, i) => (i % 3 === 0 ? part : i % 3 === 1
    ? html`<i class=${part.startsWith('"') ? (part.endsWith(':') ? 'j-key' : 'j-str') : 'j-num'}>${part}</i>` : null));
}
function diffFile(lines: string[]) {
  for (const mark of [/^\+\+\+\s+(.+)$/, /^---\s+(.+)$/]) for (const l of lines) {
    const v = (mark.exec(l)?.[1] || '').split('\t')[0].trim().replace(/^[ab]\//, '');
    if (v && v !== '/dev/null' && !/^(STDOUT|STDERR)\s*---$/.test(v)) return v;
  }
  return '';
}

function Card({ it, id }: { it: any; id: string }) {
  const r = it.result.value;
  const failed = info(it.tool, it.args, r).bad, text = unwrap(r.text), { kind, body } = classify(text), shown = body.length > 40000 ? body.slice(0, 40000) + `\n... ${body.length - 40000} more characters` : body;
  const lines = shown.split('\n');
  const threshold = Number(pref('collapseThreshold')) || 200;
  const open = flips.value[id] ?? !(pref('collapseCardsByDefault') && text.length > threshold);
  const file = kind === 'DIFF' ? diffFile(lines) : '';
  const adds = kind === 'DIFF' ? lines.filter((l) => l.startsWith('+') && !l.startsWith('+++')).length : 0, dels = kind === 'DIFF' ? lines.filter((l) => l.startsWith('-') && !l.startsWith('---')).length : 0;
  const status = kind === 'SHELL' ? lines.find((l) => l.startsWith('Status: '))?.slice(8).trim().split(/\s/)[0] : '';
  const cls = (l: string) => (kind === 'DIFF' ? (l.startsWith('+++') || l.startsWith('---') ? 'hunk' : l.startsWith('+') ? 'add' : l.startsWith('-') ? 'del' : l.startsWith('@@') ? 'hunk' : '')
    : /^--- (STDOUT|STDERR) ---/.test(l) || /^(Status: |Job ID: |Command: )/.test(l) ? 'hunk' : '');
  return html`<li class="o-card"><button class="o-head" aria-expanded=${open} onClick=${() => { flips.value = { ...flips.peek(), [id]: !open }; }}>
      <${Icon} name="chevron" size=${12}/><span class=${'o-tag ' + (failed ? 'bad' : 't-' + kind.toLowerCase())}>${failed ? 'FAILED' : kind}</span><b>${it.tool}</b>
      ${file && html`<span class="o-file" title=${file}>${file.split(/[\\/]/).pop()}</span>`}${kind === 'DIFF' && html`<span class="o-stat"><span class="add">+${adds}</span> <span class="del">−${dels}</span></span>`}
      ${status && html`<small>${status}</small>`}<span class="grow"></span><small>${it.at ? new Date(it.at).toLocaleTimeString() : ''}</small></button>
    ${open && html`<div class="o-body diff">${lines.slice(0, 1500).map((l) => html`<span class=${cls(l)}>${kind === 'JSON' ? colour(l) : l || ' '}</span>`)}</div>`}</li>`;
}

export function Output() {
  const s = cur(), after = cleared.value[s.id || 'main'] || 0;
  // Rows of a resumed conversation sit inside one item and number from 1 again.
  const items = s.items.value.flatMap((i: any) => (i.kind === 'history' ? (i.parts.value || []).map((p: any) => ({ p, at: i.key, id: i.key + '.' + p.key })) : [{ p: i, at: i.key, id: String(i.key) }]));
  const cards = items.filter(({ p, at }: any) => p.kind === 'tool' && at > after && p.result.value?.text?.trim()).reverse();
  // Results arrive as signal changes on rows that already exist: reading them above keeps the list live.
  const total = s.items.value.reduce((n: number, i: any) => Math.max(n, i.key), 0);
  return html`<div class="cat" data-mux="tool-output"><div class="fb-head"><b class="grow">Tool output</b><small class="cat-n">${cards.length} ${cards.length === 1 ? 'result' : 'results'}</small>
      <button class="btn quiet" disabled=${!cards.length} onClick=${() => { cleared.value = { ...cleared.peek(), [s.id || 'main']: total }; }}>Clear</button></div>
    <div class="cat-body">${cards.length ? html`<ul class="o-list">${cards.slice(0, 200).map(({ p, id }: any) => html`<${Card} key=${s.id + ':' + id} id=${s.id + ':' + id} it=${p}/>`)}</ul>`
      : html`<p class="muted pad">No output yet. Tool results, shell output and file diffs appear here.</p>`}</div></div>`;
}
