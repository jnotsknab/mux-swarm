// Today's declarative panels (ui/open element trees), drawn with elements. The terminal draws the same trees.
import { html, useMemo, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { Markdown } from './md.js';
import { Rows } from './rows.js';
import { api } from '../api.js';
import { toast, current } from '../app.js';

/** Terminal panels write tick boxes as text; here they are drawn. */
const TICK = /^\[[ xX]\] /;
function Field({ n, emit }: any) {
  const [v, set] = useState(n.value || '');
  return html`<form class="row grow" onSubmit=${(e: any) => { e.preventDefault(); if (v.trim()) { emit(n.key, 'submit', v); set(''); } }}>
    <input class="field" aria-label=${n.placeholder || n.key} placeholder=${n.placeholder} value=${v} onInput=${(e: any) => set(e.target.value)}/></form>`;
}
/** Theme roles of a tree, and the page's variables for them. */
const ROLE: Record<string, string> = { text: 'text', muted: 'muted', accent: 'accent', success: 'green', warning: 'amber', error: 'red', info: 'blue' };
const paint = (c?: string) => (c ? (c[0] === '#' ? c : `var(--${ROLE[c] || 'text'})`) : undefined);
/** One line of text as the terminal shows it: no escape sequences, no control characters. */
const plain = (s: string) => (/[\x00-\x1f\x7f-\x9f]/.test(s) ? s.replace(/\x1b(\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)?|[ -/]*[0-~])?/g, '').replace(/[\x00-\x1f\x7f-\x9f]/g, '') : s);

/** The numbers from their lowest to their highest value, like the bars in the terminal. */
function Spark({ values, label, color }: { values: number[]; label: string; color?: string }) {
  const low = Math.min(...values), span = Math.max(...values) - low, all = values.length === 1 ? [values[0], values[0]] : values;
  const pts = all.map((v, i) => `${(i / (all.length - 1)) * 100},${30 - (span ? (v - low) / span : 0) * 28}`).join(' ');
  return html`<div class="d-spark">${label && html`<small>${label}</small>`}${values.length > 0 && html`<svg class="spark" viewBox="0 0 100 32" preserveAspectRatio="none" height="32" role="img" style=${{ '--line': paint(color) }}
    aria-label=${`${label || 'Chart'}: ${values.length} values from ${low} to ${low + span}, last ${values[values.length - 1]}`}><polygon points=${`0,32 ${pts} 100,32`}/><polyline points=${pts}/></svg>`}</div>`;
}

const cell = (c: any) => plain((typeof c === 'string' ? c : c === null || c === undefined ? '' : JSON.stringify(c)).slice(0, 200));
function Table({ n }: any) {
  const head: any[] = n.columns || [], rows: any[][] = n.rows || [], width = Math.max(head.length, ...rows.map((r) => r.length)), at = Array.from({ length: width }, (_, i) => i);
  return html`<div class="table-wrap d-table"><table>${head.length > 0 && html`<thead><tr>${at.map((i) => html`<th>${cell(head[i])}</th>`)}</tr></thead>`}
    <tbody>${rows.map((r) => html`<tr>${at.map((i) => html`<td>${cell(r[i])}</td>`)}</tr>`)}</tbody></table></div>`;
}

