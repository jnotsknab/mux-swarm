// Dictation into the message box. The first way that applies: the desktop shell's bridge (window.muxHost.voice),
// the browser's speech recognition, or recording and POST /api/voice/transcribe (needs localhost or https).
import { signal } from 'mux';
import { api } from '../api.js';
import { pref } from '../prefs.js';
import { DICT_RATE, makePhraseSegmenter, phraseWav, wavSamples } from './phrases.js';

export type VoiceMode = 'host' | 'speech' | 'server' | '';
/** Where the words go: the message box the dictation was started from. */
export interface Target {
  thread: string;
  read(): string;
  write(text: string): void;
  /** Send what is in the box. Does nothing while the agent is busy. */
  send(): void;
  focus(): void;
  fail(message: string): void;
}

export const recording = signal(false), transcribing = signal(false), hostReady = signal(0);
addEventListener('mux:host-ready', () => { hostReady.value++; });

const SILENCE_DELAY_MS = 3000; // this much silence sends what browser speech heard
const Recognition = () => (window as any).SpeechRecognition || (window as any).webkitSpeechRecognition;
const hostVoice = (): any => {
  const h = (window as any).muxHost;
  return h && h.voice && Array.isArray(h.capabilities) && h.capabilities.indexOf('voice') >= 0 ? h.voice : null;
};
const canRecord = () => !!(isSecureContext && !!navigator.mediaDevices?.getUserMedia && ((window as any).MediaRecorder || (window as any).AudioWorkletNode));
const canStream = () => !!(isSecureContext && !!navigator.mediaDevices?.getUserMedia && (window as any).AudioContext && (window as any).AudioWorkletNode);

export function voiceMode(): VoiceMode {
  hostReady.value;
  if (hostVoice()) return 'host';
  if (Recognition() && !(pref('dictationMethod') === 'server' && canRecord())) return 'speech';
  return canRecord() ? 'server' : '';
}
export const NO_VOICE = 'Voice input needs Chrome or Edge, the desktop app, or https or localhost for transcription by this server.';

/** The chosen microphone, for every capture the page opens itself. */
export function micConstraints(): MediaTrackConstraints {
  const id = pref<string>('voiceMic');
  return { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1, ...(id ? { deviceId: { ideal: id } } : {}) };
}

const why = (e: any) => 'Voice: ' + (e && e.message ? e.message : e);
let target: Target;

// ---- browser speech recognition (continuous; sends after a pause)
let recognition: any = null, silence: any = null;
function resetSilence() {
  clearTimeout(silence);
  if (!recording.peek()) return;
  silence = setTimeout(() => {
    if (pref('dictationAutoSend') !== false && target.read().trim()) target.send(); // recording goes on
  }, SILENCE_DELAY_MS);
}
function startRecognition() {
  const r = new (Recognition())();
  recognition = r;
  r.continuous = true;
  r.interimResults = true;
  r.lang = pref<string>('dictationLang') || 'en-US';
  r.onstart = () => { recording.value = true; resetSilence(); };
  r.onresult = (event: any) => {
    let interim = '', final = '';
    for (let i = event.resultIndex; i < event.results.length; ++i) {
      if (event.results[i].isFinal) final += event.results[i][0].transcript;
      else interim += event.results[i][0].transcript;
    }
    if (final || interim) resetSilence();
    if (final) {
      const cur = target.read();
      target.write(cur + (cur && !cur.endsWith(' ') ? ' ' : '') + final);
    }
  };
  r.onerror = (event: any) => {
    if (event.error === 'no-speech') return; // happens naturally when silent
    stopRecognition();
    target.fail('Voice: ' + event.error);
  };
  r.onend = () => {
    if (recording.peek() && recognition === r) { try { r.start(); } catch { /* already started */ } }
  };
  r.start();
}
function stopRecognition() {
  recording.value = false;
  clearTimeout(silence);
  const r = recognition;
  recognition = null;
  try { r?.stop(); } catch { /* not running */ }
}

