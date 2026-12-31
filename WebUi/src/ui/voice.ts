// Voice in the page: the two buttons of the message box, the line that shows a live conversation, the Voice panel
// and the voice rows of Settings.
import { html, useEffect, useState } from 'mux';
import './media-style.js';
import { Icon } from './icons.js';
import { register } from './parts.js';
import { api } from '../api.js';
import { cur, toast } from '../app.js';
import { addSettings, pref, setPref, sections } from '../prefs.js';
import { toggleDictation, voiceMode, recording, transcribing, NO_VOICE, type Target } from '../media/dictate.js';
import { liveState, liveNote, toggleLive, stopLive, canLive } from '../media/live.js';
import type { Session } from '../session.js';

const box = () => document.querySelector('[data-mux=composer-input]') as HTMLTextAreaElement | null;
const target = (session: Session, send: () => void): Target => ({
  thread: session.id,
  read: () => session.draft.peek(),
  write: (text) => { session.draft.value = text; },
  send: () => { if (!session.working.peek()) send(); },
  focus: () => box()?.focus(),
  fail: (message) => toast(message),
});

const LIVE: Record<string, string> = { connecting: 'Connecting…', listening: 'Listening', hearing: 'Hearing you', speaking: 'Speaking. Talk to interrupt.', working: 'Working on it' };

function StockVoiceButtons({ session, send }: { session: Session; send: () => void }) {
  const mode = voiceMode(), on = recording.value, state = liveState.value;
  const mic = transcribing.value && !on ? 'Transcribing…' : on ? 'Stop voice input' : 'Voice input';
  const talk = state ? `Live: ${state} (click to stop)` : 'Live: talk with Mux (realtime voice)';
  return html`${mode && pref('showMic') !== false && html`<button type="button" class="ib voice-b" data-mux="mic" data-voice=${mode} data-state=${on ? 'recording' : transcribing.value ? 'transcribing' : ''}
      title=${mic} aria-label=${mic} aria-pressed=${on} onClick=${() => toggleDictation(target(session, send))}><${Icon} name="mic"/></button>`}
    ${canLive() && html`<button type="button" class="ib voice-b" data-mux="live" data-state=${state} title=${talk} aria-label=${talk} aria-pressed=${!!state} onClick=${() => toggleLive(toast)}><${Icon} name="live"/></button>`}`;
}
export const VoiceButtons = register('composer-voice', StockVoiceButtons);

function StockLiveLine() {
  const state = liveState.value;
  if (!state) return null;
  return html`<div class="live-line" role="status" data-state=${state}><span class="live-dot"></span><b>${LIVE[state] || state}</b><span class="live-note" title=${liveNote.value}>${liveNote.value}</span>
    <button type="button" class="btn quiet" onClick=${stopLive}>Stop</button></div>`;
}
export const LiveLine = register('live-line', StockLiveLine);

// ---- choices (kept with the other settings of this browser)
function useDevices(kind: 'audioinput' | 'audiooutput') {
  const [list, set] = useState<MediaDeviceInfo[]>([]), state = liveState.value;
  useEffect(() => {
    const media = navigator.mediaDevices;
    if (!media?.enumerateDevices) return;
    const load = () => media.enumerateDevices().then((d) => set(d.filter((x) => x.kind === kind && x.deviceId && x.deviceId !== 'default')), () => {});
    void load();
    media.addEventListener('devicechange', load);
    return () => media.removeEventListener('devicechange', load);
  }, [kind, state]); // names appear once the microphone has been allowed
  return list;
}
const Device = ({ kind, pkey, label }: { kind: 'audioinput' | 'audiooutput'; pkey: string; label: string }) => {
  const list = useDevices(kind), v = pref<string>(pkey) || '';
  return html`<select class="field" aria-label=${label} value=${v} onChange=${(e: any) => setPref(pkey, e.target.value)}>
    <option value="">System default</option>${list.map((d, i) => html`<option key=${d.deviceId} value=${d.deviceId}>${d.label || `${label} ${i + 1}`}</option>`)}
    ${v && !list.some((d) => d.deviceId === v) && html`<option value=${v}>Chosen device (not connected)</option>`}</select>`;
};
const Mic = () => html`<${Device} kind="audioinput" pkey="voiceMic" label="Microphone"/>`;
const Speaker = () => html`<${Device} kind="audiooutput" pkey="voiceSpeaker" label="Speaker"/>`;

