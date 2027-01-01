# Web UI & Serve API Reference

The `--serve` flag starts an embedded web interface and an HTTP/WebSocket API alongside the
normal agent runtime. This page covers the web UI, the `/api` route surface, the `/ws` NDJSON
protocol, OS service registration, scoped instances, and user identity.

---

## 1. Web UI (`--serve`)

MuxSwarm initializes as usual (config, providers, MCP servers, skills), then starts a Kestrel
HTTP server that bridges the browser to the agent loop over a WebSocket.

```bash
mux-swarm --serve           # default port 6723
mux-swarm --serve 8080      # custom port
```

The browser connects via WebSocket and receives the same NDJSON event stream that `--stdio`
emits. User input flows back through the socket to the agent's input loop. No proxy, no
subprocess, no second process. The web UI is a single `index.html` served from
`Runtime/mux-web-app/`.

Features:

- Streaming agent responses with markdown rendering
- Interactive plan mode prompts (confirm, select, text, multi-select)
- Live Diffs panel with syntax-highlighted tool results in real time
- Theme engine with presets (Zinc, Light, Ocean, Matrix) and custom color pickers
- File browser sidebar for sandbox and session directories
- File upload via drag-drop, file picker, or clipboard paste (Ctrl+V)
- Tool call activity with friendly action descriptions
- Loading skeleton, animated toasts, hover timestamps, character counter
- Cancel active agent turns via Stop button or Escape key
- Auto-reconnect on mobile with manual reconnect button
- Binds to loopback (`127.0.0.1`) by default; set top-level `serveAddress` (`/set serveAddress 0.0.0.0`) to expose on LAN/Tailscale behind your own perimeter
- Voice input via browser speech-to-text for hands-free interaction
- **Native config editor** (Monaco): edit `Config.json` / `Swarm.json` in-browser with
  server-side JSON validation, gated by `serve.configExposed` (default off)
- **One-click self-update** and native server restart from the Settings panel
- Zero dependencies: no npm, nothing to install in the browser
- `/` is the web UI, `/?ui=classic` the previous page. When the built files (`Runtime/web-ui`) are missing, `/` shows the
  previous page too. `/?ui=next` still works

The terminal continues to show the splash screen and MCP initialization progress while the
browser receives only agent interaction events. Combine with `--watchdog` for process-level
resilience or `--register` to persist as an OS service that survives reboots.

---

## 2. API Surface

All routes are served from the same Kestrel host as the web UI (`ServeMode.cs`).

