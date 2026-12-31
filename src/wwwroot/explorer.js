'use strict';
/* Pastas que o Windows não abre: Linux e Xbox 360 */
let alien = null; // disco, partição aberta, pasta e o que está marcado
const alienPost = more => post({ id: alien.id, start: alien.spot.start, length: alien.spot.length, inside: alien.spot.inside, path: alien.path, ...more });
const alienBusy = on => { alien.wait = on; $('alienBox').classList.toggle('waiting', on); alienReady(); };
const alienSay = (text, bad) => { $('alienNote').textContent = text ?? ''; $('alienNote').className = bad ? 'warn' : ''; $('alienNote').hidden = !text; };
function openAlien(id, start) {
  const s = of(id); if (s.busy) return; asking = id; alien = { id, spot: null, path: '/', want: start, picks: new Set(), items: [], ask: null }; $('alienDisk').textContent = about(id);
  $('alienSpots').replaceChildren(el('p', 'Procurando pastas de Linux e Xbox 360...')); $('alienOpen').hidden = true; $('alienOut').hidden = false; alienSay(''); alienAsk(null); alienReady(); $('alienBox').showModal(); post({ cmd: 'alienFind', id });
}
function receiveSpots(m) {
  if (!$('alienBox').open || alien?.id !== m.id) return; if (m.error) { $('alienSpots').replaceChildren(); alienSay(m.error, true); return; }
  $('alienSpots').replaceChildren(...m.spots.map(q => {
    const b = el('button', null, 'spot'); b.append(el('b', q.label || (q.system === '?' ? 'Não consegui abrir' : q.system)), el('small', q.why ?? `${q.system} · ${amount(q.length)}${q.free != null ? ` · ${amount(q.free)} livres` : ''}`)); b.disabled = !!q.why; b.onclick = () => alienEnter(q); b.spot = q; return b;
  }));
  const good = m.spots.filter(q => !q.why);
  $('alienOut').hidden = !good.length;
  if (!m.spots.length) $('alienSpots').replaceChildren(...alienNone(m));
  const go = good.find(q => q.start === alien.want) ?? (good.length === 1 ? good[0] : null); if (go) alienEnter(go);
}
/* Nada de Linux ou Xbox aqui: diz o que é e o que fazer, com o botão junto */
function alienNone(m) {
  const plain = m.plain ?? [], fat = plain.find(p => p.system === 'FAT32' && /xbox/i.test(p.label)) ?? plain.find(p => p.system === 'FAT32'), ready = fat && /xbox/i.test(fat.label), out = [];
  const again = el('button', 'Procurar de novo', 'ghost'); again.onclick = () => openAgain(m.id);
  if (ready) out.push(el('p', `Esse disco está pronto pro Xbox 360 (${fat.letter}:, FAT32), mas ainda está sem as pastas do console. Quem cria elas é o próprio 360, porque ele assina a área escondida com uma chave que só ele tem:`));
  else if (plain.length) out.push(el('p', 'Aqui não tem Linux nem Xbox 360. Esse disco o próprio Windows já abre.'));
  else out.push(el('p', 'Não achei pasta de Linux nem de Xbox 360 nesse disco. HD interno de PlayStation é criptografado, então nenhum programa de PC abre.'));
  if (ready) { const how = el('ol', null, 'steps'); how.append(...['Ligue ele no Xbox 360 e abra Configurações, Sistema, Armazenamento.', 'Escolha o dispositivo USB e mande configurar.', 'Traga de volta pro PC e clique em Procurar de novo. Aí as pastas aparecem aqui.'].map(t => el('li', t))); out.push(how, again); }
  else if (fat) out.push(el('small', 'É pra Xbox 360? As pastas só aparecem depois que você configura ele no console, em Armazenamento.'));
  for (const p of plain) { const b = el('button', `Abrir ${p.letter}: no Windows`, plain.length === 1 && !ready ? 'primary now' : 'ghost'); b.onclick = () => post({ cmd: 'open', id: m.id, letter: p.letter }); out.push(b); }
  return out;
}
const openAgain = id => { $('alienBox').close(); openAlien(id); };
function alienEnter(q) { Object.assign(alien, { spot: q, path: '/', picks: new Set(), items: [] }); for (const b of $('alienSpots').children) b.setAttribute('aria-pressed', b.spot === q); $('alienOpen').hidden = false; $('alienList').replaceChildren(); alienSay(''); alienAsk(null); alienGo('/'); }
function alienGo(path) { alien.path = path; alien.picks.clear(); alienBusy(true); alienPost({ cmd: 'alienList' }); }
function receiveAlien(m) {
  if (!$('alienBox').open || alien?.id !== m.id || !alien.spot) return; alienBusy(false); if (m.error) { alienSay(m.error, true); return; } if (m.start !== alien.spot.start || m.path !== alien.path) return;
  alien.items = m.items; alien.only = m.readOnly; const parts = m.path.split('/').filter(Boolean), names = new Set(m.items.map(i => i.name)); for (const x of alien.picks) if (!names.has(x)) alien.picks.delete(x);
  $('alienPath').replaceChildren(...['', ...parts].flatMap((n, i) => { const b = el('button', n || alien.spot.label || alien.spot.system, 'link'); b.onclick = () => { alienSay(''); alienGo('/' + parts.slice(0, i).join('/')); }; return i ? [el('span', '›'), b] : [b]; }));
  $('alienOnly').textContent = m.readOnly ? `Só dá pra ler: ${m.readOnly}` : ''; $('alienOnly').hidden = !m.readOnly;
  if (m.readOnly?.includes('verificador de erros')) { const b = el('button', 'Já passei o verificador', 'ghost'); b.onclick = () => { alienBusy(true); alienPost({ cmd: 'alienTrust' }); }; $('alienOnly').append(' ', b); }
  const sorted = [...m.items].sort((a, b) => b.folder - a.folder || a.name.localeCompare(b.name, 'pt', { numeric: true })), shown = sorted.slice(0, 1500);
  $('alienList').replaceChildren(...shown.map(n => {
    const row = el('div', null, 'file'), c = el('input'), box = el('div'); c.type = 'checkbox'; c.disabled = !!n.blocked; c.checked = alien.picks.has(n.name); c.setAttribute('aria-label', n.name); c.onchange = () => { c.checked ? alien.picks.add(n.name) : alien.picks.delete(n.name); alienReady(); };
    const name = n.folder && !n.blocked ? el('button', n.name, 'link') : el('span', n.name); if (n.folder && !n.blocked) name.onclick = () => { alienSay(''); alienGo((m.path === '/' ? '' : m.path) + '/' + n.name); };
    box.append(name); if (n.blocked) box.append(el('small', n.blocked)); row.append(c, el('span', n.folder ? '📁' : '', 'art'), box, el('span', n.folder ? '' : bytes(n.size)), el('span', n.when ? new Date(n.when).toLocaleDateString('pt-BR') : '')); return row;
  }));
  if (!m.items.length) $('alienList').append(el('p', 'Pasta vazia.')); if (sorted.length > shown.length) $('alienList').append(el('p', `Mostrando ${nf(shown.length)} de ${nf(sorted.length)}. Pra pegar todos, volte e marque a pasta inteira.`)); alienReady();
}
function alienReady() {
  const n = alien.picks.size, off = !!alien.wait || !alien.spot, only = off || !!alien.only; $('alienOut').disabled = off || !n; $('alienOut').textContent = n ? `Copiar pro PC (${nf(n)})` : 'Copiar pro PC'; $('alienIn').disabled = $('alienInFolder').disabled = $('alienNew').disabled = only; $('alienName').disabled = only || n !== 1; $('alienErase').disabled = only || !n;
  for (const b of ['alienIn', 'alienInFolder', 'alienNew', 'alienName', 'alienErase']) $(b).title = alien.only ? 'Essa partição só dá pra ler' : ''; $('alienAll').disabled = off || !alien.items.length; $('alienAll').textContent = n ? 'Limpar escolha' : 'Marcar tudo';
}
/* Nome da pasta nova, nome trocado e apagar perguntam ali mesmo, embaixo da lista */
function alienAsk(mode) {
  alien.ask = mode; $('alienAsk').hidden = !mode; if (!mode) return; const one = [...alien.picks][0], erase = mode === 'delete'; $('alienText').hidden = erase; $('alienText').value = mode === 'rename' ? one : '';
  $('alienAskText').textContent = erase ? `Apagar ${alien.picks.size === 1 ? `"${one}"` : `os ${nf(alien.picks.size)} escolhidos`}? Pasta vai com tudo que tem dentro. Não tem lixeira.` : mode === 'rename' ? 'Nome novo' : 'Nome da pasta'; $('alienDo').textContent = erase ? 'Sim, apagar' : mode === 'rename' ? 'Trocar nome' : 'Criar pasta'; $('alienDo').className = erase ? 'ghost danger' : 'primary';
  $('alienAsk').scrollIntoView({ block: 'nearest' }); (erase ? $('alienKeep') : $('alienText')).focus();
}
function alienDo() {
  const mode = alien.ask, name = $('alienText').value.trim(); if (!mode || alien.wait || (mode !== 'delete' && !name)) return; const names = [...alien.picks]; alienAsk(null); alienSay(''); alienBusy(true); alienPost({ cmd: 'alienChange', op: mode, name, names, confirmed: true });
}
function alienChanged(m) { if (!$('alienBox').open || alien?.id !== m.id) return; alienBusy(false); alienSay(m.error ?? m.text, !!m.error); alien.picks.clear(); alienGo(alien.path); }
/* Copiar demora: a janela fecha, o andamento aparece em Partições, e ela volta no fim */
function alienCarry(m) { const s = of(m.id); if ($('alienBox').open) $('alienBox').close(); tab = m.id === current ? 'parts' : tab; begin(m.id, 'parts', m.out ? 'Copiando pro PC' : 'Trazendo do PC'); s.partLive = null; }
function alienDone(m) {
  if (document.querySelector('dialog[open]') || alien?.id !== m.id || !alien.spot || m.id !== current) return; $('alienBox').showModal(); alienGo(alien.path); alienSay(m.text + (m.problems.length ? ` Ficaram de fora: ${m.problems.slice(0, 4).join('; ')}${m.problems.length > 4 ? ` e mais ${nf(m.problems.length - 4)}` : ''}.` : ''), m.problems.length > 0);
}
$('alienNo').onclick = () => $('alienBox').close();
$('alien').onclick = () => openAlien(current);
$('alienOut').onclick = () => alienPost({ cmd: 'alienOut', names: [...alien.picks] });
$('alienIn').onclick = () => alienPost({ cmd: 'alienIn', folder: false });
$('alienInFolder').onclick = () => alienPost({ cmd: 'alienIn', folder: true });
$('alienNew').onclick = () => alienAsk('mkdir'); $('alienName').onclick = () => alienAsk('rename'); $('alienErase').onclick = () => alienAsk('delete');
$('alienKeep').onclick = () => alienAsk(null); $('alienDo').onclick = alienDo; $('alienText').onkeydown = e => { if (e.key === 'Enter') { e.preventDefault(); alienDo(); } };
$('alienAll').onclick = () => { const on = !alien.picks.size; alien.picks = new Set(on ? alien.items.filter(i => !i.blocked).map(i => i.name) : []); for (const c of $('alienList').querySelectorAll('input')) if (!c.disabled) c.checked = on; alienReady(); };

