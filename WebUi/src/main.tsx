import { h, render } from 'mux';
import { connect, connection, rejected, signIn } from './connection.js';

const LABELS = { connecting: 'connecting', connected: 'connected', offline: 'disconnected', signin: 'sign in' };

function SignIn() {
  const submit = (e: Event) => {
    e.preventDefault();
    const value = ((e.target as HTMLFormElement).elements.namedItem('token') as HTMLInputElement).value.trim();
    if (value) signIn(value);
  };
  return (
    <form onSubmit={submit}>
      <p>This server requires an access token.</p>
      <input name="token" type="password" aria-label="Access token" placeholder="Access token" autocomplete="off" />
      <button type="submit">Connect</button>
      {rejected.value && <p class="error" role="alert">That token was not accepted.</p>}
    </form>
  );
}

function Shell() {
  const state = connection.value;
  return (
    <div class="shell">
      <header>
        <h1>Mux-Swarm</h1>
        <span class="status" role="status" data-mux="connection" data-state={state}>{LABELS[state]}</span>
      </header>
      <main>
        <section class="panel" data-mux="panel">
          {state === 'signin' ? <SignIn /> : (
            <p>This is the new web UI. It has no features yet; <a href="/">use the current one</a>.</p>
          )}
        </section>
      </main>
    </div>
  );
}

render(<Shell />, document.getElementById('app')!);
void connect();
