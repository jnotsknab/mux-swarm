import { html, useState, useStored, useEffect, useRef, useEvent, Icon } from 'mux';
import { createScene, HOME } from './scene.js';

const bytes = (text) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));
const rgb = (css) => {                                 // any CSS colour, including the theme's, to 0..1 numbers
  const c = document.createElement('canvas'); c.width = c.height = 1;
  const x = c.getContext('2d'); x.fillStyle = css; x.fillRect(0, 0, 1, 1);
  return [...x.getImageData(0, 0, 1, 1).data].slice(0, 3).map((v) => v / 255);
};
/** The border token is see-through; WebGL draws it solid, so mix it over the panel colour here. */
const gridColour = (css) => { const t = rgb(css.getPropertyValue('--text')), c = rgb(css.getPropertyValue('--card')); return c.map((v, i) => v + (t[i] - v) * 0.2); };
const mm = (v) => `${+v.toFixed(2)}`;

function Stage({ host, state, onError }) {
  const data = useRef();
  data.current = state;
  const canvas = useRef(), scene = useRef(), want = useRef(0), busy = useRef(false), shown = useRef(0);
  const [ready, setReady] = useState(false);
  useEffect(() => {
    const s = createScene(canvas.current, (cam) => host.state.set('camera', cam));
    if (!s) { onError('This browser has no WebGL2, so there is no 3D view. Sliders and export still work.'); return; }
    scene.current = s;
    const paint = () => { const css = getComputedStyle(canvas.current); s.setColors({ model: rgb(css.getPropertyValue('--accent')).map((c, i, a) => (Math.max(...a) > 0.75 ? c * 0.78 : c * 0.72 + 0.28)), grid: gridColour(css) }); };
    paint();
    s.setCamera(host.state.get('camera', HOME));
    const look = new MutationObserver(paint);
    look.observe(document.documentElement, { attributes: true, attributeFilter: ['data-scheme', 'data-theme'] });
    setReady(true);
    return () => { look.disconnect(); s.dispose(); };
  }, []);
  // One mesh request at a time; while a slider moves, only the newest one matters.
  const fetchMesh = async () => {
    if (busy.current) return;
    busy.current = true;
    try {
      while (shown.current !== want.current) {
        const m = await host.call('mesh');
        scene.current.setMesh(new Float32Array(bytes(m.vertices).buffer), new Uint32Array(bytes(m.triangles).buffer), data.current.info.size);
        shown.current = want.current = m.rev;
        canvas.current.dataset.rev = m.rev;
      }
    } catch (e) { onError(e.message); }
    busy.current = false;
  };
  useEffect(() => { if (ready && data.current) { want.current = data.current.rev; fetchMesh(); } }, [ready, data.current?.rev]);
  return html`<div class="ms-stage">
    <div class="ms-view"><canvas ref=${canvas} tabindex="0" data-autofocus aria-label="3D view of the model. Drag to orbit, Shift and drag to pan, wheel to zoom. Arrow keys, plus, minus and 0 work too."></canvas></div>
    <div class="ms-under">${data.current && html`<output class="ms-size" aria-live="polite">${data.current.info.size.map(mm).join(' × ')} mm<small>${data.current.info.cm3} cm³ of material</small></output>`}
      <button class="btn quiet" onClick=${() => scene.current?.setCamera(HOME)}>Reset view</button></div>
  </div>`;
}

function Control({ name, spec, value, flash, onSet, onReset }) {
  const [label, unit, min, max, step, initial] = spec, [text, setText] = useState(null);
  const commit = () => { if (text !== null && text.trim() !== '' && Number.isFinite(+text)) onSet(name, +text); setText(null); };
  return html`<div class=${'ms-row' + (flash ? ' flash' : '')} data-param=${name}>
    <label for=${'ms-' + name}>${label}${unit && html` <small>${unit}</small>`}</label>
    <input class="field ms-num" type="number" aria-label=${label + ' value'} min=${min} max=${max} step=${step} value=${text ?? value}
      onInput=${(e) => setText(e.target.value)} onBlur=${commit} onKeyDown=${(e) => e.key === 'Enter' && commit()}/>
    <button class="ib" title=${`Reset ${label} to ${initial}`} aria-label=${'Reset ' + label} disabled=${value === initial} onClick=${() => onReset(name)}><${Icon} name="refresh" size=${13}/></button>
    <input id=${'ms-' + name} type="range" min=${min} max=${max} step=${step} value=${value} onInput=${(e) => onSet(name, +e.target.value)}/>
  </div>`;
}

