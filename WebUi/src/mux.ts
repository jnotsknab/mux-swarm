// The 'mux' module: the only thing a UI component imports (the page's import map points 'mux' here). The library
// behind it is Mux's own business; what this file exports is the contract.
import { useEffect, useRef, useState } from './vendor/mux-vendor.js';
export * from './vendor/mux-vendor.js';
export { Icon } from './ui/icons.js';
export { Markdown } from './ui/md.js';
export { ThreadFace, FACE_WORDS } from './ui/faces.js';

/** Like useState, but the value survives reloads, layout moves and restarts. */
export function useStored<T>(host: any, key: string, initial: T): [T, (next: T | ((old: T) => T)) => void] {
  const [v, set] = useState<T>(() => host.state.get(key, initial));
  return [v, (next) => set((old: T) => { const n = typeof next === 'function' ? (next as (old: T) => T)(old) : next; host.state.set(key, n); return n; })];
}

/** Listen to an engine event, or to an extension's process: useEvent(host, 'ext:jobs/changed', (e) => e.data). */
export function useEvent(host: any, type: string, fn: (e: any) => void): void {
  const latest = useRef(fn);
  latest.current = fn;
  useEffect(() => host.on(type, (e: any) => latest.current(e)), [host, type]);
}
