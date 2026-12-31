// The browser panel: a live view of the engine's built-in browser (serve.browser), the one the agent uses.
import { html, signal, useEffect, useRef, useState } from 'mux';
import './media-style.js';
import { Icon } from './icons.js';
import { api } from '../api.js';
import { token } from '../connection.js';
import { cur } from '../app.js';
import { attachInput } from '../media/browser-input.js';

interface Tab { id: string; title: string; url: string }
let tabList: Tab[] = [];
/** An address asked for before the panel was connected. */
const wanted = signal('');
let openNow: ((url: string) => boolean) | null = null;

/** Public: other parts and extensions open addresses in the panel. */
(window as any).MuxBrowser = {
  open(url?: string) {
    if (url && !openNow?.(url)) wanted.value = url;
    dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'browser' }));
  },
  get on() { return !!openNow; },
  tabs: () => tabList.slice(),
};

type Overlay = { text: string; progress?: number; retry?: boolean; settings?: boolean } | null;

export function BrowserPanel() {
  const view = useRef<HTMLDivElement>(null), cv = useRef<HTMLCanvasElement>(null), address = useRef<HTMLInputElement>(null);
  const sock = useRef<WebSocket | null>(null), editing = useRef(false);
  const [tabs, setTabs] = useState<Tab[]>([]), [active, setActive] = useState(''), [url, setUrl] = useState('');
  const [over, setOver] = useState<Overlay>({ text: 'Starting the browser…' }), [note, setNote] = useState(''), [round, setRound] = useState(0);
  const send = (o: Record<string, unknown>) => { if (sock.current?.readyState === 1) sock.current.send(JSON.stringify(o)); };

  useEffect(() => {
    let gone = false, ready = false, vw = 1280, vh = 800, noteTimer: any, sizeTimer: any, pollTimer: any;
    const thread = cur().id, canvas = cv.current!, ctx = canvas.getContext('2d')!;
    const detach = attachInput(view.current!, canvas, send);
    // the page behind gets the size of this view; a new connection starts from the engine's size again
    const size = () => {
      const r = view.current!.getBoundingClientRect(); if (!r.width || !r.height) return;
      const w = Math.round(r.width), h = Math.round(r.height);
      if (sock.current?.readyState !== 1 || (Math.abs(w - vw) < 8 && Math.abs(h - vh) < 8)) return;
      vw = w; vh = h; send({ op: 'resize', w, h });
    };
    const ro = new ResizeObserver(() => { clearTimeout(sizeTimer); sizeTimer = setTimeout(size, 200); });
    ro.observe(view.current!);
    const poll = async () => {
      let s: any;
      try { s = await api('/api/browser', {}, thread); } catch { return; }
      if (gone || ready) return;
      if (s.status === 'unsupported') setOver({ text: 'No managed browser build for this platform. Set serve.browser.engine to an installed Chrome, Edge, Brave or Chromium.', settings: true });
      else if (s.status === 'downloading') {
        const pct = s.total ? Math.round((s.downloaded * 100) / s.total) : 0;
        setOver({ text: `Downloading the browser (Chrome for Testing ${s.version}, one time)…`, progress: pct });
        pollTimer = setTimeout(poll, 700);
      } else if (s.status === 'starting' || s.status === 'idle') pollTimer = setTimeout(poll, 500); // idle: the socket has not started it yet
      else if (s.status === 'error') setOver({ text: 'The browser could not start: ' + (s.error || ''), retry: true });
    };
    const open = (target: string) => { send({ op: 'open', url: target }); };
    const connect = () => {
      const u = new URL('/api/browser/ws', location.href);
      u.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
      if (token()) u.searchParams.set('token', token());
      const ws = new WebSocket(u);
      sock.current = ws;
      ws.onopen = () => { setTimeout(size, 50); };
      ws.onmessage = (e) => {
        let m: any; try { m = JSON.parse(e.data); } catch { return; }
        if (m.type === 'frame' && m.data) {
          const img = new Image();
          img.onload = () => {
            if (gone) return;
            if (canvas.width !== img.width || canvas.height !== img.height) { canvas.width = img.width; canvas.height = img.height; }
            ctx.drawImage(img, 0, 0); setOver(null);
          };
          img.src = 'data:image/jpeg;base64,' + m.data;
        } else if (m.type === 'tabs') {
          tabList = m.tabs || []; setTabs(tabList); setActive(m.active || '');
          const a = tabList.find((t) => t.id === m.active);
          // only an address the user is typing is kept (focus alone is not editing)
          if (a && !(editing.current && document.activeElement === address.current)) setUrl(a.url === 'about:blank' ? '' : a.url || '');
        } else if (m.type === 'status' && m.status === 'ready') {
          ready = true; setOver(null);
          openNow = (target) => { open(target); return true; };
          if (wanted.peek()) { open(wanted.peek()); wanted.value = ''; }
        } else if (m.type === 'notice') { // a refused op shows briefly over the page instead of covering it
          setNote(m.message || ''); clearTimeout(noteTimer); noteTimer = setTimeout(() => setNote(''), 2500);
        } else if (m.type === 'error') setOver({ text: 'Browser error: ' + (m.message || 'unknown'), retry: true });
      };
      ws.onclose = () => { ready = false; openNow = null; if (!gone) setOver({ text: 'Browser disconnected.', retry: true }); };
      void poll();
    };
    setOver({ text: 'Starting the browser…' });
    api('/api/browser', {}, thread).then((s) => {
      if (gone) return;
      if (!s.enabled) setOver({ text: 'The built-in browser is turned off. Set serve.browser.enabled to true in Config.json.', settings: true });
      else if (s.status === 'unsupported') void poll();
      else connect();
    }, (e) => { if (!gone) setOver({ text: 'This server has no built-in browser: ' + e.message }); });
    return () => {
      gone = true; openNow = null; ro.disconnect(); detach();
      [noteTimer, sizeTimer, pollTimer].forEach(clearTimeout);
      sock.current?.close(); sock.current = null;
    };
  }, [round]);

  const go = (e: Event) => { e.preventDefault(); editing.current = false; send({ op: 'navigate', url }); view.current!.focus(); };
  const act = (op: string) => () => { send({ op }); view.current!.focus(); };
  const external = () => { const a = tabs.find((t) => t.id === active); if (a && /^https?:/.test(a.url)) window.open(a.url, '_blank', 'noopener'); };
  const nav = (icon: string, title: string, fn: () => void) => html`<button type="button" class="ib" title=${title} aria-label=${title} onClick=${fn}><${Icon} name=${icon}/></button>`;
  return html`<div class="bv" data-mux="browser">
    <div class="bv-tabs" role="tablist">${tabs.map((t) => html`<span key=${t.id} class="bv-tab" data-active=${t.id === active}>
        <button type="button" role="tab" aria-selected=${t.id === active} title=${t.url} onClick=${() => send({ op: 'activate', id: t.id })}><span class="marked ell">${t.title || t.url || 'New tab'}</span></button>
        <button type="button" class="bv-x" title="Close tab" aria-label=${'Close ' + (t.title || 'tab')} onClick=${() => send({ op: 'close', id: t.id })}><${Icon} name="x" size=${14}/></button></span>`)}
      <button type="button" class="ib" title="New tab" aria-label="New tab" onClick=${() => { send({ op: 'open', url: '' }); setTimeout(() => address.current?.select(), 50); }}><${Icon} name="plus" size=${14}/></button></div>
    <form class="bv-bar" onSubmit=${go}>
      ${nav('back', 'Back', act('back'))}${nav('forward', 'Forward', act('forward'))}${nav('refresh', 'Reload', act('reload'))}${nav('home', 'Home page', act('home'))}
      <input ref=${address} class="field" aria-label="Address" placeholder="Search or enter an address" value=${url} autocomplete="off" spellcheck=${false}
        onInput=${(e: any) => { editing.current = true; setUrl(e.target.value); }} onBlur=${() => { editing.current = false; }}/>
      <button class="btn">Go</button>${nav('external', 'Open in a new browser tab', external)}</form>
    <div class="bv-view" ref=${view} tabindex="0" data-keys="page" aria-label="Page view. Keys you type go to the page.">
      <canvas ref=${cv}></canvas>
      ${over && html`<div class="bv-msg" role="status"><p>${over.text}</p>
        ${over.progress !== undefined && html`<progress max="100" value=${over.progress}></progress><span>${over.progress}%</span>`}
        ${over.retry && html`<button type="button" class="btn" onClick=${() => setRound(round + 1)}>Reconnect</button>`}
        ${over.settings && html`<button type="button" class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' }))}>Open settings</button>`}</div>`}
      ${note && html`<div class="bv-note" role="status">${note}</div>`}</div></div>`;
}
