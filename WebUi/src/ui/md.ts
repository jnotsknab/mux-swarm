// Markdown to elements. It never builds an HTML string, so model output cannot become markup.
import { html, Component } from 'mux';
import { Code } from './fold.js';
import { pathText, pathCode } from './files/chips.js';
import { Safe } from './parts.js';

// code, **bold** or __bold__, *italic* or _italic_ (not inside a word: file_names stay), links and bare addresses.
const INLINE = /(`[^`\n]+`)|(\*\*[^*\n]+\*\*|(?<!\w)__[^_\n]+__(?!\w))|(\*[^*\s][^*\n]*\*|(?<!\w)_[^_\s][^_\n]*_(?!\w))|(\[[^\]\n]+\]\((?:https?:|mailto:)[^)\s]+\))|(https?:\/\/[^\s<>"'`]*[^\s<>"'`.,;:!?)\]}])/g;
let chipping = false;   // true while a block of a finished reply is drawn: its paths become file chips
const words = (t: string): any => (chipping ? pathText(t) : t);
function inline(text: string): any[] {
  const out: any[] = [];
  let at = 0;
  for (const m of text.matchAll(INLINE)) {
    if (m.index > at) out.push(words(text.slice(at, m.index)));
    const t = m[0];
    if (m[1]) { const code = html`<code class=${t.length < 34 ? 'whole' : ''}>${t.slice(1, -1)}</code>`; out.push(chipping ? pathCode(t.slice(1, -1), code) : code); }
    else if (m[2]) out.push(html`<strong>${inline(t.slice(2, -2))}</strong>`);
    else if (m[3]) out.push(html`<em>${inline(t.slice(1, -1))}</em>`);
    else if (m[5]) out.push(html`<a href=${t} target="_blank" rel="noopener noreferrer">${t}</a>`);
    else { const c = t.indexOf(']('); out.push(html`<a href=${t.slice(c + 2, -1)} target="_blank" rel="noopener noreferrer">${t.slice(1, c)}</a>`); }
    at = m.index + t.length;
  }
  if (at < text.length) out.push(words(text.slice(at)));
  return out;
}

const LIST = /^\s*([-*]|\d+[.)])\s+/;
/** The opening line of a code block: its indent and its marks. */
const FENCE = /^(\s*)(`{3,}|~{3,})/;
const closes = (line: string, open: RegExpExecArray) => new RegExp(`^\\s{0,${open[1].length + 3}}${open[2]}`).test(line);
export function blocks(src: string) {
  const out: string[] = [];
  let cur: string[] = [], fence: RegExpExecArray | null = null;
  const flush = () => { if (cur.length) { out.push(cur.join('\n')); cur = []; } };
  // Any line end: a reply written with Windows line ends reads the same.
  for (const line of src.split(/\r\n?|\n/)) {
    if (fence) {
      cur.push(line);
      if (closes(line, fence)) { if (!LIST.test(cur[0])) flush(); fence = null; }
    } else if ((fence = FENCE.exec(line))) {
      // An indented code block under a list item stays part of the list, also after a blank line.
      if (fence[1] && !cur.length && out.length && LIST.test(out[out.length - 1].split('\n')[0])) cur.push(out.pop()!);
      if (!(fence[1] && cur.length && LIST.test(cur[0]))) flush();
      cur.push(line);
    } else if (!line.trim()) flush();
    else {
      // A list or heading may follow a line of text with no blank line between them.
      if (cur.length && (LIST.test(line) && !LIST.test(cur[0]) || /^#{1,6}\s/.test(line))) flush();
      cur.push(line);
    }
  }
  flush();
  return out;
}

/** The code block that starts at lines[at]: its element, and the line after it. */
function code(lines: string[], at: number, open: RegExpExecArray): [any, number] {
  const body: string[] = [];
  let i = at + 1;
  for (; i < lines.length && !closes(lines[i], open); i++) body.push(lines[i].replace(new RegExp(`^ {0,${open[1].length}}`), ''));
  return [html`<${Code} lang=${lines[at].slice(open[0].length).trim()} text=${body.join('\n')}/>`, i + 1];
}

interface Entry { depth: number; ordered: boolean; from: number; parts: any[] }
/** Items that are indented further belong to the item above them. */
function list(items: Entry[]): any {
  const out: { it: Entry; sub: Entry[] }[] = [];
  for (const it of items) { if (out.length && it.depth > out[0].it.depth) out[out.length - 1].sub.push(it); else out.push({ it, sub: [] }); }
  const L = items[0].ordered ? 'ol' : 'ul', from = items[0].ordered && items[0].from !== 1 ? items[0].from : undefined;
  return html`<${L} start=${from}>${out.map((o) => html`<li>${o.it.parts.map((p: any) => (typeof p === 'string' ? inline(p) : p))}${o.sub.length > 0 && list(o.sub)}</li>`)}</${L}>`;
}
function entries(lines: string[]): Entry[] {
  const items: Entry[] = [];
  for (let i = 0; i < lines.length;) {
    const open = FENCE.exec(lines[i]), m = /^(\s*)([-*]|\d+[.)])\s+([^]*)$/.exec(lines[i]), last = items[items.length - 1];
    if (open) { const [el, next] = code(lines, i, open); last.parts.push(el); i = next; continue; }
    if (m) items.push({ depth: m[1].replace(/\t/g, '  ').length, ordered: /\d/.test(m[2]), from: parseInt(m[2], 10), parts: [m[3]] });
    else if (lines[i].trim()) {
      const n = last.parts.length - 1;
      if (typeof last.parts[n] === 'string') last.parts[n] += ' ' + lines[i].trim(); else last.parts.push(lines[i].trim());
    }
    i++;
  }
  return items;
}
const cells = (l: string) => l.trim().replace(/^\||\|$/g, '').split('|').map((c: string) => c.trim());
function block(t: string): any {
  const lines = t.split('\n'), open = FENCE.exec(lines[0]);
  if (open) return code(lines, 0, open)[0];
  const head = /^(#{1,6})\s+(.*)$/.exec(lines[0]);
  if (head) {
    const rest = lines.slice(1).join('\n'), H = 'h' + Math.min(4, head[1].length + 1);
    return html`<${H}>${inline(head[2])}</${H}>${rest && block(rest)}`;
  }
  if (lines.length > 1 && lines[0].includes('|') && /^[\s|:-]+$/.test(lines[1])) {
    return html`<div class="table-wrap"><table><thead><tr>${cells(lines[0]).map((c: string) => html`<th>${inline(c)}</th>`)}</tr></thead>
      <tbody>${lines.slice(2).map((l: string) => html`<tr>${cells(l).map((c: string) => html`<td>${inline(c)}</td>`)}</tr>`)}</tbody></table></div>`;
  }
  if (LIST.test(lines[0])) return list(entries(lines));
  if (lines[0].startsWith('>')) return html`<blockquote>${inline(lines.map((l: string) => l.replace(/^>\s?/, '')).join(' '))}</blockquote>`;
  if (/^(---+|\*\*\*+)$/.test(t.trim())) return html`<hr/>`;
  return html`<p>${inline(t)}</p>`;
}

class Block extends Component<{ text: string; chips?: boolean }> {   // finished blocks never render again while a reply streams
  shouldComponentUpdate(p: { text: string; chips?: boolean }) { return p.text !== this.props.text || p.chips !== this.props.chips; }
  render() { chipping = !!this.props.chips; try { return block(this.props.text); } finally { chipping = false; } }
}
/** Renders markdown safely. */
export const Markdown = ({ text, chips }: { text: string; chips?: boolean }) => html`<div class="prose">${blocks(text || '').map((b: string, i: number) => html`<${Safe} key=${i} raw=${b}><${Block} text=${b} chips=${chips}/><//>`)}</div>`;
