import { html, Icon, useEffect, useRef, useState, useStored } from 'mux';
import { Tour } from './tour.js';
import { NEWS } from './news.js';

const WISHES = ['A dashboard for my builds', 'Tell me when something fails', 'A look like an old terminal', 'Connect my calendar', 'Answer me shorter, always', 'A summary of my notes every morning'];
const TABS = [['make', 'Make it yours'], ['tour', 'Show me around'], ['new', 'What is new']];
const setup = (wish) => dispatchEvent(new CustomEvent('mux:onboard', { detail: wish }));

/** Without the tools for extensions most wishes cannot be built: then this comes first. */
function Ready({ host }) {
  const [off, setOff] = useState(null), [busy, setBusy] = useState(false), [said, setSaid] = useState('');
  const look = () => Promise.all([host.api('/api/ext'), host.api('/api/status'), host.api('/api/config')]).then(([ext, now, config]) =>
    setOff((ext.withoutTools || []).includes(now.agent) ? { agent: now.agent, allowed: config.serve?.accessFromPage !== false } : false), () => {});
  useEffect(() => { look(); }, []);
  if (!off) return said ? html`<p class="ob-box" role="status">${said}</p>` : null;
  const turnOn = async () => { setBusy(true); try { setSaid((await host.api('/api/extensions-on', { json: { agent: off.agent } })).message); await look(); } catch (e) { setSaid(e.message); } setBusy(false); };
  return html`<div class="ob-box" role="status"><p><b>First:</b> ${off.agent} has no tools for extensions yet, so it cannot build panels or looks for you.</p>
    ${off.allowed ? html`<button type="button" class="btn main" disabled=${busy} onClick=${turnOn}>Give it the tools</button>`
      : html`<p>This server can be reached without sign-in, so the page may not change that. On the computer that runs Mux, type <code>/extensions on ${off.agent}</code>.</p>`}
    ${said && html`<p>${said}</p>`}</div>`;
}

function Make({ host }) {
  const [wish, setWish] = useStored(host, 'wish', '');
  const box = useRef(null), go = (e) => { e.preventDefault(); if (wish.trim()) setup(wish.trim()); else box.current.focus(); };
  return html`<${Ready} host=${host}/>
    <div><h2>What should Mux do for you?</h2><p class="ob-lead">Your agent asks what it needs, shows you the plan, builds it and checks that it works.</p></div>
    <form onSubmit=${go}><label class="sr" for="ob-wish">Your wish</label>
      <textarea id="ob-wish" ref=${box} class="field" rows="3" data-autofocus placeholder="I want …" value=${wish} onInput=${(e) => setWish(e.target.value)}
        onKeyDown=${(e) => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) go(e); }}></textarea>
      <button class="btn main">Set it up with me</button>
      <div class="ob-wishes" role="group" aria-label="Examples"><span>For example</span>${WISHES.map((w) => html`<button type="button" class="btn quiet" key=${w} aria-pressed=${w === wish} onClick=${() => { setWish(w); box.current.focus(); }}>${w}</button>`)}</div></form>
    <p class="ob-fact">You see whatever runs a program or changes settings in full, and it waits for your yes. Your setup is saved before, and “Take the last setup back” below undoes it. What you changed since then stays.</p>
    <details><summary>What can it make?</summary><dl class="ob-kinds">
      <dt>Panels and tools</dt><dd>Something to see, play or use beside the chat; commands and tools for the agent.</dd>
      <dt>A look</dt><dd>Colours, type and shapes for the whole page or the terminal.</dd>
      <dt>Hooks</dt><dd>“When this happens, do that”: a sound, a message, a log.</dd>
      <dt>Skills</dt><dd>How you want a kind of work done, every time.</dd>
      <dt>Connections</dt><dd>Calendars, databases and other services, through tool servers (MCP).</dd>
      <dt>Agents, schedules, phone</dt><dd>A helper of its own, something regular, or Mux in your messenger.</dd></dl></details>
    <div class="ob-more"><button type="button" class="btn" onClick=${() => setup('profile')}>Tell Mux about me</button>
      <button type="button" class="btn quiet" onClick=${() => setup('undo')}><${Icon} name="undo" size=${14}/> Take the last setup back</button></div>`;
}

const News = ({ host, tab }) => html`<p class="ob-lead">For everyone who knew Mux before this version.</p>
  <ul class="ob-news">${NEWS.map((n) => html`<li key=${n.title}><h3>${n.title}</h3><p>${n.text}</p>${n.open && html`<button type="button" class="btn" onClick=${() => host.open(n.open)}>${n.label}</button>`}</li>`)}</ul>
  <button type="button" class="btn main" onClick=${() => tab('make')}>Make it yours</button>`;

function View({ host }) {
  const [tab, setTab] = useStored(host, 'tab', 'make');
  useEffect(() => { const on = (e) => setTab(e.detail); addEventListener('mux:start-tab', on); return () => removeEventListener('mux:start-tab', on); }, []);
  return html`<div class="pad scroll ob"><div class="seg" role="group" aria-label="Parts">${TABS.map(([id, name]) => html`<button type="button" key=${id} aria-pressed=${tab === id} onClick=${() => setTab(id)}>${name}</button>`)}</div>
    ${tab === 'tour' ? html`<${Tour} host=${host} done=${() => setTab('make')}/>` : tab === 'new' ? html`<${News} host=${host} tab=${setTab}/>` : html`<${Make} host=${host}/>`}</div>`;
}
export default { component: View };
