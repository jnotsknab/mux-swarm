# Tested recipes

Copy one, change what the wish needs, `app_open`, then dock or place it with `ui_layout`. A timer and a checklist (also for the
terminal) ship as templates: the user finds them in Extensions, New extension.

## Video beside the chat
It keeps playing while the agent works, when the panel is moved, and in another workspace. Not every video may be embedded: the
player then says so itself. YouTube needs the `referrerpolicy` below; with `no-referrer` it does not start.

`apps/video/extension.json`
```json
{ "name": "video", "version": "1.0.0", "description": "Watch videos next to the chat.",
  "web": { "api": 1, "css": ["view.css"], "components": [{ "id": "view", "module": "view.js", "slot": "panel", "title": "Video", "icon": "play" }] } }
```
`apps/video/web/view.js`
```js
import { html, Icon, useState, useStored } from 'mux';

// A video or playlist address, or a bare video id -> the address of the player.
function player(text) {
  let u;
  try { u = new URL(/^[\w-]{11}$/.test(text) ? 'https://youtu.be/' + text : /^https?:/.test(text) ? text : 'https://' + text); } catch { return null; }
  const list = u.searchParams.get('list');
  const id = u.hostname === 'youtu.be' ? u.pathname.slice(1, 12) : u.searchParams.get('v') || (/\/(?:embed|shorts|live)\/([\w-]{11})/.exec(u.pathname) || [])[1];
  if (!/(^|\.)(youtube\.com|youtu\.be|youtube-nocookie\.com)$/.test(u.hostname) || (!id && !list)) return null;
  return `https://www.youtube-nocookie.com/embed/${id || 'videoseries'}?autoplay=1&playsinline=1&rel=0${list ? '&list=' + encodeURIComponent(list) : ''}`;
}

