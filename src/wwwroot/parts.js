/* Partições: o desenho mostra o plano. Quem faz a conta e segura o que não pode é o Partitions.cs. */
const MB = 2 ** 20, GB = 2 ** 30;
const amount = b => b >= 1000 * GB ? nf(b / GB / 1024, 2) + ' TB' : b >= GB ? nf(b / GB, b < 100 * GB ? 1 : 0) + ' GB' : nf(b / MB) + ' MB';
const partTitle = p => p.letter ? `${p.letter}: ${p.label}`.trim() : p.label || (p.kind !== 'Dados' ? p.kind : 'Sem letra');
let partMode = null;

function receiveParts(m) {
  const s = of(m.id);
  if (m.type === 'parts') s.partAsked = false;
  if (m.type === 'parts') s.part = m.error ? { error: m.error, steps: [] } : { real: m.layout, plan: m.layout, stamp: m.layout.stamp, free: m.free, half: m.half, steps: [], says: [], mins: s.part?.mins ?? {}, pick: s.partPick ?? null };
  else if (!s.part) return;
  else if (m.type === 'partMin') { s.part.mins[m.start] = m.min ?? -1; if ($('partBox').open && partMode?.id === m.id && partMode.p?.start === m.start) limits(); }
  else if (m.changed) { s.part = null; s.partNote = m.error; if ($('partBox').open) $('partBox').close(); }
  else if (m.error) { if ($('partBox').open) { $('partError').textContent = m.error; $('partError').hidden = false; } else s.partNote = m.error; }
  else { Object.assign(s.part, { plan: m.layout, steps: m.steps, says: m.says, frames: m.frames }); s.partNote = null; if ($('partBox').open) $('partBox').close(); }
  if (m.id === current) drawView();
}
const plan = (id, steps) => { const s = of(id); s.partNote = null; post({ cmd: 'partPlan', id, stamp: s.part.stamp, steps }); };
const forget = s => { if (s.part) Object.assign(s.part, { stale: true, steps: [], says: [], plan: s.part.real, run: null }); }; // relê, mas deixa o desenho na tela enquanto isso
const add = (id, ...more) => plan(id, [...of(id).part.steps, ...more]);

function pieces(d) {
  if (d.style === 'RAW') return [{ start: 0, length: d.size, raw: true }];
  return [...d.parts, ...d.gaps.map(g => ({ ...g, gap: true }))].sort((a, b) => a.start - b.start);
}
const room = (d, p) => { const g = d.gaps.find(g => g.start >= p.start + p.length && g.start - p.start - p.length < MB); return g ? g.start + g.length - p.start : p.length; };
const elastic = (d, p) => !p.gap && !p.raw && !p.fresh && p.kind === 'Dados' && p.system === 'NTFS' && !d.extended;
const reach = (d, p) => { const g = d.gaps.find(g => g.start + g.length <= p.start && p.start - g.start - g.length < MB); return [g ? g.start : Math.ceil(p.start / MB) * MB, p.start + room(d, p)]; };
const known = p => ['NTFS', 'exFAT', 'FAT32'].includes(p.system);
const movable = (d, p) => !p.gap && !p.raw && !p.fresh && !p.guard && !d.windows && !d.extended && p.kind === 'Dados' && known(p) && p.start >= 512 && (([lo, hi]) => hi - lo - p.length >= 8 * MB)(reach(d, p));
/* Quem pode ficar com os arquivos de quem. A conta de verdade é do Partitions.cs. */
function joins(d, p) {
  if (p.gap || p.raw || p.fresh || d.windows || d.extended) return []; const line = [...d.parts].sort((a, b) => a.start - b.start), i = line.findIndex(q => q.start === p.start), out = [];
  for (const n of [line[i - 1], line[i + 1]]) if (n && !n.fresh) for (const [keep, gone] of [[p, n], [n, p]]) if (keep.system === 'NTFS' && keep.kind === 'Dados' && keep.letter && gone.letter && gone.kind === 'Dados' && known(gone) && !gone.guard && (keep.start < gone.start || !keep.guard)) out.push([keep, gone]);
  return out;
}
const blocked = (d, s) => !!s.part?.half || s.report?.verdict.level === 'ruim' || !admin;

