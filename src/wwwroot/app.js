'use strict';
const host = window.chrome?.webview;
const post = m => host ? host.postMessage(m) : window.demo?.(m);
const state = new Map(); // id do disco -> situação na tela
let disks = [], current = null, admin = true, viewing = false, past = [], pastNicks = {};

const colors = { ok: '#19e3ff', slow: '#ffc02e', bad: '#ff4766', wipe: '#8a5cff', skip: '#3d4f80' };
const of = id => { if (!state.has(id)) state.set(id, { busy: null, pct: 0, stage: '', cells: [], total: 400, report: null, changes: [], rows: [], message: '' }); return state.get(id); };

function receive(m) {
  if (['parts', 'partPlan', 'partMin'].includes(m.type)) { receiveParts(m); return; }
  if (m.type === 'cloneSetup') { receiveClone(m); return; }
  if (m.type === 'kits') { receiveKits(m); return; }
  if (m.type === 'hello') { $('version').textContent = 'versão ' + m.version; admin = m.admin; $('admin').hidden = admin; setSound(m.sound); version = m.version.split(' ')[0]; seen = m.seen ?? ''; if (m.first) openGuide(0); else if (unseen().length) openGuide(-1); return; }
  if (m.type === 'update') { onUpdate(m); return; }
  if (m.type === 'disks') {
    const before = new Set(disks.map(d => d.id)); disks = m.disks; fromXbox = m.xbox ?? []; const stuck = m.moving?.find(id => !of(id).stuck && !of(id).busy); if (stuck) { of(stuck).stuck = true; current = stuck; tab = 'parts'; } // parou no meio: já abre onde continua
    for (const x of state.values()) if (!x.part?.steps.length) forget(x);
    for (const id of state.keys()) if (!disks.some(d => d.id === id)) state.delete(id);
    if (!disks.some(d => d.id === current)) current = disks[0]?.id ?? null;
    const lost = [...before].filter(id => !disks.some(d => d.id === id));
    if (lost.length) { closeFor(lost); closeMenu(); } // tiraram o disco com a janela aberta: o menu aberto passaria a valer pra outro disco
    if (target && !disks.some(d => d.id === target)) target = null;
    if (asking && !disks.some(d => d.id === asking)) asking = null;
    if (goal && !disks.some(d => d.id === goal)) goal = null;
    // O app manda quem está ocupado: destino de clone ou resgate não pode parecer livre.
    for (const d of disks) { const x = of(d.id), on = m.working?.includes(d.id); if (on && !x.busy) Object.assign(x, { busy: 'target', stage: 'Trabalhando' }); else if (!on && x.busy === 'target' && m.working) x.busy = null; }
    drawList(); drawView(); return;
  }
  if (m.type === 'hold') {
    if (!state.has(m.id)) return; const x = of(m.id); if (m.by || x.busy !== 'target') Object.assign(x, { busy: 'target', by: m.by ?? null, pct: 0, live: null, partLive: null, stage: m.stage, message: m.message ?? '', good: false, failed: false });
    if (m.by && state.has(m.by)) of(m.by).goal = m.id; if ($('alienBox').open && alien?.id === m.id) { alienBusy(false); alienSay(m.message, true); } updateItem(m.id); drawView(); return;
  }
  if (m.type === 'free') { if (state.has(m.id) && of(m.id).busy === 'target') { Object.assign(of(m.id), { busy: null, by: null }); forget(of(m.id)); updateItem(m.id); drawView(); } return; }
  if (m.type === 'history') { past = m.disks; pastNicks = m.nicks ?? {}; drawPast(); return; }
  if (m.type === 'nicks') { for (const d of disks) of(d.id).nick = m.nicks[d.id] ?? ''; drawList(); drawView(); return; }
  if (m.type === 'pdf') {
    $('saved').hidden = false; $('saved').className = m.error ? 'fail' : ''; $('savedText').textContent = m.error ?? m.printed ?? 'PDF salvo em ' + m.path;
    $('openPdf').hidden = $('showPdf').hidden = !m.path; return;
  }
  if (m.type === 'labelSetup') { openLabels(m); return; }
  if (m.type === 'compareSetup') { openCompare(m); return; }
  if (m.type === 'compare') { drawCompare(m); return; }
  if (m.type === 'out') { drawOut(m); return; }
  if (m.type === 'searched') { searched(m.text); return; }
  if (m.type === 'watch') { drawWatch(m); return; }
  if (m.type === 'feedback') { draft = m; drawPreview(); return; }
  if (m.type === 'feedbackSent') {
    if (m.ok) $('feedbackBox').close();
    else note('Não consegui abrir o GitHub. Use "Copiar texto" e cole numa nova issue do projeto.');
    return;
  }
  if (m.type === 'error' && !m.id) { showError(m.message); return; }
  if (!disks.some(d => d.id === m.id)) { if (m.type === 'error') showError(m.message); return; } // o disco saiu no meio: o motivo ainda aparece
  const s = of(m.id);
  if (m.type === 'cells') { s.cells = []; return; }
  if (s.busy === 'audit' && m.type === 'progress' && m.stage.startsWith('Auditoria')) s.auditing = true;
  if (m.pct != null) s.pct = s.busy === 'audit' && !s.auditing ? m.pct / 100 : m.pct; // a análise do começo é 1% da auditoria
  switch (m.type) {
    case 'partLive': s.pct = m.pct; s.partLive = m.live; mirror(m.id, s, m.pct); if (m.step != null && s.part?.run) s.part.run.at = m.step; updateItem(m.id); if (m.id === current && tab === 'parts') { drawRun(s); drawGo(s); } return;
    case 'progress': s.stage = m.stage; s.live = null; s.partLive = null; if (m.step != null && s.part?.run) s.part.run.at = m.step; if (m.id === current) drawView(); break;
    case 'surface': if (m.index === 0 && !m.keep) s.cells = []; s.total = m.total; s.cells[m.index] = { state: m.state, at: performance.now() }; break;
    case 'speed': s.stage = m.hollow ? 'Área vazia: sem velocidade pra medir' : `Lendo a ${nf(m.mbps)} MB/s`; break;
    case 'writeProgress': track(s, m.live); mirror(m.id, s, m.pct); break;
    case 'eraseProgress': {
      if (s.live && s.live.phase !== m.live.phase) s.cells = [];
      track(s, m.live);
      for (let i = s.cells.length, end = Math.floor(s.total * m.pct / 100); i < end; i++) s.cells[i] = { state: 'wipe', at: performance.now() };
      break;
    }
    case 'waiting':
      if (!s.busy) return;
      if (m.seconds > 0) s.waiting = m.seconds; else { s.waiting = 0; s.waits = [...(s.waits ?? []), -m.seconds]; }
      if (m.id === current) drawWaiting(s); return;
    case 'trace': s.trace = m; return;
    case 'goal': s.aim = m; return;
    case 'temp':
      if (!s.busy) return;
      s.heat = m.heat; if (m.heat.alarm) chime('calor');
      updateItem(m.id); if (m.id === current && s.live) { drawHeat(s); drawPause(s); } return;
    case 'pause':
      if (!s.busy) return;
      s.pause = m.on ? m : null; if (!m.on) chime('desconhecido');
      updateItem(m.id); if (m.id === current && s.live) { drawLive(s); drawHeat(s); } return;
    case 'resume': s.resume = m.resume; break;
    case 'resumeRead': s.reading = m.read; break;
    case 'resumeRescue': s.rescue = m.rescue; break;
    case 'result': if (m.quiet && s.busy) return; if (m.id === current && s.busy) tab = 'result'; s.fresh = s.busy !== 'write'; if (s.fresh && !m.quiet) chime(m.report.verdict.level); Object.assign(s, { report: m.report, changes: m.changes, rows: m.rows, message: m.warning ?? '', good: false, busy: null });
      if (viewing) post({ cmd: 'history' }); break;
    case 'recovery': s.busy = null; s.good = true; s.failed = false; s.recovery = m; s.good = !!m.files; s.message = m.files ? 'A recuperação está pronta. Clique em Recuperar arquivos pra escolher.' : 'Ainda não achei nenhum arquivo. Clique em Recuperar arquivos pra ver o motivo.'; chime(m.files ? 'bom' : 'cuidado');
      if (m.id === current && !viewing && !document.querySelector('dialog[open]')) openRecovery(); break;
    case 'recoverGone': s.recovery = null; if ($('recoverBox').open) $('recoverBox').close(); if (m.id === asking && !s.busy) startRecovery(m.id); return;
    case 'recoverList': if ($('recoverBox').open && m.id === asking) drawRecovery(m); return;
    case 'recoverAll': if ($('recoverBox').open && m.id === asking) { for (const x of m.ids) chosen.add(x); askList(); } return;
    case 'recoverPeek': showPeek(m); return;
    case 'recoverFolder': if (m.path) saveTo = m.path; $('recoverError').textContent = m.error ?? ''; $('recoverError').hidden = !m.error; readyToSave(); return;
    case 'recoverSaved': { const r = m.saved; s.busy = null; s.failed = false; s.good = !r.failed && !r.damaged && !r.unsure;
      s.message = `${r.stopped ? 'Você parou. Já salvei' : 'Salvei'} ${nf(r.saved)} arquivos (${bytes(r.bytes)}).` + (r.damaged ? ` ${nf(r.damaged)} vieram com pedaço faltando.` : '') + (r.unsure ? ` ${nf(r.unsure)} foram salvos sem garantia: tinham sido apagados ou não deu pra conferir.` : '') + (r.empty ? ` ${nf(r.empty)} só tinham zeros e não salvei.` : '')
        + (r.blocked ? ` ${nf(r.blocked)} estão bloqueados.` : '') + (r.failed ? ` ${nf(r.failed)} falharam.` : '') + ' Abra alguns pra conferir. O resumo está na pasta.'; chime(s.good ? 'bom' : 'cuidado'); break; }
    case 'imageSetup': if (m.id === current && !s.busy) openImage(m); return;
    case 'quickSetup': if (m.id === current && !s.busy) openQuick(m); return;
    case 'reviveSetup': if (m.id === current && !s.busy) openRevive(m); return;
    case 'imageFolder': if (m.path) imageTo = m.path; $('imageError').textContent = m.error ?? ''; $('imageError').hidden = !m.error; readyToImage(); return;
    case 'imageDone': s.busy = null; s.failed = false; s.good = m.good; s.message = m.message; chime(m.good ? 'bom' : 'cuidado'); break;
    case 'drops': s.drops = m.drops; if (m.id === current) drawDrops(s); return;
    case 'copyStart': begin(m.id, 'copy', 'Contando os arquivos'); return;
    case 'said': s.message = m.text; s.good = m.good; s.failed = false; break;
    case 'ejected': s.busy = null; chime('bom'); break;
    case 'prepared': s.busy = null; s.resume = null; s.good = true; s.failed = false; s.message = m.letter ? `Pronto pra usar: letra ${m.letter}:, em ${m.system}.${m.use ? ` Usei só os ${size(m.use)} que ele guarda mesmo.` : ''}` : `Formatado em ${m.system}, mas o Windows ainda não deu uma letra. Tire e ligue de novo.`; chime('bom'); break;
    case 'kitDone': s.busy = null; s.resume = null; s.good = true; s.failed = false; s.message = `Pronto pra: ${m.name}.`; forget(s); chime('bom'); kitDone(m); break;
    case 'alienSpots': receiveSpots(m); return;
    case 'alienList': receiveAlien(m); return;
    case 'alienChanged': alienChanged(m); return;
    case 'alienCarry': alienCarry(m); return;
    case 'alienDone': s.busy = null; s.good = !m.problems.length; s.failed = false; s.message = m.text; chime(m.problems.length ? 'cuidado' : 'bom'); alienDone(m); break;
    case 'iso': receiveIso(m); return;
    case 'winSetup': receiveWin(m); return;
    case 'lost': s.busy = null; s.good = true; s.failed = false; s.message = ''; receiveLost(m); break;
    case 'parted': s.busy = null; s.good = m.good; s.failed = false; s.message = m.text; forget(s); if (m.broken) s.partBroken = m.start; else s.partBroken = null; chime(m.good ? 'bom' : 'cuidado'); break;
    case 'canceled': back(s); s.busy = null; s.failed = s.good = false; s.message = 'Você parou o teste.'; break;
    case 'error': back(s); s.busy = null; forget(s); s.good = false; s.message = m.message; s.failed = !!m.unexpected; break;
  }
  if (!s.busy || m.type === 'progress') s.pause = null;
  updateItem(m.id);
  if (m.id !== current) { if (m.type === 'result' && !m.quiet && s.then) { s.good = false; s.message = `Já olhei a saúde. Agora é só clicar em ${$(s.then.id).textContent}.`; s.then = null; } return; }
  if (m.type === 'surface' || m.type === 'writeProgress' || m.type === 'eraseProgress') drawProgress(s); else drawView();
  if (m.type === 'result' && !m.quiet) carryOn(s);
}

function mirror(id, s, pct) { const t = s.goal && state.get(s.goal); if (t?.busy !== 'target' || t.by !== id) return; const old = Math.floor(t.pct); t.pct = pct; if (Math.floor(pct) !== old) { updateItem(s.goal); if (s.goal === current) drawView(); } }
// Cada janela aberta pertence a um disco. Se ele sai, ela fecha: senão o botão agiria em outro.
function closeFor(lost) {
  const gone = id => id && lost.includes(id);
  const owners = { eraseBox: [target], partBox: [partMode?.id], cloneBox: [cloning?.id, cloning?.spot?.disk], kitBox: [kitting?.id], lostBox: [losing?.id], alienBox: [alien?.id], isoBox: [isoing?.id], winBox: [moving?.id, moving?.spot?.disk], nickBox: [nicking?.id], sureBox: [suring], rescueBox: [asking, goal] };
  for (const x of ['readBox', 'auditBox', 'swapBox', 'reviveBox', 'prepareBox', 'quickBox', 'stableBox', 'selfBox', 'imageBox', 'photoBox', 'recoverBox', 'leftBox', 'flashBox', 'copyBox', 'capacityBox']) owners[x] = [asking];
  for (const [x, ids] of Object.entries(owners)) if ($(x).open && ids.some(gone)) $(x).close();
}

function analyze(id) {
  const s = of(id);
  if (s.busy) return;
  Object.assign(s, { busy: 'analyze', heat: null, pause: null, pct: 0, live: null, stage: 'Preparando', cells: [], was: s.report, report: null, message: '', then: null });
  updateItem(id); if (id === current) drawView();
  post({ cmd: 'analyze', id });
}

// Parou ou deu erro no meio da análise: a de antes continua valendo.
function back(s) { if (s.busy === 'analyze') { s.report ??= s.was; s.then = null; } }

/* A pessoa nunca precisa analisar antes de usar uma ferramenta. Se falta a análise, ou ela tem mais de um dia, eu faço e depois abro o que foi clicado. */
const looksFirst = ['write', 'read', 'quick', 'stable', 'self', 'rescue', 'recover', 'prepare', 'revive', 'left', 'capacity', 'erase'];
const old = s => !s.report || Date.now() - new Date(s.report.when) > 864e5;
document.addEventListener('click', e => {
  const b = e.target.closest?.('button'), d = disks.find(x => x.id === current); if (!b || !looksFirst.includes(b.id) || b.disabled || !d || isCopy(d)) return;
  const s = of(d.id), going = s.report && (b.id === 'erase' && s.resume || b.id === 'read' && s.reading || b.id === 'rescue' && s.rescue || b.id === 'recover' && s.recovery);
  if (s.busy || going || !old(s)) return;
  e.stopImmediatePropagation(); e.preventDefault(); const from = tab; analyze(d.id); s.then = { id: b.id, tab: from }; drawView();
}, true);
function carryOn(s) {
  const next = s.then; s.then = null; if (!next) return; const name = $(next.id).textContent, free = !document.querySelector('dialog[open]');
  if (free && ready(next.id)) { tab = next.tab; drawView(); $(next.id).click(); return; }
  s.good = false; s.message = free ? `Não abri ${name}. ${$(next.id).title}.` : `Já olhei a saúde. Agora é só clicar em ${name}.`; drawView();
}

/* Por USB, o adaptador pode mentir o tipo. Até o SMART confirmar, a etiqueta fica tracejada e com "?" */
const kindArt = {
  hdd: '<rect x="3" y="2" width="18" height="20" rx="2"/><circle cx="12" cy="10" r="5.5"/><circle cx="12" cy="10" r="1"/><path d="M17 19l-4-6"/>',
  ssd: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M7 8h4v4H7zM13 8h4v4h-4zM7 16h10"/>',
  nvme: '<rect x="1" y="8" width="22" height="8" rx="1"/><path d="M5 11h4v2H5zM12 11h4v2h-4zM20 8v8"/>',
  flash: '<rect x="7" y="8" width="10" height="14" rx="2"/><path d="M9 8V2h6v6M11 4.500v1M13 4.500v1"/>',
  desconhecido: '<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M9.500 9.500a2.500 2.500 0 1 1 3.500 2.300c-.7.400-1 .8-1 1.700M12 17v.01"/>'
};
function kindOf(d) {
  const r = of(d.id).report, kind = r?.disk.kind ?? d.kind;
  return { kind, sure: kind !== 'desconhecido' && (kind === 'flash' || d.bus !== 'USB' || (r?.smart && r.smart.kind !== 'desconhecido')) };
}
function kindBadge(d) {
  const { kind, sure } = kindOf(d), e = el('span', null, `kind ${kind}${sure ? '' : ' unsure'}`);
  e.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true">${kindArt[kind]}</svg>`; // desenho fixo, nada vem do disco
  e.append(el('span', { hdd: 'HDD', ssd: 'SSD', nvme: 'NVMe', flash: 'PEN', desconhecido: '' }[kind] + (sure ? '' : '?')));
  if (!sure) e.title = 'Tipo ainda não confirmado: o adaptador USB pode informar errado. Analise o disco pra confirmar.';
  return e;
}

const isCopy = d => d.id.startsWith('copia|');