| Route | Purpose | Gating |
|-------|---------|--------|
| `/ws` | NDJSON WebSocket: full event stream + user input | `serve.auth` bearer (when enabled) |
| `/api/health` | Health probe: `version`, `uptimeSec`, `serveAddress`, `port`, `mode`, `agentCount`, `tip`, `daemon` (`off` = no daemon, `starting` = daemon requested but triggers not registered yet, so `POST /api/hook/{id}` may still 404; `ready` = all boot triggers registered) | `serve.auth` |
| `/api/status` | Runtime status: `mode, inSession, provider, tokens, tokenThreshold, tokenPct, plan, ultra, giga, sub, psub, effort` (`effort` = live reasoning-effort label in a single-agent session; omitted otherwise) | `serve.auth` |
| `/api/agents` | List configured agents | `serve.auth` |
| `/api/models` | Active-provider model catalog; shared discovery with TUI `/setmodel` | `serve.auth` |
| `/api/sessions` | List session metadata | `serve.auth` |
| `/api/sessions/{id}` | Single session metadata | `serve.auth` |
| `/api/commands` | Available slash commands | `serve.auth` |
| `/api/themes` | Extension themes for the web picker: `id, name, dot, isLight, vars` plus, for extension `web` themes, `variants`, `defaultVariant`, `css`, `fonts`, `source`; top-level `globalCss`. Themes of opened extensions are included, with files under `/ext/<name>/@<rev>/` | `serve.auth` |
| `/ext/{name}/{path}` | Static CSS/font/image assets of an enabled extension's `web` folder (never JS). `nosniff`, `no-cache` + ETag | Open (like the web UI shell) |
| `/api/config` | Runtime config view | `serve.auth` + `serve.configExposed` |
| `/api/config-files/{which}` | Read/edit `Config.json` / `Swarm.json` (Monaco editor backend) | `serve.auth` + `serve.configExposed` |
| `/api/skills` | List installed skills | `serve.auth` |
| `/api/list/{type}[/{path}]` | List files (sandbox/session trees) | `serve.auth` |
| `/api/read/{type}/{path}` | Read a file | `serve.auth` |
| `/api/save/{type}/{path}` | Save a file | `serve.auth` + `serve.editable` |
| `/api/download/{type}/{path}` | Download a file | `serve.auth` |
| `/api/file?path=&as=view\|download` | File bytes for chips, inline images and the preview panel. `path` is absolute or sandbox-relative and must lie under the sandbox, sessions folder or a `filesystem.allowedPaths` root (same roots as the file tools); the config folder is excluded unless `serve.configExposed` is on; `Range` supported; 404 otherwise | `serve.auth` |
| `/api/file/meta?path=` | `{ path, name, size, mtime, mime, kind }` (`kind`: image, video, audio, pdf, markdown, html, json, table, text, binary) | `serve.auth` |
| `/api/upload` | Upload a file | `serve.auth` |
| `/api/fs` | Filesystem CRUD operations | `serve.auth` + `serve.editable` for writes |
| `/api/update` | `POST`: read-only self-update plan (what would change) | `serve.auth` |
| `/api/restart` | Restart the server process | `serve.auth` |
| `/api/shutdown` | Shut down the server process | `serve.auth` |
| `/api/voice/transcribe` | `POST`: transcribe an audio clip with local whisper.cpp (see below) | `serve.auth` |
| `/api/hook/{id}` | `POST`: inbound webhook, fires the matching daemon trigger | Per-trigger HMAC/bearer (see below) |
| `/api/threads` | `GET`: running threads + cap; `POST {agent?}`: start a thread; `PATCH /api/threads/{id} {name}`: rename one; `DELETE /api/threads/{id}`: stop one (see below) | `serve.auth` |
| `?thread=<id>` on `/ws` or any `/api/*` route | Forwarded to that thread's own serve (same path and query, minus `thread` and `token`) | `serve.auth` of this serve, checked before forwarding |

### Threads (`/api/threads`)

A thread is another agent session running at the same time in its own Mux process: a child
`MuxSwarm --serve <port> --bind 127.0.0.1 --agent-mode` on the same `--cfg`, `--swarmcfg` and workspace. Children
listen on loopback only; clients reach them through this serve, so the web app (and the desktop shell) keep one
origin, one token and one public port. Requests without `thread` are unchanged.

- **`GET /api/threads`** -> `200 { "max": 4, "items": [{ "id", "agent", "name", "pid", "startedUtc", "footprintMb" }] }`.
  `name` is `""` until the thread is renamed. Threads whose process exited on its own drop out of the list.
- **`POST /api/threads`** with optional `{ "agent": "<name>" }` (default: the current lead agent) starts a child and
  waits until it answers (`/api/health`), then returns `201 { "thread": {...}, "warning": null | "<text>" }`.
  `warning` is set when free memory looks too small for another thread (a full Mux process with its own MCP servers;
  measured from the running threads). Errors: `404` unknown agent, `409` at `serve.threads.max`, `504` the child did not
  become ready (it is stopped), `500` it could not start. Starts run one at a time, at least 2 s apart.
