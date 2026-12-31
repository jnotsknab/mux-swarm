// The sandbox file browser: folders, fuzzy find across them, upload, download and the row actions.
import { html, signal, useEffect, useRef, useState } from 'mux';
import { Icon } from '../icons.js';
import { api } from '../../api.js';
import { stored } from '../../app.js';
import { showFile } from './docs.js';
import { authUrl, encPath, size, download, mention, copyText, uploadTo, fileIndex, resetIndex, find, lookup, type Entry } from './common.js';

const folder = stored<string>('files.folder', '');
const query = signal('');
const listAt = signal(0);
addEventListener('mux:files-changed', () => { listAt.value++; });

const get = (e: Entry) => download(authUrl('/api/download/sandbox/' + encPath(e.path)));
/** Long names keep their end, where the difference usually is. */
const mid = (n: string) => (n.length > 30 ? [n.slice(0, -12), n.slice(-12)] : [n, '']);

const absolute = async (e: Entry) => (await lookup(e.path))?.path || e.path;

export function Files() {
  const path = folder.value, q = query.value.trim();
  const [d, set] = useState<any>(null), [, tick] = useState(0), [over, setOver] = useState(false), [menu, setMenu] = useState<{ e: Entry; x: number; y: number } | null>(null);
  const pick = useRef<any>(null), press = useRef<any>(null), pop = useRef<any>(null), pressed = useRef(false);
  useEffect(() => {
    let live = true;
    api('/api/list/sandbox' + (path ? '/' + encPath(path) : '')).then((r) => { if (live) set(r); }, (e) => {
      if (!live) return;
      if (path && /not found/i.test(e.message)) folder.value = '';
      else set({ error: e.message, items: [] });
    });
    return () => { live = false; };
  }, [path, listAt.value]);
  useEffect(() => { if (menu) { const m = pop.current; m.showPopover(); m.style.left = Math.max(8, Math.min(menu.x, innerWidth - m.offsetWidth - 8)) + 'px'; m.style.top = Math.max(8, Math.min(menu.y, innerHeight - m.offsetHeight - 8)) + 'px'; } }, [menu]);

  const ix = q ? fileIndex(() => tick((n) => n + 1)) : null;
  const results = ix ? find(ix.entries, q, 80) : null;
  const openDir = (p: string) => { query.value = ''; folder.value = p; set(null); };
  const activate = (e: Entry) => { if (pressed.current) { pressed.current = false; return; } if (e.isDir) openDir(e.path); else get(e); };
  const upload = async (files: FileList) => { if (await uploadTo(files, path || 'uploads')) listAt.value++; };
  const down = (ev: any, e: Entry) => {
    pressed.current = false;
    if (ev.pointerType === 'mouse') return;
    const { clientX: x, clientY: y } = ev;
    press.current = { x, y, t: setTimeout(() => { pressed.current = true; setMenu({ e, x, y }); }, 550) };
  };
  const stop = () => clearTimeout(press.current?.t);
  const act = (e: Entry, how: 'edit' | 'view' | 'mention' | 'copy' | 'download' | 'open') => {
    pop.current?.hidePopover();
    if (how === 'open') openDir(e.path);
    else if (how === 'download') get(e);
    else if (how === 'mention') mention(e.path);
    else if (how === 'copy') void absolute(e).then((p) => copyText(p));
    else void absolute(e).then((p) => showFile(p, how));
  };
  const row = (e: Entry, where?: string) => {
    const [a, b] = mid(e.name);
    return html`<li key=${e.path} class="f-row" data-path=${e.path} onContextMenu=${(ev: any) => { ev.preventDefault(); setMenu({ e, x: ev.clientX, y: ev.clientY }); }}>
      <button class="f-main" title=${e.isDir ? e.path : `${e.path}: download`} onClick=${() => activate(e)} onPointerDown=${(ev: any) => down(ev, e)} onPointerUp=${stop} onPointerCancel=${stop}
        onPointerMove=${(ev: any) => { if (press.current && Math.hypot(ev.clientX - press.current.x, ev.clientY - press.current.y) > 8) stop(); }}>
        <${Icon} name=${e.isDir ? 'folder' : 'file'} size=${14}/><span class="f-name"><span>${a}</span><span>${b}</span></span>${where != null && html`<small class="f-where">${where}</small>`}<small>${e.isDir ? '' : size(e.size || 0)}</small></button>
      <span class="f-acts">${!e.isDir && html`<button class="ib" title="Open in editor" aria-label=${'Open ' + e.name + ' in the editor'} onClick=${() => act(e, 'edit')}><${Icon} name="edit" size=${14}/></button>
        <button class="ib" title="Preview" aria-label=${'Preview ' + e.name} onClick=${() => act(e, 'view')}><${Icon} name="search" size=${14}/></button>`}
        <button class="ib" title="More" aria-label=${'More for ' + e.name} onClick=${(ev: any) => { const r = ev.currentTarget.getBoundingClientRect(); setMenu({ e, x: r.left, y: r.bottom + 4 }); }}><${Icon} name="chevron" size=${14}/></button></span></li>`;
  };
  const parts = path.split('/').filter(Boolean);
  const items: Entry[] = d?.items || [];
  return html`<div class=${'fb' + (over ? ' over' : '')} data-mux="files" onDragOver=${(e: any) => { if (e.dataTransfer.types.includes('Files')) { e.preventDefault(); e.stopPropagation(); setOver(true); } }}
      onDragLeave=${(e: any) => { if (!e.currentTarget.contains(e.relatedTarget)) setOver(false); }} onDrop=${(e: any) => { e.preventDefault(); e.stopPropagation(); setOver(false); if (e.dataTransfer.files.length) void upload(e.dataTransfer.files); }}>
    <div class="fb-head"><input class="field" type="search" aria-label="Find files" placeholder="Find files" spellcheck="false" autocomplete="off" value=${query.value}
        onInput=${(e: any) => { query.value = e.target.value; }} onKeyDown=${(e: any) => { if (e.key === 'Escape' && query.value) { e.preventDefault(); e.stopPropagation(); query.value = ''; } }}/>
      <button class="ib" title="Upload into this folder" aria-label="Upload" onClick=${() => pick.current.click()}><${Icon} name="upload"/></button>
      <button class="ib" title="Reload" aria-label="Reload" onClick=${() => { resetIndex(); listAt.value++; }}><${Icon} name="refresh"/></button>
      <input type="file" multiple hidden ref=${pick} onChange=${(e: any) => { void upload(e.target.files); e.target.value = ''; }}/></div>
    ${results ? html`<p class="fb-crumbs muted" role="status">${results.length} found${ix!.complete ? '' : `, still reading (${ix!.dirs} folders)`}</p>`
      : html`<nav class="fb-crumbs" aria-label="Folder">${path && html`<button class="btn quiet" title="Up one folder" onClick=${() => openDir(parts.slice(0, -1).join('/'))}>Up</button>`}
        <button class="link" onClick=${() => openDir('')}>Sandbox</button>${parts.map((p, i) => html`<span aria-hidden="true">/</span>${i === parts.length - 1 ? html`<b>${p}</b>` : html`<button class="link" onClick=${() => openDir(parts.slice(0, i + 1).join('/'))}>${p}</button>`}`)}
        <span class="grow"></span><small>${d ? items.length : ''}</small></nav>`}
    <ul class="f-list">${results ? results.map((e) => row(e, e.path.split('/').slice(0, -1).join('/')))
      : !d ? html`<li class="muted pad">Loading…</li>` : d.error ? html`<li class="pad note error">${d.error}</li>` : items.length ? items.map((e) => row(e)) : html`<li class="muted pad">Empty. Drop files here to upload them.</li>`}</ul>
    ${menu && html`<div popover="auto" ref=${pop} class="menu f-menu" onToggle=${(e: any) => { if (e.newState === 'closed') setMenu(null); }}><ul class="plain">
      ${(menu.e.isDir ? [['open', 'folder', 'Open folder'], ['mention', 'send', 'Mention'], ['copy', 'copy', 'Copy path']]
        : [['edit', 'edit', 'Open in editor'], ['view', 'search', 'Preview'], ['download', 'download', 'Download'], ['mention', 'send', 'Mention'], ['copy', 'copy', 'Copy path']])
        .map(([how, icon, label]: any) => html`<li key=${how}><button onClick=${() => act(menu.e, how)}><${Icon} name=${icon} size=${14}/><span>${label}</span></button></li>`)}</ul></div>`}</div>`;
}
