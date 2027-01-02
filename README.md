<img src="src/wwwroot/logo.svg" width="96" alt="Logotipo do PoolDisk Audit">

# PoolDisk Audit

Aplicativo para Windows 10 e 11 que analisa HD, SSD e NVMe, ligados por SATA, M.2 ou adaptador USB, e diz em português simples se dá pra continuar usando.

By **PoolTroniCs**

| Veredito | O que significa |
|---|---|
| 🟢 Pode usar de boa | Nenhum sinal de defeito nos dados lidos |
| 🟡 Toma cuidado | Há sinais de alerta: faça backup |
| 🔴 Não use mais | Salve o que for importante e troque o disco |
| ⚪ Não dá pra garantir | O adaptador ou o disco não informou a saúde (SMART) |

## O que faz

- Lê o SMART e mostra nota de saúde, motivos e, em SSD, a vida restante.
- Testa a superfície por amostragem e a velocidade de leitura.
- Tem um teste completo de leitura, opcional, que lê o disco inteiro sem apagar nada e mostra no mapa onde estão os defeitos.
- Teste de estabilidade: lê pontos aleatórios por alguns minutos pra achar cabo, porta ou adaptador com mau contato.
- Teste interno do disco: manda o próprio disco se testar por dentro, no modo rápido ou completo, e acompanha até o resultado.
- Resgate de disco ruim: copia tudo que der pra outro disco. Primeiro o que lê bem, pulando os defeitos, e depois volta insistindo neles. O disco ruim só é lido, o destino é apagado com confirmação, e dá pra parar e continuar depois.
- **Salvar disco morrendo:** pra disco morrendo. Copia tudo pra um arquivo em outro disco, com a lista de arquivos e as pastas pessoais primeiro. Lê cada pedaço uma vez só, espera se o disco travar e continua depois de desligar. Os arquivos saem da cópia, sem o disco original.
- **Guia de primeira vez:** ensina o básico em poucas telas e, em "Ajuda", mostra onde clicar pra cada objetivo. Nunca clica pela pessoa.
- **Velocidade esperada ao vivo:** compara cada parte do disco com o que ele mesmo já fez, com outro igual ou com a ficha do fabricante, e avisa na hora se cair. Sabe que HD fica mais lento perto do final.
- **Nota de velocidade:** de 0 a 100, comparando com discos do mesmo tipo e com o próprio disco no passado. Se o PC estava ocupado ou o limite pode ser o USB, não desconta.
- **Disco lento ou PC congestionado:** nos testes longos, volta em cada engasgo. Se repetir no mesmo lugar é o disco; se não, foi passageiro.
- **Leitura contra gravação:** em HD as duas são quase iguais. Se só uma cai, o app diz qual e em que parte do disco.
- **Teste rápido:** em 5 ou 10 minutos, grava 1 ou 2 GB em cada 5% do disco e lê tudo de volta conferindo. Nesse modo, o que estava nesses trechos não volta: só funciona em disco sem partição e sem dados, e pergunta antes. Também tem o modo que só lê. Diz se o problema fica no mesmo lugar ou vai e volta.
- **PoolDisk Auditoria:** em até 1 hora, junta autoteste, leitura e gravação em ordem sorteada, varredura das 1.000 partes do disco, pontos aleatórios e SMART de antes e depois. Gera um laudo em PDF que diz também o que não foi provado.
- **Disco ou cabo?** Junta os testes do disco e dos outros ligados no mesmo lugar. Só confirma o culpado depois da troca de cabo, porta e energia.
- **Disco sem responder:** avisa na hora quando o app está esperando o disco.
- **Continuar o Teste completo:** guarda o ponto quando para, quando o disco cai ou quando falta luz.
- **Mapa de trechos lentos:** compara cada parte do disco com as vizinhas, volta nela pra confirmar e deixa a sobrevida isolar.
- **Possível batida de agulha:** em HD, junta os sinais mecânicos do SMART e as travadas longas, avisa na hora e pede pra pessoa escutar o disco.
- **Usar disco com defeito:** regrava os pontos ruins, isola os trechos com engasgos e cria as partições longe deles, pra usar um disco com defeito só com coisa sem importância. Não conserta peça gasta.
- Recupera arquivos de disco em RAW, só lendo ele: diz o que aconteceu, abre NTFS, exFAT e FAT32 com nome e pasta, mostra a prévia das fotos e, se a lista sumiu, busca fotos, vídeos, músicas e documentos pelo conteúdo. Salva sempre em outro disco.
- Na recuperação, mostra também o começo de PDF, texto e Office antes de salvar, continua a busca de onde parou e gera um relatório em PDF do que voltou e do que se perdeu.
- Verifica restos: procura no disco o que um programa de recuperação ainda acharia, por amostra ou lendo tudo. Só lê.
- Certificado de apagamento em PDF, com modelo, serial, método e conferência. Só sai de um zeramento completo que passou.
- Compara dois discos lado a lado, ligados ou do histórico.
- Vigia, opcional: fica perto do relógio, olha a saúde dos discos a cada 30 minutos e avisa quando algum piora.
- Prepara o disco pra uso: cria a partição e formata em NTFS ou exFAT. Só aceita disco limpo, então nunca formata por engano um disco de console ou com partição.
- Testa a gravação só quando você pede, com um arquivo temporário apagado no final.
- Analisa vários discos ao mesmo tempo e percebe quando um é ligado ou retirado.
- Guarda o histórico por serial e avisa o que piorou.
- Gera relatório em PDF e etiqueta de 60 x 40 mm com QR code, que abre no celular o resumo do disco sem internet. Imprime uma ou várias, em rolo ou em folha A4.
- Troca disco SATA com o PC ligado, se a porta aceitar (opção Hot Plug da BIOS), e registra quando um disco interno some do Windows.
- Partições com o disco desenhado: cria, apaga, formata, divide, move, junta com a vizinha, clona, muda tamanho, nome e letra, e procura erros. Ao mover, um diário guarda o ponto: se faltar luz, dá pra continuar ou voltar como estava. Tudo entra num plano, e nada muda no disco até clicar em Aplicar. O disco do Windows não deixa apagar nem formatar nada.
- Ferramentas do disco inteiro: apagar todas as partições, encostar tudo pra juntar o espaço livre, converter entre GPT e MBR e de FAT32 pra NTFS sem perder arquivos, e trazer de volta partição que sumiu da tabela.
- Formatar pra aparelho: PlayStation 3, 4 e 5, Xbox 360, One e Series, TV, som de carro, câmera e Linux (ext4). Cria as pastas que o aparelho procura e mostra o que fazer depois. Não baixa nem inclui arquivo de sistema de nenhum console.
- Abre pastas que o Windows não mostra: Linux (ext2, ext3 e ext4) e Xbox 360 (FATX), no HD ou no pendrive. Copia pro PC, traz do PC, cria pasta, troca nome e apaga. Só grava em ext4 desligado direito e em FATX, com um diário pra terminar se faltar luz. Ext2, ext3 e o disco do Windows são só leitura. HD interno de PlayStation é criptografado e não abre.
- Faz pendrive de instalação do Windows ou do Linux a partir de uma imagem .iso ou .img, e confere tudo.
- Leva o Windows pra outro disco (GPT com UEFI e sem BitLocker), com o PC ligado. O disco original só é lido.
- Copia arquivos pra um disco ou pendrive e confere se chegaram iguais, sem apagar nada.
- Pendrive e cartão: descobre capacidade falsa, mede leitura e gravação, acha memória com defeito, refaz e formata em FAT32 (até acima de 32 GB), exFAT ou NTFS, e remove com segurança. O teste e a formatação apagam tudo.
- Descobre disco com capacidade falsa, enchendo o espaço livre e lendo tudo de volta. Só roda em disco praticamente vazio e com confirmação.
- Zera o disco inteiro, um por vez: some com dados, partições e a cópia da tabela no final do disco, e depois lê de volta pra conferir. Roda em 2 estágios: primeiro o rápido, depois zeros no disco inteiro. Dá pra parar a qualquer momento e **continuar depois**, mesmo se faltar luz. O disco do Windows é sempre bloqueado, e o app mostra o desenho, o nome e o serial do disco e pede confirmação antes de começar.
- Tem também um modo rápido, de segundos, que some com as partições e mede por amostra quanto dado antigo ainda ficou no disco.
- Mostra velocidade e temperatura ao vivo nos trabalhos longos, com gráfico e alerta quando o disco esquenta demais. A temperatura também conta na nota.
- Lembra do último zeramento completo: por 7 dias ele vale como teste da superfície, mesmo que o HD responda áreas vazias sem ler o prato.
- Pausa sozinho se o disco chegar numa temperatura perigosa ao zerar ou no teste de capacidade, espera esfriar e continua.
- Guarda um apelido por disco, preso ao serial dele, e mostra de novo quando você conecta.
- Avisa com som quando a análise termina.
- Avisa quando sai versão nova e atualiza com um clique. Confere o arquivo antes de trocar e volta pra versão anterior se a nova não abrir.

