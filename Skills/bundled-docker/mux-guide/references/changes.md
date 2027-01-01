# What changed since v0.12.1 (headline)

- **0.16.0 nightly of 2026-12-31: new web page, tiles, extensions.** `--serve` shows the new page at `/` (the old one: `/?ui=classic`).
  `/tiles` puts extensions, files and the log next to the conversation in the terminal; `/extensions` does everything
  with extensions: list, open, close, update, on, new, reload; several come with Mux, Jobs among them.
  Extensions are on in new setups; `/extensions on` turns them on in an older one. `!` commands work in the terminal only, config
  editing in the browser needs sign-in, only a clear yes confirms, Edge is not picked by itself as the agent's browser.

- **Voice: any backend + voice control.** `/speech live` works with any OpenAI Realtime compatible server or a local
  speech-to-text + narrator + text-to-speech pipeline, and can drive all of Mux by voice. See DOCS.md `#speech`.
- **Puppet (`/puppet`, Windows).** Computer use as a toggle like `/ultra`: while on, the agent sees and controls the
  desktop (`puppet_screenshot`, `puppet_act`) with no per-action prompts; `/puppet live` adds `puppet_live` (realtime,
  experimental). One-time consent; stop hotkey, Esc or `/puppet off` stop it. See DOCS.md "puppet".
- **Mini mode (`/mini`, `--mini`).** A minimal single-agent harness: one short built-in prompt and only shell + file
  tools (no BRAIN/MEMORY, rules, skills, MCP or delegation). See DOCS.md "Mini Mode".
- **v0.15.4: sessions are no longer pruned by default.** `--session-retention` now defaults to 0 (keep all);
  goal runs, workflow child processes and continuous swarms used to delete all but the newest 10 sessions.
- **v0.15.3: headless `/login` URL.** Over SSH/remote the auth URL prints on its own line (a link where the
  terminal supports it); `c` copies it (OSC 52), `Esc` cancels.
- **v0.15.2: sandbox + session fixes.** The Python REPL now runs inside bwrap/firejail/sandbox-exec (custom
  backends opt in with `sandbox.replStdio: true`; never a host fallback). Wrapper backends get exact argv.
  `--version`/`--help` exit before setup. `/api/health` reports `daemon` readiness. `/doctor` checks the
  sandbox for real. A timed-out or failed turn is now recorded in the session (`[turn ended: ...]`) instead of
  vanishing; `ask_user` waits never time a turn out. Compaction saves `prune-recovery/pre-compact-<session>-*`
  (`.muxprune` + searchable `.txt`) and appends a tool manifest; search the `.txt`, don't read it whole.
- **v0.15.1: `docker` is a microVM.** `/sandbox docker` now runs a Docker Sandboxes microVM (`sbx` CLI, own kernel;
  needs `sbx login`). The old container path is `/sandbox docker-container` (alias `docker-legacy`).
  `allowedDomains` is container-only. Also: `/share` guests can no longer hide `!` or a blocked command behind
  invisible characters.
- **v0.15.0: live session sharing.** `/share [--local|--lan]` streams the session to guests the host approves
  (Deny / Watch / Watch + type); `/join <link>` or `mux-swarm --join "<link>"` to watch. End-to-end encrypted;
  the link's `#secret` is the credential. Guest typing is host-enforced (editing keys only, separate queue read only by
  the idle prompt, allowlisted commands, `Ctrl+]` revokes). Same-network only.
- **v0.15.0: webhooks return results.** `POST /api/hook/{id}` returns `202 {deliveryId}`; set `callbackUrl` on the
  trigger to receive `{id, deliveryId, status: ok|error, result, error}` (signed with `secret`). Webhook runs are
  stateless; default webhook cooldown is 0 (a set cooldown answers `429` + `Retry-After`); `payloadLimit` default 65536.
  One process serves many webhooks (agent-mode triggers concurrent, daemon swarm/pswarm one at a time, deliveries per
  trigger in order); scale with more processes.
- **v0.14.x:** persistent telemetry + `/telemetry` dashboard, mouse support in the TUI (frame engine default),
  `/effort` tiers incl. `xhigh`/`max`/custom, `/proxy update` (latest CLIProxyAPI), `--selftest`, MCP non-strict by
  default (`--mcp-strict` to require all servers), event-driven delegation waits.
- **v0.13.x:** `--serve` binds to `127.0.0.1` by default (`serveAddress` to expose), path-traversal fix in the serve
  file API, Ctrl+N mid-turn steer.
