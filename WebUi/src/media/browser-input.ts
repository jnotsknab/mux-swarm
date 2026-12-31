// Mouse, wheel, keyboard and paste from the browser panel's picture to the page behind it.
export type Send = (op: Record<string, unknown>) => void;

const mods = (e: any) => (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.metaKey ? 4 : 0) | (e.shiftKey ? 8 : 0);
const BTN = ['left', 'middle', 'right'];
// A drag (scrollbar thumb, slider, text selection) needs the held buttons on every move, and the
// release must reach the page even when the pointer leaves the view: capture the pointer while down.
const held = (e: PointerEvent) => (e.buttons & 1 ? 'left' : e.buttons & 2 ? 'right' : e.buttons & 4 ? 'middle' : '');

export function attachInput(view: HTMLElement, cv: HTMLCanvasElement, send: Send): () => void {
  const off: (() => void)[] = [];
  const on = (el: HTMLElement, type: string, fn: any, opt?: AddEventListenerOptions) => {
    el.addEventListener(type, fn, opt);
    off.push(() => el.removeEventListener(type, fn, opt));
  };
  // canvas coordinates are the page's viewport coordinates
  const pt = (e: { clientX: number; clientY: number }) => {
    const r = cv.getBoundingClientRect();
    return { x: (e.clientX - r.left) * (cv.width / r.width), y: (e.clientY - r.top) * (cv.height / r.height) };
  };
  // A finger: a tap clicks, a swipe scrolls.
  let touch: { id: number; x: number; y: number; moved: boolean } | null = null;
  on(cv, 'pointerdown', (e: PointerEvent) => {
    if (e.pointerType !== 'mouse') {
      if (e.isPrimary) { touch = { id: e.pointerId, x: e.clientX, y: e.clientY, moved: false }; try { cv.setPointerCapture(e.pointerId); } catch { /* gone */ } }
      return;
    }
    view.focus(); try { cv.setPointerCapture(e.pointerId); } catch { /* gone */ }
    const p = pt(e); send({ op: 'mouse', type: 'mousePressed', x: p.x, y: p.y, button: BTN[e.button] || 'left', buttons: e.buttons, clicks: e.detail || 1, mods: mods(e) });
    e.preventDefault();
  });
  on(cv, 'pointerup', (e: PointerEvent) => {
    if (e.pointerType !== 'mouse') {
      if (touch?.id !== e.pointerId) return;
      if (!touch.moved) {
        view.focus();
        const p = pt(e);
        send({ op: 'mouse', type: 'mousePressed', x: p.x, y: p.y, button: 'left', buttons: 1, clicks: 1, mods: 0 });
        send({ op: 'mouse', type: 'mouseReleased', x: p.x, y: p.y, button: 'left', buttons: 0, clicks: 1, mods: 0 });
      }
      touch = null;
      return;
    }
    const p = pt(e); send({ op: 'mouse', type: 'mouseReleased', x: p.x, y: p.y, button: BTN[e.button] || 'left', buttons: e.buttons, clicks: e.detail || 1, mods: mods(e) });
    try { cv.releasePointerCapture(e.pointerId); } catch { /* gone */ }
  });
  on(cv, 'pointercancel', () => { touch = null; });
  let lastMove = 0;
  on(cv, 'pointermove', (e: PointerEvent) => {
    if (e.pointerType !== 'mouse') {
      if (touch?.id !== e.pointerId) return;
      const dx = touch.x - e.clientX, dy = touch.y - e.clientY;
      if (!touch.moved && Math.abs(dx) + Math.abs(dy) < 10) return;
      const p = pt(e), r = cv.getBoundingClientRect();
      send({ op: 'wheel', x: p.x, y: p.y, dx: dx * (cv.width / r.width), dy: dy * (cv.height / r.height) });
      touch = { id: touch.id, x: e.clientX, y: e.clientY, moved: true };
      return;
    }
    // Hover moves are throttled; while a button is held every move goes through so drags track the cursor.
    const t = Date.now(); if (!e.buttons && t - lastMove < 40) return; lastMove = t;
    const p = pt(e); send({ op: 'mouse', type: 'mouseMoved', x: p.x, y: p.y, button: held(e), buttons: e.buttons, mods: mods(e) });
  });
  on(cv, 'wheel', (e: WheelEvent) => { const p = pt(e); send({ op: 'wheel', x: p.x, y: p.y, dx: e.deltaX, dy: e.deltaY }); e.preventDefault(); }, { passive: false });
  on(cv, 'contextmenu', (e: Event) => e.preventDefault());
  // Ctrl or Cmd with V is left to this browser, so that its paste event carries the text to the page.
  const paste = (e: KeyboardEvent) => (e.ctrlKey || e.metaKey) && !e.altKey && e.code === 'KeyV';
  on(view, 'keydown', (e: KeyboardEvent) => {
    if (paste(e)) return;
    const printable = e.key.length === 1 && !e.ctrlKey && !e.metaKey;
    send({ op: 'key', type: printable ? 'keyDown' : 'rawKeyDown', key: e.key, code: e.code, keyCode: e.keyCode, mods: mods(e), text: printable ? e.key : e.key === 'Enter' ? '\r' : '' });
    e.preventDefault();
  });
  on(view, 'keyup', (e: KeyboardEvent) => {
    if (paste(e)) return;
    send({ op: 'key', type: 'keyUp', key: e.key, code: e.code, keyCode: e.keyCode, mods: mods(e) });
    e.preventDefault();
  });
  on(view, 'paste', (e: ClipboardEvent) => { const t = e.clipboardData?.getData('text'); if (t) { send({ op: 'text', text: t }); e.preventDefault(); } });
  return () => off.forEach((f) => f());
}
