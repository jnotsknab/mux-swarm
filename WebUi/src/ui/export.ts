// A conversation as a file someone else can read: Markdown, or one HTML page that needs nothing else. It holds what
// was said and which tools ran on what; their output and the reasoning stay in the raw session file.
import { html, render } from 'mux';
import { Markdown } from './md.js';
import { openDialog } from './pop.js';
import { loadHistory, labelOf, targetOf, type Session } from '../session.js';
import { toast } from '../app.js';

export type Format = 'md' | 'html';
const value = (v: any): string => String(v?.value ?? v ?? '');
const said = (parts: any[]) => parts.filter((p) => (p.kind === 'user' || p.kind === 'text' || p.kind === 'tool') && !p.undone);
const call = (p: any) => `${labelOf(p.tool)} ${targetOf(p.args)}`.trim();

export function toMarkdown(title: string, parts: any[]): string {
  const out = [`# ${title}`];
  let who = '';
  for (const p of said(parts)) {
    const role = p.kind === 'user' ? 'You' : 'Agent';
    if (role !== who) out.push(`## ${role}`);
    who = role;
    out.push(p.kind === 'tool' ? `> Tool: \`${call(p).replace(/`/g, "'")}\`` : value(p.text).trim());
  }
  return out.join('\n\n') + '\n';
}

const STYLE = 'body{margin:0 auto;max-width:46rem;padding:2rem 1rem;font:16px/1.6 Georgia,serif;color:#1d1c1a;background:#fbfaf7}'
  + 'h2{font:600 .8rem/1.6 system-ui,sans-serif;text-transform:uppercase;letter-spacing:.06em;color:#6b675f;margin:2rem 0 .5rem;border-top:1px solid #ddd8ce;padding-top:1rem}'
  + '.you{white-space:pre-wrap;overflow-wrap:anywhere}.tool,pre,code{font:.85rem/1.5 ui-monospace,monospace}.tool{color:#6b675f}'
  + '.code-head{font:600 .72rem/1.6 system-ui,sans-serif;color:#6b675f;margin-bottom:-.6rem}'
  + 'pre{overflow:auto;background:#f1eee7;padding:.7rem;border-radius:6px}table{border-collapse:collapse}td,th{border:1px solid #ddd8ce;padding:.25rem .6rem}'
  + 'blockquote{margin:0;padding-left:1rem;border-left:1px solid #ddd8ce}@media(prefers-color-scheme:dark){body{color:#e8e4dc;background:#171614}pre{background:#232120}}';

/** The page is built from elements, so nothing a model wrote can become markup. */
export function toHtml(title: string, parts: any[]): string {
  const doc = document.implementation.createHTMLDocument(title);
  const add = (parent: Element, tag: string, text = '', cls = '') => {
    const el = parent.appendChild(doc.createElement(tag));
    if (cls) el.className = cls;
    el.textContent = text;
    return el;
  };
  add(doc.head, 'style', STYLE);
  doc.head.insertAdjacentHTML('afterbegin', '<meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">');
  add(doc.body, 'h1', title);
  let who = '';
  for (const p of said(parts)) {
    const role = p.kind === 'user' ? 'You' : 'Agent';
    if (role !== who) add(doc.body, 'h2', role);
    who = role;
    if (p.kind === 'user') add(doc.body, 'div', value(p.text).trim(), 'you');
    else if (p.kind === 'tool') add(doc.body, 'p', 'Tool: ' + call(p), 'tool');
    else {
      const box = document.createElement('div');
      render(html`<${Markdown} text=${value(p.text)}/>`, box);
      box.querySelectorAll('button, svg').forEach((e) => e.remove());
      doc.body.appendChild(doc.importNode(box, true));
      render(null, box);
    }
  }
  return '<!doctype html>\n' + doc.documentElement.outerHTML;
}

export function save(name: string, text: string, type: string) {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(new Blob([text], { type }));
  a.download = name;
  document.body.appendChild(a); a.click(); a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}
export function saveParts(format: Format, file: string, title: string, parts: any[]) {
  if (!said(parts).length) return toast('There is nothing to save yet.');
  if (format === 'md') save(file + '.md', toMarkdown(title, parts), 'text/markdown');
  else save(file + '.html', toHtml(title, parts), 'text/html');
}
/** A saved session by its folder name. */
export async function saveSession(format: Format, name: string, title: string, thread = '') {
  try { saveParts(format, name, title, await loadHistory(name, thread)); } catch (e: any) { toast(e.message); }
}

/** What /share does here: sharing a live session is the terminal's, a readable copy is the page's. */
export function shareDialog(session: Session) {
  const name = (session.info.peek().session as string) || session.saved.peek(), title = session.title.peek() || 'Conversation';
  const run = async (format: Format, close: () => void) => {
    close();
    // The saved file holds the whole conversation; the screen may have been cleared.
    if (name) await saveSession(format, name, title, session.id);
    else saveParts(format, 'conversation', title, session.items.peek());
  };
  openDialog('Share this conversation', (close) => html`<div class="share-body"><p>A live link to this session is made in the terminal (<code>/share</code>). From here you can save a copy that reads well anywhere.</p>
    <div class="row wrap"><button type="button" class="btn main" onClick=${() => run('html', close)}>Save as HTML</button><button type="button" class="btn" onClick=${() => run('md', close)}>Save as Markdown</button></div></div>`);
}
