'use strict';
// Usado pela tela e pelo relatório PDF
const $ = id => document.getElementById(id);
const tones = { bom: 'good', cuidado: 'care', ruim: 'bad', desconhecido: 'unknown' };
const levelNames = { bom: 'Bom', cuidado: 'Cuidado', ruim: 'Ruim', desconhecido: 'Sem dados' };
const kindNames = { hdd: 'HDD', ssd: 'SSD', nvme: 'SSD NVMe', flash: 'Pendrive', desconhecido: 'Disco' };
const serialOf = (r, none) => r?.smart?.serial ?? (r?.disk.ownSerial ? r.disk.serial : none);
const nf = (n, d = 0) => n.toLocaleString('pt-BR', { maximumFractionDigits: d });
const size = b => b >= 1e12 ? nf(b / 1e12, 1) + ' TB' : nf(b / 1e9) + ' GB';
const bytes = b => b >= 1e9 ? size(b) : b >= 1e6 ? nf(b / 1e6, 1) + ' MB' : nf(b / 1024) + ' KB';
const date = w => new Date(w).toLocaleString('pt-BR', { dateStyle: 'short', timeStyle: 'short' });
const el = (tag, text, cls) => { const e = document.createElement(tag); if (text != null) e.textContent = text; if (cls) e.className = cls; return e; };

