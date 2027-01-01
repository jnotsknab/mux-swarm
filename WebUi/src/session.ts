// One thread: its /ws link and the conversation built from the events. Every event goes through reduce() once per
// frame, whatever the event rate. On (re)connect serve sends the whole kept history between replay_start and
// replay_end, so the conversation is rebuilt and nothing shows twice.
import { signal, batch } from 'mux';
import { api, withThread } from './api.js';
import { token, connection } from './connection.js';
import { prefs } from './prefs.js';
import { daemonFrame, daemonReset } from './ui/graph/daemon.js';
import { remoteSocket } from './ui/graph/remote.js';

/** A choice from the settings (the classic page's own storage key), with the classic default. */
export function opt(key: string, def: boolean): boolean;
export function opt(key: string, def: number): number;
export function opt(key: string, def: string): string;
export function opt(key: string, def: any): any {
  const v = prefs.value[key];
  return typeof v === typeof def ? v : def;
}

/** One line of the Log panel. */
export interface Entry { key: number; at: Date | null; level: 'error' | 'warning' | 'info' | 'debug'; text: string; source: string }
/** One sub-agent from its start to its end. "how" says how it ended; `panel` is the block it is listed in. */
export interface SubRow { key: number; agent: string; run: string; state: 'pending' | 'running' | 'done'; how: '' | 'ok' | 'bad' | 'off'; label: string; task: string; parts: any[]; summary: string; panel: Item; v: { value: number } }

export interface Item { kind: string; key: number; fresh: boolean; [k: string]: any }

const listeners = new Set<(s: Session, e: any) => void>();
export const onEvent = (fn: (s: Session, e: any) => void) => { listeners.add(fn); return () => { listeners.delete(fn); }; };

