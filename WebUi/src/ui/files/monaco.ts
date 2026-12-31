// The code editor (Monaco, served from /monaco). One editor and one model per file, kept outside the panel so that
// cursor, scroll and undo history survive moving or closing it. Everything loads from this server: no eval, and the
// worker is a blob that imports the served script, which the page's content policy allows.
import { effect } from 'mux';
import { pref } from '../../prefs.js';
import { scheme } from '../look.js';
import { edited, save, type Doc } from './docs.js';

let loading: Promise<any> | null = null;
export function loadMonaco(): Promise<any> {
  if (loading) return loading;
  loading = new Promise((resolve, reject) => {
    const w = window as any, s = document.createElement('script');
    s.src = '/monaco/vs/loader.js';
    s.onload = () => {
      w.require.config({ paths: { vs: '/monaco/vs' } });
      w.MonacoEnvironment = {
        getWorkerUrl: () => URL.createObjectURL(new Blob([`self.MonacoEnvironment={baseUrl:'${location.origin}/monaco/'};importScripts('${location.origin}/monaco/vs/base/worker/workerMain.js');`], { type: 'text/javascript' })),
      };
      w.require(['vs/editor/editor.main'], () => { watchTheme(w.monaco); resolve(w.monaco); }, fail);
    };
    const fail = () => { loading = null; s.remove(); reject(new Error('The editor files could not be loaded (/monaco/vs/loader.js).')); };
    s.onerror = fail;
    document.head.appendChild(s);
  });
  return loading;
}

/** Any CSS colour of the page as #rrggbb[aa], which is what the editor takes. */
function hex(css: string): string {
  const c = document.createElement('canvas');
  c.width = c.height = 1;
  const g = c.getContext('2d', { willReadFrequently: true })!;
  g.fillStyle = css;
  g.fillRect(0, 0, 1, 1);
  const [r, gr, b, a] = g.getImageData(0, 0, 1, 1).data;
  return '#' + [r, gr, b, ...(a < 255 ? [a] : [])].map((x) => x.toString(16).padStart(2, '0')).join('');
}
let applied = '';
function applyTheme(monaco: any) {
  const want = pref<string>('editorTheme');
  if (want === 'vs' || want === 'vs-dark') { if (applied !== want) { applied = want; monaco.editor.setTheme(want); } return; }
  const root = getComputedStyle(document.documentElement), v = (n: string, f: string) => hex(root.getPropertyValue(n).trim() || f);
  const bg = v('--card', '#ffffff'), text = v('--text', '#222222'), accent = v('--accent', '#1f3a5f'), muted = v('--muted', '#777777'), edge = v('--border', '#cccccc');
  const dark = parseInt(bg.slice(1, 3), 16) * 0.21 + parseInt(bg.slice(3, 5), 16) * 0.72 + parseInt(bg.slice(5, 7), 16) * 0.07 < 128;
  // Applying a theme writes a style into the page, which the watcher below sees: only a change of colour counts.
  const key = [bg, text, accent, muted, edge].join();
  if (applied === key) return;
  applied = key;
  monaco.editor.defineTheme('mux-app', {
    base: dark ? 'vs-dark' : 'vs', inherit: true, rules: [],
    colors: {
      'editor.background': bg, 'editor.foreground': text, 'editorLineNumber.foreground': muted, 'editorLineNumber.activeForeground': accent, 'editorCursor.foreground': accent,
      'editor.selectionBackground': accent.slice(0, 7) + '44', 'editor.lineHighlightBackground': dark ? '#ffffff0a' : '#0000000a', 'editorIndentGuide.background1': edge, 'editorGutter.background': bg, 'minimap.background': bg,
    },
  });
  monaco.editor.setTheme('mux-app');
}
function watchTheme(monaco: any) {
  const later = () => requestAnimationFrame(() => applyTheme(monaco));
  effect(() => { pref('editorTheme'); scheme.value; later(); });
  // Theme and system changes arrive as attributes or styles on the page.
  new MutationObserver(later).observe(document.documentElement, { attributes: true, attributeFilter: ['data-scheme', 'data-theme', 'style'] });
  new MutationObserver(later).observe(document.head, { childList: true, subtree: true, characterData: true });
}

