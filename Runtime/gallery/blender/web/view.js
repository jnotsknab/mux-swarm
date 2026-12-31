import { html, useState, useEffect, useEvent, Icon } from 'mux';

const SLIDERS = [['Camera', [['orbit', 'Orbit', 1], ['height', 'Height', 1], ['distance', 'Distance', .1], ['lens', 'Lens mm', 1]]],
  ['Light', [['sun', 'Sun strength', .1], ['sun_angle', 'Sun direction', 1]]],
  ['Material', [['metallic', 'Metallic', .05], ['roughness', 'Roughness', .05]]],
  ['Picture', [['samples', 'Samples', 4], ['size', 'Width px', 80]]]];

// The process names files in its data folder as path?v=version.
const file = (host, u) => { const i = u.lastIndexOf('?'); return host.dataUrl(u.slice(0, i)) + u.slice(i); };

function View({ host }) {
  const [s, set] = useState(null), [drag, setDrag] = useState({});
  const call = (m, p) => host.call(m, p).then((r) => { set(r); setDrag({}); }, (e) => host.toast(e.message));
  useEffect(() => { call('state'); }, []);
  useEvent(host, 'ext:blender/changed', (e) => set(e.data));
  if (!s) return html`<div class="pad muted">Starting…</div>`;
  const sc = { ...s.scene, ...drag }, off = !s.program.found;
  return html`<div class="pad scroll blender">
    ${off && html`<div class="bl-off" role="alert"><b>Blender is not installed.</b><small>${s.program.how}. Install it, or set MUX_BRIDGE_BLENDER to its program file.</small></div>`}
    ${off && s.image && html`<small>The picture below is from an earlier render.</small>`}
    <div class="bl-stage">
      ${s.image ? html`<img src=${file(host, s.image)} alt="Last render"/>` : html`<div class="bl-empty muted">No picture yet. Press Render.</div>`}
      ${s.running && html`<div class="bl-bar" role="progressbar" aria-valuenow=${Math.round(s.progress * 100)}><i style=${`width:${s.progress * 100}%`}></i><span>${s.step}${s.by === 'the agent' ? ' · asked by the agent' : ''}</span></div>`}
    </div>
    <div class="row wrap">
      ${s.running ? html`<button class="btn" disabled=${s.step === 'stopping'} onClick=${() => call('stop')}><${Icon} name="stop"/> Stop</button>`
        : html`<button class="btn main" disabled=${off} onClick=${() => call('render')}>Render</button>`}
      <select class="field bl-object" aria-label="Object" value=${sc.object} onChange=${(e) => call('set', { object: e.target.value })}>${s.objects.map((o) => html`<option key=${o}>${o}</option>`)}</select>
      <label class="row">Colour <input type="color" value=${sc.color} onChange=${(e) => call('set', { color: e.target.value })}/></label>
      ${s.seconds && !s.running && html`<span class="muted">last render took ${s.seconds} s</span>`}
    </div>
    ${s.error && html`<pre class="bl-err">${s.error}</pre>`}
    <div class="bl-grid">${SLIDERS.map(([t, list]) => html`<fieldset key=${t}><legend>${t}</legend>${list.map(([k, label, step]) => html`<label key=${k}>
      <span>${label}</span><input type="range" min=${s.limits[k][0]} max=${s.limits[k][1]} step=${step} value=${sc[k]}
        onInput=${(e) => setDrag({ ...drag, [k]: +e.target.value })} onChange=${(e) => call('set', { [k]: +e.target.value })}/><output>${sc[k]}</output></label>`)}</fieldset>`)}</div>
    <details class="bl-term"><summary>Terminal</summary><pre class="scroll">${s.program.path ? `${s.program.path}\n(found in ${s.program.how})\n\n` : ''}${s.log.join('\n') || 'Nothing yet.'}</pre></details>
  </div>`;
}
export default { component: View };