/* Tudo que o app pede vira botão. Cada linha: como o texto chama a ação e o botão que faz ela. Texto novo que pede algo precisa caber aqui (tem teste). */
const asks = [
  [/Testar pendrive/, 'flash'],
  [/Formatar pendrive com problema/, 'fixFlash'],
  [/Teste completo/, 'read'],
  [/Teste rápido/, 'quick'],
  [/Auditoria com laudo/, 'audit'],
  [/Testar cabo e conexão/, 'stable'],
  [/Teste interno do disco/, 'self'],
  [/Apagar disco inteiro|zere antes|apague antes/, 'erase'],
  [/Deixar pronto pro Windows|Prepare ou formate/, 'prepare'],
  [/Usar disco com defeito/, 'revive'],
  [/Salvar disco morrendo|Continuar cópia/, 'image'],
  [/Copiar pra outro disco/, 'rescue'],
  [/Conferir tamanho real/, 'capacity'],
  [/Formatar pra aparelho/, 'kit'],
  [/Recuperar arquivos/, 'recover'],
  [/Busca por tipo/, 'recoverScan'],
  [/Abrir disco de Linux ou Xbox 360/, 'alien'],
  [/Medir gravação/, 'write'],
  [/Conferir se apagou mesmo/, 'left'],
  [/Atualizar lista/, 'refresh'],
  [/aba Histórico/, 'past'],
  [/Voltar como estava|aba Partições|Converter pra GPT|Converta pra GPT|Procurar partição perdida|Procurar erros/, 'parts'],
  [/[Aa]nalise (o disco|ele|de novo)/, 'go'],
];
const ready = id => !$(id).disabled && !$(id).hidden && !$(id).parentNode.hidden;
const tabbed = ['past', 'parts'];
const doAsk = id => { if (!tabbed.includes(id) && $(id).closest('dialog')?.open) { $(id).click(); return; } document.querySelectorAll('dialog[open]').forEach(x => x.close()); if (tabbed.includes(id)) { tab = id; drawView(); } else $(id).click(); };
const canAsk = id => tabbed.includes(id) || ready(id);
function firstAsk(text) { return asks.map(([rx, id]) => [rx.exec(text), id]).filter(([m]) => m).sort((a, b) => a[0].index - b[0].index).find(([, id]) => canAsk(id))?.[1]; }
function say(node, text) {
  node.replaceChildren(); let rest = text ?? '';
  while (rest) {
    const hit = asks.map(([rx, id]) => [rx.exec(rest), id]).filter(([m, id]) => m && canAsk(id)).sort((a, b) => a[0].index - b[0].index)[0]; if (!hit) break;
    const [m, id] = hit, b = el('button', m[0], 'ask'); b.onclick = e => { e.stopPropagation(); doAsk(id); }; node.append(rest.slice(0, m.index), b); rest = rest.slice(m.index + m[0].length);
  }
  node.append(rest);
}
// O próximo passo: o que o app está pedindo agora, já com o botão. Nunca pisca pra apagar disco que está bom.
let fromXbox = []; // pendrives com a pasta escondida do Xbox 360
function nextFor(d, s, r) {
  if (s.busy || isCopy(d)) return [];
  const use = (id, name) => canAsk(id) && [name ?? $(id).textContent, () => doAsk(id)], look = name => d.letters.length && !d.isSystem && [name, () => post({ cmd: 'explore', id: d.id })];
  const xbox = fromXbox.includes(d.id) && use('alien', 'Abrir arquivos do Xbox 360');
  if (!r) return [xbox, use('go', 'Analisar agora'), !d.flash && !d.isSystem && use('image', 'Ele trava ou estala?')].filter(Boolean).slice(0, 2);
  const v = r.verdict, pen = isPen(d, r), wiped = pen ? !!r.flash : !!r.erase && !r.erase.quick; let list = [];
  if (v.level === 'ruim') list = [r.flash?.fake && use('fixFlash', 'Usar só a parte que funciona'), !wiped && (pen ? look('Abrir pasta pra copiar') : !d.isSystem && use('image')), use('label', 'Etiqueta NÃO USAR')];
  else if (pen && v.level === 'desconhecido') list = [r.protected ? null : use('flash'), look('Salvar arquivos antes')];
  else {
    const said = [v.advice, r.culprit?.next, r.audit && r.audit.outcome !== 'aprovado' && r.audit.text, ...v.reasons.filter(x => x.level !== 'bom').map(x => x.text), ...r.notes].filter(Boolean);
    const q = r.quick, odd = q?.parts && !q.disconnected && quickBad(q) && !(r.fullRead && new Date(r.fullRead.when) > new Date(q.when)); // trecho ruim: o próximo passo é ver o disco inteiro
    const id = said.map(firstAsk).find(x => x && !(x === 'erase' && v.level === 'bom'));
    list = [odd && use('read', 'Fazer o Teste completo'), r.culprit?.ask && use('swap', 'Já fiz a troca'), id && !(odd && id === 'read') && use(id), !id && v.level === 'desconhecido' && use('quick'), v.level === 'cuidado' && look('Abrir pasta pra copiar')];
  }
  return [xbox, ...list].filter(Boolean).slice(0, 2);
}
function drawNext(d, s, r) {
  const list = nextFor(d, s, r); $('next').hidden = !list.length; s.todo = !!r && list.length > 0 && r.verdict.level === 'desconhecido';
  $('nextButtons').replaceChildren(...list.map(([name, run], i) => { const b = el('button', name, i ? 'ghost' : 'primary now'); b.onclick = run; return b; }));
}

function drawList() {
  $('disks').replaceChildren(...disks.map(d => {
    const b = el('button', null, 'disk'); b.dataset.id = d.id;
    const info = [size(d.size), d.bus, d.letters.map(l => l + ':').join(' '), d.isSystem ? 'Windows' : ''].filter(Boolean).join(' · ');
    const text = el('div'); text.append(el('strong', of(d.id).nick || d.model), el('span', (of(d.id).nick ? d.model + ' · ' : '') + info, 'info')); b.append(kindBadge(d), text, el('b', '', 'mark'), el('i'));
    b.onclick = () => { current = d.id; showPast(false); for (const x of disks) updateItem(x.id); drawView(); };
    const slot = el('div', null, 'slot'), dots = el('button', null, 'dots'); dots.append(el('i'), el('i'), el('i'));
    dots.setAttribute('aria-label', `Opções de ${of(d.id).nick || d.model}`); dots.setAttribute('aria-haspopup', 'menu'); dots.title = 'Opções deste disco';
    dots.onclick = () => { const at = dots.getBoundingClientRect(); b.onclick(); openMenu(d.id, at.right + 6, at.top - 8, dots); };
    slot.oncontextmenu = e => { e.preventDefault(); const at = b.getBoundingClientRect(), mouse = e.clientX || e.clientY; b.onclick(); openMenu(d.id, mouse ? e.clientX : at.left + 60, mouse ? e.clientY : at.top + 40, b); };
    slot.append(b, dots); return slot;
  }));
  for (const d of disks) updateItem(d.id);
  $('all').disabled = !disks.some(d => !isCopy(d));
}

function updateItem(id) {
  const b = [...$('disks').querySelectorAll('.disk')].find(x => x.dataset.id === id); if (!b) return;
  const s = of(id);
  const d = disks.find(x => x.id === id); if (b.firstChild.className !== kindBadge(d).className) b.firstChild.replaceWith(kindBadge(d));
  b.className = 'disk ' + (s.busy ? 'busy' : s.report ? tones[s.report.verdict.level] : '');
  b.setAttribute('aria-current', id === current && !viewing);
  const info = b.querySelector('.info'); info.querySelector('b')?.remove(); // temperatura na lista, mesmo olhando outro disco
  if (s.busy && s.heat?.c) info.append(el('b', ` · ${s.pause ? 'pausado, ' : ''}${s.heat.c}\u00a0°C`, s.heat.level));
  const v = s.report?.verdict, mark = b.querySelector('.mark'); mark.classList.toggle('todo', !s.busy && !!v && v.score == null); mark.textContent = s.busy ? Math.floor(s.pct) + '%' : v ? v.score ?? 'testar' : ''; mark.title = s.busy ? '' : v ? `Nota de saúde: ${v.score ?? 'sem nota'}. ${v.headline}` : '';
  b.lastChild.style.transform = `scaleX(${s.busy ? s.pct / 100 : 0})`;
}

/* Velocidade ao vivo: guarda um ponto por fatia do trabalho pra desenhar o gráfico */
const slices = 200;
function track(s, live) {
  if (s.live?.stage !== live.stage || s.live.phase !== live.phase) {
    const old = live.phase === 1 ? null : s.trace?.[live.stage.toLowerCase()], kept = old?.count.some(n => n); // continuando: o gráfico volta de onde parou
    s.graph = kept ? old.count.map((n, i) => n ? { sum: old.sum[i], n } : undefined) : []; s.range = kept && old.max ? [old.min, old.max] : null; s.hollow = false;
  }
  if (live.rhythm?.level === 'muito' && !s.warned) { s.warned = true; chime('cuidado'); }
  if (live.rhythm?.level === 'ok') s.warned = false;
  s.live = live; s.stage = live.part ? `Auditoria, etapa ${live.part}: ${live.stage.toLowerCase()}` : live.phase ? `Estágio ${live.phase} de 2: ${live.phase === 1 ? 'apagando rápido' : live.stage.toLowerCase()}` : live.step ? `Etapa ${live.step} de 2: ${live.stage.toLowerCase()}` : live.stage;
  const i = Math.min(slices - 1, Math.floor(slices * (live.place ?? live.done / live.total))), g = s.graph[i] ??= { sum: 0, n: 0 }; if (live.hollow) s.hollow = true;
  if (!live.hollow) { g.sum += live.mbps; g.n++; }
  if (live.high != null) s.range = s.range ? [Math.min(s.range[0], live.low), Math.max(s.range[1], live.high)] : [live.low, live.high]; // das mesmas medidas da média
}
const span = sec => sec < 0 ? 'calculando' : sec >= 3600 ? `${Math.floor(sec / 3600)} h ${Math.floor(sec % 3600 / 60)} min` : sec >= 60 ? `${Math.round(sec / 60)} min` : 'menos de 1 min';
const speedText = n => nf(n, n < 10 ? 1 : 0);
function drawLive(s) {
  const l = s.live;
  $('stageName').textContent = s.stage;
  drawPause(s); drawRhythm(s); drawKnock(s);
  if (s.pause) $('headline').textContent = 'Pausado'; else if (l.hollow) $('headline').replaceChildren(el('span', 'Área vazia', 'blank')); else $('headline').replaceChildren(speedText(l.mbps), el('small', 'MB/s'));
  $('bar').firstElementChild.style.transform = `scaleX(${s.pct / 100})`;
  $('hollowNote').hidden = !s.hollow;
  const rate = v => v ? speedText(v) + ' MB/s' : '–', visits = l.stage.startsWith('Lendo pontos') || l.stage === 'Lendo e gravando';
  $('liveStats').replaceChildren(...[
    ['Progresso', nf(Math.floor(s.pct * 10) / 10, 1) + '%'], ['Média', rate(l.average)], ['Falta', span(l.secondsLeft)],
    ['Mais lenta', rate(s.range?.[0])], ['Mais rápida', rate(s.range?.[1])], ...(l.slow ? [['Engasgos', nf(l.slow) + (l.slowBusy ? `, ${nf(l.slowBusy)} com PC ocupado` : '')]] : []), ...(l.areas ? [['Trechos lentos', nf(l.areas)]] : []), l.reads != null ? [visits ? 'Paradas' : 'Leituras', nf(l.reads)] : l.missing != null ? ['Ainda sem ler', bytes(l.missing)] : ['Feito', `${size(l.done)} de ${size(l.total)}`], ...(l.solid != null ? [['Lidas no prato', `${nf(l.solid)} de ${nf(l.reads)}`]] : [])
  ].map(([k, x]) => { const e = el('div'); e.append(el('dt', k), el('dd', x)); return e; }));
  const c = $('graph').getContext('2d'), W = 1000, H = 260, base = 226, top = 22;
  const points = s.graph.map((p, i) => p?.n ? [i * W / (slices - 1), p.sum / p.n, i] : null).filter(Boolean);
  const aim = s.aim?.mapped && l.phase !== 1 && l.rhythm ? s.aim.curve : null;
  const max = Math.max(...points.map(p => p[1]), ...(aim ?? []), 1) * 1.1, y = v => base - (base - top) * v / max;
  c.clearRect(0, 0, W, H); c.strokeStyle = '#1f2945'; c.lineWidth = 2; c.fillStyle = '#93a1c4'; c.font = '22px "Segoe UI"';
  for (const v of [0, max / 2, max]) { c.beginPath(); c.moveTo(0, y(v)); c.lineTo(W, y(v)); c.stroke(); if (v) { c.textAlign = 'right'; c.fillText(speedText(v), W - 4, y(v) + 24); } }
  c.textAlign = 'left'; c.fillText(s.busy === 'copy' || l.reads != null || (l.missing != null && l.stage !== 'Copiando') ? 'Começo' : 'Início do disco', 0, H - 6); c.textAlign = 'right'; c.fillText('Final', W, H - 6);
  if (aim) { c.beginPath(); aim.forEach((v, i) => c[i ? 'lineTo' : 'moveTo'](i * W / 4, y(v))); c.setLineDash([14, 10]); c.strokeStyle = '#93a1c4'; c.lineWidth = 3; c.stroke(); c.setLineDash([]); c.textAlign = 'center'; c.fillText('- - esperado', W / 2, H - 6); }
  // Fatia que só teve área vazia fica sombreada, sem linha: ali não existe velocidade.
  c.fillStyle = '#93a1c41f'; s.graph.forEach((p, i) => { if (p && !p.n) c.fillRect((i - .5) * W / (slices - 1), top, W / (slices - 1), base - top); });
  if (!points.length) return;
  const gap = i => { for (let k = points[i - 1][2] + 1; k < points[i][2]; k++) if (s.graph[k]) return true; return false; }, runs = [];
  points.forEach((p, i) => { if (!i || gap(i)) runs.push([]); runs.at(-1).push(p); });
  c.beginPath(); for (const run of runs) { run.forEach(([x, v], i) => c[i ? 'lineTo' : 'moveTo'](x, y(v))); }
  c.strokeStyle = '#19e3ff'; c.lineWidth = 5; c.lineJoin = 'round'; c.shadowColor = '#19e3ff'; c.shadowBlur = 14; c.stroke(); c.shadowBlur = 0;
  c.fillStyle = '#19e3ff'; for (const run of runs) if (run.length === 1) { c.beginPath(); c.arc(run[0][0], y(run[0][1]), 6, 0, 7); c.fill(); }
  const [x, v] = points.at(-1); c.fillStyle = '#19e3ff1f';
  for (const run of runs) { c.beginPath(); c.moveTo(run[0][0], base); for (const [x, v] of run) c.lineTo(x, y(v)); c.lineTo(run.at(-1)[0], base); c.closePath(); c.fill(); }
  c.beginPath(); c.arc(Math.min(W - 9, Math.max(9, x)), y(v), 9, 0, 7); c.fillStyle = '#eef4ff'; c.fill();
}

// O app não escuta o disco: quando ele trava demais, pede pra pessoa escutar. Pergunta de novo só se piorar muito.
function drawKnock(s) {
  const n = s.live?.hangs ?? 0, d = disks.find(x => x.id === current), kind = s.report?.disk.kind ?? d?.kind;
  const ask = kind === 'hdd' && !s.pause && n >= (s.heard ? s.heard * 4 : 3);
  if (ask && $('knock').hidden) chime('cuidado');
  $('knock').hidden = !ask; if (!ask) return;
  const text = `Travou ${nf(n)} vezes por mais de 2 segundos, sem outro programa disputando. Encoste o ouvido no disco, sem mexer nele: tem um estalo repetido, tipo "clec, clec"?`;
  if ($('knockText').textContent !== text) $('knockText').textContent = text;
}
for (const [id, yes] of [['knockYes', true], ['knockNo', false]]) $(id).onclick = () => {
  const s = of(current); s.heard = s.live?.hangs || 1; $('knock').hidden = true; post({ cmd: 'heard', id: current, yes });
  if (yes) { s.stage = 'Parando'; drawView(); }
};
function drawRhythm(s) {
  const r = s.pause ? null : s.live?.rhythm; $('rhythm').hidden = !r; if (!r) return;
  $('rhythm').className = r.level; $('rhythmNow').textContent = r.percent < 0 ? '–' : Math.min(r.percent, 100) + '%';
  if ($('rhythmTitle').textContent !== r.title) $('rhythmTitle').textContent = r.title;
  $('rhythmText').textContent = r.text;
}
function drawPause(s) {
  const p = s.pause, c = s.heat?.c; $('pause').hidden = !p; $('verdict').classList.toggle('paused', !!p); if (!p) return;
  $('pauseText').textContent = c == null ? 'Perdi a leitura da temperatura. Confira se o disco esfriou e clique em continuar.'
    : `Está com ${c} °C. Quando baixar pra ${p.resumeAt} °C, continuo sozinho de onde parei. Coloque um ventilador soprando no disco.`;
}
$('pauseGo').onclick = () => post({ cmd: 'heatGo', id: current });
function drawHeat(s) {
  const h = s.heat, box = $('heat'); box.hidden = !h; if (!h) return;
  box.className = h.c == null ? 'off' : h.level;
  $('heatNow').textContent = h.c == null ? '– °C' : h.c + ' °C';
  $('heatTitle').textContent = h.c == null ? 'Sem leitura de temperatura' : { normal: 'Temperatura normal', quente: 'Quente demais', critico: 'Perigo: muito quente' }[h.level];
  $('heatText').textContent = s.pause && h.c != null ? 'Parado, esfriando.' : h.c == null ? 'O disco ou o adaptador não está informando.' : { normal: `Máxima até agora: ${h.max} °C`, quente: 'Coloque um ventilador soprando no disco.', critico: 'Ventile agora ou clique em Parar e deixe esfriar.' }[h.level];
  $('heatGraph').replaceChildren(...(h.points.length ? [heatChart(h.points, h.limit, 'Agora')] : []));
}

function drawProgress(s) {
  const live = !!s.live;
  if (live && $('live').hidden) drawHeat(s);
  $('live').hidden = !live; $('verdict').classList.toggle('live', live); if (!live) $('verdict').classList.remove('paused');
  if (live) { drawLive(s); return; }
  $('stageName').textContent = s.stage;
  $('headline').textContent = Math.round(s.pct) + '%';
  $('bar').firstElementChild.style.transform = `scaleX(${s.pct / 100})`;
}

const pctText = x => nf(Math.floor(x.pct * 10) / 10, 1) + '%';

