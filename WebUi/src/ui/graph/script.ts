// A dynamic run's driver script: the code editor shipped with serve, or a plain text box when it cannot load.
import { html, signal, useEffect, useRef, useState } from 'mux';
import { ask } from '../pop.js';
import { api } from '../../api.js';
import { current } from '../../app.js';

export const scriptRun = signal('');

let editor: Promise<any> | null = null;
function monaco(): Promise<any> {
  const w = window as any;
  return editor || (editor = new Promise((done, fail) => {
    const load = () => { w.require.config({ paths: { vs: '/monaco/vs' } }); w.require(['vs/editor/editor.main'], () => done(w.monaco), fail); };
    if (w.monaco?.editor) return done(w.monaco);
    if (w.require) return load();
    const s = document.createElement('script');
    s.src = '/monaco/vs/loader.js';
    s.onload = load;
    s.onerror = fail;
    document.head.appendChild(s);
  }).catch((e) => { editor = null; throw e; }));
}

export function ScriptEditor({ run, rerun }: { run: string; rerun: () => void }) {
  const dialog = useRef<any>(null), host = useRef<any>(null), ed = useRef<any>(null), saved = useRef('');
  const [note, set] = useState<{ text: string; bad?: boolean }>({ text: 'Loading…' });
  const [plain, setPlain] = useState<string | null>(null), thread = current.peek();
  const value = (): string => (ed.current ? ed.current.getValue() : dialog.current.querySelector('textarea')?.value ?? saved.current);
  const close = async () => { if (value() !== saved.current && !await ask({ title: 'Discard the changes?', text: 'This script has changes that are not saved.', ok: 'Discard', danger: true })) return; scriptRun.value = ''; };
  const path = `/api/workflows/${encodeURIComponent(run)}`;
  const save = async () => {
    set({ text: 'Saving…' });
    try { const text = value(); await api(path + '/script', { method: 'PUT', json: { script: text } }, thread); saved.current = text; set({ text: 'Saved.' }); return true; }
    catch (e: any) { set({ text: e.message, bad: true }); return false; }
  };
  const saveRun = async () => {
    if (!(await save())) return;
    try { await api(path + '/rerun', { json: {} }, thread); scriptRun.value = ''; rerun(); } catch (e: any) { set({ text: 'Re-run failed: ' + e.message, bad: true }); }
  };
  useEffect(() => {
    let gone = false;
    dialog.current.showModal();
    void (async () => {
      let text = '';
      try { text = (await api(path + '/script', {}, thread)).script || ''; set({ text: '' }); }
      catch (e: any) { text = '# ' + e.message; set({ text: e.message, bad: true }); }
      saved.current = text;
      try {
        const m = await monaco();
        if (gone) return;
        ed.current = m.editor.create(host.current, { value: text, language: 'python', automaticLayout: true, theme: document.documentElement.dataset.scheme === 'dark' ? 'vs-dark' : 'vs', fontSize: 13, scrollBeyondLastLine: false, minimap: { enabled: innerWidth > 760 } });
        saved.current = ed.current.getValue();
        // The editor keeps Escape to itself; close when none of its own popups or selections wants it.
        ed.current.addCommand(m.KeyCode.Escape, close, '!suggestWidgetVisible && !findWidgetVisible && !editorHasSelection && !parameterHintsVisible && !renameInputVisible');
      } catch { if (!gone) setPlain(text); }
    })();
    return () => { gone = true; ed.current?.dispose(); ed.current = null; };
  }, [run]);
  return html`<dialog class="g-script" ref=${dialog} aria-label="Driver script" onCancel=${(e: any) => { e.preventDefault(); close(); }}
      onKeyDown=${(e: any) => { e.stopPropagation(); if ((e.ctrlKey || e.metaKey) && e.code === 'KeyS') { e.preventDefault(); void save(); } }}>
    <div class="g-bar"><b>Driver script</b><small class="grow g-run-id">${run}</small><small class=${note.bad ? 'error' : ''} role="status">${note.text}</small>
      <button class="btn" title="Ctrl+S" onClick=${save}>Save</button><button class="btn" onClick=${saveRun}>Save and re-run</button><button class="btn quiet" onClick=${close}>Close</button></div>
    ${plain === null ? html`<div class="g-host" ref=${host}></div>` : html`<textarea class="g-host" spellcheck=${false} aria-label="Driver script">${plain}</textarea>`}</dialog>`;
}
