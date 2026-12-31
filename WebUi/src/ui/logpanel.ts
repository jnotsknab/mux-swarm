// The Log panel: what the engine reported beside the conversation, with levels, search and copy.
import { html, useEffect, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { copy } from './fold.js';
import { cur } from '../app.js';
import type { Entry } from '../session.js';

const LEVELS: [string, string][] = [['', 'All'], ['error', 'Errors'], ['warning', 'Warnings'], ['info', 'Info'], ['debug', 'Debug']];
const SHOWN = 800;
const clock = (d: Date | null) => (d ? d.toLocaleTimeString([], { hour12: false }) : '');
const line = (e: Entry) => [clock(e.at), e.level.toUpperCase(), e.source && `[${e.source}]`, e.text].filter(Boolean).join(' ');

export function LogPanel() {
  const session = cur(), all = session.log.value;
  const [level, setLevel] = useState(''), [q, setQ] = useState(''), box = useRef<any>(null), stick = useRef(true);
  const words = q.toLowerCase().trim();
  const list = all.filter((e) => (!level || e.level === level) && (!words || (e.text + ' ' + e.source).toLowerCase().includes(words)));
  // Being open is reading it.
  useEffect(() => { if (session.logUnread.value) session.readLog(); }, [session.logUnread.value]);
  useLayoutEffect(() => { if (stick.current) box.current.scrollTop = box.current.scrollHeight; }, [list.length, level, words]);
  const timed = list.some((e) => e.at);
  return html`<div class=${'logpanel' + (timed ? '' : ' untimed')} data-mux="log">
    <div class="log-head"><div class="pseg" role="tablist" aria-label="Level">${LEVELS.map(([v, t]) => html`<button type="button" key=${v} role="tab" aria-selected=${level === v} onClick=${() => setLevel(v)}>${t}</button>`)}</div>
      <label class="log-search"><${Icon} name="search" size=${14}/><input aria-label="Search the log" placeholder="Search the log" value=${q} onInput=${(e: any) => setQ(e.target.value)}/></label>
      <button type="button" class="btn" disabled=${!list.length} onClick=${() => copy(list.map(line).join('\n'), `Copied ${list.length} lines.`)}><${Icon} name="copy" size=${14}/> Copy</button>
      <button type="button" class="btn quiet" disabled=${!all.length} onClick=${() => session.emptyLog()}>Empty</button></div>
    <div class="log-lines" role="log" ref=${box} onScroll=${() => { const b = box.current; stick.current = b.scrollHeight - b.scrollTop - b.clientHeight < 40; }}>
      ${list.length > SHOWN && html`<p class="muted">${list.length - SHOWN} earlier lines. Search or filter to find them.</p>`}
      ${list.slice(-SHOWN).map((e) => html`<p key=${e.key} class=${'log-line ' + e.level}><time>${clock(e.at)}</time><b>${e.level}</b><span>${e.source && html`<i>${e.source}</i> `}${e.text}</span></p>`)}
      ${!list.length && html`<p class="muted">${all.length ? 'Nothing matches.' : 'Nothing has been reported yet.'}</p>`}</div></div>`;
}

/** Opens the panel; marks warnings and errors that have not been looked at. */
export function LogButton() {
  const n = cur().logUnread.value;
  return html`<button type="button" class=${'logbtn' + (n ? ' unread' : '')} aria-label=${'Log' + (n ? `, ${n} new warnings or errors` : '')} title="What the engine reported" onClick=${() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'log' }))}>
    <${Icon} name="lines" size=${14}/> Log${n > 0 && html`<i>${n > 99 ? '99+' : n}</i>`}</button>`;
}
