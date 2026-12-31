import { html, Icon, Markdown, useEffect, useEvent, useRef, useState, useStored } from 'mux';

const WORD = { waiting: 'Waiting', running: 'Running', asks: 'Needs you', done: 'Done', failed: 'Failed', stopped: 'Stopped', interrupted: 'Interrupted' };
const GROUPS = [['Needs you', ['asks']], ['Running', ['running']], ['Waiting', ['waiting']], ['Finished', ['done', 'failed', 'stopped', 'interrupted']]];
const span = (s) => (s = Math.max(0, Math.floor(s)), s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min ${s % 60} s` : `${Math.floor(s / 3600)} h ${Math.floor((s % 3600) / 60)} min`);
const active = (j) => j.state === 'running' || j.state === 'asks';

function Question({ job, act }) {
  const [text, setText] = useState(''), [picked, setPicked] = useState([]), ask = job.ask, sent = !!job.reply, many = ask.kind === 'multi_select';
  const give = (value) => act('answer', { id: job.id, ask: ask.id, value });
  const press = (i) => (many ? setPicked((p) => (p.includes(i) ? p.filter((x) => x !== i) : [...p, i])) : give([i]));
  return html`<div class="jb-ask" role="group" aria-label=${`Question of job ${job.id}`}><p>${ask.text}</p>
    ${ask.options.length > 0 && html`<div class="row wrap">${ask.options.map((o, i) => html`<button type="button" class="btn" key=${i} aria-pressed=${many ? picked.includes(i) : undefined} disabled=${sent} onClick=${() => press(i)}>${many && picked.includes(i) && html`<${Icon} name="check" size=${14}/>`}${o}</button>`)}
      ${many && html`<button type="button" class="btn main" disabled=${sent || !picked.length} onClick=${() => give([...picked].sort((a, b) => a - b))}>Send the choice</button>`}</div>`}
    <form class="row wrap" onSubmit=${(e) => { e.preventDefault(); if (text.trim()) give(text.trim()); }}>
      <input class="field grow" aria-label="Your answer" placeholder=${ask.options.length ? 'Or your own answer' : 'Your answer'} value=${text} disabled=${sent} onInput=${(e) => setText(e.target.value)}/>
      <button class=${'btn' + (ask.options.length ? '' : ' main')} disabled=${sent || !text.trim()}>Answer</button><button type="button" class="btn quiet" disabled=${sent} onClick=${() => give(null)}>No answer</button></form></div>`;
}

function Output({ job, host, stamp }) {
  const [out, setOut] = useState(null), box = useRef(null), low = useRef(true), busy = useRef(false), next = useRef(false);
  useEffect(() => {
    if (busy.current) { next.current = true; return; }         // one request at a time; the newest state follows
    const load = () => { busy.current = true; host.call('output', { id: job.id }).then(setOut, () => {}).then(() => { busy.current = false; if (next.current) { next.current = false; load(); } }); };
    load();
  }, [job.id, job.state, active(job) ? stamp : 0]);
  useEffect(() => { const b = box.current; if (b && active(job) && low.current) b.scrollTop = b.scrollHeight; }, [out]);
  if (!out) return null;
  if (!out.parts.length) return job.state === 'waiting' ? html`<p class="muted">It starts when the jobs before it are finished.</p>` : active(job) ? null : html`<p class="muted">There was no output.</p>`;
  return html`<div class="jb-out" ref=${box} tabindex="0" role="log" aria-label=${`Output of job ${job.id}`} onScroll=${(e) => { const b = e.currentTarget; low.current = b.scrollHeight - b.scrollTop - b.clientHeight < 40; }}>
    ${out.cut && html`<p class="muted">The beginning is only in the session.</p>`}
    ${out.parts.map((p, i) => (p.kind === 'tool' ? html`<p class=${'jb-tool ' + p.state} key=${i}><${Icon} name=${p.state === 'failed' ? 'alert' : p.state === 'completed' ? 'check' : 'more'} size=${14}/><span>${p.text}</span>${p.state === 'failed' && html`<small>failed</small>`}</p>`
      : html`<div class="jb-text" key=${i}><${Markdown} text=${p.text}/></div>`))}</div>`;
}

function Job({ job, host, open, toggle, act, now, stamp }) {
  const time = job.started ? span((job.ended || now) - job.started) : '';
  const waits = job.state === 'waiting' || active(job);
  return html`<li class=${'jb-job is-' + job.state}>
    <div class="jb-line"><button type="button" class="jb-name" aria-expanded=${open} onClick=${toggle}><${Icon} name="chevron" size=${14}/><span class="jb-title">${job.title}</span>
      <span class="jb-meta"><b>${job.stop ? 'Stopping' : WORD[job.state]}</b>${time && html`<span>${time}</span>`}<span>No. ${job.id}${job.by === 'agent' ? ', queued by the agent' : ''}</span></span></button>
      ${waits && html`<button type="button" class="btn" disabled=${job.stop} aria-label=${`Stop job ${job.id}`} onClick=${() => act('stop', { id: job.id })}>Stop</button>`}</div>
    ${job.state === 'running' && html`<p class="jb-now">${job.now}</p>`}
    ${job.state === 'asks' && job.ask && html`<${Question} key=${job.ask.id} job=${job} act=${act}/>`}
    ${job.error && html`<p class=${job.state === 'failed' ? 'note error' : 'muted'}>${job.error}</p>`}
    ${open && html`<div class="jb-body">${job.task !== job.title && html`<p class="jb-task">${job.task}</p>`}<${Output} job=${job} host=${host} stamp=${stamp}/>
      ${job.state === 'done' && !job.result && html`<p class="muted">It ended without a written answer.</p>`}
      ${!waits && html`<div class="row wrap">${job.saved && html`<button type="button" class="btn" onClick=${() => dispatchEvent(new CustomEvent('mux:open-session', { detail: { name: job.session, title: job.title } }))}>Open the session</button>`}
        <button type="button" class="btn" onClick=${() => act('again', { id: job.id })}>Run again</button><button type="button" class="btn quiet" onClick=${() => act('remove', { id: job.id })}>Remove</button></div>`}</div>`}</li>`;
}

function View({ host }) {
  const [data, setData] = useState(null), [error, setError] = useState(''), [task, setTask] = useStored(host, 'task', ''), [opened, setOpened] = useStored(host, 'opened', []);
  const [, tick] = useState(0), skew = useRef(0), stamp = useRef(0), [adding, setAdding] = useState(false);
  const take = (d) => { skew.current = d.now - Date.now() / 1000; stamp.current++; setData(d); setError(''); };
  const load = () => host.call('list').then(take, (e) => setError(e.message));
  useEffect(() => { load(); }, []);
  useEvent(host, 'ext:jobs/changed', (e) => take(e.data));
  useEvent(host, 'replay_end', load);                          // connected again: what happened meanwhile was not sent
  const jobs = data?.jobs || [], ticking = jobs.some(active);
  useEffect(() => { if (!ticking) return; const t = setInterval(() => tick((n) => n + 1), 1000); return () => clearInterval(t); }, [ticking]);
  const act = (method, params) => host.call(method, params).then((d) => { take(d); return true; }, (e) => { host.toast(e.message); return false; });
  const add = async (e) => {
    e?.preventDefault();
    if (!task.trim() || adding) return;
    setAdding(true);
    if (await act('add', { task })) setTask('');
    setAdding(false);
  };
  const key = (e) => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && matchMedia('(hover: hover)').matches) add(e); };
  const now = Date.now() / 1000 + skew.current, held = jobs.some((j) => j.state === 'asks') && jobs.some((j) => j.state === 'waiting') && jobs.filter(active).length >= data.limit;
  if (error && !data) return html`<div class="pad"><p class="note error">Jobs is not running: ${error}</p><button class="btn" onClick=${load}>Try again</button></div>`;
  if (!data) return html`<div class="pad"><p class="muted">Loading…</p></div>`;
  return html`<div class="pad scroll jb"><form class="jb-new" onSubmit=${add}>
      <textarea class="field" rows="2" aria-label="Task" placeholder="A task for the background, in plain words" value=${task} onInput=${(e) => setTask(e.target.value)} onKeyDown=${key}></textarea>
      <div class="row wrap"><label class="muted jb-limit">At the same time <select class="field" value=${String(data.limit)} onChange=${(e) => act('limit', { n: Number(e.target.value) })}>${[1, 2, 3].map((n) => html`<option value=${String(n)}>${n}</option>`)}</select></label><span class="grow"></span>
        <button class="btn main" disabled=${!task.trim() || adding || !data.ready}>Add</button></div></form>
    ${!data.ready && html`<p class="note warning">Jobs cannot start Mux here: this app runs in a sandbox, or this Mux is too old for it.</p>`}
    ${GROUPS.map(([name, states]) => {
      const list = jobs.filter((j) => states.includes(j.state));
      if (name === 'Finished') list.sort((a, b) => b.ended - a.ended);
      return list.length > 0 && html`<section key=${name}><div class="row"><h3 class="grow">${name}</h3>${name === 'Finished' && html`<button type="button" class="btn quiet" onClick=${() => act('clear')}>Clear finished</button>`}</div>
        ${name === 'Waiting' && held && html`<p class="muted">The next job starts after you have answered.</p>`}
        <ul class="jb-list">${list.map((j) => html`<${Job} key=${j.id} job=${j} host=${host} act=${act} now=${now} stamp=${stamp.current} open=${opened.includes(j.id)}
          toggle=${() => setOpened((o) => (o.includes(j.id) ? o.filter((x) => x !== j.id) : [...o.slice(-50), j.id]))}/>`)}</ul></section>`;
    })}
    ${!jobs.length && html`<p class="muted">Nothing here yet. A job runs beside your conversation, in its own session that does not know what you talked about. The agent can queue jobs too, and <b>/jobs</b> shows them in the terminal.</p>`}</div>`;
}
export default { component: View };
