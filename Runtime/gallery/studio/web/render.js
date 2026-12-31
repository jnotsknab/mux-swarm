// One renderer for everything: the canvas, the thumbnails, presenting, and (inlined into a headless browser) PNG and PDF.
import { THEMES } from './themes.js';

export const W = 1280, H = 720;
export const FONT = { serif: 'Newsreader, Georgia, serif', sans: '"IBM Plex Sans", "Segoe UI", sans-serif', mono: '"JetBrains Mono", Consolas, monospace' };
export const esc = (s) => String(s).replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);
export const themeOf = (doc) => THEMES[doc.theme] || THEMES.ledger;
export const paint = (t, c, d) => (c === 'none' ? 'none' : t[c] || (/^#[0-9a-f]{3,8}$/i.test(c || '') ? c : d ? t[d] : 'none'));
export const family = (t, el) => FONT[el.font === 'mono' ? 'mono' : el.font === 'body' ? t.body : el.font === 'head' ? t.head : t.body];

let ctx;
const cache = new Map();
/** Widths measured before the fonts arrived are wrong. */
export const forgetWidths = () => cache.clear();
export function wrap(text, font, width) {
  const key = font + '|' + width + '|' + text;
  if (cache.has(key)) return cache.get(key);
  ctx ||= document.createElement('canvas').getContext('2d');
  ctx.font = font;
  const out = [];
  for (const para of String(text).split('\n')) {
    let line = '', first = true;
    for (let word of para.split(' ')) {
      const next = line ? line + ' ' + word : word;
      if (ctx.measureText(next).width <= width) { line = next; continue; }
      if (line) { out.push([line, first]); first = false; }
      while (ctx.measureText(word).width > width && word.length > 1) {          // one very long word
        let n = word.length - 1;
        while (n > 1 && ctx.measureText(word.slice(0, n)).width > width) n--;
        out.push([word.slice(0, n), first]); first = false; word = word.slice(n);
      }
      line = word;
    }
    out.push([line, first]);
  }
  if (cache.size > 4000) cache.clear();
  cache.set(key, out);
  return out;
}

function textSVG(t, el) {
  const size = el.size || 28, weight = el.bold ? 700 : 400, fam = family(t, el), pad = el.bullets ? size * 1.1 : 0, lh = size * (size > 40 ? 1.12 : 1.38);
  const lines = wrap(el.text || '', `${el.italic ? 'italic ' : ''}${weight} ${size}px ${fam}`, Math.max(10, el.w - pad));
  const total = lines.length * lh, top = el.valign === 'bottom' ? el.h - total : el.valign === 'middle' ? (el.h - total) / 2 : 0;
  const x = el.align === 'center' ? (el.w + pad) / 2 : el.align === 'right' ? el.w : pad;
  const anchor = el.align === 'center' ? 'middle' : el.align === 'right' ? 'end' : 'start';
  let out = '';
  lines.forEach(([s, first], i) => {
    const y = top + i * lh + lh / 2 + size * 0.33;
    if (el.bullets && first && s) out += `<rect x="${size * 0.15}" y="${y - size * 0.46}" width="${size * 0.3}" height="${size * 0.3}" fill="${t.accent}"/>`;
    out += `<text x="${x}" y="${y}" text-anchor="${anchor}" xml:space="preserve">${esc(s)}</text>`;
  });
  return `<g font-family="${esc(fam)}" font-size="${size}" font-weight="${weight}" font-style="${el.italic ? 'italic' : 'normal'}" fill="${paint(t, el.color, 'ink')}" style="font-kerning:normal">${out}</g>`;
}

/** The inside of one element's <g>, in its own coordinates (0,0 is its top left). */
export function elInner(doc, el, urls, hit) {
  const t = themeOf(doc), { w, h } = el, sw = el.strokeW || 0;
  const stroke = sw ? `stroke="${paint(t, el.stroke, 'accent')}" stroke-width="${sw}"` : '';
  let out = '';
  if (el.type === 'rect') out = `<rect width="${w}" height="${h}" rx="${el.radius || 0}" fill="${paint(t, el.fill, 'surface')}" ${stroke}/>`;
  else if (el.type === 'ellipse') out = `<ellipse cx="${w / 2}" cy="${h / 2}" rx="${w / 2}" ry="${h / 2}" fill="${paint(t, el.fill, 'surface')}" ${stroke}/>`;
  else if (el.type === 'line') {
    const c = paint(t, el.color, 'ink'), n = el.strokeW || 3;
    out = `<line x1="0" y1="${h / 2}" x2="${el.arrow ? w - n * 3 : w}" y2="${h / 2}" stroke="${c}" stroke-width="${n}"/>`;
    if (el.arrow) out += `<path d="M${w} ${h / 2}l${-n * 4} ${-n * 2.2}v${n * 4.4}z" fill="${c}"/>`;
  } else if (el.type === 'image') {
    const url = urls?.[el.src];
    out = url ? `<image href="${esc(url)}" width="${w}" height="${h}" preserveAspectRatio="xMidYMid ${el.fit === 'contain' ? 'meet' : 'slice'}"/>`
      : `<rect width="${w}" height="${h}" fill="${t.surface}"/><text x="${w / 2}" y="${h / 2}" text-anchor="middle" font-size="22" fill="${t.muted}" font-family="${esc(FONT.sans)}">image</text>`;
  } else if (el.type === 'text') out = textSVG(t, el);
  if (hit) out += el.type === 'line' ? `<line x1="0" y1="${h / 2}" x2="${w}" y2="${h / 2}" stroke="transparent" stroke-width="22"/>` : `<rect width="${w}" height="${h}" fill="transparent"/>`;
  return out;
}
export const place = (el) => `translate(${el.x} ${el.y})${el.rot ? ` rotate(${el.rot} ${el.w / 2} ${el.h / 2})` : ''}`;

export function backdrop(doc, page) {
  const t = themeOf(doc);
  const deco = { rule: `<rect x="80" y="56" width="64" height="4" fill="${t.accent}"/>`, band: `<rect width="12" height="${H}" fill="${t.accent}"/>`,
    block: `<rect x="${W - 56}" y="${H - 56}" width="56" height="56" fill="${t.accent}"/>`, none: '' }[t.deco] || '';
  return `<rect width="${W}" height="${H}" fill="${paint(t, page.bg, 'bg')}"/>${deco}`;
}
export function pageSVG(doc, page, urls, width) {
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${W} ${H}"${width ? ` width="${width}" height="${(width * H) / W}"` : ''}>${backdrop(doc, page)}${
    page.els.map((el) => `<g transform="${place(el)}">${elInner(doc, el, urls)}</g>`).join('')}</svg>`;
}