function acts(disk, s, p) {
  const id = disk.id, d = s.part.plan, open = mode => () => openPart(mode, id, p); if (blocked(disk, s)) return p.letter && !p.fresh ? [['Abrir', () => post({ cmd: 'open', id, letter: p.letter })]].slice(1) : [];
  if (p.raw) return disk.flash ? [[$('fixFlash').textContent, () => doAsk('fixFlash')]] : [['Criar tabela GPT', () => add(id, { op: 'init', system: 'GPT' })], disk.size <= 2 ** 41 && ['Criar tabela MBR', () => add(id, { op: 'init', system: 'MBR' })]].filter(Boolean);
  if (p.gap && d.extended && !d.windows) return [['Converter pra GPT', () => add(id, { op: 'table', system: 'GPT' }), 'now']];
  if (p.gap) return d.extended || (d.style === 'MBR' && d.parts.length >= 4) ? [] : [['Criar partição', open('create')]];
  if (p.fresh) return [];
  if (disk.flash && !p.system && p.kind === 'Dados' && !p.guard) return [[$('fixFlash').textContent, () => doAsk('fixFlash'), 'now']]; // pendrive que o Windows não abre: refaz tudo de uma vez
  if (p.kind === 'Linux' || p.kind === 'Dados' && !p.system && !p.guard) return [!s.part.steps.length && ['Abrir pastas', () => openAlien(id, p.start), 'now'], !p.guard && !d.windows && ['Formatar', open('format'), 'bad'], !p.guard && !d.windows && ['Apagar', () => add(id, { op: 'delete', start: p.start }), 'bad']].filter(Boolean);
  const free = !p.guard && !d.windows, el = elastic(d, p), still = !s.part.steps.length;
  return [el && ['Mudar tamanho', open('resize')], el && !(d.style === 'MBR' && d.parts.length >= 4) && ['Dividir', open('split')],
    movable(d, p) && ['Mover', open('move')], joins(d, p).length && ['Juntar com a vizinha', open('merge')], still && p.kind === 'Dados' && known(p) && !p.guard && p.start >= 512 && ['Clonar partição', () => openClone(id, p)],
    p.system === 'FAT32' && p.letter && !p.guard && ['Converter em NTFS', () => add(id, { op: 'ntfs', start: p.start })],
    p.letter && ['NTFS', 'exFAT', 'FAT32'].includes(p.system) && ['Trocar nome', open('label')], !p.guard && p.system && [p.letter ? 'Trocar letra' : 'Dar uma letra', open('letter')],
    still && p.system && p.kind === 'Dados' && ['Procurar erros', () => { begin(id, 'parts', 'Procurando erros em ' + partTitle(p)); post({ cmd: 'partCheck', id, start: p.start, fix: false }); }],
    still && s.partBroken === p.start && !p.guard && ['Consertar erros', () => askSure(id, `Vou consertar os erros de ${partTitle(p)}. Feche os programas que usam ela. Se tiver arquivo sem cópia, copie antes.`, () => { $('sureBox').close(); begin(id, 'parts', 'Consertando ' + partTitle(p)); post({ cmd: 'partCheck', id, start: p.start, fix: true }); }, { title: 'Consertar os erros?', yes: 'Sim, consertar' }), 'now'],
    free && p.kind === 'Dados' && ['Formatar', open('format'), 'bad'], free && ['Apagar', () => add(id, { op: 'delete', start: p.start }), 'bad']].filter(Boolean);
}

function drawParts(disk, s) {
  if ($('partPanel').hidden) return;
  const x = s.part;
  if ((!x || x.stale) && !s.busy && !s.partAsked) { s.partAsked = true; post({ cmd: 'partLoad', id: disk.id }); }
  drawRun(s); drawHalf(s); drawTools(disk, s);
  if (!x) { $('partAbout').textContent = 'Lendo as partições...'; $('partMap').replaceChildren(); $('partPick').hidden = $('partPlan').hidden = $('partNote').hidden = true; return; }
  if (x.error) { $('partAbout').textContent = x.error; $('partMap').replaceChildren(); $('partPick').hidden = $('partPlan').hidden = true; return; }
  // Aplicando: o desenho anda junto com o disco, uma mudança por vez.
  const run = s.busy === 'parts' && x.run, d = !run ? x.plan : run.at < 0 ? x.real : run.frames[run.at], list = pieces(d), free = d.gaps.reduce((a, g) => a + g.length, 0);
  $('partAbout').textContent = d.style === 'RAW' ? 'Esse disco não tem tabela de partições. Crie uma pra começar.' : `Tabela ${d.style} · ${d.parts.length} ${d.parts.length === 1 ? 'partição' : 'partições'} · ${free ? amount(free) + ' livres' : 'sem espaço livre fora delas'}`;
  $('partAbout').title = 'Os tamanhos aqui são os que o Windows mostra. Por isso um disco de 2 TB aparece com 1,82 TB.';
  const target = run && run.at >= 0 ? run.steps[run.at].start : null; let at = list.find(p => p.start === (target ?? x.pick) || p.was === (target ?? x.pick)); if (!at) at = [...list].sort((a, b) => b.length - a.length)[0]; x.pick = s.partPick = at.start;
  drawMap(disk, s, d, list, at, target);
  if (s.busy || x.half) { $('partPick').hidden = $('partPlan').hidden = $('partNote').hidden = true; return; }
  if (elastic(d, at) && !blocked(disk, s) && x.mins[at.start] == null && !x.stale) { x.mins[at.start] = 0; post({ cmd: 'partMin', id: disk.id, start: at.start }); }
  const note = s.partNote ?? (s.report?.verdict.level === 'ruim' ? 'Esse disco está em vermelho. Aqui eu só mostro: mexer nas partições pode terminar de matar ele. Salve com o Resgate pra arquivo.' : !admin ? 'Abra o app como administrador pra mudar as partições.' : '');
  $('partNote').hidden = !note; say($('partNote'), note);
  $('partPick').hidden = false; $('partName').textContent = at.raw ? 'Disco sem tabela' : at.gap ? 'Espaço livre' : partTitle(at);
  $('partInfo').textContent = [amount(at.length), at.system || (at.gap || at.raw ? '' : at.kind === 'Dados' ? 'formato que o Windows não abre' : at.kind), at.used != null && !at.fresh ? `${amount(at.used)} usados` : '', at.fresh ? 'vai ser criada' : ''].filter(Boolean).join(' · ');
  const a = acts(disk, s, at);
  $('partActs').replaceChildren(...a.map(([name, run, tone], i) => { const b = el('button', name, tone === 'now' ? 'primary now' : (at.gap || at.raw) && !i ? 'primary now' : 'ghost' + (tone ? ' danger' : '')); b.onclick = run; return b; }));
  $('partWhy').textContent = at.fresh ? 'Ela ainda só existe no desenho. Pra mudar de ideia, use Desfazer.' : at.guard && !at.gap ? `${at.guard} Por isso não apago nem formato.` : d.windows && !at.gap && !at.raw ? 'No disco do Windows eu não apago nem formato nada.'
    : at.raw ? (disk.flash ? '' : 'GPT serve pra quase tudo. MBR é só pra aparelho ou PC antigo.') : at.gap ? (a.length || blocked(disk, s) ? '' : d.extended ? 'Esse disco usa partição estendida, um jeito antigo. Ainda não crio nada nele.' : 'MBR só aceita 4 partições. Apague uma pra criar outra.')
    : disk.flash && !at.system && at.kind === 'Dados' ? 'O Windows não consegue abrir. Se tem arquivo importante, use Recuperar arquivos antes: consertar apaga tudo.'
    : at.kind === 'Linux' ? 'É do Linux, e o Windows não abre. Use Abrir pastas pra ver os arquivos.' : at.system === 'FAT32' && at.letter && !at.guard ? 'Pra mudar o tamanho ou guardar arquivo acima de 4 GB, use Converter em NTFS.' : !elastic(d, at) && at.system ? 'Só NTFS muda de tamanho sem perder arquivos.' : elastic(d, at) && room(d, at) === at.length && movable(d, at) ? 'O espaço livre está antes dela. Use Mover pra encostar no começo, e depois Mudar tamanho.' : elastic(d, at) && room(d, at) === at.length ? 'Pra aumentar, precisa ter espaço livre logo depois dela.' : elastic(d, at) ? movable(d, at) ? 'No desenho, arraste a borda pra mudar o tamanho, ou ela inteira pra mover.' : 'Dá pra arrastar a borda dela no desenho.' : '';
  say($('partWhy'), $('partWhy').textContent); // nome de ferramenta vira botão
  $('partWhy').hidden = !$('partWhy').textContent;
  $('partPlan').hidden = !x.steps.length; $('partSteps').replaceChildren(...x.says.map((t, i) => el('li', t, ['delete', 'format', 'merge', 'clear'].includes(x.steps[i].op) ? 'bad' : null)));
}

