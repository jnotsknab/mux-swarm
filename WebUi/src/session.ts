// One thread: its /ws link and the conversation built from the events. Every event goes through reduce() once per
// frame, whatever the event rate. On (re)connect serve sends the whole kept history between replay_start and
// replay_end, so the conversation is rebuilt and nothing shows twice.
import { signal, batch } from 'mux';
import { api, withThread } from './api.js';
import { token, connection } from './connection.js';
import { daemonFrame, daemonReset } from './ui/graph/daemon.js';
import { remoteSocket } from './ui/graph/remote.js';

export interface Item { kind: string; key: number; fresh: boolean; [k: string]: any }

const listeners = new Set<(s: Session, e: any) => void>();
export const onEvent = (fn: (s: Session, e: any) => void) => { listeners.add(fn); return () => { listeners.delete(fn); }; };

export const targetOf = (a: any): string => short(String((a && (a.path || a.command || a.code || a.filter || a.pattern || a.name || a.query || a.url || a.to || a.agentName || a.goal)) || '').split('\n')[0].slice(0, 160));
/** A long path keeps its end: that is the part that tells files apart. */
function short(t: string): string {
  if (!/^([a-z]:[\\/]|\/)/i.test(t)) return t;
  const parts = t.split(/[\\/]/).filter(Boolean);
  return parts.length > 3 ? '…/' + parts.slice(-2).join('/') : t;
}
/** The latest line of a reply as plain words, for the sidebar: no list signs, table rows or code. */
const gist = (buf: string) => {
  const lines = buf.replace(/```[^]*?(```|$)/g, '').split('\n').map((l) => l.trim()).filter((l) => /[a-z0-9]{2}/i.test(l.replace(/^([-*+]|\d+[.)]?)(\s+|$)/, '')) && !/^[|>]/.test(l));
  return (lines.reverse().find((l) => !/^([-*+]|\d+[.)])\s/.test(l)) || lines[0] || 'Writing').replace(/^([-*+]|\d+[.)])\s+|^#+\s*|\*\*|`/g, '').slice(0, 160);
};
const plain = (s: string) => String(s || '').replace(/\[\/?[a-z0-9 #_]*\]/gi, '');
/** Serve's own start-up lines: true on a terminal, noise at the top of every conversation here. */
const NOISE = /^(Web UI available at |\S+ has \d+ tools available$|Exited from .* interface successfully|Loaded session: |\[Daemon(:[^\]]+)?\] |Daemon starting \d+ trigger)/;
const MODES = ['/agent', '/swarm', '/pswarm', '/stateless'];
/** Status lines that are results, not chatter. */
const IMPORTANT = /Total\s+Tokens?|Cached\s+Tokens?|tokens?\s+in\s+context|Context:\s*[\d,]+\s*\/\s*[\d,]+\s*tokens|Ready for next input|Compacted:|tokens remain| now on \S+ - | model \u2192 /i;

export class Session {
  items = signal<Item[]>([]);
  working = signal(false);
  status = signal('');
  ask = signal<Item | null>(null);
  conn = signal('connecting');
  title = signal('');
  agent = signal('');
  now = signal('');
  since = signal(Date.now());
  failed = signal(false);
  unread = signal(false);
  draft = signal('');
  files = signal<{ path: string; name: string }[]>([]);
  mode = signal('');
  resumed = signal('');
  /** The folder name this conversation is saved under, once serve has written it. */
  saved = signal('');
  decl = signal<Record<string, any>>({});
  chips = signal<Record<string, string>>({});
  subs = signal<{ agent: string; now: string; done: boolean }[]>([]);
  visible = false;
  info = signal<any>({});

  private list: Item[] = [];
  private cur: Item | null = null;
  private calls = new Map<string, Item>();
  private seq = 0;
  private dirty = false;
  private replaying = false;
  /** True from a command the user sent until the next turn: what comes is its answer and always shows. */
  private reply = false;
  private turnAt = 0;
  private said = 0;
  private touched = new Set<Item>();
  private queue: any[] = [];
  private scheduled = false;
  private ws: WebSocket | null = null;
  private retry: any = 0;
  private closed = false;
  private historyFor: string[] = [];

  constructor(public id: string) { this.connect(); }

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
        this.reduce(ev);
        if (!this.replaying && ev.origin !== 'daemon') live.push(ev);
      }
      for (const it of this.touched) it.text.value = it.buf;
      this.touched.clear();
      if (this.dirty) { this.dirty = false; this.items.value = this.list.slice(); }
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
  private note(cat: string, level: string, text: string) {
    return this.add({ kind: 'note', cat, level, text, reply: this.reply });
  }
  private endText() {
    if (!this.cur) return;
    if (this.cur.kind === 'text') { this.line(gist(this.cur.buf)); this.said = 0; }
    this.cur.done.value = true; this.cur = null;
  }
  private reset() {
    this.list = []; this.cur = null; this.reply = false; this.turnAt = 0; this.calls = new Map(); this.dirty = true; this.historyFor = [];
    this.ask.value = null; this.working.value = false; this.status.value = ''; this.title.value = '';
    this.now.value = ''; this.failed.value = false; this.decl.value = {}; this.subs.value = []; this.resumed.value = ''; this.saved.value = '';
  }
  private line(text: string) {
    this.now.value = text;
    this.since.value = Date.now();
  }

  private reduce(ev: any) {
    if (ev.origin === 'daemon') return daemonFrame(this.id, ev, !this.replaying);
    switch (ev.type) {
      case 'replay_start': this.replaying = true; this.reset(); daemonReset(this.id); return;
      case 'replay_end': this.replaying = false; this.unread.value = false; return;
      case 'session_wiped': this.list = []; this.cur = null; this.dirty = true; return;
      case 'user_input': return this.userInput(ev);
      case 'agent_turn_start':
        this.endText(); this.working.value = true; this.failed.value = false; this.since.value = Date.now(); this.reply = false;
        this.turnAt = this.replaying ? 0 : Date.now();
        this.agent.value = this.info.peek().agent || this.agent.peek() || ev.agent || '';
        this.add({ kind: 'turn', agent: ev.agent || 'Agent', at: new Date() });
        return;
      case 'agent_turn_end': this.endText(); return;
      case 'thinking_start': this.working.value = true; this.status.value = 'Thinking'; return;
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
        if (!this.cur || this.cur.kind !== kind || this.cur.agent !== who) {
          this.endText();
          this.cur = this.add({ kind, agent: who, text: signal(''), buf: '', done: signal(false) });
        }
        this.cur.buf += ev.text || '';
        this.touched.add(this.cur);
        this.working.value = true;
        this.status.value = ev.reasoning ? 'Thinking' : 'Writing';
        // The sidebar line changes with each finished sentence, at most every 1.5 s: per token it would only flicker.
        if (ev.reasoning) { if (this.now.peek() !== 'Thinking') this.line('Thinking'); }
        else if (Date.now() - this.said > 1500) { const g = gist(this.cur.buf.replace(/[^.!?:\n]*$/, '')); if (g !== this.now.peek()) { this.said = Date.now(); this.line(g); } }
        return;
      }
      case 'stream_end': this.endText(); return;
      case 'tool_call': {
        this.endText();
        let args = ev.args;
        try { args = typeof args === 'string' ? JSON.parse(args) : args; } catch { args = { input: ev.args }; }
        const it = this.add({ kind: 'tool', tool: ev.tool, agent: ev.agent || '', args: args || {}, result: signal(null), at: Date.now() });
        this.calls.set(ev.callId, it);
        this.working.value = true;
        this.status.value = 'Running ' + ev.tool;
        this.line(ev.tool + ' ' + targetOf(args));
        if (ev.agent && ev.agent !== (this.info.peek().agent || this.agent.peek())) this.sub(ev.agent, ev.tool + ' ' + targetOf(args), false);
        return;
      }
      case 'tool_result': {
        const c = this.calls.get(ev.callId);
        const res = { text: typeof ev.result === 'string' ? ev.result : JSON.stringify(ev.result ?? '', null, 2), error: !!ev.isError, ms: null as number | null };
        if (c) { res.ms = this.replaying ? null : Date.now() - c.at; c.result.value = res; }
        this.status.value = 'Thinking';
        return;
      }
      case 'delegation': this.endText(); this.add({ kind: 'delegation', from: ev.from, to: ev.to, task: ev.task || '' }); this.sub(ev.to, String(ev.task || 'working').split('\n')[0], false); return;
      case 'task_complete': this.sub(ev.agent, 'done', true); if (ev.summary) { this.endText(); this.note('done', 'info', `${ev.agent}: ${ev.summary}`); } return;
      case 'task_start': case 'task_done': if (ev.message) { this.endText(); this.note('task', 'info', plain(ev.message)); } return;
      case 'confirm_request': case 'select_request': case 'multiselect_request': case 'input_request': {
        this.endText();
        const it = this.add({ kind: 'ask', ev, answer: signal(null) });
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
        this.working.value = false; this.status.value = ''; this.subs.value = [];
        for (const c of this.calls.values()) if (!c.result.value) c.result.value = { text: 'No result (the turn ended).', error: true, ms: null };
        return;
      case 'success': case 'info': case 'warning': case 'error': {
        if (ev.type === 'error' && ev.message) { this.failed.value = true; this.line(plain(ev.message)); }
        if (ev.muted || !ev.message || NOISE.test(ev.message)) return;
        const text = plain(ev.message);
        this.endText();
        this.note(ev.type === 'error' ? 'error' : IMPORTANT.test(text) ? 'important' : /^\W*Compacting/i.test(text) ? 'compact' : ev.type === 'warning' ? 'warn' : 'status', ev.type, text);
        if (/Ready for next input/i.test(text)) this.reply = false;
        return;
      }
      case 'body': case 'markup': {
        const text = String(ev.text || '');
        if (!text.trim()) return;
        this.endText();
        // The engine tells a terminal user to type /sub; here it is a button.
        const hint = /^\W*(?:\[AGENT\]\s*)?(\S+) is configured with delegation capabilities/i.exec(plain(text));
        if (hint) { if (!this.list.some((i) => i.kind === 'hint' && i.agent === hint[1])) this.add({ kind: 'hint', agent: hint[1] }); return; }
        this.add({ kind: 'out', text: ev.type === 'markup' ? plain(text) : text });
        return;
      }
      case 'panel': this.endText(); this.add({ kind: 'out', title: plain(ev.title), text: plain(ev.content) }); return;
      case 'table': this.endText(); this.add({ kind: 'table', columns: ev.columns || [], rows: ev.rows || [] }); return;
      case 'step': this.endText(); this.note('status', 'info', `${ev.number ?? ''} ${plain(ev.title)}`); return;
      case 'debug': {
        const text = plain(ev.message);
        const saved = /\[AGENT SESSION\] Saved to (.*[\\/]([^\\/\s]+))\s*$/.exec(String(ev.message || ''));
        const used = /^\s*Total Tokens:\s*([\d,]+)(?:\s*-\s*Cached Tokens:\s*([\d,]+))?/i.exec(text);
        if (saved) {
          this.saved.value = saved[2];
          // Saved again and again: one line, which moves down.
          this.list = this.list.filter((i) => i.kind !== 'saved'); this.endText(); this.add({ kind: 'saved', path: saved[1] });
        } else if (used) { this.endText(); this.add({ kind: 'tokens', total: used[1], cached: used[2] || '', ms: this.turnAt ? Date.now() - this.turnAt : 0 }); this.turnAt = 0; }
        else if (text.trim()) { this.endText(); this.note('debug', 'debug', text); }
        return;
      }
      case 'compaction_start': this.status.value = 'Compacting'; return;
      case 'compaction_done': this.endText(); this.note('important', 'info', 'Context compacted.'); return;
      case 'ext_panel': {
        const id = ev.extension + '/' + ev.id, d = { ...this.decl.value };
        if (ev.op === 'close') delete d[id];
        else d[id] = ev.op === 'open' ? { extension: ev.extension, id: ev.id, title: ev.title, view: ev.view, placement: ev.placement } : { ...d[id], view: ev.view };
        this.decl.value = d;
        return;
      }
    }
  }

  private sub(agent: string, now: string, done: boolean) {
    if (!agent) return;
    const rest = this.subs.value.filter((s) => s.agent !== agent);
    this.subs.value = [...rest, { agent, now, done }];
  }

  private userInput(ev: any) {
    const text = String(ev.text || '').trim();
    if (!text || text === '__CANCEL__') return;
    const ask = this.ask.value;
    if (ask) { ask.answer.value = text; this.ask.value = null; this.working.value = true; return; }
    // A steering message lands after the text being written, which goes on in its own place.
    if (!ev.steer) this.endText();
    const [cmd, arg] = text.split(/\s+/);
    if (cmd.startsWith('/') && !text.includes('\n')) {
      const c = cmd.toLowerCase();
      if (MODES.includes(c)) { this.mode.value = c.slice(1); this.title.value = ''; this.resumed.value = ''; }
      if (c === '/qc' || c === '/exit') { this.mode.value = ''; this.title.value = ''; this.resumed.value = ''; }
      if (MODES.includes(c)) { this.saved.value = ''; if (this.list.some((i) => i.kind !== 'note')) this.add({ kind: 'divider', text: 'New session' }); return; }
      if (c === '/qc' || c === '/exit') { this.saved.value = ''; this.add({ kind: 'divider', text: 'Session ended. It is saved in the sidebar.' }); return; }
      this.reply = true;
      this.add({ kind: 'command', text });
      if (c === '/resume' && arg) this.history(arg);
      return;
    }
    this.reply = false;
    this.add({ kind: 'user', text, steer: !!ev.steer, at: Date.now() });
    if (!this.title.value) this.title.value = text.replace(/\[file:[^\]]*\]\s*/g, '').split('\n')[0].slice(0, 300);
    this.failed.value = false;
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

const PAGE = 200;
export async function loadHistory(id: string, thread: string): Promise<any[]> {
  const j = await api(`/api/download/sessions/${encodeURIComponent(id)}/agent_session.json`, {}, thread);
  const data = typeof j === 'string' ? JSON.parse(j) : j;
  const messages: any[] = data?.stateBag?.InMemoryChatHistoryProvider?.messages || [];
  const out: any[] = [], calls = new Map<string, any>();
  let key = 0;
  const short = (v: any) => (typeof v === 'string' ? v : JSON.stringify(v, null, 2) || '').replace(/[A-Za-z0-9+\/=]{2000,}/g, '[binary data]').slice(0, 20000);
  for (const m of messages.slice(-PAGE)) {
    const role = String(m.role || '').toLowerCase();
    for (const c of m.contents || []) {
      const t = c.$type || c.type;
      if (t === 'text' && c.text && (role === 'user' || role === 'assistant')) {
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
  if (messages.length > PAGE) out.unshift({ kind: 'note', level: 'info', text: `${messages.length - PAGE} earlier messages are not shown.`, key: 0 });
  return out;
}
