'use strict';
const host = window.chrome.webview;
function qrImage(rows) {
  const ns = 'http://www.w3.org/2000/svg', s = document.createElementNS(ns, 'svg'), p = document.createElementNS(ns, 'path');
  s.setAttribute('viewBox', `0 0 ${rows.length} ${rows.length}`); s.setAttribute('shape-rendering', 'crispEdges');
  p.setAttribute('d', rows.flatMap((r, y) => [...r.matchAll(/1+/g)].map(m => `M${m.index} ${y}h${m[0].length}v1h-${m[0].length}z`)).join(''));
  s.append(p); return s;
}
function tag({ report: r, nick, qr }) {
  const e = $('one').content.firstElementChild.cloneNode(true), v = r.verdict, set = (q, t) => { e.querySelector(q).textContent = t; }, model = r.smart?.model ?? r.disk.model;
  set('h1', r.audit ? 'AUDITORIA: ' + r.audit.title.toUpperCase() : v.headline); if (r.audit) e.classList.add('audit'); set('.score', v.score ?? '–');
  if (v.level === 'ruim') { e.classList.add('stop'); set('h1', 'NÃO USAR'); }
  e.querySelector('.lifeBox').hidden = v.lifePercent == null; set('.life', v.lifePercent + '%');
  set('.why', (v.level === 'ruim' ? (r.audit ? 'Auditoria: ' + r.audit.title : v.headline) + '. ' : '') + v.reasons.slice(0, 2).map(x => x.title).join('. ')); set('.name', nick || model);
  set('.meta', [nick && model, kindNames[r.disk.kind], size(r.disk.size), r.smart?.hours != null && nf(r.smart.hours) + ' h', 'S/N ' + serialOf(r, 'não lido')].filter(Boolean).join(' · '));
  set('.when', date(r.when)); e.querySelector('.qr').append(qrImage(qr)); return e;
}
host.addEventListener('message', async e => {
  const { labels, paper } = e.data;
  document.body.className = paper;
  if (paper === 'a4') for (let i = 0; i < labels.length; i += 18) { const page = el('section', null, 'sheet'); page.append(...labels.slice(i, i + 18).map(tag)); document.body.append(page); }
  else document.body.append(...labels.map(tag));
  await document.fonts.ready;
  host.postMessage('rendered');
});
host.postMessage('loaded');