export const targetOf = (a: any): string => short(String((a && (a.path || a.command || a.code || a.filter || a.pattern || a.name || a.query || a.url || a.to || a.agentName || a.goal)) || '').split('\n')[0].slice(0, 160));
/** Tools whose name says something else than a user would: what is shown for them. */
const LABEL: Record<string, string> = { app_open: 'open extension', app_tool: 'use extension', ui_layout: 'arrange panels', ui_look: 'change the look' };
export const labelOf = (tool: string): string => LABEL[tool] || tool;
/** A long path keeps its end: that is the part that tells files apart. */
function short(t: string): string {
  if (!/^([a-z]:[\\/]|\/)/i.test(t)) return t;
  const parts = t.split(/[\\/]/).filter(Boolean);
  return parts.length > 3 ? '…/' + parts.slice(-2).join('/') : t;
}
/** The latest line of a reply as plain words, for the sidebar: no list signs, table rows or code. */
const gist = (buf: string) => {
  const lines = buf.replace(/```[^]*?(```|$)/g, '').split('\n').map((l) => l.trim()).filter((l) => /[a-z0-9]{2}/i.test(l.replace(/^([-*+]|\d+[.)]?)(\s+|$)/, '')) && !/^[|>]/.test(l));
  return (lines.reverse().find((l) => !/^([-*+]|\d+[.)])\s/.test(l)) || lines[0] || '').replace(/^([-*+]|\d+[.)])\s+|^#+\s*|`/g, '')
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1').replace(/(\*{1,3}|~~)(?=\S)(.*?\S)\1/g, '$2').replace(/(^|[^\w])_{1,2}(?=\S)([^_]*[^_\s])_{1,2}(?!\w)/g, '$1$2').replace(/\*\*/g, '').slice(0, 160);
};
const plain = (s: string) => String(s || '').replace(/\[\/?[a-z0-9 #_]*\]/gi, '');
/** Serve's own start-up lines: true on a terminal, noise at the top of every conversation here. */
const NOISE = /^(Web UI available at |\S+ has \d+ tools available$|Exited from .* interface successfully|Loaded session: |\[Daemon(:[^\]]+)?\] |Daemon starting \d+ trigger)/;
const MODES = ['/agent', '/swarm', '/pswarm', '/stateless'];
const LOG_MAX = 2000;
const keep = (key: string) => { try { return localStorage.getItem(key) || ''; } catch { return ''; } };

export class Session {
  items = signal<Item[]>([]);
  working = signal(false);
  status = signal('');
  ask = signal<Item | null>(null);
  /** When a question was last answered here. */
  answeredAt = 0;
  conn = signal('connecting');
  title = signal('');
  agent = signal('');
  now = signal('');
  since = signal(Date.now());
  failed = signal(false);
  unread = signal(false);
  /** A turn ended while its thread was on screen, and nothing was sent since: its face says "done". */
  finished = signal(false);
  draft = signal('');
  log = signal<Entry[]>([]);
  /** Warnings and errors that arrived since the Log panel was last open. */
  logUnread = signal(0);
  compacting = signal(false);
  files = signal<{ path: string; name: string }[]>([]);
  mode = signal('');
  resumed = signal('');
  /** The folder name this conversation is saved under, once serve has written it. */
  saved = signal('');
  decl = signal<Record<string, any>>({});
  chips = signal<Record<string, string>>({});
  /** The sub-agents at work, and those that ended since the last message. */
  subs = signal<{ key: number; agent: string; now: string; done: boolean; how: SubRow['how'] }[]>([]);
  visible = false;
  info = signal<any>({});

  private list: Item[] = [];
  private cur: Item | null = null;
  private calls = new Map<string, Item>();
  private seq = 0;
  private dirty = false;
  private replaying = false;
  private said = 0;
  private touched = new Set<Item>();
  private changed = new Set<Item | SubRow>();
  private lines: Entry[] = [];
  private logged = false;
  /** True from a command the user sent until the next prompt: what comes is its answer and always shows. */
  private reply = false;
  private turnAt = 0;
  /** The running turn was stopped by hand: it did not finish. */
  private halted = false;
  /** The block that takes the next sub-agents. A message, or a reply after it, closes it; its rows go on. */
  private roster: Item | null = null;
  private wrote = false;
  /** Sub-agents by run id, or by name when the server sends none (an older one). */
  private rows = new Map<string, SubRow>();
  /** Lines the page sent on its own; their echo is not shown. */
  private quiet = new Set<string>();
  private queue: any[] = [];
  private scheduled = false;
  private ws: WebSocket | null = null;
  private retry: any = 0;
  private closed = false;
  private historyFor: string[] = [];

  constructor(public id: string) {
    // What was typed and not sent survives a reload, one draft per thread.
    this.draft.value = keep('muxui.draft.' + id);
    this.draft.subscribe((v) => { try { if (v) localStorage.setItem('muxui.draft.' + id, v); else localStorage.removeItem('muxui.draft.' + id); } catch { /* storage blocked */ } });
    this.connect();
  }

  connect() {
    clearTimeout(this.retry);
    if (this.closed) return;
    // No socket before serve has accepted this page (sign-in, or serve is down).
    if (connection.peek() !== 'connected') { this.retry = setTimeout(() => this.connect(), 150); return; }
    if (this.ws) { this.ws.onclose = null; this.ws.close(); }
    this.conn.value = 'connecting';
    const far = remoteSocket(this.id), url = new URL(far || withThread('/ws?replay=all', this.id), location.href);
    if (!far) url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const held = far ? '' : token();
    if (held) url.searchParams.set('token', held);
    const ws = this.ws = new WebSocket(url);
    ws.onmessage = (m) => {
      for (const line of String(m.data).split('\n')) {
        if (!line) continue;
        let ev: any;
        try { ev = JSON.parse(line); } catch { ev = { type: 'body', text: line }; }
        if (ev && ev.type) this.push(ev);
      }
    };
    ws.onopen = () => { this.conn.value = 'open'; };
    ws.onclose = () => {
      this.conn.value = 'closed';
      this.working.value = false;
      this.retry = setTimeout(() => this.connect(), 1500);
    };
  }
  close() {
    this.closed = true;
    clearTimeout(this.retry);
    if (this.ws) { this.ws.onclose = null; this.ws.close(); }
  }
  /** One raw line to serve: a prompt, a command, an answer. */
  send(line: string): boolean {
    if (this.ws && this.ws.readyState === 1) { this.ws.send(line); return true; }
    return false;
  }
  stop() { this.send('__CANCEL__'); }
  /** A line the page sends for the user (ending a session before a command): no bubble and no divider for it. */
  sendQuietly(line: string): boolean { this.quiet.add(line.toLowerCase()); return this.send(line); }
  /** Empties the screen; the session keeps its history. A row offers to bring the text back. */
  clear(why = 'Screen cleared. The session keeps its history.') {
    this.wipe(why);
    this.flushViews();
  }
  restore(row: Item) {
    this.list = [...row.stash, ...this.list.filter((i) => i !== row)];
    this.dirty = true;
    this.flushViews();
  }
  readLog() { this.logUnread.value = 0; }
  emptyLog() { this.lines = []; this.log.value = []; this.logUnread.value = 0; }
  private wipe(why: string) {
    const stash = this.list.filter((i) => i.kind !== 'cleared');
    this.list = []; this.cur = null; this.roster = null; this.dirty = true;
    this.add({ kind: 'cleared', why, stash });
  }
  private flushViews() {
    for (const it of this.touched) it.text.value = it.buf;
    this.touched.clear();
    for (const it of this.changed) it.v.value++;
    this.changed.clear();
    if (this.dirty) { this.dirty = false; this.items.value = this.list.slice(); }
    if (this.logged) { this.logged = false; if (this.lines.length > LOG_MAX) this.lines.splice(0, this.lines.length - LOG_MAX); this.log.value = this.lines.slice(); }
  }

  private push(ev: any) {
    this.queue.push(ev);
    if (this.scheduled) return;
    this.scheduled = true;
    if (document.hidden) setTimeout(() => this.flush(), 50); else requestAnimationFrame(() => this.flush());
  }
  private flush() {
    this.scheduled = false;
    const q = this.queue;
    this.queue = [];
    const live: any[] = [];
    batch(() => {
      for (const ev of q) {
        // One event the page cannot read must not take the ones after it along.
        try { this.reduce(ev); } catch (e) { console.warn('could not read an event', ev.type, e); continue; }
        if (!this.replaying && ev.origin !== 'daemon') live.push(ev);
      }
      this.flushViews();
    });
    for (const ev of live) for (const fn of listeners) fn(this, ev);
  }

  private add(it: any): Item {
    it.key = ++this.seq;
    it.fresh = !this.replaying;
    this.list.push(it);
    this.dirty = true;
    return it;
  }
  private endText() {
    if (!this.cur) return;
    if (this.cur.kind === 'text') { this.line(gist(this.cur.buf) || 'Answered'); this.said = 0; }
    this.cur.done.value = true; this.cur = null;
  }
  private reset() {
    if (remoteSocket(this.id)) this.mode.value = '';   // another runtime: only its own history says it
    this.list = []; this.cur = null; this.calls = new Map(); this.dirty = true; this.historyFor = [];
    this.lines = []; this.logged = true; this.reply = false; this.turnAt = 0; this.roster = null; this.rows = new Map(); this.quiet.clear();
    this.ask.value = null; this.working.value = false; this.status.value = ''; this.title.value = ''; this.compacting.value = false;
    this.now.value = ''; this.failed.value = false; this.finished.value = false; this.decl.value = {}; this.subs.value = []; this.resumed.value = ''; this.saved.value = '';
  }
  private line(text: string) {
    this.now.value = text;
    this.since.value = Date.now();
  }
  private write(level: Entry['level'], text: string, source = '') {
    this.lines.push({ key: ++this.seq, at: this.replaying ? null : new Date(), level, text, source });
    this.logged = true;
    if (!this.replaying && (level === 'warning' || level === 'error')) this.logUnread.value = this.logUnread.peek() + 1;
  }
  /** A status line of the engine: always in the log; the settings decide whether the conversation shows it too. */
  private note(cat: string, level: string, text: string) {
    this.endText();
    this.add({ kind: 'note', cat, level, text, reply: this.reply });
  }

  private reduce(ev: any) {
    // The engine got a message while no session was open: say so, whatever the status settings hide.
    if (ev.origin !== 'daemon' && /^This is the main menu/.test(String(ev.message || ev.text || ''))) {
      this.working.value = false;
      return this.note('important', 'warning', 'Not delivered to an agent: no session was open. Send /agent, then the message again.');
    }
    // Daemon runs happen beside the conversation: they never appear in it and never mark it busy.
    if (ev.origin === 'daemon') {
      const text = plain(ev.message || (ev.tool ? 'Tool ' + ev.tool : ev.type === 'agent_turn_start' ? 'Run started' : ''));
      if (text) this.write(ev.type === 'error' || ev.type === 'warning' ? ev.type : 'info', text, String(ev.lane || 'daemon'));
      return daemonFrame(this.id, ev, !this.replaying);
    }
    if (this.sub(ev)) return;
    switch (ev.type) {
      case 'replay_start': this.replaying = true; this.reset(); daemonReset(this.id); return;
      case 'replay_end': this.replaying = false; this.unread.value = false; return;
      case 'session_wiped': this.wipe('Context wiped. Undo brings the text back on screen, not into the context.'); return;
      case 'user_input': return this.userInput(ev);
      case 'banner': this.reply = false; return;
      case 'agent_turn_start':
        this.endText(); this.working.value = true; this.failed.value = false; this.finished.value = false; this.since.value = Date.now(); this.reply = false;
        this.turnAt = this.replaying ? 0 : Date.now();
        this.agent.value = this.info.peek().agent || this.agent.peek() || ev.agent || '';
        this.add({ kind: 'turn', agent: ev.agent || 'Agent', at: ev.timestamp ? new Date(ev.timestamp) : this.replaying ? null : new Date() });
        return;
      case 'agent_turn_end':
        this.endText();
        this.add({ kind: 'turnend', ms: this.turnAt ? Date.now() - this.turnAt : 0, v: signal(0), tokens: Number(ev.tokens) || 0, cached: 0, path: '' });
        this.turnAt = 0;
        return;
      case 'thinking_start':
        this.working.value = true;
        this.status.value = 'Thinking'; return;
      case 'thinking_update': {
        // "calling: a, b, c" lists every call of the turn; the tool rows already show them, with their results.
        const t = plain(String(ev.status || 'Thinking')).replace(/^\[|\]$/g, '');
        if (!/^calling:/i.test(t)) this.status.value = t;
        return;
      }
      case 'thinking_end': return;
      case 'stream': {
        const kind = ev.reasoning ? 'reasoning' : 'text';
        const who = ev.agent || '';
        this.working.value = true;
        if (!ev.reasoning) this.wrote = true;
        if (!this.cur || this.cur.kind !== kind || this.cur.agent !== who) {
          this.endText();
          this.cur = this.add({ kind, agent: who, text: signal(''), buf: '', done: signal(false) });
        }
        this.cur.buf += ev.text || '';
        this.touched.add(this.cur);
        this.status.value = ev.reasoning ? 'Thinking' : 'Writing';
        // A reply that goes on after an error is not a failed turn any more.
        if (!ev.reasoning) this.failed.value = false;
        // The sidebar line changes with each finished sentence, at most every 1.5 s: per token it would only flicker.
        if (ev.reasoning) { if (this.now.peek() !== 'Thinking') this.line('Thinking'); }
        else if (Date.now() - this.said > 1500) { const g = gist(this.cur.buf.replace(/[^.!?:\n]*$/, '')) || 'Writing'; if (g !== this.now.peek()) { this.said = Date.now(); this.line(g); } }
        return;
      }
      case 'stream_end': this.endText(); return;
      case 'tool_call': {
        const it = this.call(ev);
        this.working.value = true;
        this.endText();
        this.add(it);
        this.status.value = 'Running ' + labelOf(it.tool);
        this.line(labelOf(it.tool) + ' ' + targetOf(it.args));
        return;
      }
      case 'tool_result': case 'function_result': {
        const c = this.result(ev, (it) => this.add(it));
        // A result told only as a summary has no call to sit under.
        if (!c && ev.summary) this.note('task', 'info', String(ev.summary).slice(0, 200));
        this.status.value = 'Thinking';
        return;
      }
      case 'task_complete': {
        const summary = String(ev.summary || '').trim(), trivial = !summary || /^sub[-\s]?task$/i.test(summary);
        // The shared completion tool reports as "Task"; on a server that does not say whose it is, it belongs to a sub-agent at work.
        if (ev.agent === 'Task' && [...this.rows.values()].some((r) => !r.run && (r.state !== 'done' || r.panel === this.roster))) return;
        if (!trivial) { this.endText(); this.add({ kind: 'done', agent: ev.agent || 'Agent', summary }); }
        return;
      }
      case 'task_start': case 'task_done':
        if (ev.message) { this.write('info', plain(ev.message)); if (!this.compacting.peek()) this.note('task', 'info', plain(ev.message)); }
        return;
      case 'confirm_request': case 'select_request': case 'multiselect_request': case 'input_request': {
        this.endText();
        const it = this.add({ kind: 'ask', ev, answer: signal(null), sent: signal(false), busy: ev.origin !== 'subagent' || this.working.value });
        this.ask.value = it;
        this.working.value = false;
        this.line(plain(ev.prompt || 'Needs an answer').split('\n')[0]);
        return;
      }
      case 'prompt':
        this.endText();
        // A question asked at the idle prompt closes when the next prompt opens.
        if (this.ask.value) { this.ask.value.answer.value = '(closed)'; this.ask.value = null; }
        if (this.working.value && !this.visible && !this.replaying) this.unread.value = true;
        if (this.working.value && !this.replaying && !this.failed.value && !this.halted) this.finished.value = true;
        // What still came in after the stop does not say how the turn ended.
        if (this.halted && !this.failed.value && this.now.peek() !== 'Stopped') this.line('Stopped');
        this.halted = false;
        this.working.value = false; this.status.value = ''; this.reply = false;
        if (this.compacting.peek()) this.compacted(null);
        // One in the background works on after the turn. An older server does not say when one ends: there the turn is the end.
        for (const r of this.rows.values()) if (r.state !== 'done' && !r.run) this.update(r, 'done', 'ended', 'off');
        this.tidySubs();
        for (const [id, c] of this.calls) if (!c.sub || c.sub.state === 'done') { if (!c.result.value) c.result.value = { text: 'No result (the turn ended).', error: true, ms: null }; this.calls.delete(id); }
        return;
      case 'success': case 'info': case 'warning': case 'error': {
        const message = String(ev.message || '');
        if (!message || NOISE.test(message)) return;
        const text = plain(message), level = ev.type === 'success' ? 'info' : ev.type;
        this.write(level, text);
        if (ev.type === 'error') { this.failed.value = true; this.line(text); }
        if (ev.muted || /^\[Daemon(:[^\]]+)?\]/.test(text.trim())) return;
        if (/Cancelled by client|Turn cancelled by user/.test(text)) { this.halted = true; this.note('stopped', 'info', 'Stopped.'); return this.line('Stopped'); }
        if (/^Undid last exchange/.test(text)) this.undone();
        // The compaction card says what these lines say.
        if (ev.type !== 'error' && (this.compacting.peek() || /^\W*(Compact|Pre-compaction)/i.test(text))) return this.note('compact', ev.type, text);
        this.note(ev.type === 'error' ? 'error' : / now on \S+ - | model \u2192 /.test(text) ? 'important' : ev.type === 'warning' ? 'warn' : 'status', ev.type, text);
        return;
      }
      case 'body': case 'markup': {
        const raw = String(ev.text || ev.message || ''), text = ev.type === 'markup' ? plain(raw) : raw;
        if (!text.trim()) return;
        // The engine tells a terminal user to type /sub; here it is a button.
        const hint = /^\W*(?:\[AGENT\]\s*)?(\S+) is configured with delegation capabilities/i.exec(plain(raw));
        if (hint) {
          this.write('info', text);
          if (!this.list.some((i) => i.kind === 'hint' && i.agent === hint[1])) { this.endText(); this.add({ kind: 'hint', agent: hint[1] }); }
          return;
        }
        const list = listing(text);
        if (list) { this.endText(); this.add({ kind: 'listing', ...list, text }); return; }
        if (!this.reply && text.length <= 200) { this.write('info', text); return this.note('status', 'info', text); }
        this.endText();
        this.add({ kind: 'out', text });
        return;
      }
      case 'panel': {
        const title = plain(ev.title), list = /^Loaded Skills/i.test(title) ? skillRows(title, plain(ev.content)) : null;
        if (list) { this.endText(); this.add({ kind: 'listing', ...list, text: plain(ev.content) }); return; }
        this.endText(); this.add({ kind: 'out', title, text: plain(ev.content) }); return;
      }
      case 'table': this.endText(); this.add({ kind: 'table', columns: ev.columns || [], rows: ev.rows || [] }); return;
      case 'step': { const t = `Step ${ev.number ?? ''}: ${plain(ev.title)}`; this.write('info', t); return this.note('status', 'info', t); }
      case 'debug': {
        const raw = String(ev.message || ''), text = plain(raw);
        if (!text.trim()) return;
        this.write('debug', text);
        const saved = /\[AGENT SESSION\] Saved to (.*[\\/]([^\\/\s]+))\s*$/.exec(raw);
        const used = /^\s*Total Tokens:\s*([\d,]+)(?:\s*-\s*Cached Tokens:\s*([\d,]+))?/i.exec(text);
        if (saved || used) {
          if (saved) this.saved.value = saved[2];
          let end: Item | undefined;
          for (let i = this.list.length - 1; i >= 0 && !end; i--) if (this.list[i].kind === 'turnend') end = this.list[i];
          if (!end) return;
          if (saved) end.path = saved[1];
          if (used) { end.tokens = +used[1].replace(/,/g, ''); end.cached = +(used[2] || '0').replace(/,/g, ''); }
          this.changed.add(end);
          return;
        }
        this.note(this.compacting.peek() || /Compaction/.test(text) ? 'compact' : 'debug', 'debug', text);
        return;
      }
      case 'compaction_start':
        this.status.value = 'Compacting';
        this.compactCard();
        return;
      case 'compaction_done': this.compacted(ev); return;
      case 'ext_panel': {
        const id = ev.extension + '/' + ev.id, d = { ...this.decl.value };
        if (ev.op === 'close') delete d[id];
        else d[id] = ev.op === 'open' ? { extension: ev.extension, id: ev.id, title: ev.title, view: ev.view, placement: ev.placement } : { ...d[id], view: ev.view };
        this.decl.value = d;
        return;
      }
    }
  }

  private compactCard() {
    if (this.compacting.peek()) return;
    this.endText();
    this.compacting.value = true;
    this.add({ kind: 'compact', v: signal(0), state: 'running', from: 0, to: 0 });
  }
  private compacted(ev: any) {
    this.compactCard();
    for (let i = this.list.length - 1; i >= 0; i--) {
      const it = this.list[i];
      if (it.kind !== 'compact') continue;
      it.state = ev ? 'done' : 'ended';
      it.from = Number(ev?.fromTokens) || 0;
      it.to = Number(ev?.toTokens) || 0;
      this.changed.add(it);
      break;
    }
    this.compacting.value = false;
  }
  /** /undo dropped the last exchange from the context: say so on the messages that are gone. */
  private undone() {
    for (let i = this.list.length - 1; i >= 0; i--) {
      const it = this.list[i];
      if (it.kind !== 'user' || it.undone) continue;
      for (let j = i; j < this.list.length && this.list[j].kind !== 'command'; j++) this.list[j] = { ...this.list[j], undone: true };
      this.dirty = true;
      return;
    }
  }

  private call(ev: any): any {
    let args = ev.args;
    try { args = typeof args === 'string' ? JSON.parse(args) : args; } catch { args = { input: ev.args }; }
    const it: any = { kind: 'tool', tool: String(ev.tool || 'tool'), agent: ev.agent || '', args: args || {}, result: signal(null), at: this.replaying ? 0 : Date.now() };
    this.calls.set(ev.callId, it);
    return it;
  }
  private result(ev: any, place: (it: any) => void): Item | undefined {
    let c = this.calls.get(ev.callId);
    const raw = ev.result ?? ev.output ?? ev.content ?? ev.text ?? '';
    // Some paths report only the result: show it with a row of its own.
    if (!c && ev.tool) place(c = { kind: 'tool', tool: String(ev.tool), agent: ev.agent || '', args: {}, result: signal(null), at: 0, key: 0, fresh: false } as Item);
    if (c) {
      c.result.value = { text: typeof raw === 'string' ? raw : JSON.stringify(raw, null, 2) ?? '', error: !!ev.isError, ms: c.at && !this.replaying ? Date.now() - c.at : null };
      this.calls.delete(ev.callId);
    }
    return c;
  }

  // ---- sub-agents
  /** An event of a sub-agent changes its row and nothing else: not the reply being written, nor whether the thread is at work.
   *  True when it was one. Questions and what the page does for everybody go on to reduce(). */
  private sub(ev: any): boolean {
    if (ev.type === 'delegation') {
      if (this.roster && this.wrote) this.roster = null;
      if (!this.roster) this.endText();
      const r = this.row(String(ev.run || ''), String(ev.to || 'Agent'));
      r.task = String(ev.task || '');
      this.update(r, 'pending', 'delegated');
      return true;
    }
    const run = String(ev.run || ''), lane = ev.origin === 'subagent' ? String(ev.lane || '').replace(/^sub:/, '') : '';
    const name = String(ev.type === 'delegation_end' ? ev.to : ev.agent && ev.agent !== 'Task' ? ev.agent : lane);
    let r = this.rows.get(run || name);
    if (!run && !lane && !r) return ev.type === 'delegation_end';
    switch (ev.type) {
      case 'agent_turn_start': case 'agent_turn_end': case 'thinking_start': case 'thinking_update': case 'thinking_end': case 'stream': case 'stream_end':
      case 'tool_call': case 'tool_result': case 'function_result': case 'task_complete': case 'delegation_end': break;
      case 'task_start': case 'task_done': case 'success': case 'info': case 'warning': case 'debug': case 'error': {
        if (!run) return false;
        const text = plain(ev.message), level = ev.type === 'error' || ev.type === 'warning' || ev.type === 'debug' ? ev.type : 'info';
        if (!text.trim()) return true;
        this.write(level, text, r?.agent || name);
        // What goes wrong in a sub-agent is not the end of this turn.
        if (!ev.muted) this.add({ kind: 'note', cat: ({ error: 'error', warning: 'warn', debug: 'debug' } as any)[level] || (/^task_/.test(ev.type) ? 'task' : 'status'), level, text });
        return true;
      }
      default: return false;
    }
    // Without run ids a name that starts again after its end is another sub-agent.
    if (r && !run && r.state === 'done' && r.how !== 'off' && ev.type === 'agent_turn_start') { this.rows.delete(name); r = undefined; }
    if (!r) { if (!name || /_end$/.test(ev.type)) return true; r = this.row(run, name); }
    const ended = (status: string) => { const [label, how] = ({ success: ['completed', 'ok'], cancelled: ['stopped', 'off'], partial: ['incomplete', 'bad'] } as any)[status] || ['failed', 'bad']; this.update(r!, 'done', label, how); };
    if (ev.type === 'delegation_end') { ended(ev.status); return true; }
    if (r.state === 'done' && (run || r.how !== 'off')) return true;
    switch (ev.type) {
      case 'task_complete': {
        if (ev.agent === 'Task') return true;
        const summary = String(ev.summary || '').trim();
        if (summary && !/^sub[-\s]?task$/i.test(summary)) r.summary = summary;
        ended(ev.status || 'success');
        return true;
      }
      case 'agent_turn_start': this.update(r, 'running', 'working'); return true;
      case 'thinking_start': this.update(r, 'running', 'thinking'); return true;
      case 'stream': {
        if (ev.reasoning) return true;
        const tail = r.parts[r.parts.length - 1];
        if (tail?.kind === 'text') tail.buf += ev.text || ''; else r.parts.push({ kind: 'text', buf: String(ev.text || '') });
        this.update(r, 'running', 'writing');
        return true;
      }
      case 'tool_call': {
        const it = this.call(ev);
        it.key = ++this.seq; it.sub = r;
        r.parts.push(it);
        this.update(r, 'running', labelOf(it.tool));
        return true;
      }
      case 'tool_result': case 'function_result':
        this.result(ev, (it) => { it.key = ++this.seq; r!.parts.push(it); });
        this.update(r, 'running', 'working');
        return true;
    }
    return true;
  }
  private row(run: string, agent: string): SubRow {
    const id = run || agent, old = this.rows.get(id);
    if (old && (run || old.state !== 'done')) return old;
    if (!this.roster) { this.roster = this.add({ kind: 'roster', v: signal(0), rows: [] as SubRow[] }); this.wrote = false; }
    const r: SubRow = { key: ++this.seq, agent, run, state: 'pending', how: '', label: 'delegated', task: '', parts: [], summary: '', panel: this.roster, v: signal(0) };
    this.rows.set(id, r);
    this.roster.rows.push(r);
    return r;
  }
  private update(r: SubRow, state: SubRow['state'], label: string, how: SubRow['how'] = '') {
    r.state = state; r.label = label; r.how = how;
    this.changed.add(r); this.changed.add(r.panel);
    const s = { key: r.key, agent: r.agent, now: label === 'delegated' ? r.task.split('\n')[0] || label : label, done: state === 'done', how }, list = this.subs.value, at = list.findIndex((x) => x.key === r.key);
    if (at < 0) this.subs.value = [...list, s];
    else if (list[at].now !== s.now || list[at].done !== s.done || list[at].how !== s.how) this.subs.value = list.map((x, i) => (i === at ? s : x));
  }
  /** Those that ended leave the sidebar; their rows in the conversation stay. */
  private tidySubs() { if (this.subs.value.some((s) => s.done)) this.subs.value = this.subs.value.filter((s) => !s.done); }

  private userInput(ev: any) {
    const text = String(ev.text || '').trim();
    if (!text || text === '__CANCEL__') return;
    if (this.quiet.delete(text.toLowerCase())) { if (/^\/(qc|exit)$/i.test(text)) { this.mode.value = ''; this.title.value = ''; this.resumed.value = ''; this.saved.value = ''; } return; }
    const ask = this.ask.value;
    if (ask) { if (!this.replaying) this.answeredAt = Date.now(); ask.answer.value = text; this.ask.value = null; this.working.value = ask.busy; return; }
    // The next sub-agents get a block of their own, below this message; those at work stay in theirs.
    this.roster = null; this.tidySubs();
    // A steering message lands after the text being written, which goes on in its own place.
    if (!ev.steer) this.endText();
    const [cmd, arg] = text.split(/\s+/);
    if (cmd.startsWith('/') && !text.includes('\n')) {
      const c = cmd.toLowerCase();
      if (MODES.includes(c)) {
        this.mode.value = c.slice(1); this.title.value = ''; this.resumed.value = ''; this.saved.value = ''; this.reply = false;
        if (this.list.some((i) => i.kind !== 'note')) this.add({ kind: 'divider', text: 'New session' });
        return;
      }
      if (c === '/qc' || c === '/exit') { this.mode.value = ''; this.title.value = ''; this.resumed.value = ''; this.saved.value = ''; this.reply = false; this.add({ kind: 'divider', text: 'Session ended. It is saved in the sidebar.' }); return; }
      this.reply = true;
      this.add({ kind: 'command', text });
      if (c === '/compact') this.compactCard();
      if (c === '/resume' && arg) this.history(arg);
      return;
    }
    this.reply = false;
    this.add({ kind: 'user', text, steer: !!ev.steer, at: ev.timestamp ? Date.parse(ev.timestamp) : this.replaying ? 0 : Date.now() });
    if (!this.title.value) this.title.value = text.replace(/\[file:[^\]]*\]\s*/g, '').split('\n')[0].slice(0, 300);
    this.failed.value = false; this.finished.value = false;
    if (!ev.steer) { this.working.value = true; this.line('Starting'); }
  }

  /** The saved conversation of a resumed session, drawn where the /resume happened. */
  private history(id: string) {
    this.resumed.value = id; this.saved.value = id;
    this.mode.value = 'agent';
    if (this.historyFor.includes(id)) return;
    this.historyFor.push(id);
    const box = this.add({ kind: 'history', id, parts: signal(null) });
    loadHistory(id, this.id).then((parts) => {
      // After a reload the saved file also holds what was said since the resume, which the replay adds below: cut it here.
      const later: string[] = [];
      for (const i of this.list.slice(this.list.indexOf(box) + 1)) { if (i.kind === 'divider') break; if (i.kind === 'user') later.push(i.text.trim()); }
      const asked = parts.map((p, i) => (p.kind === 'user' ? i : -1)).filter((i) => i >= 0), from = asked[asked.length - later.length];
      if (later.length && from !== undefined && parts[from].text.trim() === later[0]) parts = parts.slice(0, from);
      box.parts.value = parts;
      const first = parts.find((p) => p.kind === 'user');
      if (first) this.title.value = first.text.split('\n')[0].slice(0, 300);
    }, (e) => { box.parts.value = [{ kind: 'note', level: 'warning', text: 'Could not load the saved conversation: ' + e.message, key: 1 }]; });
  }
}

