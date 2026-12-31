// Config.json and Swarm.json, edited as text through /api/config-files (only with serve.configExposed).
import { html, useEffect, useState } from 'mux';
import { ask } from './pop.js';
import { api } from '../api.js';
import { config, toast } from '../app.js';
import { Access } from './access.js';

const FILES: [string, string][] = [['config', 'Config.json'], ['swarm', 'Swarm.json']];
/** Unsaved text per file, so leaving the panel or changing file loses nothing. */
const drafts: Record<string, { text: string; saved: string }> = {};
addEventListener('beforeunload', (e) => { if (Object.values(drafts).some((d) => d.text !== d.saved)) e.preventDefault(); });

const problem = (text: string) => { try { JSON.parse(text.replace(/^\uFEFF/, '')); return ''; } catch (e: any) { return String(e.message); } };

export function ConfigEditor() {
  const [which, setWhich] = useState('config'), [, redraw] = useState(0), [busy, setBusy] = useState(false), [note, setNote] = useState('');
  const exposed = !!config.value.serve?.configExposed, d = drafts[which];
  const load = async (keep: boolean) => {
    if (keep && drafts[which] && drafts[which].text !== drafts[which].saved) return;
    try {
      const r = await api('/api/config-files/' + which);
      drafts[which] = { text: r.content, saved: r.content };
      setNote(r.exists ? '' : 'This file does not exist yet. Saving creates it.');
      redraw((n) => n + 1);
    } catch (e: any) { setNote(e.message); }
  };
  useEffect(() => { setNote(''); if (exposed) void load(true); }, [which, exposed]);
  if (!exposed) return html`<div class="cfg"><p class="set-hint">Editing the configuration files from the browser is off.</p><${Access} kind="configExposed"/></div>`;
  const dirty = !!d && d.text !== d.saved, bad = d ? problem(d.text) : '';
  const save = async () => {
    if (!d || !dirty || bad || busy) return;
    setBusy(true);
    const content = d.text;
    try {
      // The model menu, commands and other pages write this file too: their changes must not go unseen.
      const disk = await api('/api/config-files/' + which);
      if (disk.content !== d.saved && !await ask({ title: 'Overwrite the newer file?', text: 'The file was changed since it was opened here, by a setting, a command or by hand. Saving replaces those changes with your text. To see them, keep your text somewhere and press Reload.', ok: 'Overwrite', danger: true })) {
        setNote('Not saved: the file on disk is newer.'); setBusy(false);
        return;
      }
      const r = await api('/api/config-files/' + which, { method: 'PUT', json: { content } });
      d.saved = content; setNote(r.note || 'Saved.'); toast(FILES.find((f) => f[0] === which)![1] + ' saved.');
    } catch (e: any) { setNote('Not saved: ' + e.message); }
    setBusy(false);
  };
  const edit = (text: string) => { d.text = text; setNote(''); redraw((n) => n + 1); };
  return html`<div class="cfg">
    <div class="row wrap"><div class="seg" role="group" aria-label="File">${FILES.map(([v, t]) => html`<button key=${v} type="button" aria-pressed=${which === v} onClick=${() => setWhich(v)}>${t}${drafts[v] && drafts[v].text !== drafts[v].saved ? ' *' : ''}</button>`)}</div>
      <span class="grow"></span>
      <button type="button" class="btn quiet" disabled=${!d} onClick=${() => edit(JSON.stringify(JSON.parse(d.text.replace(/^\uFEFF/, '')), null, 2))} hidden=${!!bad}>Format</button>
      <button type="button" class="btn" disabled=${!d} onClick=${async () => { if (!dirty || await ask({ title: 'Discard your changes?', text: 'The file is read again from disk.', ok: 'Discard', danger: true })) void load(false); }}>Reload</button>
      <button type="button" class="btn main" disabled=${!dirty || !!bad || busy} onClick=${save}>Save</button></div>
    <textarea class="cfg-text" aria-label=${which === 'config' ? 'Config.json' : 'Swarm.json'} spellcheck=${false} value=${d ? d.text : ''} placeholder="Loading…" readOnly=${!d}
      onInput=${(e: any) => edit(e.target.value)} onKeyDown=${(e: any) => { if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') { e.preventDefault(); void save(); } }}></textarea>
    <p class=${'set-hint' + (bad || note.startsWith('Not saved') ? ' bad' : '')} role="status">${bad ? 'Not valid JSON: ' + bad : note || (dirty ? 'Unsaved changes. Ctrl+S saves.' : 'Saved text. Some changes take effect after a restart.')}</p></div>`;
}