/* Cada pedaço do desenho é o mesmo elemento do começo ao fim: assim ele cresce, encolhe e troca de cor em vez de pular. */
const segments = new Map(); let mapOf = null;
function drawMap(disk, s, d, list, at, target) {
  const map = $('partMap'), first = mapOf !== disk.id, seen = new Set(); if (first) { segments.clear(); map.replaceChildren(); mapOf = disk.id; }
  list.forEach((p, i) => {
    const key = p.raw ? 'raw' : p.gap ? 'livre' + (p.start + p.length) : p.was || p.start; seen.add(key); let b = segments.get(key);
    if (!b || !b.isConnected) { b = segment(); segments.set(key, b); if (!first) { b.classList.add('enter'); b.style.flexGrow = 0; } map.insertBefore(b, map.children[i] ?? null); void b.offsetWidth; b.classList.remove('enter'); } else if (map.children[i] !== b) map.insertBefore(b, map.children[i] ?? null);
    b.style.flexShrink = b.style.flexBasis = ''; b.classList.remove('moving'); b.style.flexGrow = Math.max(p.length / d.size, .0001) * 1000; fillSegment(b, disk, s, d, p, p === at, target != null && p === at);
  });
  for (const [key, b] of segments) if (!seen.has(key)) { b.remove(); segments.delete(key); }
}
function segment() { const b = el('button', null, 'seg'); b.setAttribute('role', 'option'); b.append(el('i'), el('b'), el('span'), el('small')); return b; }
function fillSegment(b, disk, s, d, p, on, working) {
  const [fill, name, long, kind] = b.children, put = (x, v) => { if (x.textContent !== v) x.textContent = v; };
  b.setAttribute('aria-selected', on); b.dataset.fs = p.gap || p.raw ? 'gap' : p.kind !== 'Dados' ? 'sys' : ['NTFS', 'exFAT', 'FAT32'].includes(p.system) ? p.system : 'other';
  b.classList.toggle('fresh', !!p.fresh && !s.busy); b.classList.toggle('working', working);
  fill.style.width = p.used && p.length ? Math.min(100, 100 * p.used / p.length) + '%' : 0;
  put(name, p.raw ? 'Sem tabela' : p.gap ? 'Livre' : partTitle(p)); put(long, amount(p.length)); put(kind, p.system || '');
  b.title = `${p.gap ? 'Livre' : p.raw ? 'Sem tabela' : partTitle(p)}, ${amount(p.length)}${p.used ? `, ${amount(p.used)} usados` : ''}`;
  const pick = () => { s.part.pick = s.partPick = p.start; if (wanted === 'partMap') { wanted = null; showTip(); } };
  b.onclick = s.busy ? null : () => { if (dragged) { dragged = false; return; } pick(); drawView(); b.focus(); };
  b.ondblclick = s.busy ? null : () => { const list = acts(disk, s, p), go = list.find(a => ['Criar partição', 'Mudar tamanho', 'Trocar nome'].includes(a[0])); go?.[1](); };
  b.oncontextmenu = e => { e.preventDefault(); e.stopPropagation(); if (s.busy) return; pick(); drawView(); partMenu(disk, s, p, e.clientX, e.clientY); };
  let h = b.querySelector('em'); const can = !s.busy && elastic(d, p) && !blocked(disk, s);
  if (can && !h) { h = el('em'); h.title = 'Arraste pra mudar o tamanho'; b.append(h); } else if (!can) h?.remove();
  if (can) h.onpointerdown = e => drag(e, disk.id, s, p, b);
  const loose = !s.busy && !blocked(disk, s) && movable(d, p); b.classList.toggle('loose', loose); b.onpointerdown = loose ? e => { if (e.button === 0 && e.target.tagName !== 'EM') carry(e, disk.id, s, p, b); } : null;
}
$('partMap').onkeydown = e => {
  const s = of(current); if (!s.part || s.busy) return; const all = [...$('partMap').children], i = all.indexOf(document.activeElement), to = { ArrowRight: all[i + 1], ArrowLeft: all[i - 1] }[e.key];
  if (to) { e.preventDefault(); to.click(); }
};
document.addEventListener('keydown', e => { if (e.ctrlKey && e.key.toLowerCase() === 'z' && tab === 'parts' && !viewing && !document.querySelector('dialog[open]') && !of(current).busy && of(current).part?.steps.length) { e.preventDefault(); $('partUndo').click(); } });

