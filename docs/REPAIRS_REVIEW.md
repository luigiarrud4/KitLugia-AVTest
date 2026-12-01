# Revisão da Central de Reparos (RepairsPage) — v2.0.66

Autor: revisão de código + verificação de runtime (harness offscreen) + conferência de comandos
na documentação oficial (Microsoft Learn) via Obscura.

## 1. O que a página tem

- `KitLugia.GUI/Pages/RepairsPage.xaml` (+ `.xaml.cs`), alimentada por `KitLugia.Core/GeneralRepairManager.cs`.
- **109 ações de reparo** em **11 categorias** (Explorer/UI 22, Sistema 51, Avançado 14,
  Internet 9, Desempenho 9, Soluções Win 6, Diagnóstico 5, Apps/Loja 4, Hardware 3,
  Jogos/Anti-Cheat 2, PATH/Sistema 1). Antes desta revisão eram 112 em 12 categorias.
- Layout: menu de categorias à esquerda + grade de cartões (WrapPanel) + busca com filtro.

## 2. Problemas encontrados

### 2.1 Bugs de corretude (reparos que não fazem o que prometem)

| # | Reparo | Problema | Evidência |
|---|--------|----------|-----------|
| 1 | **Reparar Windows Defender** | Roda `%ProgramFiles%\Windows Defender\MpCmdRun.exe -RestoreDefaults` | Em Win10/11 x64 o `MpCmdRun.exe` fica em `C:\ProgramData\Microsoft\Windows Defender\Platform\<versão>\` (não no PATH). **E `-RestoreDefaults` não existe**: `MpCmdRun.exe -?` só lista `-Scan, -Trace, -GetFiles, -RemoveDefinitions, -SignatureUpdate, -Restore`. O comando atual falha em silêncio. (Microsoft Learn / output local do `-?`) |
| 2 | **Reparar Windows Store (Apps)** e **Reinstalar Todos Apps Padrão** | Quebra de aspas aninhadas no PowerShell: `-Command "... -Register \"$($_.InstallLocation)\\AppXManifest.xml\"}"` | Após o unescape do C#, o `-Command "..."` é truncado no primeiro `"$(` — o parser do PowerShell para de interpretar ali; erro de sintaxe. |
| 3 | **Destravar Clipboard/Ctrl+V** | Só faz `echo off | clip` (limpa o clipboard) | Não reinicia o serviço `ClipSVC` / o processo `cbdhsvc_*`, que é o que destrava a área de transferência travada. |

### 2.2 Correções de robustez recomendadas (não são bugs de "não roda")

- **`Restaurar HOSTS`** apaga o arquivo `hosts` inteiro e grava só `127.0.0.1 localhost`, sem
  backup — destrói bloqueios legítimos do usuário. Gravar backup (`.bak`) antes.
- **`Reconstruir Cache de Ícones` / de Miniaturas** usam `del` simples; alguns sistemas precisam
  de `del /a` e de limpar também `IconCache.db`. (melhoria)
- Muitos reparos não têm **verificação** ("será que resolveu?"): o botão sempre reporta
  "CONCLUÍDO com sucesso" mesmo que o comando tenha falhado.
- O app roda **elevado** (manifest `requireAdministrator`), então HKLM funciona, mas nenhum
  reparo avisa o usuário de que é **destrutivo** além do `IsDangerous` já presente em alguns.

### 2.3 UX / layout (verificado em screenshot renderizado)

- **Cartões com largura fixa 460px** → no grid de 1400px sobram ~um terço da tela à direita
  vazio; só 2 colunas. Deveria preencher a largura (2–3 colunas dinâmicas).
- **Nenhum selo de categoria / "avançado"** visível no cartão → quando filtra por "Todos" não dá
  para saber a que categoria o reparo pertence. (O badge "Avançado"/"Janela Externa" existe no
  XAML mas só aparece para `IsDangerous`/`IsSlow` — e o screenshot não mostrou nenhum.)
- **Menu lateral é só texto**, sem contagem de itens por categoria.
- **Sem estado vazio**: filtro/busca que não encontra nada deixa a área em branco.
- **WrapPanel desativa a virtualização** do ListBox → 112 cartões são criados de uma vez (custo
  na primeira pintura; piora com a página pequena).
