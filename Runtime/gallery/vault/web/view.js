import { html, useState, useEffect, useRef, useEvent, useStored, Markdown, Icon } from 'mux';

// The shared renderer only makes http and mail links, so note links use a reserved host and are handled here.
const NOTE = 'https://note.invalid/', LINK = /\[\[([^\]|#]+)(#[^\]|]*)?(\|([^\]]*))?\]\]/g;
const linked = (t) => t.replace(LINK, (_, n, __, ___, label) => `[${label || n}](${NOTE}${encodeURIComponent(n.trim()).replace(/[()]/g, (c) => (c === '(' ? '%28' : '%29'))})`);

function View({ host }) {
  const [info, setInfo] = useState(null), [open, setOpen] = useStored(host, 'open', 'Home.md'), [doc, setDoc] = useState(null);
  // What was typed and not saved yet, per note, with the version it was based on. Kept in the browser, so a reload loses nothing.
  const [drafts, setDrafts] = useStored(host, 'drafts', {}), [theirs, setTheirs] = useState(null);
  const [q, setQ] = useState(''), [hits, setHits] = useState(null), [side, setSide] = useState(false), [dir, setDir] = useState(''), [name, setName] = useState(null);
  const id = (note) => `${info?.folder}/${note}`, draft = doc && drafts[id(doc.note)], now = useRef({}), timer = useRef();
  now.current = { doc, draft, folder: info?.folder };
  const fail = (e) => host.toast(e.message);
  const setDraft = (note, d) => setDrafts((all) => { const n = { ...all }; if (d) n[id(note)] = d; else delete n[id(note)]; return n; });
  const show = (i) => { setInfo(i); setHits(null); setQ(''); setDoc(null); setTheirs(null); if (i.notes.length) load(i.notes.find((n) => n === 'Home.md') || i.notes[0]); };
  // The agent, or another page, may have chosen another folder: then its notes are shown.
  const overview = () => host.call('overview').then((i) => (now.current.folder && i.folder !== now.current.folder ? show(i) : setInfo(i)), fail);
  const load = (note) => host.call('read', { note }).then((d) => { setDoc(d); setOpen(d.note); setTheirs(null); }, (e) => { setDoc(null); fail(e); });
  useEffect(() => { overview(); load(open); return () => clearTimeout(timer.current); }, []);
  // The file moved on under an unsaved text: show both, whether it happened now or while the page was closed.
  useEffect(() => { if (draft && doc.version !== draft.version && !theirs) { if (draft.text === doc.text) setDraft(doc.note, null); else setTheirs({ ...doc, by: 'disk' }); } }, [doc, draft]);
  useEvent(host, 'ext:vault/changed', (e) => {
    overview();
    const { doc: d, draft: dr } = now.current;
    if (!d || !e.data.notes.includes(d.note)) return;
    host.call('read', { note: d.note }).then((r) => {
      if (now.current.doc?.note !== r.note || r.version === now.current.doc.version) return;
      if (!dr) { setDoc(r); if (e.data.by !== 'you') host.toast(`${r.note} was changed by ${e.data.by === 'disk' ? 'another program' : e.data.by}. Reloaded.`); }
      else if (r.version !== dr.version) setTheirs({ ...r, by: e.data.by });
    }, () => { if (dr) setTheirs({ note: d.note, text: '', version: '', backlinks: [], gone: true, by: e.data.by }); else setDoc(null); });
  });
  const go = (note) => { setSide(false); load(note); };
  const save = () => { const sent = draft.text; return host.call('write', { note: doc.note, text: sent, version: draft.version }).then((r) => {
    if (r.conflict) { setTheirs({ ...r, by: 'disk' }); return; }
    setTheirs(null); setDoc(r);
    const typed = now.current.draft;                                             // typing went on while it was being saved
    setDraft(r.note, typed && typed.text !== sent ? { text: typed.text, version: r.version } : null);
  }, fail); };
  const click = (e) => { const a = e.target.closest('a'), h = a?.getAttribute('href'); if (h?.startsWith(NOTE)) { e.preventDefault(); go(decodeURIComponent(h.slice(NOTE.length))); } };
  const search = (v) => { setQ(v); clearTimeout(timer.current); if (!v.trim()) { setHits(null); return; } timer.current = setTimeout(() => host.call('search', { query: v }).then((r) => setHits(r.hits), fail), 200); };
  const create = (e) => { e.preventDefault(); const n = name.trim(); if (!n) return;
    host.call('write', { note: n, text: `# ${n.split('/').pop()}\n`, version: '' }).then((r) => { setName(null); setSide(false); setOpen(r.note); setTheirs(null); setDoc(r); overview();
      if (r.conflict) host.toast(`${r.note} already exists.`); else setDraft(r.note, { text: r.text, version: r.version }); }, fail); };
  const choose = (e) => { e.preventDefault(); host.call('folder', { path: dir.trim() }).then((i) => { setDir(''); show(i); }, fail); };
  if (!info) return html`<div class="pad muted">Reading the folder…</div>`;
  const mark = (n) => drafts[id(n)] && html`<small class="vt-unsaved">not saved</small>`;
  return html`<div class=${'vault' + (side ? ' list' : '')}>
    <aside class="vt-side scroll">
      <input class="field" type="search" placeholder="Search notes" aria-label="Search notes" value=${q} onInput=${(e) => search(e.target.value)}/>
      ${!info.exists && html`<p class="vt-unsaved">The folder is not there any more.</p>`}
      <ul>${hits ? (hits.length ? hits.map((h) => html`<li key=${h.note}><button onClick=${() => go(h.note)}><b>${h.note.slice(0, -3)}</b><small>${h.text}</small></button></li>`) : html`<li class="muted">No match.</li>`)
        : info.notes.map((n) => html`<li key=${n}><button class=${doc?.note === n ? 'on' : ''} aria-current=${doc?.note === n} onClick=${() => go(n)}><span class="marked">${n.slice(0, -3)}</span>${mark(n)}</button></li>`)}</ul>
      ${name === null ? html`<button class="btn" onClick=${() => setName('')}><${Icon} name="plus"/> New note</button>`
        : html`<form onSubmit=${create}><input class="field" autofocus aria-label="Name of the new note" placeholder="Name" value=${name} onInput=${(e) => setName(e.target.value)} onKeyDown=${(e) => e.key === 'Escape' && setName(null)}/><button class="btn">Create</button></form>`}
      <details><summary class="muted">Folder</summary><small>${info.sample ? 'These are sample notes.' : info.folder}</small>
        <form onSubmit=${choose}><input class="field" placeholder="Full path (empty: samples)" aria-label="Notes folder" value=${dir} onInput=${(e) => setDir(e.target.value)}/><button class="btn">Use</button></form></details>
    </aside>
    <section class="vt-main">
      <div class="row wrap vt-bar"><button class="btn vt-toggle" onClick=${() => setSide(!side)}><${Icon} name="book"/> Notes</button><b class="grow">${doc ? doc.note.slice(0, -3) : 'No note'}</b>
        ${doc && (!draft ? html`<button class="btn" disabled=${doc.readonly} title=${doc.readonly ? 'This note is not UTF-8 text' : ''} onClick=${() => setDraft(doc.note, { text: doc.text, version: doc.version })}>Edit</button>`
          : html`${draft.text !== doc.text && html`<small class="vt-unsaved">not saved</small>`}<button class="btn main" disabled=${draft.text === doc.text || !!theirs} onClick=${save}>Save</button><button class="btn quiet" onClick=${() => { if (draft.text === doc.text || confirm('Drop what you typed?')) { setDraft(doc.note, null); setTheirs(null); load(doc.note); } }}>Cancel</button>`)}</div>
      ${draft && theirs && html`<div class="vt-conflict" role="alert"><b>${theirs.by === 'the agent' ? 'The agent' : 'Another program'} ${theirs.gone ? 'deleted' : 'changed'} this note while you were editing. Nothing was overwritten.</b>
        ${!theirs.gone && html`<small>${theirs.by === 'the agent' ? 'The version of the agent' : 'The version on disk'}</small><pre>${theirs.text}</pre>`}<div class="row wrap">
        ${!theirs.gone && html`<button class="btn" onClick=${() => { setDoc(theirs); setDraft(doc.note, { text: theirs.text, version: theirs.version }); setTheirs(null); }}>Drop mine, use this version</button>`}
        <button class="btn" onClick=${() => { setDoc({ ...theirs, note: doc.note }); setDraft(doc.note, { text: draft.text, version: theirs.version }); setTheirs(null); host.toast('Your text is kept. Save it to replace the version on disk.'); }}>Keep mine, then Save replaces it</button></div></div><small class="vt-mine">Your text, not saved</small>`}
      ${!draft ? html`<div class="vt-read scroll" onClick=${click}>${doc && html`<${Markdown} text=${linked(doc.text)}/>`}
          ${doc?.backlinks.length > 0 && html`<div class="vt-back"><small>Linked from</small>${doc.backlinks.map((n) => html`<button class="chip" key=${n} onClick=${() => go(n)}>${n.slice(0, -3)}</button>`)}</div>`}</div>`
        : html`<textarea class="vt-edit" aria-label="Note text" spellcheck=${false} value=${draft.text} onInput=${(e) => setDraft(doc.note, { text: e.target.value, version: draft.version })}
            onKeyDown=${(e) => { if ((e.ctrlKey || e.metaKey) && e.key === 's') { e.preventDefault(); if (draft.text !== doc.text && !theirs) save(); } }}></textarea>`}
    </section></div>`;
}
export default { component: View };
