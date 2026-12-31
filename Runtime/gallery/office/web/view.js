import { html, useState, useEffect, useRef, useEvent, useStored } from 'mux';

// The process names files in its data folder as path?v=version.
const address = (host, u) => { const i = u.lastIndexOf('?'); return host.dataUrl(u.slice(0, i)) + u.slice(i); };
const isSheet = (f) => /\.(fods|ods|xlsx|xls|csv)$/i.test(f), LONG = { timeoutMs: 240000 };

function Chart({ rows }) {
  const num = (c) => +String(c).replace(/,/g, ''), col = rows[1]?.findIndex((c, i) => i && c !== '' && !isNaN(num(c)));
  if (!(col > 0)) return html`<p class="muted">This sheet has no column of numbers to draw.</p>`;
  const data = rows.slice(1, 25).map((r) => [r[0], num(r[col]) || 0]), top = Math.max(...data.map((d) => Math.abs(d[1])), 1);
  return html`<figure class="of-chart"><figcaption>${rows[0][col]} by ${rows[0][0].toLowerCase()}</figcaption>
    <div class="of-bars">${data.map(([l, v], i) => html`<div key=${i} title=${`${l}: ${v}`}><output>${v}</output><i style=${`height:${Math.max(2, 100 * Math.abs(v) / top)}px`}></i><span>${l}</span></div>`)}</div></figure>`;
}