// ---- recorded capture and live phrases
// Whisper prints non-speech annotations ([BLANK_AUDIO], (air whooshing), [MUSIC]) as whole lines.
export function cleanTranscript(text: any): string {
  return String(text || '').split(/\r?\n/).map((l) => l.trim())
    .filter((l) => l && !/^\[[^\]]*\]$/.test(l) && !/^\([^)]*\)$/.test(l)).join(' ').trim();
}
function append(to: Target, text: string): boolean {
  const t = cleanTranscript(text);
  if (!t) return false;
  const cur = to.read();
  to.write(cur + (cur && !/\s$/.test(cur) ? ' ' : '') + t);
  return true;
}
/** The server says why (whisper not installed yet, needs ffmpeg for this format, busy, ...): that is shown. */
async function transcribe(blob: Blob, thread: string): Promise<string> {
  for (let attempt = 0; ; attempt++) {
    try {
      const r = await api('/api/voice/transcribe', { method: 'POST', headers: { 'Content-Type': (blob.type || 'audio/wav').split(';')[0] }, body: blob }, thread);
      return r.text || '';
    } catch (e: any) {
      const busy = /busy|too many/i.test(e.message);
      if (busy && attempt < 5) { await new Promise((res) => setTimeout(res, 300)); continue; } // another clip is running
      throw new Error(busy ? 'busy, try again' : e.message || 'transcribe failed');
    }
  }
}

let rec: any = null, chunks: Blob[] = [];
async function startCapture() {
  if (voiceMode() === 'host') { await hostVoice().start(); return; }
  const stream = await navigator.mediaDevices.getUserMedia({ audio: micConstraints() });
  chunks = [];
  rec = new MediaRecorder(stream);
  rec.ondataavailable = (e: any) => { if (e.data && e.data.size) chunks.push(e.data); };
  rec.start();
}
async function stopCapture(): Promise<string> {
  if (voiceMode() === 'host') return await hostVoice().stop();
  if (!rec) return '';
  const r = rec; rec = null;
  await new Promise((res) => { r.onstop = res; r.stop(); });
  r.stream.getTracks().forEach((t: any) => t.stop());
  return transcribe(new Blob(chunks, { type: r.mimeType || 'audio/webm' }), target.thread);
}

// Live dictation: each phrase (ended by a short pause, or cut at 15 s of speech) is transcribed and added to the
// message box at once, in order; the mic stays on until it is clicked again. Never sent by itself.
let dict: any = null;
function dictPhrase(st: any, rate: number) {
  return (samples: Float32Array) => {
    st.chain = st.chain.then(async () => {
      st.pending++; transcribing.value = true;
      try { if (append(st.to, await transcribe(phraseWav(samples, rate), st.to.thread))) st.got = true; }
      catch (e: any) { if (!st.failed) { st.failed = true; st.to.fail(why(e)); } }
      finally { if (--st.pending === 0) transcribing.value = false; }
    });
  };
}
const fresh = (): any => ({ to: target, chain: Promise.resolve(), pending: 0, got: false, failed: false });
// Desktop shell with native capture: poll the audio captured so far and cut phrases the same way, while the shell
// keeps recording (pages on a plain-http address cannot open the mic in the page itself).
async function startHostDictation(hv: any) {
  const st = { ...fresh(), host: hv, timer: 0 };
  await hv.start();
  st.seg = makePhraseSegmenter(DICT_RATE, dictPhrase(st, DICT_RATE));
  const poll = async () => {
    if (dict !== st) return;
    try {
      const buf = await hv.take();
      if (dict !== st) return;
      if (buf) st.seg.push(wavSamples(buf).samples);
    } catch { /* a missed poll only delays text; stop reports real errors */ }
    if (dict === st) st.timer = setTimeout(poll, 200);
  };
  dict = st; recording.value = true;
  st.timer = setTimeout(poll, 200);
}
async function startDictation() {
  const st = fresh();
  try {
    st.stream = await navigator.mediaDevices.getUserMedia({ audio: micConstraints() });
    st.ctx = new AudioContext();
    await st.ctx.audioWorklet.addModule(new URL('../worklets/dictate-capture.js', import.meta.url));
    const src = st.ctx.createMediaStreamSource(st.stream);
    const node = new AudioWorkletNode(st.ctx, 'mux-dictate-capture');
    const sink = st.ctx.createGain(); sink.gain.value = 0; // keeps the node pulled without playing the mic back
    src.connect(node); node.connect(sink); sink.connect(st.ctx.destination);
    st.seg = makePhraseSegmenter(st.ctx.sampleRate, dictPhrase(st, st.ctx.sampleRate));
    node.port.onmessage = (e) => { if (dict === st) st.seg.push(e.data); };
  } catch (e) {
    try { st.stream?.getTracks().forEach((t: any) => t.stop()); } catch { /* gone */ }
    try { st.ctx?.close(); } catch { /* gone */ }
    throw e;
  }
  dict = st; recording.value = true;
}
async function stopDictation() {
  const st = dict; if (!st) return;
  dict = null; recording.value = false;
  if (st.host) {
    clearTimeout(st.timer);
    try { // the last bit of audio since the final poll
      const wav = await st.host.stopRaw();
      if (wav) st.seg.push(wavSamples(wav).samples);
    } catch { /* what was polled is kept */ }
  }
  st.seg.flush(); // the phrase still being spoken when the mic was turned off
  try { st.stream?.getTracks().forEach((t: any) => t.stop()); } catch { /* gone */ }
  try { await st.ctx?.close(); } catch { /* gone */ }
  await st.chain;
  if (!st.got && !st.failed) st.to.fail('Voice: no speech detected');
  st.to.focus();
}

