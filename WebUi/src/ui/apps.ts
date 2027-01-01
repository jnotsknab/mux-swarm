// The Extensions panel (open now, installed, included with Mux, new) and the Source panel that edits them while they run.
import { html, signal, useEffect, useState } from 'mux';
import { api } from '../api.js';
import { toast, cur, config } from '../app.js';
import { Access } from './access.js';
import { Icon } from './icons.js';
import { partNames } from './parts.js';
import { ask } from './pop.js';
import { exts, extInfo, openPanel, layoutHook, post, tell, compose, refreshExts, type Ext } from './ext.js';

const STATE: Record<string, string> = { on: 'On', disabled: 'Off', untrusted: 'Not trusted', closed: 'Not opened', waiting: 'Waits for you', error: 'Error' };
const TEMPLATE: Record<string, string> = { blank: 'Blank', checklist: 'Checklist (browser and terminal)', timer: 'Focus timer' };
const chosen = signal(''), editing = signal<{ name: string; path?: string } | null>(null);
/** It should run a process, and does not: it crashed or could not start. */
const stopped = (x: Ext) => x.state === 'on' && x.process && !x.pid;
const failing = (x: Ext) => x.state === 'error' || stopped(x) || Object.values(x.reports).some((r) => !r.ok) || (x.state === 'on' && x.errors.length > 0);
export function edit(name: string, path?: string) { editing.value = { name, path }; openPanel('source'); }

// ---- the extensions that ship with Mux: only files until one is opened
interface Ready { name: string; title: string; description: string; needs?: string; state: string; update: boolean }
const ready = signal<Ready[]>([]);
const loadReady = () => api('/api/gallery').then((l) => { if (Array.isArray(l)) ready.value = l; }, () => {});
/** A newer version ships than this copy, and the copy was changed or is in use: the user decides. */
const outdated = (name: string) => ready.value.some((a) => a.name === name && a.update);
async function update(name: string) {
  if (!await ask({ title: `Update ${name}?`, text: 'It closes and starts again as the version that came with Mux. The present folder moves to apps/.backup, with every change made to it. What you saved in it stays.', ok: 'Update' })) return;
  const r = await tell(post(`/api/gallery/${name}/update`));
  if (r) toast(r.message);
  void loadReady();
}
/** A closed copy of one that ships with Mux stays in that list; whatever else is not open counts as installed. */
const included = (x: Ext) => x.kind === 'app' && x.state === 'closed' && ready.value.some((a) => a.name === x.name);
const isOpen = (x: Ext) => x.kind === 'app' && x.state === 'on';
function Gallery() {
  const [busy, setBusy] = useState(''), states = exts.value.map((x) => x.name + x.state + x.rev).join();
  useEffect(() => { void loadReady(); }, [states]);
  const open = async (a: Ready) => { setBusy(a.name); chosen.value = a.name; await tell(post(`/api/gallery/${a.name}/open`)); setBusy(''); };
  const list = ready.value.filter((a) => a.state !== 'on' && !exts.value.some((x) => x.name === a.name && !included(x)));
  if (!list.length) return null;
  return html`<h3>Included with Mux</h3><ul class="gallery">${list.map((a) => html`<li key=${a.name}><b>${a.title}</b><button class="btn" disabled=${!!busy} onClick=${() => open(a)}>${busy === a.name ? 'Opening' : 'Open'}</button><p>${a.description}${a.needs ? ` Needs ${a.needs}.` : ''}${exts.value.some((x) => x.name === a.name) && html` <button class="link" onClick=${() => { chosen.value = a.name; }}>Details</button>`}${a.update && html` <button class="link" onClick=${() => update(a.name)}>Update available</button>`}</p></li>`)}</ul>`;
}

function NewExtension() {
  const [name, setName] = useState(''), [tpl, setTpl] = useState('blank');
  const make = async (e: any) => {
    e.preventDefault();
    const n = name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
    if (!n) { toast('Give it a name.'); return; }
    if (await tell(post('/api/apps', { name: n, template: tpl }))) { chosen.value = n; setName(''); }
  };
  return html`<form class="new-app" onSubmit=${make}><h3>New extension</h3>
    <button type="button" class="btn main" onClick=${() => compose('Build an extension that ')}>Ask the agent to build one</button>
    <input class="field" aria-label="Name of the extension" placeholder="Or a name, to write it yourself" value=${name} onInput=${(e: any) => setName(e.target.value)}/>
    <div class="row"><select class="field" aria-label="Start from" value=${tpl} onChange=${(e: any) => setTpl(e.target.value)}>${extInfo.value.templates.map((t) => html`<option key=${t} value=${t}>${TEMPLATE[t] || t}</option>`)}</select><button class="btn">Create</button></div></form>`;
}