- **Sem "verificar diagnóstico"** por reparo (o FixWin mostra se o problema existe).
- `_isRunningRepair` é um flag global que também trava outras páginas/cartões ao mesmo tempo.

## 3. O que foi feito

### Correções

- [x] **Defender**: acha o `MpCmdRun.exe` da pasta `Platform` (helper `LocalizarMpCmdRun`),
      remove as políticas `DisableAntiSpyware/DisableAntiVirus`, reativa a proteção via
      `Set-MpPreference` e atualiza assinaturas com `-SignatureUpdate` (o único argumento
      válido; `-RestoreDefaults` não existe). Verificação incluída.
- [x] **Aspas do PowerShell**: os dois reparos de Appx agora montam o comando com
      `Join-Path $_.InstallLocation 'AppxManifest.xml'` (aspas simples), sem `\"` aninhado.
- [x] **Clipboard**: limpa o clipboard e reinicia `ClipSVC` + `cbdhsvc`.
- [x] **CD/DVD**: remove `UpperFilters` **e** `LowerFilters` (só o Upper não resolvia).
- [x] `RepairAction.Verify`: checagem opcional (só leitura) que devolve o problema em texto.
- [x] **16 reparos com verificação automática**: associação .exe, Defender, WMI, índice de
      pesquisa, áudio, spooler, Task Scheduler, Shell do Winlogon, microfone, Gerenciador de
      Tarefas, CMD/Regedit, Regedit e 4 tweaks (Recomendados, segundos no relógio, GodMode,
      barra à esquerda).

### Reparos novos (112 → 127, depois consolidados para 109)

WMI (`winmgmt /verifyrepository` + `/salvagerepository`), Reconstruir Índice de Pesquisa,
Reiniciar Serviços de Áudio,
Limpar Fila de Impressão, Liberar Espaço do WinSxS (`DISM /StartComponentCleanup`),
Windows Hello/PIN (`certutil -DeleteHelloContainer`), Luz Noturna, Dispositivos Sumidos
(`pnputil /scan-devices`), Renovar IP/DHCP, Ativação (`slmgr /rearm`), Reconstruir Registro
de Fontes, Shell após tela preta, Liberar Microfone, Task Scheduler.

### UI

- [x] Cartões **responsivos** (`CardWidth` calculado no `SizeChanged`): 1 coluna < 800px,
      2 até ~1600px, 3 acima. Antes eram 2 fixas de 460px com um terço da tela vazio.
- [x] **Selo de categoria** em cada cartão (antes não dava para saber a categoria no filtro "Todos").
- [x] **Contagem por categoria** no menu lateral e linha "X de Y reparos • N com verificação".
- [x] **Checagem automática ao abrir a página**: os 16 reparos com `Verify` são checados em
      background (Dispatcher em prioridade Background, depois da primeira pintura), e cada
      cartão já aparece com o selo. Cache de 2 min evita repetir o custo ao voltar na página.
      O contador mostra "… • N pendência(s) • M tweak(s) não aplicado(s)".
- [x] Botão **Verificar**: força uma checagem nova dos cartões visíveis (ignora o cache) e
      resume o resultado em um toast.
- [x] **Resultado honesto**: depois de executar, se existe `Verify`, ele roda de novo e o toast
      diz "verificado, sem problemas" ou "ainda com problema: <motivo>" — antes era sempre "sucesso".
- [x] **Estado vazio** com botão "Limpar filtro" (antes: área em branco).
- [x] Descrição limitada a 2 linhas exatas (texto completo no tooltip do cartão).
- [x] `ItemsSource` agora é uma `ObservableCollection` estável, então o selo de verificação
      sobrevive à troca de filtro e a lista não é recriada a cada tecla.
- [x] `Cleanup()` não anula mais o cache de itens (só cancela a verificação); reparos em
      execução continuam em background, como o comentário original prometia.
- [x] Só cor de tema (`SuccessBrush`, `WarningBrush`, `ErrorBrush`, `GoldTint12`, `TextMuted`) —
      nenhum hex novo; `ui_style_audit` continua em SAIDA 0.

## 4. Como foi verificado

- Comandos do Defender, WMI e registro conferidos na documentação oficial (Microsoft Learn)
  e/ou no output real do `MpCmdRun.exe -?` (`-RestoreDefaults` não existe) e
  `winmgmt /verifyrepository`.