function View({ host }) {
  const [now, setNow] = useStored(host, 'now', ''), [recent, setRecent] = useStored(host, 'recent', []);
  const [text, setText] = useState(''), [wrong, setWrong] = useState(false);
  const play = (address) => {
    const ok = !!player(address);
    setWrong(!ok);
    if (!ok) return;
    setNow(address); setText('');
    setRecent((r) => [address, ...r.filter((x) => x !== address)].slice(0, 6));
  };
  return html`<div class="video-box">
    <form class="row" onSubmit=${(e) => { e.preventDefault(); play(text.trim()); }}>
      <input class="field" aria-label="Video address" placeholder="Paste a YouTube link" value=${text} onInput=${(e) => setText(e.target.value)}/>
      <button class="btn main"><${Icon} name="play" size=${14}/> Play</button></form>
    ${wrong && html`<p class="muted" role="alert">That is not a YouTube address.</p>`}
    ${now ? html`<iframe key=${now} src=${player(now)} title="Video player" allow="autoplay; encrypted-media; fullscreen; picture-in-picture" allowfullscreen referrerpolicy="strict-origin-when-cross-origin"></iframe>`
      : html`<div class="video-none"><p class="muted">Paste a link and it plays here while the agent works.</p></div>`}
    ${recent.length > 1 && html`<div class="row wrap">${recent.map((r) => html`<button key=${r} class="chip" aria-pressed=${r === now} onClick=${() => play(r)}>${r.replace(/^https?:\/\/(www\.)?/, '').slice(0, 34)}</button>`)}</div>`}
  </div>`;
}
export default { component: View };
```
`apps/video/web/view.css`
```css
@layer ext {
  .video-box { height: 100%; padding: 12px; display: flex; flex-direction: column; gap: 10px; }
  .video-box iframe, .video-none { flex: 1; min-height: 0; width: 100%; border: 0; border-radius: var(--radius); background: #000; }
  .video-none { display: grid; place-content: center; background: var(--tint); }
}
```
Then `ui_layout [{"op":"dock","panel":"video/view","side":"right"},{"op":"dockSize","side":"right","size":0.36}]`: a docked panel stays in every workspace.
Other players work the same way with their embed address (Vimeo `player.vimeo.com/video/<id>`, Twitch `player.twitch.tv/?channel=<name>&parent=<host of this page>`,
Spotify `open.spotify.com/embed/...`). For a site that forbids frames use the `browser` panel: `ui_layout [{"op":"open","panel":"browser","side":"right"}]`.

## Sound that plays on (radio, music)
What must go on while the panel is closed, moved or reloaded does not belong into the view: closing a panel removes everything in it. Keep it in
`host.signal(name, null)`, which lives as long as the page and is the same for every panel and every later version of the extension. The view
only shows it. `mux:ext-off` tells when the extension was closed or turned off: stop there. A task that must outlive the page (a download, a render) belongs into main.py.

`apps/radio/extension.json`
```json
{ "name": "radio", "version": "1.0.0", "description": "Plays a stream or a sound file by its address.",
  "web": { "api": 1, "components": [{ "id": "view", "module": "view.js", "slot": "panel", "title": "Radio", "icon": "play" }] } }
```
`apps/radio/web/view.js`
```js
import { html, Icon, useEffect, useState, useStored } from 'mux';

// One player for the page, made at the first use.
function player(host) {
  const kept = host.signal('player', null);
  if (!kept.peek()) {
    const audio = new Audio();
    addEventListener('mux:ext-off', (e) => { if (e.detail === host.name) { audio.pause(); audio.removeAttribute('src'); } });
    kept.value = audio;
  }
  return kept.peek();
}

function View({ host }) {
  const audio = player(host), [address, setAddress] = useStored(host, 'address', ''), [, draw] = useState(0), [wrong, setWrong] = useState('');
  // Only what changes a word or a button draws the view again. Not timeupdate: it comes several times a second.
  useEffect(() => {
    const seen = () => draw((n) => n + 1), failed = () => { if (audio.src) setWrong('This address cannot be played.'); };
    for (const t of ['play', 'pause', 'playing', 'waiting']) audio.addEventListener(t, seen);
    audio.addEventListener('error', failed);
    return () => { for (const t of ['play', 'pause', 'playing', 'waiting']) audio.removeEventListener(t, seen); audio.removeEventListener('error', failed); };
  }, [audio]);
  const toggle = () => {
    setWrong('');
    if (!audio.paused) { audio.pause(); return; }
    if (audio.src !== address) audio.src = address;
    audio.play().catch((e) => e.name !== 'AbortError' && setWrong('It did not start: ' + e.message));
  };
  return html`<div class="pad scroll"><div class="row"><input class="field" aria-label="Address of the sound" placeholder="https address of a stream or a sound file" value=${address} onInput=${(e) => setAddress(e.target.value.trim())}/>
    <button class="btn main" disabled=${!address} onClick=${toggle}><${Icon} name=${audio.paused ? 'play' : 'pause'} size=${14}/> ${audio.paused ? 'Play' : 'Pause'}</button></div>
    ${wrong && html`<p class="muted" role="alert">${wrong}</p>`}</div>`;
}
export default { component: View };
```

## Something on this computer, live (processor load)
The page cannot read the computer; a small process can, and pushes each value. The same shape serves for memory, a log, a queue or a build.

`apps/machine/extension.json`
```json
{ "name": "machine", "version": "1.0.0", "description": "Processor load of this computer, live.",
  "process": { "command": "python", "args": ["-u", "main.py"] },
  "web": { "api": 1, "css": ["view.css"], "components": [{ "id": "view", "module": "view.js", "slot": "panel", "title": "Machine", "icon": "activity" }] } }
```
`apps/machine/main.py`
```python
import json, os, subprocess, sys, threading, time

lock, history = threading.Lock(), []


def send(message):
    with lock:
        print(json.dumps({"jsonrpc": "2.0", **message}), flush=True)


def times():
    """(idle, total) since the start of the computer; None where only a percentage exists."""
    if sys.platform == "win32":
        import ctypes
        idle, kernel, user = ctypes.c_uint64(), ctypes.c_uint64(), ctypes.c_uint64()
        ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user))
        return idle.value, kernel.value + user.value
    if os.path.exists("/proc/stat"):
        with open("/proc/stat") as f:
            v = [int(x) for x in f.readline().split()[1:9]]
        return v[3] + v[4], sum(v)
    return None