/* Enquanto aplica, a lista mostra o que já foi, o que está fazendo e o que falta */
function drawRun(s) {
  const on = s.busy === 'parts', run = s.part?.run, l = s.partLive; $('partRun').hidden = !on; if (!on) return;
  $('partRunTitle').textContent = run ? 'Aplicando mudanças' : s.stage; $('partRunText').textContent = run ? 'Não desligue o PC nem tire o disco.' : 'Pode demorar se a partição for grande.';
  if (l) $('partRunText').textContent = `${l.stage}: ${nf(l.pct)}%` + (l.mbps ? ` · ${nf(l.mbps)} MB/s` : '') + (l.secondsLeft > 0 ? ` · ${leftText(l.secondsLeft)}` : '') + '. Não tire o disco.';
  $('partRunBar').classList.toggle('open', !run && !l); $('partRunBar').firstElementChild.style.width = run ? 100 * Math.max(0, run.at + (l ? l.pct / 100 : .5)) / run.steps.length + '%' : l ? l.pct + '%' : '';
  const list = $('partRunSteps'); if (!run) { list.replaceChildren(); return; }
  if (list.run !== run || !list.children.length) { list.run = run; list.replaceChildren(...run.says.map(t => el('li', t))); }
  [...list.children].forEach((li, i) => { li.className = i < run.at ? 'done' : i === Math.max(0, run.at) ? 'doing' : ''; });
}
const leftText = t => t < 90 ? 'falta cerca de 1 minuto' : t < 5400 ? `faltam uns ${nf(t / 60)} minutos` : `faltam umas ${nf(t / 3600, 1)} horas`;
/* Parou no meio de mover: o disco só faz isso até terminar */
function drawHalf(s) {
  const h = !s.busy && s.part?.half; $('partHalf').hidden = !h; if (!h) return;
  $('halfTitle').textContent = `${h.name} parou no meio da mudança, em ${nf(h.pct)}%`; $('halfText').textContent = 'Os arquivos estão inteiros, mas ela só volta a aparecer no Windows quando terminar. Não crie nada nesse espaço.'; $('halfGo').textContent = h.back ? 'Continuar voltando' : 'Continuar'; $('halfBack').hidden = h.back;
}
const resume = back => { const id = current; begin(id, 'parts', back ? 'Voltando como estava' : 'Terminando de mover'); of(id).partLive = null; post({ cmd: 'partResume', id, back }); };
$('halfGo').onclick = () => resume(!!of(current).part.half.back);
$('halfBack').onclick = () => resume(true);
$('halfDrop').onclick = () => { const id = current, h = of(id).part.half; askSure(id, `${h.name} tem ${amount(h.length)}. Se desistir, ela some, e os arquivos dela não voltam por aqui. O certo é Continuar.`, () => { $('sureBox').close(); post({ cmd: 'partDrop', id, confirmed: true }); }, { title: 'Perder essa partição?', yes: 'Sim, perder' }); };

