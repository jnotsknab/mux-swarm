// A message or /command sent to linked runtimes over their own /ws, one tab of output per peer.
import { html, signal, useState, useLayoutEffect, useRef } from 'mux';
import { Markdown } from '../md.js';
import { peersOf, wsUrl, type Node } from './store.js';

type Entry = { k: 'user' | 'sys' | 'turn' | 'text' | 'thinking' | 'tools'; text: string; cls?: string; rows?: { text: string; result?: boolean }[]; open?: boolean; toggled?: boolean };
type Chat = { label: string; status: string; entries: Entry[] };
const chats = signal<Record<string, Chat>>({});
const tab = signal('');
const picked = signal<Set<string> | null>(null);
const touch = () => { chats.value = { ...chats.peek() }; };

function send(peer: Node, msg: string) {
  const all = chats.peek();
  const chat = all[peer.id] || (all[peer.id] = { label: peer.label, status: '', entries: [] });
  const put = (k: Entry['k'], text: string, cls?: string) => { const e: Entry = { k, text, cls }; chat.entries.push(e); touch(); return e; };
  const sys = (text: string, cls?: string) => { put('sys', text, cls); };
  tab.value = peer.id;
  put('user', msg);
  const url = wsUrl(peer, 'replay=0');
  if (!url) return sys('Peer has no usable address.', 'error');
  chat.status = 'checking';
  sys('connecting to ' + peer.url);
  let ws: WebSocket;
  try { ws = new WebSocket(url); } catch (e: any) { chat.status = 'offline'; return sys('WebSocket failed: ' + e.message, 'error'); }
  const command = msg.startsWith('/');
  let echo = false, turn = false, closed = false, start: any = 0, idle: any = 0;
  let think: Entry | null = null, stream: Entry | null = null, tools: Entry | null = null;
  const clearThinking = () => { if (think) { chat.entries.splice(chat.entries.indexOf(think), 1); think = null; touch(); } };
  const stop = () => { closed = true; clearTimeout(start); clearTimeout(idle); clearThinking(); };
  const finish = (reason: string, status: string) => {
    if (closed) return;
    stop(); chat.status = status;
    try { ws.close(); } catch { /* already closed */ }
    sys(reason, 'ok');
  };
  const arm = (ms: number, reason: string) => { clearTimeout(idle); idle = setTimeout(() => finish(reason, 'online'), ms); };
  ws.onopen = () => {
    sys('connected', 'ok');
    ws.send(msg);
    if (command) { arm(8000, 'done'); return; }
    start = setTimeout(() => {
      sys('No turn started in 10 s: sending /agent, then the message again.');
      ws.send('/agent');
      setTimeout(() => { if (!closed) ws.send(msg); }, 400);
    }, 10000);
  };
  ws.onmessage = (m) => {
    for (const line of String(m.data).split('\n')) {
      let d: any;
      try { d = JSON.parse(line); } catch { continue; }
      if (d?.type) on(d);
    }
  };
  function on(d: any) {
    if (closed) return;
    if ((d.type === 'user_input' && String(d.text).trim() === msg) || (d.type === 'success' && String(d.message || '').includes(msg))) echo = true;
    switch (d.type) {
      case 'confirm_request': case 'select_request': case 'multiselect_request': case 'input_request': {
        // The peer reads its next line as the answer, so nothing may be sent on our own now.
        clearTimeout(start);
        const options = (d.options || []).map((o: any) => o.label || o).join(', ');
        sys(`The peer asks: ${Array.isArray(d.exact) ? [d.question, ...d.exact].join('\n') : String(d.prompt || 'a question').replace(/\[\/?[a-z0-9 #_]*\]/gi, '')}${options ? ' (' + options + ')' : ''}${d.type === 'confirm_request' ? ' (y or n)' : ''}. Your next message answers it.`, 'ask');
        finish('waiting for your answer', 'online');
        return;
      }
      case 'agent_turn_start':
        clearTimeout(start);
        if (echo && !turn) { turn = true; clearTimeout(idle); stream = null; put('turn', d.agent || peer.label, new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })); }
        break;
      case 'agent_turn_end': if (turn) finish('turn complete', 'online'); return;
      case 'stream':
        if (!turn || typeof d.text !== 'string' || d.reasoning) break;
        clearThinking(); tools = null;
        if (!stream) stream = put('text', '');
        stream.text += d.text; touch();
        break;
      case 'stream_end': stream = null; break;
      case 'thinking_start': case 'thinking_update':
        if (!turn) break;
        if (!think) think = put('thinking', 'thinking…');
        think.text = String(d.status || 'thinking…').replace(/\n/g, ' ').trim(); touch();
        break;
      case 'thinking_end': if (turn) clearThinking(); break;
      case 'tool_call': case 'tool_result': case 'function_result': {
        if (!turn) break;
        const result = d.type !== 'tool_call';
        const text = String(result ? d.summary || d.result || d.output || d.content || d.text || '' : d.tool || d.name || 'tool');
        if (!text) break;
        if (!result) clearThinking();
        if (!tools) { tools = put('tools', ''); tools.rows = []; tools.open = true; stream = null; }
        tools.rows!.push({ text: text.length > 600 ? text.slice(0, 600) + '…' : text, result });
        if (!result) { tools.text = text; if (!tools.toggled && tools.rows!.filter((r) => !r.result).length >= 3) tools.open = false; }
        touch();
        break;
      }
      case 'success': case 'info': case 'warning':
        if ((turn || (command && echo)) && d.message) sys(String(d.message), d.type === 'success' ? 'ok' : '');
        break;
      case 'error': if (turn || command) sys(String(d.message || d.error || 'error'), 'error'); break;
    }
    if (closed) return;
    if (turn) arm(5 * 60 * 1000, 'idle timeout'); else if (command) arm(8000, 'done');
  }
  ws.onerror = () => sys('WebSocket error', 'error');
  ws.onclose = () => { if (!closed) { stop(); chat.status = 'offline'; sys('disconnected'); } };
}

