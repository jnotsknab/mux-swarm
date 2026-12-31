// The layouts a new slide can start from. The same names and positions as deck.py, which the agent uses.
import { uid } from './sync.js';

export const LAYOUTS = [['title', 'Title'], ['section', 'Section'], ['bullets', 'Points'], ['compare', 'Compare'], ['number', 'One number'], ['quote', 'Quote'], ['image', 'Picture'], ['blank', 'Blank']];

const T = (x, y, w, h, text, size, more) => ({ id: uid(), type: 'text', x, y, w, h, text, size, ...more });
const R = (x, y, w, h, more) => ({ id: uid(), type: 'rect', x, y, w, h, ...more });
const head = (text) => T(80, 88, 1120, 84, text, 52, { font: 'head' });

export function newPage(name) {
  const els = {
    title: () => [T(80, 180, 960, 240, 'Title of the talk', 84, { font: 'head', valign: 'bottom' }), T(80, 450, 800, 110, 'Who, where, when', 30, { color: 'muted' })],
    section: () => [T(80, 220, 1000, 200, 'Next part', 72, { font: 'head', valign: 'bottom' }), R(80, 452, 160, 6, { fill: 'accent' }), T(80, 480, 800, 90, 'What it covers', 26, { color: 'muted' })],
    bullets: () => [head('Heading'), T(80, 220, 1040, 420, 'First point\nSecond point\nThird point', 32, { bullets: true })],
    compare: () => [head('Heading'), ...[0, 1, 2].flatMap((i) => {
      const x = 80 + i * 384, group = uid('g');
      return [R(x, 208, 352, 432, { fill: 'surface', group }), R(x, 208, 352, 6, { fill: i % 2 ? 'accent2' : 'accent', group }),
        T(x + 24, 240, 304, 90, `Option ${i + 1}`, 32, { font: 'head', group }), T(x + 24, 344, 304, 272, 'What it costs\nWhat it gives', 23, { bullets: true, group })];
    })],
    number: () => [head('What the number is about'), T(80, 210, 1120, 260, '42%', 210, { font: 'head', color: 'accent' }), T(80, 500, 900, 120, 'what the number means', 30, { color: 'muted' })],
    quote: () => [T(140, 150, 1000, 330, '“A sentence worth a whole slide.”', 52, { font: 'head', italic: true, valign: 'bottom' }), R(140, 510, 80, 4, { fill: 'accent' }), T(140, 534, 800, 60, 'Who said it', 24, { color: 'muted' })],
    image: () => [R(680, 0, 600, 720, { fill: 'surface' }), T(80, 180, 540, 200, 'Heading', 56, { font: 'head', valign: 'bottom' }), T(80, 410, 520, 220, 'Drop a picture on the right.', 26, { color: 'muted' })],
    blank: () => [],
  }[name]();
  return { id: uid('p'), notes: '', els };
}
