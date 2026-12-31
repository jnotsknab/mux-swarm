// The page's copy of the document. Every change is an operation: shown at once, kept in this browser until the process has
// saved it, and sent again after a reload or a crash. A batch has a name, so sending it twice counts once. Text operations
// carry the text they started from, so what someone else wrote into the same box meanwhile stays.
export const uid = (p = 'e') => p + Math.random().toString(36).slice(2, 9);
const CHUNK = 2 * 1024 * 1024, TEXT = ['text', 'notes', 'title'];
const GONE = /no running process|process stopped/;
const sleep = (ms) => new Promise((done) => setTimeout(done, ms));
/** Half of an emoji cannot be saved. */
const whole = (s) => s.replace(/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, '\uFFFD');

/** The one stretch that differs: a.slice(i, j) became the returned text. */
export function span(a, b) {
  const n = Math.min(a.length, b.length);
  let i = 0, e = 0;
  while (i < n && a[i] === b[i]) i++;
  while (e < n - i && a[a.length - 1 - e] === b[b.length - 1 - e]) e++;
  return [i, a.length - e, b.slice(i, b.length - e)];
}
/** I changed `was` to `mine` while it became `now`: keep what both wrote. The same rule is in deck.py. */
export function merge(was, mine, now) {
  if (now === was) return mine;
  if (mine === was || mine === now) return now;
  const [i, j, a] = span(was, mine), [k, m, b] = span(was, now);
  if (j <= k) return was.slice(0, i) + a + was.slice(j, k) + b + was.slice(m);
  if (m <= i) return was.slice(0, k) + b + was.slice(m, i) + a + was.slice(j);
  return was.slice(0, Math.min(i, k)) + b + a + was.slice(Math.max(j, m));
}
function assign(obj, op) {
  const out = { ...obj };
  for (const [k, v] of Object.entries(op.set)) {
    if (v === null) delete out[k];
    else out[k] = typeof v === 'string' && typeof op.was?.[k] === 'string' ? merge(op.was[k], v, out[k] ?? '') : v;
  }
  return out;
}

function applyLocal(doc, op) {
  const pageOf = (id) => doc.pages.findIndex((p) => p.els.some((e) => e.id === id));
  const edit = (i, fn) => { const p = doc.pages[i], els = p.els.slice(); fn(els); doc.pages[i] = { ...p, els }; };
  if (op.t === 'set' || op.t === 'del' || op.t === 'order') {
    const i = pageOf(op.id);
    if (i < 0) return;
    edit(i, (els) => {
      const j = els.findIndex((e) => e.id === op.id);
      if (op.t === 'del') els.splice(j, 1);
      else if (op.t === 'order') els.splice(Math.max(0, Math.min(els.length - 1, op.at)), 0, ...els.splice(j, 1));
      else els[j] = assign(els[j], op);
    });
  } else if (op.t === 'add') {
    const i = doc.pages.findIndex((p) => p.id === op.page);
    if (i >= 0 && pageOf(op.el.id) < 0) edit(i, (els) => els.splice(op.at ?? els.length, 0, op.el));
  } else if (op.t === 'page.add' && op.page) {
    if (!doc.pages.some((p) => p.id === op.page.id)) doc.pages.splice(op.at ?? doc.pages.length, 0, op.page);
  } else if (op.t === 'page.del') {
    if (doc.pages.length > 1) doc.pages = doc.pages.filter((p) => p.id !== op.id);
  } else if (op.t === 'page.move') {
    const i = doc.pages.findIndex((p) => p.id === op.id);
    if (i >= 0) doc.pages.splice(op.at, 0, ...doc.pages.splice(i, 1));
  } else if (op.t === 'page.set') {
    const i = doc.pages.findIndex((p) => p.id === op.id);
    if (i >= 0) doc.pages[i] = assign(doc.pages[i], op);
  } else if (op.t === 'doc.set') Object.assign(doc, assign(doc, op));
}


/** Pictures wait here until they are uploaded: a reload must not lose them. */
const files = (mode, fn) => new Promise((ok, no) => {
  const r = indexedDB.open('mux-studio', 1);
  r.onupgradeneeded = () => r.result.createObjectStore('files');
  r.onerror = () => no(r.error);
  r.onsuccess = () => {
    const db = r.result, t = db.transaction('files', mode), q = fn(t.objectStore('files'));
    t.oncomplete = () => { db.close(); ok(q.result); };
    t.onabort = () => { db.close(); no(t.error); };
  };
});