/** The voice the engine speaks with (speech.voice in Config.json): one for every browser and the terminal. */
function EngineVoice() {
  const [v, set] = useState<any>(null), [text, setText] = useState('');
  useEffect(() => { api('/api/speech/voice').then((r) => { set(r); setText(r.voice); }, () => set({ error: true })); }, []);
  const save = (e: Event) => {
    e.preventDefault();
    api('/api/speech/voice', { json: { voice: text.trim() } }).then((r) => { set(r); setText(r.voice); toast('Voice saved. It is used from the next live conversation.'); }, (x) => toast(x.message));
  };
  if (v?.error) return html`<span class="muted">Not available on this server.</span>`;
  return html`<form class="row" onSubmit=${save}><input class="field" aria-label="Voice name" placeholder=${v?.backend === 'local' ? 'Default voice' : "Provider's default"} value=${text} maxlength="100" onInput=${(e: any) => setText(e.target.value)}/>
    <button class="btn" disabled=${!v || text.trim() === v.voice}>Save</button></form>`;
}

addSettings('voice', 'Voice', 70, [
  { key: 'showMic', label: 'Show mic button', def: true },
  { key: 'dictationAutoSend', label: 'Send after a pause', hint: 'Browser speech recognition only: sends the message after 3 seconds of silence.', def: true },
  { key: 'dictationLang', label: 'Dictation language', hint: 'Browser speech recognition only.', def: 'en-US',
    options: [['en-US', 'English (US)'], ['en-GB', 'English (UK)'], ['de-DE', 'Deutsch'], ['es-ES', 'Español'], ['fr-FR', 'Français'], ['hi-IN', 'हिन्दी'], ['it-IT', 'Italiano'], ['ja-JP', '日本語'], ['ko-KR', '한국어'], ['pt-BR', 'Português (Brasil)'], ['zh-CN', '中文']] },
  { key: 'dictationMethod', label: 'Dictation method', hint: 'The desktop app always uses its own capture.', def: 'auto', options: [['auto', 'Browser speech when there is one'], ['server', 'Record, transcribed by this server']] },
  { key: 'voiceMic', label: 'Microphone', hint: 'For server transcription and live voice.', def: '', C: Mic },
  { key: 'voiceSpeaker', label: 'Speaker', hint: 'For live voice, where the browser can choose one.', def: '', C: Speaker },
  { key: 'engineVoice', label: 'Voice', hint: 'Saved on the server.', C: EngineVoice, wide: true },
]);

const Choice = ({ pkey, label, options, def }: any) => html`<select class="field" aria-label=${label} value=${pref(pkey) ?? def} onChange=${(e: any) => setPref(pkey, e.target.value)}>${options.map(([v, t]: any) => html`<option key=${v} value=${v}>${t}</option>`)}</select>`;
const Switch = ({ pkey, label }: any) => html`<label class="row voice-switch"><input type="checkbox" checked=${pref(pkey) !== false} onChange=${(e: any) => setPref(pkey, e.target.checked)}/> ${label}</label>`;

export function VoicePanel() {
  const session = cur(), mode = voiceMode(), state = liveState.value;
  const how = { host: 'the desktop app', speech: "the browser's speech recognition", server: 'recording, transcribed by this server', '': '' }[mode];
  const send = () => dispatchEvent(new CustomEvent('mux:submit', { detail: session.id }));
  const row = (label: string, control: any, hint?: string) => html`<div class="voice-row"><span>${label}${hint && html`<small>${hint}</small>`}</span>${control}</div>`;
  const rows = sectionRows();
  return html`<div class="pad scroll voice-panel"><h2>Voice</h2>
    <h3>Dictation</h3>
    <p class="muted">${mode ? `Words go into the message box through ${how}.` : NO_VOICE}</p>
    ${mode && html`<button type="button" class=${'btn' + (recording.value ? ' main' : '')} onClick=${() => toggleDictation(target(session, send))}><${Icon} name="mic" size=${14}/> ${recording.value ? 'Stop' : transcribing.value ? 'Transcribing…' : 'Start dictation'}</button>`}
    ${session.draft.value && html`<p class="voice-draft" aria-label="Message box">${session.draft.value}</p>`}
    <h3>Live conversation</h3>
    <p class="muted">${canLive() ? 'Talk with Mux; talk over it to interrupt. It hands real work to the lead agent.' : 'Live voice needs https or localhost and a browser with audio worklets.'}</p>
    ${canLive() && html`<button type="button" class=${'btn' + (state ? ' main' : '')} onClick=${() => toggleLive(toast)}><${Icon} name="live" size=${14}/> ${state ? 'Stop' : 'Start talking'}</button>`}
    <${LiveLine}/>
    <h3>Choices</h3>
    ${rows.map((r: any) => (r.C ? row(r.label, html`<${r.C} row=${r}/>`, r.hint) : r.options ? row(r.label, html`<${Choice} pkey=${r.key} label=${r.label} options=${r.options} def=${r.def}/>`, r.hint) : row(r.label, html`<${Switch} pkey=${r.key} label=${'On'}/>`, r.hint)))}</div>`;
}
const sectionRows = () => sections.value.find((s) => s.id === 'voice')?.rows || [];
