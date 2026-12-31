// Config.json and Swarm.json, edited as text through /api/config-files (only with serve.configExposed).
import { html, useEffect, useState } from 'mux';
import { ask } from './pop.js';
import { api } from '../api.js';
import { config, toast } from '../app.js';
import { Access } from './access.js';

const FILES: [string, string][] = [['config', 'Config.json'], ['swarm', 'Swarm.json']];
/** Unsaved text per file, so leaving the panel or changing file loses nothing. */
const drafts: Record<string, { text: string; saved: string; stale?: boolean }> = {};
addEventListener('beforeunload', (e) => { if (Object.values(drafts).some((d) => d.text !== d.saved)) e.preventDefault(); });

const problem = (text: string) => { try { JSON.parse(text.replace(/^\uFEFF/, '')); return ''; } catch (e: any) { return String(e.message); } };

export function ConfigEditor() {
  const [which, setWhich] = useState('config'), [, redraw] = useState(0), [busy, setBusy] = useState(false), [note, setNote] = useState('');
  const exposed = !!config.value.serve?.configExposed, d = drafts[which];
  const load = async (keep: boolean) => {
    try {
      const r = await api('/api/config-files/' + which), old = drafts[which];
      if (keep && old && old.text !== old.saved) { old.stale = r.content !== old.saved && r.content !== old.text; redraw((n) => n + 1); return; }
      drafts[which] = { text: r.content, saved: r.content };
      setNote(r.exists ? '' : 'This file does not exist yet. Saving creates it.');
      redraw((n) => n + 1);
    } catch (e: any) { setNote(e.message); }
  };
  useEffect(() => { setNote(''); if (exposed) void load(true); }, [which, exposed]);
  if (!exposed) return html`<div class="cfg"><p class="set-hint">Editing the configuration files from the browser is off.</p><${Access} kind="configExposed"/></div>`;
  const dirty = !!d && d.text !== d.saved, bad = d ? problem(d.text) : '';
  const save = async (force = false) => {
    if (!d || (!dirty && !force) || bad || busy) return;
    setBusy(true);
    const content = d.text;
    try {
      // Mux writes these files too (model, trust, triggers): what changed since they were read is not overwritten unasked.
      const disk = force ? d.saved : (await api('/api/config-files/' + which)).content;
      if (disk !== d.saved && disk !== content) { d.stale = true; setBusy(false); return; }
      const r = await api('/api/config-files/' + which, { method: 'PUT', json: { content } });
      d.saved = content; d.stale = false; setNote(r.note || 'Saved.'); toast(FILES.find((f) => f[0] === which)![1] + ' saved.');
    } catch (e: any) { setNote('Not saved: ' + e.message); }
    setBusy(false);
  };
  const edit = (text: string) => { d.text = text; setNote(''); redraw((n) => n + 1); };
  return html`<div class="cfg">
    <div class="row wrap"><div class="seg" role="group" aria-label="File">${FILES.map(([v, t]) => html`<button key=${v} type="button" aria-pressed=${which === v} onClick=${() => setWhich(v)}>${t}${drafts[v] && drafts[v].text !== drafts[v].saved ? ' *' : ''}</button>`)}</div>
      <span class="grow"></span>
      <button type="button" class="btn quiet" disabled=${!d} onClick=${() => edit(JSON.stringify(JSON.parse(d.text.replace(/^\uFEFF/, '')), null, 2))} hidden=${!!bad}>Format</button>
      <button type="button" class="btn" disabled=${!d} onClick=${async () => { if (!dirty || await ask({ title: 'Discard your changes?', text: 'The file is read again from disk.', ok: 'Discard', danger: true })) void load(false); }}>Reload</button>
      <button type="button" class="btn main" disabled=${!dirty || !!bad || busy} onClick=${() => save()}>Save</button></div>
    ${d?.stale && html`<div class="ws-conflict" role="alert"><span>This file changed on disk since you opened it, for example by a model change. Saving would undo that.</span>
      <div class="row"><button type="button" class="btn" onClick=${async () => { if (await ask({ title: 'Load the file from disk?', text: 'Your changes are thrown away.', ok: 'Load from disk', danger: true })) void load(false); }}>Load from disk</button>
        <button type="button" class="btn" disabled=${!!bad || busy} onClick=${() => save(true)}>Overwrite</button></div></div>`}
    <textarea class="cfg-text" aria-label=${which === 'config' ? 'Config.json' : 'Swarm.json'} spellcheck=${false} value=${d ? d.text : ''} placeholder="Loading…" readOnly=${!d}
      onInput=${(e: any) => edit(e.target.value)} onKeyDown=${(e: any) => { if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') { e.preventDefault(); void save(); } }}></textarea>
    <p class=${'set-hint' + (bad || note.startsWith('Not saved') ? ' bad' : '')} role="status">${bad ? 'Not valid JSON: ' + bad : note || (dirty ? 'Unsaved changes. Ctrl+S saves.' : 'Saved text. Some changes take effect after a restart.')}</p></div>`;
}