/* Clonar: escolhe o espaço livre (partição) ou o disco inteiro (apaga o destino) */
let cloning = null;
function openClone(id, p) {
  cloning = { id, p, spot: null }; $('cloneTitle').textContent = p ? `Clonar ${partTitle(p)}` : 'Clonar o disco inteiro'; $('cloneError').hidden = true; $('cloneYes').disabled = true; $('cloneSwap').querySelector('input').checked = false; $('cloneSwap').hidden = p ? !p.letter : false;
  $('cloneText').textContent = p ? 'Faço uma cópia igual num espaço livre e confiro tudo. A original fica como está, mas não dá pra usar ela enquanto copio.' : 'O outro disco fica com as mesmas partições e arquivos, e eu confiro tudo. Só copio onde tem arquivo. Tudo que está no destino vai ser apagado.';
  $('cloneList').replaceChildren(el('p', 'Procurando onde cabe...')); $('cloneBox').showModal(); post({ cmd: 'cloneSetup', id, ...(p ? { start: p.start } : {}) });
}
function receiveClone(m) {
  if (!$('cloneBox').open || cloning?.id !== m.id) return; if (m.error) { $('cloneList').replaceChildren(); $('cloneError').textContent = m.error; $('cloneError').hidden = false; return; }
  const list = m.spots.sort((a, b) => !!a.why - !!b.why).map(q => {
    const d = disks.find(x => x.id === q.disk); if (!d) return null; const s = of(d.id), l = el('label'), i = el('input'), t = el('span'); i.type = 'radio'; i.name = 'cloneGoal'; i.disabled = !!q.why; i.onchange = () => { cloning.spot = q; $('cloneYes').disabled = false; };
    t.append(el('b', (s.nick ? s.nick + ' · ' : '') + (s.report?.smart?.model ?? d.model)), el('small', [q.length ? `${amount(q.length)} livres` : size(d.size), d.bus, d.letters.map(x => x + ':').join(' '), d.serial && 'serial ' + d.serial].filter(Boolean).join(' · '))); if (q.why) t.append(el('small', q.why, 'no'));
    l.append(i, kindBadge(d), t); return l;
  }).filter(Boolean);
  $('cloneList').replaceChildren(...(list.length ? list : [el('p', 'Ligue outro disco, e ele aparece aqui.')]));
}
/* O que vale pro disco inteiro fica embaixo do desenho */
function drawTools(disk, s) {
  const x = s.part, d = x?.plan, id = disk.id, off = !!s.busy || !x?.real || x.half || blocked(disk, s) || disk.isSystem, line = off ? [] : [...d.parts].sort((a, b) => a.start - b.start), still = !x?.steps?.length;
  const list = disk.isSystem && !s.busy && admin && x?.real ? [['Levar o Windows pra outro disco', () => openWin(id)]] : off ? [] : [['Formatar pra aparelho', () => openKit(id)],
    d.style !== 'RAW' && line.some(p => movable(d, p) && p.start - reach(d, p)[0] >= 8 * MB) && ['Encostar tudo', () => add(id, { op: 'pack' })],
    line.some(p => p.kind === 'Dados') && still && ['Clonar disco', () => openClone(id, null)],
    line.length > 0 && still && (d.style === 'MBR' ? ['Converter pra GPT', () => add(id, { op: 'table', system: 'GPT' })] : disk.size <= 2 ** 41 && ['Converter pra MBR', () => add(id, { op: 'table', system: 'MBR' })]),
    still && (d.style === 'RAW' || d.gaps.length > 0) && ['Procurar partição perdida', () => lostScan(id, false)],
    line.length > 0 && ['Apagar todas', () => add(id, { op: 'clear' }), 'bad']].filter(Boolean);
  $('partTools').hidden = !list.length; $('partTools').replaceChildren(...list.map(([name, run, tone]) => { const b = el('button', name, 'ghost' + (tone ? ' danger' : '')); b.onclick = run; return b; }));
}

/* Formatar pra videogame, TV, Linux... A lista vem do DeviceKit.cs */
let kitting = null;
function openKit(id) { kitting = { id, pick: null }; $('kitTitle').textContent = 'Formatar pra qual aparelho?'; $('kitText').textContent = 'Eu apago tudo e deixo do jeito que ele aceita.'; $('kitList').replaceChildren(el('p', 'Vendo o que serve nesse disco...')); $('kitList').hidden = false; $('kitHow').hidden = $('kitNameBox').hidden = true; $('kitYes').hidden = false; $('kitYes').disabled = true; $('kitYes').textContent = 'Formatar'; $('kitNo').textContent = 'Cancelar'; $('kitBox').showModal(); post({ cmd: 'kits', id }); }
const kitSteps = list => { $('kitHow').hidden = !list.length; $('kitSteps').replaceChildren(...list.map(t => el('li', t))); };
const systemName = q => ({ VAZIO: 'sem partição', ext4: 'ext4 (Linux)' })[q] ?? q;
function receiveKits(m) {
  if (!$('kitBox').open || kitting?.id !== m.id) return; const out = []; let group = null;
  for (const k of m.list) {
    if (k.group !== group) out.push(el('h4', group = k.group)); const l = el('label'), i = el('input'), t = el('span'); i.type = 'radio'; i.name = 'kit'; i.disabled = !!k.why;
    i.onchange = () => { kitting.pick = k; kitSteps(k.steps); $('kitNameBox').hidden = k.system === 'VAZIO'; $('kitYes').disabled = false; $('kitHow').scrollIntoView({ block: 'nearest' }); };
    t.append(el('b', k.name), el('small', k.about + (k.system === 'VAZIO' || k.about.includes(k.system) ? '' : ` Fica em ${systemName(k.system)}.`))); if (k.why) t.append(el('small', k.why, 'no')); l.append(i, t); out.push(l);
  }
  $('kitList').replaceChildren(...out);
}
function kitDone(m) {
  if (document.querySelector('dialog[open]')) return; kitting = { id: m.id, letter: m.letter, done: true }; $('kitTitle').textContent = 'Pronto. Agora é com você'; $('kitText').textContent = m.name + (m.letter ? `, na letra ${m.letter}:` : ''); $('kitList').hidden = $('kitNameBox').hidden = true; kitSteps(m.steps);
  $('kitYes').hidden = !m.letter; $('kitYes').disabled = false; $('kitYes').textContent = 'Abrir a pasta'; $('kitNo').textContent = 'Fechar'; $('kitBox').showModal();
}
$('kitNo').onclick = () => $('kitBox').close();
$('kitYes').onclick = () => {
  const { id, pick, letter, done } = kitting; $('kitBox').close(); if (done) { post({ cmd: 'open', id, letter }); return; } const name = $('kitName').value;
  askSure(id, `Vai ficar pronto pra: ${pick.name}. Tudo que está nele some.`, () => { $('sureBox').close(); if (of(id).busy) return; begin(id, 'prepare', 'Limpando'); post({ cmd: 'kit', id, kit: pick.id, name, confirmed: true }); });
};
for (const b of ['kit', 'kitPen']) $(b).onclick = () => openKit(current);

