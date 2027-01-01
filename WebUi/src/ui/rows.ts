// Long lists. What is out of sight is not laid out, so a border that is dragged beside one keeps up with the pointer.
import { html } from 'mux';

const GROUP = 40;
/** The rows of a list. A long list is laid out in groups: the browser looks at every box it may skip in each frame, and
 *  a thousand rows of their own would cost more than they save. `height` is the usual height of a row in pixels. */
export function Rows({ list, height }: { list: any[]; height: number }) {
  if (list.length <= GROUP * 2) return html`${list}`;
  const groups: any[][] = [];
  for (let i = 0; i < list.length; i += GROUP) groups.push(list.slice(i, i + GROUP));
  return html`${groups.map((g, i) => html`<div key=${i} role="presentation" class="rows" style=${`contain-intrinsic-height:auto ${g.length * height}px`}>${g}</div>`)}`;
}