let busy = false, streamUnavailable = false; // the in-page mic was refused here (e.g. a desktop webview): use native capture

/** The mic button: start, or stop what is running. `to` is the message box the button belongs to. */
export async function toggleDictation(to: Target): Promise<void> {
  if (recognition) { stopRecognition(); return; }
  if (busy) return;
  if (dict) { busy = true; try { await stopDictation(); } finally { busy = false; } return; }
  if (!recording.peek()) target = to; // a running recording keeps the box it started in
  const mode = voiceMode();
  if (mode === 'speech' && !recording.peek()) {
    try { startRecognition(); } catch (e) { stopRecognition(); to.fail(why(e)); }
    return;
  }
  if (!mode) { to.fail(NO_VOICE); return; }
  // Live dictation first (phrases appear while you talk): the desktop shell's native capture when it can hand over
  // audio while recording (take), else the in-page mic. Older shells record until the second click.
  const hv = hostVoice();
  if (!recording.peek() && hv && typeof hv.take === 'function' && typeof hv.stopRaw === 'function') {
    try { busy = true; await startHostDictation(hv); }
    catch (e) { to.fail(why(e)); }
    finally { busy = false; }
    return;
  }
  if (!recording.peek() && canStream() && !streamUnavailable) {
    try { busy = true; await startDictation(); return; }
    catch (e: any) {
      // In the browser a refused mic is final; anything else (e.g. a browser that cannot mix the mic's sample rate
      // into an AudioContext) falls back to record-then-transcribe where that path exists. A desktop shell always
      // falls back to its native capture, even when its webview refuses the in-page mic.
      const denied = e && (e.name === 'NotAllowedError' || e.name === 'SecurityError');
      if (mode !== 'host' && (denied || !(window as any).MediaRecorder)) { to.fail(why(e)); return; }
      streamUnavailable = true;
    } finally { busy = false; }
  }
  // Recorder capture: click to record, click again to transcribe. Text is added to the box, never sent.
  try {
    if (!recording.peek()) {
      await startCapture();
      recording.value = true;
    } else {
      recording.value = false; busy = true; transcribing.value = true;
      const text = await stopCapture();
      if (!append(target, text)) target.fail('Voice: no speech detected');
      target.focus();
    }
  } catch (e) {
    recording.value = false;
    console.error(why(e));
    target.fail(why(e)); // a failed recording is never silent
  } finally {
    if (!recording.peek()) { busy = false; transcribing.value = false; }
  }
}
