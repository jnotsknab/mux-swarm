// Live voice over /api/speech/live: microphone audio goes up as 24 kHz mono PCM16 (binary frames), the engine runs
// the realtime session and the agent handoff, and the spoken reply comes back the same way and is played without gaps.
// Text frames: {type:"status",state}, {type:"transcript",text}, {type:"clear"} (the user interrupted),
// {type:"duck",on} (turn the reply down while the user may be interrupting), {type:"error",message}.
import { signal } from 'mux';
import { token } from '../connection.js';
import { pref } from '../prefs.js';
import { micConstraints } from './dictate.js';

const LIVE_RATE = 24000;
/** '' while off, else connecting, listening, hearing, speaking or working. */
export const liveState = signal(''), liveNote = signal('');
export const canLive = () => !!(isSecureContext && !!navigator.mediaDevices?.getUserMedia && (window as any).AudioContext
  && (window as any).AudioWorkletNode && (window as any).WebSocket);

let live: any = null;

export function toggleLive(fail: (message: string) => void): void {
  if (live) stopLive();
  else void startLive(fail);
}

async function startLive(fail: (message: string) => void) {
  const st: any = { ws: null, ctx: null, gain: null, stream: null, node: null, src: null, playAt: 0, sources: [] };
  live = st;
  liveState.value = 'connecting'; liveNote.value = '';
  // Stopped while waiting (e.g. clicked again during the mic prompt): release what this start acquired and leave,
  // so no mic or socket outlives the button.
  const abandoned = () => { if (live === st) return false; release(st); return true; };
  try {
    st.stream = await navigator.mediaDevices.getUserMedia({ audio: micConstraints() });
    if (abandoned()) return;
    st.ctx = new AudioContext({ sampleRate: LIVE_RATE });
    const speaker = pref<string>('voiceSpeaker');
    if (speaker && st.ctx.setSinkId) await st.ctx.setSinkId(speaker).catch(() => fail('Live: the chosen speaker is not available; using the default.'));
    st.gain = st.ctx.createGain(); st.gain.connect(st.ctx.destination);
    await st.ctx.audioWorklet.addModule(new URL('../worklets/live-capture.js', import.meta.url));
    if (abandoned()) return;
    st.src = st.ctx.createMediaStreamSource(st.stream);
    st.node = new AudioWorkletNode(st.ctx, 'mux-live-capture');
    st.src.connect(st.node);
    // Tell the engine whether the browser really cancels echo on this mic: without it the engine mutes the mic
    // while Mux speaks, so speakers cannot make Mux interrupt itself.
    const tr = st.stream.getAudioTracks()[0];
    const aec = !!tr?.getSettings?.().echoCancellation;
    const url = new URL(`/api/speech/live?aec=${aec ? 1 : 0}`, location.href);
    url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
    if (token()) url.searchParams.set('token', token());
    st.ws = new WebSocket(url);
    st.ws.binaryType = 'arraybuffer';
    st.node.port.onmessage = (e: any) => { if (st.ws?.readyState === 1) st.ws.send(e.data); };
    st.ws.onmessage = (e: any) => {
      if (typeof e.data !== 'string') { play(st, e.data); return; }
      let m: any; try { m = JSON.parse(e.data); } catch { return; }
      if (live !== st) return;
      if (m.type === 'status') liveState.value = m.state;
      else if (m.type === 'transcript') liveNote.value = String(m.text || '');
      else if (m.type === 'clear') clear(st);
      else if (m.type === 'duck' && st.gain) st.gain.gain.setTargetAtTime(m.on ? 0.25 : 1, st.ctx.currentTime, 0.02);
      else if (m.type === 'error') { fail('Live: ' + (m.message || 'failed')); stopLive(); }
    };
    st.ws.onclose = (e: any) => {
      if (live !== st) return;
      if (e.code === 1006 || e.code === 1008) fail('Live: connection refused (another Live session open, or not authorized)');
      stopLive();
    };
  } catch (e: any) {
    if (abandoned()) return;
    fail('Live: ' + (e && e.message ? e.message : e));
    stopLive();
  }
}
function play(st: any, data: ArrayBuffer) {
  if (!st.ctx || !data || data.byteLength < 2) return;
  const pcm = new Int16Array(data, 0, data.byteLength >> 1);
  const buf = st.ctx.createBuffer(1, pcm.length, LIVE_RATE);
  const ch = buf.getChannelData(0);
  for (let i = 0; i < pcm.length; i++) ch[i] = pcm[i] / 32768;
  const s = st.ctx.createBufferSource();
  s.buffer = buf; s.connect(st.gain || st.ctx.destination);
  st.playAt = Math.max(st.playAt, st.ctx.currentTime + 0.03);
  s.start(st.playAt);
  st.playAt += buf.duration;
  st.sources.push(s);
  s.onended = () => { const i = st.sources.indexOf(s); if (i >= 0) st.sources.splice(i, 1); };
}
/** The user interrupted: drop everything queued. */
function clear(st: any) {
  for (const s of st.sources.splice(0)) { try { s.stop(); } catch { /* ended */ } }
  st.playAt = 0;
  if (st.gain && st.ctx) st.gain.gain.setValueAtTime(1, st.ctx.currentTime);
}
export function stopLive(): void {
  const st = live; live = null;
  liveState.value = ''; liveNote.value = '';
  if (st) release(st);
}
function release(st: any) {
  try { st.ws?.close(); } catch { /* closed */ }
  try { clear(st); } catch { /* closed */ }
  try { st.node?.disconnect(); st.src?.disconnect(); } catch { /* closed */ }
  try { st.stream?.getTracks().forEach((t: any) => t.stop()); } catch { /* closed */ }
  try { st.ctx?.close(); } catch { /* closed */ }
}
