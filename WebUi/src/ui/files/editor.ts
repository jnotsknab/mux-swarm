// The workspace panel: file tabs, an address bar, preview and editor, and Follow (open what the agent writes).
import { html, useEffect, useRef, useState } from 'mux';
import { ask } from '../pop.js';
import { Icon } from '../icons.js';
import { toast } from '../../app.js';
import { Access } from '../access.js';
import { lay, maxed, ws, act, isPhone } from '../workspace.js';
import { panelsOf, dockOf, leaves } from '../../core/layout.js';
import * as docs from './docs.js';
import { attach, forget } from './monaco.js';
import { TextView, MediaView, UrlView } from './preview.js';
import { fileUrl, download, copyText, size, mention, canOpenNative, openNative } from './common.js';

// A new panel goes beside the conversation, not into the narrow tile it was asked from. Follow leaves the focus
// with whoever had it, so typing is never interrupted.
docs.panelHook.show = (byUser) => {
  const s = lay.peek(), there = !!dockOf(s, 'workspace') || panelsOf(ws()).includes('workspace');
  if (!byUser) {
    if (there || isPhone()) return;
    const before = ws().focus;
    if (panelsOf(ws()).includes('chat')) act('focus', 'chat');
    act('open', 'workspace', 'right');
    if (before) act('focus', before);
    return;
  }
  if (!there && !isPhone()) {
    // With the file list open it becomes a tab of that tile (full height); else it splits off beside the chat.
    const tile = leaves(ws().root).find((l) => l.tabs.includes('files'));
    if (tile) { act('open', 'workspace', 'right'); act('move', 'workspace', leaves(ws().root).find((l) => l.tabs.includes('files'))!.id, 'center'); }
    else if (panelsOf(ws()).includes('chat')) { act('focus', 'chat'); act('open', 'workspace', 'right'); }
  }
  dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'workspace' }));
};

const maximised = () => maxed.value === 'workspace';

function Tabs() {
  const ids = docs.order.value;
  docs.version.value;
  return html`<div class="ws-tabs" role="tablist" aria-label="Open files">${ids.map((id) => {
    const d = docs.doc(id);
    if (!d) return null;
    const shut = async (e: any) => { e.stopPropagation(); if (await docs.close(id)) forget(id); };
    return html`<div key=${id} class=${'ws-tab' + (docs.active.value === id ? ' on' : '')} onAuxClick=${(e: any) => e.button === 1 && shut(e)}>
      <button role="tab" aria-selected=${docs.active.value === id} title=${d.meta?.path || id.replace(/^url:/, '')} onClick=${() => docs.select(id)}>${d.dirty && html`<span class="ws-dot" role="img" aria-label="unsaved changes"></span>`}<span class="marked ell">${d.name}</span></button>
      <button class="ws-x" title="Close" aria-label=${'Close ' + d.name} onClick=${shut}><${Icon} name="x" size=${12}/></button></div>`;
  })}</div>`;
}

// Stateful parts take plain values: a document is changed in place, so passing it alone would not redraw them.
function Address({ shown, full }: { shown: string; full?: string }) {
  const [text, set] = useState(shown);
  useEffect(() => set(shown), [shown]);
  return html`<form class="ws-address" onSubmit=${(e: any) => { e.preventDefault(); void docs.openAddress(text); }}>
    <input class="field" aria-label="Address or sandbox path" placeholder="Web address or sandbox path, then Enter" spellcheck="false" value=${text} title=${full || shown} onInput=${(e: any) => set(e.target.value)}/></form>`;
}

function Bar({ d }: { d?: docs.Doc }) {
  const meta = d?.meta, url = d?.kind === 'url' ? d.id.slice(4) : null, max = maximised();
  const tool = (icon: string, label: string, run: () => void, pressed?: boolean) => html`<button class="ib" title=${label} aria-label=${label} aria-pressed=${pressed} onClick=${run}><${Icon} name=${icon} size=${14}/></button>`;
  const reload = () => { if (!d) return; if (url) docs.set(d, { version: d.version + 1 }); else void docs.load(d).then(() => docs.set(d, { version: d.version + 1 })); };
  const external = () => { if (url) window.open(url, '_blank', 'noopener'); else if (meta) window.open(fileUrl(meta.path), '_blank', 'noopener'); };
  return html`<div class="ws-bar"><${Address} shown=${d ? (d.kind === 'url' ? d.id.slice(4) : d.rel ?? d.meta?.path ?? d.id) : ''} full=${d?.meta?.path}/>
    ${d && tool('refresh', 'Reload', reload)}
    ${d && tool('external', 'Open in a new tab', external)}
    ${meta && tool('mention', 'Mention in the message', () => mention(d!.rel ?? meta.path))}
    ${meta && tool('copy', 'Copy path', () => copyText(meta.path))}
    ${meta && tool('download', 'Download', () => download(fileUrl(meta.path, true)))}
    ${meta && canOpenNative() && tool('launch', 'Open with default app', () => openNative(meta.path))}
    ${tool('follow', 'Follow agent: open files as the agent writes them', () => { docs.setFollow(!docs.follow.peek()); toast(docs.follow.peek() ? 'Following the agent.' : 'Follow is off.'); }, docs.follow.value)}
    ${!isPhone() && tool('max', max ? 'Restore' : 'Fill the workspace', () => act('max', 'workspace'), max)}</div>`;
}

