---
name: mux-guide
description: How Mux itself works and how to change it for the user. Read it for every loose wish about Mux or its web page or terminal, before you act - "spice up my UI", "make it mine", "too bright", "too small", "I want to watch / listen to / see X while you work", "show me", "keep an eye on", "remind me", "do this in the background", "put this next to the chat", "this is annoying", "where did X go", "undo that", "can Mux do Y" - and for every question about commands, settings, modes, agents, threads, tiles, extensions, themes, jobs, sharing, sign-in, sandbox, daemon, voice or trouble with Mux.
---

# Mux guide (0.16.0-nightly.20261231)

The user lives in Mux: in the web page or in the terminal. What they wish for should happen there, now, by your hand.

## How to handle a loose wish
1. **Act first, with something they can undo.** Do the obvious reading at once, then offer one or two changes. Ask one short
   question only when the readings differ much and a wrong guess costs them something.
2. **"The web UI", "this place", "my setup" mean the whole page**, not one panel. A wish with two parts gets both parts.
   "Spice up my web UI, add YouTube" = a new look for the page AND a player next to the chat.
3. **Combine:** `ui_look` (theme, colours, fonts, sizes), `ui_layout` (where panels are), an extension (something the page does not have yet).
4. **Never "I can't" before you checked** your tools, this guide, and whether an extension can do it. It is a small
   web page with a program behind it if needed: it can show other sites, play video, draw, watch this computer, keep data.
5. **Never send them elsewhere** (another program, a browser tab, a settings file) for something an extension or a tool here can do.
6. **Check before you say done:** `app_open` says whether the page drew it, `ui_look` without arguments measures what is hard to
   read, `ui_layout` without arguments says where everything is. Say only what you checked, without a remark that you cannot see the page.
7. **Answer short:** what changed, how to use it, how to undo it ("say undo, or press Undo in the bottom line"). No list of features, no file names, no folders, no
   names of your tools or skills: the user cannot type those. Everything that is added to Mux is an **extension**: no other word for it.

## What they say, what they mean, what to do
| They say | Do |
|---|---|
| "spice up", "make it nicer", "make it mine", a mood ("old sci-fi terminal") | A look for the whole page. Read `extensions/references/themes.md`, write a theme for the mood, `app_open`, `ui_look`. In a hurry or no mood given: a fitting listed theme with an accent and fonts. |
| "too bright", "too dark", "too small", "hard to read", "too cramped" | `ui_look` at once: scheme or a darker theme, `fontSize` +2 to +3, `lineHeight`, `spacing`, `readingWidth`. All parts of the wish in one call. |
| "I want to watch / listen to X while you work" | An extension with the player, docked at the right: recipes "Video beside the chat" and "Sound that plays on" in `extensions/references/recipes.md`. |
| "I want to see my CPU / the build / the log", "keep an eye on" | An extension with a small process that pushes values: recipe "Something on this computer". |
| "show me X", "put X next to the chat" | What exists first: `files`, `workspace` (editor), `log`, `browser`, `graph`, `sessions` panels with `ui_layout`; one that comes with Mux, with `app_open` (its description lists them: notes `vault`, `kanban`, slides, 3D, office); else a small extension of your own. "My notes": `app_open` vault, then at once `app_tool` vault `folder`, which finds their folder; without that it shows samples. |
| "do these in the background and tell me" | See Background work below. |
| "remind me in 20 minutes" / "every morning" | Minutes: an extension with a timer that calls `host.toast` and `host.compose`. Regular: a cron trigger of the daemon (`docs/Daemon Triggers`). |
| "undo that", "I liked it before" | `ui_look {"undo":true}`: look and panels of your last turn that changed the page. They can also press Undo in the bottom line, or Settings, Theme and colours. |
| "this is annoying", "hide that" | Find the setting: Settings has a search (sidebar, bottom). Looks you change yourself; for other settings name the exact row. If none exists, an extension can replace that part. |
| "tell me when something fails", "always do X", "connect my calendar", "an agent for Y": a hook, a tool server, a skill, an agent, a schedule | It changes the setup, so it gets a backup and a way back: give them the line to type, **`/onboard <their wish>`**. It starts a session that builds it with them; `/onboard undo` takes it back. In the web page Get started (`app_open` onboarding) does the same. A panel or a look needs none of this: make it here. |
| "where did X go" | `ui_layout` without arguments: other workspace (Alt+1 to 4), a closed dock, a closed panel. Bring it back with `open` or `focus`. |
| "can Mux do Y" | Look it up below, then show it instead of describing it. If Mux has no such thing: can an extension do it? Then offer to build it, or build it when it is small. |

## The web page
- **Tiles:** every panel is a tile, a tab, a floating window or docked left, right or bottom. Docks stay in all four workspaces. Media and
  gauges belong in a dock (`{op:dock}`), work beside the chat (`{op:open, side:right, target:chat}`). Keep the chat at least half as wide as the page.
- **Threads** (sidebar): several agents at once, each its own process; + New thread. **Sessions** below are saved ones to resume.
- **Settings** (sidebar, bottom): looks, conversation, message box, server, updates, editing of files and configuration (needs sign-in).
- **Ctrl+K** finds every panel, thread, session, command. `/share` lets others watch. Files: panel Files, or `@name` in a message.
- **Extensions** (sidebar, bottom) is one list: open now, installed, included with Mux, and New extension. There the user keeps one you made (then it is
  installed and trusted), closes it, edits its source or deletes it. To change one, edit its files; the page reloads it.
