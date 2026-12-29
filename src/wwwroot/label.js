'use strict';
const host = window.chrome.webview;
host.addEventListener('message', async e => {
  const r = e.data.report, v = r.verdict;
  $('headline').textContent = v.headline;
  $('score').textContent = v.score ?? '–';
  $('lifeBox').hidden = v.lifePercent == null; $('life').textContent = v.lifePercent + '%';
  $('why').textContent = v.reasons.slice(0, 2).map(x => x.title).join('. ');
  $('name').textContent = e.data.nick || (r.smart?.model ?? r.disk.model);
  $('meta').textContent = [e.data.nick && (r.smart?.model ?? r.disk.model), kindNames[r.disk.kind], size(r.disk.size), r.smart?.hours != null && nf(r.smart.hours) + ' h', 'S/N ' + (r.smart?.serial ?? 'não lido')].filter(Boolean).join(' · ');
  $('when').textContent = date(r.when);
  await document.fonts.ready;
  host.postMessage('rendered');
});
host.postMessage('loaded');