/* Partição que sumiu da tabela */
let losing = null;
function lostScan(id, whole) { begin(id, 'parts', 'Procurando partição perdida'); of(id).partLive = null; post({ cmd: 'lostScan', id, whole }); }
function receiveLost(m) {
  if (document.querySelector('dialog[open]')) return; losing = m; const n = m.list.length, crash = m.list.some((a, i) => m.list.some((b, k) => k > i && a.start < b.start + b.length && b.start < a.start + a.length));
  $('lostTitle').textContent = n ? n === 1 ? 'Achei uma partição perdida' : `Achei ${n} partições perdidas` : 'Não achei nenhuma';
  $('lostText').textContent = n ? 'Eu só ponho ela de volta na tabela, sem mexer nos arquivos.' + (crash ? ' Algumas ocupam o mesmo lugar, porque são de épocas diferentes: marque uma delas.' : '') : m.whole ? m.stopped ? 'Você parou antes do fim.' : 'Olhei o disco todo. Se os arquivos importam, use Recuperar arquivos.' : 'Olhei só onde elas costumam começar. No disco todo demora mais, e num HD grande pode levar horas.';
  $('lostList').replaceChildren(...m.list.map((q, i) => { const l = el('label'), c = el('input'), t = el('span'); c.type = 'checkbox'; c.checked = !crash; c.onchange = lostReady; t.append(el('b', `${amount(q.length)} em ${q.system}`), el('small', `Começa em ${amount(q.start)} do disco`)); l.append(c, t); return l; }));
  $('lostWhole').hidden = m.whole && !m.stopped; $('lostYes').hidden = !n; lostReady(); say($('lostText'), $('lostText').textContent); $('lostBox').showModal();
}
const lostPicks = () => losing.list.filter((_, i) => $('lostList').children[i].querySelector('input').checked);
function lostReady() { $('lostYes').disabled = !losing.list.length || !lostPicks().length; }
$('lostNo').onclick = () => $('lostBox').close();
$('lostWhole').onclick = () => { $('lostBox').close(); lostScan(losing.id, true); };
$('lostYes').onclick = () => { const list = lostPicks(), id = losing.id; $('lostBox').close(); begin(id, 'parts', 'Trazendo de volta'); of(id).partLive = null; post({ cmd: 'lostBack', id, list }); };
$('cloneNo').onclick = () => $('cloneBox').close();
$('cloneYes').onclick = () => {
  const { id, p, spot } = cloning; $('cloneBox').close();
  const go = () => { if ($('sureBox').open) $('sureBox').close(); const s = of(id); if (s.busy) return; begin(id, 'parts', p ? `Clonando ${partTitle(p)}` : 'Clonando o disco'); s.partLive = null; post({ cmd: 'clone', id, target: spot.disk, confirmed: true, swap: $('cloneSwap').querySelector('input').checked, ...(p ? { start: p.start, at: spot.start } : {}) }); };
  if (p) go(); else askSure(spot.disk, 'Esse é o DESTINO: tudo que está nele vai sumir, pra receber o clone. O disco original só vai ser lido.', go);
};

function partMenu(disk, s, p, x, y) {
  const list = acts(disk, s, p); if (!list.length) return; const menu = $('menu'), box = el('div');
  for (const [name, run, tone] of list) { const b = el('button', name, tone === 'bad' ? 'bad' : null); b.setAttribute('role', 'menuitem'); b.tabIndex = -1; b.onclick = () => { closeMenu(); run(); }; box.append(b); }
  menu.replaceChildren(el('p', p.gap ? 'Espaço livre' : p.raw ? 'Disco sem tabela' : partTitle(p), 'menuName'), box); menuBack = $('partMap').querySelector('[aria-selected=true]'); menu.hidden = false; menu.scrollTop = 0;
  menu.style.left = Math.max(8, Math.min(x, innerWidth - menu.offsetWidth - 8)) + 'px'; menu.style.top = Math.max(8, Math.min(y, innerHeight - menu.offsetHeight - 8)) + 'px'; menu.querySelector('button').focus({ preventScroll: true });
}

/* Arrastar a borda: a régua é a partição mais o espaço livre colado nela */
let dragged = false;
function floor(s, p) { const min = s.part.mins[p.start]; return Math.max(min > 0 ? min : 0, 16 * MB, p.used != null ? Math.ceil(p.used / MB) * MB + 64 * MB : 0); }
function drag(e, id, s, p, seg) {
  e.preventDefault(); e.stopPropagation(); const d = s.part.plan, next = seg.nextElementSibling?.dataset.fs === 'gap' ? seg.nextElementSibling : null, max = room(d, p), left = seg.getBoundingClientRect().left, wide = (next && max > p.length ? next.getBoundingClientRect().right : seg.getBoundingClientRect().right) - left;
  if (s.part.mins[p.start] == null) { s.part.mins[p.start] = 0; post({ cmd: 'partMin', id, start: p.start }); }
  const handle = e.target; handle.setPointerCapture(e.pointerId); let to = p.length;
  handle.onpointermove = q => {
    to = Math.max(Math.min(floor(s, p), p.length), Math.min(max, Math.round((q.clientX - left) / wide * max / MB) * MB)); if (max - to < max / 200) to = max;
    seg.children[2].textContent = amount(to); seg.classList.add('moving'); seg.style.flex = `0 0 ${Math.max(20, to / max * wide)}px`; if (next && max > p.length) next.style.flex = `0 0 ${Math.max(0, wide - to / max * wide)}px`;
  };
  handle.onpointerup = handle.onpointercancel = q => { handle.onpointermove = handle.onpointerup = handle.onpointercancel = null; dragged = true; setTimeout(() => { dragged = false; }); s.part.pick = s.partPick = p.start; if (q.type === 'pointerup' && to !== p.length) add(id, { op: 'resize', start: p.start, length: to }); else drawView(); }; // o desenho fica onde soltou até o plano voltar
}

