// The named parts of the page. Each built-in registers under its public name; an extension may claim a name and
// receives the built-in as Stock, so it can wrap it. A claim that throws falls back to the built-in.
import { html, signal, Component } from 'mux';

const stock: Record<string, any> = {};
const claims = signal<Record<string, { comp: any; from: string }>>({});

export function register(name: string, comp: any) {
  stock[name] = comp;
  return (props: any) => html`<${Part} name=${name} props=${props}/>`;
}
export function claim(name: string, comp: any, from = 'extension') { claims.value = { ...claims.value, [name]: { comp, from } }; }
export function release(name: string, from: string) { if (claims.peek()[name]?.from === from) { const { [name]: _, ...rest } = claims.peek(); claims.value = rest; } }
export const partNames = () => Object.keys(stock);

class Guard extends Component<{ fallback: any; children?: any; name: string }, { failed: boolean }> {
  state = { failed: false };
  componentDidCatch(e: any) { console.warn(`part ${this.props.name} failed`, e); this.setState({ failed: true }); }
  render() { return this.state.failed ? this.props.fallback : (this.props.children as any); }
}
/** What fails to draw shows its plain text: one broken reply or row never takes the rest of the page with it. */
export class Safe extends Component<{ raw: string | (() => string); children?: any }, { failed: boolean }> {
  state = { failed: false };
  componentDidCatch(e: any) { console.warn('could not draw this part; showing its text', e); this.setState({ failed: true }); }
  componentDidUpdate(p: { raw: string | (() => string) }) { if (this.state.failed && typeof p.raw === 'string' && p.raw !== this.props.raw) this.setState({ failed: false }); }
  render() {
    if (!this.state.failed) return this.props.children as any;
    const raw = this.props.raw;
    return html`<pre class="raw" data-mux="undrawn">${typeof raw === 'function' ? raw() : raw}</pre>`;
  }
}
export function Part({ name, props }: { name: string; props?: any }) {
  const Stock = stock[name], c = claims.value[name];
  if (!c) return html`<${Stock} ...${props}/>`;
  return html`<${Guard} name=${name} fallback=${html`<${Stock} ...${props}/>`}><${c.comp} ...${props} Stock=${Stock}/><//>`;
}
(window as any).MuxParts = { claim, names: partNames };
