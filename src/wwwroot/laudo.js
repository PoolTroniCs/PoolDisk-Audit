'use strict';
const host = window.chrome.webview;
host.addEventListener('message', async e => {
  const { report: r, version, nick } = e.data, a = r.audit, c = r.culprit, w = a.sweep, pace = r.speedScore?.overall ?? r.speedScore?.points;
  $('when').textContent = `${date(a.when)}, ${nf(Math.max(1, a.minutes))} min de teste`;
  $('name').textContent = (nick ? nick + ' · ' : '') + (r.smart?.model ?? r.disk.model);
  $('meta').textContent = [kindNames[r.disk.kind], size(r.disk.size), r.disk.bus, 'serial ' + (r.smart?.serial ?? 'não lido'), r.smart?.firmware && 'firmware ' + r.smart.firmware].filter(Boolean).join(' · ');
  $('verdict').className = { aprovado: 'good', ressalvas: 'care', reprovado: 'bad', inconclusivo: 'unknown' }[a.outcome];
  $('headline').textContent = a.title; $('advice').textContent = a.text; $('score').textContent = r.verdict.score ?? '–';
  $('paceBox').hidden = pace == null; $('pace').textContent = pace;
  $('metrics').append(...metricItems(r)); $('steps').append(...auditSteps(a)); $('reasons').append(...reasonItems(r.verdict.reasons));
  $('culpritBox').hidden = !c;
  if (c) {
    const sure = { suspeito: 'Suspeita', provavel: 'Provável', confirmado: 'Confirmado' }[c.sure];
    $('culpritTitle').textContent = c.who === 'disco' ? `${sure}: o defeito é do disco` : c.who === 'ligacao' ? `${sure}: é o cabo, a porta ou a energia` : 'Ainda não dá pra saber se é o disco ou o cabo';
    $('culprit').append(...[...c.disk, ...c.link, c.next].filter(Boolean).map(x => el('li', x)));
  }
  $('mapBox').hidden = !w; if (w) $('map').append(...[...w.map].map(x => el('i', null, { o: 'ok', l: 'slow', x: 'fail', v: 'skip' }[x] ?? '')));
  $('limits').append(...a.limits.map(x => el('li', x)));
  $('foot').textContent = `Gerado pelo PoolDisk Audit ${version}, by PoolTroniCs. É um registro do app, não um laudo de órgão oficial.`;
  await $('logo').decode().catch(() => {}); await document.fonts.ready;
  host.postMessage('rendered');
});
host.postMessage('loaded');