function drawView() {
  const d = disks.find(x => x.id === current);
  for (const x of disks) updateItem(x.id);
  $('past').hidden = !viewing; $('empty').hidden = !!d || viewing; $('view').hidden = !d || viewing;
  if (!d || viewing) { showTip(); return; }
  const s = of(d.id), r = s.report, v = r?.verdict;
  $('kind').replaceChildren(kindBadge(d));
  $('name').textContent = s.nick || (r?.smart?.model ?? d.model);
  $('nick').textContent = s.nick ? 'Trocar apelido' : 'Dar apelido'; $('nick').disabled = !s.nick && !serialOf(r);
  $('nick').title = !$('nick').disabled ? '' : r ? 'Não consegui ler o serial desse disco, então não dá pra lembrar o apelido' : 'Analise o disco primeiro, pra eu ler o serial dele';
  $('meta').textContent = [s.nick && (r?.smart?.model ?? d.model), size(d.size), d.bus, 'serial ' + (r?.smart?.serial ?? (d.serial || 'não informado'))].filter(Boolean).join(' · ');
  $('go').textContent = s.busy ? 'Parar' : r ? 'Analisar de novo' : 'Analisar';
  $('go').classList.toggle('stop', !!s.busy); drawGo(s);
  const copy = isCopy(d), part = d.copy && !d.copy.done;
  if (copy && !s.busy) $('go').textContent = 'Recuperar arquivos';
  if (copy) $('meta').textContent = [size(d.size), d.copy.path].join(' · ');
  // Antes de analisar, o resgate fica no topo: disco morrendo não pode gastar leitura com análise.
  const home = copy ? $('headSlot') : $('imageSlot'); if ($('image').parentNode !== home) home === $('headSlot') ? home.prepend($('image')) : home.querySelector('p').before($('image'));
  $('nick').hidden = copy; $('image').hidden = d.isSystem || (!!s.busy && home === $('headSlot')); $('image').disabled = !!s.busy || (!admin && !copy);
  $('image').textContent = copy ? 'Tirar da lista' : part ? `Continuar cópia (${pctText(d.copy)})` : 'Salvar disco morrendo';
  $('image').title = copy ? 'Os arquivos da cópia continuam na pasta' : !admin ? 'Abra o app como administrador' : 'Pra disco morrendo: copia tudo pra um arquivo em outro disco, sem analisar antes';
  const red = 'Bloqueado: o disco está em vermelho e pode falhar no meio';
  $('pdf').disabled = !!s.busy || !r;
  $('write').disabled = !!s.busy || copy || v?.level === 'ruim' || !d.letters.length;
  $('write').title = v?.level === 'ruim' ? 'Bloqueado: gravar pode terminar de matar um disco ruim'
    : !d.letters.length ? 'O disco não tem partição com letra no Windows' : 'Cria um arquivo temporário de até 2 GB e apaga no final';
  $('read').disabled = !!s.busy || copy || !admin;
  $('read').title = !admin ? 'Abra o app como administrador' : 'Lê o disco inteiro sem apagar nada';
  drawWaiting(s);
  $('quick').disabled = $('read').disabled; $('quick').title = !admin ? $('read').title : 'Em até 5 ou 10 minutos, grava e lê de volta um bloco grande em cada 5% do disco';
  $('stable').disabled = $('read').disabled; $('stable').title = !admin ? $('read').title : 'Procura mau contato no cabo ou no adaptador, sem apagar nada';
  $('self').disabled = $('read').disabled || (!!r && !r.smart); $('self').title = !admin ? $('read').title : r && !r.smart ? 'O adaptador não deixa falar com o SMART do disco' : 'O disco se testa por dentro, sem apagar nada';
  $('rescue').disabled = $('read').disabled || d.isSystem; $('rescue').textContent = s.rescue && !s.busy ? `Continuar cópia pro outro disco (${pctText(s.rescue)})` : 'Copiar pra outro disco';
  $('rescue').title = d.isSystem ? 'O disco do Windows está em uso. Ligue ele em outro PC pra resgatar' : !admin ? $('read').title : 'Copia o que der pra outro disco, pulando os defeitos';
  $('recover').disabled = $('read').disabled; $('recover').title = !admin ? $('read').title : 'Procura arquivos em disco RAW ou estragado, só lendo';
  $('alien').disabled = !!s.busy || !admin; $('alien').title = !admin ? $('read').title : 'Abre pastas que o Windows não enxerga: copia pro PC e traz do PC';
  $('iso').disabled = !!s.busy || !admin || d.isSystem || v?.level === 'ruim'; $('iso').title = d.isSystem ? 'Não faço isso no disco do Windows' : v?.level === 'ruim' ? red : !admin ? $('read').title : 'Grava a imagem do Windows ou do Linux pra instalar em outro PC. Apaga tudo';
  $('prepare').disabled = !!s.busy || copy || !admin || d.isSystem || !!d.letters.length || v?.level === 'ruim';
  $('prepare').title = d.isSystem ? 'O disco do Windows já está em uso' : d.letters.length ? 'Já tem partição e letra. Pra refazer, apague antes' : !admin ? 'Abra o app como administrador'
    : v?.level === 'ruim' ? 'Bloqueado: disco em vermelho pode perder seus arquivos' : 'Cria a partição e formata, só em disco limpo';
  $('revive').disabled = $('read').disabled || d.isSystem; $('revive').title = d.isSystem ? 'Não mexo no disco do Windows' : !admin ? $('read').title : 'Tenta usar um disco com defeito por mais um tempo, longe dos pontos ruins';
  $('left').disabled = $('read').disabled || d.isSystem; $('left').title = d.isSystem ? 'O disco do Windows está em uso' : !admin ? $('read').title : 'Vê se um programa de recuperação ainda acharia arquivos aqui';
  $('certificate').disabled = $('pdf').disabled || !s.rows.some(h => h.certificate); $('certificate').title = $('certificate').disabled ? 'Sai depois de um zeramento completo que passou na conferência' : 'PDF com a prova do último zeramento completo';
  $('capacity').disabled = $('write').disabled || d.isSystem;
  $('capacity').title = d.isSystem ? 'Não faço esse teste no disco do Windows' : $('write').disabled ? $('write').title : 'Confere se o disco guarda mesmo o tamanho que promete';
  $('read').textContent = s.reading && !s.busy ? `Continuar teste (${pctText(s.reading)})` : 'Teste completo (só leitura)';
  $('erase').textContent = s.resume && !s.busy ? `Continuar zerando (${pctText(s.resume)})` : 'Apagar disco inteiro';
  $('erase').disabled = !!s.busy || copy || d.isSystem || !admin || [...state.values()].some(x => x.busy === 'erase' || x.busy === 'rescue');
  const wiping = disks.find(x => x.id !== d.id && ['erase', 'rescue'].includes(of(x.id).busy)); $('erase').title = d.isSystem ? 'O disco do Windows nunca pode ser apagado' : !admin ? 'Abra o app como administrador' : wiping ? `Apago um disco por vez. Espere o ${of(wiping.id).nick || wiping.model} terminar` : 'Apaga dados e partições do disco inteiro';
  $('wrong').disabled = $('label').disabled = $('pdf').disabled; $('laudo').disabled = $('pdf').disabled || !r?.audit; $('laudo').title = r?.audit ? 'PDF com o resultado da Auditoria com laudo' : 'Sai depois da Auditoria com laudo';
  $('more').hidden = !!s.busy; $('audit').hidden = copy || !!s.busy; $('audit').disabled = !admin; $('audit').title = !admin ? 'Abra o app como administrador' : 'O teste mais confiável em até 1 hora, com laudo';
  const pen = isPen(d, r);
  $('flash').disabled = $('fixFlash').disabled = !!s.busy || !admin || d.isSystem; $('flash').title = !admin ? 'Abra o app como administrador' : 'Vê se é falso, se grava bem e qual a velocidade. Apaga tudo e já deixa formatado';
  $('kit').disabled = !!s.busy || !admin || d.isSystem || s.report?.verdict.level === 'ruim'; $('kit').title = d.isSystem ? 'Não faço isso no disco do Windows' : v?.level === 'ruim' ? red : !admin ? 'Abra o app como administrador' : 'Pra PlayStation, Xbox, TV, carro ou Linux. Apaga tudo';
  $('fixFlash').title = !admin ? $('flash').title : 'Pra pendrive que o Windows não abre ou não formata. Apaga tudo';
  for (const x of ['self', 'revive', 'prepare']) $(x).parentNode.hidden = pen; for (const x of ['flash', 'fixFlash']) $(x).parentNode.hidden = !pen;
  if (pen) { $('audit').hidden = true; if (d.flash && !d.isSystem && d.letters.length) { $('capacity').disabled = !!s.busy; $('capacity').title = 'Enche o espaço livre e confere, sem apagar o que tem. Precisa estar quase vazio'; } }
  for (const x of ['copyTry']) { $(x).disabled = !!s.busy || !admin || d.isSystem || !d.letters.length || (v?.level === 'ruim' && !pen); $(x).title = !admin ? 'Abra o app como administrador' : d.isSystem ? 'Não faço isso no disco do Windows' : v?.level === 'ruim' && !pen ? red : !d.letters.length ? 'Ele precisa aparecer no Explorador. Prepare ou formate antes' : 'Copia seus arquivos e lê de volta pra ver se chegaram iguais. Não apaga nada'; }
  drawDrops(s);
  drawTabs(d, s, copy);
  say($('messageText'), s.message); $('message').classList.toggle('good', !!s.good); $('report1').hidden = !s.failed; $('message').hidden = !s.message;

  const box = $('verdict');
  box.className = 'verdict ' + (v && !s.busy ? tones[v.level] : '');
  $('live').hidden = true;
  $('stage').classList.toggle('working', !!s.busy);
  $('bar').hidden = !s.busy; $('scores').hidden = $('lifeText').hidden = !v || !!s.busy;
  $('advice').textContent = '';
  if (s.busy) { drawProgress(s); if (s.then) $('advice').textContent = `Antes, uma olhada rápida na saúde, só lendo. Depois eu abro ${$(s.then.id).textContent}.`; }
  else if (v) {
    $('stageName').textContent = 'Resultado de ' + date(r.when); $('headline').textContent = v.headline; say($('advice'), v.advice);
    $('score').textContent = v.score ?? '–'; $('lifeBox').hidden = v.lifePercent == null; $('life').textContent = v.lifePercent + '%';
    const pace = r.speedScore?.overall ?? r.speedScore?.points; $('paceBox').hidden = pace == null; $('paceScore').textContent = pace; $('paceScore').className = pace >= 80 ? 'good' : pace >= 20 ? 'care' : 'bad';
    $('lifeText').textContent = v.lifeText ?? '';
    if (s.fresh) { s.fresh = false; void box.offsetWidth; box.classList.add('reveal'); }
  } else {
    $('stageName').textContent = copy ? 'Cópia de resgate' : 'Pronto'; $('headline').textContent = copy ? pctText(d.copy) + ' copiado' : 'Bora analisar?';
    $('advice').textContent = copy ? (part ? 'Ainda não terminou. Pra continuar, ligue o disco original e escolha ele na lista.' : d.copy.pct < 100 ? 'O resto não leu.' : 'Está completa.') + ' Os arquivos saem daqui, sem o disco original.'
      : 'Leio a saúde, a superfície e a velocidade. A análise não grava nada no disco.';
  }

  if (r) drawReport(r, s);
  drawNext(d, s, r); updateItem(d.id); drawParts(d, s); showTip();
}

/* Uma parte por vez: resultado, testes, arquivos, apagar e histórico. Trabalhando, só o andamento aparece. */
let tab = 'result';
const isPen = d => !!d.flash; // HD em adaptador que esconde a saúde não é pendrive: o teste de pendrive apagaria tudo
function drawTabs(d, s, copy) {
  const mine = s.busy === 'parts', off = copy || (!!s.busy && !mine), now = mine ? 'parts' : off ? 'result' : tab;
  $('tabs').hidden = off; $('stage').hidden = now !== 'result';
  for (const b of $('tabs').children) { const on = b.dataset.tab === now; b.setAttribute('aria-selected', on); b.disabled = mine && !on; b.tabIndex = on ? 0 : -1; }
  for (const x of document.querySelectorAll('[data-panel]')) x.hidden = off || x.dataset.panel !== now || (now === 'result' && !s.report);
  for (const b of document.querySelectorAll('.tool > button')) { say(b.nextElementSibling, b.title); b.parentNode.classList.toggle('off', b.disabled); }
  $('smartBox').hidden = !s.report?.smart; $('pastNone').hidden = !!s.report; if (!s.report) $('historyBox').hidden = true;
}
for (const b of $('tabs').children) b.onclick = () => { tab = b.dataset.tab; drawView(); document.querySelector('main').scrollTop = 0; };
$('tabs').onkeydown = e => { const list = [...$('tabs').children].filter(x => !x.hidden), step = { ArrowRight: 1, ArrowLeft: -1 }[e.key]; if (!step) return; const b = list.at((list.findIndex(x => x.dataset.tab === tab) + step) % list.length); b.click(); b.focus(); };

const outcomes = { aprovado: 'good', ressalvas: 'care', reprovado: 'bad', inconclusivo: 'unknown' };
function drawAudit(r) {
  const a = r.audit; $('auditCard').hidden = !a; if (!a) return;
  $('auditCard').className = 'card ' + outcomes[a.outcome]; $('auditTitle').textContent = a.title; $('auditWhen').textContent = `Auditoria com laudo, ${date(a.when)}, ${nf(Math.max(1, a.minutes))} min`;
  say($('auditText'), a.text); $('auditSteps').replaceChildren(...auditSteps(a));
}
function drawCulprit(r) {
  const c = r.culprit; $('culprit').hidden = !c; if (!c) return;
  const sure = { suspeito: 'Suspeita', provavel: 'Provável', confirmado: 'Confirmado' }[c.sure];
  $('culprit').className = 'card ' + (c.sure === 'confirmado' ? 'bad' : 'care');
  $('culpritTitle').textContent = c.who === 'disco' ? `${sure}: o defeito é do disco` : c.who === 'ligacao' ? `${sure}: é o cabo, a porta ou a energia` : 'Ainda não dá pra saber se é o disco ou o cabo';
  for (const [id, list] of [['culpritDisk', c.disk], ['culpritLink', c.link]]) $(id).replaceChildren(...(list.length ? list : ['Nada até agora.']).map(x => el('li', x)));
  say($('culpritNext'), c.next); $('swap').hidden = !c.ask;
}
$('swap').onclick = () => {
  const r = of(current).report, w = r.culprit.witness; asking = current;
  $('swapMoved').checked = !!r.swapped; $('swapGood').checked = !!r.goodThere;
  $('swapGoodText').textContent = w ? `Vi que o ${w} passou limpo nesses dias. Foi no mesmo cabo, porta e energia em que este falhou?` : 'Com o mesmo cabo, porta e energia em que este falhava, no Teste rápido.';
  $('swapBox').showModal();
};
$('swapNo').onclick = () => $('swapBox').close();
$('swapYes').onclick = () => { $('swapBox').close(); post({ cmd: 'swap', id: asking, moved: $('swapMoved').checked, good: $('swapGood').checked }); };
$('audit').onclick = () => {
  asking = current; const d = disks.find(x => x.id === asking);
  $('auditDisk').textContent = about(asking);
  $('auditWrite').textContent = d.isSystem ? 'É o disco do Windows: só leio, não gravo nada.' : d.letters.length ? 'Tem partição, então só leio: seus arquivos ficam como estão. Pra testar a gravação também, o disco precisa estar zerado.' : 'Sem partição: se estiver limpo, também gravo dados de teste, confiro e devolvo como estava.';
  $('auditBox').showModal();
};
$('auditNo').onclick = () => $('auditBox').close();
$('auditYes').onclick = () => { $('auditBox').close(); const s = of(asking); Object.assign(s, { cells: [], total: 400, auditing: false }); begin(asking, 'audit', 'Analisando antes de começar'); post({ cmd: 'audit', id: asking }); };
$('laudo').onclick = () => post({ cmd: 'laudo', id: current });

function drawReport(r, s) {
  drawAudit(r); drawCulprit(r);
  const items = metricItems(r);
  $('metrics').hidden = !items.length;
  $('metrics').replaceChildren(...items);
  $('reasons').replaceChildren(...reasonItems(r.verdict.reasons)); r.verdict.reasons.forEach((x, i) => say($('reasons').children[i].lastChild, x.text));
  $('speed').replaceChildren(...partItems(r), ...speedItems(r), ...twoWayItems(r));
  $('heatBox').hidden = !r.thermal; $('heatDone').replaceChildren(...heatItems(r));
  $('notes').replaceChildren(...r.notes.map(n => { const e = el('li'); say(e, n); return e; }));
  $('attrs').replaceChildren(...attrRows(r));
  $('historyBox').hidden = !s.rows.length;
  $('changes').replaceChildren(...(s.changes.length ? reasonItems(s.changes) : [el('li', 'Primeira análise desse disco. Na próxima, eu comparo com esta.')]));
  $('rows').replaceChildren(historyTable(s.rows));
}

function historyTable(rows, key) {
  const box = el('div', null, 'scroll'), table = el('table'), head = el('tr'), body = el('tbody'), top = el('thead');
  for (const x of ['Data', 'Resultado', 'Nota', 'Vida', 'Remapeados', 'Instáveis', 'Leitura MB/s', 'Gravação MB/s']) head.append(el('th', x));
  if (key) head.append(el('th', 'Relatório'));
  body.append(...rows.map(h => {
    const t = historyRow(h);
    if (key) { const c = el('td'), b = el('button', 'Salvar PDF', 'link'); b.onclick = () => savePdf({ key, when: h.when }); const e = el('button', 'Etiqueta', 'link'); e.onclick = () => askLabels({ key, when: h.when }); c.append(b, ' ', e); t.append(c); }
    return t;
  }));
  top.append(head); table.append(top, body); box.append(table); return box;
}

function drawPast() {
  const q = $('search').value.trim().toLowerCase();
  const list = past.filter(d => ((pastNicks[d.key] ?? '') + ' ' + d.model + ' ' + d.serial).toLowerCase().includes(q));
  $('pastList').replaceChildren(...(list.length ? list.map(d => {
    const e = el('section', null, 'past'); const nick = pastNicks[d.key], b = el('button', nick ? 'Trocar apelido' : 'Dar apelido', 'link'), p = el('p', `${nick ? d.model + ' · ' : ''}${size(d.size)} · serial ${d.serial} `);
    b.onclick = () => openNick({ key: d.key }, nick, `${d.model}, serial ${d.serial}`); p.append(b); if (d.rows.some(h => h.certificate)) { const c = el('button', 'Certificado', 'link'); c.onclick = () => savePdf({ key: d.key }, 'certificate'); p.append(' ', c); }
    e.append(el('h4', nick || d.model), p, historyTable(d.rows, d.key)); return e;
  }) : [el('p', past.length ? 'Nenhum disco com esse apelido, modelo ou serial.' : 'Nada por aqui ainda. Analise um disco e ele entra no histórico.')]));
}

/* Relato: a prévia mostra exatamente o texto que vai pro GitHub */
let draft = { title: '', body: '' }, aboutVerdict = false;
const fullText = () => draft.body + ($('comment').value.trim() ? '\n\n### Comentário\n' + $('comment').value.trim() : '');
const note = text => { $('feedbackNote').textContent = text; $('feedbackNote').hidden = !text; };
function openFeedback(verdict) {
  aboutVerdict = verdict; draft = { title: '', body: '' }; $('comment').value = ''; note('');
  for (const x of document.getElementsByName('says')) x.checked = false;
  $('feedbackTitle').textContent = verdict ? 'O veredito está errado?' : 'Relatar um problema'; $('saysBox').hidden = !verdict;
  drawPreview(); $('feedbackBox').showModal();
  if (!verdict) askFeedback();
}
function askFeedback() {
  const says = aboutVerdict ? document.querySelector('[name=says]:checked')?.value : null;
  post({ cmd: 'feedback', ...(current && { id: current }), ...(says && { says }) });
}
function drawPreview() {
  $('preview').textContent = draft.title ? draft.title + '\n\n' + fullText() : aboutVerdict ? 'Escolha uma opção acima pra ver o texto.' : 'Montando o texto…';
  $('feedbackYes').disabled = $('feedbackCopy').disabled = !draft.title;
}
function showError(text) { $('saved').hidden = false; $('saved').className = 'fail'; $('savedText').textContent = text; $('openPdf').hidden = $('showPdf').hidden = true; }
window.addEventListener('error', e => { post({ cmd: 'screenError', text: `${e.message} (${e.filename.split('/').pop()}:${e.lineno})` }); showError('Deu um erro na tela. Use "Relatar problema" pra enviar.'); });

