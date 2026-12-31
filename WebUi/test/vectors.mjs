// Writes layout-vectors.json: random walks through the layout engine. Any other implementation of the same rules
// (the terminal UI's) must reach the same state after every step.
//   tsc --strict --target es2022 --module es2022 --outDir OUT WebUi/src/core/layout.ts
//   node WebUi/test/vectors.mjs OUT/layout.js WebUi/test/layout-vectors.json
//
// File: { v, box, gap, panels, runs: [ [ [op, args, stateAfter], ... ], ... ] }, each run starting from empty().
//   op = a name in ops, applied as ops[op](state, ...args), or 'go' = go(state, frames, verb, dir), where frames are
//   rects(state.ws[state.cur].root, box, gap).frames. 'read' = read(state) (a saved layout loaded again).
import { writeFileSync, copyFileSync, mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const [, , built, out] = process.argv;
const dir = mkdtempSync(join(tmpdir(), 'layout-'));
copyFileSync(built, join(dir, 'layout.mjs'));
const { empty, ops, rects, go, read, leaves, panelsOf, SIDES } = await import(pathToFileURL(join(dir, 'layout.mjs')));

let seed = 7;
const rnd = (n) => { seed = (seed * 1103515245 + 12345) % 2147483648; return Math.floor(seed / 2147483648 * n); };
const pick = (a) => a[rnd(a.length)];
const PANELS = ['chat', 'sessions', 'files', 'jobs/queue', 'notes/notes', 'settings', 'source'];
const DIRS = ['left', 'right', 'up', 'down'], TARGETS = ['left', 'right', 'top', 'bottom', 'center'];
const box = { x: 0, y: 0, w: 1200, h: 800 }, gap = 8;
const OPS = ['open', 'open', 'open', 'close', 'focus', 'move', 'move', 'float', 'floatBox', 'max', 'workspace', 'send', 'swap',
  'arrange', 'go', 'go', 'go', 'go', 'dock', 'dock', 'dockToggle', 'dockSize', 'apply', 'read'];
const runs = [];
for (let r = 0; r < 80; r++) {
  let s = empty();
  const run = [];
  for (let i = 0; i < 40; i++) {
    const w = s.ws[s.cur], here = panelsOf(w), ls = leaves(w.root);
    let op = pick(OPS), args = [];
    if (!here.length && !['open', 'workspace', 'dock', 'dockToggle', 'dockSize', 'apply', 'read'].includes(op)) op = 'open';
    if (op === 'open') args = [pick(PANELS), pick(['right', 'bottom'])];
    else if (op === 'move') { if (!ls.length) { op = 'open'; args = [pick(PANELS), 'right']; } else args = [pick(here), pick(ls).id, pick(TARGETS)]; }
    else if (op === 'swap') { if (!ls.length) { op = 'open'; args = [pick(PANELS), 'right']; } else args = [pick(ls).id, pick(ls).id]; }
    else if (op === 'workspace') args = [rnd(4)];
    else if (op === 'send') args = [pick(here), rnd(4)];
    else if (op === 'arrange') args = [pick(['dwindle', 'master', 'columns', 'grid'])];
    else if (op === 'go') args = [pick(['focus', 'move', 'resize']), pick(DIRS)];
    else if (op === 'floatBox') args = [pick(here), { x: rnd(100) / 100, y: rnd(100) / 100, w: rnd(130) / 100, h: rnd(130) / 100 }];
    else if (op === 'dock') args = [pick(PANELS), pick(SIDES)];
    else if (op === 'dockToggle') args = rnd(2) ? [pick(SIDES)] : [pick(SIDES), !!rnd(2)];
    else if (op === 'dockSize') args = [pick(SIDES), rnd(100) / 100];
    else if (op === 'apply') args = [{ root: { split: 'row', sizes: [0.6, 0.4], kids: [{ id: 'a', tabs: [pick(PANELS.slice(0, 3))], active: null }, { id: 'b', tabs: [pick(PANELS.slice(3))], active: null }] }, floats: [] }];
    else if (op !== 'read') args = [pick(here)];
    s = op === 'go' ? go(s, rects(s.ws[s.cur].root, box, gap).frames, args[0], args[1]) : op === 'read' ? read(s) : ops[op](s, ...args);
    run.push([op, args, s]);
  }
  runs.push(run);
}
writeFileSync(out, JSON.stringify({ v: 2, box, gap, panels: PANELS, runs }) + '\n');
console.log(`${runs.length} runs, ${runs.length * 40} steps`);