- `tests/RepairProbe` (`dotnet run --project tests/RepairProbe`): 127 reparos, 11 categorias,
  sem nomes duplicados, sem `Execute` nulo, sem descrição vazia, as 9 verificações rodam sem
  estourar (o spooler aparece como PROBLEMA — e está mesmo parado nesta máquina).
  `--run "<nome>"` executa um reparo específico: testado com Flush DNS e Reiniciar Serviços de Áudio.
- Screenshots offscreen em 980x820 (1 coluna), 1400x900 (2 colunas) e 1920x1000 (3 colunas),
  mais o estado vazio via `--text "TxtFilter=zzzznaoexiste"`.
- `dotnet build KitLugia.sln -c Release` → 0 erros; `tests/ui_style_audit.py` → SAIDA 0.

### Falsos positivos corrigidos (feedback do usuário: só apareceu 1 selo, e era o spooler)

- `ProblemaServico()` agora olha o **tipo de inicialização**: serviço `Manual`/`Disabled`
  parado não é defeito (o Spooler fica assim numa máquina sem impressora). Só é problema
  quando é **Automático e está parado**. A fila de impressão também é checada de fato
  (arquivos em `System32\spool\PRINTERS`).
- `RepairAction.VerifyTweak`: tweaks (Recomendados, segundos no relógio, GodMode, barra à
  esquerda) mostram selo **neutro** `○ Não aplicado` / `✓ Aplicado`, nunca o alarme `⚠`.
  O resumo do botão Verificar separa "problemas" de "tweaks não aplicados".

### Duplicata removida (feedback do usuário)

- "Reparar Política de Grupo Travada" (que eu tinha adicionado) **duplicava** o reparo
  existente "Resetar Políticas de grupo (GPO) COMPLETO" — que ainda faz mais (apaga as
  chaves Policies, as pastas GroupPolicy/GroupPolicyUsers, reseta a política de segurança
  local com secedit e roda gpupdate). O duplicado foi **removido**.
- Também não se deve dar `Verify` ao reset COMPLETO: `HKLM\SOFTWARE\Policies\Microsoft`
  e `GroupPolicy\Machine\Registry.pol` **existem num Windows saudável** (Biometrics, Edge,
  Defender, WindowsUpdate), então "chave presente" não é defeito — seria outro falso positivo.

### Varredura de duplicatas por ALVO (tests/_dup_scan.py)

O script extrai os blocos de `repairs.Add` e compara **alvo real** (chave de registro,
serviço, comando, pacote Appx), não só o nome. Duplicatas removidas (12 + 5 do cluster de
solucionadores):

| Removido | Motivo | Ficou |
|---|---|---|
| Resetar WMI | mesmo alvo (`winmgmt`), sem checagem | Reparar Repositório WMI (verify + salvage + reset) |
| Resetar Spooler de Impressão | mesma ação (parar/apagar PRINTERS/iniciar) | Limpar Fila de Impressão Travada (verify) |
| Reconstruir Índice de Pesquisa | mesmo alvo (WSearch + SetupCompletedSuccessfully) | Reparar Pesquisa (Search) — recebeu o verify |
| Destravar Clipboard/Ctrl+V | mesma ação (clip + ClipSVC) | Reparar Copiar/Colar e Arrastar (+ cbdhsvc) |
| Menu de Boot Legacy | `bcdedit bootmenupolicy legacy` igual | Reparar Modo de Segurança (faz isso + safeboot) |
| Liberar Espaço do WinSxS | mesmo DISM /StartComponentCleanup | Limpar WinSxS (Espaço) |
| Reparar Windows Update Quebrado | apagava SoftwareDistribution (pior) | Resetar Windows Update (renomeia .old) |
| Resetar Microsoft Store | wsreset ⊂ | Reparar Windows Store (wsreset + re-register) |
| Resetar Central de Notificação | mesmo ShellExperienceHost | Reparar Central de Ações / Quick Settings |
| Reiniciar Serviços de Áudio | subconjunto | Reparar Áudio (Sem Som) — recebeu o verify |
| Reparar Dispositivos Sumidos | 3 reparos já fazem `pnputil /scan-devices` | Reativar USB / Painel de Dispositivos / Drive Óptico |
| Reparar Gerenciador de Tarefas Múltiplo | só reiniciava o taskmgr | Gerenciador de Tarefas Lento ao Fechar |
| Solução de Áudio / Rede-Wifi / Impressora / Teclado / Compatibilidade / Energia | as 6 rodavam **exatamente** `start ms-settings:troubleshoot` | **Solucionador de Problemas do Windows** (palavras-chave na descrição mantêm a busca) |

