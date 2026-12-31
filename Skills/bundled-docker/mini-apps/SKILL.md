---
name: mini-apps
description: Build a small app that runs inside the Mux web UI (a panel, a custom tool card, a dashboard, a tracker, a game) when the user wants something the UI does not do yet. Write the files, then call app_open.
---

# Writing a mini app

A mini app is an extension in the apps folder (`<sandbox>/apps/<name>/`; the `app_open` tool description gives the exact path).
"Keep" moves the folder to the extensions folder; nothing inside changes. Never send the user to another program for
something a mini app can show.

## Steps
1. Write the files with your normal file tools.
2. Call `app_open` with the folder name. It reports whether a web page really drew the app.
3. On `FAILED`, or "not confirmed", read `errors.log` in the app folder, fix, save. Saved files reload by themselves.
4. Tell the user what you made. They can keep or delete it from the web UI.

```
apps/<name>/extension.json     name must equal the folder: lower-case letters, digits, dashes
apps/<name>/web/view.js        the browser view, plain JavaScript, no build step
apps/<name>/main.py            optional process, only for shared state, files or a terminal view
```

```json
{ "name": "hello", "version": "0.1.0", "description": "One sentence.",
  "web": { "api": 1, "css": ["view.css"], "components": [{ "id": "view", "module": "view.js", "slot": "panel", "title": "Hello", "icon": "puzzle" }] } }
```
Leave out `css` if there is no CSS file. Add `"process": { "command": "python", "args": ["-u", "main.py"] }` only with a main.py.

```js
import { html, useStored } from 'mux';                       // the only import allowed besides your own ./files.js

function View({ host }) {
  const [count, setCount] = useStored(host, 'count', 0);     // saved; survives reloads
  return html`<div class="pad scroll"><button class="btn main" onClick=${() => setCount((n) => n + 1)}>Pressed ${count} times</button></div>`;
}
export default { component: View };
```

- `mux` exports: html, Fragment, useState, useEffect, useLayoutEffect, useRef, useMemo, useCallback, useReducer, signal, computed, effect,
  useSignal, useComputed, useStored(host, key, initial), useEvent(host, type, fn), Icon, Markdown, ThreadFace (`<${ThreadFace} id=${threadId} state="working"/>`).
- `html` is htm syntax: `<${Child} prop=${x}/>`, `onClick=${fn}`, `class=`, lists with `key=${id}`. Values are inserted as text, so they are safe.
- `host`: `state.get/set` (browser storage, about 5 MB for the whole page; `set` returns false when it did not fit), `toast(text)`,
  `call(method, params, { timeoutMs })` (to main.py, 30 s unless you say more), `connect(fn)` (pictures and high rates), `dataUrl(path)`, `send(line)` (as if typed in the chat), `open(panel)`,
  `compose(text)`, `layout.read()` / `layout.apply(ops)`.
- Slots: `panel`, `tool.card` (with `"match": ["tool_name"]`; props tool, args, result, Stock), `composer.actions`, `composer.above`, `header.actions`.
- Icons: chat layout puzzle code gauge book list plus x check max float search sun send stop chevron file edit play pause terminal refresh trash
  pin alert bookmark columns activity grid split note settings panels slash output wrench graph mention eye launch follow.
- Styling: classes `pad scroll row wrap grow btn main quiet field chip muted`, and the tokens `--text --muted --accent --on-accent --bg --card
  --input --border --edge --tint --green --amber --red --blue --radius --t2 --out --mono --small`. Never hard-code colours: the app must work in
  light and dark. Prefix your own classes with the app name and put them in `@layer ext { }`. The root element is `<div class="pad scroll">`
  unless the app fills its panel.
- Selected or active items: `aria-current="true"` on the row and class `marked` on the element around its words (`<button aria-current=${on}><span class="marked">${name}</span></button>`).
  The page prints those words in reverse on a pointed plate; keep icons and badges outside `marked`. Never a coloured bar on the left (no thick or coloured `border-left`, no `inset 3px 0 0` shadow, no
  `::before` strip), not for notices or quotes either: outline a notice with `1px solid var(--amber)`. A selection must not move or resize anything.
- A panel can be 300 to 1400 px wide: use flex wrap or grid auto-fill.
- The page blocks scripts and data from other sites: ship libraries, fonts and data as files under `web/`
  (load them with `new URL('./file', import.meta.url)`). Anything from the internet goes through main.py.

## Optional process (main.py, standard library only)

JSON-RPC lines on stdin and stdout, flush after every line. Requests with an `id` need a reply `{"jsonrpc":"2.0","id":...,"result":...}`.
- `app/call` `{method, params}`: from `host.call`. Reply with the result. Binary data arrives as `params.base64`.
- Send `{"jsonrpc":"2.0","method":"app/emit","params":{"event":"changed","data":...}}` to push to the page (`base64` for bytes):
  `useEvent(host, 'ext:<name>/changed', (e) => e.data)`.
- `layout/apply` `{ops:[{op:"open",panel:"<name>/view",side:"right"}]}` arranges panels.
- For a terminal view, send `ui/open` `{id:"view", title, view}` after `initialize`, then `ui/update` `{id, view}`. Elements: box (dir row|col,
  gap, children), text (text, color, bold), button (key, label, hotkey), input (key, placeholder), list (key, items [{value,label,detail}]),
  markdown, code, progress (value 0-1, label). Actions arrive as `ui/event` `{key, type: press|submit|select, value}`.
- Keep what the user makes in `dataDir`, given in `initialize`: it does not reload the app and outlives Keep and updates. Write a new
  file and rename it over the old one. Documents, photos and anything large belong there, not in `state.set`.
- One owner: the process holds the document, the page sends small changes and shows a change as saved only after the reply. Never send
  the whole document back from the page: the agent or a second page may have changed it.
- `tools` in extension.json plus the request `tool/call` `{name, arguments}`, answered with `{"content": "text"}`, let the agent use the app
  (it calls them through `app_tool`).