export function createStore(host) {
  // When the app is loaded again under an open page, the new view takes over from the old one without a gap.
  const live = host.signal('studio.live', null), old = live.peek()?.handOver();
  const client = uid('c'), prefix = `ext.${host.name}.${host.component}.pending.`, subs = new Set();
  const blobs = old?.blobs || new Map(), urls = old?.urls || {}, wanted = new Set(), loose = old?.loose || new Set();
  let base = old?.base || null, rev = old?.rev ?? -1, queue = old?.queue || [], restarts = old?.restarts || 0;
  let sending = false, uploading = false, loading = null, over = false, closing = false, stored = true, failures = 0, timer, slow;
  const s = { doc: old?.doc || null, urls, error: old?.error || '', progress: '', remote: null, late: false, ui: old?.ui || {} };
  live.value = s;
  const tell = () => subs.forEach((f) => f());
  const channel = new BroadcastChannel('mux-studio');
  channel.onmessage = (e) => { if (e.data.ask) channel.postMessage({ here: client }); else alive.add(e.data.here); };
  const alive = new Set();

  function keep() {
    if (over) return;
    if (queue.length) stored = host.state.set('pending.' + client, queue);
    else { stored = true; try { localStorage.removeItem(prefix + client); } catch { /* blocked: nothing was stored */ } }
  }
  const safe = () => stored && !queue.some((q) => q.files?.some((f) => loose.has(f)));
  const leaving = (e) => { if (queue.length && !safe()) e.preventDefault(); };
  addEventListener('beforeunload', leaving);

  /** Changes a closed page could not save any more. Pages that are still open answer and keep theirs. */
  async function adopt() {
    try {
      const keys = Object.keys(localStorage).filter((k) => k.startsWith(prefix) && k !== prefix + client);
      if (!keys.length) return;
      channel.postMessage({ ask: 1 });
      await sleep(250);
      for (const k of keys) {
        if (alive.has(k.slice(prefix.length))) continue;
        queue = [...JSON.parse(localStorage.getItem(k) || '[]').map((q) => ({ ...q, sent: true })), ...queue];
        keep();
        if (stored) localStorage.removeItem(k);
      }
      for (const name of queue.flatMap((q) => q.files || [])) {
        const blob = await files('readonly', (f) => f.get(name)).catch(() => null);
        if (blob) blobs.set(name, blob);
      }
    } catch { /* storage blocked: there is nothing to take over */ }
  }

  /** What the page shows: the saved document with our unsaved changes on top. */
  function show() {
    const doc = { ...base, pages: base.pages.slice() };
    for (const q of queue) for (const op of q.ops) applyLocal(doc, op);
    s.doc = doc;
    clearTimeout(slow);
    if (!queue.length) s.late = false; else if (!s.late) slow = setTimeout(() => { s.late = true; tell(); }, 1500);
    pictures(); tell();
  }
  function patch(c) {
    const have = new Map(base.pages.map((p) => [p.id, p]));
    for (const [id, p] of Object.entries(c.pages)) have.set(id, p);
    if (c.order.some((id) => !have.has(id))) return load();
    base = { title: c.title, theme: c.theme, pages: c.order.map((id) => have.get(id)) }; rev = c.rev;
    show();
  }
  const load = () => (loading ||= read().finally(() => { loading = null; }));
  async function read() {
    try {
      const before = rev, d = await host.call('open');
      if (over) return;
      if (rev !== before && d.rev < rev) return void setTimeout(load);          // something newer arrived meanwhile
      base = { title: d.title, theme: d.theme, pages: d.pages }; rev = d.rev;
      queue = queue.filter((q) => !d.seen.includes(q.id));
      keep(); fine(); show(); pump(); upload();
    } catch (e) { failed(e); }
  }
  const fine = () => { s.error = ''; restarts = failures = 0; };
  function failed(e) {
    if (over) return;
    s.error = e.message; tell();
    if (closing && ++failures > 20) return finish();                            // it stays stored for the next time
    clearTimeout(timer);
    timer = setTimeout(async () => {
      if (GONE.test(e.message) && restarts < 3 && !closing) {
        restarts++;
        try { await host.call('rev'); } catch (again) { if (!over && GONE.test(again.message)) await host.api(`/api/ext/${host.name}/reload`, { method: 'POST' }).catch(() => {}); }
      }
      retry();
    }, 900 + Math.random() * 900);
  }
  function retry() { if (over) return; if (!base) load(); else { pump(); upload(); } if (!queue.length && s.error) s.check(); }

  async function pump() {
    if (sending || over || !base) return;
    // Text does not wait for a picture that is still uploading; changes to that picture do.
    const held = new Set();
    const q = queue.find((c) => { if (c.files?.length) { for (const o of c.ops) held.add(o.el.id); return false; } return !c.ops.some((o) => held.has(o.id)); });
    if (!q) { if (closing && !queue.length) finish(); return; }
    sending = q.sent = true;                                    // from here on it may have arrived, so it never changes again
    try {
      const r = await host.call('ops', { ops: q.ops, key: q.key, client, batch: q.id });
      if (over) return;
      fine();
      if (r.refused.length) host.toast(r.refused[0]);
      const next = r.from === rev;
      if (!next) { await loading; await load(); }                // someone else saved in between: read it all before ours leaves the queue
      if (over) return;
      if (next || !s.error) { queue = queue.filter((x) => x.id !== q.id); keep(); }
      sending = false;
      if (next) patch(r); else show();
      pump();
    } catch (e) { sending = false; failed(e); }
  }

  async function upload() {
    const q = !uploading && !over && queue.find((x) => x.files?.length);
    if (!q) return;
    uploading = true;
    try {
      for (const name of [...q.files]) {
        if (await put(name)) { q.files = q.files.filter((n) => n !== name); keep(); continue; }
        queue = queue.filter((x) => x !== q); keep(); show();
        host.toast('A picture was not uploaded before the page closed and could not be kept. Please add it again.');
        break;
      }
      uploading = false; s.progress = ''; tell(); pump(); upload();
    } catch (e) { uploading = false; s.progress = ''; failed(e); }
  }
  async function put(name) {
    let at = await host.call('asset.size', { name });
    const blob = blobs.get(name);
    if (!at.done && !blob) return false;
    while (!at.done) {
      if (over) throw new Error('handed over');
      s.progress = `Adding picture ${Math.round((at.size / blob.size) * 100)}%`; tell();
      const where = encodeURIComponent(JSON.stringify({ name, offset: at.size, total: blob.size }));
      at = (await host.api(`/api/ext/${host.name}/call?method=asset.put&params=${where}`,
        { method: 'POST', headers: { 'Content-Type': 'application/octet-stream' }, body: blob.slice(at.size, at.size + CHUNK) })).result;
    }
    loose.delete(name); blobs.delete(name);
    files('readwrite', (f) => f.delete(name)).catch(() => {});
    return true;
  }

  /** Where the user is typing, for the view that takes over. Its box may be off the page already, so each box says when it is left. */
  let last = null;
  const place = (n) => ({ name: n.dataset.area, a: n.selectionStart, b: n.selectionEnd, at: Date.now() });
  function caret() {
    const n = document.activeElement;
    if (n?.dataset?.area) s.ui.focus = place(n); else if (last && n === document.body && Date.now() - last.at < 500) s.ui.focus = last;
  }
  function finish() {
    over = true; clearTimeout(timer); clearTimeout(slow); channel.close(); removeEventListener('beforeunload', leaving);
    if (live.peek() === s) live.value = null;
  }

  Object.assign(s, {
    client,
    subscribe(f) { subs.add(f); return () => subs.delete(f); },
    async start() { if (!old) await adopt(); if (base) show(); load(); },
    stop() { if (over) return; caret(); closing = true; if (!queue.length) finish(); },      // what is unsaved is still sent
    handOver() {
      if (!closing) caret();
      try { if (queue.length && stored) localStorage.removeItem(prefix + client); } catch { /* blocked */ }
      finish();
      return { base, rev, queue, blobs, urls, loose, restarts, doc: s.doc, error: s.error, ui: { ...s.ui, kept: s.ui.editing } };
    },
    unsaved: () => queue.length, safe, left(n) { last = place(n); },
    /** ops are shown now; calls with the same key become one undo step and, while unsent, one message. */
    apply(ops, key, names) {
      if (!s.doc || !ops.length) return;
      ops = ops.map((op) => {
        const texts = op.set && TEXT.filter((k) => typeof op.set[k] === 'string');
        if (!texts?.length) return op;
        const now = op.t === 'doc.set' ? s.doc : op.t === 'page.set' ? s.doc.pages.find((p) => p.id === op.id) : s.doc.pages.flatMap((p) => p.els).find((e) => e.id === op.id);
        return { ...op, set: { ...op.set, ...Object.fromEntries(texts.map((k) => [k, whole(op.set[k])])) }, was: Object.fromEntries(texts.map((k) => [k, now?.[k] ?? ''])) };
      });
      const last = queue[queue.length - 1], twin = (op) => op.set && last.ops.find((o) => o.t === op.t && o.id === op.id);
      const joins = key && last?.key === key && !last.sent && ops.every((op) => { const t = twin(op); return !t || !op.was || Object.keys(op.was).every((k) => t.set[k] === undefined || t.set[k] === op.was[k]); });
      if (joins) for (const op of ops) { const t = twin(op); if (t) { t.set = { ...t.set, ...op.set }; if (op.was) t.was = { ...op.was, ...t.was }; } else last.ops.push(op); }
      else queue.push({ id: uid('b') + uid(''), ops, key, ...(names ? { files: names } : {}) });
      keep(); show(); pump(); upload();
    },
    async history(which) {
      for (let i = 0; i < 30 && queue.length; i++) await sleep(100);
      if (queue.length) return host.toast('Not saved yet. Undo works again when your last change is saved.');
      try { const r = await host.call(which, {}); if (r.message) host.toast(r.message); if (r.from === rev) patch(r); else load(); } catch (e) { failed(e); }
    },
    remoteChange(c) {
      if (!base || over || c.client === client) return;
      if (c.from === rev) patch(c); else if (c.rev !== rev) load();
      if (c.who === 'agent') { s.remote = { at: Date.now(), page: c.focus }; tell(); }
    },
    /** Catches what was missed while the connection or the process was away. */
    async check() {
      if (over || queue.length || loading) return;
      try { if (await host.call('rev') !== rev) load(); else if (s.error) { fine(); tell(); } } catch (e) { failed(e); }
    },
    async addPicture(file, element) {
      if (!/^image\/(png|jpeg|gif|webp)$/.test(file.type)) throw new Error('Use a PNG, JPEG, GIF or WebP image.');
      if (file.size > 60 * 1024 * 1024) throw new Error('Images up to 60 MB.');
      const bitmap = await createImageBitmap(file), { width: iw, height: ih } = bitmap;
      const ext = { 'image/png': 'png', 'image/jpeg': 'jpg', 'image/gif': 'gif', 'image/webp': 'webp' }[file.type];
      const id = uid('a') + Math.random().toString(36).slice(2, 6).padEnd(4, '0'), src = `${id}.${ext}`, parts = { [src]: file };
      let preview;
      if (file.size > 900 * 1024 || iw > 1920 || ext === 'webp') {              // a smaller one to draw with; the original is kept too
        const k = Math.min(1, 1920 / iw, 1920 / ih), c = new OffscreenCanvas(Math.round(iw * k), Math.round(ih * k)), png = ext === 'png' || ext === 'webp';
        c.getContext('2d').drawImage(bitmap, 0, 0, c.width, c.height);
        preview = `${id}-s.${png ? 'png' : 'jpg'}`;
        parts[preview] = await c.convertToBlob({ type: png ? 'image/png' : 'image/jpeg', quality: 0.86 });
      }
      bitmap.close();
      const names = preview ? [preview, src] : [src];
      for (const n of names) { blobs.set(n, parts[n]); loose.add(n); }
      urls[src] = URL.createObjectURL(parts[preview || src]);
      s.apply([element({ src, ...(preview ? { preview } : {}), iw, ih })], undefined, names);
      for (const n of names) files('readwrite', (f) => f.put(parts[n], n)).then(() => { loose.delete(n); tell(); }, () => tell());
    },
    async exportFile(format, page) {
      const r = await host.call('export', { format, page }, { timeoutMs: 120000 }), [path, version] = r.url.split('?'), a = document.createElement('a');
      a.href = host.dataUrl(path) + '?' + version; a.download = r.name; document.body.append(a); a.click(); a.remove();
      return r.name;
    },
  });

  function pictures() {
    for (const p of s.doc.pages) for (const e of p.els) {
      if (e.type !== 'image' || !e.src || urls[e.src] || wanted.has(e.src)) continue;
      wanted.add(e.src);
      const mine = blobs.get(e.preview || e.src);
      (mine ? Promise.resolve(mine) : fetch(host.dataUrl('assets/' + (e.preview || e.src))).then((r) => { if (!r.ok) throw new Error(r.status); return r.blob(); }))
        .then((b) => { urls[e.src] = URL.createObjectURL(b); tell(); }, () => setTimeout(() => wanted.delete(e.src), 3000));
    }
  }
  return s;
}