// ---- canvas: rows of styled cells on a fixed grid; the process gets every key and click
const letters = new Intl.Segmenter();
/** Characters a terminal draws two cells wide. */
const WIDE = /\p{Emoji_Presentation}|\ufe0f|\u200d|[\u1100-\u115f\u2e80-\u303e\u3041-\ua4c6\ua960-\ua97c\uac00-\ud7a3\uf900-\ufaff\ufe10-\ufe19\ufe30-\ufe6b\uff01-\uff60\uffe0-\uffe6\u{20000}-\u{3fffd}]/u;
/** Block characters are drawn, not typeset: a font would leave gaps between cells. */
function block(c: number): string | undefined {
  const bar = (to: string, part: number) => `linear-gradient(to ${to}, currentColor ${part * 100}%, transparent 0)`;
  if (c === 0x2580) return bar('bottom', .5);
  if (c > 0x2580 && c <= 0x2588) return bar('top', (c - 0x2580) / 8);
  if (c > 0x2588 && c < 0x2590) return bar('right', (0x2590 - c) / 8);
  if (c === 0x2590) return bar('left', .5);
  return c > 0x2590 && c < 0x2594 ? `linear-gradient(color-mix(in srgb, currentColor ${(c - 0x2590) * 25}%, transparent) 0 0)` : undefined;
}
interface Glyphs { text: string; cells: number; one: string }
/** Plain letters stay together; anything a fallback font may draw at another width gets its own box of whole cells. */
function split(text: string): Glyphs[] {
  if (/^[\x20-\x7e]*$/.test(text)) return [{ text, cells: text.length, one: '' }];
  const out: Glyphs[] = [];
  for (const { segment: s } of letters.segment(text)) {
    const c = s.charCodeAt(0), last = out[out.length - 1], one = s.length === 1 && c < 0x7f ? '' : s;
    if (last && last.one === one && (!one || (block(c) && (c < 0x2589 || c > 0x2590)))) { last.text += s; last.cells++; } else out.push({ text: s, cells: WIDE.test(s) ? 2 : 1, one });
  }
  return out;
}
const KEYS: Record<string, string> = { ' ': 'Space', ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right' };
const OEM: Record<string, string> = { Semicolon: 'Oem1', Equal: 'OemPlus', Comma: 'OemComma', Minus: 'OemMinus', Period: 'OemPeriod', Slash: 'Oem2', Backquote: 'Oem3', BracketLeft: 'Oem4', Backslash: 'Oem5', BracketRight: 'Oem6', Quote: 'Oem7' };
/** The name the terminal gives a key: the character itself, or a chord such as Up, Space, Ctrl+A, Shift+F5. Null: not a key of its own. */
function keyName(e: KeyboardEvent): string | null {
  if (e.key === 'Dead') return null;                       // an accent waits for its letter
  const char = [...e.key].length === 1 && e.key !== ' ';
  if (char && ((!e.ctrlKey && !e.altKey) || e.getModifierState('AltGraph'))) return e.key;
  const name = KEYS[e.key] || (/^(Enter|Backspace|Delete|Insert|Home|End|PageUp|PageDown|F\d+)$/.test(e.key) ? e.key : /^(?:Key|Digit)(.)$/.exec(e.code)?.[1] || OEM[e.code]);
  return name ? (e.ctrlKey ? 'Ctrl+' : '') + (e.altKey ? 'Alt+' : '') + (e.shiftKey ? 'Shift+' : '') + name : null;
}
function Canvas({ n, emit }: any) {
  const unit = useRef<any>(null);
  const rows = useMemo(() => (n.rows || []).map((row: any) => (Array.isArray(row) ? row : [row]).map((r: any) => ({ r, parts: split(plain((typeof r === 'string' ? r : r.t).slice(0, 500))) }))), [n]);
  const cols = Math.max(1, ...rows.map((row: any[]) => row.reduce((w, x) => w + x.parts.reduce((k: number, g: Glyphs) => k + g.cells, 0), 0)));
  const key = (e: any) => {
    if (e.key === 'Escape') {                            // the keyboard goes back to the message box; Tab goes on by itself
      e.preventDefault(); e.stopPropagation();
      e.currentTarget.blur(); (document.querySelector('[data-mux=composer-input]') as any)?.focus();
      return;
    }
    if (e.key === 'Tab' || e.metaKey || e.isComposing || e.defaultPrevented) return;
    const name = keyName(e);
    if (name) { e.preventDefault(); e.stopPropagation(); emit(n.key, 'key', name, e.repeat); }
  };
  const click = (e: any) => {
    const line = e.target.closest('.d-line');
    if (line) emit(n.key, 'click', `${Math.max(0, Math.floor((e.clientX - line.getBoundingClientRect().left) / (unit.current.getBoundingClientRect().width / 10)))},${[...line.parentElement.children].indexOf(line)}`);
  };
  return html`<div class="d-canvas" style=${{ '--cols': cols }}><div class="d-grid" tabindex="0" data-autofocus role="application" aria-label=${`${n.key}: takes the keyboard, Escape gives it back`} onKeyDown=${key} onClick=${click}>
    ${rows.map((row: any[], y: number) => html`<div class="d-line" key=${y}>${row.map(({ r, parts }) => html`<span class=${r.bold ? 'b' : ''} style=${{ color: paint(r.fg), background: paint(r.bg) }}>${parts.map((g: Glyphs) =>
      (g.one ? html`<i style=${{ width: g.cells + 'ch', backgroundImage: block(g.one.charCodeAt(0)) }} class=${block(g.one.charCodeAt(0)) ? 'fill' : ''}>${g.text}</i>` : g.text))}</span>`)}</div>`)}
    <b class="d-unit" ref=${unit}></b></div></div>`;
}
function Node({ n, emit }: any): any {
  const kids = () => (n.children || []).map((c: any, i: number) => html`<${Node} key=${c.key || i} n=${c} emit=${emit}/>`);
  switch (n.type) {
    case 'box': return html`<div class=${'d-box ' + (n.dir === 'row' ? 'd-row' : 'd-col') + (n.border && n.border !== 'none' ? ' d-border' : '')} style=${`gap:${(n.gap || 0) * 8 + (n.dir === 'row' ? 0 : 6)}px`}>${kids()}</div>`;
    case 'text': return html`<div class=${`d-text c-${n.color || 'text'}${n.bold ? ' b' : ''}${n.dim ? ' dim' : ''}`}>${n.text}</div>`;
    case 'button': return html`<button class="btn" onClick=${() => emit(n.key, 'press', null)}>${n.label || n.key}</button>`;
    case 'input': return html`<${Field} n=${n} emit=${emit}/>`;
    case 'list': return html`<ul class="d-list"><${Rows} height=${32} list=${(n.items || []).map((i: any) => html`<li key=${i.value}><button aria-current=${i.value === n.selected} onClick=${() => emit(n.key, 'select', i.value)}>${TICK.test(i.label) && html`<span class=${'box' + (/x/i.test(i.label[1]) ? ' ticked' : '')}><${Icon} name="check" size=${12}/></span>`}<span class="marked">${String(i.label || i.value).replace(TICK, '')}</span><small>${i.detail}</small></button></li>`)}/></ul>`;
    case 'markdown': return html`<${Markdown} text=${n.text}/>`;
    case 'code': return html`<pre>${n.text}</pre>`;
    case 'progress': return html`<div class="d-progress"><progress max="1" value=${n.value} aria-label=${n.label || 'progress'}></progress><small>${n.label}</small></div>`;
    case 'table': return html`<${Table} n=${n}/>`;
    case 'spark': return html`<${Spark} values=${n.values || []} label=${n.label || ''} color=${n.color}/>`;
    case 'canvas': return html`<${Canvas} n=${n} emit=${emit}/>`;
  }
  return null;
}
/** Actions reach the process one after the other: two requests at once could swap two keys. */
let line: Promise<unknown> = Promise.resolve(), waiting = 0;
export function DeclView({ panel }: { panel: any }) {
  const emit = (key: string, type: string, value: any, repeat = false) => {
    if (repeat && waiting > 2) return;                   // a held key must not pile up behind a slow connection
    const thread = current.peek();
    waiting++;
    line = line.then(() => api('/api/ext/panels/event', { json: { extension: panel.extension, id: panel.id, key, type, value } }, thread)).catch((e) => toast(e.message, panel.extension)).finally(() => { waiting--; });
  };
  return html`<div class="pad scroll"><${Node} n=${panel.view} emit=${emit}/></div>`;
}