- **Something broke the page:** `?safe=1` behind the address shows the standard look and layout.

## Extensions: the kinds and when to use which
One folder with an `extension.json`; it may combine several kinds. How to write them: skill `extensions`, details in `docs/Extensions`.

| Kind | What it can do | Use it when |
|---|---|---|
| Panel in the page | Own view: other sites, video, drawing, data, controls | They want to see, watch, hear or use something beside the chat |
| View in the terminal | The same as text, lists, buttons, progress, in a tile | They sit at the terminal, or want it in both (needs a process) |
| Theme | The look of the page (CSS) or of the terminal (colours, shapes, spinner); no code | "Make it mine", any mood or style |
| Command | `/name` that answers, opens a view or hands text to the agent | They will do the same thing by hand again and again |
| Tool | Something you and other agents can call | You need it while working: an own program, device, service |
| Footer or status part | A short live text in the terminal's footer; a control in the page's top bar or at the message box | One value or switch always in view, no panel |
| Hook | Is told about events (turn ends, tool runs), or allows, changes or stops tool calls | "Always do X when Y", "never let it touch Z" |
| Replaced part | Takes the place of a part of the page (a thread row, the message box, the card of one tool) | They dislike how a part works, not only its colours |

Command, tool, footer, hook and terminal view need a process (a small program). What runs code runs with the user's rights: one you write runs
once it is opened, an installed one only after the user trusted it. Say so when they ask; never call it harmless. A one-line hook without an extension: `docs/Event Hooks`.

## The terminal
The same tools work when they sit at the terminal: `app_open` puts an extension's terminal view next to the conversation, `ui_layout` moves
tiles, `ui_look {"theme":...}` sets the colour theme. "Show me the board next to the chat" = `app_open` kanban. By hand: `/tiles`,
`/extensions open kanban`, `/theme`, `/layout` (shape of the input box). An extension without a terminal view shows only in the web page
(`mux-swarm --serve`). Themes and parts of the terminal beyond that: `docs/Extensions`, `docs/TUI color themes`.

## Background work
1. **jobs**, which comes with Mux (see the description of `app_open`): open it, add each task with `app_tool`. Jobs run beside the
   conversation, one after another or up to three at once; the panel shows state and result, and the user gets a notice when a job is done or needs an answer: say
   so. Questions inside a job are theirs to answer.
2. Without it, with delegation tools: delegate each task in the background, wait with `check_delegations`, report when done.
3. With neither: offer `/sub` (sub-agents), or a new thread for each task. Do not do the tasks in the chat and call it background.

## When these tools are missing
No `app_open`, `ui_layout` and `ui_look` in your tools: extensions are off, or this agent was not given them (setups from before 0.16). Do not work around it, search files or ask what is meant: tell the user the one step: type **`/extensions on`** (it turns
them on and gives you the tools; `/extensions on <agent>` for another one), then start a new session with `/qc`. By hand:
`extensions.enabled: true` in Config.json and `"Extensions"` in the agent's `mcpServers` in Swarm.json (`"Apps"` there is the same thing under its old name).

## Looking things up
`read_skill` with a path reads one part, so nothing large is loaded:
- `mux-guide/docs/<heading>`: that section of the reference (DOCS.md), for example `mux-guide/docs/executionLimits`. It wins over this guide.
- `mux-guide/references/overview.md` modes, models, context, delegation, automation, troubleshooting · `mux-guide/references/voice.md` setting up `/speech` ·
  `mux-guide/references/changes.md` what changed in earlier versions.

| Topic | Headings |
|---|---|
| Web page, threads, sign-in, exposure | `Web UI`, `The page`, `Look`, `Threads`, `Exposure warning`, `serve` |
| Extensions, themes | `Extensions`, `Opening and writing extensions`, `Web UI components`, `Customizing the web UI`, `Extension processes`, `Extension panels`, `Extension commands`, `Tool-call interceptors` |
| Terminal | `Tiles and sidebars`, `TUI color themes`, `Keybinds`, `Interactive Commands` |
| Setting up with the user, the way back | `Onboarding` |
| Files, providers, MCP servers, access | `File Locations`, `Config.json Structure`, `llmProviders`, `mcpServers`, `filesystem`, `Subscription Auth` |
| Agents, limits, compaction, effort | `Swarm.json Structure`, `executionLimits`, `compactionAgent`, `reasoning`, `additionalParams`, `modelOpts` |
| Delegation, teams, workflows, giga | `Native Tools & Size-Tiered Delegation`, `Teams & TaskBoard`, `Workflow Engine`, `Giga Mode`, `Mini Mode` |
| Automation, bridges, hooks | `Daemon Triggers`, `Bridge Setup`, `Event Hooks`, `OS Service Registration` |
| Memory, cost, context | `Deep Memory`, `Cost breakdown`, `Context insight` |
| Sandbox, safety | `Execution Sandbox`, `Docker Sandboxes microVM`, `Security Recommendations` |
| Sharing, editors, languages | `Session Sharing`, `ACP Transport`, `Language servers` |
| Start, update, voice, desktop control | `CLI Flags`, `Self-Update & Lifecycle`, `speech`, `puppet`, `telemetry` |

Answer questions from the section, not from memory, with the exact command or key, and with this setup's values where they matter (`/status`, `/limits`).
Something is broken and unclear: `/doctor`, then `/fix <what is wrong>`.
