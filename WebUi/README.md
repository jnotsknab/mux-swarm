# Web UI sources

The web UI that `--serve` shows at `/`. The previous page, `Runtime/mux-web-app/index.html`, is still there at
`/?ui=classic` and when these files are missing; it is edited directly and is not built from this folder.

## Layout

| Path | What it is |
|---|---|
| `src/*.ts(x)` | TypeScript, compiled file by file to ES modules (no bundler) |
| `src/mux.ts` | The `mux` module: the only library import for components (the page's import map points `mux` at it) |
| `src/vendor/` | Preact, signals and htm in one readable file, their types and licences |
| `public/` | Copied as is: the page and its stylesheet. `{rev}` in the page is filled in by serve |
| `WebUi.targets` | The build steps, imported by `MuxSwarm.csproj` |
| `update-vendor.py` | Rebuilds `src/vendor` from pinned, hash-checked packages (needs Python, only to change a version) |

## Edit and build

`dotnet build` and `dotnet publish` compile the UI with the native TypeScript compiler from the
`Microsoft.TypeScript.MSBuild` NuGet package. No Node or global tool. A type error fails the build. Output goes to
`Runtime/web-ui/` next to the program and is never committed. Unchanged sources are not recompiled.

While serve is running from the build output, rebuild only the UI and reload the page:

```bash
dotnet build MuxSwarm.csproj -t:WebUi            # add -c Release if serve runs a Release build
```

Import other source files with a `.js` ending (`./connection.js`), and `h` from `mux` in any `.tsx` file.

## Debug

A Debug build carries source maps, so the browser's developer tools show the TypeScript sources. A Release build does
not; its output is unminified and reads much like the source.

## Rules the browser enforces

The page is served with a Content-Security-Policy (`Engine/ServeMode.WebUi.cs`):

- No scripts from other sites and no inline scripts. Put a library in the repo instead of using a CDN.
- No `eval` or `new Function`.
- Workers and audio worklets must be files from this server, not `blob:` or `data:` addresses.
- Requests and WebSockets go to this server only.

Change the policy in that file, with a test, when a feature needs more.

## Caching

Every built file is addressed as `/ui/<revision>/...`, where the revision is a hash of all of them. The page is never
cached, so an update cannot mix old and new files. Scripts and styles added to the page must use `/ui/{rev}/...`.

## Design rules

- **What is selected carries the nameplate**: a solid plate with pointed ends, the words on it in reverse. It is one
  style (`.marked` in `public/app.css`): put the class on the element that holds only the words, and `aria-current`,
  `aria-selected`, `aria-pressed` or `aria-checked` `"true"` on the row around it. The focused tile is told by its frame
  and work by the beating lozenge (`.mark.run`), so the three are never confused. The threads and sessions of the sidebar
  are the exception: the chosen card or row is filled as a whole with `--chosen` (made from `--accent`), its words and signs are
  `--on-chosen`, and no other one is that strong.
- **The sidebar has no rules between rows or groups**: space and a small quiet label set groups apart.
- **No coloured bar at the edge of an item**, not for a selection, a notice or a quote: no thick or coloured
  `border-left`, no `inset 3px 0 0` shadow, no strip drawn with `::before`. A notice gets a full 1px outline. Hairlines
  in `--border` or `--edge` that separate columns or show nesting are fine. `WebNextLookTests` checks this.
- A selection never moves or resizes anything: no `font-weight` change on it, no border that was not there before.
- State is never colour alone: a sign has its own shape and a word for screen readers.
- One meaning, one icon (`src/ui/icons.ts`). Say nothing when there is nothing to say.
- A thread is shown by its face (`src/ui/faces.ts`). What moves is a layer that only shifts, scales or fades, and stops
  under `:root[data-motion="less"]`.
- No selector on `[style]` and no `:has()` on `.ws`, `.frame`, `.pane` or `.chat`: each new size during a drag would
  search the whole page. A test checks it. Long lists use `Rows` from `src/ui/rows.ts`.

## Tests

`MuxSwarm.Tests/Tests/Web/WebNext*.cs`. The browser tests use an installed Chrome, Edge or Chromium, or the one named
by `MUX_TEST_BROWSER`.
