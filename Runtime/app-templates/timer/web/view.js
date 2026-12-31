import { html, Icon, useEffect, useState, useStored } from 'mux';

const LENGTHS = [5, 15, 25];

function Timer({ host }) {
  const [minutes, setMinutes] = useStored(host, 'minutes', 25);
  const [end, setEnd] = useStored(host, 'end', null);                  // a time, so it survives reloads
  const [left, setLeft] = useStored(host, 'left', 25 * 60);
  const [, tick] = useState(0);
  const now = end ? Math.max(0, Math.round((end - Date.now()) / 1000)) : left;
  useEffect(() => {
    if (!end) return;
    const t = setInterval(() => tick((n) => n + 1), 250);
    return () => clearInterval(t);
  }, [end]);
  useEffect(() => { if (end && now === 0) { setEnd(null); setLeft(minutes * 60); host.toast('Time is up'); } }, [now]);

  const pick = (m) => { setMinutes(m); setLeft(m * 60); setEnd(null); };
  const toggle = () => { if (end) { setLeft(now); setEnd(null); } else setEnd(Date.now() + now * 1000); };
  const share = now / (minutes * 60), r = 70, round = 2 * Math.PI * r;
  return html`<div class="pad scroll" style="display:grid;justify-items:center;align-content:center;gap:14px">
    <svg width="170" height="170" viewBox="0 0 170 170" role="timer" aria-label=${Math.ceil(now / 60) + ' minutes left'}>
      <circle cx="85" cy="85" r=${r} fill="none" stroke="var(--tint)" stroke-width="6"/>
      <circle cx="85" cy="85" r=${r} fill="none" stroke="var(--accent)" stroke-width="6" stroke-linecap="round" transform="rotate(-90 85 85)"
        stroke-dasharray=${round} stroke-dashoffset=${round * (1 - share)} style="transition:stroke-dashoffset .3s linear"/>
      <text x="85" y="97" text-anchor="middle" fill="var(--text)" style="font-size:34px;font-variant-numeric:tabular-nums">${Math.floor(now / 60)}:${String(now % 60).padStart(2, '0')}</text></svg>
    <div class="row"><button class="btn main" onClick=${toggle}><${Icon} name=${end ? 'pause' : 'play'} size=${14}/> ${end ? 'Pause' : 'Start'}</button>
      ${LENGTHS.map((m) => html`<button key=${m} class="chip" aria-pressed=${m === minutes} onClick=${() => pick(m)}>${m} min</button>`)}</div></div>`;
}
export default { component: Timer };
