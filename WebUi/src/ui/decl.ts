// Today's declarative panels (ui/open element trees), drawn with elements. The terminal draws the same trees.
import { html, useState } from 'mux';
import { Icon } from './icons.js';
import { Markdown } from './md.js';
import { api } from '../api.js';
import { toast, current } from '../app.js';

/** Terminal panels write tick boxes as text; here they are drawn. */
const TICK = /^\[[ xX]\] /;
function Field({ n, emit }: any) {
  const [v, set] = useState(n.value || '');
  return html`<form class="row grow" onSubmit=${(e: any) => { e.preventDefault(); if (v.trim()) { emit(n.key, 'submit', v); set(''); } }}>
    <input class="field" aria-label=${n.placeholder || n.key} placeholder=${n.placeholder} value=${v} onInput=${(e: any) => set(e.target.value)}/></form>`;
}
export function Spark({ values, max = 100, height = 40 }: { values: number[]; max?: number; height?: number }) {
  const n = Math.max(2, values.length), pts = values.map((v, i) => `${(i / (n - 1)) * 100},${height - 2 - (Math.min(v, max) / max) * (height - 4)}`).join(' ');
  return html`<svg class="spark" viewBox=${`0 0 100 ${height}`} preserveAspectRatio="none" height=${height} aria-hidden="true"><polygon points=${`0,${height} ${pts} 100,${height}`}/><polyline points=${pts}/></svg>`;
}
function Node({ n, emit }: any): any {
  const kids = () => (n.children || []).map((c: any, i: number) => html`<${Node} key=${c.key || i} n=${c} emit=${emit}/>`);
  switch (n.type) {
    case 'box': return html`<div class=${'d-box ' + (n.dir === 'row' ? 'd-row' : 'd-col') + (n.border && n.border !== 'none' ? ' d-border' : '')} style=${`gap:${(n.gap || 0) * 8 + (n.dir === 'row' ? 0 : 6)}px`}>${kids()}</div>`;
    case 'text': return html`<div class=${`d-text c-${n.color || 'text'}${n.bold ? ' b' : ''}${n.dim ? ' dim' : ''}`}>${n.text}</div>`;
    case 'button': return html`<button class="btn" onClick=${() => emit(n.key, 'press', null)}>${n.label || n.key}</button>`;
    case 'input': return html`<${Field} n=${n} emit=${emit}/>`;
    case 'list': return html`<ul class="d-list">${(n.items || []).map((i: any) => html`<li key=${i.value}><button aria-current=${i.value === n.selected} onClick=${() => emit(n.key, 'select', i.value)}>${TICK.test(i.label) && html`<span class=${'box' + (/x/i.test(i.label[1]) ? ' ticked' : '')}><${Icon} name="check" size=${12}/></span>`}<span>${String(i.label || i.value).replace(TICK, '')}</span><small>${i.detail}</small></button></li>`)}</ul>`;
    case 'markdown': return html`<${Markdown} text=${n.text}/>`;
    case 'code': return html`<pre>${n.text}</pre>`;
    case 'progress': return html`<div class="d-progress"><progress max="1" value=${n.value} aria-label=${n.label || 'progress'}></progress><small>${n.label}</small></div>`;
    case 'table': return html`<div class="table-wrap"><table><thead><tr>${n.columns.map((c: any) => html`<th>${c}</th>`)}</tr></thead><tbody>${n.rows.map((r: any) => html`<tr>${r.map((c: any) => html`<td>${c}</td>`)}</tr>`)}</tbody></table></div>`;
    case 'spark': return html`<${Spark} values=${n.values} max=${n.max || 100}/>`;
  }
  return null;
}
export function DeclView({ panel }: { panel: any }) {
  const emit = (key: string, type: string, value: any) => api('/api/ext/panels/event', { json: { extension: panel.extension, id: panel.id, key, type, value } }, current.peek()).catch((e) => toast(e.message, panel.extension));
  return html`<div class="pad scroll"><${Node} n=${panel.view} emit=${emit}/></div>`;
}
