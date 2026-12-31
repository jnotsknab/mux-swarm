// The one popover, menu and dialog of the page: same motion, focus handling, Esc, outside click and phone behaviour
// everywhere. Built on the platform's popover and dialog, which give Esc, layering and outside click for free.
import { html, render, signal, useEffect, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';

/** Writes to the clipboard, also over plain http where navigator.clipboard is missing. */
export async function copyText(text: string): Promise<boolean> {
  try { if (navigator.clipboard && window.isSecureContext) { await navigator.clipboard.writeText(text); return true; } } catch { /* fall back */ }
  const back = document.activeElement as HTMLElement | null, t = document.createElement('textarea');
  t.value = text;
  t.style.cssText = 'position:fixed;opacity:0;top:0';
  document.body.appendChild(t);
  t.select();
  let ok = false;
  try { ok = document.execCommand('copy'); } catch { ok = false; }
  t.remove();
  back?.focus?.({ preventScroll: true });
  return ok;
}

/** True while something on top of the page owns the Escape key. */
export const overlayOpen = () => !!document.querySelector('dialog[open], :popover-open');

let ids = 0;
function place(box: HTMLElement, button: HTMLElement) {
  if (matchMedia('(max-width: 600px)').matches) { box.style.cssText = ''; return; } // a sheet at the bottom: css
  const b = button.getBoundingClientRect(), gap = 6, h = box.offsetHeight, w = box.offsetWidth;
  const up = b.top - gap - h >= 8 || b.top > innerHeight - b.bottom;
  box.dataset.side = up ? 'top' : 'bottom';
  box.style.top = Math.max(8, up ? b.top - gap - h : Math.min(b.bottom + gap, innerHeight - h - 8)) + 'px';
  box.style.left = Math.max(8, Math.min(b.left, innerWidth - w - 8)) + 'px';
}

export function Popover({ button, label, title, class: cls = '', boxClass = '', children, onOpen }: any) {
  const [id] = useState(() => 'pop-' + ++ids), [open, set] = useState(false);
  const btn = useRef<any>(null), box = useRef<any>(null);
  const close = () => { try { box.current?.hidePopover(); } catch { /* already closed */ } };
  useEffect(() => {
    const el = box.current;
    const before = (e: any) => { if (e.target !== el) return; if (e.newState === 'open') { set(true); onOpen?.(); } else if (el.contains(document.activeElement)) requestAnimationFrame(() => { const f = document.activeElement; if (!f || f === document.body || el.contains(f)) btn.current?.focus({ preventScroll: true }); }); };
    // Focus goes in once the box is really shown: the content can be drawn before that.
    const after = (e: any) => {
      if (e.target !== el) return;
      if (e.newState === 'closed') { set(false); return; }
      requestAnimationFrame(() => {
        if (!el.matches(':popover-open')) return;
        place(el, btn.current);
        const to = el.querySelector('[data-autofocus]') || el.querySelector('[role=option][aria-selected=true], button:not(:disabled), input') || el;
        to.focus({ preventScroll: true });
      });
    };
    el.addEventListener('beforetoggle', before);
    el.addEventListener('toggle', after);
    return () => { el.removeEventListener('beforetoggle', before); el.removeEventListener('toggle', after); };
  }, []);
  // The content decides the size: place again whenever it changes.
  useLayoutEffect(() => {
    if (!open) return;
    const el = box.current, again = () => place(el, btn.current), ro = new ResizeObserver(again);
    again();
    ro.observe(el);
    addEventListener('resize', again);
    return () => { ro.disconnect(); removeEventListener('resize', again); };
  }, [open]);
  return html`<button type="button" ref=${btn} class=${cls} popovertarget=${id} aria-label=${label} aria-haspopup="dialog" aria-expanded=${open} title=${title}>${button}</button>
    <div id=${id} ref=${box} popover="auto" class=${'pop ' + boxClass} role="dialog" aria-label=${label || title} tabindex="-1">${open && (typeof children === 'function' ? children(close) : children)}</div>`;
}

export interface Choice { value: string; label: string; hint?: string; note?: string; group?: string; current?: boolean; disabled?: boolean; title?: string }
export function Menu({ items, search, onPick, custom, empty, label }: { items: Choice[]; search?: string; onPick: (value: string) => void; custom?: boolean; empty?: string; label?: string }) {
  const [q, setQ] = useState(''), [sel, setSel] = useState(-1), list = useRef<any>(null);
  const words = q.trim().toLowerCase().split(/\s+/).filter(Boolean);
  let shown = items.filter((i) => words.every((w) => `${i.label} ${i.value} ${i.hint || ''} ${i.group || ''}`.toLowerCase().includes(w))).slice(0, 300);
  if (custom && q.trim() && !shown.some((i) => i.value === q.trim())) shown = [...shown, { value: q.trim(), label: q.trim(), hint: 'Use this id as typed' }];
  const at = sel >= 0 && sel < shown.length ? sel : Math.max(0, words.length ? 0 : shown.findIndex((i) => i.current));
  const go = (c?: Choice) => { if (c && !c.disabled) onPick(c.value); };
  const move = (to: number) => {
    const n = shown.length;
    if (!n) return;
    setSel((to + n) % n);
    requestAnimationFrame(() => { const el = list.current?.querySelector('[aria-selected=true]'); el?.scrollIntoView({ block: 'nearest' }); if (!search) el?.focus(); });
  };
  const key = (e: any) => {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); move(at + (e.key === 'ArrowDown' ? 1 : -1)); }
    else if (e.key === 'Home' || e.key === 'End') { if (e.target.value) return; e.preventDefault(); move(e.key === 'Home' ? 0 : shown.length - 1); }
    else if (e.key === 'Enter') { e.preventDefault(); go(shown[at]); }
  };
  useLayoutEffect(() => { list.current?.querySelector('[aria-selected=true]')?.scrollIntoView({ block: 'nearest' }); }, []);
  let group: string | undefined;
  return html`<div class="pm" onKeyDown=${key}>
    ${search && html`<div class="pm-search"><${Icon} name="search" size=${14}/><input data-autofocus aria-label=${search} placeholder=${search} value=${q} autocomplete="off" spellcheck="false" onInput=${(e: any) => { setQ(e.target.value); setSel(-1); }}/></div>`}
    <div class="pm-list" ref=${list} role="listbox" aria-label=${label || search || 'Choices'}>${shown.map((c, i) => {
      const head = c.group !== group && c.group;
      group = c.group;
      return html`${head && html`<p class="pm-group" key=${'g' + c.group} role="presentation">${c.group}</p>`}<button type="button" key=${c.value} role="option" tabindex=${i === at ? 0 : -1} aria-selected=${i === at} aria-current=${c.current ? 'true' : undefined} disabled=${c.disabled} title=${c.title} onClick=${() => go(c)} onPointerMove=${() => i !== at && setSel(i)}>
        <span class="pm-check">${c.current && html`<${Icon} name="check" size=${14}/>`}</span><span class="pm-text"><b class="marked">${c.label}</b>${c.hint && html`<small>${c.hint}</small>`}</span>${c.note && html`<small class="pm-note">${c.note}</small>`}</button>`;
    })}${!shown.length && html`<p class="muted pm-empty">${empty || 'Nothing matches.'}</p>`}</div></div>`;
}