interface Listing { title: string; note: string; groups: { title: string; rows: [string, string][]; pre: string[] }[] }
/** The command reference (/help) comes as aligned text; as a table it can be read in any width. */
function listing(text: string): Listing | null {
  if (!/^\W*Mux-Swarm\s+\u2014/.test(text)) return null;
  const [head, ...lines] = text.trim().split(/\r?\n/), at = head.indexOf('\u2014'), groups: Listing['groups'] = [];
  for (const raw of lines) {
    if (!raw.trim()) continue;
    if (!/^\s/.test(raw)) { groups.push({ title: raw.trim(), rows: [], pre: [] }); continue; }
    if (!groups.length) groups.push({ title: '', rows: [], pre: [] });
    const g = groups[groups.length - 1], m = /^(\S+(?:\s+<[^>]+>)?)\s{2,}(.+)$/.exec(raw.trim());
    if (m) g.rows.push([m[1], m[2]]); else g.pre.push(raw.trim());
  }
  return { title: head.slice(0, at).trim(), note: head.slice(at + 1).trim(), groups };
}
function skillRows(title: string, text: string): Listing | null {
  const rows: [string, string][] = [];
  for (const line of text.split(/\r?\n/).map((l) => l.trim()).filter(Boolean)) {
    const m = /^(\S+)\s{2,}(.+)$/.exec(line);
    if (m) rows.push([m[1], m[2]]); else if (rows.length) rows[rows.length - 1][1] += ' ' + line; else rows.push([line, '']);
  }
  return rows.length ? { title: 'Skills', note: (/\((\d+)\)/.exec(title)?.[1] || rows.length) + ' loaded', groups: [{ title: '', rows, pre: [] }] } : null;
}

