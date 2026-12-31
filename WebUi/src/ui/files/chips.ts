// Paths an agent names become chips (preview, download, copy path) once the server confirms the file, images are shown
// under the message, and files dropped or pasted anywhere in the page are uploaded.
import { html, useEffect, useState } from 'mux';
import { Icon } from '../icons.js';
import { pref } from '../../prefs.js';
import { register } from '../parts.js';
import { showFile } from './docs.js';
import { lookup, fileUrl, download, copyText, size, canOpenNative, openNative, uploadTo, type Meta } from './common.js';

// Drive / UNC / POSIX paths with an extension, and file: addresses. A relative path is too ambiguous in prose,
// so only those inside inline code are tried.
const ABS = /(?:file:\/\/\/?[^\s<>"'`]+|[A-Za-z]:[\\/][^\s<>"'`|?*]*?\.[A-Za-z0-9]{1,8}|\\\\[^\s<>"'`|?*\\]+\\[^\s<>"'`|?*]*?\.[A-Za-z0-9]{1,8}|(?<![^\s([])\/(?:[\w.@+-]+\/)+[\w.@+-]+\.[A-Za-z0-9]{1,8})(?=[\s)\],.;:!?'"]*(?:\s|$))/g;
const REL = /^(?:\.\/)?[\w.@+-]+(?:\/[\w.@+-]+)+\.[A-Za-z0-9]{1,8}$/;
/** A bare file name in inline code: tried as a file of the sandbox, a chip only if serve finds it. */
const BARE = /^[\w@+-][\w.@+-]*\.(md|txt|py|js|ts|tsx|jsx|cs|json|ya?ml|toml|html|css|csv|tsv|log|sh|ps1|c|h|cpp|rs|go|java|sql|xml|ini|cfg|pdf|png|jpe?g|gif|svg|webp|mp3|mp4|zip)$/i;
const trim = (p: string) => p.replace(/[.,;:]+$/, '');

function useMeta(path: string): Meta | null {
  const [m, set] = useState<Meta | null>(null);
  useEffect(() => {
    let live = true;
    set(null);
    // A message is often finished a moment before the file is: ask once more.
    const ask = (again: boolean) => lookup(path).then((r) => { if (!live) return; if (r) set(r); else if (again) setTimeout(() => ask(false), 6000); });
    void ask(true);
    return () => { live = false; };
  }, [path]);
  return m;
}

function StockChip({ meta }: { meta: Meta }) {
  const run = (fn: () => void) => (e: Event) => { e.preventDefault(); e.stopPropagation(); fn(); };
  const act = (icon: string, label: string, fn: () => void) => html`<button class="fchip-act" title=${label} aria-label=${label + ': ' + meta.name} onClick=${run(fn)}><${Icon} name=${icon} size=${12}/></button>`;
  const show = () => { if (meta.kind === 'binary') download(fileUrl(meta.path, true)); else void showFile(meta.path); };
  return html`<span class="filechip" data-path=${meta.path}><button class="fchip-open" title=${`${meta.path} · ${size(meta.size)}`} onClick=${run(show)}><${Icon} name="file" size=${12}/><span>${meta.name}</span></button>
    ${canOpenNative() && act('external', 'Open with default app', () => openNative(meta.path))}${act('download', 'Download', () => download(fileUrl(meta.path, true)))}${act('copy', 'Copy path', () => copyText(meta.path))}</span>`;
}

export const Chip = register('file.chip', StockChip);

/** The words until the file is confirmed, then the chip. */
function PathRef({ path, children }: { path: string; children: any }) {
  const m = useMeta(path);
  return m ? html`<${Chip} meta=${m}/>` : children;
}

export function pathText(text: string): any {
  if (!pref('fileChips') || text.length < 4) return text;
  const out: any[] = [];
  let at = 0;
  for (const m of text.matchAll(ABS)) {
    const path = trim(m[0]);
    out.push(text.slice(at, m.index), html`<${PathRef} key=${m.index + path} path=${path}>${path}<//>`);
    at = m.index + path.length;
  }
  if (!out.length) return text;
  out.push(text.slice(at));
  return out;
}
export function pathCode(code: string, plain: any): any {
  const t = code.trim();
  if (!pref('fileChips') || !(REL.test(t) || BARE.test(t) || [...t.matchAll(ABS)][0]?.[0] === t)) return plain;
  return html`<${PathRef} key=${t} path=${t}>${plain}<//>`;
}

function Thumb({ path }: { path: string }) {
  const m = useMeta(path);
  if (!m || m.kind !== 'image') return null;
  return html`<button class="fthumb" title=${m.name} onClick=${() => void showFile(m.path)}><img loading="lazy" src=${fileUrl(m.path)} alt=${m.name}/></button>`;
}
const IMAGE = /\.(png|jpe?g|gif|webp|bmp|avif|svg)$/i;
/** The images a finished reply names, shown below it. */
export function Thumbs({ text }: { text: string }) {
  if (!pref('fileChips')) return null;
  const prose = text.replace(/```[^]*?(```|$)/g, ''), found = new Set<string>();
  for (const m of prose.matchAll(ABS)) found.add(trim(m[0]));
  for (const m of prose.matchAll(/`([^`\n]+)`/g)) { const t = m[1].trim(); if (REL.test(t)) found.add(t); }
  const list = [...found].filter((p) => IMAGE.test(p)).slice(0, 6);
  return list.length ? html`<div class="fthumbs">${list.map((p) => html`<${Thumb} key=${p} path=${p}/>`)}</div>` : null;
}

/** The uploads of a sent message: their [file: path] references as chips and pictures. */
export function Sent({ text, children }: { text: string; children: (rest: string) => any }) {
  const paths = [...text.matchAll(/\[file:\s*(.+?)\]/g)].map((m) => m[1]);
  if (!paths.length || !pref('fileChips')) return children(text);
  return html`<div class="sent-files">${paths.map((p) => html`<${PathRef} key=${p} path=${p}><span class="filechip"><${Icon} name="file" size=${12}/>${p.split(/[\\/]/).pop()}</span><//>`)}</div>
    <div class="fthumbs">${paths.filter((p) => IMAGE.test(p)).slice(0, 6).map((p) => html`<${Thumb} key=${p} path=${p}/>`)}</div>${children(text.replace(/\[file:\s*.+?\]\s*/g, ''))}`;
}

// Copying a selection gives the paths the agent wrote, not the chip labels.
document.addEventListener('copy', (e) => {
  const sel = getSelection();
  if (!sel || sel.isCollapsed || !sel.rangeCount || !e.clipboardData) return;
  const range = sel.getRangeAt(0), frag = range.cloneContents();
  if (!frag.querySelector('.filechip')) return;
  const holder = document.createElement('div');
  holder.appendChild(frag);
  holder.querySelectorAll<HTMLElement>('.filechip').forEach((c) => c.replaceWith(document.createTextNode(c.dataset.path || c.textContent || '')));
  holder.style.cssText = 'position:fixed;left:-99999px;top:0;';
  document.body.appendChild(holder);
  e.clipboardData.setData('text/plain', holder.innerText);
  holder.remove();
  e.preventDefault();
});

// Files anywhere in the page. The message box and the file browser handle their own and say so.
const carries = (e: DragEvent) => !!e.dataTransfer?.types.includes('Files');
addEventListener('dragover', (e) => { if (carries(e)) { e.preventDefault(); document.documentElement.dataset.dropping = ''; } });
addEventListener('dragleave', (e) => { if (!e.relatedTarget) delete document.documentElement.dataset.dropping; });
addEventListener('drop', (e) => {
  delete document.documentElement.dataset.dropping;
  if (!carries(e) || e.defaultPrevented) return;
  e.preventDefault();
  if (e.dataTransfer!.files.length) void uploadTo(e.dataTransfer!.files);
}, false);
addEventListener('drop', () => { delete document.documentElement.dataset.dropping; }, true);
addEventListener('paste', (e) => {
  const list = e.clipboardData?.files;
  if (!list?.length || e.defaultPrevented || (e.target as Element)?.closest?.('.ed-box')) return;
  e.preventDefault();
  void uploadTo(list);
});