function metricItems(r) {
  const m = r.smart ?? {}, hdd = r.disk.kind === 'hdd';
  return [
    ['Tempo ligado', m.hours != null && nf(m.hours) + ' h'], ['Vezes ligado', m.powerCycles != null && nf(m.powerCycles)],
    ['Temperatura', m.temperature != null && m.temperature + ' °C'], ['Total gravado', m.writtenTb != null && nf(m.writtenTb, 1) + ' TB'],
    ['Máxima trabalhando', r.thermal && r.thermal.max + ' °C'],
    ['Setores remapeados', hdd && m.reallocated != null && nf(m.reallocated)], ['Setores instáveis', hdd && m.pending != null && nf(m.pending)],
    ['Reserva', m.spare != null && m.spare + '%'], ['Conexão', m.linkSpeed],
    ['Apagamento', r.erase && (!r.erase.passed ? 'Com falhas' : r.erase.quick ? 'Rápido' : r.erase.fullCheck ? 'Zerado e conferido' : 'Zerado, conferido por amostra')],
    ['Restos', r.leftover && (r.leftover.data || r.leftover.badBytes ? r.leftover.files || r.leftover.partitions ? 'Dá pra recuperar' : 'Tem dado' : r.leftover.full ? 'Só zeros' : 'Só zeros na amostra')],
    ['Teste de pendrive', r.flash && (r.flash.fake ? 'Falso' : r.flash.passed ? r.flash.full ? 'Completo, passou' : 'Rápido, passou' : 'Falhou')],
    ['Guarda mesmo', r.flash?.fake && r.flash.real && 'uns ' + size(r.flash.real)], ['Lê e grava', r.flash?.writeMbps && `${nf(r.flash.readMbps)} e ${nf(r.flash.writeMbps)} MB/s`],
    ['Capacidade', r.capacity && (r.capacity.passed ? 'Confere' : 'Não confere')],
    ['Teste rápido', r.quick && (quickBad(r.quick) ? 'Com problema' : r.quick.realVisits === 0 ? 'Só achou área vazia' : 'Passou')],
    ['Cabo e conexão', r.stability && (r.stability.disconnected || r.stability.failed || r.stability.mismatches || r.stability.crcAdded || r.stability.hangs ? 'Com problema' : 'Estável')],
    ['Teste interno', r.selfTest && (r.selfTest.passed ? 'Passou' : 'Falhou')],
    ['Resgate', r.rescue && (r.rescue.lost ? bytes(r.rescue.lost) + ' perdidos' : r.rescue.wrong ? 'Copiou, mas a conferência não bateu' : 'Copiou tudo')],
    ['Leitura completa', r.fullRead && ((r.fullRead.bad ? nf(r.fullRead.bad) + ' com defeito' : 'Sem defeito') + (r.fullRead.read < r.fullRead.size ? `, parou em ${Math.floor(100 * r.fullRead.read / r.fullRead.size)}%` : ''))],
    ['Pontos lidos', r.surface && `${r.surface.tested} de ${r.surface.planned}`]
  ].filter(x => x[1]).map(([k, x]) => { const e = el('div'); e.append(el('dt', k), el('dd', x)); return e; });
}
/* Temperatura ao longo do trabalho, com a linha do limite. O eixo é o tempo. */
function heatChart(points, limit, end = 'Fim') {
  const make = (tag, attrs, text) => { const e = document.createElementNS('http://www.w3.org/2000/svg', tag); for (const k in attrs) e.setAttribute(k, attrs[k]); if (text) e.textContent = text; return e; };
  const W = 500, H = 110, top = 16, base = 88, low = Math.min(...points, 30) - 2, high = Math.max(...points, limit) + 4;
  const y = c => base - (base - top) * (c - low) / (high - low), x = i => points.length < 2 ? 5 : 5 + i * (W - 10) / (points.length - 1);
  const s = make('svg', { viewBox: `0 0 ${W} ${H}`, class: 'heatChart', role: 'img', 'aria-label': `Temperatura: agora ${points.at(-1)} °C, máxima ${Math.max(...points)} °C, limite ${limit} °C` });
  const line = points.map((c, i) => `${x(i).toFixed(1)},${y(c).toFixed(1)}`).join(' ');
  s.append(make('line', { x1: 0, x2: W, y1: base, y2: base, class: 'axis' }), make('line', { x1: 0, x2: W, y1: y(limit), y2: y(limit), class: 'limit' }),
    make('text', { x: 0, y: y(limit) - 4, class: 'limitText' }, `limite ${limit} °C`),
    make('polygon', { points: `${x(0)},${base} ${line} ${x(points.length - 1)},${base}`, class: 'area' }), make('polyline', { points: line, class: 'line' }),
    make('circle', { cx: x(points.length - 1), cy: y(points.at(-1)), r: 4, class: 'dot' }),
    make('text', { x: 0, y: H - 6 }, 'Começo'), make('text', { x: W, y: H - 6, 'text-anchor': 'end' }, end));
  return s;
}
function heatItems(r) {
  const h = r.thermal; if (!h) return [];
  return [heatChart(h.points, h.limit), el('p', `De ${h.min} a ${h.max} °C, média de ${nf(h.average)} °C.`)];
}
const reasonItems = list => list.map(x => { const e = el('li', null, tones[x.level]); e.append(el('strong', x.title), el('span', x.text)); return e; });
// Nota de velocidade, com o motivo quando a medida não serve pra julgar
function speedGrade(r) {
  const s = r.speedScore; if (!s) return [];
  const n = s.overall ?? s.points;
  const e = el('div', null, 'grade' + (n == null ? '' : n >= 80 ? ' bom' : n >= 20 ? ' cuidado' : ' ruim'));
  e.append(el('b', s.points == null ? '–' : nf(n)), el('span', n != null ? 'de 100 em velocidade' + (s.why ? `: lê bem quando responde, mas ${s.why}` : '') : s.busy ? 'Sem nota: o PC estava ocupado' : 'Sem nota: pode ser o USB')); return [e];
}
// Leitura e gravação do disco inteiro, lado a lado. Só em HD, que devia fazer as duas quase iguais.
function twoWayItems(r) {
  const t = r.twoWay; if (!t) return [];
  const box = el('div', null, 'twoway'), max = Math.max(t.read, t.write);
  box.append(el('h5', 'Disco inteiro: ler e gravar'));
  for (const [name, x, slow] of [['Lendo', t.read, t.slow === 'leitura'], ['Gravando', t.write, t.slow === 'gravacao']]) {
    const e = el('div', null, 'speed' + (slow && !t.busy ? ' low' : '')), bar = el('div'), i = el('i'); i.style.width = 100 * x / max + '%'; bar.append(i);
    e.append(el('span', name), bar, el('b', nf(x) + ' MB/s')); box.append(e);
  }
  return [box];
}
/* Área vazia o HD responde sem ler o prato: passa do que ele consegue, e não é velocidade. Vale também pra análise antiga. */
const quickBad = q => !!(q.disconnected || q.readErrors || q.writeErrors || q.mismatches || q.stalls || q.crcAdded || q.slowParts || q.writeLags);
// Os 20 trechos do Teste rápido, na ordem do disco: gravação e leitura lado a lado, com a cor do que aconteceu.
function partItems(r) {
  const q = r.quick; if (!q?.parts) return [];
  const names = { ok: 'foi bem', lento: 'lento', travou: 'travou', ruim: 'falhou', vazio: 'área vazia', pulado: 'não testado' }, max = Math.max(...q.parts.flatMap(p => [p.writeMbps, p.readMbps]), 1);
  const box = el('div', null, 'parts20'), row = el('div', null, 'row20');
  box.append(el('h5', q.wrote ? `Teste rápido: gravou a ${nf(q.writeMbps)} e leu a ${nf(q.readMbps)} MB/s` : `Teste rápido: ${q.readMbps ? `leu a ${nf(q.readMbps)} MB/s` : 'só achou área vazia'}`));
  q.parts.forEach((p, i) => {
    const e = el('span', null, 'p20 ' + p.state), say = (v, what) => v ? `, ${what} ${nf(v)} MB/s` : ''; e.title = `De ${i * 5}% a ${i * 5 + 5}%: ${names[p.state]}${say(p.writeMbps, 'gravou a')}${say(p.readMbps, 'leu a')}`;
    for (const [v, c] of [...(q.wrote ? [[p.writeMbps, 'w']] : []), [p.readMbps, 'r']]) { const b = el('i', null, c); b.style.height = v ? Math.max(4, 100 * v / max) + '%' : '4%'; e.append(b); }
    row.append(e);
  });
  const ends = el('div', null, 'ends20'); ends.append(el('span', 'Início'), el('span', 'Meio'), el('span', 'Final'));
  const key = el('p', null, 'key20'); if (q.wrote) key.append(el('i', null, 'w'), 'gravação'); key.append(el('i', null, 'r'), 'leitura'); if (q.parts.some(p => ['lento', 'travou', 'ruim'].includes(p.state))) key.append(el('i', null, 'x'), 'trecho com problema');
  box.append(row, ends, key); return [box];
}
const solid = (r, p) => r.disk.kind !== 'hdd' || !p.hollow && p.mbps <= 300;
function speedItems(r) {
  const bars = r.speed.map(p => [p.position === 0 ? 'Início' : p.position === 100 ? 'Final' : p.position + '% do disco', solid(r, p) ? p.mbps : 0, '']);
  if (r.erase?.writeMbps && !r.erase.quick) bars.push(['Zerando', r.erase.writeMbps, ' w']);
  if (r.erase?.readMbps && solid(r, { mbps: r.erase.readMbps })) bars.push(['Conferindo', r.erase.readMbps, '']);
  if (r.quick?.realMbps && !r.quick.parts && !r.quick.busyStalls && solid(r, { mbps: r.quick.realMbps })) bars.push(['Real, com paradas', r.quick.realMbps, '']);
  if (r.writeMbps) bars.push(['Gravação', r.writeMbps, ' w']);
  if (r.fullRead) bars.push(['Disco inteiro', solid(r, r.fullRead) ? r.fullRead.mbps : 0, '']);
  if (r.rescue?.mbps) bars.push(['Resgate', r.rescue.mbps, '']);
  const max = Math.max(...bars.map(b => b[1]), 1);
  return bars.length ? speedGrade(r).concat(bars.map(([k, x, c]) => {
    const e = el('div', null, 'speed' + c), t = el('div'), i = el('i'); i.style.width = 100 * x / max + '%'; t.append(i);
    e.append(el('span', k), t, el('b', x ? nf(x) + ' MB/s' : 'área vazia')); return e;
  })) : [el('p', 'Não foi medida.')];
}
const auditSteps = a => a.steps.map(x => { const e = el('li', null, { ok: 'good', atencao: 'care', ruim: 'bad', pulado: 'unknown' }[x.state]); e.append(el('strong', x.name), el('b', { ok: 'Passou', atencao: 'Atenção', ruim: 'Falhou', pulado: 'Não rodou' }[x.state]), el('span', x.text)); return e; });
const attrRows = r => (r.smart?.attributes ?? []).map(a => {
  const t = el('tr'); for (const x of a.id ? [a.id, a.name, a.value, a.worst, a.threshold, a.raw] : ['–', a.name, '–', '–', '–', a.raw]) t.append(el('td', x)); return t;
});
function historyRow(h) {
  const t = el('tr'), l = el('td'); l.append(el('span', levelNames[h.level], 'tag ' + tones[h.level]));
  t.append(el('td', date(h.when)), l);
  for (const x of [h.score, h.life != null ? h.life + '%' : null, h.reallocated, h.pending, h.read && nf(h.read), h.write && nf(h.write)])
    t.append(el('td', x == null ? '–' : typeof x === 'number' ? nf(x) : x));
  return t;
}
