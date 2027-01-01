# How Mux is built, and what to try when something fails

## Quick orientation (high-signal summary)

**What Mux-Swarm is.** A configurable, CLI-first agent runtime. One binary runs interactive
single-agent chat, multi-agent swarms, parallel dispatch, teams, a daemon, a web UI, an ACP agent, and
live session sharing. Behaviour comes from two files: `config.json` (infrastructure: providers, MCP, filesystem,
daemon, serve) and `swarm.json` (agents, orchestrator, compaction, teams, executionLimits).

**Modes** (`/agent` `/stateless` `/sub` `/psub` `/ultra` `/giga` `/teams` `/swarm` `/pswarm`).
`/agent` is the primary interactive interface; delegation-enabled `/ultra`, `/giga` and team leads can match or
exceed the batch modes. `/swarm` (serial specialist coordination) and `/pswarm` (concurrent batches) are
execution styles for handing off a ready plan, not capability upgrades.

**Models & providers.** `/provider` switches the active provider; `/model` and `/setmodel` manage
per-agent models; `/effort` (or Shift+Tab) sets reasoning effort. Subscription accounts (Claude, Codex, Kimi, ...)
log in via the bundled CLIProxy sidecar: `/login <provider>` → browser OAuth → auto-registered `cliproxy` provider.
`/proxy status|update|restart` and `/ping` manage and diagnose it.

**Context & tokens.** Single-agent sessions auto-compact at `autoCompactTokenThreshold`. The docked footer
shows live context usage. `/compact [steering]` compacts now; `/tokens` / `/cost all` show the breakdown;
`/telemetry` opens the usage dashboard.

**Delegation.** A lead delegating work gets size-tiered results: small inline, medium summarized,
large spilled to disk with a `d:Agent#N` pointer the lead reads on demand via `read_delegation`.
Background delegations are awaited with `check_delegations(waitSeconds)`.

**Automation.** With `daemon.enabled` on, the watch/cron/status/bridge/webhook triggers saved in `config.json` run after
every start, each in one Mux process only; `/daemon` and the web UI add, mute and remove them. Webhooks and
bridges need `--serve`; in a terminal, status triggers also need `--daemon`. External systems drive Mux via `--stdio`, the serve HTTP/WS API, webhooks (with result
callbacks), or the Python SDK (`muxswarm` on PyPI).

**Sandbox.** `/sandbox [backend]` runs shell/REPL execution inside a Docker Sandboxes microVM (`docker`), a
container (docker-container/podman/gvisor/kata) or an OS wrapper; containers support a network allowlist.
Default is host execution.

**Self-service repair.** `/doctor` (health check, no model call), `/fix [what is wrong]` (diagnose + ordered
repair steps), `/refresh` (config+MCP+skills), `/reloadskills`, `/setup`.

## Troubleshooting quick reference

- Something is broken and you are not sure what: **`/doctor`**, then **`/fix <describe the problem>`**.
- A tool/MCP server is missing: `/tools` to see what loaded; `/refresh` to reconnect; raise
  `mcpConnectTimeoutSeconds` if a server is slow to start.
- Provider/auth errors: `/provider`, `/proxy status`, `/ping`, or re-`/login`. A model rejected by the proxy may
  need `/proxy update`.
- Model errors: `/model`, `/setmodel`, or `/setup`.
- Skills changed on disk: `/reloadskills`.
- Sandbox exec failing: `/sandbox host` to fall back, or check Docker/daemon is up.
- Webhook not firing: the trigger `id` must match the URL, Mux must run with `--serve` and the daemon must be on (`/daemon on`), a set
  `secret` requires `X-Hub-Signature-256` over the raw body, a `429` means the trigger's cooldown is active, and a
  `409` that the trigger is muted.
- Watch trigger not firing: `path` is a directory plus a filename pattern (`dir/*`), not a bare directory.
- Share guest can't connect: `/share --lan` for other machines (default is loopback only); check the firewall allows
  the share port; the full link including `#secret` is required.
- Full reference for any of the above: grep the matching `## Section` in `{{paths.context}}/DOCS.md`.
