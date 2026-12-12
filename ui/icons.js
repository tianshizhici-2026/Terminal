// Single-stroke icons keep the same baseline in Chinese and Latin UI fonts.
const paths = {
  plus: 'M5 12h14M12 5v14',
  minus: 'M5 12h14',
  close: 'M6 6l12 12M18 6L6 18',
  terminal: 'M4 5l7 7-7 7M13 19h7',
  server: 'M4 3h16q1 0 1 1v5q0 1-1 1H4q-1 0-1-1V4q0-1 1-1Zm0 11h16q1 0 1 1v5q0 1-1 1H4q-1 0-1-1v-5q0-1 1-1ZM7 6.5h1M7 17.5h1',
  arrow: 'M5 12h14m-6-6 6 6-6 6',
  launch: 'M5 19 18 6M7 6h11v11',
  up: 'M12 20V4m-7 7 7-7 7 7',
  down: 'm6 9 6 6 6-6',
  right: 'm9 6 6 6-6 6',
  folder: 'M3 6q0-2 2-2h5l3 3h6q2 0 2 2v9q0 2-2 2H5q-2 0-2-2ZM3 10h18',
  file: 'M5 4q0-2 2-2h7l5 5v13q0 2-2 2H7q-2 0-2-2ZM13 2v6h6M9 12h6M9 16h4',
  upload: 'M4 15v4q0 1 1 1h14q1 0 1-1v-4M12 15V3M6 9l6-6 6 6',
  refresh: 'M20 10a8 8 0 1 0-.3 5M20 4v6h-6',
  search: 'M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0ZM16 16l5 5',
  code: 'm7 7-5 5 5 5m10-10 5 5-5 5M14 4l-4 16',
  edit: 'M4 16 16 4q1-1 2 0l2 2q1 1 0 2L8 20l-5 1ZM14 6l4 4',
  more: 'M4 12h.3M12 12h.3M20 12h.3'
};

export function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg','svg');
  svg.setAttribute('viewBox','0 0 24 24');
  svg.setAttribute('aria-hidden','true');
  svg.setAttribute('class','icon icon-' + name);
  const line = document.createElementNS(svg.namespaceURI,'path');
  line.setAttribute('d',paths[name]);
  svg.append(line);
  return svg;
}

export function installIcons() {
  for (const el of document.querySelectorAll('[data-icon]')) el.prepend(icon(el.dataset.icon));
  for (const el of document.querySelectorAll('[data-tail]')) el.append(icon(el.dataset.tail));
  for (const button of document.querySelectorAll('.dialog-heading button, .panel-close, .search-input-wrap button')) {
    button.setAttribute('aria-label',button.title || '关闭');
    button.replaceChildren(icon('close'));
  }
}