let sound = true, audio;
function setSound(on) { sound = on; $('sound').textContent = on ? 'Som ligado' : 'Som desligado'; $('sound').setAttribute('aria-pressed', on); }
function chime(level) { // sobe = bom, repete = cuidado, desce = ruim
  if (!sound) return;
  audio ??= new AudioContext(); audio.resume();
  const notes = { bom: [523, 659, 784], cuidado: [523, 523], ruim: [330, 247, 165], calor: [988, 740, 988, 740], desconhecido: [440] }[level];
  notes.forEach((f, i) => {
    const o = audio.createOscillator(), v = audio.createGain(), t = audio.currentTime + i * .17;
    o.type = level === 'ruim' ? 'sawtooth' : 'sine'; o.frequency.value = f;
    v.gain.setValueAtTime(0, t); v.gain.linearRampToValueAtTime(level === 'ruim' ? .1 : .2, t + .02); v.gain.exponentialRampToValueAtTime(.001, t + .32);
    o.connect(v).connect(audio.destination); o.start(t); o.stop(t + .34);
  });
}

function showPast(on) {
  viewing = on; $('history').setAttribute('aria-pressed', on);
  if (on) post({ cmd: 'history' });
  drawView();
}

function savePdf(what, cmd = 'pdf') {
  $('saved').hidden = false; $('saved').className = ''; $('savedText').textContent = cmd === 'labels' ? 'Preparando as etiquetas…' : 'Gerando o PDF…';
  $('openPdf').hidden = $('showPdf').hidden = true;
  document.querySelector('main').scrollTop = 0;
  post({ cmd, ...what });
}

/* O desenho do disco é o próprio mapa: cada pedaço aceso é um ponto que foi lido. */
const canvas = $('map'), g = canvas.getContext('2d'), still = matchMedia('(prefers-reduced-motion: reduce)');
function frame(now) {
  requestAnimationFrame(frame);
  const d = disks.find(x => x.id === current); if (!d || viewing || document.hidden || $('stage').hidden) return;
  const s = of(d.id), t = still.matches ? 0 : now / 1000, hdd = (s.report?.disk.kind ?? d.kind) === 'hdd';
  const v = s.report && !s.busy ? s.report.verdict.level : null;
  const tone = { bom: '#2bff9e', cuidado: '#ffc02e', ruim: '#ff4766', desconhecido: '#93a1c4' }[s.busy && s.pause ? 'cuidado' : v] ?? '#19e3ff';
  g.clearRect(0, 0, 840, 840); g.save(); g.translate(420, 420);
  hdd ? platter(s, t, now, tone) : chip(s, t, now, tone);
  g.restore();
}
function paint(c, now, idle) {
  if (!c) { g.fillStyle = idle; g.shadowBlur = 0; g.globalAlpha = 1; return; }
  const age = still.matches ? 1 : Math.min(1, (now - c.at) / 700);
  g.fillStyle = age < .25 ? '#ffffff' : colors[c.state];
  g.globalAlpha = c.state === 'ok' ? 1 - age * .45 : 1;
}
function platter(s, t, now, tone) {
  const rings = 8, per = Math.ceil(s.total / rings), step = Math.PI * 2 / per;
  g.save(); g.rotate(t * (s.pause ? 0 : s.busy ? .9 : .12));
  for (let i = 0; i < s.total; i++) {
    const r = 372 - Math.floor(i / per) * 31, a = (i % per) * step;
    paint(s.cells[i], now, '#18213a');
    g.beginPath(); g.arc(0, 0, r, a, a + step * .8); g.arc(0, 0, r - 23, a + step * .8, a, true); g.fill();
  }
  g.restore(); g.globalAlpha = 1;
  g.lineWidth = 5; g.strokeStyle = tone; g.shadowColor = tone; g.shadowBlur = 26;
  g.beginPath(); g.arc(0, 0, 392, 0, 7); g.stroke();
  g.beginPath(); g.arc(0, 0, 112, 0, 7); g.fillStyle = '#0e1220'; g.fill(); g.stroke(); s.busy ? percent(s, tone) : pulse(t, tone, 74);
  if (s.busy) { // braço de leitura acompanha a posição do teste
    const r = 415 - (s.pct / 100) * 245;
    g.strokeStyle = '#eef4ff'; g.lineWidth = 9; g.lineCap = 'round'; g.shadowColor = '#19e3ff';
    g.beginPath(); g.moveTo(385, 385); g.lineTo(r * .72, r * .5); g.stroke();
    g.beginPath(); g.arc(r * .72, r * .5, 13, 0, 7); g.fillStyle = '#19e3ff'; g.fill();
  }
  g.shadowBlur = 0;
}
function chip(s, t, now, tone) {
  g.strokeStyle = tone; g.lineWidth = 5; g.shadowColor = tone; g.shadowBlur = 24;
  g.beginPath(); g.roundRect(-330, -330, 660, 660, 26); g.stroke(); g.shadowBlur = 0;
  for (let i = 0; i < 14; i++) for (let side = 0; side < 4; side++) { // terminais com um sinal correndo
    g.save(); g.rotate(side * Math.PI / 2);
    g.globalAlpha = s.busy ? .3 + .7 * Math.max(0, Math.sin(t * 7 - i * .55 - side * 1.6)) : .4;
    g.fillStyle = tone; g.fillRect(-300 + i * 44, -386, 26, 40); g.restore();
  }
  g.globalAlpha = 1;
  // 30 x 30 menos o miolo de 10 x 10 = 800 células: exatamente uma por ponto testado
  for (let n = 0, i = 0; n < 900; n++) {
    const x = n % 30, y = Math.floor(n / 30);
    if (x > 9 && x < 20 && y > 9 && y < 20) continue;
    paint(s.cells[i++], now, '#18213a');
    g.fillRect(-314 + x * 21, -314 + y * 21, 17, 17);
  }
  g.globalAlpha = 1; s.busy ? percent(s, tone) : pulse(t, tone, 70);
}
function percent(s, tone) { // no meio do desenho: o que está rodando e quanto já foi
  const name = s.pause ? 'PAUSADO' : s.live ? { Zerando: 'ZERANDO', 'Copiando seus arquivos': 'COPIANDO', 'Conferindo a cópia': 'CONFERINDO', Conferindo: 'CONFERINDO', Gravando: 'GRAVANDO', 'Lendo tudo': 'LENDO', 'Testando a conexão': 'TESTANDO', 'Lendo e gravando': 'TESTANDO', 'Lendo pontos': 'TESTANDO', 'Gravando nos trechos': 'GRAVANDO', 'Lendo de volta': 'LENDO', 'Lendo nos trechos': 'LENDO', 'Varrendo o disco': 'VARRENDO', Copiando: 'RESGATANDO', 'Buscando arquivos': 'BUSCANDO', 'Procurando restos': 'PROCURANDO', Salvando: 'SALVANDO', 'Procurando capacidade falsa': 'PROCURANDO', 'Medindo a velocidade': 'MEDINDO', 'Voltando nos pulados': 'VOLTANDO', 'Insistindo nos difíceis': 'INSISTINDO', 'Copiando os arquivos': 'COPIANDO', 'Copiando o resto': 'COPIANDO' }[s.live.stage] ?? 'GRAVAÇÃO' : { write: 'GRAVAÇÃO', audit: 'AUDITORIA', read: 'PREPARANDO', stable: 'PREPARANDO', quick: 'PREPARANDO', rescue: 'PREPARANDO', recover: 'PROCURANDO', target: 'RECEBENDO', self: 'TESTANDO', image: 'COPIANDO', prepare: { Soltando: 'SOLTANDO', Destravando: 'PREPARANDO', Limpando: 'PREPARANDO', 'Preparando o disco': 'PREPARANDO' }[s.stage] ?? 'FORMATANDO', flash: 'PREPARANDO', left: 'PREPARANDO', copy: s.stage.startsWith('Contando') ? 'CONTANDO' : 'ANALISANDO', parts: 'TRABALHANDO', revive: 'REGRAVANDO', capacity: 'PREPARANDO', erase: s.pct ? 'ANALISANDO' : 'PREPARANDO' }[s.busy] ?? 'ANALISANDO';
  g.textAlign = 'center'; g.textBaseline = 'alphabetic'; g.shadowColor = tone; g.shadowBlur = 18; g.fillStyle = '#ffffff';
  g.font = '700 82px Bahnschrift, "Segoe UI", sans-serif'; g.fillText(Math.floor(s.pct) + '%', 0, 24);
  g.shadowBlur = 0; g.fillStyle = tone; g.font = '600 25px Bahnschrift, "Segoe UI", sans-serif'; g.fillText(name, 0, 62);
  if (s.live?.part) { g.fillStyle = '#ffffff'; g.font = '600 19px Bahnschrift, "Segoe UI", sans-serif'; g.fillText(`ETAPA ${s.live.part.replace(' de ', '/')}`, 0, 88); }
  if (s.live?.step) { g.fillStyle = '#ffffff'; g.font = '600 19px Bahnschrift, "Segoe UI", sans-serif'; g.fillText(`ETAPA ${s.live.step}/2`, 0, 88); }
  if (s.live?.phase) { g.fillStyle = '#ffffff'; g.font = '600 19px Bahnschrift, "Segoe UI", sans-serif'; g.fillText(`ESTÁGIO ${s.live.phase}/2`, 0, 88); }
}
function pulse(t, tone, w) {
  const beat = [[-1, 0], [-.45, 0], [-.25, -.55], [.05, .6], [.3, -.3], [.42, 0], [1, 0]];
  g.strokeStyle = tone; g.lineWidth = 7; g.lineCap = g.lineJoin = 'round'; g.shadowColor = tone; g.shadowBlur = 20;
  const k = 1 + .06 * Math.sin(t * 2);
  g.beginPath(); beat.forEach(([x, y], n) => g[n ? 'lineTo' : 'moveTo'](x * w, y * w * k)); g.stroke(); g.shadowBlur = 0;
}

$('go').onclick = () => of(current).busy === 'target' ? of(current).by && (current = of(current).by, drawView()) : of(current).busy ? post({ cmd: 'cancel', id: current }) : isCopy(disks.find(d => d.id === current)) ? $('recover').onclick() : analyze(current);
$('write').onclick = () => { const s = of(current); Object.assign(s, { busy: 'write', heat: null, pause: null, pct: 0, live: null, stage: 'Testando a gravação', message: '' }); updateItem(current); drawView(); post({ cmd: 'write', id: current }); };
$('all').onclick = () => disks.filter(d => !isCopy(d)).forEach(d => analyze(d.id));
$('pdf').onclick = () => savePdf({ id: current });
$('label').onclick = () => askLabels({ id: current });
$('labelMany').onclick = () => askLabels(null);

// Etiquetas: os discos conectados e a última análise de cada disco do histórico, sem repetir
let labelWant = null, labelItems = [];
const askLabels = want => { labelWant = want; post({ cmd: 'labelSetup' }); };
function analyses(m, want) { // os discos ligados e a última análise de cada disco do histórico
  const list = [], add = (item, name, sub, level, on) => list.push({ item, name, sub, level, on });
  const seen = new Set();
  for (const d of disks) {
    const r = of(d.id).report; if (!r) continue;
    const model = r.smart?.model ?? d.model, serial = serialOf(r);
    if (serial) seen.add(model + '|' + serial);
    if (want?.key && past.some(p => p.key === want.key && p.model === model && p.serial === serial)) continue; // pediu uma análise antiga desse disco
    add({ id: d.id }, of(d.id).nick || model, `${size(d.size)} · ${serial ?? 'sem serial'} · conectado`, r.verdict.level, want?.id === d.id);
  }
  for (const p of m.disks) {
    const asked = want?.key === p.key; if (seen.has(p.model + '|' + p.serial) && !asked) continue;
    const row = asked ? p.rows.find(x => x.when === want.when) ?? p.rows[0] : p.rows[0];
    add({ key: p.key, when: row.when }, m.nicks[p.key] || p.model, `${size(p.size)} · ${p.serial} · ${date(row.when)}`, row.level, asked);
  }
  return list.sort((a, b) => b.on - a.on);
}
function openLabels(m) {
  labelItems = analyses(m, labelWant);
  $('labelList').replaceChildren(...labelItems.map(x => {
    const l = el('label'), i = el('input'), t = el('span'); i.type = 'checkbox'; i.checked = x.on; i.onchange = () => { x.on = i.checked; countLabels(); };
    t.append(el('b', x.name), el('small', x.sub)); l.append(i, t, el('span', levelNames[x.level], 'tag ' + tones[x.level])); return l;
  }));
  $('labelCopies').value = 1; $('labelPaper').value = m.paper;
  $('labelPrinter').replaceChildren(new Option('Salvar em PDF, sem imprimir', ''), ...m.printers.map(p => new Option(p, p)));
  $('labelPrinter').value = m.printers.includes(m.printer) ? m.printer : '';
  countLabels(); if (!$('labelBox').open) $('labelBox').showModal();
}
function countLabels() {
  const picked = labelItems.filter(x => x.on).length, copies = Math.floor(+$('labelCopies').value), good = copies >= 1 && copies <= 50, n = picked * copies;
  $('labelCount').textContent = !labelItems.length ? 'Analise um disco primeiro.' : !good ? 'Escolha de 1 a 50 cópias.' : n > 500 ? `${n} é demais. O máximo é 500 por vez.`
    : `${n} ${n === 1 ? 'etiqueta' : 'etiquetas'}` + ($('labelPaper').value === 'a4' && n ? ` em ${Math.ceil(n / 18)} ${n > 18 ? 'folhas' : 'folha'}` : '');
  $('labelAll').textContent = picked && picked === labelItems.length ? 'Desmarcar todos' : 'Marcar todos';
  $('labelYes').disabled = !good || !n || n > 500; $('labelYes').textContent = $('labelPrinter').value ? 'Imprimir' : 'Salvar PDF';
}
$('labelAll').onclick = () => { const on = !labelItems.every(x => x.on); [...$('labelList').querySelectorAll('input')].forEach((i, n) => { i.checked = labelItems[n].on = on; }); countLabels(); };
$('labelCopies').oninput = $('labelPaper').onchange = $('labelPrinter').onchange = countLabels;
$('labelNo').onclick = () => $('labelBox').close();
$('labelYes').onclick = () => { $('labelBox').close(); savePdf({ items: labelItems.filter(x => x.on).map(x => x.item), copies: Math.floor(+$('labelCopies').value), paper: $('labelPaper').value, printer: $('labelPrinter').value }, 'labels'); };
// Teste completo de leitura e preparo. Guarda o disco escolhido: a lista pode mudar com a janela aberta.
let asking = null;
const about = id => { const d = disks.find(x => x.id === id), r = of(id).report; return [of(id).nick, r?.smart?.model ?? d.model, size(d.size), 'serial ' + (r?.smart?.serial ?? (d.serial || 'não informado'))].filter(Boolean).join(' · '); };
function drawGo(s) { if (s.busy === 'target') { $('go').disabled = !s.by || !state.has(s.by); $('go').textContent = s.by ? 'Ver o trabalho' : 'Trabalhando'; $('go').classList.remove('stop'); return; } const on = s.busy === 'parts'; $('go').disabled = s.busy === 'prepare' || (on && !s.partLive && !(s.part?.run?.steps.length > 1)); if (on) $('go').textContent = s.partLive ? 'Parar' : $('go').disabled ? 'Trabalhando' : 'Parar depois desta'; }
function begin(id, busy, stage) { Object.assign(of(id), { busy, waiting: 0, waits: [], trace: null, aim: null, heard: 0, heat: null, pause: null, pct: 0, live: null, stage, message: '', failed: false, good: false }); updateItem(id); drawView(); }
$('read').onclick = () => {
  asking = current; const d = disks.find(x => x.id === asking), r = of(asking).report, real = r.speed.filter(p => solid(r, p)).map(p => p.mbps);
  const h = d.size / 1e6 / (real.length ? real.reduce((a, b) => a + b) / real.length : r.disk.kind === 'hdd' ? 130 : 400) / 3600 * (of(asking).reading ? 1 - of(asking).reading.pct / 100 : 1), p = of(asking).reading;
  $('readSaved').hidden = $('readAgain').hidden = !p; $('readYes').textContent = p ? 'Continuar' : 'Começar';
  if (p) $('readSaved').textContent = `Parou em ${pctText(p)}, em ${date(p.when)}. O mapa e o gráfico voltam junto.`;
  $('readDisk').textContent = about(asking); $('readBad').hidden = r.verdict.level !== 'ruim';
  $('readTime').textContent = 'Estimativa: ' + (h < 1 ? `uns ${Math.max(1, Math.round(h * 60))} minutos` : `umas ${nf(h, 1)} horas`) + '. Pode variar bastante.';
  $('readBox').showModal();
};
function drawWaiting(s) {
  const all = s.waits ?? [], on = !!s.busy && (s.waiting > 0 || all.length > 0); $('waiting').hidden = !on; if (!on) return;
  const past = all.length ? ` Já parou ${all.length} ${all.length === 1 ? 'vez' : 'vezes'}, e a maior durou ${nf(Math.round(Math.max(...all)))} s.` : '';
  $('waiting').textContent = (s.waiting > 0 ? `O disco não responde há ${nf(Math.round(s.waiting))} s. O app está esperando ele.` : 'O disco voltou a responder.') + past;
}
$('quick').onclick = () => post({ cmd: 'quickSetup', id: current });
function openQuick(m) {
  asking = m.id; const d = disks.find(x => x.id === asking), can = !m.why; if (!d) return;
  $('quickDisk').textContent = about(asking);
  const [write, read] = ['write', 'read'].map(v => document.querySelector(`[name=quickMode][value=${v}]`));
  write.disabled = !can; (can ? write : read).checked = true;
  say($('quickWrite'), can ? 'É o teste de verdade. Grava por cima do que estiver nesses trechos, e não devolve.' : d.isSystem ? 'Não gravo no disco do Windows.' : isPen(d, of(asking).report) ? 'Pra pendrive e cartão, use Testar pendrive.' : d.letters.length || m.why.includes('partição,') ? 'Só dá em disco sem partição. Pra liberar, copie o que for importante e use Apagar todas, na aba Partições.' : `Agora não dá: ${m.why}.`);
  $('quickBox').showModal();
}
$('quickNo').onclick = () => $('quickBox').close();
$('quickYes').onclick = () => {
  const id = asking, minutes = +document.querySelector('[name=quickTime]:checked').value, write = document.querySelector('[name=quickMode]:checked').value === 'write'; $('quickBox').close();
  const go = () => { if ($('sureBox').open) $('sureBox').close(); const s = of(id); if (s.busy || !disks.some(d => d.id === id)) return; s.cells = []; s.total = 400; begin(id, 'quick', 'Preparando o teste'); post({ cmd: 'quick', id, minutes, write, confirmed: write }); };
  if (write) askSure(id, `Vou gravar ${minutes > 5 ? 40 : 20} GB de teste espalhados nele. Se tiver arquivo antigo que você ainda quer recuperar, não faça: o que estiver nesses trechos não volta.`, go, { title: 'Posso gravar neste disco?', yes: 'Sim, pode gravar' }); else go();
};
$('stable').onclick = () => { asking = current; $('stableDisk').textContent = about(asking); $('stableBox').showModal(); };
$('stableNo').onclick = () => $('stableBox').close();
$('stableYes').onclick = () => { $('stableBox').close(); of(asking).cells = []; of(asking).total = 400; begin(asking, 'stable', 'Preparando o teste'); post({ cmd: 'stability', id: asking, minutes: +document.querySelector('[name=stableTime]:checked').value }); };
$('self').onclick = () => { asking = current; $('selfDisk').textContent = about(asking); document.querySelector('[name=selfMode][value=short]').checked = true; $('selfBox').showModal(); };
$('selfNo').onclick = () => $('selfBox').close();
$('selfYes').onclick = () => { $('selfBox').close(); begin(asking, 'self', 'Começando o autoteste'); post({ cmd: 'selfTest', id: asking, full: document.querySelector('[name=selfMode]:checked').value === 'long' }); };

