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

## Tests

`MuxSwarm.Tests/Tests/Web/WebNext*.cs`. The browser tests use an installed Chrome, Edge or Chromium, or the one named
by `MUX_TEST_BROWSER`.
