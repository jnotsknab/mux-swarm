// The choices of this browser and the rows the Settings panel shows. The values live in the old page's own storage
// key, so a user's settings, and files exported there, keep working. Any part of the page adds rows with
// addSettings() and reads a value with pref().
import { signal } from 'mux';

const KEY = 'muxSettings.v1';
const read = (): Record<string, any> => {
  try { const v = JSON.parse(localStorage.getItem(KEY) || '{}'); return v && typeof v === 'object' && !Array.isArray(v) ? v : {}; } catch { return {}; }
};
export const prefs = signal<Record<string, any>>(read());
export const defaults: Record<string, any> = {};

/** The chosen value, or the default of its row. Reading it inside a component or effect follows later changes. */
export function pref<T = any>(key: string): T {
  const v = prefs.value[key];
  return (v === undefined || (defaults[key] !== undefined && typeof v !== typeof defaults[key]) ? defaults[key] : v) as T;
}
export function writePrefs(next: Record<string, any>): boolean {
  prefs.value = next;
  try { localStorage.setItem(KEY, JSON.stringify(next)); return true; } catch { return false; } // blocked or full
}
export const setPref = (key: string, value: any) => writePrefs({ ...prefs.peek(), [key]: value });
addEventListener('storage', (e) => { if (e.key === KEY) prefs.value = read(); });

/** One row. A switch when `def` is true or false, a choice with `options`, a slider with `min`; `C` draws its own control. */
export interface Row {
  key: string; label: string; hint?: string; words?: string; def?: any;
  options?: [any, string][]; min?: number; max?: number; step?: number; unit?: (v: number) => string;
  C?: any; wide?: boolean; when?: () => boolean;
}
export interface Section { id: string; title: string; order: number; rows: Row[] }
export const sections = signal<Section[]>([]);

/** Add rows to a section, creating it if needed. A row with a key that is there already replaces it. */
export function addSettings(id: string, title: string, order: number, rows: Row[]): void {
  for (const r of rows) if (r.def !== undefined) defaults[r.key] = r.def;
  const old = sections.peek().find((s) => s.id === id), keys = new Set(rows.map((r) => r.key));
  const next = { id, title: old?.title || title, order: old?.order ?? order, rows: [...(old?.rows.filter((r) => !keys.has(r.key)) || []), ...rows] };
  sections.value = [...sections.peek().filter((s) => s.id !== id), next].sort((a, b) => a.order - b.order);
}