def measure():
    a = times()
    if a is None:                                            # macOS
        out = subprocess.run(["ps", "-A", "-o", "%cpu"], capture_output=True, text=True, stdin=subprocess.DEVNULL).stdout
        time.sleep(1)
        return min(100, sum(float(x.replace(",", ".")) for x in out.split()[1:]) / (os.cpu_count() or 1))
    time.sleep(1)
    b = times()
    return max(0, 100 * (1 - (b[0] - a[0]) / max(1, b[1] - a[1])))


def watch():
    while True:
        history.append(round(measure()))
        del history[:-90]
        send({"method": "app/emit", "params": {"event": "load", "data": history[-1]}})


for line in sys.stdin:
    m = json.loads(line)
    if m.get("method") == "initialize":
        threading.Thread(target=watch, daemon=True).start()
    if "id" in m and m.get("method"):
        send({"id": m["id"], "result": {"history": history, "cores": os.cpu_count()} if m["method"] == "app/call" else {}})
```
`apps/machine/web/view.js`
```js
import { html, useEffect, useEvent, useState } from 'mux';

const SPAN = 90;                                                   // seconds shown; the newest value is at the right edge

function View({ host }) {
  const [load, setLoad] = useState([]), [cores, setCores] = useState(0);
  useEffect(() => { host.call('history').then((r) => { setLoad(r.history); setCores(r.cores); }, (e) => host.toast(e.message)); }, [host]);
  useEvent(host, 'ext:machine/load', (e) => setLoad((l) => [...l, e.data].slice(-SPAN)));
  const now = load[load.length - 1] ?? 0, x = (i) => 100 - ((load.length - 1 - i) * 100) / (SPAN - 1), points = load.map((v, i) => `${x(i)},${100 - v}`).join(' ');
  return html`<div class="machine">
    <p><b>${now}%</b> <span class="muted">processor, ${cores} cores</span></p>
    <div class="machine-graph"><svg class="spark" viewBox="0 0 100 100" preserveAspectRatio="none" role="img" aria-label=${`Processor load ${now} percent`}><polygon points=${`${x(0)},100 ${points} 100,100`}/><polyline points=${points}/></svg>
      <small style="top:0">100%</small><small style="top:50%">50%</small></div>
    <p class="muted machine-time"><span>90 seconds ago</span><span>now</span></p></div>`;
}
export default { component: View };
```
`apps/machine/web/view.css`
```css
@layer ext {
  .machine { height: 100%; max-height: 340px; padding: 16px 18px; display: flex; flex-direction: column; gap: 10px; }
  .machine b { font-size: 34px; font-weight: 500; font-variant-numeric: tabular-nums; }
  .machine-graph { flex: 1; min-height: 60px; position: relative; border-bottom: 1px solid var(--edge);
    background: linear-gradient(var(--border) 1px, transparent 1px) 0 0 / 100% 50%; }
  .machine-graph .spark { position: absolute; inset: 0; height: 100%; }
  .machine-graph small { position: absolute; right: 2px; }
  .machine-time { display: flex; justify-content: space-between; }
}
```

## The user's files beside the chat, live
A small fixed set of notes or a report. For a folder of Markdown notes to browse and edit, open `vault`, which comes with Mux, instead.
```js
import { html, Markdown, useEffect, useState } from 'mux';

const FILES = ['notes/shopping.md', 'notes/trip.md'];             // paths inside the sandbox

function View({ host }) {
  const [at, setAt] = useState(FILES[0]), [text, setText] = useState('');
  useEffect(() => {
    let on = true;
    const read = () => host.api('/api/file?path=' + encodeURIComponent(at)).then((t) => on && setText(typeof t === 'string' ? t : JSON.stringify(t, null, 2)), (e) => on && setText('Cannot read it: ' + e.message));
    read();
    const t = setInterval(read, 2000);
    return () => { on = false; clearInterval(t); };
  }, [at]);
  return html`<div class="pad scroll"><div class="row wrap">${FILES.map((f) => html`<button key=${f} class="chip" aria-pressed=${f === at} onClick=${() => setAt(f)}>${f.split('/').pop()}</button>`)}</div>
    <${Markdown} text=${text}/></div>`;
}
export default { component: View };
```
