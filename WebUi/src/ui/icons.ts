import { html } from 'mux';
const P: Record<string, string> = {
  undo: 'M8 5L4 9l4 4M4 9h10a6 6 0 0 1 0 12h-3', down: 'M6 9l6 6 6-6', more: 'M5 12h.01M12 12h.01M19 12h.01', lines: 'M5 5h14M5 9.5h14M5 14h9M5 18.5h11',
  menu: 'M4 7h16M4 12h16M4 17h16', paperclip: 'M20 11.5l-8 8a5 5 0 0 1-7-7l9-9a3.4 3.4 0 0 1 4.8 4.8l-9 9a1.8 1.8 0 0 1-2.6-2.6l8-8', dock: 'M4 5h16v14H4zM9 5v14', folder: 'M3 6h6l2 2h10v11H3z',
  chat: 'M4 5h16v11H9l-5 4z', layout: 'M4 5h16v14H4zM13 5v14M13 12h7', puzzle: 'M5 9h3a2 2 0 1 1 4 0h3v3a2 2 0 1 1 0 4v3H5z', code: 'M9 7l-5 5 5 5M15 7l5 5-5 5',
  gauge: 'M5 18a8 8 0 1 1 14 0M12 14l4-4', book: 'M12 7v12M12 7c-2-2-5-2-8-2v12c3 0 6 0 8 2 2-2 5-2 8-2V5c-3 0-6 0-8 2z', list: 'M9 6h11M9 12h11M9 18h11M4.5 6h.01M4.5 12h.01M4.5 18h.01',
  plus: 'M12 5v14M5 12h14', x: 'M6 6l12 12M18 6L6 18', check: 'M5 12.5l4.5 4.5L19 7.5', max: 'M5 9V5h4M19 9V5h-4M5 15v4h4M19 15v4h-4', float: 'M4 4h11v9H4zM9 17v3h11V9h-3',
  search: 'M11 18a7 7 0 1 1 0-14 7 7 0 0 1 0 14zM16.2 16.2L20 20', sun: 'M12 16a4 4 0 1 0 0-8 4 4 0 0 0 0 8zM12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6L7 7M17 17l1.4 1.4M5.6 18.4L7 17M17 7l1.4-1.4',
  mic: 'M12 3.5a3 3 0 0 1 3 3v4a3 3 0 0 1-6 0v-4a3 3 0 0 1 3-3zM6 11.5a6 6 0 0 0 12 0M12 17.5v3M9 20.5h6', live: 'M4 10.5v3M8 7.5v9M12 4v16M16 8.5v7M20 10.5v3',
  globe: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM3.5 12h17M12 3.5c5 5 5 12 0 17-5-5-5-12 0-17z', back: 'M14 6.5L8.5 12l5.5 5.5', forward: 'M10 6.5l5.5 5.5-5.5 5.5', home: 'M3.5 11L12 4l8.5 7M5.5 9.5v10h13v-10M10 19.5v-5h4v5',
  send: 'M12 19V5M6 11l6-6 6 6', stop: 'M7 7h10v10H7z', chevron: 'M9 6l6 6-6 6', file: 'M6 3h8l4 4v14H6zM14 3v4h4', edit: 'M5 19l1-4L16 5l3 3L9 18z', play: 'M8 5l11 7-11 7z',
  terminal: 'M4 5h16v14H4zM7.5 9.5L10 12l-2.5 2.5M12.5 15H16', refresh: 'M19 8a8 8 0 1 0 1 6M20 4v5h-5', trash: 'M5 7h14M10 7V4h4v3M7 7l1 13h8l1-13', pin: 'M9 4h6l-1 6 3 3H7l3-3zM12 13v7', alert: 'M12 4l9 16H3zM12 10v4M12 17h.01',
  download: 'M12 4v11M7 11l5 5 5-5M5 20h14', upload: 'M12 16V5M7 9l5-5 5 5M5 20h14', copy: 'M9 9h11v11H9zM5 15H4V4h11v1', external: 'M14 4h6v6M20 4l-9 9M18 14v6H4V6h6',
  bookmark: 'M7 4h10v16l-5-4-5 4z', columns: 'M4 5h16v14H4zM9.3 5v14M14.6 5v14', activity: 'M3 12h4l3-7 4 14 3-7h4', grid: 'M4 4h7v7H4zM13 4h7v7h-7zM4 13h7v7H4zM13 13h7v7h-7z', pause: 'M9 6v12M15 6v12', split: 'M12 5v14M4 5h16v14H4z', note: 'M5 4h14v11l-5 5H5zM14 20v-5h5',
  // One meaning, one icon: settings, the list of panels, commands, a tool's output, tools, the node graph, naming a file in the message, looking, another program, following.
  settings: 'M9.8 5.8L10.5 3.1 13.5 3.1 14.2 5.8 14.8 6 17.2 4.6 19.4 6.8 18 9.2 18.2 9.8 20.9 10.5 20.9 13.5 18.2 14.2 18 14.8 19.4 17.2 17.2 19.4 14.8 18 14.2 18.2 13.5 20.9 10.5 20.9 9.8 18.2 9.2 18 6.8 19.4 4.6 17.2 6 14.8 5.8 14.2 3.1 13.5 3.1 10.5 5.8 9.8 6 9.2 4.6 6.8 6.8 4.6 9.2 6zM12 14.9a2.9 2.9 0 1 0 0-5.8 2.9 2.9 0 0 0 0 5.8z',
  panels: 'M4 5h16v14H4zM4 9.5h16M12 12v4.5M9.75 14.25h4.5',
  slash: 'M4 5h16v14H4zM14 8.5l-4 7',
  output: 'M6 3h12v18l-2-1.5-2 1.5-2-1.5-2 1.5-2-1.5L6 21zM9 8h6M9 12h6',
  wrench: 'M20 7.5a5 5 0 0 1-6.6 5.7L7 19.6a1.9 1.9 0 0 1-2.7-2.7l6.5-6.4A5 5 0 0 1 16.5 4l-3 3 .5 3 3 .5z',
  graph: 'M8.5 6a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0zM20.5 12a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0zM8.5 18a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0zM8.3 7l7.4 4M8.3 17l7.4-4',
  mention: 'M15.5 12a3.5 3.5 0 1 1-7 0 3.5 3.5 0 0 1 7 0zM15.5 8.5V13c0 3 4.5 3 4.5-1a8 8 0 1 0-3.5 6.6',
  eye: 'M2.5 12c2.5-4.5 5.7-6.5 9.5-6.5s7 2 9.5 6.5c-2.5 4.5-5.7 6.5-9.5 6.5S5 16.5 2.5 12zM14.8 12a2.8 2.8 0 1 1-5.6 0 2.8 2.8 0 0 1 5.6 0z',
  launch: 'M4 5h16v14H4zM4 9h16M10 16l4.5-4M11 12h3.5v3.5',
  follow: 'M12 3v3.5M12 17.5V21M3 12h3.5M17.5 12H21M17.5 12a5.5 5.5 0 1 1-11 0 5.5 5.5 0 0 1 11 0zM12 12h.01',
};
/** One icon: 24 grid, 1.5 stroke, sizes 14 or 16. */
export const Icon = ({ name, size = 16 }: { name: string; size?: number }) => html`<svg class="icon" width=${size} height=${size} viewBox="0 0 24 24" fill="none" stroke="currentColor"
  stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d=${P[name] || P.puzzle}/></svg>`;
