// The tour: every step is done on the real page. A step ticks itself when the thing happened, never because of "Next".
import { html, Icon, useEffect, useEvent, useRef, useState, useStored } from 'mux';

const text = (v) => (typeof v === 'string' ? v : JSON.stringify(v || ''));
/** The arrangement of the panels, without what only focus changes. */
const shape = (host) => JSON.stringify(host.layout.read(), (k, v) => (['focus', 'next', 'cur', 'active'].includes(k) ? undefined : v));
const look = () => { const s = getComputedStyle(document.documentElement), d = document.documentElement.dataset; return [d.theme, d.scheme, ...['--bg', '--text', '--accent'].map((v) => s.getPropertyValue(v).trim())].join(); };

// parts: what has to happen, each with its words. act: a button that opens or prepares the real thing and never sends.
const STEPS = [
  { id: 'message', title: 'A first message', say: 'Write to your agent in the message box and send it. It answers in the chat.', parts: { answered: 'The agent answered' },
    act: ['Prepare one', (h) => h.compose('What can you do for me in this folder?')] },
  { id: 'model', title: 'Model and effort', say: 'At the message box you choose which model answers and how long it thinks. Pick another effort, or another model.', parts: { model: 'You changed the model or the effort' } },
  { id: 'thread', title: 'A thread', say: 'Press New thread in the sidebar. It is a second agent with its own conversation; both can work at once.', parts: { thread: 'A thread is open' } },
  { id: 'subs', title: 'Sub-agents', say: 'Turn on Sub-agents in the mode menu at the message box. Then the agent can give parts of a task to others, and you see them work.', parts: { sub: 'A sub-agent got a task' },
    act: ['Prepare a task', (h) => h.compose('Give a sub-agent this task: list the files here and say in one sentence what they are for.')] },
  { id: 'panels', title: 'Panels and docks', say: 'Open Files, then drag its title to another place, or to the edge of the window to dock it there.', parts: { moved: 'You arranged the panels' },
    act: ['Open Files', (h) => h.open('files')], phone: 'On a phone one panel fills the screen: open Files, and come back with the tabs at the top.' },
  { id: 'extension', title: 'An extension, and a new look', say: 'Open one from the list, for example the Kanban board. Then ask for another look, and take it back with Undo in the bottom line.', parts: { opened: 'An extension is open', looked: 'The look changed', undone: 'And is back' },
    act: ['Open the list', (h) => h.open('extensions')], more: ['Prepare the request', (h) => h.compose('Give this page a calm green look.')] },
  { id: 'jobs', title: 'Jobs and schedules', say: 'Open Jobs from the list of extensions and give it a task: it runs beside your conversation. For something regular, tell your agent when and what.', parts: { job: 'A job or a schedule is there' },
    act: ['Open the list', (h) => h.open('extensions')] },
  { id: 'memory', title: 'Memory', say: 'Tell the agent something it should know in every later conversation. It writes it down.', parts: { noted: 'It was written down' },
    act: ['Prepare one', (h) => h.compose('Remember for all later conversations: I like short answers.')] },
  { id: 'tiles', title: 'The terminal', say: 'Start Mux in a terminal and type /tiles: the same extensions stand next to the conversation there. The page cannot see your terminal, so this one is yours to tick.', parts: { tiles: 'Seen' }, own: true },
];