// Salvar disco morrendo: vale antes de analisar, porque num disco morrendo cada leitura conta
let imageTo = null, imageOld = null;
$('image').onclick = () => { const d = disks.find(x => x.id === current); post({ cmd: isCopy(d) ? 'imageForget' : 'imageSetup', id: current }); };
function openImage(m) {
  asking = m.id; imageOld = m.copy; imageTo = m.folder ?? imageTo;
  $('imageDisk').textContent = about(asking); $('imageSerial').hidden = m.serial; $('imageError').hidden = true;
  $('imageHave').hidden = !imageOld; $('imageWhere').hidden = !!imageOld;
  const jobs = disks.filter(x => x.id !== asking && of(x.id).busy).length;
  $('imageAlone').hidden = !jobs && !m.mates?.length;
  $('imageAlone').textContent = (jobs ? 'Tem outro disco trabalhando agora. Espere terminar: se este travar, ele pode atrapalhar o outro. ' : '') + (m.mates?.length ? `Na mesma controladora: ${m.mates.join(', ')}. Se puder, deixe só o disco ruim ligado nela.` : '');
  if (imageOld) $('imageHave').textContent = `Já tenho ${pctText(imageOld)} em ${imageOld.path}. ` + (imageOld.done ? 'Posso insistir mais uma vez no que falhou, inclusive nos pontos que travaram o disco.' : 'Continuo daí, sem reler o que já veio.') + (imageOld.outlook ? ' ' + imageOld.outlook : '');
  $('imageHave').classList.toggle('warn', !!imageOld?.hopeless);
  $('imageYes').textContent = !imageOld ? 'Começar a cópia' : imageOld.hopeless ? 'Tentar mesmo assim' : imageOld.done ? 'Insistir no que faltou' : 'Continuar cópia';
  readyToImage(); $('imageBox').showModal(); $('imageNo').focus({ preventScroll: true }); $('imageBox').scrollTop = 0;
}
function readyToImage() { $('imageFolder').textContent = imageTo ?? 'escolha uma pasta em outro disco'; $('imageYes').disabled = imageOld ? imageOld.good === imageOld.size : !imageTo; }
$('imagePick').onclick = () => post({ cmd: 'imagePick', id: asking });
$('imageNo').onclick = () => $('imageBox').close();
$('imageYes').onclick = () => { $('imageBox').close(); if (of(asking).busy) return; Object.assign(of(asking), { cells: [], total: 400 }); begin(asking, 'image', 'Preparando a cópia'); post({ cmd: 'image', id: asking }); };

// Resgate: o disco ruim é o da tela, e o destino é escolhido na lista
let goal = null;
const hardId = id => id.slice(id.indexOf('|') + 1); // sem o número do Windows, que muda
$('rescue').onclick = () => {
  asking = current; goal = null; const from = disks.find(d => d.id === asking), p = of(asking).rescue;
  $('rescueDisk').textContent = about(asking); $('rescueNoResume').hidden = !!serialOf(of(asking).report);
  const others = disks.filter(d => d.id !== asking && !isCopy(d));
  $('rescueList').replaceChildren(...(others.length ? others.map(d => {
    const s = of(d.id), r = s.report, back = p && hardId(d.id) === p.target;
    const no = d.isSystem ? 'É o disco do Windows' : d.size < from.size ? 'Menor que o disco ruim' : s.busy ? 'Ocupado agora' : !r ? 'Analise ele primeiro' : r.verdict.level === 'ruim' ? 'Está em vermelho' : old(s) && !back ? 'A análise tem mais de um dia: analise de novo' : '';
    const l = el('label'), i = el('input'), t = el('span'); i.type = 'radio'; i.name = 'rescueGoal'; i.disabled = !!no; i.onchange = () => pickGoal(d.id); const see = (!r || old(s) && !back && r.verdict.level !== 'ruim') && !s.busy && !d.isSystem && d.size >= from.size && el('button', 'Analisar esse', 'link'); if (see) see.onclick = e => { e.preventDefault(); $('rescueBox').close(); current = d.id; analyze(d.id); drawView(); };
    t.append(el('b', (s.nick ? s.nick + ' · ' : '') + (r?.smart?.model ?? d.model)), el('small', [size(d.size), d.bus, d.letters.map(x => x + ':').join(' '), 'serial ' + (r?.smart?.serial ?? (d.serial || 'não informado'))].filter(Boolean).join(' · ')));
    if (no || back) t.append(el('small', no || `Continuar daqui: ${pctText(p)} já salvo em ${date(p.when)}`, no ? 'no' : 'back')); if (see) t.append(see);
    if (back && !no) { i.checked = true; goal = d.id; }
    l.append(i, kindBadge(d), t); return l;
  }) : [el('p', 'Ligue outro disco, do mesmo tamanho ou maior, e analise ele.')]));
  if (p && !goal) $('rescueList').prepend(el('p', `Pra continuar os ${pctText(p)} já salvos, ligue e analise o ${p.targetName}. Escolhendo outro disco, começa do zero.`));
  pickGoal(goal); $('rescueBox').showModal(); $('rescueNo').focus({ preventScroll: true }); $('rescueBox').scrollTop = 0;
};
const continuing = () => !!goal && of(asking).rescue?.target === hardId(goal);
function pickGoal(id) { goal = id; $('rescueYes').disabled = !goal; $('rescueWarn').hidden = continuing(); $('rescueYes').textContent = continuing() ? 'Continuar cópia pro outro disco' : 'Copiar pra outro disco'; }
$('rescueNo').onclick = () => $('rescueBox').close();
$('rescueYes').onclick = () => { if (continuing()) startRescue(); else askSure(goal, 'Ele é o destino do resgate: tudo que está nele será apagado e não volta.', startRescue); };
function startRescue() {
  const id = asking, to = goal, resume = continuing();
  for (const x of ['sureBox', 'rescueBox']) if ($(x).open) $(x).close();
  if (!id || !to || of(id).busy || of(to).busy) return;
  Object.assign(of(id), { cells: [], total: 400, goal: to });
  begin(to, 'target', 'Recebendo a cópia'); of(to).by = id; begin(id, 'rescue', 'Preparando o resgate');
  post({ cmd: 'rescue', id, target: to, confirmed: true, resume });
}

// Recuperar arquivos: a lista fica no app, e a tela só mostra uma pasta por vez
let saveTo = null, folderNow = 0, chosen = new Set(), typing = 0;
function startRecovery(id) { peeking = null; begin(id, 'recover', 'Abrindo o disco'); post({ cmd: 'recoverOpen', id }); }
$('recover').onclick = () => { asking = current; if (of(asking).recovery) openRecovery(); else startRecovery(asking); };
function openRecovery() {
  const m = of(current).recovery; if (asking !== current || m.shown !== true) { chosen = new Set(); folderNow = 0; $('recoverSearch').value = ''; kindNow = ''; thumbs.clear(); }
  asking = current; m.shown = true; $('recoverDisk').textContent = about(asking); $('recoverError').hidden = true;
  $('recoverDiag').replaceChildren(...reasonItems(m.diagnosis)); queueMicrotask(() => m.diagnosis.forEach((x, i) => { const line = $('recoverDiag').children[i]; if (line) say(line.lastChild, x.text); }));
  $('recoverFind').hidden = $('recoverKinds').hidden = $('recoverList').hidden = $('recoverGoneBox').hidden = $('recoverCount').hidden = $('recoverWhere').hidden = $('recoverYes').hidden = !m.files;
  $('recoverScan').className = m.files ? 'ghost' : 'primary'; $('recoverScan').textContent = m.paused ? `Continuar busca (${pctText(m.paused)})` : m.scanned ? 'Buscar de novo' : 'Busca por tipo'; $('recoverFresh').hidden = !m.paused; $('recoverFolder').textContent = saveTo ?? 'escolha uma pasta em outro disco';
  $('recoverYes').disabled = true; $('recoverBox').showModal(); $('recoverNo').focus({ preventScroll: true }); $('recoverBox').scrollTop = 0; askList();
}
function askList() { post({ cmd: 'recoverList', id: asking, folder: folderNow, ...query(), chosen: [...chosen] }); }
const query = () => ({ search: $('recoverSearch').value, deleted: $('recoverDeleted').checked, kind: kindNow });
let listed = null;
function drawRecovery(m) {
  listed = m; folderNow = m.folder; for (const b of $('recoverKinds').querySelectorAll('[data-kind]')) b.setAttribute('aria-pressed', b.dataset.kind === kindNow);
  const files = m.items.filter(n => !n.folder && !n.blocked), narrowed = kindNow || $('recoverSearch').value, all = $('recoverAll'), marked = files.length > 0 && files.every(n => chosen.has(n.id));
  all.hidden = !narrowed || !files.length; all.textContent = marked ? 'Limpar escolha' : `Marcar todos (${nf(m.total)})`; all.onclick = () => { if (marked) { chosen.clear(); askList(); } else post({ cmd: 'recoverAll', id: asking, folder: folderNow, ...query() }); };
  photos = files.filter(n => isPhoto(n.name) || isDoc(n.name)); waiting = []; watcher.disconnect();
  $('recoverPath').replaceChildren(...m.path.flatMap((p, i) => { const b = el('button', p.name, 'link'); b.onclick = () => { folderNow = p.id; $('recoverSearch').value = ''; askList(); }; return i ? [el('span', '›'), b] : [b]; }));
  const old = $('recoverList').scrollTop, key = `${m.folder}|${kindNow}|${$('recoverSearch').value}`, same = $('recoverList').dataset.key === key;
  $('recoverList').replaceChildren(...m.items.map(n => {
    const row = el('div', null, 'file' + (n.deleted ? ' gone' : '')), box = el('input'), under = n.over.some(x => chosen.has(x));
    box.type = 'checkbox'; box.checked = under || chosen.has(n.id); box.disabled = under || !!n.blocked; box.setAttribute('aria-label', 'Escolher ' + n.name);
    box.onchange = () => { if (box.checked) chosen.add(n.id); else chosen.delete(n.id); askList(); };
    const name = n.folder ? el('button', '📁 ' + n.name, 'link') : el('span', n.name); if (n.folder) name.onclick = () => { folderNow = n.id; $('recoverSearch').value = ''; askList(); };
    let art = el('i'); if (photos.includes(n)) { art = el('button', null, 'thumb'); art.dataset.node = n.id; art.title = 'Ver ' + n.name; art.setAttribute('aria-label', art.title); art.onclick = () => openPhoto(n.id); if (isDoc(n.name)) { art.classList.add('doc'); art.textContent = n.name.split('.').pop().slice(0, 4).toUpperCase(); } else if (thumbs.has(n.id)) paintThumb(art, thumbs.get(n.id)); else watcher.observe(art); }
    const text = el('div'); text.append(name); const more = [n.where, n.deleted && 'tinha sido apagado', n.blocked].filter(Boolean).join(' · '); if (more) text.append(el('small', more));
    row.append(box, art, text, el('span', n.folder ? '' : bytes(n.size)), el('span', n.when ? new Date(n.when).toLocaleDateString('pt-BR') : '')); return row;
  }));
  if (!m.items.length) $('recoverList').append(el('p', $('recoverSearch').value ? 'Nada com esse nome aqui dentro.' : kindNow ? 'Nada desse tipo aqui dentro.' : 'Pasta vazia.'));
  if (m.total > m.items.length) $('recoverList').append(el('p', `Mostrando ${nf(m.items.length)} de ${nf(m.total)}. Use a busca pra achar o resto. Marcar a pasta pega todos.`));
  $('recoverList').dataset.key = key; $('recoverList').scrollTop = same ? old : 0;
  readyToSave();
}
function readyToSave() {
  $('recoverFolder').textContent = saveTo ?? 'escolha uma pasta em outro disco';
  $('recoverCount').textContent = listed?.files ? `Escolhidos: ${nf(listed.files)} arquivos, ${bytes(listed.size)}` : 'Marque os arquivos ou pastas que quer salvar.';
  $('recoverYes').disabled = !listed?.files || !saveTo;
}
for (const b of $('recoverKinds').querySelectorAll('[data-kind]')) b.onclick = () => { kindNow = b.dataset.kind; askList(); };

/* Prévia: pede uma foto por vez ao app e guarda só a miniatura. Quem abre a imagem é o navegador, que é isolado */
let kindNow = '', photos = [], waiting = [], peeking = null, photoNow = null; const thumbs = new Map(); // id -> miniatura, ou null se não abriu
const isDoc = n => /\.(pdf|txt|csv|log|md|ini|srt|json|xml|docx|xlsx|pptx|odt|ods|odp)$/i.test(n);
const isPhoto = n => /\.(jpe?g|png|gif|webp|bmp|avif)$/i.test(n);
const watcher = new IntersectionObserver(list => { for (const x of list) { const id = +x.target.dataset.node; waiting = waiting.filter(w => w !== id); if (x.isIntersecting && !thumbs.has(id)) waiting.push(id); } nextPeek(); }, { root: $('recoverList') });
function nextPeek() {
  if (peeking != null || !$('recoverBox').open) return;
  const id = photoNow?.wait ? photoNow.id : waiting.shift(); if (id == null) return;
  peeking = id; post({ cmd: 'recoverPeek', id: asking, node: id });
}
async function showPeek(m) {
  peeking = null; let image = null; const doc = photoNow?.id === m.node && isDoc(photoNow.name);
  if (m.id === asking && m.data) try { image = await createImageBitmap(new Blob([Uint8Array.from(atob(m.data), c => c.charCodeAt(0))])); } catch { } // foto estragada não abre
  if (m.id !== asking || !$('recoverBox').open) return;
  if (doc) {
    photoNow.wait = false; $('docText').hidden = m.text == null; $('docText').textContent = m.text ?? ''; $('docText').scrollTop = 0; $('docPdf').hidden = !m.url; if (m.url) $('docPdf').src = m.url;
    $('photoState').textContent = m.url ? 'Se a página ficar em branco ou der erro, o PDF pode estar estragado.' : m.text ? 'Só o texto, sem as imagens e o formato.' : m.text === '' ? 'Abriu, mas não tem texto.' : 'Não consegui abrir. O arquivo pode estar estragado ou ser grande demais pra prévia, mas dá pra salvar e conferir.';
    nextPeek(); return;
  }
  const fit = (c, max) => { const k = Math.min(1, max / Math.max(image.width, image.height)); c.width = Math.max(1, image.width * k); c.height = Math.max(1, image.height * k); c.getContext('2d').drawImage(image, 0, 0, c.width, c.height); return c; };
  thumbs.set(m.node, image && fit(document.createElement('canvas'), 96));
  const art = $('recoverList').querySelector(`[data-node="${m.node}"]`); if (art) paintThumb(art, thumbs.get(m.node));
  if (photoNow?.id === m.node) { photoNow.wait = false; $('photo').hidden = !image; if (image) fit($('photo'), 1400); $('photoState').textContent = image ? `${image.width} x ${image.height}` : 'Não consegui abrir. A foto pode estar estragada ou ser grande demais pra prévia, mas dá pra salvar e conferir.'; }
  image?.close(); nextPeek();
}
function paintThumb(art, c) { art.replaceChildren(...(c ? [c] : ['?'])); art.classList.toggle('broken', !c); }
function openPhoto(id) {
  const i = photos.findIndex(p => p.id === id); photoNow = { id, wait: true, name: photos[i].name }; $('docText').hidden = $('docPdf').hidden = true; $('docPdf').removeAttribute('src'); $('photoName').textContent = photos[i].name; $('photo').hidden = true; $('photoState').textContent = 'Abrindo...';
  $('photoBack').disabled = i < 1; $('photoNext').disabled = i >= photos.length - 1; $('photoBack').onclick = () => openPhoto(photos[i - 1].id); $('photoNext').onclick = () => openPhoto(photos[i + 1].id);
  if (!$('photoBox').open) $('photoBox').showModal(); nextPeek();
}
$('photoNo').onclick = () => $('photoBox').close(); $('photoBox').onclose = () => { if ($('photoBox').open) return; photoNow = null; $('docPdf').removeAttribute('src'); $('docPdf').hidden = true; nextPeek(); };
$('photoBox').onkeydown = e => { const b = { ArrowLeft: 'photoBack', ArrowRight: 'photoNext' }[e.key]; if (b && !$(b).disabled) $(b).click(); };
$('recoverSearch').oninput = () => { clearTimeout(typing); typing = setTimeout(askList, 250); };
$('recoverDeleted').onchange = askList;
$('recoverPick').onclick = () => post({ cmd: 'recoverPick', id: asking });
$('recoverNo').onclick = () => $('recoverBox').close();
function startScan(resume) { $('recoverBox').close(); if (of(asking).busy) return; Object.assign(of(asking), { cells: [], total: 400 }); begin(asking, 'recover', 'Preparando a busca'); post({ cmd: 'recoverScan', id: asking, resume }); }
$('recoverScan').onclick = () => startScan(!!of(asking).recovery?.paused);
$('recoverFresh').onclick = () => startScan(false);

// Restos e certificado
$('left').onclick = () => { asking = current; $('leftDisk').textContent = about(asking); $('leftUsed').hidden = !disks.find(d => d.id === asking).letters.length; document.querySelector('[name=leftMode][value=quick]').checked = true; $('leftBox').showModal(); };
$('leftNo').onclick = () => $('leftBox').close();
$('leftYes').onclick = () => { $('leftBox').close(); if (of(asking).busy) return; Object.assign(of(asking), { cells: [], total: 400 }); begin(asking, 'left', 'Procurando restos'); post({ cmd: 'leftover', id: asking, full: document.querySelector('[name=leftMode]:checked').value === 'full' }); };
$('certificate').onclick = () => savePdf({ id: current }, 'certificate');