/* Arrastar a partição inteira pelo espaço livre dos lados */
function carry(e, id, s, p, b) {
  const [lo, hi] = reach(s.part.plan, p), free = hi - lo - p.length, side = x => x?.dataset.fs === 'gap' ? x.getBoundingClientRect().width : 0, before = p.start - lo >= MB ? side(b.previousElementSibling) : 0, wide = before + (hi - p.start - p.length >= MB ? side(b.nextElementSibling) : 0), x0 = e.clientX; let to = p.start, on = false;
  const stop = q => {
    removeEventListener('pointermove', move); removeEventListener('pointerup', stop); removeEventListener('pointercancel', stop); b.style.transform = ''; b.classList.remove('carried'); if (!on) return;
    dragged = true; setTimeout(() => { dragged = false; }); s.part.pick = s.partPick = p.start; if (q.type === 'pointerup' && Math.abs(to - p.start) >= 8 * MB) add(id, { op: 'move', start: p.start, to }); else drawView();
  };
  const move = q => {
    const dx = Math.max(-before, Math.min(wide - before, q.clientX - x0)); if (!on && Math.abs(q.clientX - x0) < 6) return; on = true; b.classList.add('carried'); b.style.transform = `translateX(${dx}px)`;
    const at = wide ? (before + dx) / wide : 0; to = lo + Math.floor((at < .02 ? 0 : at > .98 ? 1 : at) * free / MB) * MB; b.children[2].textContent = `${amount(to - lo)} livres antes`;
  };
  addEventListener('pointermove', move); addEventListener('pointerup', stop); addEventListener('pointercancel', stop);
}

