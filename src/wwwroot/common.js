'use strict';
// Usado pela tela e pelo relatório PDF
const $ = id => document.getElementById(id);
const tones = { bom: 'good', cuidado: 'care', ruim: 'bad', desconhecido: 'unknown' };
const levelNames = { bom: 'Bom', cuidado: 'Cuidado', ruim: 'Ruim', desconhecido: 'Sem dados' };
const kindNames = { hdd: 'HDD', ssd: 'SSD', nvme: 'SSD NVMe', desconhecido: 'Disco' };
const nf = (n, d = 0) => n.toLocaleString('pt-BR', { maximumFractionDigits: d });
const size = b => b >= 1e12 ? nf(b / 1e12, 1) + ' TB' : nf(b / 1e9) + ' GB';
const date = w => new Date(w).toLocaleString('pt-BR', { dateStyle: 'short', timeStyle: 'short' });
const el = (tag, text, cls) => { const e = document.createElement(tag); if (text != null) e.textContent = text; if (cls) e.className = cls; return e; };

function metricItems(r) {
  const m = r.smart ?? {}, hdd = r.disk.kind === 'hdd';
  return [
    ['Tempo ligado', m.hours != null && nf(m.hours) + ' h'], ['Vezes ligado', m.powerCycles != null && nf(m.powerCycles)],
    ['Temperatura', m.temperature != null && m.temperature + ' °C'], ['Total gravado', m.writtenTb != null && nf(m.writtenTb, 1) + ' TB'],
    ['Setores remapeados', hdd && m.reallocated != null && nf(m.reallocated)], ['Setores instáveis', hdd && m.pending != null && nf(m.pending)],
    ['Reserva', m.spare != null && m.spare + '%'], ['Conexão', m.linkSpeed],
    ['Apagamento', r.erase && (r.erase.passed ? 'Zerado e conferido' : 'Com falhas')],
    ['Capacidade', r.capacity && (r.capacity.passed ? 'Confere' : 'Não confere')],
    ['Pontos lidos', r.surface && `${r.surface.tested} de ${r.surface.planned}`]
  ].filter(x => x[1]).map(([k, x]) => { const e = el('div'); e.append(el('dt', k), el('dd', x)); return e; });
}
const reasonItems = list => list.map(x => { const e = el('li', null, tones[x.level]); e.append(el('strong', x.title), el('span', x.text)); return e; });
function speedItems(r) {
  const bars = r.speed.map(p => [p.position === 0 ? 'Início' : p.position === 100 ? 'Final' : p.position + '% do disco', p.mbps, '']);
  if (r.erase?.writeMbps) bars.push(['Zerando', r.erase.writeMbps, ' w']);
  if (r.erase?.readMbps) bars.push(['Conferindo', r.erase.readMbps, '']);
  if (r.writeMbps) bars.push(['Gravação', r.writeMbps, ' w']);
  const max = Math.max(...bars.map(b => b[1]), 1);
  return bars.length ? bars.map(([k, x, c]) => {
    const e = el('div', null, 'speed' + c), t = el('div'), i = el('i'); i.style.width = 100 * x / max + '%'; t.append(i);
    e.append(el('span', k), t, el('b', nf(x) + ' MB/s')); return e;
  }) : [el('p', 'Não foi medida.')];
}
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