function Line({ e }: { e: Entry }) {
  if (e.k === 'text') return html`<div class="g-text"><${Markdown} text=${e.text}/></div>`;
  if (e.k === 'turn') return html`<div class="g-turn"><b>${e.text}</b> <small>${e.cls}</small></div>`;
  if (e.k === 'tools') {
    const n = e.rows!.filter((r) => !r.result).length;
    return html`<div class="g-tools"><button aria-expanded=${!!e.open} onClick=${() => { e.open = !e.open; e.toggled = true; touch(); }}>${n === 1 ? '1 tool call' : n + ' tool calls'} <small>${e.text}</small></button>
      ${e.open && e.rows!.map((r) => html`<div class=${r.result ? 'g-result' : 'g-call'}>${r.text}</div>`)}</div>`;
  }
  return html`<div class=${`g-${e.k} ${e.cls || ''}`}>${e.text}</div>`;
}

export function Bridge({ from }: { from: Node }) {
  const [msg, set] = useState(''), peers = peersOf(from.id), log = useRef<any>(null);
  // Nothing chosen yet: the first linked peer. "None" is an empty set and stays empty.
  const chosen = peers.filter((p) => (picked.value ? picked.value.has(p.id) : p.id === peers[0]?.id));
  const flip = (id: string) => { const s = new Set(chosen.map((p) => p.id)); if (!s.delete(id)) s.add(id); picked.value = s; };
  const go = () => { const m = msg.trim(); if (!m || !chosen.length) return; set(''); chosen.forEach((p) => send(p, m)); };
  const tabs = Object.entries(chats.value), active = chats.value[tab.value] ? tab.value : tabs[0]?.[0];
  useLayoutEffect(() => { if (log.current) log.current.scrollTop = log.current.scrollHeight; }, [chats.value, active]);
  if (!peers.length) return null;
  return html`<section class="g-section g-bridge"><h3>Send to linked runtimes <small>from ${from.label}</small></h3>
    <div class="row wrap" role="group" aria-label="Target peers">${peers.map((p) => html`<button key=${p.id} class="chip" aria-pressed=${chosen.includes(p)} title=${p.url} onClick=${() => flip(p.id)}>${p.label}</button>`)}</div>
    <div class="row"><small class="grow">${chosen.length} selected</small><button class="chip" onClick=${() => { picked.value = new Set(peers.map((p) => p.id)); }}>All</button><button class="chip" onClick=${() => { picked.value = new Set(); }}>None</button></div>
    ${tabs.length > 1 && html`<div class="seg" role="tablist">${tabs.map(([id, c]) => html`<button key=${id} role="tab" aria-selected=${id === active} aria-pressed=${id === active} onClick=${() => { tab.value = id; }}><span class=${'g-dot ' + c.status}></span>${c.label}</button>`)}</div>`}
    ${active && html`<div class="g-log scroll" ref=${log} aria-live="polite">${chats.value[active].entries.map((e, i) => html`<${Line} key=${i} e=${e}/>`)}</div>`}
    <textarea class="field" rows="3" aria-label="Message or command for the peers" placeholder="Message or /command" value=${msg} onInput=${(e: any) => set(e.target.value)}
      onKeyDown=${(e: any) => { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); go(); } }}></textarea>
    <div class="row"><button class="btn main" disabled=${!chosen.length || !msg.trim()} title="Ctrl+Enter" onClick=${go}>${chosen.length > 1 ? 'Send to ' + chosen.length : 'Send'}</button>
      <button class="btn quiet" disabled=${!tabs.length} onClick=${() => { chats.value = {}; tab.value = ''; }}>Clear</button></div></section>`;
}
