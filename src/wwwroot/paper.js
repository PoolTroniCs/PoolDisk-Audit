'use strict';
// Relatório da recuperação e certificado de apagamento
const host = window.chrome.webview;
const row = (...cells) => { const t = el('tr'); t.append(...cells.map(x => el('td', x))); return t; };
function recovery({ report: r, diagnosis, saved: s, when, nick }) {
  const lost = s.empty + s.failed + s.blocked, tone = !s.saved ? 'bad' : lost || s.damaged || s.unsure || s.stopped ? 'care' : 'good';
  $('when').textContent = date(when); $('name').textContent = (nick ? nick + ' · ' : '') + (r.smart?.model ?? r.disk.model);
  $('meta').textContent = [kindNames[r.disk.kind], size(r.disk.size), r.disk.bus, 'serial ' + serialOf(r, 'não lido')].join(' · ');
  $('verdict').className = tone; $('saved').textContent = nf(s.saved);
  $('headline').textContent = !s.saved ? 'Nada foi salvo' : s.stopped ? 'Recuperação parada no meio' : tone === 'good' ? 'Tudo que foi escolhido voltou' : 'Voltou, com perdas';
  $('advice').textContent = 'Abra os arquivos importantes pra conferir: vir com o tamanho certo não garante que o conteúdo está inteiro.';
  $('metrics').append(...[['Tamanho salvo', bytes(s.bytes)], ['Com pedaço faltando', nf(s.damaged)], ['Sem garantia', nf(s.unsure ?? 0)], ['Conteúdo já perdido', nf(s.empty)], ['Falharam ou bloqueados', nf(s.failed + s.blocked)]].map(([k, x]) => { const e = el('div'); e.append(el('dt', k), el('dd', x)); return e; }));
  $('groups').append(...(s.groups.length ? s.groups.map(g => row(g.name, nf(g.files), bytes(g.bytes))) : [row('Nenhum', '–', '–')]));
  $('reasons').append(...reasonItems(diagnosis));
  const all = lost + s.damaged + (s.unsure ?? 0); $('historyBox').hidden = !all; $('problemTitle').textContent = `O que se perdeu ou veio incompleto (${nf(all)})`;
  $('problems').append(...s.problems.map(p => row(p.path, p.why))); $('more').textContent = all > s.problems.length ? `Mostrando ${nf(s.problems.length)} de ${nf(all)}. A lista completa está no arquivo "Resumo da recuperação.txt".` : '';
}
function certificate({ report: r, after, afterText, when }) {
  const e = r.erase, disk = $('disk'), erase = $('erase');
  $('when').textContent = 'Emitido em ' + date(when);
  $('advice').textContent = `Zeramento completo conferido em ${date(r.when)}, sem nenhum erro.`;
  disk.append(row('Modelo', r.smart?.model ?? r.disk.model), row('Número de série', r.smart?.serial ?? r.disk.serial), row('Tipo', kindNames[r.disk.kind]), row('Tamanho', `${size(e.size)} (${nf(e.size)} bytes)`));
  erase.append(row('Começou em', date(e.when)), row('Método', 'Zeros gravados no disco inteiro, 1 passada'), row('Apagado', '100%'), row('Conferência', e.fullCheck ? 'Completa: o disco inteiro foi relido' : `Por amostra: ${nf(e.checked)} pontos espalhados pelo disco`),
    row('Resultado', 'Todos os pontos relidos estavam zerados'), row('Falhas de gravação ou leitura', nf(e.writeErrors + e.readErrors)));
  $('sample').hidden = e.fullCheck; $('ssd').hidden = r.disk.kind === 'hdd';
  $('afterBox').hidden = !after; if (after) $('reasons').append(...reasonItems([{ ...afterText, text: `Em ${date(after.when)}. ${afterText.text}` }]));
}
host.addEventListener('message', async e => {
  (e.data.saved ? recovery : certificate)(e.data);
  $('foot').textContent = `Gerado pelo PoolDisk Audit ${e.data.version}, by PoolTroniCs.`;
  await $('logo').decode().catch(() => {}); await document.fonts.ready;
  host.postMessage('rendered');
});
host.postMessage('loaded');