function Detail({ x }: { x: Ext }) {
  const app = x.kind === 'app', n = x.name, on = x.state === 'on';
  const enable = (value: boolean, trust = false) => tell(post(`/api/ext/${n}/enable`, { on: value, trust }));
  const facts: [string, any][] = [
    ...x.components.map((c): [string, any] => [c.slot || 'replaces', html`${c.title}${c.match ? ' for ' + c.match.join(', ') : c.replaces ? ': ' + c.replaces : ''} ${c.slot === 'panel' && on && html`<button class="link" onClick=${() => openPanel(`${n}/${c.id}`)}>open</button>`}`]),
    ...x.themes.map((t): [string, any] => ['theme', t.name]), ...x.commands.map((c): [string, any] => ['command', html`<code>/${c.name}</code> ${c.description}`]),
    ...x.tools.map((t): [string, any] => ['agent tool', html`<code>${n}_${t}</code>`]), ...(x.process ? [['process', x.pid ? `running (${x.pid})` : 'not running'] as [string, any]] : []),
  ];
  return html`<div class="ext-main"><h2>${n}</h2><p>${x.description || 'No description.'}</p>
    ${x.errors.map((e) => html`<pre class="bad" key=${e}>${e}</pre>`)}
    ${Object.entries(x.reports).filter(([, r]) => !r.ok).map(([c, r]) => html`<pre class="bad" key=${c}>${c}: ${r.message}</pre>`)}
    <div class="row wrap">
      ${app && (x.state === 'closed' || x.state === 'waiting') && html`<button class="btn main" onClick=${() => tell(post(`/api/apps/${n}/open`))}>Open</button>`}
      ${app && on && html`<button class="btn main" onClick=${async () => { if (await tell(post(`/api/apps/${n}/keep`))) toast(`Kept. ${n} is installed now.`); }}><${Icon} name="bookmark" size=${14}/> Keep</button>`}
      ${x.state === 'untrusted' && html`<button class="btn main" onClick=${() => enable(true, true)}>Trust and turn on</button>`}
      ${x.state === 'disabled' && html`<button class="btn main" onClick=${() => enable(true)}>Turn on</button>`}
      ${stopped(x) && html`<button class="btn main" onClick=${() => tell(post(`/api/ext/${n}/reload`))}><${Icon} name="refresh" size=${14}/> Start again</button>`}
      ${app && outdated(n) && html`<button class="btn" onClick=${() => update(n)}><${Icon} name="download" size=${14}/> Update</button>`}
      <button class="btn" onClick=${() => edit(n)}><${Icon} name="edit" size=${14}/> Source</button>
      ${on && html`<button class="btn" onClick=${async () => { if (app ? await tell(post(`/api/apps/${n}/close`)) : await enable(false)) layoutHook.apply(x.components.filter((c) => c.slot === 'panel').map((c) => ({ op: 'close', panel: `${n}/${c.id}` }))); }}>${app ? 'Close' : 'Turn off'}</button>`}
      ${app && html`<button class="btn quiet" onClick=${async () => { if (await ask({ title: `Delete ${n}?`, text: 'Its folder moves to apps/.trash. What it saved stays.', ok: 'Delete', danger: true }) && await tell(api(`/api/apps/${n}`, { method: 'DELETE' }))) toast(`${n} moved to apps/.trash.`); }}><${Icon} name="trash" size=${14}/> Delete</button>`}</div>
    ${app && outdated(n) && html`<p class="muted">Update available: a newer version came with Mux. This copy stays until you update it.</p>`}
    ${x.state === 'untrusted' && html`<p class="muted">It runs code on this computer. Trust it only if you know where it comes from.</p>${x.program && html`<pre>${x.program}</pre>`}<${Access} kind="configExposed"/>`}
    ${x.css.length > 0 && x.api !== 1 && html`<p class="muted">Its stylesheet was written for the classic page and is not used here.</p>`}
    ${facts.length > 0 && html`<dl>${facts.map(([k, v], i) => html`<dt key=${'t' + i}>${k}</dt><dd key=${'d' + i}>${v}</dd>`)}</dl>`}
    ${x.log.length > 0 && html`<h3>Process output</h3><pre>${x.log.join('\n')}</pre>`}</div>`;
}