export function Tour({ host, done }) {
  const [at, setAt] = useStored(host, 'step', 0), [ticks, setTicks] = useStored(host, 'ticks', {}), start = useRef({}), [narrow] = useState(() => innerWidth < 760);
  const tick = (k) => setTicks((t) => (t[k] ? t : { ...t, [k]: true })), step = STEPS[Math.min(at, STEPS.length - 1)], have = (s) => Object.keys(s.parts).every((k) => ticks[k]);
  const noted = useRef(false), wrote = useRef(false);
  useEvent(host, 'stream', (e) => { if (!e.reasoning) wrote.current = true; });
  useEvent(host, 'agent_turn_end', () => { if (wrote.current) tick('answered'); if (noted.current) tick('noted'); wrote.current = noted.current = false; });
  useEvent(host, 'model_changed', () => tick('model'));
  useEvent(host, 'delegation', () => tick('sub'));
  useEvent(host, 'tool_call', (e) => { if (/(MEMORY|BRAIN)[\w.]*\.md|observation|entit/i.test(text(e.args) + e.tool) && /write|edit|append|add|create|shell|exec/i.test(e.tool)) noted.current = true; });
  useEffect(() => {
    let live = true;
    start.current = { look: look(), shape: shape(host) };
    const themed = () => { if (look() !== start.current.look) { start.current.looked = true; tick('looked'); } else if (start.current.looked) tick('undone'); };
    addEventListener('mux:theme-changed', themed);
    const check = async () => {
      const ask = (path) => host.api(path).catch(() => null), s = start.current;
      if (step.id === 'model') { const now = await ask('/api/status'); if (!live || !now) return; if (s.model && (s.model !== now.model || (s.effort && now.effort && s.effort !== now.effort))) tick('model'); s.model = now.model; s.effort = now.effort || s.effort; }
      if (step.id === 'thread' && (await ask('/api/threads'))?.items?.length && live) tick('thread');
      if (step.id === 'panels' && shape(host) !== s.shape) tick('moved');
      if (step.id === 'extension' && (await ask('/api/ext'))?.extensions?.some((x) => x.state === 'on' && x.name !== host.name && x.components.length) && live) tick('opened');
      if (step.id === 'jobs') {
        const plans = await ask('/api/daemon'), running = (await ask('/api/ext'))?.extensions?.some((x) => x.name === 'jobs' && x.pid);
        const jobs = running && await host.api('/api/ext/jobs/call', { json: { method: 'list', params: {} } }).catch(() => null);
        if (live && (plans?.count || jobs?.result?.jobs?.length)) tick('job');
      }
    };
    void check();
    const timer = setInterval(() => { if (!document.hidden && !have(step)) void check(); }, 2000);
    return () => { live = false; clearInterval(timer); removeEventListener('mux:theme-changed', themed); };
  }, [step.id]);
  const count = STEPS.filter(have).length, last = at >= STEPS.length - 1;
  return html`<ol class="ob-track" aria-label=${`${count} of ${STEPS.length} steps done`}>${STEPS.map((s, i) => html`<li key=${s.id}><button type="button" class=${have(s) ? 'done' : ''} aria-current=${i === at ? 'step' : undefined}
      aria-label=${`${i + 1}. ${s.title}${have(s) ? ', done' : ''}`} title=${s.title} onClick=${() => setAt(i)}>${have(s) ? html`<${Icon} name="check" size=${14}/>` : i + 1}</button></li>`)}</ol>
    <section class="ob-step" aria-live="polite"><h2>${step.title}</h2><p>${narrow && step.phone || step.say}</p>
      <ul class="ob-parts">${Object.entries(step.parts).map(([k, words]) => html`<li key=${k} class=${ticks[k] ? 'done' : ''}><span class="ob-tick" aria-hidden="true">${ticks[k] && html`<${Icon} name="check" size=${12}/>`}</span>${words}<span class="sr">${ticks[k] ? ': done' : ': not yet'}</span></li>`)}</ul>
      <div class="row wrap">${step.act && html`<button type="button" class="btn" onClick=${() => step.act[1](host)}>${step.act[0]}</button>`}${step.more && html`<button type="button" class="btn" onClick=${() => step.more[1](host)}>${step.more[0]}</button>`}
        ${step.own && !have(step) && html`<button type="button" class="btn" onClick=${() => tick('tiles')}>I have seen it</button>`}</div></section>
    <div class="row wrap ob-nav"><button type="button" class="btn quiet" disabled=${at === 0} onClick=${() => setAt(at - 1)}>Back</button><span class="grow"></span>
      <button type="button" class=${'btn' + (have(step) ? ' main' : '')} onClick=${() => (last ? done() : setAt(at + 1))}>${last ? 'Make it yours' : have(step) ? 'Next' : 'Skip'}</button></div>`;
}
