// Renders a file or an address by its type. Content of a file never runs as the app: text is put into text nodes,
// pictures into img, and an HTML file runs in a frame without this page's origin.
import { html, useEffect, useRef, useState } from 'mux';
import { api } from '../../api.js';
import { Markdown } from '../md.js';
import { fileUrl, encPath, download, size, type Meta } from './common.js';

const PAGE_SANDBOX = 'allow-scripts allow-forms allow-popups allow-modals allow-downloads';
const MAX_TEXT = 1_500_000, MAX_ROWS = 2000;

/** An HTML file: serve's empty preview page (sandboxed by its own headers) writes what it is handed. */
function Page({ text, rel, path }: { text: string; rel: string | null; path: string }) {
  const frame = useRef<any>(null), [ticket, setTicket] = useState<string | null>(rel == null ? '' : null);
  useEffect(() => { if (rel != null) api('/api/preview-ticket?path=' + encodeURIComponent(path), { method: 'POST' }).then((r) => setTicket(r.ticket), () => setTicket('')); }, [rel, path, text]);
  const dir = rel == null ? null : rel.split('/').slice(0, -1).join('/');
  const hand = () => {
    let doc = text;
    // Relative pictures and styles resolve beside the file. The base carries a ticket for them, never the token: the file can read it.
    if (dir != null && ticket) {
      const base = `<base href="${location.origin}/preview-files/${ticket}/${dir ? encPath(dir) + '/' : ''}">`;
      doc = /<head[^>]*>/i.test(doc) ? doc.replace(/<head[^>]*>/i, (m) => m + base) : base + doc;
    }
    frame.current.contentWindow.postMessage({ muxPreview: doc }, '*');
  };
  if (ticket === null) return html`<div class="blank"><p class="muted">Loading…</p></div>`;
  // document.write replaces the listener, so a changed file needs a fresh frame.
  return html`<iframe key=${text + ticket} ref=${frame} class="pv-frame" title="Preview" sandbox=${PAGE_SANDBOX} referrerpolicy="no-referrer" src="/preview-frame" onLoad=${hand}></iframe>`;
}

function rows(text: string, sep: string): string[][] {
  const out: string[][] = [];
  let row: string[] = [], cell = '', quoted = false;
  for (let i = 0; i < text.length && out.length < MAX_ROWS; i++) {
    const c = text[i];
    if (quoted) { if (c === '"') { if (text[i + 1] === '"') { cell += '"'; i++; } else quoted = false; } else cell += c; }
    else if (c === '"' && !cell) quoted = true;
    else if (c === sep) { row.push(cell); cell = ''; }
    else if (c === '\n') { row.push(cell.replace(/\r$/, '')); out.push(row); row = []; cell = ''; }
    else cell += c;
  }
  if ((cell || row.length) && out.length < MAX_ROWS) { row.push(cell); out.push(row); }
  return out;
}

export function TextView({ text, kind, rel, path, source }: { text: string; kind: string; rel: string | null; path: string; source?: boolean }) {
  const shown = text.length > MAX_TEXT ? text.slice(0, MAX_TEXT) : text;
  if (!source) {
    if (kind === 'markdown') return html`<div class="pv-doc"><${Markdown} text=${shown}/></div>`;
    if (kind === 'html') return html`<${Page} text=${text} rel=${rel} path=${path}/>`;
    if (kind === 'table') {
      const r = rows(shown, /\.tsv$/i.test(path) ? '\t' : ',');
      return html`<div class="pv-table"><table><thead><tr>${(r[0] || []).map((c) => html`<th>${c}</th>`)}</tr></thead><tbody>${r.slice(1).map((l) => html`<tr>${l.map((c) => html`<td>${c}</td>`)}</tr>`)}</tbody></table></div>`;
    }
  }
  let pretty = shown;
  if (kind === 'json' && !source) { try { pretty = JSON.stringify(JSON.parse(text), null, 2).slice(0, MAX_TEXT); } catch { /* not valid: show it as it is */ } }
  return html`<pre class="pv-text">${pretty}${text.length > MAX_TEXT ? '\n... cut here; download the file for the rest.' : ''}</pre>`;
}

/** Pictures, sound, video and PDF come straight from serve; anything else it does not know is offered for download. */
export function MediaView({ meta, version }: { meta: Meta; version: number }) {
  const src = fileUrl(meta.path) + '&v=' + version;
  if (meta.kind === 'image') return html`<div class="pv-media"><img src=${src} alt=${meta.name}/></div>`;
  if (meta.kind === 'video') return html`<div class="pv-media"><video src=${src} controls playsinline></video></div>`;
  if (meta.kind === 'audio') return html`<div class="pv-media"><audio src=${src} controls></audio></div>`;
  if (meta.kind === 'pdf') return html`<iframe class="pv-frame" title=${meta.name} src=${src}></iframe>`;
  return html`<div class="blank"><p>${meta.name} (${size(meta.size)}) cannot be shown.</p><div class="row"><button class="btn" onClick=${() => download(fileUrl(meta.path, true))}>Download</button></div></div>`;
}

/** Another website, or an address of this server. Only a foreign site keeps its own origin inside the frame. */
export function UrlView({ url, version }: { url: string; version: number }) {
  let foreign = false;
  try { const u = new URL(url, location.href); foreign = /^https?:$/.test(u.protocol) && u.origin !== location.origin; } catch { /* leave it sandboxed */ }
  // A frame never gets the token in its address: what runs inside could read it.
  return html`<iframe key=${url + version} class="pv-frame web" title=${url} src=${url} referrerpolicy="no-referrer" sandbox=${PAGE_SANDBOX + (foreign ? ' allow-same-origin' : '')}
    allow="fullscreen; clipboard-read; clipboard-write; autoplay; encrypted-media; picture-in-picture"></iframe>`;
}