// Comparar dois discos
let comparing = [];
$('compare').onclick = () => post({ cmd: 'compareSetup' });
function openCompare(m) {
  comparing = analyses(m, current && !viewing ? { id: current } : null);
  for (const [x, n] of [['compareA', 0], ['compareB', 1]]) { $(x).replaceChildren(...comparing.map((c, i) => new Option(`${c.name} · ${c.sub}`, i))); $(x).selectedIndex = Math.min(n, comparing.length - 1); }
  $('compareResult').hidden = true; askCompare(); if (!$('compareBox').open) $('compareBox').showModal();
}
function askCompare() {
  const a = $('compareA').value, b = $('compareB').value;
  $('compareNote').textContent = comparing.length < 2 ? 'Analise pelo menos dois discos pra comparar.' : a === b ? 'Escolha dois discos diferentes.' : '';
  $('compareNote').hidden = !$('compareNote').textContent; $('compareResult').hidden = true;
  if ($('compareNote').hidden) post({ cmd: 'compare', a: comparing[a].item, b: comparing[b].item });
}
$('compareA').onchange = $('compareB').onchange = askCompare; $('compareNo').onclick = () => $('compareBox').close();
function drawCompare(m) {
  const r = m.result; $('compareWin').textContent = r.title; $('compareText').textContent = r.text; $('compareNameA').textContent = m.nameA; $('compareNameB').textContent = m.nameB;
  $('compareRows').replaceChildren(...r.rows.map(x => { const t = el('tr'), side = (v, best) => { const c = el('td', v, best ? 'best' : null); if (best) c.append(el('small', 'melhor')); return c; }; t.append(el('th', x.name), side(x.a, x.better < 0), side(x.b, x.better > 0)); return t; }));
  $('compareResult').hidden = false;
}

// Vigia
const sendWatch = () => post({ cmd: 'watchSet', on: $('watchOn').checked, boot: $('watchBoot').checked });
function drawWatch(m) {
  $('watch').textContent = m.on ? 'Vigia ligado' : 'Vigia desligado'; $('watch').setAttribute('aria-pressed', m.on);
  $('watchOn').checked = m.on; $('watchBoot').checked = m.boot; $('watchBoot').disabled = !m.on || (!m.canBoot && !m.boot); $('watchNow').disabled = false; $('watchNow').textContent = 'Olhar agora';
  $('watchBootText').textContent = m.canBoot ? 'Começa escondido, perto do relógio.' : 'Só funciona na versão instalada pelo instalador.';
  $('watchError').textContent = m.error ?? ''; $('watchError').hidden = !m.error;
  $('watchLast').textContent = m.last ? `Última olhada: ${date(m.last)}, ${m.disks} ${m.disks === 1 ? 'disco conhecido' : 'discos conhecidos'}.` + (m.alerts.length ? '' : ' Nenhum aviso até agora.') : 'Ainda não olhou nenhum disco.';
  $('watchAlerts').replaceChildren(...reasonItems(m.alerts.map(a => ({ level: a.level, title: `${a.disk}: ${a.title}`, text: `${date(a.when)}. ${a.text}` }))));
}
$('watch').onclick = () => { $('settingsBox').close(); $('watchBox').showModal(); };
$('settings').onclick = () => $('settingsBox').showModal(); $('settingsNo').onclick = () => $('settingsBox').close();
$('watchOn').onchange = () => { if (!$('watchOn').checked) $('watchBoot').checked = false; sendWatch(); };
$('watchBoot').onchange = sendWatch;
$('watchNow').onclick = () => { $('watchNow').disabled = true; $('watchNow').textContent = 'Olhando...'; post({ cmd: 'watchNow' }); };
$('watchNo').onclick = () => $('watchBox').close();
$('recoverYes').onclick = () => { $('recoverBox').close(); if (of(asking).busy) return; begin(asking, 'recover', 'Salvando os arquivos'); post({ cmd: 'recoverSave', id: asking, chosen: [...chosen], deleted: $('recoverDeleted').checked }); };
$('readNo').onclick = () => $('readBox').close();
const startRead = resume => { $('readBox').close(); of(asking).cells = []; begin(asking, 'read', 'Preparando a leitura'); post({ cmd: 'read', id: asking, resume }); };
$('readYes').onclick = () => startRead(!!of(asking).reading);
$('readAgain').onclick = () => startRead(false);
$('prepare').onclick = () => {
  asking = current; const d = disks.find(x => x.id === asking);
  $('prepareDisk').textContent = about(asking); $('prepareResume').hidden = !of(asking).resume;
  document.querySelector('[name=prepareSystem][value=NTFS]').checked = true; $('prepareName').maxLength = 32;
  $('prepareName').value = (of(asking).nick || '').slice(0, 32); $('prepareMbr').checked = false; $('prepareMbrBox').hidden = d.size > 2 ** 41;
  $('prepareBox').showModal();
};
for (const x of document.getElementsByName('prepareSystem')) x.onchange = () => { const n = $('prepareName'); n.maxLength = x.value === 'exFAT' ? 11 : 32; n.value = n.value.slice(0, n.maxLength); }; // limite do próprio formato
$('prepareNo').onclick = () => $('prepareBox').close();
$('prepareYes').onclick = () => {
  $('prepareBox').close(); begin(asking, 'prepare', 'Preparando o disco');
  post({ cmd: 'prepare', id: asking, system: document.querySelector('[name=prepareSystem]:checked').value, mbr: $('prepareMbr').checked, name: $('prepareName').value });
};
// Quantas vezes o disco sumiu do Windows. Só disco interno: USB, tirar e pôr é normal
function drawDrops(s) {
  const list = s.drops ?? []; $('dropsBox').hidden = !list.length;
  $('drops').replaceChildren(...list.slice(0, 20).map(x => {
    const e = el('li'), t = el('div'), gone = date(x.gone), secs = x.back ? (new Date(x.back) - new Date(x.gone)) / 1000 : null;
    t.append(el('strong', gone), el('span', secs == null ? 'Não voltou sozinho' : `Voltou depois de ${secs < 60 ? nf(Math.max(1, Math.round(secs))) + " s" : span(secs)}`)); e.append(t);
    if (x.mine) e.append(el('span', 'Foi você', 'info')); else { const b = el('button', 'Fui eu que tirei', 'link'), id = current; b.onclick = () => post({ cmd: 'dropMine', id, gone: x.gone }); e.append(b); }
    return e;
  }));
}
// Menu do disco: botão direito no card, três pontinhos ou Opções. Só mostra o que dá pra fazer agora com aquele disco
let menuBack = null;
function openMenu(id, x, y, back) {
  const d = disks.find(q => q.id === id), s = of(id); if (!d) return;
  const can = ready, tap = (b, tone) => can(b) && [$(b).textContent, () => $(b).click(), tone, $(b).title];
  const copy = isCopy(d), pen = isPen(d, s.report);
  // Só o do dia a dia. O resto tem lugar certo nas abas.
  const groups = (s.busy ? [[tap('go', s.busy === 'target' ? '' : 'bad')]] : copy ? [[tap('go')], [tap('image')]] : [
    [tap('go'), pen ? tap('flash', 'bad') : tap('quick')],
    [d.letters.length && ['Abrir no Explorador', () => post({ cmd: 'explore', id })], tap('recover'), !s.report && !pen && tap('image')],
    [tap('nick'), tap('label')],
    [tap('erase', 'bad'), d.isSystem && admin && ['Levar o Windows pra outro disco', () => openWin(id)], ['Tirar do PC', () => openOut(id)]]
  ]).map(g => g.filter(Boolean)).filter(g => g.length);
  const menu = $('menu'); menu.replaceChildren(el('p', s.nick || d.model, 'menuName'));
  for (const g of groups) { const box = el('div'); for (const [name, run, tone, title] of g) { const b = el('button', name, tone); b.setAttribute('role', 'menuitem'); b.tabIndex = -1; if (title) b.title = title; b.onclick = () => { closeMenu(); run(); }; box.append(b); } menu.append(box); }
  const note = s.busy ? 'Ele está trabalhando. As outras opções voltam quando terminar.' : !admin ? 'Abra o app como administrador pra liberar o resto.' : copy ? '' : 'O resto fica nas abas da tela.';
  if (note) menu.append(el('p', note, 'menuNote'));
  menuBack = back; menu.hidden = false; menu.scrollTop = 0;
  menu.style.left = Math.max(8, Math.min(x, innerWidth - menu.offsetWidth - 8)) + 'px'; menu.style.top = Math.max(8, Math.min(y, innerHeight - menu.offsetHeight - 8)) + 'px';
  menu.querySelector('button')?.focus({ preventScroll: true });
}
function closeMenu(refocus) { if ($('menu').hidden) return; $('menu').hidden = true; if (refocus) menuBack?.focus(); }
$('more').onclick = () => { const at = $('more').getBoundingClientRect(); openMenu(current, at.left, at.bottom + 6, $('more')); };
$('menu').onkeydown = e => {
  const list = [...$('menu').querySelectorAll('button')], at = list.indexOf(document.activeElement);
  const to = { ArrowDown: at + 1, ArrowUp: at - 1, Home: 0, End: -1 }[e.key];
  if (to != null) { e.preventDefault(); list.at(to % list.length)?.focus(); } else if (e.key === 'Escape' || e.key === 'Tab') { e.preventDefault(); closeMenu(true); }
};
$('menu').oncontextmenu = e => e.preventDefault();
addEventListener('pointerdown', e => { if (!e.target.closest?.('#menu,.dots,#more')) closeMenu(); });
addEventListener('blur', () => closeMenu()); addEventListener('resize', () => closeMenu()); $('disks').addEventListener('scroll', () => closeMenu());

// Tirar do PC: a janela é só daquele disco, e só diz "pode tirar" quando ele saiu mesmo do Windows
let leaving = null, spin = 0;
function openOut(id) {
  const d = disks.find(x => x.id === id); if (!d) return;
  if (wanted === 'out') { wanted = null; showTip(); }
  leaving = { id, kind: kindOf(d).kind, sata: d.bus === 'SATA' }; clearInterval(spin);
  $('outKind').replaceChildren(kindBadge(d)); $('outName').textContent = of(id).nick || d.model; $('outInfo').textContent = [size(d.size), d.bus, d.letters.map(l => l + ':').join(' ')].filter(Boolean).join(' · ');
  outView('', 'Tirar do PC', 'Vendo se dá pra soltar...'); if (!$('outBox').open) $('outBox').showModal();
  post({ cmd: 'out', id });
}
function outView(tone, title, text, { steps = [], yes, next } = {}) {
  $('outBox').className = tone; $('outTitle').textContent = title; $('outText').textContent = text;
  $('outSteps').hidden = !steps.length; $('outSteps').replaceChildren(...steps.map(x => el('li', x)));
  $('outYes').hidden = !yes; $('outYes').textContent = yes ?? ''; $('outNext').hidden = !next;
}
function drawOut(m) {
  if (m.id !== leaving?.id) return; clearInterval(spin);
  if (m.state === 'ready') outView('', 'Tirar do PC?', 'Fecho os arquivos dele e aviso quando puder tirar.', { yes: 'Soltar disco' });
  else if (m.state === 'maybe') outView('', 'Tirar do PC?', 'Fecho os arquivos, solto o disco e aviso quando puder tirar.', { yes: 'Soltar disco', steps: ['O Windows trata essa porta como fixa. Eu não consigo ver se o Hot Plug está ligado na BIOS.', 'Se estiver desligado, o próximo disco pode só aparecer depois de reiniciar.'] });
  else if (m.state === 'never') outView('care', 'Agora não dá pra tirar', m.text);
  else if (m.state === 'fail') outView('bad', 'Não tire ainda', m.text, { yes: 'Tentar de novo' });
  else {
    const cables = leaving.sata ? ['Tire primeiro o cabo de dados, depois o de energia.', 'Vai colocar outro? Ligue primeiro a energia, depois os dados.'] : [];
    const free = () => outView('good', 'Pode tirar', 'O Windows já soltou esse disco.', { steps: cables, next: leaving.sata });
    let left = leaving.kind === 'hdd' || leaving.kind === 'desconhecido' ? 10 : 0; if (!left) { free(); return; }
    const count = () => outView('care', `Espere ${left} s`, 'O Windows já soltou. Falta o disco parar de girar.'); count();
    spin = setInterval(() => { if (--left > 0) count(); else { clearInterval(spin); free(); chime('bom'); } }, 1000);
  }
}
$('outYes').onclick = () => { outView('care', 'Não tire ainda', 'Fechando os arquivos e soltando o disco...'); begin(leaving.id, 'prepare', 'Soltando'); post({ cmd: 'release', id: leaving.id }); };
$('outNo').onclick = () => $('outBox').close();
$('outNext').onclick = () => { $('outBox').close(); search(); };

// Atualizar lista: atualiza a lista e manda o Windows olhar as portas
let foundTimer = 0;
function search() { if ($('refresh').disabled) return; $('refresh').disabled = true; $('refresh').textContent = 'Procurando...'; $('ejected').hidden = true; post({ cmd: 'refresh' }); }
function searched(text) {
  $('refresh').disabled = false; $('refresh').textContent = 'Atualizar lista'; $('ejected').textContent = text; $('ejected').className = text.startsWith('Achei') ? 'yes' : ''; $('ejected').hidden = false;
  clearTimeout(foundTimer); foundTimer = setTimeout(() => { $('ejected').hidden = true; }, 20000);
}
// Copiar e conferir: a mesma janela serve pra pendrive e pra disco
$('copyTry').onclick = () => { asking = current; if (wanted === 'copy') { wanted = null; showTip(); } $('copyDisk').textContent = about(asking); $('copyBox').showModal(); };
$('copyNo').onclick = () => $('copyBox').close();
for (const [x, folder] of [['copyFiles', false], ['copyFolder', true]]) $(x).onclick = () => { $('copyBox').close(); post({ cmd: 'copyPick', id: asking, folder }); };
// Pendrive: a mesma janela serve pra testar e pra consertar
let fixing = false;
function openFlash(fix) {
  asking = current; fixing = fix; const d = disks.find(x => x.id === asking), f = of(asking).report?.flash, small = d.size <= 32 * 2 ** 30;
  $('flashTitle').textContent = fix ? 'Formatar pendrive com problema' : 'Testar pendrive'; $('flashYes').textContent = fix ? 'Formatar' : 'Testar'; $('flashModes').hidden = fix;
  $('flashDisk').textContent = about(asking); $('flashFake').hidden = !(fix && f?.fake); if (f?.fake) $('flashFake').textContent = f.real ? `Ele é falso: vou usar só o começo, uns ${size(f.real * .95)}. Depois, confirme com Conferir tamanho real.` : 'Ele é falso e quase não guarda nada.';
  document.querySelector(`[name=flashSystem][value=${small ? 'FAT32' : 'exFAT'}]`).checked = true; document.querySelector('[name=flashMode][value=quick]').checked = true;
  $('flashName').value = (of(asking).nick || '').slice(0, 11); $('flashBox').showModal();
}
$('flash').onclick = () => openFlash(false); $('fixFlash').onclick = () => openFlash(true);
$('flashNo').onclick = () => $('flashBox').close();
$('flashYes').onclick = () => {
  const id = asking, what = { id, confirmed: true, system: document.querySelector('[name=flashSystem]:checked').value, name: $('flashName').value, full: document.querySelector('[name=flashMode]:checked').value === 'full' };
  askSure(id, 'Tudo que está nele será apagado e não volta.' + (fixing ? '' : ' No final, ele fica formatado e vazio.'), () => {
    for (const x of ['sureBox', 'flashBox']) if ($(x).open) $(x).close();
    if (!disks.some(d => d.id === id) || of(id).busy) return;
    of(id).cells = []; of(id).total = 800; begin(id, fixing ? 'prepare' : 'flash', fixing ? 'Destravando' : 'Preparando o pendrive'); post({ cmd: fixing ? 'fixFlash' : 'flash', ...what });
  });
};
// Sobrevida: o mapa dos pontos ruins vem do último zeramento com conferência completa
let reviveErase = false, reviveRead = false;
$('revive').onclick = () => post({ cmd: 'reviveSetup', id: current });
function openRevive(m) {
  asking = m.id; reviveErase = !!m.no && m.erase; reviveRead = !!m.no && m.read; $('reviveDisk').textContent = about(asking);
  $('reviveInfo').textContent = m.no ?? reviveFound(m);
  $('reviveInfo').classList.toggle('warn', !!m.no); $('reviveYes').hidden = !!m.no && !reviveErase && !reviveRead;
  $('reviveYes').textContent = reviveRead ? 'Rodar Teste completo' : reviveErase ? 'Zerar pra achar os pontos' : 'Usar disco com defeito';
  $('reviveBox').showModal(); $('reviveNo').focus();
}
function reviveFound(m) {
  const hdd = of(m.id).report?.disk.kind === 'hdd', zones = hdd ? m.zones : [];
  const where = zones.map(z => `${nf(z.from / 1e9)} a ${nf(z.to / 1e9)} GB`).join(', ');
  const found = [m.weak && `${nf(m.weak)} ${m.weak === 1 ? 'ponto ruim' : 'pontos ruins'}`, zones.length && `${nf(zones.length)} ${zones.length === 1 ? 'trecho lento' : 'trechos lentos'} (${where})`].filter(Boolean).join(' e ');
  const wide = hdd && m.scattered ? ' Os trechos lentos estão espalhados pelo disco todo, então não dá pra fugir deles.' : '';
  return found ? `No teste de ${date(m.when)} achei ${found}. Leva poucos minutos.${wide}` : wide ? `No teste de ${date(m.when)} não achei ponto ruim fixo.${wide} Isolar não resolve.` : `O teste de ${date(m.when)} não achou ponto ruim. Dá pra usar Deixar pronto pro Windows, sem perder espaço.`;
}
$('reviveNo').onclick = () => $('reviveBox').close();
$('reviveYes').onclick = () => {
  if (reviveRead) { $('reviveBox').close(); $('read').onclick(); return; }
  if (reviveErase) { $('reviveBox').close(); $('erase').onclick(); $('eraseFull').checked = true; eraseTime(); return; }
  const id = asking;
  askSure(id, 'Regravo os pontos ruins e crio uma partição nova. O que estiver nele não volta.', () => {
    for (const x of ['sureBox', 'reviveBox']) if ($(x).open) $(x).close();
    if (of(id).busy || !disks.some(d => d.id === id)) return;
    begin(id, 'revive', 'Regravando os pontos ruins'); post({ cmd: 'revive', id, confirmed: true });
  });
};
$('capacity').onclick = () => { asking = current; $('capacityName').textContent = $('name').textContent; $('capacityBox').showModal(); };
$('capacityNo').onclick = () => $('capacityBox').close();
$('capacityYes').onclick = () => {
  $('capacityBox').close();
  if (!disks.some(d => d.id === asking) || of(asking).busy) return;
  begin(asking, 'capacity', 'Preparando o teste de capacidade'); post({ cmd: 'capacity', id: asking });
};
$('erase').onclick = () => {
  target = current;
  const d = disks.find(x => x.id === target), r = of(target).report;
  const rows = [['Tipo', kindBadge(d)], ...(of(target).nick ? [['Apelido', of(target).nick]] : []), ['Modelo', r.smart?.model ?? d.model], ['Serial', r.smart?.serial ?? (d.serial || 'não informado')], ['Tamanho', size(d.size)], ['Letras', d.letters.map(l => l + ':').join(' ') || 'nenhuma']];
  $('eraseDisk').replaceChildren(...rows.map(([k, x]) => { const e = el('div'), v = el('dd'); v.append(x); e.append(el('dt', k), v); return e; }));
  const p = of(target).resume;
  $('modeResume').hidden = !p; $('eraseNoResume').hidden = !!serialOf(r);
  if (p) { $('resumeTitle').textContent = `Continuar de onde parou: ${pctText(p)}`; $('resumeText').textContent = `Parou em ${date(p.when)}, ${p.checking ? 'na conferência' : 'na gravação'}. Antes de seguir, o app confere se o disco não foi usado.`; }
  document.querySelector(`[name=eraseMode][value=${p ? 'continuar' : 'completo'}]`).checked = true;
  $('eraseFull').checked = !!p?.fullCheck; eraseTime();
  $('eraseBox').showModal(); $('eraseNo').focus({ preventScroll: true }); $('eraseBox').scrollTop = 0; // modelo e serial à vista
};
const eraseMode = () => document.querySelector('[name=eraseMode]:checked').value;
function eraseTime() {
  const d = disks.find(x => x.id === target), r = of(target).report, mode = eraseMode(), p = of(target).resume;
  $('eraseSsd').hidden = r.disk.kind === 'hdd' || mode === 'rapido';
  $('eraseFullBox').hidden = mode === 'rapido' || (mode === 'continuar' && p.checking);
  $('eraseYes').textContent = { continuar: 'Continuar zerando', completo: 'Apagar tudo', rapido: 'Apagar rápido' }[mode];
  if (mode === 'rapido') { $('eraseTime').textContent = 'Estimativa: menos de 1 minuto na maioria dos discos.'; return; }
  const real = r.speed.filter(p => solid(r, p)), avg = real.length ? real.reduce((a, p) => a + p.mbps, 0) / real.length : 100;
  const h = d.size / 1e6 / (r.disk.kind === 'hdd' ? Math.min(avg, 150) : avg) / 3600 * (mode !== 'continuar' ? ($('eraseFull').checked ? 2 : 1) : p.checking ? 2 - p.pct / 50 : 1 - p.pct / (p.fullCheck ? 50 : 95) + ($('eraseFull').checked ? 1 : 0));
  $('eraseTime').textContent = 'Estimativa: ' + (h < 1 ? `uns ${Math.max(1, Math.round(h * 60))} minutos` : `umas ${nf(h, 1)} horas`) + '. Pode variar bastante.';
}
$('eraseFull').onchange = eraseTime;
for (const x of document.getElementsByName('eraseMode')) x.onchange = eraseTime;
$('eraseNo').onclick = () => $('eraseBox').close();
// Continuar vai direto: a confirmação já foi dada quando o zeramento começou.
$('eraseYes').onclick = () => { if (eraseMode() === 'continuar') startErase(); else askSure(target, eraseMode() === 'rapido' ? 'As partições somem e não voltam.' : 'Tudo que está nele será apagado e não volta.', startErase); };
let target = null, unlock = 0; // o disco da janela, mesmo se a lista mudar enquanto ela está aberta
let onSure = null;
let suring = null;
function askSure(victim, text, go, ask) {
  const d = disks.find(x => x.id === victim); if (!d) return; // tiraram o disco
  onSure = go; suring = victim;
  const r = of(victim).report, { kind, sure } = kindOf(d);
  const name = sure ? { hdd: 'HDD', ssd: 'SSD', nvme: 'NVMe', flash: d.bus === 'SD' ? 'cartão' : 'pendrive' }[kind] ?? 'disco' : 'disco';
  $('sureTitle').textContent = ask?.title ?? `Tem certeza que quer apagar este ${name}?`;
  $('sureKind').replaceChildren(kindBadge(d));
  $('sureName').textContent = (of(victim).nick ? of(victim).nick + ' · ' : '') + (r?.smart?.model ?? d.model);
  $('sureInfo').textContent = [size(d.size), 'serial ' + (r?.smart?.serial ?? (d.serial || 'não informado')), d.letters.length ? 'letra ' + d.letters.map(l => l + ':').join(' ') : 'sem letra'].join(' · ');
  $('sureText').textContent = text;
  const yes = $('sureYes'); let left = 2;
  yes.disabled = true; clearInterval(unlock);
  const tick = () => { yes.textContent = (ask?.yes ?? `Sim, apagar ${name}`) + (left ? ` (${left})` : ''); if (!left) { yes.disabled = false; clearInterval(unlock); } left--; };
  tick(); unlock = setInterval(tick, 1000); // um clique duplo sem querer não apaga nada
  $('sureBox').showModal(); $('sureNo').focus();
}
$('sureNo').onclick = () => $('sureBox').close();
$('sureBox').onclose = () => clearInterval(unlock);
$('sureYes').onclick = () => onSure();
function closeErase() { for (const box of ['sureBox', 'eraseBox']) if ($(box).open) $(box).close(); }
function startErase() {
  const id = target, s = of(id);
  closeErase();
  if (!disks.some(d => d.id === id) || s.busy) return;
  Object.assign(s, { busy: 'erase', heat: null, pause: null, pct: 0, live: null, stage: 'Preparando o disco', message: '', cells: [], failed: false });
  updateItem(id); drawView(); post({ cmd: 'erase', id, confirmed: true, mode: eraseMode(), full: $('eraseFull').checked });
}
// Apelido
let nicking = null;
function openNick(where, name, about) { nicking = where; $('nickName').value = name ?? ''; $('nickDisk').textContent = about; $('nickBox').showModal(); $('nickName').select(); }
$('nick').onclick = () => { const d = disks.find(x => x.id === current), r = of(current).report; openNick({ id: current }, of(current).nick, `${r?.smart?.model ?? d.model}, serial ${r?.smart?.serial ?? (d.serial || 'não informado')}`); };
const saveNick = () => { $('nickBox').close(); post({ cmd: 'nick', ...nicking, name: $('nickName').value }); };
$('nickYes').onclick = saveNick; $('nickNo').onclick = () => $('nickBox').close();
$('nickName').onkeydown = e => { if (e.key === 'Enter') saveNick(); };