const LANG: Record<string, string> = {
  js: 'javascript', mjs: 'javascript', cjs: 'javascript', jsx: 'javascript', ts: 'typescript', tsx: 'typescript', json: 'json', html: 'html', htm: 'html', css: 'css', scss: 'scss', less: 'less',
  md: 'markdown', markdown: 'markdown', py: 'python', cs: 'csharp', java: 'java', c: 'c', h: 'c', cpp: 'cpp', hpp: 'cpp', cc: 'cpp', go: 'go', rs: 'rust', rb: 'ruby', php: 'php', sh: 'shell', bash: 'shell',
  ps1: 'powershell', yaml: 'yaml', yml: 'yaml', toml: 'ini', ini: 'ini', cfg: 'ini', conf: 'ini', xml: 'xml', svg: 'xml', csproj: 'xml', sql: 'sql', dockerfile: 'dockerfile',
};
const langFor = (name: string) => LANG[name.toLowerCase().split('.').pop() || ''] || 'plaintext';

const models = new Map<string, { model: any; view: any }>();
let box: HTMLDivElement | null = null, editor: any = null, shown: Doc | null = null, setting = false;
let diff: any = null, diffBox: HTMLDivElement | null = null, original: any = null;

const options = () => ({ automaticLayout: true, fontSize: 13, minimap: { enabled: innerWidth > 1100 }, scrollBeyondLastLine: false, fontFamily: 'JetBrains Mono, Cascadia Code, Consolas, monospace', fixedOverflowWidgets: true });

function modelFor(monaco: any, d: Doc) {
  let m = models.get(d.id);
  if (!m) {
    const model = monaco.editor.createModel(d.text || '', langFor(d.name));
    model.onDidChangeContent(() => { const now = shownDoc(d.id); if (!setting && now) edited(now, model.getValue()); });
    m = { model, view: null };
    models.set(d.id, m);
  } else if (m.model.getValue() !== (d.text || '')) {
    // The disk changed or the edit was thrown away (typing keeps both equal).
    setting = true; m.model.setValue(d.text || ''); setting = false;
  }
  docs.set(d.id, d);
  return m;
}
const docs = new Map<string, Doc>();
const shownDoc = (id: string) => docs.get(id);

/** Put the editor for this file into host. */
export async function attach(host: HTMLElement, d: Doc) {
  const monaco = await loadMonaco();
  if (!host.isConnected) return;
  const m = modelFor(monaco, d);
  if (d.compare != null) {
    if (!diff) {
      diffBox = document.createElement('div');
      diffBox.className = 'ed-box';
      diff = monaco.editor.createDiffEditor(diffBox, { ...options(), originalEditable: false, renderSideBySide: true, useInlineViewWhenSpaceIsLimited: true });
    }
    if (diffBox!.parentElement !== host) host.replaceChildren(diffBox!);
    original?.dispose();
    original = monaco.editor.createModel(d.compare, langFor(d.name));
    diff.setModel({ original, modified: m.model });
    diff.updateOptions({ readOnly: !d.editable });
    return;
  }
  if (!editor) {
    box = document.createElement('div');
    box.className = 'ed-box';
    editor = monaco.editor.create(box, { ...options(), model: null });
    editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => { if (shown) void save(shown); });
  }
  if (box!.parentElement !== host) host.replaceChildren(box!);
  if (editor.getModel() !== m.model) {
    const old = shown && models.get(shown.id);
    if (old) old.view = editor.saveViewState();
    editor.setModel(m.model);
    if (m.view) editor.restoreViewState(m.view);
  }
  shown = d;
  editor.updateOptions({ readOnly: !d.editable });
}

export function forget(id: string) {
  const m = models.get(id);
  if (!m) return;
  if (diff?.getModel()?.modified === m.model) diff.setModel(null);
  m.model.dispose();
  models.delete(id);
  docs.delete(id);
  if (shown?.id === id) shown = null;
}
