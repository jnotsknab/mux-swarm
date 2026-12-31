// Checking for and applying updates of Mux itself.
import { html, signal } from 'mux';
import { api } from '../api.js';

const state = signal<{ step: 'idle' | 'checking' | 'checked' | 'applying' | 'done'; plan?: any; message?: string }>({ step: 'idle' });

export async function checkForUpdate() {
  if (state.peek().step === 'checking' || state.peek().step === 'applying') return;
  state.value = { step: 'checking' };
  try { const plan = await api('/api/update'); state.value = { step: 'checked', plan }; } catch (e: any) { state.value = { step: 'done', message: 'Could not check: ' + e.message }; }
}
async function apply() {
  const plan = state.peek().plan;
  state.value = { step: 'applying', plan };
  try {
    const r = await api('/api/update', { method: 'POST' });
    state.value = { step: 'done', message: (r.message || 'Update finished.') + (r.restarting ? ' Restarting; this page reconnects by itself.' : '') };
  } catch (e: any) { state.value = { step: 'done', message: 'Update failed: ' + e.message }; }
}

export function Updates() {
  const s = state.value, p = s.plan;
  return html`<div class="upd" role="status">
    ${s.step === 'checked' && html`<p>${p.message || (p.updateAvailable ? `Version ${p.latestTag} is available.` : 'You are up to date.')}</p>`}
    ${s.step === 'checked' && p.updateAvailable && html`<p class="set-hint">Installed ${p.currentVersion}, available ${p.latestTag}. Updating downloads it and restarts Mux; running turns stop.</p>`}
    ${s.step === 'applying' && html`<p>Downloading and applying the update…</p>`}
    ${s.step === 'done' && html`<p>${s.message}</p>`}
    <div class="row wrap">
      <button type="button" class="btn" disabled=${s.step === 'checking' || s.step === 'applying'} onClick=${checkForUpdate}>${s.step === 'checking' ? 'Checking…' : 'Check for updates'}</button>
      ${s.step === 'checked' && p.updateAvailable && html`<button type="button" class="btn main" onClick=${apply}>Update and restart</button>`}</div></div>`;
}