// Atualização do app
let next = null;
function onUpdate(m) {
  if (m.state === 'available') {
    next = m; $('update').textContent = `Nova versão ${m.version}: atualizar`; $('update').classList.add('new');
    if (m.asked) showUpdate();
  }
  else if (m.state === 'none') updateScreen('Você já está na versão mais nova');
  else if (m.state === 'progress') updateScreen(`Baixando a versão ${next.version}`, `${m.pct}% de ${nf(next.size / 1e6, 1)} MB`, m.pct, true);
  else if (m.state === 'opening') updateScreen('Trocando de versão', 'O app vai fechar e abrir de novo sozinho.', 100, true);
  else if (m.state === 'error') updateScreen('Não atualizou', m.message);
}
function updateScreen(title, text = '', pct = null, locked = false) {
  $('updateTitle').textContent = title; $('updateText').textContent = text; $('updateNotes').hidden = true;
  $('updateBar').hidden = pct === null; $('updateBar').firstElementChild.style.transform = `scaleX(${(pct ?? 0) / 100})`;
  $('updateYes').hidden = true; $('updateNo').hidden = locked; $('updateNo').textContent = 'Fechar'; $('updateBox').dataset.locked = locked || '';
  if (!$('updateBox').open) $('updateBox').showModal();
}
function showUpdate() {
  const busy = [...state.values()].some(s => s.busy);
  updateScreen(`Versão ${next.version} disponível`, busy ? 'Tem um disco trabalhando. Espere terminar pra atualizar.' : `São ${nf(next.size / 1e6, 1)} MB. O app fecha e abre de novo sozinho. O histórico e os relatórios continuam no lugar.`);
  $('updateNotes').textContent = next.notes; $('updateNotes').hidden = !next.notes;
  $('updateYes').hidden = false; $('updateYes').disabled = busy; $('updateNo').textContent = 'Agora não';
}
$('update').onclick = () => { if (next) showUpdate(); else post({ cmd: 'checkUpdate' }); };
$('updateNo').onclick = () => $('updateBox').close();
$('updateBox').oncancel = e => { if ($('updateBox').dataset.locked) e.preventDefault(); };
$('updateYes').onclick = () => { updateScreen(`Baixando a versão ${next.version}`, '', 0, true); post({ cmd: 'update' }); };
$('wrong').onclick = () => openFeedback(true);
$('report1').onclick = $('report2').onclick = () => { if ($('settingsBox').open) $('settingsBox').close(); openFeedback(false); };
$('feedbackNo').onclick = () => $('feedbackBox').close();
$('comment').oninput = drawPreview;
for (const x of document.getElementsByName('says')) x.onchange = askFeedback;
$('feedbackCopy').onclick = () => { post({ cmd: 'copy', text: draft.title + '\n\n' + fullText() }); note('Texto copiado.'); };
$('feedbackYes').onclick = () => post({ cmd: 'sendFeedback', title: draft.title, body: fullText() });
$('sound').onclick = () => { setSound(!sound); post({ cmd: 'sound', on: sound }); if (sound) chime('bom'); };
$('history').onclick = () => showPast(!viewing);
$('search').oninput = drawPast;
$('openPdf').onclick = () => post({ cmd: 'openPdf' });
$('showPdf').onclick = () => post({ cmd: 'showPdf' });
$('refresh').onclick = search;
host?.addEventListener('message', e => receive(e.data));
requestAnimationFrame(frame);
// Guia pra quem está chegando. Ele mostra onde clicar, mas nunca clica no lugar da pessoa.
const drawing = {
  hello: '<path d="M8 40h24l8-22 14 46 9-24h49"/>',
  plug: '<rect x="8" y="16" width="46" height="48" rx="5"/><circle cx="31" cy="38" r="13"/><path d="M54 40h22M76 30h14v20H76zM90 35h8M90 45h8"/>',
  click: '<rect x="8" y="12" width="104" height="34" rx="6"/><path d="M30 29h60M74 40l8 28 6-11 12-4z"/>',
  lights: '<circle class="g" cx="22" cy="40" r="14"/><circle class="y" cx="60" cy="40" r="14"/><circle class="r" cx="98" cy="40" r="14"/>',
  listen: '<path d="M8 62h18l10-30 12 44 12-58 12 44 8-14h32"/><circle cx="60" cy="10" r="5"/>',
  care: '<path d="M60 10l34 58H26zM60 32v17M60 57v1"/>',
};
const pages = [
  ['hello', 'Bem-vindo!', ['Eu olho o seu HD ou SSD e digo, sem complicação, se dá pra continuar usando.', 'Em 1 minuto eu te mostro como. Não precisa entender de computador.']],
  ['plug', '1. Ligue o disco', ['Pode ser dentro do PC ou por um adaptador USB. Ele aparece sozinho na lista da esquerda.', 'Se o Windows perguntar se você quer formatar, clique em Cancelar. Formatar pode apagar seus arquivos.']],
  ['click', '2. Clique em Analisar', ['Escolha o disco na lista e clique no botão azul Analisar. Costuma levar de segundos a poucos minutos.', 'Analisar só lê, e seus arquivos ficam como estão. Eu lembro do resultado: se uma ferramenta precisar de uma análise nova, faço sozinho.']],
  ['lights', '3. Olhe a cor', [['bom', 'Verde:', 'pode usar de boa.'], ['cuidado', 'Amarelo:', 'copie o que é importante pra outro lugar e fique de olho.'], ['ruim', 'Vermelho:', 'salve seus arquivos agora e troque o disco.'], 'Mesmo no verde, tenha sempre uma cópia do que você não pode perder.']],
  ['click', 'Onde fica cada coisa', ['Em cima ficam as abas. Testes procura defeito. Salvar arquivos tira o que é seu de um disco com problema. Partições mostra o disco desenhado. Apagar e formatar deixa ele pronto pra outro uso, inclusive PlayStation, Xbox, TV e Linux.', 'Quer o máximo de certeza? Use a Auditoria com laudo: leva até 1 hora e gera um laudo.']],
  ['listen', 'Enquanto ele trabalha', [['bom', 'Verde:', 'a velocidade está normal pra esse disco.'], ['cuidado', 'Amarelo ou vermelho:', 'está lendo ou gravando mais devagar do que devia. Eu digo se parece o disco ou o PC ocupado.'], 'Área vazia: ali o HD responde sem ler o prato, então não tem velocidade pra medir.', 'Se um HD fizer um estalo repetido, tipo "clec, clec", clique em Parar. Pode ser a peça que lê o disco falhando.']],
  ['plug', 'Pendrive e cartão', ['Na aba Testes, Testar pendrive mostra se o tamanho é verdadeiro e se a memória está boa, mas apaga tudo: copie seus arquivos antes.', 'Ele não abre ou não formata? Use Formatar pendrive com problema. Se ele se travou sozinho, eu aviso que não tem conserto.']],
  ['click', 'Partições', ['Partição é um pedaço do disco que aparece com uma letra, tipo D:. Na aba Partições eu desenho o disco, e você cria, divide, junta, move, clona ou muda o tamanho. Embaixo do desenho ficam as ferramentas do disco inteiro, como Clonar disco, Procurar partição perdida e Apagar todas as partições.', 'Nada muda até você clicar em Aplicar. Apagar ou formatar uma partição leva embora o que está nela.']],
  ['click', 'Linux, Xbox 360 e instalação', ['Disco de Linux ou de Xbox 360 aparece vazio no Windows. Em Salvar arquivos, use Abrir disco de Linux ou Xbox 360 pra ver as pastas, copiar pro PC ou trazer do PC.', 'Também faço pendrive pra instalar Windows ou Linux, e levo o seu Windows pra um disco novo: clique com o botão direito no disco dele.']],
  ['plug', 'Pra tirar um disco', ['Clique com o botão direito no disco e escolha Tirar do PC. Só tire quando eu disser que pode.', 'O botão direito mostra o que mais se usa. O resto fica nas abas.']],
  ['care', 'Só um cuidado', ['Alguns botões apagam tudo, como Apagar disco inteiro. Antes de apagar, eu sempre mostro o nome do disco e pergunto se você tem certeza.', 'Na dúvida, clique em Não.']],
];
const goals = [
  ['check', 'Saber se o disco está bom', 'Vejo a saúde e a velocidade, sem apagar nada.'],
  ['recover', 'Pegar arquivos que sumiram', 'Ou quando o Windows pede pra formatar.'],
  ['alien', 'Abrir um disco de Linux ou Xbox 360', 'Vejo as pastas que o Windows não mostra.'],
  ['image', 'Salvar um disco que trava ou estala', 'Copio tudo antes que ele pare de vez.'],
  ['erase', 'Apagar tudo pra vender ou doar', 'Não tem volta: os arquivos somem.', true],
  ['prepare', 'Deixar um disco vazio pronto pra usar', 'Pra ele aparecer no Explorador do Windows.'],
  ['capacity', 'Descobrir se o disco é falso', 'Pra disco que diz ter mais espaço do que tem.'],
  ['flash', 'Testar ou consertar um pendrive', 'Vejo se é falso e se grava bem. Apaga tudo.', true],
  ['revive', 'Usar mais um pouco um disco com defeito', 'Só pra coisa que você pode perder. Apaga tudo.', true],
  ['audit', 'Ter o máximo de certeza e um laudo', 'Em até 1 hora, junto vários testes num só.'],
  ['quick', 'Saber logo se o disco presta', 'Em até 5 ou 10 minutos, gravo e leio de volta em 20 partes do disco.'],
  ['out', 'Tirar um disco ou pendrive do PC', 'Solto ele com segurança e aviso quando puder tirar.'],
  ['copy', 'Conferir se meus arquivos chegaram inteiros', 'Copio e leio de volta, sem apagar nada.'],
  ['iso', 'Fazer um pendrive pra instalar Windows ou Linux', 'Você escolhe a imagem, e eu gravo. Apaga tudo.', true],
  ['winMove', 'Passar o Windows pra um SSD ou HD novo', 'Copio tudo, e o disco novo liga o PC.'],
  ['partMap', 'Dividir o disco ou mudar as partições', 'Você vê o desenho antes, e só muda quando aplicar.'],
  ['stable', 'Entender por que ele cai ou desconecta', 'Procuro mau contato no cabo ou no adaptador.'],
];
// Novidades de cada versão, em português simples. Toda versão nova entra aqui: os testes conferem.
const news = [
  ['0.33.3', ['Defeito já provado só sai da nota quando o mesmo teste vai até o fim e passa. Antes, um Teste completo parado no começo ou um apagar rápido podia fazer o disco voltar a verde.']],
  ['0.33.2', ['Disco de Linux (ext4): enquanto eu gravo, o disco fica marcado como gravação no meio, e só volta a limpo quando termino. Se a luz cair ou o cabo sair e o disco for direto pro Linux, ele sabe que precisa verificar, em vez de aceitar como inteiro.', 'De volta neste PC, eu termino a gravação sozinho, como antes.', 'A gravação em ext4 agora é conferida pelas ferramentas do próprio Linux a cada versão.']],
  ['0.33.1', ['Copiar pra outro disco: se o disco ruim para de responder enquanto insisto nos pedaços difíceis, eu percebo em poucas tentativas e paro, em vez de insistir em tudo e dar o resto por perdido. Depois de esfriar, Continuar segue de onde parou.', 'Destino do resgate com análise de mais de um dia agora pede pra analisar de novo, com o botão ali na lista. Continuar uma cópia já começada não pede.', 'Num HD meio vazio, o trecho com dado não aparece mais como lento só por estar ao lado da área vazia.', 'Quando o começo do HD não dá medida, o resultado diz em que lugar mediu e que a velocidade do começo é uma conta, não uma medida.', 'Teste rápido só de leitura num HD vazio: quando nenhum trecho sai do prato, o resultado diz que só achou área vazia, em vez de dizer que passou.']],
  ['0.33.0', ['Resultados mais honestos: sem SMART, um defeito que eu medi continua em amarelo, em vez de virar cinza. No Teste rápido, dois erros ou mais que se repetem no mesmo lugar agora são vermelho.', 'Textos que diziam mais do que eu medi foram corrigidos: li tudo de volta, passou em todas as etapas, copiou tudo, zerado e conferido e só zeros agora dizem quando foi só uma parte ou uma amostra.', 'Trecho lento só conta como respondeu bem na volta se chegar perto da velocidade dos vizinhos.', 'Busca por tipo avisa quando para no limite de 200 mil arquivos, em vez de parecer que leu o disco todo.', 'Clone, pendrive de instalação e Levar o Windows não esquecem mais onde um resgate parou quando recusam o destino.', 'Certificado de apagamento agora sai também pra pendrive e cartão.', 'Recuperar arquivos: se o disco some no meio, não fica arquivo pela metade e o resumo é escrito. Arquivo apagado de NTFS cujo começo não combina com o tipo sai como salvo sem garantia.', 'Se o Windows for desligar com disco trabalhando, eu seguro e mostro o motivo.', 'Atualização do app: se desfazer a troca travar no meio, a próxima abertura termina de pôr a versão antiga no lugar.']],
  ['0.32.2', ['Correção importante: se o disco desse erro de leitura ou sumisse do Windows no meio da análise, eu podia dizer que ele estava bom. Agora isso entra no veredito.', 'Analisar de novo não apaga mais o que outro teste já provou. Teste completo com trecho ruim, tamanho falso, apagamento que falhou, autoteste reprovado e resgate com perda continuam valendo até o mesmo teste rodar de novo e passar.', 'Salvar disco morrendo: com muitas travadas, cada Continuar agora segue de onde parou, em vez de bater sempre nos mesmos pontos e nunca chegar no resto do disco.', 'Teste rápido, no modo Gravar e ler: não gravo mais em disco sem tabela de partições que ainda tem dados, como disco de Linux, de console ou com a tabela estragada.']],
  ['0.32.1', ['O resultado não guarda mais aviso velho que o teste novo desmentiu, como dizer que só leu depois de ter gravado.']],
  ['0.32.0', ['Teste rápido novo: gravo 1 ou 2 GB em cada 5% do disco e depois volto lendo e conferindo tudo, em até 5 ou 10 minutos. Agora o HD vazio também trabalha de verdade.', 'O resultado mostra os 20 trechos, com a velocidade de gravação e de leitura de cada um.', 'Se algum trecho falhar, travar ou ficar lento, digo onde foi e já mostro o botão do Teste completo.', 'Atenção: no modo Gravar e ler, o que estava nesses trechos não volta. Só funciona em disco sem partição, e eu pergunto antes.', 'Conferir se apagou mesmo reconhece os dados de teste do app e não confunde com arquivo antigo.']],
  ['0.31.2', ['Correção nos números de velocidade: num HD vazio, ele responde sem ler o prato, e eu misturava essa resposta com leitura de verdade. Agora isso aparece como Área vazia e não entra em conta nenhuma.', 'A velocidade do momento, a média, a mais lenta, a mais rápida e o gráfico agora saem sempre das mesmas medidas.', 'O resultado, o histórico e a comparação entre discos não mostram mais velocidade que o HD não faz, nem nas análises antigas.', 'No Teste rápido e no de cabo e conexão, eu digo quantas leituras saíram mesmo do prato.']],
  ['0.31.1', ['Chega de pedir análise toda hora: o resultado de cada disco volta sozinho quando você abre o app ou liga o disco de novo, com a data dele.', 'As ferramentas não ficam mais travadas esperando análise. Se precisar de uma nova, eu faço e já abro o que você clicou.', 'Por adaptador USB, analiso de novo quando o disco é ligado outra vez, porque pode ser outro disco ali dentro.']],
  ['0.31.0', ['Segurança: antes de gravar, confiro se o disco naquele lugar ainda é o mesmo. Se você trocou, eu não mexo.', 'Fechar o app com disco trabalhando agora pergunta antes e espera o disco terminar o que está gravando.', 'Testar pendrive só aparece em pendrive e cartão de verdade, nunca em HD ou SSD com adaptador USB.', 'Arquivo recuperado que pode não ser o certo agora vem avisado como sem garantia.', 'Nomes mais claros. Zerar disco virou Apagar disco inteiro, Resgate pra arquivo virou Salvar disco morrendo, Dar sobrevida virou Usar disco com defeito, e É falso? virou Conferir tamanho real.', 'Tela mais simples: 6 abas, menu do disco mais curto, e Vigia e som dentro de Ajustes.']],
  ['0.30.0', ['Correção importante no Xbox 360: em alguns tamanhos de disco eu procurava os arquivos no lugar errado. Agora o cálculo é o mesmo dos outros programas.', 'Xbox 360 com 2 modos em Formatar pra aparelho: atualizar (FAT32 comum) e saves e jogos (área escondida).', 'Pendrive que o Xbox 360 configurou é reconhecido sozinho, com o botão pra abrir os arquivos.', 'PlayStation virou uma opção só: PLAYSTATIONS. Nintendo saiu da lista.', 'Abrir Linux ou Xbox 360 explica quando não tem o que mostrar, e Abrir a pasta, depois de formatar, agora abre mesmo.']],
  ['0.29.0', ['Abrir Linux ou Xbox 360: veja as pastas que o Windows não mostra, copie pro PC, traga arquivos, crie pasta, troque nome e apague.', 'Pendrive de instalação: escolha a imagem do Windows ou do Linux, e eu gravo e confiro.', 'Levar o Windows pra outro disco: copio com programas e arquivos, e o disco novo passa a ligar o PC.', 'Disco antigo com partição estendida agora aparece certo e pode ser convertido pra GPT sem perder arquivos.']],
  ['0.28.0', ['Formatar pra aparelho: deixa o disco pronto pra PS3, PS4, PS5, Xbox, Switch, Wii U, TV, carro, câmera ou Linux, e mostra o que fazer depois.', 'Partições: Apagar todas, Encostar tudo, Converter entre GPT e MBR e FAT32 em NTFS, sem perder arquivos.', 'Procurar partição perdida traz de volta a que sumiu da tabela.', 'Ao clonar, dá pra passar a letra do disco antigo pro novo.']],
  ['0.27.0', ['Partições: agora dá pra mover, juntar com a vizinha e clonar uma partição ou o disco inteiro.', 'No desenho, arraste a partição inteira pelo espaço livre.', 'Se faltar luz enquanto movo, o app guarda o ponto: dá pra continuar ou voltar como estava.']],
  ['0.26.2', ['Ao aplicar as mudanças nas partições, o próprio desenho mostra cada uma acontecendo.', 'Bem mais rápido: a ferramenta do Windows fica pronta entre uma mudança e outra.', 'Clique duplo na partição abre a mudança mais comum, as setas andam pelo desenho e Ctrl+Z desfaz a última.']],
  ['0.26.1', ['Criar a tabela GPT e a partição de uma vez só agora já conta com os 16 MB que o Windows guarda pra ele.']],
  ['0.26.0', ['Nova aba Partições: veja o disco desenhado e crie, apague, formate, divida, mude o tamanho, o nome e a letra.', 'Dá pra arrastar a borda da partição no desenho, ou usar o botão direito nela.', 'Você monta o plano primeiro. Nada muda no disco até clicar em Aplicar.']],
  ['0.25.2', ['Sempre que eu pedir alguma coisa, o botão dela aparece piscando ali mesmo. Dentro dos textos, o nome da ferramenta também é clicável.', 'Tirar do PC agora funciona em qualquer disco SATA que não seja o do Windows. Eu aviso o que não dá pra garantir.', 'Disco que ainda falta testar aparece como "testar" na lista.']],
  ['0.25.1', ['Clique com o botão direito em qualquer disco da lista: aparece só o que dá pra fazer com ele. Os três pontinhos do card fazem o mesmo.', 'Tirar do PC agora fica no próprio disco, e vale pra pendrive, disco USB e SATA com Hot Plug.', 'Procurar discos fica no topo da lista e acha disco ligado com o PC funcionando.']],
  ['0.25.0', ['Agora eu mostro cada vez que um disco interno sumiu e voltou com o PC ligado, mesmo com o app fechado.', 'Copiar e conferir: copio seus arquivos pro pendrive ou disco e vejo se chegaram iguais, sem apagar nada.', 'Disco reprovado sai com a etiqueta NÃO USAR bem grande.', 'O teste rápido de pendrive não demora mais nos lentos, e repete os pontos que falham.']],
  ['0.24.0', ['Aba Pendrive: descobre se ele é falso, mede quanto lê e grava, e acha memória com defeito.', 'Consertar e formatar: refaz pendrive que o Windows não formata mais, em FAT32, exFAT ou NTFS.', 'Remover com segurança, e pendrive e cartão de memória agora aparecem com o nome certo.']],
  ['0.23.1', ['O laudo não conta mais como lida a parte vazia que o HD responde sem ler o prato, e diz de quando é a prova dela.']],
  ['0.23.0', ['Auditoria Full: em até 1 hora, junta vários testes num só e gera um laudo em PDF. A etiqueta sai com o resultado.', 'Tela organizada em abas: Resultado, Testes, Salvar arquivos, Apagar e preparar, Histórico e SMART.', 'A nota de cada disco aparece na lista da esquerda.', 'Disco ou cabo? Quando um disco trava, eu mostro o que aponta pra cada lado e só confirmo depois da troca.']],
  ['0.22.1', ['A nota de velocidade agora conta a gravação e as travadas, e não só a leitura.', 'Se o Diagnóstico rápido terminar antes, eu explico o motivo.']],
  ['0.22.0', ['O Diagnóstico rápido testa leitura e gravação em 5 ou 10 minutos, em 100 regiões do disco.', 'Quando o disco trava, eu aviso na hora que estou esperando ele.']],
  ['0.21.0', ['O Teste completo agora continua de onde parou, com o mapa e o gráfico. Vale também se o disco cair ou faltar luz.']],
  ['0.20.0', ['Agora eu mapeio os trechos lentos do disco inteiro. Volto em cada um pra confirmar, e o Dar sobrevida consegue isolar.']],
  ['0.19.0', ['Comparo a velocidade de ler com a de gravar. Num HD bom elas são quase iguais: se só uma cai, eu digo qual e em que parte do disco.']],
  ['0.18.0', ['Se um HD travar demais, eu aviso que pode ser batida de agulha e peço pra você escutar ele.', 'Dar sobrevida agora isola os trechos que engasgam e aproveita o que está bom dos dois lados.', 'Depois de cada atualização, esta tela conta o que mudou.']],
  ['0.17.0', ['Enquanto o disco trabalha, eu mostro se a velocidade está normal pra ele.', 'Ao continuar um zeramento, o gráfico volta de onde parou.']],
  ['0.16.0', ['O botão "Me ajuda a usar" mostra onde clicar pra cada coisa.']],
];
const newer = (a, b) => { const x = a.split('.').map(Number), y = b.split('.').map(Number); for (let i = 0; i < 3; i++) if (x[i] !== (y[i] || 0)) return x[i] > (y[i] || 0); return false; };
let version = '', seen = '';
const unseen = () => news.filter(([v]) => newer(v, seen || '0.0.0') && !newer(v, version));
let page = 0, wanted = null;
function openGuide(n) { page = n; drawGuide(); if (!$('guideBox').open) $('guideBox').showModal(); $('guideBox').scrollTop = 0; (n >= 0 && n < pages.length ? $('guideNext') : n < 0 ? $('guideSkip') : $('guideText').querySelector('button')).focus({ preventScroll: true }); }
function drawGuide() {
  const last = page === pages.length, fresh = page < 0, shown = unseen().length ? unseen() : news;
  const [art, title, lines] = fresh ? ['hello', 'O que mudou no app', shown.flatMap(([v, list]) => [['bom', 'Versão ' + v, ''], ...list])] : last ? ['', 'O que você quer fazer?', []] : pages[page];
  $('guideArt').hidden = last; $('guideArt').innerHTML = last ? '' : `<svg class="${art}" viewBox="0 0 120 80" aria-hidden="true">${drawing[art]}</svg>`; // desenho fixo do app
  $('guideTitle').textContent = title;
  $('guideText').replaceChildren(...lines.map(x => {
    if (typeof x === 'string') return el('p', x);
    const p = el('p', null, 'light ' + x[0]); p.append(el('b', x[1]), ' ' + x[2]); return p;
  }), ...(last ? [el('p', 'Escolha, e eu mostro onde clicar. Eu não clico em nada por você.')].concat(goals.map(([id, name, text, danger]) => {
    const b = el('button', null, 'goal' + (danger ? ' danger' : '')); b.append(el('b', name), el('span', text));
    b.onclick = () => { $('guideBox').close(); if (viewing) showPast(false); wanted = id; drawView(); showTip(); }; return b;
  })) : []));
  $('guideDots').textContent = last || fresh ? '' : `${page + 1} de ${pages.length}`;
  $('guideSkip').textContent = last || fresh ? 'Fechar' : 'Pular'; $('guideBack').textContent = last ? 'Ver o passo a passo' : 'Voltar'; $('guideBack').hidden = page <= 0; $('guideNext').hidden = last; $('guideNext').textContent = fresh ? 'Ver o passo a passo' : 'Próximo'; $('guideNews').hidden = !last;
}
$('guide').onclick = () => openGuide(pages.length);
$('guideNext').onclick = () => openGuide(page + 1);
$('guideBack').onclick = () => openGuide(page === pages.length ? 0 : page - 1);
$('guideNews').onclick = () => openGuide(-1);
$('guideSkip').onclick = () => $('guideBox').close();
$('guideBox').onclose = () => { seen = version; post({ cmd: 'guideSeen' }); };
$('tipOther').onclick = () => openGuide(pages.length);
$('tipClose').onclick = () => { wanted = null; showTip(); };