export async function loadHistory(id: string, thread: string): Promise<any[]> {
  const j = await api(`/api/download/sessions/${encodeURIComponent(id)}/agent_session.json`, {}, thread);
  const data = typeof j === 'string' ? JSON.parse(j) : j;
  const messages: any[] = data?.stateBag?.InMemoryChatHistoryProvider?.messages || [];
  const out: any[] = [], calls = new Map<string, any>();
  let key = 0;
  const short = (v: any) => (typeof v === 'string' ? v : JSON.stringify(v, null, 2) || '').replace(/[A-Za-z0-9+\/=]{2000,}/g, '[binary data]');
  for (const m of messages) {
    const role = String(m.role || '').toLowerCase();
    for (const c of m.contents || []) {
      const t = c.$type || c.type;
      if (t === 'reasoning' && c.text) out.push({ kind: 'reasoning', text: signal(c.text), done: signal(true), key: ++key });
      else if (t === 'text' && c.text && (role === 'user' || role === 'assistant')) {
        out.push(role === 'user' ? { kind: 'user', text: c.text, key: ++key } : { kind: 'text', text: signal(c.text), done: signal(true), key: ++key });
      } else if (t === 'functionCall') {
        const it = { kind: 'tool', tool: c.name, args: c.arguments || {}, result: signal<any>(null), key: ++key };
        calls.set(c.callId, it);
        out.push(it);
      } else if (t === 'functionResult') {
        const it = calls.get(c.callId);
        if (it) it.result.value = { text: short(c.result), error: false, ms: null };
      }
    }
  }
  return out;
}
