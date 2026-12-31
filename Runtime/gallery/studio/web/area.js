// A text box for text that others can change too: their change comes in without moving the caret, and the focus returns to it
// when the app was loaded again while someone was typing.
import { html, useLayoutEffect, useRef } from 'mux';
import { span } from './sync.js';

export function Area({ name, value, onText, store, select, ...rest }) {
  const el = useRef();
  useLayoutEffect(() => {
    const n = el.current;
    if (n.value === value) return;
    const [i, j, text] = span(n.value, value), at = [n.selectionStart, n.selectionEnd].map((p) => (p <= i ? p : p >= j ? p + text.length - (j - i) : i + text.length));
    n.value = value;
    if (document.activeElement === n) n.setSelectionRange(...at);
  }, [value]);
  useLayoutEffect(() => {
    const n = el.current, was = store.ui.focus;
    if (was?.name === name) { store.ui.focus = null; n.focus({ preventScroll: true }); n.setSelectionRange(was.a, was.b); }
    else if (select !== undefined) { n.focus({ preventScroll: true }); if (select) n.select(); else n.setSelectionRange(n.value.length, n.value.length); }
  }, []);
  return html`<textarea ...${rest} ref=${el} data-area=${name} onFocusOut=${(e) => store.left(e.target)} onInput=${(e) => onText(e.target.value)}></textarea>`;
}