function Source({ host }) {
  const FILES = ['geometry.py', 'main.py', 'web/view.js', 'web/scene.js', 'extension.json'];
  const [file, setFile] = useStored(host, 'file', FILES[0]), [text, setText] = useState('');
  useEffect(() => { let live = true; host.api(`/api/ext/${host.name}/file?path=${encodeURIComponent(file)}`).then((t) => live && setText(typeof t === 'string' ? t : JSON.stringify(t, null, 2)), (e) => live && setText(e.message)); return () => { live = false; }; }, [file]);
  return html`<div class="ms-source"><div class="row wrap">${FILES.map((f) => html`<button key=${f} class="chip" aria-pressed=${f === file} onClick=${() => setFile(f)}>${f}</button>`)}</div><pre tabindex="0">${text}</pre></div>`;
}

function Studio({ host }) {
  const [, redraw] = useState(0), [tab, setTab] = useStored(host, 'tab', 'model');
  const [error, setError] = useState(''), [flash, setFlash] = useState([]);
  const data = useRef(null), pending = useRef(null), sending = useRef(false), schema = useRef({});
  const take = (s) => {
    if (s.schema) schema.current = s.schema;
    else if (data.current && s.rev < data.current.rev) return;
    data.current = s; redraw((n) => n + 1);
  };
  const load = () => host.call('state').then(take, (e) => setError(e.message));
  useEffect(() => { load(); }, []);
  useEvent(host, 'replay_end', load);                  // the page reconnected: we may have missed changes
  useEvent(host, 'ext:model-studio/changed', (e) => {
    take(e.data);
    if (e.data.by === 'agent') { setFlash(e.data.changed); setTimeout(() => setFlash([]), 1600); }
  });
  const push = async () => {
    if (sending.current) return;
    sending.current = true;
    while (pending.current) {
      const next = pending.current; pending.current = null;
      try { take(await host.call('set', next)); setError(''); } catch (e) { setError(e.message); }
    }
    sending.current = false;
  };
  const set = (name, value) => {
    pending.current = { ...pending.current, [name]: value };
    data.current = { ...data.current, params: { ...data.current.params, [name]: value } };    // the slider follows the hand
    redraw((n) => n + 1);
    push();
  };
  const reset = (name) => host.call('reset', name ? { keys: [name] } : {}).then(take, (e) => setError(e.message));
  const save = async () => {
    try {
      const f = await host.call('stl'), url = URL.createObjectURL(new Blob([bytes(f.data)], { type: 'model/stl' }));
      const a = Object.assign(document.createElement('a'), { href: url, download: f.name });
      a.click(); setTimeout(() => URL.revokeObjectURL(url), 1000);
      host.toast(`Saved ${f.name}`);
    } catch (e) { setError(e.message); }
  };
  const s = data.current;
  return html`<div class="ms">
    <div class="ms-bar">
      <div class="seg small" role="group" aria-label="View">${[['model', 'Model'], ['source', 'Source']].map(([v, t]) => html`<button key=${v} aria-pressed=${tab === v} onClick=${() => setTab(v)}>${t}</button>`)}</div>
      <span class="grow"></span>
      <button class="btn quiet" onClick=${() => host.compose('Make it 4 by 4 cm')}>Ask the agent</button>
      <button class="btn main" disabled=${!s} onClick=${save}>Export STL</button>
    </div>
    ${error && html`<p class="ms-error" role="alert">${error}</p>`}
    <div class="ms-body" hidden=${tab !== 'model'}>
      <${Stage} host=${host} state=${s} onError=${setError}/>
      <div class="ms-controls">
        ${s && Object.entries(schema.current).map(([k, spec]) => html`<${Control} key=${k} name=${k} spec=${spec} value=${s.params[k]} flash=${flash.includes(k)} onSet=${set} onReset=${reset}/>`)}
        <button class="btn ms-all" onClick=${() => reset()}>Reset all</button>
      </div>
    </div>
    ${tab === 'source' && html`<${Source} host=${host}/>`}
  </div>`;
}
export default { component: Studio };