function Editor({ d, version, editable, compare }: { d: docs.Doc; version: number; editable: boolean; compare?: string | null }) {
  const host = useRef<any>(null), [error, setError] = useState('');
  useEffect(() => { setError(''); attach(host.current, d).catch((e) => setError(e.message)); }, [d.id, version, editable, compare]);
  return html`<div class="ed-host" ref=${host} data-mux="editor"><p class="muted pad">${error || 'Loading the editor…'}</p></div>`;
}

function Conflict({ d }: { d: docs.Doc }) {
  if (!d.stale) return null;
  const gone = d.stale === 'deleted';
  return html`<div class="ws-conflict" role="alert"><span>${gone ? 'The file was deleted or moved. Your text is kept here.' : 'The file changed on disk since you opened it. Saving would overwrite that change.'}</span>
    <div class="row">${!gone && d.compare == null && html`<button class="btn" onClick=${() => void docs.compare(d)}>Compare</button>`}
    ${!gone && html`<button class="btn" onClick=${async () => { if (await ask({ title: 'Load the file from disk?', text: 'Your changes are thrown away.', ok: 'Load from disk', danger: true })) void docs.revert(d); }}>Load from disk</button>`}
    <button class="btn" disabled=${!d.editable} onClick=${() => void docs.save(d, true)}>${gone ? 'Save again' : 'Overwrite'}</button></div></div>`;
}

function Body({ d }: { d: docs.Doc }) {
  if (d.kind === 'url') {
    const url = d.id.slice(4);
    return html`<div class="ws-note"><span>A site that refuses to be framed stays blank.</span><a class="link" href=${url} target="_blank" rel="noopener noreferrer">Open in a new tab</a>
        <button class="link" onClick=${() => (window as any).MuxBrowser.open(url)}>Open in the browser panel</button></div>
      <${UrlView} url=${url} version=${d.version}/>`;
  }
  if (d.error) return html`<p class="pad note error">${d.error}</p>`;
  if (!d.meta || d.loading) return html`<p class="muted pad">Loading…</p>`;
  if (!docs.isText(d) && !d.dirty) return html`<${MediaView} meta=${d.meta} version=${d.version}/>`;
  if (d.text == null) return html`<p class="muted pad">Loading…</p>`;
  if (d.mode === 'edit') return html`<${Editor} d=${d} version=${d.version} editable=${d.editable} compare=${d.compare}/>`;
  if (/\.svg$/i.test(d.name)) return d.auto ? html`<${TextView} text=${d.text} kind="text" rel=${null} path=${d.id} source=${true}/>` : html`<${MediaView} meta=${d.meta} version=${d.version}/>`;
  // A file opened by Follow is never rendered as a page on its own: clicking its tab does that.
  return html`<${TextView} text=${d.text} kind=${d.meta.kind} rel=${d.rel ?? null} path=${d.meta.path} source=${d.auto && d.meta.kind === 'html'}/>`;
}

export function WorkspacePanel() {
  const d = docs.activeDoc(), textual = !!d && d.kind === 'file' && docs.isText(d) && d.text != null;
  const key = (e: any) => { if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === 's' && d) { e.preventDefault(); void docs.save(d); } };
  // Read the shown file again: it may have changed while the panel was closed (or before a reload).
  useEffect(() => { const c = docs.activeDoc(); if (c) void docs.load(c); }, []);
  return html`<div class="wsp" onKeyDown=${key} data-mux="files-workspace"><${Tabs}/><${Bar} d=${d}/>
    ${textual && html`<div class="ws-sub">
      <div class="ws-modes" role="group" aria-label="View">${(['view', 'edit'] as const).map((m) => html`<button key=${m} aria-pressed=${d!.mode === m} onClick=${() => docs.setMode(d!, m)}>${m === 'view' ? 'Preview' : d!.editable ? 'Edit' : 'Code'}</button>`)}</div>
      <small class="ws-status" role="status">${d!.status || d!.why || (d!.dirty ? 'Unsaved changes' : size(d!.meta!.size))}</small>
      ${d!.compare != null && html`<button class="btn quiet" onClick=${() => docs.set(d!, { compare: null })}>Close compare</button>`}
      ${d!.dirty && d!.compare == null && html`<button class="btn quiet" title="Show what you changed beside the saved file" onClick=${() => void docs.compare(d!)}>Compare</button>`}
      ${d!.dirty && html`<button class="btn quiet" onClick=${async () => { if (await ask({ title: 'Throw away the changes?', text: 'The file goes back to what is saved.', ok: 'Throw away', danger: true })) void docs.revert(d!); }}>Revert</button>`}
      ${d!.editable && html`<button class="btn main" disabled=${!d!.dirty || d!.saving} title="Save (Ctrl+S)" onClick=${() => void docs.save(d!)}>Save</button>`}</div>`}
    ${textual && d!.why === 'Read-only: serve.editable is off' && html`<div class="ws-access"><${Access} kind="editable" onDone=${() => void docs.load(d!)}/></div>`}
    ${d && html`<${Conflict} d=${d}/>`}
    <div class="ws-body" key=${d?.id || 'none'}>${d ? html`<${Body} d=${d}/>` : html`<div class="blank"><p>Open a file from the Files panel or a file chip, or type a web address above.</p><div class="row"><button class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'files' }))}>Browse files</button></div></div>`}</div></div>`;
}