## Relatar um erro ou um veredito errado

Use **Relatar problema** ou **Veredito errado** no app. Ele mostra todo o texto antes, sem serial, caminhos nem nome do PC, e abre o GitHub pra você confirmar o envio. O relato fica público e precisa de uma conta no GitHub.

## Privacidade

A análise só lê: ela não grava nada no disco testado. O histórico e os relatórios ficam no seu PC, em `Documentos\PoolDisk Audit`.

Ao abrir, o app consulta o GitHub pra saber se tem versão nova. Nada do seu PC nem dos seus discos vai nessa consulta.

## Limites

- Nenhum programa prevê com certeza quando um disco vai falhar. **Mantenha sempre um backup.**
- O teste de superfície da análise é por amostragem e pode não encontrar um defeito pequeno. Pra ter certeza, use o teste completo de leitura.
- Zerar não apaga o SMART e não conserta disco ruim. Em SSD, pode não alcançar as áreas reservadas.
- HD do tipo SMR vazio pode responder sem ler o prato. O app avisa quando isso acontece.
- Alguns adaptadores USB bloqueiam o SMART. Nesse caso, o app não diz que o disco está bom.

## Baixar

Em [Releases](https://github.com/PoolTroniCs/PoolDisk-Audit/releases) tem duas formas, com o mesmo app e a mesma atualização com um clique:

- **Instalador** (`PoolDiskAudit-x.y.z-Instalador.exe`): instala no PC, com atalho no Menu Iniciar. Pra remover, use Aplicativos Instalados do Windows. O histórico não é apagado.
- **Sem instalar** (`PoolDiskAudit-x.y.z.zip`): extraia numa pasta e abra o `PoolDiskAudit.exe`.

Precisa do [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0). Como o app não tem assinatura digital paga, o Windows pode mostrar o aviso de editor desconhecido.

## Compilar

Precisa do [SDK do .NET 10](https://dotnet.microsoft.com/download) e do WebView2 Runtime.

```powershell
dotnet build src -c Release
dotnet run --project tests
```

O app fica em `src\bin\Release\net10.0-windows\PoolDiskAudit.exe` e pede permissão de administrador, necessária pra ler os discos direto.

## Créditos

A leitura do SMART usa o `smartctl` 7.5, do projeto [smartmontools](https://www.smartmontools.org/), sem modificações e como programa separado. Ele é distribuído sob a GPL versão 2:

- Licença: [smartmontools-COPYING.txt](src/tools/smartmontools-COPYING.txt)
- Autores: [smartmontools-AUTHORS.txt](src/tools/smartmontools-AUTHORS.txt)
- Código-fonte: [smartmontools 7.5](https://github.com/smartmontools/smartmontools/releases/tag/RELEASE_7_5)

A tela usa o Microsoft Edge WebView2: [licença](src/tools/WebView2-LICENSE.txt).

O QR code usa o [QRCoder](https://github.com/Shane32/QRCoder), sob licença MIT: [licença](src/tools/QRCoder-LICENSE.txt).