Ainda há sobreposição **intencional** (camadas, não duplicatas): `Reparar Pesquisa` e
`Reparar Menu Iniciar` ambos re-registram o StartMenuExperienceHost porque a queda de um
quebra o outro; e vários reparos usam os mesmos tijolos (`taskkill explorer`,
`pnputil /scan-devices`, `reg add`) em cenários diferentes.

## 5. Observações pendentes (não bloqueiam)

- Trocar ícone-convite para reparos que abrem janela externa (hoje o selo diz "Demorado").
- Os arquivos `*.cs.caveman` são backups do skill caveman e estão versionados de propósito.
- Virtualização real da grade exigiria um `VirtualizingWrapPanel` (hoje o WrapPanel desliga a
  virtualização; com 127 cartões leves ainda é rápido).

## 6. Segunda revisão com fonte externa (pesquisa na web)

Objetivo: confirmar se os comandos que o catálogo executa continuam válidos no Windows 11
atual, e achar reparos que "rodam sem erro" mas não fazem nada.

| Reparo | O que eu achava | O que a fonte diz | Ação |
|---|---|---|---|
| **Reparar Task Scheduler** | apagar `System32\Tasks\*.*` "limpa o cache" | Microsoft Q&A: apagar as tarefas "definitely not a good idea" — ali moram as rotinas de manutenção do Windows. O procedimento oficial remove **só a tarefa corrompida**, com backup | **reescrito**: reativa o serviço e move apenas XMLs inválidos para `%ProgramData%\KitLugia\TasksCorrompidas\<data>`, contando intactas/ilegíveis |
| **Limpeza de Disco (SAGE)** | `cleanmgr /sagerun:1` limpa "o padrão" | Docs Microsoft: `/sagerun:n` roda **só as categorias salvas** em `StateFlags0001=2`. Perfil nunca configurado = não apaga quase nada | **reescrito**: grava `StateFlags0001=2` numa lista conservadora de 12 categorias (sem Lixeira/Downloads) e só então roda |
| **Otimizar NTFS** | escrever `NtfsDisableLastAccessUpdate=1` no registro | Desde o Win10 1803 o valor tem 4 estados (`fsutil behavior set disablelastaccess` mostra 0..3) e o driver pode reescrever no boot; o caminho suportado é o `fsutil` | **reescrito**: `fsutil behavior set disablelastaccess 1` + `disable8dot3 1` |
| **Desativar 'Recomendados'** | política universal | Microsoft documenta `HideRecommendedSection` para Win11 22H2+ **Pro/Enterprise/Education/IoT**; Home não está na lista | **aviso honesto**: grava mesmo assim, mas loga que no Home pode ser ignorada (`EdicaoHome()`) e a descrição diz isso |
| **Reconstruir Registro de Fontes** | "se o valor `<arquivo>` não existe, adiciona" | A chave Fonts mapeia `"Arial (TrueType)" -> "arial.ttf"`; procurar um valor chamado `arial` nunca acha nada → **duplicava toda fonte saudável** | **corrigido**: monta o conjunto de arquivos já referenciados pelos valores e só registra o que falta; conta "já ok" e reporta isso |
| **Modo Deus (GodMode)** | poderia estar morto no 24H2 | Windows Latest (set/2024): God Mode continua funcionando no 24H2 | mantido, com `Verify` |
| **Compressão de Memória RAM** | `DisableMemoryCompression=0` reativa | confirmado (0 = ligado, 1 = desligado) | mantido |

Fontes: learn.microsoft.com (cleanmgr, task-schedular-service-is-not-available, Q&A sobre
`System32\Tasks`), superuser/dfir (4 estados do DisableLastAccess), windowslatest (GodMode 24H2),
rottenwifi (HideRecommendedSection por edição).

O que **não** consegui validar com fonte: reparos específicos de KB (VAN9005, KB5050009/5050094),
`slmgr /rearm`, `certutil -DeleteHelloContainer`. A lógica foi lida, mas não há documento oficial
que eu tenha encontrado nestas buscas — ficam como "revisado por leitura", não por fonte.