- **`PATCH /api/threads/{id}`** with `{ "name": "<text>" }` renames a thread -> `200 { "thread": {...} }`. The name is
  plain text: control characters and whitespace runs become one space, then it is trimmed; at most 80 characters; `""`
  clears it (clients show their default, e.g. the first prompt). It is kept by this serve only (never sent to the
  child) and lasts while the thread runs. Errors: `404` unknown id, `400` no JSON object with a string `name`, or longer
  than 80 characters.
- **`DELETE /api/threads/{id}`** ends the thread's session with `/qc` (so it is saved and listed under Sessions), asks the
  child to exit, then kills its process tree by its own PID if needed. `404` unknown id.
- **Forwarding:** `/ws?thread=<id>` (WebSocket, both directions) and `/api/...?thread=<id>` (any method, body and headers
  passed through) go to the child after this serve's `serve.auth` check; `Authorization` and `?token=` are replaced by
  the child's own token. `/api/threads` (including `PATCH`) and `/api/hook/*` are never forwarded. Unknown id: `404`; child not answering:
  `502`.
- **Auth:** with `serve.auth` on, each child gets a random token handed over in a one-shot file readable only by the
  user (its path is the only thing in the child's environment; the child reads and deletes it at startup). The main
  token never reaches a child. Without auth, children are as reachable as the main session (loopback only).
- **Children** never run the daemon, the watchdog or the telemetry dashboard and never host threads themselves. On
  Windows they are in the serve's kill-on-close job; on every platform they are stopped (whole tree) when the serve exits.
- Same-second sessions in different threads get distinct folders (`<stamp>`, `<stamp>-2`, ...).

```bash
curl -X POST -H "Content-Type: application/json" -d '{"agent":"CodeAgent"}' http://127.0.0.1:6723/api/threads
curl "http://127.0.0.1:6723/api/status?thread=<id>"
curl -X PATCH -H "Content-Type: application/json" -d '{"name":"Fix the build"}' http://127.0.0.1:6723/api/threads/<id>
curl -X DELETE http://127.0.0.1:6723/api/threads/<id>
```

### `POST /api/voice/transcribe`

Server-side speech-to-text for the web UI and desktop shells, using the same local whisper.cpp
binary and model as the TUI `/speech dictate` command (`Runtime/whisper/`).

- **Body:** raw audio with `Content-Type` `audio/wav`, `audio/webm`, `audio/ogg`, or `audio/mpeg`.
  Non-WAV input needs `ffmpeg` on `PATH` (converted to 16 kHz mono WAV); without it only WAV is accepted.
- **Limits:** 25 MB and 5 minutes (`413`). One transcription at a time; a concurrent call gets `429 {"error":"busy"}`.
- **Response:** `200 { "text": "Hello from Mux Swarm.", "ms": 548, "model": "ggml-base.en-q5_1" }`.
  Whole-line non-speech annotations (`[BLANK_AUDIO]`, `(air whooshing)`, `[MUSIC]`) are removed and silence returns `""`.
- **Errors** (`{ "error": "..." }`): `415` unsupported type or undecodable audio, `503` whisper binary or model not
  installed (run `/speech dictate` once in the TUI to download them; the endpoint never downloads), `504` whisper timed out.

```bash
curl -X POST -H "Content-Type: audio/wav" --data-binary @clip.wav http://127.0.0.1:6723/api/voice/transcribe
```

### Auth (`serve.auth`)

Opt-in bearer auth for `/api` and `/ws`, configured in `config.json`:

```json
{
  "serve": {
    "editable": false,
    "configExposed": false,
    "auth": { "enabled": true, "token": "...", "scheme": "Bearer" },
    "editor": { "autoFetch": true, "version": "..." }
  }
}
```

- `auth.enabled` (default off): when on, every `/api` route and the `/ws` upgrade require the
  bearer token.
- `editable` (default off): gates all write operations through the editor and `/api/save` /
  `/api/fs` writes.
- `configExposed` (default off): the in-browser config editor (`/api/config-files/{which}`), reading the config
  folder and trusting extensions from the page. It only takes effect while `serve.auth` is on.
- `threads.max` (default 4, `0` = off): most threads running at once (see Threads above).

**Exception:** `/api/hook/{id}` is excluded from the bearer middleware. Inbound webhooks
authenticate per-trigger instead, via HMAC (`X-Hub-Signature-256`) or a per-trigger bearer
secret, plus a `payloadLimit` size cap. See [Hooks, Webhooks & the Daemon](hooks.md) for the
inbound-webhook trust model.

---

## 3. WebSocket Protocol (`/ws`)

The `/ws` endpoint carries newline-delimited JSON (NDJSON), one event object per line: the
exact same stream `--stdio` writes to stdout. Every runtime emission (agent text deltas, tool
calls, tool results, delegation events, daemon activity, completion frames) arrives as a typed
JSON line. User input is sent back over the same socket and is fed into the agent's input loop.

Practical notes:

- A line that starts with `!` is never run or sent to the agent: it is answered with an `error` event. Shell commands
  of that kind work in the terminal only. This holds for prompts, steering, threads and bridges; an answer to a
  question may start with `!`.
- The stream is shared: multiple consumers (browser tabs, bridges) see the same events.
- Bridges (Telegram, Discord, Signal) are just WebSocket clients: any script that reads
  `MUX_WS_URL` and connects to `/ws` can serve as a bridge.
- When `serve.auth` is enabled the WebSocket upgrade requires the same bearer token as `/api`.
- `{"type":"ui_themes_changed"}` is sent after `/refresh` or `/extensions reload`; web clients
  re-fetch `/api/themes` and swap extension CSS live.
- `{"type":"ui_look","id","changes"}` asks the page for its look, or to change it (`changes` as in the agent tool
  `ui_look`; absent = only read). The page answers with `POST /api/look` `{ id, ok, message, look }`; the first answer counts.

---

## 4. Daemon Mode (`--daemon`)

The daemon runs background trigger loops (watch, cron, status, bridge, webhook) alongside the
interactive loop and web UI. It is documented in full in
[Hooks, Webhooks & the Daemon](hooks.md); a common serve stack looks like:

```bash
mux-swarm --serve --daemon                        # web UI + daemon triggers
mux-swarm --serve --daemon --watchdog             # temporary always-on stack
mux-swarm --serve --daemon --watchdog --register  # system-level always-on stack
```

Mux-Swarm ships with three bridges under `Runtime/`:

| Bridge | Script | Token Env Var | Additional Env |
|--------|--------|---------------|----------------|
| Telegram | `telegram_bridge.py` | `TELEGRAM_BOT_TOKEN` | `WHISPER_MODEL`, `ALLOWED_CHAT_IDS` |
| Discord | `discord_bridge.py` | `DISCORD_BOT_TOKEN` | `WHISPER_MODEL`, `DISCORD_CHANNEL_ID` |
| Signal | `signal_bridge.py` | `SIGNAL_NUMBER` | `SIGNAL_API_URL`, `WHISPER_MODEL`, `ALLOWED_NUMBERS` |

Bridge triggers accept `command`, `args`, and an optional `env` block. The runtime auto-injects
`MUX_WS_URL` with the correct serve port if not explicitly set. Bot tokens and other secrets
should be set as environment variables in your shell, not in config. All bridges support text
messaging and audio transcription via local Whisper; FFmpeg is resolved automatically via the
`static-ffmpeg` package. Bridge dependencies are managed by the `pyproject.toml` in `Runtime/`.

---

## 5. OS Service Registration (`--register` / `--remove`)

Register mux-swarm as a system service that starts automatically on boot. One command, no
manual file editing.

```bash
# Register (run elevated on Windows)
mux-swarm --register --serve --daemon --watchdog

# Remove
mux-swarm --remove
```

The `--register` flag is stripped from the service definition - only runtime flags (`--serve`,
`--daemon`, `--watchdog`) are forwarded. The binary path and working directory are resolved
automatically from the install location (not from shell aliases).

| Platform | Mechanism | Details |
|----------|-----------|---------|
| **Windows** | Task Scheduler (XML) | Boot trigger with 30s delay, `RestartOnFailure` (60s interval, 999 retries), runs before user login, `WorkingDirectory` set |
| **Linux** | systemd user service | `Restart=always`, `RestartSec=10`, `enable-linger` for headless boot (starts before login) |
| **macOS** | launchd LaunchAgent | `RunAtLoad`, `KeepAlive`, logs to `~/.local/share/Mux-Swarm/Logs/` |

Combined with `--watchdog` (process-level restart) and daemon status triggers (subsystem-level
restart), this creates a three-layer resilience stack: the OS ensures the process starts, the
watchdog ensures it stays running, and the daemon ensures internal subsystems are healthy.

---

## 6. Scoped Instances

The `--cfg` and `--swarmcfg` flags allow fully isolated runtime instances from a single
installation. Each instance resolves its own provider, MCP servers, filesystem boundaries,
storage paths, and user identity from its config files.

```bash
# User-scoped instances
mux-swarm --cfg /path/to/alice/Config.json --swarmcfg /path/to/alice/Swarm.json
mux-swarm --cfg /path/to/bob/Config.json --swarmcfg /path/to/bob/Swarm.json

# Environment-scoped instances
mux-swarm --cfg /etc/mux/production/Config.json --swarmcfg /etc/mux/production/Swarm.json
```

This enables multi-user deployments, per-environment configurations, and integration into
larger systems where each consumer needs an isolated agent runtime.

---

## 7. User Identity (`userInfo`)

An optional `userInfo` block in `config.json` injects user context into every agent's preamble.
Agents receive the user's name, role, and any freeform context - adapting behavior without
prompt changes.

All fields except `name` are optional. The `info` field is freeform and can carry preferences,
domain context, or behavioral directives (e.g. `"Strict compliance mode. All outputs must
reference internal policy docs."`).

---
[Back to docs index](README.md) | [Main README](../README.md)


### Provider model catalog (`GET /api/models`)

Returns `{ provider, source, count, items, error }`. `items` contains model IDs advertised by the
active configured OpenAI-compatible provider; `source` remains `endpoint`, `cliproxy`, or `none`.
The nullable `error` field is a safe diagnostic when discovery fails. Failed discovery returns an
empty list with HTTP 200 as before, preserving clients’ manual-entry fallback.

TUI and web use the same discovery service: active endpoint only, configured bearer/custom headers,
10-second deadline, no redirect-following, and bounded response size. An unrelated running sidecar
is no longer preferred over the selected provider. Provider errors do not expose response bodies or
credentials.

### Set a model (`POST /api/model`)

Body `{ "slot": "<label>", "model": "<id>" }` (labels as in the `/setmodel` picker: `CompactionAgent`, the
singleAgent name, `Orchestrator`, each agent name). Saves the slot's model to Swarm.json (other fields and the
slot's effort are kept). When a session is running, the session switches to it live before its next turn
(right away at an idle prompt, after the current turn otherwise; swarm modes from the next goal), keeping the
session, and emits `{ "type": "model_changed", "agent", "model" }`. Response `{ slot, model, previous, live }`.

## Changing access from the page

- `POST /api/serve-access` with `{"editable": true|false, "configExposed": true|false}` (either or both) sets `serve.editable` / `serve.configExposed` at once and in Config.json. It answers 403 unless `serve.auth` is on (the request is then signed in) or the server listens on loopback only. A reverse proxy in front of a loopback server counts as loopback: turn on `serve.auth` there. Turning `configExposed` on always needs `serve.auth`, also on a loopback server; turning it off does not.

## Searching saved sessions

- `GET /api/session-search?q=words` returns `{items: [{name, snippet}], complete}`: sessions whose user and agent text holds every word. `complete` is false when the search stopped early (50 hits, 2000 sessions or 3 seconds).
