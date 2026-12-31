// Random walks through the layout engine. The terminal UI's engine and this one must reach the same state after each step.
// Only needed after a change of the rules. Node cannot import the .ts file, so use the compiled one:
//   dotnet build MuxSwarm.csproj -t:WebUi
//   node WebUi/test/vectors.mjs <output>/Runtime/web-ui/core/layout.js MuxSwarm.Tests/Fixtures/layout-vectors.json
import { copyFileSync, mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
const copy = join(mkdtempSync(join(tmpdir(), 'layout-')), 'layout.mjs');
copyFileSync(process.argv[2], copy);
const { empty, ops, rects, go, leaves, panelsOf, SIDES: DOCKS } = await import(pathToFileURL(copy));
let seed = 7;
const rnd = (n) => { seed = (seed * 1103515245 + 12345) % 2147483648; return Math.floor(seed / 2147483648 * n); };
const pick = (a) => a[rnd(a.length)];
const PANELS = ['chat', 'jobs/queue', 'vitals/live', 'sessions', 'log', 'file', 'app/view'], DIRS = ['left', 'right', 'up', 'down'], SIDES = ['left', 'right', 'top', 'bottom', 'center'];
const runs = [];
for (let r = 0; r < 30; r++) {
  let s = empty();
  const run = [];
  for (let i = 0; i < 30; i++) {
    const w = s.ws[s.cur], here = [...panelsOf(w), ...DOCKS.flatMap((k) => s.docks[k].tabs)], ls = leaves(w.root);
    let op = pick(['open', 'open', 'open', 'close', 'focus', 'move', 'move', 'float', 'max', 'workspace', 'send', 'arrange', 'dock', 'dock', 'toggleDock', 'dockSize', 'go', 'go', 'go', 'go']), args;
    if (!here.length && !['open', 'workspace', 'dock', 'toggleDock'].includes(op)) op = 'open';
    if (op === 'open') args = [pick(PANELS), pick(['right', 'bottom'])];
    else if (op === 'move') { if (!ls.length) { op = 'open'; args = [pick(PANELS), 'right']; } else args = [pick(here), pick(ls).id, pick(SIDES)]; }
    else if (op === 'workspace') args = [rnd(4)];
    else if (op === 'send') args = [pick(here), rnd(4)];
    else if (op === 'arrange') args = [pick(['dwindle', 'master', 'columns', 'grid'])];
    else if (op === 'dock') args = [pick(PANELS), pick(DOCKS)];
    else if (op === 'toggleDock') args = [pick(DOCKS)];
    else if (op === 'dockSize') args = [pick(DOCKS), rnd(80) / 100];
    else if (op === 'go') args = [pick(['focus', 'move', 'resize']), pick(DIRS)];
    else args = [pick(here)];
    s = op === 'go' ? go(s, rects(s.ws[s.cur].root, { x: 0, y: 0, w: 160, h: 48 }).frames, ...args) : ops[op](s, ...args);
    const all = [...s.ws.flatMap(panelsOf), ...DOCKS.flatMap((k) => s.docks[k].tabs)];
    if (new Set(all).size !== all.length) throw new Error('a panel is in two places');
    run.push({ op, args, state: s });
  }
  runs.push(run);
}
writeFileSync(process.argv[3], JSON.stringify(runs));
console.log(runs.reduce((n, x) => n + x.length, 0), 'steps written');
