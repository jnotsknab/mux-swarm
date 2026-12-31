// Cuts a microphone stream into phrases and packs each one as a WAV file for transcription.
export const DICT_RATE = 16000;

/** Splits a stream of mono samples at pauses. 20 ms windows; speech starts after startMs above the threshold
 *  (max(minRms, 3x the adaptive noise floor)) and ends after endMs below it; preMs of audio before the start is kept. */
export function makePhraseSegmenter(rate: number, onPhrase: (samples: Float32Array) => void, opt?: Record<string, number>) {
  // minRms is low on purpose: native desktop capture has no automatic gain, and normal speech into a desk mic can
  // sit near 0.002-0.005 RMS; the adaptive floor (3x the room noise) keeps background hiss out.
  const o = Object.assign({ startMs: 100, endMs: 700, maxMs: 15000, preMs: 300, minRms: 0.0015, settleMs: 300 }, opt || {});
  const win = Math.max(1, Math.round(rate * 0.02)), preMax = Math.round((rate * o.preMs) / 1000);
  let floor = 0.0005, inSpeech = false, loudMs = 0, quietMs = 0, speechMs = 0, elapsed = 0;
  let acc = new Float32Array(win), accN = 0, pre: Float32Array[] = [], preN = 0, cur: Float32Array[] = [];
  function emit() {
    let n = 0; for (const a of cur) n += a.length;
    const out = new Float32Array(n); let k = 0;
    for (const a of cur) { out.set(a, k); k += a.length; }
    cur = []; inSpeech = false; loudMs = quietMs = speechMs = 0;
    if (n) onPhrase(out);
  }
  function windowDone(w: Float32Array) {
    if ((elapsed += 20) <= o.settleMs) return; // the mic's start-up click is not speech
    let s = 0; for (let i = 0; i < w.length; i++) s += w[i] * w[i];
    const rms = Math.sqrt(s / w.length), loud = rms > Math.max(o.minRms, floor * 3);
    if (!inSpeech) {
      pre.push(w); preN += w.length;
      while (pre.length > 1 && preN - pre[0].length >= preMax) preN -= pre.shift()!.length;
      if (loud) {
        loudMs += 20;
        if (loudMs >= o.startMs) { inSpeech = true; cur = pre; pre = []; preN = 0; quietMs = 0; speechMs = loudMs; }
      } else { loudMs = 0; floor = floor * 0.95 + rms * 0.05; }
      return;
    }
    cur.push(w); speechMs += 20;
    if (loud) quietMs = 0; else if ((quietMs += 20) >= o.endMs) { emit(); return; }
    if (speechMs >= o.maxMs) emit();
  }
  return {
    push(frame: Float32Array) {
      for (let i = 0; i < frame.length; i++) {
        acc[accN++] = frame[i];
        if (accN === win) { windowDone(acc); acc = new Float32Array(win); accN = 0; }
      }
    },
    flush() { if (inSpeech) emit(); },
  };
}

/** Mono float samples at `rate` to 16 kHz 16-bit PCM WAV (box-filter downsampling). Quiet phrases (native desktop
 *  capture has no automatic gain) are raised to a normal level, up to 20x, so the transcriber does not drop them. */
export function phraseWav(samples: Float32Array, rate: number): Blob {
  let peak = 0; for (let i = 0; i < samples.length; i++) { const a = Math.abs(samples[i]); if (a > peak) peak = a; }
  const gain = peak > 0 ? Math.min(20, Math.max(1, 0.5 / peak)) : 1;
  const step = rate / DICT_RATE, n = Math.floor(samples.length / step);
  const buf = new ArrayBuffer(44 + n * 2), v = new DataView(buf);
  const tag = (o: number, s: string) => { for (let i = 0; i < s.length; i++) v.setUint8(o + i, s.charCodeAt(i)); };
  tag(0, 'RIFF'); v.setUint32(4, 36 + n * 2, true); tag(8, 'WAVE'); tag(12, 'fmt '); v.setUint32(16, 16, true);
  v.setUint16(20, 1, true); v.setUint16(22, 1, true); v.setUint32(24, DICT_RATE, true); v.setUint32(28, DICT_RATE * 2, true);
  v.setUint16(32, 2, true); v.setUint16(34, 16, true); tag(36, 'data'); v.setUint32(40, n * 2, true);
  for (let i = 0; i < n; i++) {
    const a = Math.floor(i * step), e = Math.max(a + 1, Math.floor((i + 1) * step));
    let s = 0, c = 0; for (let j = a; j < e && j < samples.length; j++) { s += samples[j]; c++; }
    s = Math.max(-1, Math.min(1, c ? (s / c) * gain : 0));
    v.setInt16(44 + i * 2, s < 0 ? s * 0x8000 : s * 0x7fff, true);
  }
  return new Blob([buf], { type: 'audio/wav' });
}

/** 16-bit PCM WAV bytes (the desktop shell's 16 kHz captures) to mono float samples and their rate. */
export function wavSamples(data: any): { samples: Float32Array; rate: number } {
  let buf = data;
  if (ArrayBuffer.isView(buf)) buf = buf.buffer.slice(buf.byteOffset, buf.byteOffset + buf.byteLength);
  else if (Array.isArray(buf)) buf = new Uint8Array(buf).buffer;
  const none = { samples: new Float32Array(0), rate: DICT_RATE };
  if (!(buf instanceof ArrayBuffer)) return none;
  const v = new DataView(buf);
  if (buf.byteLength < 44 || v.getUint32(0, false) !== 0x52494646) return none;
  const rate = v.getUint32(24, true), ch = v.getUint16(22, true) || 1;
  const n = Math.floor((buf.byteLength - 44) / 2 / ch), out = new Float32Array(n);
  for (let i = 0; i < n; i++) out[i] = v.getInt16(44 + i * 2 * ch, true) / 32768;
  return { samples: out, rate };
}