const dialogs = signal<{ id: number; title: string; body: (close: () => void) => any; done: () => void }[]>([]);
let host: HTMLElement | null = null;
function Box({ d }: any) {
  const el = useRef<any>(null);
  const close = () => el.current?.close();
  useLayoutEffect(() => {
    const back = document.activeElement as HTMLElement | null;
    el.current.showModal();
    (el.current.querySelector('[data-autofocus]') as HTMLElement | null)?.focus();
    return () => back?.focus?.({ preventScroll: true });
  }, []);
  return html`<dialog class="dlg" ref=${el} aria-label=${d.title} onClose=${() => { dialogs.value = dialogs.peek().filter((x) => x.id !== d.id); d.done(); }} onClick=${(e: any) => e.target === el.current && close()}>
    <div class="dlg-in"><h2>${d.title}</h2>${d.body(close)}</div></dialog>`;
}
const Host = () => html`${dialogs.value.map((d) => html`<${Box} key=${d.id} d=${d}/>`)}`;
export function openDialog(title: string, body: (close: () => void) => any, done: () => void = () => {}): () => void {
  if (!host) { host = document.body.appendChild(document.createElement('div')); render(html`<${Host}/>`, host); }
  const id = ++ids;
  dialogs.value = [...dialogs.peek(), { id, title, body, done }];
  return () => (host?.querySelectorAll('dialog')[dialogs.peek().findIndex((d) => d.id === id)] as HTMLDialogElement | undefined)?.close();
}
/** A question with two answers. `remember` adds a tick box; its state comes back as `again: false`. */
export function ask(o: { title: string; text: any; ok?: string; cancel?: string; danger?: boolean; remember?: string }): Promise<false | { again: boolean }> {
  return new Promise((done) => {
    let answer: false | { again: boolean } = false, forget = false;
    openDialog(o.title, (close) => html`<p>${o.text}</p>
      ${o.remember && html`<label class="dlg-check"><input type="checkbox" onChange=${(e: any) => { forget = e.target.checked; }}/> ${o.remember}</label>`}
      <div class="row dlg-actions"><button type="button" class="btn quiet" onClick=${close}>${o.cancel || 'Cancel'}</button>
        <button type="button" data-autofocus class=${'btn main' + (o.danger ? ' danger' : '')} onClick=${() => { answer = { again: !forget }; close(); }}>${o.ok || 'Continue'}</button></div>`, () => done(answer));
  });
}
