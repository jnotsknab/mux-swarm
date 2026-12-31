import { html, useState, useStored, useEffect, useEvent } from 'mux';

const COLS = [['todo', 'To do'], ['doing', 'In progress'], ['done', 'Done']];
const INITIAL = [
  { id: 'a1', col: 'todo', text: 'Try dragging this card' },
  { id: 'a2', col: 'doing', text: 'Add your own cards' },
];

const LABELS = ['none', 'red', 'amber', 'green', 'blue'];

function Column({ id, title, cards, next, onMove, onDrop, onAdd, onDel, onLabel, drag, setDrag }) {
  const [over, setOver] = useState(false);
  const [before, setBefore] = useState(null);
  const [text, setText] = useState('');
  const submit = () => { const t = text.trim(); if (t) { onAdd(id, t); setText(''); } };
  return html`<div class=${'kanban-col' + (over ? ' over' : '')}
    onDragOver=${(e) => { e.preventDefault(); setOver(true); }}
    onDragLeave=${() => { setOver(false); setBefore(null); }}
    onDrop=${(e) => { e.preventDefault(); setOver(false); const b = before; setBefore(null); if (drag) onDrop(drag, id, b); setDrag(null); }}>
    <div class="kanban-head"><span>${title}</span><span class="kanban-count">${cards.length}</span></div>
    ${cards.map((c) => html`<div key=${c.id} draggable="true"
      class=${'kanban-card' + (drag === c.id ? ' dragging' : '') + (before === c.id && drag !== c.id ? ' dropbefore' : '')}
      onDragStart=${(e) => { setDrag(c.id); e.dataTransfer.effectAllowed = 'move'; e.dataTransfer.setData('text/plain', c.id); }}
      onDragEnd=${() => setDrag(null)}
      onDragOver=${(e) => { e.preventDefault(); e.stopPropagation(); setOver(true); setBefore(c.id); }}>
      <button class=${'kanban-dot ' + (c.label || 'none')} title=${'Label: ' + (c.label || 'none') + ' (click to change)'} aria-label="Change label"
        onClick=${() => onLabel(c.id)}></button>
      <span class="kanban-text">${c.text}</span>
      ${next && html`<button class="kanban-act" title=${'Move to ' + next[1]} aria-label=${'Move to ' + next[1]} onClick=${() => onMove(c.id, next[0])}>→</button>`}
      <button class="kanban-act" title="Delete" aria-label="Delete" onClick=${() => onDel(c.id)}>✕</button>
    </div>`)}
    <div class="kanban-add">
      <input class="field" placeholder="Add a card" aria-label=${'Add a card to ' + title} value=${text}
        onInput=${(e) => setText(e.target.value)}
        onKeyDown=${(e) => e.key === 'Enter' && submit()} />
      <button class="btn" onClick=${submit}>Add</button>
    </div>
  </div>`;
}

function View({ host }) {
  // The board is the app's file, shared with the terminal view and the agent. Without its program (no Python) the
  // cards stay in this browser.
  const [local, setLocal] = useStored(host, 'cards', INITIAL);
  const [shared, setShared] = useState(null), [alone, setAlone] = useState(false);
  const cards = alone ? local : shared || [];
  const [drag, setDrag] = useState(null), [problem, setProblem] = useState(''), [tries, again] = useState(0);
  useEffect(() => {
    host.call('board').then((b) => (b.new && JSON.stringify(local) !== JSON.stringify(INITIAL) ? host.call('apply', { op: 'import', cards: local }) : b))
      .then((b) => { setProblem(''); setShared(b.cards); }, (e) => {
        // The board is there but cannot be read: say so and try again, instead of showing other cards in its place.
        if (!/cannot be read/.test(e.message)) return setAlone(true);
        setProblem(e.message);
        setTimeout(() => again((n) => n + 1), 3000);
      });
  }, [tries]);
  useEvent(host, 'ext:kanban/changed', (e) => setShared(e.data.cards));

  const change = (op, here) => (alone ? setLocal(here) : host.call('apply', op).then((b) => setShared(b.cards), (e) => host.toast(e.message)));
  const add = (col, text) => {
    const id = Date.now().toString(36) + Math.random().toString(36).slice(2, 5);
    change({ op: 'add', id, col, text }, (cs) => [...cs, { id, col, text }]);
  };
  const del = (id) => change({ op: 'delete', id }, (cs) => cs.filter((c) => c.id !== id));
  const label = (id) => change({ op: 'label', id }, (cs) => cs.map((c) => c.id === id
    ? { ...c, label: LABELS[(LABELS.indexOf(c.label || 'none') + 1) % LABELS.length] } : c));
  const drop = (id, col, beforeId) => id !== beforeId && change({ op: 'move', id, col, before: beforeId }, (cs) => {
    const card = cs.find((c) => c.id === id);
    if (!card || id === beforeId) return cs;
    const rest = cs.filter((c) => c.id !== id);
    const moved = { ...card, col };
    const idx = beforeId ? rest.findIndex((c) => c.id === beforeId) : -1;
    if (idx >= 0) rest.splice(idx, 0, moved);
    else {
      let last = -1;
      rest.forEach((c, i) => { if (c.col === col) last = i; });
      rest.splice(last + 1, 0, moved);
    }
    return rest;
  });

  if (problem) return html`<div class="pad scroll" role="alert"><p>${problem}</p><p class="muted">Trying again every few seconds.</p></div>`;
  return html`<div class="pad scroll">
    <div class="row kanban-top"><span class="muted grow">${cards.length} cards. Drag to move.${alone ? ' Kept in this browser only.' : ''}</span>
      <button class="btn quiet" disabled=${!cards.some((c) => c.col === 'done')} onClick=${() => change({ op: 'clear' }, (cs) => cs.filter((c) => c.col !== 'done'))}>Clear done</button></div>
    <div class="kanban-cols">
      ${COLS.map(([id, title], i) => html`<${Column} key=${id} id=${id} title=${title} next=${COLS[i + 1]} onMove=${(card, col) => drop(card, col, null)}
        cards=${cards.filter((c) => c.col === id)} drag=${drag} setDrag=${setDrag}
        onDrop=${drop} onAdd=${add} onDel=${del} onLabel=${label} />`)}
    </div>
  </div>`;
}
export default { component: View };
