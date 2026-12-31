// Theme, light or dark, and motion. Motion is "full" unless the user chooses otherwise in the app.
import { html, signal, effect } from 'mux';
import { stored } from '../app.js';

export const scheme = stored('scheme', 'system'), theme = stored('theme', 'gazette'), motion = stored('motion', 'full');
export const themes = signal<[string, string][]>([['gazette', 'Gazette'], ['bench', 'Bench']]);
const dark = matchMedia('(prefers-color-scheme: dark)'), less = matchMedia('(prefers-reduced-motion: reduce)'), sys = signal(0);
dark.onchange = less.onchange = () => { sys.value++; };
export function applyLook() {
  effect(() => {
    sys.value;
    const root = document.documentElement;
    root.dataset.scheme = scheme.value === 'system' ? (dark.matches ? 'dark' : 'light') : scheme.value;
    root.dataset.theme = theme.value;
    root.dataset.motion = motion.value === 'system' ? (less.matches ? 'less' : 'full') : motion.value;
  });
}
const Choice = ({ label, s, options }: any) => html`<fieldset class="seg"><legend>${label}</legend>${options.map(([v, t]: any) => html`<button key=${v} type="button" aria-pressed=${s.value === v} onClick=${() => { s.value = v; }}>${t}</button>`)}</fieldset>`;
export const LookSettings = () => html`<${Choice} label="Theme" s=${theme} options=${themes.value}/>
  <${Choice} label="Light or dark" s=${scheme} options=${[['system', 'System'], ['light', 'Light'], ['dark', 'Dark']]}/>
  <${Choice} label="Motion" s=${motion} options=${[['full', 'Full'], ['less', 'Reduced'], ['system', 'Follow system']]}/>`;
