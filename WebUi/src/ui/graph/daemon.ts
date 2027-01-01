// Frames serve tags origin=daemon belong to the daemon lane, never to a conversation: one row per job.
import { signal } from 'mux';
import { labelOf } from '../../session.js';

export interface Line { kind: 'md' | 'text' | 'tool'; text: string; cls?: string; callId?: string; summary?: string; detail?: string }
export interface Job { key: string; thread: string; label: string; status: string; state: '' | 'done' | 'error'; buf: string; lines: Line[] }

export const jobs = signal<Job[]>([]);
/** The panel module sets this; live frames only, so a reload does not announce old runs again. */
export const announce = { run: (_text: string) => {} };
const toasted = new Set<string>();
let pending = false;
function touch() {
  if (pending) return;
  pending = true;
  queueMicrotask(() => { pending = false; jobs.value = jobs.peek().slice(); });
}

const NOISE = [/^Type \/qc to exit/i, /has \d+ tools available/i, /^Loaded \d+ agents? from swarm\.json/i, /^\[GOAL\]/i, /^\[AGENT SESSION\]/i,
  /^\[Daemon:[^\]]+\]\s*(Next fire|Cron|Watching|Cron scheduled|Cron fired|Goal completed)/i, /^\[Daemon\]\s*(Starting|Running)/i, /^Total Tokens:/i, /tokens used this goal/i, /Press \[Esc(ape)?\]/i];
const noise = (m: string) => !m.trim() || NOISE.some((r) => r.test(m.trim()));

export function daemonReset(thread: string) {
  jobs.value = jobs.peek().filter((j) => j.thread !== thread);
}
export const removeJob = (key: string) => { jobs.value = jobs.peek().filter((j) => j.key !== key); };
export const clearFinished = () => { jobs.value = jobs.peek().filter((j) => !j.state); };

export function daemonFrame(thread: string, ev: any, live: boolean) {
  const lane = String(ev.lane || 'daemon'), label = lane.replace(/^daemon:/, ''), key = thread + '|' + lane;
  let found = jobs.peek().find((x) => x.key === key);
  if (!found) { found = { key, thread, label, status: '', state: '', buf: '', lines: [] }; jobs.value = [...jobs.peek(), found]; }
  const j: Job = found;
  const line = (kind: Line['kind'], text: string, cls?: string) => { j.lines.push({ kind, text, cls }); if (j.lines.length > 400) j.lines.shift(); };
  const flush = () => { if (j.buf.trim()) line('md', j.buf.trim()); j.buf = ''; };
  const end = (state: 'done' | 'error') => { if (j.state) return; flush(); j.state = state; j.status = state; };
  const say = (text: string) => { if (live) announce.run(text); };
  const message = String(ev.message || '');
  switch (ev.type) {
    case 'agent_turn_start':
      j.state = ''; j.status = 'running' + (ev.agent ? ' · ' + ev.agent : '');
      if (!toasted.has(key)) { toasted.add(key); say(`Daemon running: ${label}${ev.agent ? ' · ' + ev.agent : ''}`); }
      break;
    case 'stream': if (!ev.reasoning) j.buf += ev.text || ''; break;
    case 'stream_end': case 'agent_turn_end': flush(); break;
    case 'tool_call':
      j.lines.push({ kind: 'tool', text: labelOf(String(ev.tool || 'tool').trim()) + (ev.agent ? ' · ' + ev.agent : ''), callId: ev.callId });
      break;
    case 'tool_result': {
      const calls = j.lines.filter((l) => l.kind === 'tool' && l.detail === undefined);
      const call = ev.callId ? calls.find((l) => l.callId === ev.callId) : calls[calls.length - 1];
      const detail = String(ev.result || ev.output || ev.content || ev.text || ev.summary || ''), summary = String(ev.summary || '');
      if (call) { call.detail = detail; call.summary = summary; }
      else if (detail) j.lines.push({ kind: 'tool', text: 'tool result', summary, detail });
      break;
    }
    case 'task_complete': if (ev.summary) line('md', ev.summary); break;
    case 'success':
      if (/Goal completed/i.test(message)) { end('done'); toasted.delete(key); say('Daemon done: ' + label); }
      else if (!noise(message)) line('md', message);
      break;
    case 'error':
      if (!noise(message)) line('text', message, 'error');
      end('error'); toasted.delete(key); say('Daemon failed: ' + label);
      break;
    case 'warning': case 'info': case 'debug': if (!noise(message)) line('text', message, ev.type === 'debug' ? 'muted' : ''); break;
  }
  touch();
}
