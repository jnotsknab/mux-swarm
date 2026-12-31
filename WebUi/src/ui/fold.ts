// Folding: long replies, code, diffs and output show their first lines and a clear way to open them. Opening and
// closing is animated, and what was clicked stays where it is on screen.
import { html, useLayoutEffect, useRef, useState } from 'mux';
import { Icon } from './icons.js';
import { copyText } from './pop.js';
import { opt } from '../session.js';
import { toast } from '../app.js';

/** Keeps el where it is while something above or inside it changes height, and stops the view following new text. */
export function anchor(el: HTMLElement | null) {
  const view = el?.closest('.transcript') as HTMLElement | null;
  if (!el || !view) return;
  view.dispatchEvent(new CustomEvent('mux:hold'));
  const at = el.getBoundingClientRect().top;
  const until = performance.now() + 340;
  const fix = () => {
    if (!el.isConnected) return;
    const d = el.getBoundingClientRect().top - at;
    if (d) view.scrollTop += d;
    if (performance.now() < until) requestAnimationFrame(fix);
  };
  requestAnimationFrame(fix);
}

export const copy = (text: string, what = 'Copied.') => copyText(text).then((ok) => toast(ok ? what : 'Copy failed.'));
export function CopyButton({ text, label = 'Copy', what }: { text: string | (() => string); label?: string; what?: string }) {
  const [done, set] = useState(false);
  return html`<button type="button" class="act" title=${label} aria-label=${label} onClick=${(e: any) => { e.stopPropagation(); void copy(typeof text === 'function' ? text() : text, what).then(() => { set(true); setTimeout(() => set(false), 1400); }); }}><${Icon} name=${done ? 'check' : 'copy'} size=${14}/></button>`;
}

/** A block that shows `lines` lines until opened. `fold` is whether it starts folded; `more` names what is hidden. */
export function Clamp({ lines, fold, more = 'Show all', off, children }: { lines: number; fold: boolean; more?: string; off?: boolean; children?: any }) {
  const box = useRef<any>(null), [pick, set] = useState<boolean | null>(null), [limit, setLimit] = useState(0), moving = useRef(false);
  const open = pick ?? !fold;
  useLayoutEffect(() => {
    const el = box.current, inner = el.firstElementChild as HTMLElement;
    const measure = () => {
      if (off) { setLimit(0); return; }
      const text = inner.querySelector('p, pre, span, li, td') || inner;
      const lh = parseFloat(getComputedStyle(text).lineHeight) || 20;
      // A heading at the top does not count as one of the lines: a preview of only a title says nothing.
      const head = inner.querySelector('.prose > :is(h2, h3, h4):first-child') as HTMLElement | null;
      const cut = Math.round(lines * lh + 2 + (head ? head.offsetHeight + 11 : 0));
      // Worth folding only when it hides more than a line.
      setLimit(inner.offsetHeight > cut + lh * 1.5 ? cut : 0);
    };
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(inner);
    return () => ro.disconnect();
  }, [lines, off]);
  const toggle = (e: any) => {
    const el = box.current, inner = el.firstElementChild, button = e.currentTarget;
    anchor(open ? button : el);
    moving.current = true;
    el.style.maxHeight = el.offsetHeight + 'px';
    void el.offsetHeight;
    el.style.maxHeight = (open ? limit : inner.offsetHeight) + 'px';
    const done = () => { moving.current = false; if (!open) el.style.maxHeight = ''; el.removeEventListener('transitionend', done); };
    el.addEventListener('transitionend', done);
    setTimeout(done, 320);
    set(!open);
  };
  const folded = limit > 0 && !open;
  useLayoutEffect(() => { if (!moving.current) box.current.style.maxHeight = folded ? limit + 'px' : ''; }, [folded, limit]);
  return html`<div class="clip" data-folded=${folded}><div class="clip-box" ref=${box}><div class="clip-in">${children}</div></div>
    ${limit > 0 && html`<button type="button" class="clip-more" aria-expanded=${open} onClick=${toggle}><${Icon} name="chevron" size=${12}/>${open ? 'Show less' : more}</button>`}</div>`;
}

export const folds = () => opt('collapseCardsByDefault', true);
export const over = (length: number) => length > opt('collapseThreshold', 200);
export const previewLines = (times = 1, least = 1) => Math.max(least, opt('streamPreviewLines', 2) * times);

/** A code block of a reply: its language, a copy button, and a fold when it is long. */
export function Code({ lang, text }: { lang: string; text: string }) {
  const count = text.split('\n').length;
  return html`<div class="code"><div class="code-head"><span>${lang || 'code'}</span><${CopyButton} text=${text} label="Copy code" what="Code copied."/></div>
    <${Clamp} lines=${previewLines(4, 8)} fold=${folds() && over(text.length) && count > previewLines(4, 8) + 2} more=${`Show all ${count} lines`}><pre data-lang=${lang}><code>${text}</code></pre><//></div>`;
}