/* Uma janela só: cada ação mostra os campos dela */
function openPart(mode, id, p) {
  const s = of(id), d = s.part.plan; partMode = { mode, id, p }; const has = { create: 'snfl', format: 'fn', resize: 's', split: 'snfl', label: 'n', letter: 'l', move: 's', merge: 'j' }[mode], name = partTitle(p);
  $('partTitle').textContent = { create: 'Criar partição', format: `Formatar ${name}`, resize: `Mudar o tamanho de ${name}`, split: `Dividir ${name}`, label: `Trocar o nome de ${name}`, letter: `Letra de ${name}`, move: `Mover ${name}`, merge: `Juntar ${name} com a vizinha` }[mode];
  $('partText').textContent = { create: 'Uso um pedaço do espaço livre. As outras partições ficam como estão.', format: 'Formatar apaga tudo que está nela. As outras partições ficam como estão.', resize: 'Os arquivos ficam. Mesmo assim, tenha cópia do que é importante: se faltar luz no meio, pode dar problema.', split: 'Tiro um pedaço vazio do final dela e crio outra partição. Os arquivos ficam na primeira.', label: '', letter: 'Programa instalado nela pode parar de abrir se a letra mudar.', move: 'Levo ela com os arquivos e confiro cada pedaço. Pode levar horas se tiver muita coisa. Se faltar luz, dá pra continuar de onde parou.', merge: 'Os arquivos da outra vão pra uma pasta na que fica. Só apago a outra depois de comparar um por um.' }[mode];
  $('partText').hidden = !$('partText').textContent; $('partError').hidden = true;
  for (const [x, box] of [['s', 'partSizeBox'], ['f', 'partFs'], ['n', 'partNameBox'], ['l', 'partLetterBox'], ['j', 'partJoin']]) $(box).hidden = !has.includes(x);
  $('partLabel').value = mode === 'format' || mode === 'label' ? p.label : ''; const taken = new Set(d.parts.map(q => q.letter));
  const free = [...new Set([...s.part.free, ...s.part.real.parts.map(q => q.letter).filter(Boolean)])].sort().filter(l => !taken.has(l));
  $('partLetter').replaceChildren(...[...(mode === 'letter' ? (p.letter ? [['', 'Sem letra: some do Explorador']] : []) : [['', 'O Windows escolhe']]), ...free.map(l => [l, l + ':'])].map(([v, t]) => { const o = el('option', t); o.value = v; return o; }));
  if (mode === 'letter' && p.letter && free.length) $('partLetter').value = free[0];
  if (mode === 'merge') $('joinList').replaceChildren(...joins(d, p).map(([keep, gone], i) => { const l = el('label'), r = el('input'), t = el('span'); r.type = 'radio'; r.name = 'join'; r.checked = !i; r.pair = [keep.start, gone.start]; t.append(el('b', `Fica ${partTitle(keep)}`), el('small', `Recebe os arquivos de ${partTitle(gone)}${gone.used ? `, ${amount(gone.used)}` : ''}${gone.start < keep.start ? '. Demora mais, porque ela precisa andar pro começo' : ''}`)); l.append(r, t); return l; }));
  $('partSizeName').textContent = mode === 'move' ? 'Espaço livre que fica antes dela' : mode === 'split' ? 'Tamanho da nova partição' : 'Tamanho';
  if (has.includes('s')) { if (mode !== 'create' && mode !== 'move' && s.part.mins[p.start] == null) { s.part.mins[p.start] = 0; post({ cmd: 'partMin', id, start: p.start }); } partMode.at = null; limits(); }
  systems(); $('partBox').showModal(); if (has === 'n') $('partLabel').select();
}
function limits() {
  const { mode, id, p } = partMode, s = of(id), d = s.part.plan, low = mode === 'create' ? 16 * MB : Math.min(floor(s, p), p.length);
  const [lo, hi] = mode === 'move' ? reach(d, p) : [], [min, max] = mode === 'move' ? [0, Math.floor((hi - lo - p.length) / MB) * MB] : mode === 'create' ? [16 * MB, p.length] : mode === 'split' ? [16 * MB, Math.max(16 * MB, Math.floor((p.length - low) / MB) * MB)] : [low, room(d, p)];
  Object.assign(partMode, { min, max }); partMode.at = Math.max(min, Math.min(max, partMode.at ?? (mode === 'move' ? (p.start - lo >= 8 * MB ? 0 : max) : mode === 'create' ? max : mode === 'split' ? Math.round(max / 2 / MB) * MB : p.length)));
  const r = $('partRange'); r.min = min / MB; r.max = max / MB; r.step = 1; const waiting = mode !== 'create' && mode !== 'move' && s.part.mins[p.start] === 0;
  $('partLimit').textContent = `de ${amount(min)} até ${amount(max)}` + (waiting ? ' (vendo com o Windows até onde dá...)' : ''); sized();
}
function sized(typing) {
  const m = partMode; $('partRange').value = m.at / MB; if (!typing) $('partSize').value = +(m.at / GB).toFixed(3);
  const whole = m.mode === 'split' ? m.p.length : m.max, [a, b] = $('partMini').children, part = 100 * m.at / whole; a.style.width = (m.mode === 'split' ? 100 - part : part) + '%'; b.style.width = (m.mode === 'split' ? part : 100 - part) + '%'; $('partMini').className = m.mode; a.style.marginLeft = ''; if (m.mode === 'move') { const all = m.max + m.p.length; a.style.marginLeft = 100 * m.at / all + '%'; a.style.width = 100 * m.p.length / all + '%'; b.style.width = 0; } systems();
}
function systems() { const long = partMode.mode === 'format' ? partMode.p.length : partMode.at ?? 0, ok = long <= 32 * GB && long >= 64 * MB; $('partFat').hidden = !ok; if (!ok && $('partFat').querySelector('input').checked) document.querySelector('[name=partSystem]').checked = true; }
$('partRange').oninput = () => { const v = +$('partRange').value * MB; partMode.at = partMode.max - v < MB ? partMode.max : v; sized(); };
$('partSize').oninput = () => { const v = Math.round(+$('partSize').value * 1024) * MB; if (!v) return; partMode.at = Math.max(partMode.min, Math.min(partMode.max, v)); sized(true); };
$('partSize').onchange = () => sized();
$('partNo').onclick = () => $('partBox').close();
$('partYes').onclick = () => {
  const { mode, id, p, at } = partMode, system = document.querySelector('[name=partSystem]:checked').value, name = $('partLabel').value, letter = $('partLetter').value || null; if (!of(id).part) { $('partBox').close(); return; }
  if (mode === 'create') add(id, { op: 'create', start: p.start, length: at, system, name, letter });
  else if (mode === 'move') add(id, { op: 'move', start: p.start, to: reach(of(id).part.plan, p)[0] + at });
  else if (mode === 'merge') { const [start, to] = document.querySelector('[name=join]:checked').pair; add(id, { op: 'merge', start, to }); }
  else if (mode === 'split') add(id, { op: 'resize', start: p.start, length: p.length - at }, { op: 'create', start: p.start + p.length - at, length: at, system, name, letter });
  else add(id, { op: mode, start: p.start, length: mode === 'resize' ? at : 0, system: mode === 'format' ? system : null, name, letter });
};
$('partUndo').onclick = () => { const x = of(current).part; if (!x?.steps.length) return; const cut = x.steps.at(-1).op === 'create' && x.steps.at(-2)?.op === 'resize' && x.steps.at(-2).start + x.steps.at(-2).length === x.steps.at(-1).start ? -2 : -1; plan(current, x.steps.slice(0, cut)); };
$('partClear').onclick = () => plan(current, []);
$('partApply').onclick = () => {
  const id = current, s = of(id), x = s.part, dead = x.steps.map((q, i) => ['delete', 'format', 'clear'].includes(q.op) ? x.says[i] : null).filter(Boolean), { steps, stamp } = x, joined = steps.some(q => q.op === 'merge'), moves = joined || steps.some(q => q.op === 'move');
  const go = () => { $('sureBox').close(); if (s.busy) return; s.message = ''; s.partLive = null; x.run = { at: -1, steps, says: x.says, frames: x.frames }; x.plan = x.real; begin(id, 'parts', 'Aplicando mudanças'); post({ cmd: 'partApply', id, stamp, steps, confirmed: true }); };
  askSure(id, (steps.some(q => q.op === 'clear') ? 'Apagar todas é rápido, mas um programa de recuperação ainda acha os arquivos. Pra sumir de vez, use Zerar disco. ' : '') + (steps.some(q => q.op === 'ntfs') ? 'Converter em NTFS não tem volta sem formatar. ' : '') + (joined ? 'Ao juntar, os arquivos mudam de letra, e a lixeira da que some não vai junto. ' : '') + (moves ? 'Pode levar horas, e dá pra parar e continuar. ' : '') + (dead.length ? `O que está nelas não volta: ${dead.join('; ')}. ` : 'Nada vai ser apagado de propósito, mas tenha cópia do que é importante. ') + 'Não desligue o PC nem tire o disco no meio.', go, { title: dead.length ? 'Vai apagar arquivos. Tem certeza?' : 'Aplicar as mudanças?', yes: dead.length ? 'Sim, apagar e aplicar' : 'Sim, aplicar' });
};

post({ cmd: 'ready' }); // só com todas as telas carregadas