/** Says in one line that the agent cannot build or open extensions, and does what `/extensions on` does. Nothing is added unasked. */
const said = signal('');
function TurnOn() {
  const [busy, setBusy] = useState(false), off = !extInfo.value.enabled, agent: string = cur().info.value.agent || '', allowed = config.value.serve?.accessFromPage !== false;
  if (!extInfo.value.ready || (!off && !extInfo.value.without.includes(agent))) return said.value ? html`<p class="ext-tell" role="status">${said.value}</p>` : null;
  const on = async () => { setBusy(true); const r = await tell(post('/api/extensions-on', agent ? { agent } : {})); if (r) { said.value = r.message; await refreshExts(); } setBusy(false); };
  return html`<div class="ext-tell" role="status"><span class="grow">${off ? 'Extensions are off. They add panels, tools, commands and looks, and the agent can write new ones for you.'
    : `${agent} has no tools for extensions, so it cannot build or open them for you.`}${!allowed && html` This server is reachable without sign-in, so the page may not change it: type <code>/extensions on</code> on the computer that runs Mux.`}</span>
    ${allowed && html`<button class="btn main" disabled=${busy} onClick=${on}>${off ? 'Turn them on' : 'Give it the tools'}</button>`}</div>`;
}

export function Extensions() {
  const list = exts.value, x = list.find((e) => e.name === chosen.value) || list.find(isOpen) || list.find((e) => !included(e)) || list[0];
  if (extInfo.value.ready && !extInfo.value.enabled) return html`<div class="pad scroll"><h2>Extensions</h2><${TurnOn}/></div>`;
  const group = (title: string, l: Ext[], none: string) => {
    return html`<h3>${title}</h3>${l.length ? html`<ul class="ext-list">${l.map((e) => html`<li key=${e.name}><button aria-current=${e === x} onClick=${(ev: any) => { chosen.value = e.name; const main = ev.currentTarget.closest('.ext').querySelector('.ext-main'); if (main.offsetLeft < 40) requestAnimationFrame(() => main.scrollIntoView({ block: 'start', behavior: 'smooth' })); }}><span class=${'mark ' + (failing(e) ? 'bad' : e.state === 'on' ? 'ok' : e.state === 'waiting' ? 'wait' : '')}></span><b class="marked">${e.name}</b><small>${stopped(e) ? 'Stopped' : outdated(e.name) ? 'Update available' : STATE[e.state] || e.state}</small></button></li>`)}</ul>` : html`<p class="muted">${none}</p>`}`;
  };
  return html`<div class="ext scroll"><${TurnOn}/><div class="ext-side">${group('Open now', list.filter(isOpen), 'None. Installed ones work without being opened.')}${group('Installed', list.filter((e) => !isOpen(e) && !included(e)), 'None yet.')}<${Gallery}/><${NewExtension}/></div>
    ${x ? html`<${Detail} key=${x.name} x=${x}/>` : html`<div class="ext-main"><h2>Nothing here yet</h2><p>Ask the agent for the view you are missing. It writes an extension and opens it as a panel.</p><p class="muted">An extension can also replace these parts: ${partNames().join(', ')}.</p></div>`}</div>`;
}

/** The sources being edited. This lives outside the panel, so closing it or going to another file loses nothing. */
interface Edit { text: string; saved: string; undo: string[]; stale: boolean; busy: boolean }
const edits = new Map<string, Edit>(), edited = signal(0);
const fileUrl = (name: string, path: string) => `/api/ext/${name}/file?path=${encodeURIComponent(path)}`;
const onDisk = async (url: string): Promise<string> => { const t = await api(url); return typeof t === 'string' ? t : JSON.stringify(t, null, 2); };
const dirty = (d?: Edit) => !!d && d.text !== d.saved;
addEventListener('beforeunload', (e) => { if ([...edits.values()].some(dirty)) e.preventDefault(); });
async function loadSource(url: string, discard = false) {
  const was = edits.get(url), saved = was?.saved, disk = await onDisk(url), d = edits.get(url);
  if (d !== was || d?.saved !== saved || d?.busy) return;            // saved meanwhile: this answer is older
  if (d && dirty(d) && !discard) d.stale = disk !== d.saved && disk !== d.text;
  else edits.set(url, { text: disk, saved: disk, undo: d?.undo || [], stale: false, busy: false });
  edited.value++;
}
/** Save. Unless forced, the disk is read first: the agent edits these files too, and its change is not overwritten. */
async function saveSource(url: string, force = false): Promise<boolean> {
  const d = edits.get(url);
  if (!d || d.busy || (!dirty(d) && !force)) return false;
  const text = d.text;
  d.busy = true;
  try {
    if (!force) { const disk = await onDisk(url); if (disk !== d.saved && disk !== text) { d.stale = true; return false; } }
    await api(url, { method: 'PUT', body: text });
    d.undo.push(d.saved); d.saved = text; d.stale = false;
    return true;
  } catch (e: any) { toast(e.message); return false; } finally { d.busy = false; edited.value++; }
}
async function undoSave(url: string) {
  const d = edits.get(url), text = d?.undo.pop();
  if (!d || text === undefined) return;
  d.text = text;
  if (await saveSource(url)) d.undo.pop(); else { d.undo.push(text); d.text = d.saved; await loadSource(url).catch((e) => toast(e.message)); } // changed on disk: show that
  edited.value++;
}