/* Pendrive de instalação */
let isoing = null;
function openIso(id) { if (of(id).busy) return; isoing = { id, iso: null }; $('isoDisk').textContent = about(id); $('isoName').textContent = 'Nenhum arquivo escolhido'; $('isoAbout').textContent = 'Escolha o arquivo .iso ou .img que você baixou do site oficial do Windows ou do Linux.'; $('isoError').hidden = true; $('isoYes').disabled = true; $('isoPick').className = 'ghost now'; $('isoBox').showModal(); }
function receiveIso(m) {
  if (!$('isoBox').open || isoing?.id !== m.id) return; $('isoError').textContent = m.error ?? ''; $('isoError').hidden = !m.error; $('isoYes').disabled = !m.iso; $('isoPick').className = m.iso ? 'ghost' : 'ghost now'; isoing.iso = m.iso; if (!m.iso) return;
  $('isoName').textContent = m.iso.name; $('isoAbout').textContent = `${amount(m.iso.size)}. ` + (m.iso.kind === 'imagem' ? 'Vou gravar igual ao arquivo. Depois, o Windows pode dizer que o pendrive precisa ser formatado: clique em Cancelar, é normal.' : 'Vou formatar em FAT32 e copiar os arquivos. Se tiver um maior que 4 GB, eu divido do jeito que o instalador do Windows aceita.');
}
$('isoNo').onclick = () => $('isoBox').close(); $('isoPick').onclick = () => post({ cmd: 'isoPick', id: isoing.id });
$('isoYes').onclick = () => { const { id, iso } = isoing; $('isoBox').close(); askSure(id, `Vai virar o pendrive de instalação de ${iso.name}. Tudo que está nele some.`, () => { $('sureBox').close(); if (of(id).busy) return; if (id === current) tab = 'parts'; begin(id, 'parts', 'Fazendo o pendrive de instalação'); of(id).partLive = null; post({ cmd: 'iso', id, confirmed: true }); }); };
$('iso').onclick = () => openIso(current);

