// Microphone samples for dictation, handed to the page as they arrive. A file, because the page's content policy
// does not load worklets from blob: addresses.
class MuxDictateCapture extends AudioWorkletProcessor {
  process(inputs) { const ch = inputs[0] && inputs[0][0]; if (ch) this.port.postMessage(ch.slice(0)); return true; }
}
registerProcessor('mux-dictate-capture', MuxDictateCapture);
