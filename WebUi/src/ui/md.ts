// Markdown to elements. It never builds an HTML string, so model output cannot become markup.
import { html, Component } from 'mux';
import { Code } from './fold.js';
import { pathText, pathCode } from './files/chips.js';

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
export function blocks(src: string) {
  const out: string[] = [];
  let cur: string[] = [], fence = false;
  for (const line of src.split('\n')) {
    if (line.startsWith('```')) {
      if (!fence && cur.length) { out.push(cur.join('\n')); cur = []; }
      cur.push(line);
      if (fence) { out.push(cur.join('\n')); cur = []; }
      fence = !fence;
    } else if (!fence && !line.trim()) { if (cur.length) { out.push(cur.join('\n')); cur = []; } }
    else {
      // A list or heading may follow a line of text with no blank line between them.
      if (!fence && cur.length && (LIST.test(line) && !LIST.test(cur[0]) || /^#{1,6}\s/.test(line))) { out.push(cur.join('\n')); cur = []; }
      cur.push(line);
    }
  }
  if (cur.length) out.push(cur.join('\n'));
  return out;
}

interface Entry { depth: number; ordered: boolean; text: string }
/** Items that are indented further belong to the item above them. */
function list(items: Entry[]): any {
  const out: { it: Entry; sub: Entry[] }[] = [];
  for (const it of items) { if (out.length && it.depth > out[0].it.depth) out[out.length - 1].sub.push(it); else out.push({ it, sub: [] }); }
  const L = items[0].ordered ? 'ol' : 'ul';
  return html`<${L}>${out.map((o) => html`<li>${inline(o.it.text)}${o.sub.length > 0 && list(o.sub)}</li>`)}</${L}>`;
}
const cells = (l: string) => l.trim().replace(/^\||\|$/g, '').split('|').map((c: string) => c.trim());
function block(t: string): any {
  if (t.startsWith('```')) {
    const lines = t.split('\n'), lang = lines[0].slice(3).trim();
    return html`<${Code} lang=${lang} text=${lines.slice(1, lines.length > 1 && lines[lines.length - 1].startsWith('```') ? -1 : undefined).join('\n')}/>`;
  }
  const lines = t.split('\n'), head = /^(#{1,6})\s+(.*)$/.exec(lines[0]);
  if (head) {
    const rest = lines.slice(1).join('\n'), H = 'h' + Math.min(4, head[1].length + 1);
    return html`<${H}>${inline(head[2])}</${H}>${rest && block(rest)}`;
  }
  if (lines.length > 1 && lines[0].includes('|') && /^[\s|:-]+$/.test(lines[1])) {
    return html`<div class="table-wrap"><table><thead><tr>${cells(lines[0]).map((c: string) => html`<th>${inline(c)}</th>`)}</tr></thead>
      <tbody>${lines.slice(2).map((l: string) => html`<tr>${cells(l).map((c: string) => html`<td>${inline(c)}</td>`)}</tr>`)}</tbody></table></div>`;
  }
  if (/^\s*([-*]|\d+[.)])\s+/.test(lines[0])) {
    const items: Entry[] = [];
    for (const l of lines) { const m = /^(\s*)([-*]|\d+[.)])\s+(.*)$/.exec(l); if (m) items.push({ depth: m[1].replace(/\t/g, '  ').length, ordered: /\d/.test(m[2]), text: m[3] }); else items[items.length - 1].text += ' ' + l.trim(); }
    return list(items);
  }
  if (lines[0].startsWith('>')) return html`<blockquote>${inline(lines.map((l: string) => l.replace(/^>\s?/, '')).join(' '))}</blockquote>`;
  if (/^(---+|\*\*\*+)$/.test(t.trim())) return html`<hr/>`;
  return html`<p>${inline(t)}</p>`;
}

class Block extends Component<{ text: string; chips?: boolean }> {   // finished blocks never render again while a reply streams
  shouldComponentUpdate(p: { text: string; chips?: boolean }) { return p.text !== this.props.text || p.chips !== this.props.chips; }
  render() { chipping = !!this.props.chips; try { return block(this.props.text); } finally { chipping = false; } }
}
/** Renders markdown safely. */
export const Markdown = ({ text, chips }: { text: string; chips?: boolean }) => html`<div class="prose">${blocks(text || '').map((b: string, i: number) => html`<${Block} key=${i} text=${b} chips=${chips}/>`)}</div>`;
