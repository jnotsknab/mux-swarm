# A theme of your own for the whole web UI

A theme is an extension with CSS and no code. It can change everything: colours, type, message style, sidebar, message
box, tiles, background, effects. It is on only while it is chosen; deleting it brings the look from before back.

1. Write the files below. 2. `app_open` with the folder name. 3. `ui_look {"theme":"<id>"}`. 4. Read what `ui_look`
answers: it measures the contrast of real text and names what is hard to read. Correct that, save (the page reloads the
file by itself), and call `ui_look` without arguments to measure again.

`apps/phosphor/extension.json`
```json
{ "name": "phosphor", "version": "1.0.0", "description": "An amber screen from the seventies.",
  "web": { "api": 1, "themes": [ { "id": "phosphor", "name": "Phosphor", "defaultVariant": "dark", "css": ["theme.css"],
    "variants": {
      "dark":  { "vars": { "--bg": "#0d0a05", "--card": "#141008", "--input": "#1a150a", "--text": "#ffc766", "--muted": "#c9964a", "--accent": "#ffb02e", "--on-accent": "#140e02",
                           "--border": "rgba(255,176,46,.18)", "--edge": "rgba(255,176,46,.38)", "--green": "#b8d977", "--amber": "#ffd166", "--red": "#ff8a65", "--blue": "#8fc7d9" } },
      "light": { "vars": { "--bg": "#efe4cb", "--card": "#f7efdc", "--input": "#fffaf0", "--text": "#3a2606", "--muted": "#6f5324", "--accent": "#8a4b00", "--on-accent": "#ffffff",
                           "--border": "rgba(58,38,6,.16)", "--edge": "rgba(58,38,6,.34)", "--green": "#4a6b12", "--amber": "#85560a", "--red": "#a3341c", "--blue": "#2d5f74" } } } } ] } }
```
One palette only: `"vars": {...}` in the theme instead of `variants`. `fonts`: `[{ "family": "Name", "src": "fonts/name.woff2", "weight": "400" }]`,
files under `web/`. A font from the web font service needs no file: `ui_look {"codeFont":"VT323"}`.

`apps/phosphor/web/theme.css`. Plain CSS, no `@layer`, no `!important`: it already wins over the page. Set tokens on `:root`, then parts.

```css
:root {
  --ui: var(--mono); --prose: var(--mono);            /* everything in the code font */
  --radius: 0px; --lift: 0 0 24px rgba(255, 176, 46, .18);
}
[data-scheme="dark"] :is(.prose, .logo) { text-shadow: 0 0 6px color-mix(in srgb, currentColor 35%, transparent); }
[data-scheme="dark"] .prose :is(strong, code, small) { text-shadow: none; }
[data-mux="msg-user"] .bubble { border: 1px dashed var(--edge); background: none; }
[data-mux="msg-user"] .bubble p:first-child::before { content: "> "; color: var(--accent); }
.dateline { text-transform: uppercase; letter-spacing: .12em; }
.composer { border-style: double; border-width: 3px; }
/* Scan lines, in the dark only: on a light page they blur the text. An overlay must let clicks through. */
[data-scheme="dark"] body::after { content: ""; position: fixed; inset: 0; z-index: 300; pointer-events: none;
  background: repeating-linear-gradient(transparent 0 2px, rgba(0, 0, 0, .13) 2px 3px); }
```

## Tokens
| Tokens | What |
|---|---|
| `--bg --card --input` | page and sidebar, panels, fields and menus |
| `--text --muted --accent --on-accent` | text, quiet text, accent, text on the accent |
| `--border --edge --tint` | thin lines, stronger lines, hover and selection |
| `--green --amber --red --blue` | done, waiting, failed, information |
| `--mark --on-mark` | the plate behind selected words and the words on it (standard: `--text` and `--bg`) |
| `--ui --prose --serif --mono` | fonts: interface, replies, serif, code |
| `--ui-size --small --prose-size --code` | sizes; the user's own font size wins over them |
| `--radius --lift --t1 --t2 --t3 --out` | corners, shadow of floating parts, speeds, easing |

## Parts
`[data-mux="..."]`: `header`, `sidebar`, `panel`, `transcript`, `splash` (welcome), `msg-user`, `msg-agent`, `thinking`, `tool`, `tool-group`, `ask`,
`composer`, `composer-input`, `composer-actions`, `palette`, `settings`, `files`, `log`, `footer`. These names are stable. Useful classes, which may change
between versions: `.logo`, `.frame` (a tile) and `.frame.focused`, `.bar` (its title), `.tab`, `.prose` (a reply), `.bubble` (the text of a message of the user), `.dateline` (agent and time), `.tool-row`,
`.thr` (a thread), `.ses` (a saved session), `.btn`, `.btn.main`, `.toast`. `:root[data-scheme="dark"]` is on in the dark.

## Rules
- Make it a real design, not a recolour: type, one characteristic detail, and restraint everywhere else. No coloured bar at the
  left edge of rows, cards or notes, ever.
- Text needs a contrast of 4.5 to 1 in every variant you ship. Glow and scan lines stay faint: people read here for hours.
  No glow on bold or small text, it smears. Small text (`--small`, times, session names) must stay readable too: a narrow pixel font needs
  `fontSize` 16 or more.
- Movement only inside `:root:not([data-motion="less"])`, slow, and never on text that is being read.
- Never hide or cover the top bar, the message box, a question of the agent or the "Look and motion" menu. The page checks this and takes such a theme (or an extension's style) off by itself. `?safe=1`
  behind the address opens the page in the standard look.
- `web.css` (beside `themes`) is always on while the extension is open, whatever theme is chosen. For a look use the theme's `css`.
- Panels of extensions follow the theme by themselves as long as they use the tokens.