// O que dizer agora: [título, explicação, botão que acende]
function nextStep(d) {
  if (!d) return ['Ligue o disco.', 'Ele aparece aqui sozinho, por SATA, M.2 ou USB.'];
  const s = of(d.id), r = s.report, name = s.nick || d.model, other = disks.length > 1 ? ` Escolhido agora: ${name}. Se não for esse, clique no certo na lista.` : '';
  if (s.busy) return ['Estou trabalhando.', 'Espere terminar e não tire o disco. Se precisar, clique em Parar.'];
  if (!admin && wanted !== 'check') return ['Falta permissão.', 'Feche o app, clique nele com o botão direito e escolha "Executar como administrador".'];
  if (d.isSystem && ['image', 'erase', 'prepare', 'capacity', 'revive'].includes(wanted)) return ['Esse é o disco do Windows.', 'Não faço isso nele. Clique em outro disco na lista.'];
  if (wanted === 'out') return ['Clique com o botão direito no disco que vai sair.', 'Depois clique em Tirar do PC. Também dá pelo botão Opções.' + other, 'more'];
  if (wanted === 'copy') return d.isSystem || !d.letters.length ? ['Escolha outro disco na lista.', 'Ele precisa aparecer no Explorador e não pode ser o disco do Windows.'] : ['Clique em Copiar e conferir.', 'Você escolhe os arquivos, e eu não apago nada.' + other, 'copyTry'];
  if (wanted === 'partMap') return tab !== 'parts' ? ['Abra a aba Partições.', 'Lá eu desenho o disco. Olhar não muda nada.' + other, 'partMap'] : ['Clique num pedaço do desenho.', 'Os botões do que dá pra fazer com ele aparecem embaixo. Nada muda até você clicar em Aplicar.', 'partMap'];
  if (wanted === 'winMove') return !d.isSystem ? ['Escolha na lista o disco que tem o Windows.', 'Deixe o disco novo ligado no PC também.'] : ['Clique com o botão direito nesse disco.', 'Depois clique em Levar o Windows pra outro disco. Esse aqui eu só leio, mas o novo é apagado.', 'more'];
  if (wanted === 'iso') return d.isSystem ? ['Esse é o disco do Windows.', 'Escolha o pendrive na lista.'] : ['Clique em ' + $('iso').textContent + '.', 'Você escolhe o arquivo .iso, e eu gravo. Tudo que está nele some.' + other, 'iso'];
  if (wanted === 'alien') return $('alien').disabled ? ['Agora não dá.', $('alien').title] : ['Clique em Abrir disco de Linux ou Xbox 360.', 'Não precisa analisar antes. Olhar não muda nada no disco.' + other, 'alien'];
  if (wanted === 'image') return ['Não analise esse disco.', 'Vá direto em Salvar disco morrendo: cada leitura pode ser uma das últimas.' + other, 'image'];
  if (wanted === 'audit') return $('audit').disabled ? ['Agora não dá.', $('audit').title] : ['Clique em Auditoria com laudo.', 'Não precisa analisar antes. Seus arquivos não são tocados.' + other, 'audit'];
  if (wanted === 'flash') return !isPen(d, r) ? ['Escolha o pendrive na lista.', 'Se ele não aparece, ligue direto no PC. Pra HD e SSD, os testes são outros.'] : $('flash').disabled ? ['Agora não dá.', $('flash').title] : ['Clique em Testar pendrive.', 'Se tem arquivo importante, copie antes: o teste apaga tudo. Se o Windows não abre ele, use Formatar pendrive com problema.' + other, 'flash'];
  if (!r && !looksFirst.includes(wanted)) return ['Clique em Analisar.', 'Só leio, não apago nada. Quando terminar, eu mostro o próximo passo.' + other, 'go'];
  const level = r?.verdict.level;
  if (wanted === 'check') return { bom: ['Verde: pode usar de boa.', 'Só mantenha uma cópia do que é importante.'], cuidado: ['Amarelo: tome cuidado.', 'Copie o que é importante pra outro lugar. O motivo está em "Por que esse resultado".'],
    ruim: ['Vermelho: não use mais.', 'Salve seus arquivos agora e troque o disco.'], desconhecido: ['Não deu pra ter certeza.', 'O adaptador esconde a saúde do disco. Se puder, ligue direto no PC.'] }[level];
  if (wanted === 'prepare' && d.letters.length) return ['Esse disco já está pronto.', `Ele aparece no Explorador como ${d.letters.map(x => x + ':').join(', ')}. Se quer começar do zero, escolha apagar tudo.`];
  if (['prepare', 'capacity'].includes(wanted) && level === 'ruim') return ['Esse disco está ruim.', 'Não compensa. Salve o que der e troque ele.'];
  if (wanted === 'capacity' && !d.letters.length) return ['Prepare o disco antes.', 'Ele precisa estar vazio e formatado pra eu testar o tamanho.', 'prepare'];
  const say = {
    recover: ['Clique em Recuperar arquivos.', 'Só leio esse disco. Você escolhe o que quer, e eu salvo em outro.'],
    erase: ['Clique em Apagar disco inteiro.', 'Apaga tudo e não tem volta. Pra vender ou doar, escolha Completo.' + other],
    prepare: ['Clique em Deixar pronto pro Windows.', 'Crio a partição e formato. Só aceito disco vazio.' + other],
    capacity: ['Clique em Conferir tamanho real.', 'O disco precisa estar sem arquivos. Num disco grande e bom, leva horas.'],
    revive: ['Clique em Usar disco com defeito.', 'Se faltar algum teste antes, eu digo qual. Tudo que estiver nele é apagado.' + other],
    quick: ['Clique em Teste rápido.', 'Em disco sem partição, gravo e leio de volta em 20 partes, e pergunto antes. Em disco com arquivos, só leio. Se algum trecho for mal, eu já mostro o botão do Teste completo.'],
    stable: ['Clique em Testar cabo e conexão.', 'Leio por alguns minutos pra achar mau contato. Não gravo nada.'],
  }[wanted];
  return $(wanted).disabled ? ['Agora não dá.', $(wanted).title || 'Esse botão está travado nesse momento. Veja se outro disco está trabalhando.'] : [...say, wanted];
}
function showTip() {
  document.querySelectorAll('.here').forEach(x => x.classList.remove('here'));
  $('tip').hidden = !wanted || viewing; document.body.classList.toggle('helping', !$('tip').hidden);
  if ($('tip').hidden) return;
  const [title, text, button] = nextStep(disks.find(d => d.id === current));
  if ($('tipTitle').textContent !== title) $('tipTitle').textContent = title;
  if ($('tipText').textContent !== text) $('tipText').textContent = text;
  const panel = button && $(button).closest('[data-panel]'), door = panel?.hidden && [...$('tabs').children].find(x => x.dataset.tab === panel.dataset.panel);
  if (door) { door.classList.add('here'); $('tipTitle').textContent = `Abra a aba ${door.textContent}.`; } else if (button) $(button).classList.add('here');
}
document.addEventListener('click', e => { if (wanted && wanted !== 'check' && e.target.closest?.('button')?.id === wanted) { wanted = null; showTip(); } }); // chegou onde queria