function View({ host }) {
  const [info, setInfo] = useState(null), [stored, setFile] = useStored(host, 'file', 'Sales.fods'), [sheet, setSheet] = useState(null), [dir, setDir] = useState('');
  const [tab, setTab] = useStored(host, 'tab', 'pages'), [wide, setWide] = useStored(host, 'zoom', false);
  const [doc, setDoc] = useState(null), [tbl, setTbl] = useState(null), [busy, setBusy] = useState(0), [error, setError] = useState(''), latest = useRef({});
  const file = info && !info.files.includes(stored) ? info.files[0] : stored, effective = file && isSheet(file) ? tab : 'pages';
  latest.current = { file, sheet, effective };
  const overview = () => host.call('overview').then(setInfo, (e) => setError(e.message));
  const show = () => {
    const { file: f, sheet: s, effective: t } = latest.current, here = () => latest.current.file === f && latest.current.effective === t;
    if (!f) return;
    setError(''); setBusy((n) => n + 1);
    host.call(t === 'pages' ? 'open' : 'table', t === 'pages' ? { file: f } : { file: f, sheet: s }, LONG)
      .then((r) => { if (here()) (t === 'pages' ? setDoc : setTbl)(r); }, (e) => { if (here()) { setDoc(null); setError(e.message); } }).finally(() => setBusy((n) => n - 1));
  };
  useEffect(() => { overview(); }, []);
  useEffect(() => { if (info) show(); }, [!!info, file, effective, sheet]);
  useEvent(host, 'ext:office/changed', (e) => { overview(); if (e.data.names.includes(latest.current.file)) show(); });
  useEvent(host, 'ext:office/status', (e) => setInfo((i) => i && { ...i, ...e.data }));
  useEvent(host, 'ext:office/show', (e) => { setSheet(null); setFile(e.data.file); setTab('pages'); });
  if (!info) return html`<div class="pad muted">${error || 'Starting…'}</div>`;
  const pick = (f) => { if (f === file) return; setSheet(null); setTbl(null); setDoc(null); setFile(f); };
  const cell = (row, col, input) => { const old = tbl.rows[row][col], value = input.value;
    if (value !== old) host.call('cell', { file, sheet: tbl.sheet, row, col, old, value }).then(setTbl, (e) => { host.toast(e.message); input.value = old; show(); }); };
  const choose = (e) => { e.preventDefault(); host.call('folder', { path: dir.trim() }).then((i) => { setInfo(i); setDir(''); setTbl(null); setDoc(null); }, (x) => host.toast(x.message)); };
  return html`<div class="pad scroll office">
    ${!info.program.found && html`<div class="of-off" role="alert"><b>LibreOffice is not installed.</b> <small>${info.program.how}. Install it, or set MUX_BRIDGE_SOFFICE to its program file. Tables of .ods and .fods files still work.</small></div>`}
    ${!info.exists ? html`<div class="of-off" role="alert"><b>The folder ${info.folder} is not there.</b></div>` : !file && html`<p>There are no documents in ${info.folder}.</p>`}
    ${file && html`<div class="row wrap">
      <select class="field of-doc" aria-label="Document" value=${file} onChange=${(e) => pick(e.target.value)}>${info.files.map((f) => html`<option key=${f}>${f}</option>`)}</select>
      ${isSheet(file) && html`<span class="of-tabs">${['pages', 'table', 'chart'].map((t) => html`<button key=${t} class=${'btn' + (effective === t ? ' main' : '')} aria-pressed=${effective === t} onClick=${() => setTab(t)}>${t[0].toUpperCase() + t.slice(1)}</button>`)}</span>`}
      ${effective !== 'pages' && tbl && html`${tbl.sheets.length > 1 && html`<select class="field of-sheet" aria-label="Sheet" value=${tbl.sheet} onChange=${(e) => setSheet(e.target.value)}>${tbl.sheets.map((s) => html`<option key=${s}>${s}</option>`)}</select>`}
        <button class="btn" onClick=${() => host.call('send', { file, sheet: tbl.sheet }).then((r) => { host.toast(`${r.title} is now in ${r.file}, with a chart.`); pick(r.file); }, (e) => host.toast(e.message))}>Put into the report</button>`}
      ${effective === 'pages' && doc && html`<span class="of-end">${doc.pages.length > 0 && html`<button class="btn" aria-pressed=${wide} onClick=${() => setWide(!wide)}>${wide ? 'Whole page' : 'Zoom in'}</button>`}
        <a class="btn" href=${address(host, doc.pdf)} target="_blank" rel="noreferrer">PDF</a></span>`}
      ${busy > 0 && info.busy && html`<span class="muted" role="status">${info.busy}…</span><button class="btn quiet" onClick=${() => host.call('stop')}>Stop</button>`}
    </div>`}
    ${error && (info.program.found || !error.includes('is not installed')) && html`<pre class="of-err" role="alert">${error}</pre>`}
    ${effective === 'table' && tbl && html`<div><div class="table-wrap"><table class="of-table"><tbody>${tbl.rows.map((r, i) => html`<tr key=${i}>${r.map((c, j) => html`<td key=${j}>${tbl.editable
      ? html`<input aria-label=${`row ${i + 1} column ${j + 1}`} value=${c} onChange=${(e) => cell(i, j, e.target)}/>` : c}</td>`)}</tr>`)}</tbody></table></div>
      <small>${tbl.editable ? 'Change a cell and press Enter. The pages and the chart follow.' : tbl.why}${tbl.rows.length >= 200 ? ' These are the first 200 rows.' : ''}</small></div>`}
    ${effective === 'chart' && tbl && html`<${Chart} rows=${tbl.rows}/>`}
    ${effective === 'pages' && doc && (doc.pages.length ? html`<div class=${'of-pages' + (wide ? ' wide' : '')}>${doc.pages.map((p, i) => html`<img key=${p} src=${address(host, p)} alt=${`${doc.file}, page ${i + 1}`}/>`)}${doc.more && html`<small>These are the first ${doc.pages.length} pages; the PDF has all of them.</small>`}</div>`
      : html`<p>Pages need the program pdftoppm, which was not found (${info.pages.how}). The PDF button opens the document.</p>`)}
    <details><summary>Folder</summary><small>${info.sample ? 'These are sample documents.' : info.folder}</small>
      <form class="row" onSubmit=${choose}><input class="field" aria-label="Folder with documents" placeholder="Full path of a folder (empty: the samples)" value=${dir} onInput=${(e) => setDir(e.target.value)}/><button class="btn">Use</button></form></details>
    <details><summary>Terminal</summary><pre class="scroll">${info.program.path ? `${info.program.path}\n(found in ${info.program.how})\n` : ''}${info.log.join('\n')}</pre></details>
  </div>`;
}
export default { component: View };
