---
name: extensions
description: Build something new into the Mux web page or terminal - a panel, player, dashboard, tracker, game, live view, custom tool card, command, tool, or a theme that restyles the whole page. Use it when the user wants to watch, hear, see, track or play something beside the chat, wants a look of their own (colours, fonts, message style, background), or wants anything the page does not do yet. Contains tested recipes. For what a loose wish means, read mux-guide first.
---

# Writing an extension

An extension is a folder `<name>` in the apps folder (the `app_open` tool description gives the exact path). It is live as soon as it is
opened; the user keeps or deletes it in Extensions. Never send them to another program for something an extension can show. With the
user always call it an extension, or by what it is: a panel, a player, a theme.

**Start from a tested one** (`read_skill` with the path):
- `extensions/references/recipes.md`: video beside the chat, sound that plays on, something on this computer live (processor load), files beside the chat.
- `extensions/references/themes.md`: restyle the whole page. A look for the page is a theme, never a panel that only looks different itself.
- Those included with Mux (named in the `app_open` description) open by their name; use one before you build the same.
- Which kind fits (panel, terminal view, theme, command, tool, footer, hook, replaced part): the table in `mux-guide`. One extension may have several.

**No `app_open` in your tools?** Then extensions are off, or you were not given the tools. Do not work around it (no own server, no page in another
browser, no files the user has to open): tell the user to type **`/extensions on`**, then `/qc`, and to ask again. Only the user can turn this on.

## Steps
1. Write the files with your file tools. 2. `app_open` with the folder name: it says whether the page really drew it.
3. On `FAILED` or "not confirmed" read `errors.log` in the folder, fix, save. Saved files reload by themselves.
4. Place it: `ui_layout` (a dock for media and gauges, beside the chat for work). A theme: `ui_look {"theme":"<id>"}`.
5. The layout is shared by all browsers of the user. To try something out, read it first (`ui_layout` without ops) and put it back afterwards, or use a copy of Mux of your own.
6. Tell the user in a sentence or two what it does and that they can keep or delete it in Extensions.

```
apps/<name>/extension.json     name must equal the folder: lower-case letters, digits, dashes
apps/<name>/web/view.js        the browser view, plain JavaScript, no build step
apps/<name>/main.py            optional process, only for shared state, files, this computer or a terminal view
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
  `call(method, params, { timeoutMs })` (to main.py, 30 s unless you say more), `connect(fn)` (pictures and high rates), `dataUrl(path)`, `api(path)` (Mux's own HTTP API,
  signed in), `send(line)` (as if typed in the chat), `open(panel)`, `compose(text)`, `layout.read()` / `layout.apply(ops)`.
- Slots: `panel`, `tool.card` (with `"match": ["tool_name"]`; props tool, args, result, Stock), `composer.actions`, `composer.above`, `header.actions`.
- Icons: chat layout puzzle code gauge book list plus x check max float search sun send stop chevron file edit play pause terminal refresh trash
  pin alert bookmark columns activity grid split note settings panels slash output wrench graph mention eye launch follow.

## Look
- Classes `pad scroll row wrap grow btn main quiet field chip muted`, and the tokens `--text --muted --accent --on-accent --bg --card --input --border
  --edge --tint --green --amber --red --blue --radius --t2 --out --mono --small`. Never hard-code colours: an extension follows the user's theme, light and dark.
  Prefix your own classes with its name and put them in `@layer ext { }`. The root element is `<div class="pad scroll">` unless it fills its panel.
- Selected or active items: `aria-current="true"` on the row and class `marked` on the element around its words
  (`<button aria-current=${on}><span class="marked">${name}</span></button>`). The page prints them on its own plate; keep icons and badges outside `marked`. Never a coloured bar on
  the left (no thick or coloured `border-left`, no `inset 3px 0 0` shadow, no `::before` strip), not for notices or quotes either: outline a notice
  with `1px solid var(--amber)`. A selection must not move or resize anything.
- **Draw only what changed.** Never rebuild the whole view several times a second: a clock, a level or a position writes into its own small element or
  component. No timers while `document.hidden`. While the user drags a border the page is marked (`document.querySelector('.ws.held')`): skip heavy drawing then.
- A panel can be 300 to 1400 px wide: use flex wrap or grid auto-fill. Say what an empty panel is for. No explanation texts beyond that.

## Other sites, media, data
- **Other sites may be shown in an `<iframe>`**, in their own space: they play video and sound and go full screen, but neither side can read the other. Use the
  site's embed address, `allow="autoplay; encrypted-media; fullscreen; picture-in-picture"`, `allowfullscreen` and
  `referrerpolicy="strict-origin-when-cross-origin"` (YouTube does not start without a referrer). No `sandbox` attribute on players. A site that forbids
  frames stays empty: use the `browser` panel for it.
- A frame keeps playing when its panel is moved, docked or in another workspace. It restarts when its element is made anew: give it a stable `key`.
- **What must survive** closing, moving or reloading the panel (sound, a running task) lives outside the view: recipe "Sound that plays on".
- Pictures, sound and video files may come from any https address. **Scripts, styles and fonts from other sites are blocked**: ship them under `web/`
  (`new URL('./file', import.meta.url)`). `fetch` reaches only sites that allow it (CORS); everything else goes through main.py.

## Optional process (main.py, standard library only)
JSON-RPC lines on stdin and stdout, flush after every line. Requests with an `id` need a reply `{"jsonrpc":"2.0","id":...,"result":...}`.
- `app/call` `{method, params}`: from `host.call`. Reply with the result. Binary data arrives as `params.base64`.
- Send `{"jsonrpc":"2.0","method":"app/emit","params":{"event":"changed","data":...}}` to push to the page (`base64` for bytes):
  `useEvent(host, 'ext:<name>/changed', (e) => e.data)`.
- `layout/apply` `{ops:[{op:"open",panel:"<name>/view",side:"right"}]}` arranges panels.
- `commands` in extension.json (`[{"name":"board","description":"Open the board","immediate":true}]`) arrive as the request `command/run`
  `{name, args}`; reply `{}` or `{"output":"text"}`. The first command should open the terminal view: `app_open` and `/tiles` run it for that.
- For a terminal view, send `ui/open` `{id:"view", title, view}` after `initialize`, then `ui/update` `{id, view}`. Elements: box (dir row|col,
  gap, children), text (text, color, bold), button (key, label, hotkey), input (key, placeholder), list (key, items [{value,label,detail}]),
  markdown, code, progress (value 0-1, label). Actions arrive as `ui/event` `{key, type: press|submit|select, value}`.
- Keep what the user makes in `dataDir`, given in `initialize`: it does not reload the extension and outlives Keep and updates. Write a new
  file and rename it over the old one. Documents, photos and anything large belong there, not in `state.set`.
- One owner: the process holds the document, the page sends small changes and shows a change as saved only after the reply. Never send
  the whole document back from the page: the agent or a second page may have changed it.
- `tools` in extension.json plus the request `tool/call` `{name, arguments}`, answered with `{"content": "text"}`, let the agent use it
  (through `app_tool`).