/* Levar o Windows */
let moving = null;
function openWin(id) { if (of(id).busy) return; moving = { id, spot: null }; $('winError').hidden = true; $('winYes').disabled = true; $('winList').replaceChildren(el('p', 'Vendo o Windows e os outros discos...')); $('winBox').showModal(); post({ cmd: 'winSetup', id }); }
function receiveWin(m) {
  if (!$('winBox').open || moving?.id !== m.id) return; $('winError').textContent = m.error ?? ''; $('winError').hidden = !m.error; if (m.error) { $('winList').replaceChildren(); return; }
  const list = m.spots.sort((a, b) => !!a.why - !!b.why).map(q => { const d = disks.find(x => x.id === q.disk); if (!d) return null; const l = el('label'), i = el('input'), t = el('span'); i.type = 'radio'; i.name = 'winGoal'; i.disabled = !!q.why; i.onchange = () => { moving.spot = q; $('winYes').disabled = false; }; t.append(el('b', (of(d.id).nick ? of(d.id).nick + ' · ' : '') + (of(d.id).report?.smart?.model ?? d.model)), el('small', [size(d.size), d.bus, d.letters.map(x => x + ':').join(' '), d.serial && 'serial ' + d.serial].filter(Boolean).join(' · '))); if (q.why) t.append(el('small', q.why, 'no')); l.append(i, kindBadge(d), t); return l; }).filter(Boolean);
  $('winList').replaceChildren(...(list.length ? list : [el('p', 'Ligue o disco novo, e ele aparece aqui.')])); $('winNeed').textContent = `O disco novo precisa ter pelo menos ${amount(m.needs)}.`;
}
$('winNo').onclick = () => $('winBox').close();
$('winYes').onclick = () => { const { id, spot } = moving; $('winBox').close(); askSure(spot.disk, 'Esse é o DESTINO: tudo que está nele some, pra receber o Windows. O disco atual só vai ser lido.', () => { $('sureBox').close(); if (of(id).busy) return; if (id === current) tab = 'parts'; begin(id, 'parts', 'Levando o Windows'); of(id).partLive = null; post({ cmd: 'winMove', id, target: spot.disk, confirmed: true }); }); };
