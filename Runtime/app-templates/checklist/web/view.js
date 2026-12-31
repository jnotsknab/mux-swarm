import { html, Icon, useEffect, useEvent, useState } from 'mux';

function Checklist({ host }) {
  const [items, setItems] = useState([]), [text, setText] = useState('');
  useEffect(() => { host.call('list').then(setItems); }, []);
  useEvent(host, `ext:${host.name}/changed`, (e) => setItems(e.data));
  const done = items.filter((i) => i.done).length;
  const add = (e) => { e.preventDefault(); if (text.trim()) host.call('add', { text }); setText(''); };

  return html`<div class="pad scroll">
    <div class="row"><h2 class="grow">__TITLE__</h2><span>${done} of ${items.length}</span></div>
    <progress max=${items.length || 1} value=${done} aria-label="Steps done"></progress>
    <ul class="d-list">${items.map((i, n) => html`<li key=${n}><button role="checkbox" aria-checked=${i.done} onClick=${() => host.call('toggle', { index: n })}>
      <${Icon} name=${i.done ? 'check' : 'stop'}/><span style=${'white-space:normal;' + (i.done ? 'color:var(--muted);text-decoration:line-through' : '')}>${i.text}</span></button></li>`)}</ul>
    <form class="row" onSubmit=${add}><input class="field" aria-label="New step" placeholder="Add a step" value=${text} onInput=${(e) => setText(e.target.value)}/><button class="btn">Add</button></form>
    ${done > 0 && html`<button class="btn quiet" onClick=${() => host.call('reset')}>Untick all</button>`}</div>`;
}
export default { component: Checklist };
