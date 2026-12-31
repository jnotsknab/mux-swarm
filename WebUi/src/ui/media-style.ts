// The stylesheet of the browser panel and the voice controls, loaded once with them.
const link = document.createElement('link');
link.rel = 'stylesheet';
link.href = new URL('../media.css', import.meta.url).href;
document.head.append(link);
