// Where the user meets a limit of serve: a button that lifts it, with what that allows. Serve decides whether the
// page may do so (signed in, or reachable from this computer only; for the config files only signed in).
import { html, useState } from 'mux';
import { api } from '../api.js';
import { config, toast } from '../app.js';

const KINDS = {
  editable: { on: 'Turn on editing', off: 'Turn off editing', allows: 'Lets anyone who can open this page create and change files in the sandbox folder.' },
  configExposed: { on: 'Turn on config editing', off: 'Turn off config editing', allows: 'Lets anyone who signs in here read and change Config.json and Swarm.json, keys written in them included, and trust extensions, which runs their code.' },
};

/** Sign-in as this server enforces it: "no-token" is turned on in the settings but asks nobody. */
export const signIn = (): 'on' | 'off' | 'no-token' => { const s = config.value.serve || {}; return s.auth || (s.authRequired ? 'on' : 'off'); };
/** Said where the state of sign-in is shown, while it is turned on without a token. */
export function NoToken() {
  if (signIn() !== 'no-token') return null;
  const open = config.value.serve?.accessFromPage === false;
  return html`<p class="set-hint access${open ? ' bad' : ''}" role=${open ? 'alert' : 'note'} data-access="no-token">${open ? html`<b>Anyone who can reach this server can use it.</b> ` : ''}Sign-in is turned on but not active: no token is set. On the computer that runs Mux,
    set <code>serve.auth.token</code> in Config.json to a secret of your own, then restart serve.</p>`;
}

export function Access({ kind, off, onDone }: { kind: keyof typeof KINDS; off?: boolean; onDone?: () => void }) {
  const [busy, setBusy] = useState(false), [error, setError] = useState('');
  const serve = config.value.serve || {}, k = KINDS[kind], on = !!serve[kind];
  if (on && !off) return null;
  if (!serve.accessFromPage) return html`<p class="set-hint access">This server is reachable from other devices without sign-in, so the page may not change this. ${signIn() === 'no-token' ? 'Give sign-in a token' : 'Turn on sign-in'}${' '}
    (<code>${signIn() === 'no-token' ? 'serve.auth.token' : 'serve.auth'}</code>) or set <code>"serveAddress": "127.0.0.1"</code>, or set <code>"${kind}": true</code> under <code>serve</code> in Config.json on the computer that runs Mux, then restart serve.</p>`;
  if (kind === 'configExposed' && !on && !serve.configFromPage) return html`<p class="set-hint access" data-access=${kind}>This needs sign-in. In Config.json on the computer that runs Mux, set
    <code>serve.auth.enabled</code> to <code>true</code> and <code>serve.auth.token</code> to a secret of your own, restart serve, and sign in here with it. Then this can be turned on from the page.</p>`;
  const set = async (value: boolean) => {
    setBusy(true); setError('');
    try {
      await api('/api/serve-access', { json: { [kind]: value } });
      config.value = await api('/api/config');
      toast(value ? 'Turned on.' : 'Turned off.');
      onDone?.();
    } catch (e: any) { setError(e.message); }
    setBusy(false);
  };
  return html`<div class="access row wrap" data-access=${kind}><button type="button" class=${'btn' + (on ? '' : ' main')} disabled=${busy} onClick=${() => set(!on)}>${on ? k.off : k.on}</button>
    <span class="set-hint">${k.allows}</span>${error && html`<p class="set-hint" role="alert">${error}</p>`}</div>`;
}
