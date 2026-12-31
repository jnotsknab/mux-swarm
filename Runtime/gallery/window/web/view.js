import { html, useState, useEffect, useRef, useEvent, Icon } from 'mux';

const KEYS = ['Enter', 'Backspace', 'Tab', 'Escape', 'Delete', 'Home', 'End'];

function View({ host }) {
  const [s, set] = useState(null), [err, setErr] = useState(''), [meter, setMeter] = useState({ fps: 0, ping: null }), [text, setText] = useState(''), [ssh, setSsh] = useState(null);
  const canvas = useRef(), line = useRef(), moved = useRef(0);
  const call = (m, p) => { setErr(''); return host.call(m, p, { timeoutMs: 60000 }).then(set, (e) => { setErr(e.message); host.call('state').then(set, () => {}); }); };
  useEffect(() => { call('state'); }, []);
  useEvent(host, 'ext:window/changed', (e) => set(e.data));

  useEffect(() => {
    if (!s?.running) return;
    let count = 0, first = true;
    const conn = line.current = host.connect(async (event, _, bytes) => {
      if (event !== 'picture' || !bytes) return;
      const bmp = await createImageBitmap(new Blob([bytes], { type: 'image/jpeg' })).catch(() => null), c = canvas.current;
      if (bmp && c) {
        if (c.width !== bmp.width || c.height !== bmp.height) { c.width = bmp.width; c.height = bmp.height; }
        c.getContext('2d').drawImage(bmp, 0, 0);
        c.dataset.frames = ++count;
      }
      bmp?.close();
      conn.send('drawn');                                      // one picture on its way at a time, never a queue of old ones
    });
    const watch = () => { if (!document.hidden) { conn.send('watch', { first }); first = false; } };
    watch();
    let before = 0;
    const timer = setInterval(() => {                          // also tells the process that somebody is still looking
      watch();
      const fps = count - before; before = count;
      setMeter((m) => ({ ...m, fps }));
      if (!document.hidden) host.call('ping').then((r) => setMeter((m) => ({ ...m, ping: r.ms })), () => {});
    }, 1000);
    document.addEventListener('visibilitychange', watch);
    return () => { clearInterval(timer); document.removeEventListener('visibilitychange', watch); conn.close(); line.current = null; };
  }, [s?.running]);

  if (!s) return html`<div class="pad muted">${err || 'Starting…'}</div>`;
  const out = (e) => line.current?.send('input', e);
  const at = (e) => { const c = canvas.current, r = c.getBoundingClientRect(); return { x: Math.round((e.clientX - r.left) * c.width / r.width), y: Math.round((e.clientY - r.top) * c.height / r.height) }; };
  const key = (e) => {
    if (e.metaKey || e.altKey || (e.ctrlKey && e.key === 'v')) return;      // Alt stays with Mux, paste has its own event
    if (e.key === 'Escape' && e.shiftKey) { canvas.current.blur(); return; }
    if (e.key.length === 1 || KEYS.includes(e.key) || e.key.startsWith('Arrow')) { e.preventDefault(); e.stopPropagation(); out({ t: 'key', key: e.key, ctrl: e.ctrlKey }); }
  };
  if (s.running) return html`<div class="livewin">
    <div class="row wrap lw-bar"><b class="grow">Sketch, a desktop program</b>
      <small>${meter.fps} pictures/s${meter.ping != null ? `, ${meter.ping} ms there and back` : ''}</small>
      <button class="btn" onClick=${() => call('stop')}><${Icon} name="stop"/> Stop</button></div>
    <div class="lw-stage"><canvas ref=${canvas} width=${s.w} height=${s.h} style=${`--shape:${s.w / s.h}`} tabindex="0" aria-label="The program's window. Shift+Escape leaves it."
      onPointerDown=${(e) => { e.preventDefault(); canvas.current.focus(); try { canvas.current.setPointerCapture(e.pointerId); } catch {} out({ t: 'down', button: e.button + 1, ...at(e) }); }}
      onPointerUp=${(e) => out({ t: 'up', button: e.button + 1, ...at(e) })}
      onPointerCancel=${(e) => out({ t: 'up', button: 1, ...at(e) })}
      onPointerMove=${(e) => { if (performance.now() - moved.current > 16) { moved.current = performance.now(); out({ t: 'move', ...at(e) }); } }}
      onWheel=${(e) => { e.preventDefault(); out({ t: 'wheel', dy: e.deltaY }); }} onContextMenu=${(e) => e.preventDefault()}
      onKeyDown=${key} onPaste=${(e) => { e.preventDefault(); out({ t: 'text', text: e.clipboardData.getData('text') }); }}></canvas></div>
    <form class="row lw-type" onSubmit=${(e) => { e.preventDefault(); if (text) out({ t: 'text', text }); setText(''); }}>
      <input class="field grow" placeholder="Send text (for touch keyboards)" aria-label="Text to send" value=${text} onInput=${(e) => setText(e.target.value)}/><button class="btn">Send</button></form>
  </div>`;
  return html`<div class="pad scroll lw-off">
    <h2>A desktop program in this panel</h2>
    <p>Sketch, a small drawing program, runs on a virtual screen in a container and is shown here. It never touches the desktop of this computer.</p>
    ${s.where.found ? html`<p class="muted">Runs with ${s.where.how}.</p>` : html`<div class="lw-bad" role="alert"><p><b>It cannot run yet.</b> ${s.where.how}.</p></div>`}
    <div class="row wrap">${s.where.canPrepare && html`<button class=${s.where.found ? 'btn' : 'btn main'} disabled=${s.preparing} onClick=${() => call('prepare')}>${s.preparing ? 'Preparing…' : 'Prepare'}</button>`}
      <button class="btn main" disabled=${s.starting || s.preparing || !s.where.found} onClick=${() => call('start')}>${s.starting ? 'Starting…' : 'Start Sketch'}</button>
      ${!s.where.found && html`<button class="btn" onClick=${() => call('state')}>Check again</button>`}</div>
    ${s.preparing && html`<pre role="status">${s.log.slice(-4).join('\n')}</pre>`}
    ${(err || s.error) && html`<pre class="bad">${err || s.error}</pre>`}
    <details open=${!s.where.found}><summary>Set it up</summary>
      <p>Prepare builds the image once, where Docker runs. By hand it is:</p><pre>${s.build}</pre><p>On another computer, copy that folder there first and use its path.</p>
      <p>To use Docker on another computer, enter its ssh host here; this computer needs the ssh program. Signing in must work without a password prompt.</p>
      <form class="row" onSubmit=${(e) => { e.preventDefault(); call('host', { ssh: ssh ?? s.ssh }).then(() => setSsh(null)); }}>
        <input class="field" aria-label="ssh host" placeholder="Empty: this computer" autocapitalize="off" spellcheck=${false} value=${ssh ?? s.ssh} onInput=${(e) => setSsh(e.target.value)}/><button class="btn">Use</button></form></details>
  </div>`;
}
export default { component: View };