export function Source() {
  const e = editing.value, x = e && exts.value.find((i) => i.name === e.name), [files, setFiles] = useState<string[]>([]);
  edited.value;
  const path = e?.path && files.includes(e.path) ? e.path : files.find((f) => f.endsWith('.js')) || files[0];
  const url = e && path ? fileUrl(e.name, path) : '', d = edits.get(url), error = (er: any) => toast(er.message);
  useEffect(() => { let live = true; setFiles([]); if (e) api(`/api/ext/${e.name}/files`).then((l) => live && setFiles(l.filter((f: string) => /\.(m?js|css|json|py|md|txt|html|svg|sh|toml|ya?ml)$/i.test(f)).slice(0, 60)), error); return () => { live = false; }; }, [e?.name]);
  useEffect(() => { if (url) loadSource(url).catch(error); }, [url, x?.rev]);
  if (!x || !e) return html`<div class="blank"><p>Pick something to edit in Extensions.</p><div class="row"><button class="btn" onClick=${() => openPanel('extensions')}>Open extensions</button></div></div>`;
  const bad = Object.values(x.reports).find((r) => !r.ok)?.message || x.errors[0];
  const type = (text: string) => { if (d) { d.text = text; edited.value++; } };
  const key = (k: any) => {
    if ((k.ctrlKey || k.metaKey) && k.key.toLowerCase() === 's') { k.preventDefault(); void saveSource(url); }
    if (k.key === 'Tab' && !k.shiftKey && d) { k.preventDefault(); k.target.setRangeText('  ', k.target.selectionStart, k.target.selectionEnd, 'end'); type(k.target.value); }
  };
  const reload = async () => { if (await ask({ title: 'Load the file from disk?', text: 'Your changes are thrown away.', ok: 'Load from disk', danger: true })) loadSource(url, true).catch(error); };
  return html`<div class="source"><div class="row wrap bar2"><b>${x.kind === 'app' ? 'apps' : 'extensions'}/${x.name}</b>${files.map((f) => html`<button key=${f} class="chip" aria-pressed=${f === path} onClick=${() => { editing.value = { name: e.name, path: f }; }}>${f}${dirty(edits.get(fileUrl(e.name, f))) ? ' *' : ''}</button>`)}</div>
    ${x.kind !== 'app' && html`<${Access} kind="configExposed"/>`}
    ${d?.stale && html`<div class="ws-conflict" role="alert"><span>The file changed on disk since you opened it. Saving would overwrite that change.</span>
      <div class="row"><button class="btn" onClick=${reload}>Load from disk</button><button class="btn" onClick=${() => saveSource(url, true)}>Overwrite</button></div></div>`}
    <textarea spellcheck="false" aria-label=${'Source of ' + path} readOnly=${!d} placeholder="Loading…" value=${d ? d.text : ''} onInput=${(k: any) => type(k.target.value)} onKeyDown=${key}></textarea>
    ${bad && html`<pre class="bad" role="alert">${bad}</pre>`}
    <div class="row wrap bar2"><button class="btn main" disabled=${!dirty(d)} onClick=${() => saveSource(url)}>Save</button><button class="btn" disabled=${!d?.undo.length || dirty(d)} onClick=${() => undoSave(url)}>Undo last save</button>${dirty(d) && html`<button class="btn quiet" onClick=${reload}>Discard changes</button>`}
      <span class="muted">${!d ? 'Loading…' : dirty(d) ? 'Not saved' : 'Saved. Changes load as soon as you save.'}</span></div></div>`;
}
