# Revo — estado da engenharia reversa e proposta de protótipo Rust

> Atualizado em 2026-12-02. Documento de handoff para retomar a análise sem
> confundir fatos confirmados com hipóteses. A referência analisada é o
> `RevoUnin.exe` do Revo Uninstaller 2.7.2; a análise do scanner foi feita
> estaticamente no IDA Pro 9.3 / Hex-Rays 9.3.

## 1. Estado geral: não temos ainda todas as conclusões

Temos uma compreensão suficientemente concreta para iniciar um **protótipo
experimental e read-only** do scanner de Registro, mas não para afirmar que
reproduzimos o motor completo do Revo. A enumeração e os predicados de busca
foram descompilados; a classificação final dos candidatos, a política de
exclusão final e parte das listas de entrada ainda não foram reconstruídas.

Não houve execução de desinstalação do Revo nem exclusão de chaves durante a
análise estática preservada em `revo-evidence-2026-12-02/`.

## 2. Descobertas confirmadas que podem orientar o protótipo

### Scanner de Registry Classes

- `sub_14018DA70` (`0x14018DA70–0x140194B9F`) é o orquestrador especializado
  de `SOFTWARE\Classes`.
- `sub_140182B20` é o worker recursivo chamado pelo orquestrador. Não confundir
  com `sub_140182380`, outro worker usado por rotinas gerais de `SOFTWARE`.
- `sub_1401843A0` e `sub_140184410` são entrypoints que chamam o scanner.
- `0x14018D6C0` **não** é o início do scanner: cai dentro de
  `sub_14018D510`. O scanner especializado começa em `0x14018DA70`.
- O worker usa `RegOpenKeyExW`, `RegQueryInfoKeyW`, `RegEnumValueW` e
  `RegEnumKeyExW`; enumera valores e subchaves recursivamente e consulta um
  evento de cancelamento durante o trabalho.
- **Assinatura funcional do worker `sub_140182B20`** (16 parâmetros):
  `a1` contexto/evento de cancelamento; `a2` hive; `a3` root relativo;
  `a4` caminho completo acumulado; `a5` lista de padrões; `a6` lista de saída;
  `a7` contador de resultados; `a8` exclusões de subchaves; `a9` registry view
  (`KEY_WOW64_64KEY` se não-zero, `KEY_WOW64_32KEY` se zero); `a10` profundidade
  restante (decrementada na recursão); `a11` limite de resultados (`-1` = sem
  limite); `a12` procura em nomes de subchaves; `a13` procura em nomes de
  valores; `a14` procura em dados; `a15` modo de comparação (`1` igualdade,
  `0` substring); `a16` suprime matching de dados apenas no root atual (a
  recursão passa `0`).
- `a8` é aplicado a nomes de subchaves via `sub_1401822A0`; o worker não aplica
  essa lista aos nomes/dados dos valores. O limite 30 aparece em algumas
  passagens gerais, mas há roots com profundidades e flags diferentes. A
  profundidade deve ser parâmetro por passagem, nunca uma constante global.
- `sub_140182380` é um segundo worker de enumeração, estruturalmente semelhante,
  mas insere diretamente na árvore via `sub_14017E160` / `sub_14017E1C0`.
  Usa a mesma separação de flags para nomes de subchaves, nomes de valores e
  dados, a mesma escolha de registry view e profundidade, mas não tem o
  parâmetro `a16` de supressão de dados no root.
- Cruzamento direto dos dois workers confirma o mapping de registry view:
  `a9 != 0` usa `KEY_READ | KEY_WOW64_64KEY` (`0x20119`) e grava view `2` no
  candidato; `a9 == 0` usa `KEY_READ | KEY_WOW64_32KEY` (`0x20219`) e grava view
  `1`. O mesmo mapping aparece em `sub_140182B20` e `sub_140182380`; manter
  explícito no Rust, sem depender da arquitetura do processo.
- Em `sub_140182380`, `a10` é uma porta de recursão/profundidade (só enumera
  subchaves quando não-zero e passa `a10-1` ao filho), `a11` limita o número de
  matches restantes no ramo, `a12` procura em nomes de subchaves, `a13` em
  nomes de valores e `a14` nos dados. Confirma a assinatura funcional paralela
  ao worker de lista, mas com sink direto para a árvore.
- `sub_140183590` é um terceiro algoritmo: percorre subchaves, divide o caminho
  em segmentos e compara segmentos exatos contra uma `CStringArray`, removendo
  os segmentos já satisfeitos. Só cria um nó quando o número de segmentos
  encontrados atinge `a9`; usa a mesma exclusão de subchaves e registry view.
  Não é matching de dados e não deve ser implementado como alias dos outros
  dois workers.
- As comparações são independentes para: nome de subchave, nome do valor e
  conteúdo do valor.
- `sub_1401821A0` oferece igualdade case-insensitive (`StrCmpIW`) ou
  substring case-insensitive (`StrStrIW`). O modo depende do callsite; não
  aplicar um único modo a todo o scanner.
- Conteúdo tratado explicitamente: `REG_SZ`, `REG_EXPAND_SZ` (expansão por
  `ExpandEnvironmentStringsW`) e `REG_MULTI_SZ` (cada elemento é comparado
  separadamente). Não foi identificado matching de conteúdo equivalente para
  `REG_BINARY`, `REG_DWORD` ou tipos numéricos nesse worker.
- `sub_1401822A0` aplica exclusões por igualdade ou substring, também conforme
  o parâmetro do callsite.
- O worker agrega candidatos com caminho-base/completo, nome do valor, tipo,
  dados e tamanho; candidatos de chave não têm payload de valor.
- No modelo da árvore, `node+32` (copiado para `VSRegTreeItem+20`) guarda a
  registry view: `1` para 32-bit e `2` para 64-bit. `node+36` / `VSRegTreeItem+24`
  e `VSRegVal+12` são estados usados pela árvore/UI; ainda não são uma
  classificação de confiança de resíduo.
- Estados de seleção inferidos da UI: `node+36=1` selecionado, `2` desmarcado,
  `4` excluído pelo usuário e `5` parcial/misto. O command 8696 grava estado 4;
  o command 8698 repõe estado 1. `sub_14017E160` transforma um nó em estado 2
  para 5 quando encontra um filho/candidato adicional, consistente com tri-state.
- Para `VSRegVal+12`, estado 2 é selecionado (novo valor recebe 2), estado 3 é
  desmarcado (um novo match o normaliza para 2), 5 é parcial/conflito e estados
  negativos são ignorados. `sub_1400915F0` / `sub_140093360` também povoam a
  árvore a partir do Registro e criam valores em estado 2. Estes são estados de
  seleção/merge da UI, não uma classificação de confiança do scanner.

### Roots observados (lista parcial, não inventário total)

- `SOFTWARE\Classes` (passagem geral);
- `SOFTWARE\Classes\Applications`, `CLSID`, `AppID`, `Interface`, `TypeLib`,
  `Record`;
- `SOFTWARE\Classes\WOW6432Node\CLSID` e `...\Interface`;
- `SOFTWARE\WOW6432Node\Classes\CLSID`;
- `SOFTWARE\Classes\MIME\Database\Content Type`;
- Explorer Browser Helper Objects, ControlPanel NameSpace, Internet Explorer
  Extensions / Explorer Bars / Toolbar;
- `SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions` e `Ext`,
  incluindo ramo WOW6432Node;
- HKCU `Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache`.

O código prepara exclusões para nomes como `CLSID`, `Interface`,
`Applications`, `TypeLib`, `AppID`, `Installer`, `Mime`,
`SystemFileAssociations`, `Record`, `Media Type`, `Local Settings`,
`ActivatableClasses` e `curfile`. A presença numa lista de exclusão não prova,
por si só, que exista uma passagem especializada para esse ramo.

### Pós-processamento MSI

`sub_14019E5B0` adiciona correlação específica do Windows Installer depois de
parte das passagens de Classes. Foram observados `LocalPackage`, `Patches`,
`Products`, `Features`, `UpgradeCodes`, `Folders`, `Assemblies` e
`UserData\\...\\Components`, incluindo áreas por usuário. O significado
completo dos estados internos e o critério final de classificação ainda não
estão resolvidos. Não implementar heurísticas MSI como se já conhecêssemos
integralmente a semântica do Revo.

### Modelo interno de candidatos (nova evidência IDA)

- `sub_14017DD00` resolve/cria nós para um caminho segmentado e mantém uma
  estrutura hierárquica de nós. `sub_14017D9F0` constrói cada nó, com links
  para pai/irmãos/filhos e uma lista tipada de objetos `VSRegVal`. Isto indica
  que os resultados não são apenas uma lista plana de strings.
- `sub_14017E160` garante/recupera um nó de caminho, grava o argumento de
  contexto em `+32` e atualiza um campo de estado em `+36`. A rotina demonstra
  transições observadas `0 -> 1` (sob condição de nó sem valores/filhos) e
  `2 -> 5`. **Os números ainda não têm nomes semânticos confirmados**; não os
  chamar de "seguro", "órfão" ou "confirmado".
- `sub_14017E1C0` adiciona ou combina um valor dentro do nó de caminho,
  identificando-o por nome com `StrCmpIW`. Atualiza tipo e bytes em estados
  específicos; estados negativos são preservados, estados `0/1` passam a `5`,
  estado `3` passa a `2`, e um valor novo é criado com estado inicial `2`.
  Se o nó pai tem estado `4`, a criação do novo valor é recusada. Isso é uma
  máquina de estados de coleta/merge comprovada, mas **não é ainda a
  classificação final apresentada ao utilizador**.
- `sub_1400988B0` constrói `VSRegVal`: nome, tipo, buffer de bytes e estruturas
  auxiliares. O construtor põe um campo `+8` em 1; o caller define `+12` como
  2. Os dados são preservados como bytes, sem exigir string.
- `sub_140186B60` normaliza caminhos de executáveis/instalação usados como
  pistas: remove aspas, acrescenta barra final, valida por `sub_14019C080`,
  deduplica e guarda variantes short path, expandidas/não expandidas de
  variáveis de ambiente e long path. Não confundir esta normalização de
  caminhos de ficheiro com o predicado de dados do Registry.
- O wrapper `CRegistry` permite interpretar melhor os campos: `+24` recebe o
  `LSTATUS` de `RegOpenKeyExW`/enumeração; `sub_14009A4E0` usa `RegEnumKeyExW`
  e `sub_14009A610` usa `RegEnumValueW`; getters `sub_14009A8A0` e
  `sub_14009A8B0` expõem `+64` e `+68`, respetivamente. A leitura cruzada
  indica `+64 = número de subchaves` e `+68 = número de valores`; `+84` é o
  tamanho máximo de dados do valor (`sub_14009B520`).
- Em `sub_14019E5B0`, a condição `OpenWithProgids` com `CRegistry+64 == 1`
  significa que a ramificação depende de exatamente uma subchave, não de um
  estado genérico de sucesso do wrapper. O caminho alternativo cria um
  candidato de chave e marca `+36 = 1`.

## 3. Outros mecanismos do Revo já analisados

- A análise dos wrappers `*Transacted*` **não demonstrou uso real de TxF**:
  não foram encontrados `CreateTransaction*`, `CommitTransaction*` ou
  `RollbackTransaction*` nos binários examinados; os wrappers têm fallback
  para APIs normais. Não portar TxF.
- O Revo apaga itens com `SHFileOperationW` e respeita cancelamento; quando a
  operação não conclui, há tentativa de agendar a remoção para o reboot com
  `MoveFileExW(..., MOVEFILE_DELAY_UNTIL_REBOOT)`.
- **Correção importante de documentação:** a auditoria de paridade em
  `KITLUGIA_VS_REVO_PARITY.md` §1 corrige a leitura antiga das flags. `1044`
  (`0x414`) não inclui `FOF_ALLOWUNDO` e é permanente; `1108` (`0x454`) inclui
  `FOF_ALLOWUNDO` (`0x40`) e envia à Lixeira. A diferença não é
  `FOF_RENAMEONCOLLISION`. O pseudocódigo na análise principal foi corrigido
  para usar a mesma ordem que a tabela de flags.
- Há uma rotina de alteração de ACL/owner para permitir acesso a chaves
  protegidas. Não copiar automaticamente: é uma operação privilegiada e mais
  agressiva do que o necessário para um primeiro scanner read-only.
- O dispatcher de linha de comando reconhece `/leftovers`; o modo exige
  argumentos adicionais. O formato exato e a semântica integral dos alvos
  ainda não devem ser tratados como contrato de compatibilidade.
- **Correção da conclusão antiga sobre System Restore:** `RevoSrp.exe` está
  presente na instalação e a sua base IDA contém implementação real. A função
  `sub_140007860` carrega `SrClient.dll`, resolve dinamicamente
  `SRSetRestorePointW` e `SRRemoveRestorePointW`, envia o evento de início
  (100) e de fim (101), e verifica o `SequenceNumber` via WMI (`SELECT * FROM
  SystemRestore`). Se a verificação falha, tenta remover o ponto criado e usa
  `sub_140007C20` para chamar WMI `SystemRestore.CreateRestorePoint`, com
  `RestorePointType=dword_14004F000` e `EventType=100`. O `3` no decompilado
  é `VARIANT.vt=VT_I4`, não o tipo do ponto; o main passa `-t=1`, portanto
  o fallback WMI também usa `APPLICATION_UNINSTALL` (1). A integração no fluxo principal
  também ficou confirmada: `sub_140167A10` monta
  `RevoSrp.exe -SRP -t=1 -name="Revo Uninstaller's restore point - <app>"`;
  `sub_140167770` usa `CreateProcessW` com `CREATE_NO_WINDOW | CREATE_DEFAULT_ERROR_MODE`,
  espera o processo terminar e exige exit code `1`. A rotina é chamada por
  quatro handlers de fluxo de desinstalação (`sub_14008A230`, `sub_14008ADD0`,
  `sub_14008F620`, `sub_140099130`) depois de ler a opção persistida
  `Uninstaller\\Create System Restore Pont`, cujo default observado é `1`.
  Assim, esta build tenta criar o ponto durante esses fluxos quando a opção
  está ativada; ainda falta determinar a política de frequência e se todos os
  caminhos de desinstalação passam por um desses handlers.
- Ambos os caminhos usam tipo efetivo 1 (`APPLICATION_UNINSTALL`):
  `SRSetRestorePointW` recebe `dwRestorePtType=1` (`-t=1`) e sequência
  BEGIN=100/END=101; o fallback WMI passa `dword_14004F000` e `EventType=100`.
- **Efeito colateral global confirmado no código:** antes da chamada, o helper
  abre `HKLM\\Software\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore`
  com `KEY_ALL_ACCESS` e chama `RegSetValueExW` (wrapper `sub_1400103C0`)
  para gravar DWORD zero em `SystemRestorePointCreationFrequency` e
  `RPSessionInterval`. Não consulta os valores anteriores nem há caminho de
  restauração deles no `RevoSrp.exe` analisado. A Microsoft documenta que o
  primeiro valor em zero impede a supressão padrão de 24 horas; `RPSessionInterval`
  zero é o default que desativa checkpoints agendados durante a sessão.
  Portanto, se o utilizador tinha `RPSessionInterval` não-zero, o Revo também
  o sobrescreve sem o restaurar. Não copiar este comportamento para o protótipo
  Rust: não modificar configurações globais do System Restore.

### RevoProcessDetector.sys e cliente no RevoUninHelper

- `DriverEntry` faz binding WDF (`WdfVersionBind`); `sub_1400014B0` cria
  `\\Device\\RevoDetector` e o link `\\DosDevices\\RevoDetector`, regista
  `NotifyRoutine` com `PsSetCreateProcessNotifyRoutineEx` e inicia a thread
  `HandleInformation`. O caminho de dispositivo/IRP é WDM-style.
- `NotifyRoutine` só trata eventos de criação (`CreateInfo != NULL`), guardando
  PID, ParentProcessId e linha de comando. Limita a fila a 300 eventos e a linha
  de comando a 16.282 bytes (0x3F9A; até 8.141 unidades UTF-16); não filtra nomes
  de processo no kernel.
- `HandleInformation` drena a fila para um IRP pendente. O dispatch
  `sub_140001650` aceita apenas IOCTL `0x9C40E000`, com um único IRP pendente;
  o código é `METHOD_BUFFERED`, `FILE_READ_ACCESS | FILE_WRITE_ACCESS`, device
  type `0x9C40`, function `0x800`. O worker devolve PID, PID pai e linha de
  comando; não há callback de saída de processo nem rotina de terminar
  processos no driver.
- O helper `sub_140054C80` ativa `SeDebugPrivilege` e `SeLoadDriverPrivilege`,
  chama `FilterLoad("revoprocessdetector")` e, se o serviço não existir,
  instala `RevoProcessDetector.inf` via
  `RUNDLL32.EXE SETUPAPI.DLL,InstallHinfSection DefaultInstall 132 ...` e
  tenta carregar novamente.
- `sub_1400550B0` abre `\\\\.\\RevoDetector` com `GENERIC_READ | GENERIC_WRITE`,
  sem partilha, `OPEN_EXISTING`, e cria a thread cliente. `sub_140054980` faz
  polling bloqueante por `DeviceIoControl(0x9C40E000)` com buffer de 0x4000,
  converte cada registo e coloca eventos numa fila user-mode. O cleanup tenta
  `FilterUnload`; se falhar, executa `sc stop revoprocessdetector`.
- O INF instalado declara classe `ActivityMonitor`, dependência `FltMgr`,
  `SERVICE_FILE_SYSTEM_DRIVER`, início manual e altitude `370331`. **Há uma
  discrepância por resolver:** no binário analisado não aparecem imports,
  strings nem chamadas identificáveis a `FltRegisterFilter`/`FltStartFiltering`;
  o código visível é um driver com binding WDF, callback de processos e
  dispositivo/IRP próprio. Não concluir ainda que funciona como minifiltro de sistema de
  ficheiros só porque o INF o declara.
- O helper não trata os eventos como processos genéricos apenas: `sub_140055A40`
  reconhece padrões de uninstallers com `\\Ctor.dll`/`\\ctor.dll`, `LaunchSetup`
  e argumentos `- uninstall`, `-uninstall`, `-uninst`; `sub_140055F60`
  reconhece `msiexec.exe` com `/x {GUID}` e extrai o ProductCode. `sub_140055320`
  constrói `CDetectedInstaller` com o identificador extraído e flags de tipo.
- `sub_140013040` cruza estes objetos com regras/estruturas internas; quando
  o estado resultante é 2, `sub_140012250` cria e enfileira `DialogTask` tipo 4.
  O dispatcher `sub_140016510` encaminha tipo 4 para
  `CNotification_LeftoversDetected`, que contém `CCleanButton`. Isto sustenta
  fortemente que o driver alimenta a deteção de desinstaladores de terceiros e
  notificações para limpeza de resíduos. O fluxo exato de decisão e o momento
  em que a notificação aparece ainda precisam de validação dinâmica.
- O driver não encerra processos; limita-se a recolher e entregar notificações
  de criação. O encerramento/limpeza é uma decisão do helper/UI, não do callback
  do kernel.

### Consumo dos resultados `/leftovers` e caso especial SharedDlls

- `sub_1401791C0` é o entrypoint de `/leftovers`: valida os argumentos,
  carrega um `VSRegTree` serializado de um ficheiro por `sub_14017D5B0`,
  reconstrói a árvore por `sub_14017D710` e prepara a UI. `sub_14017D850`
  converte os nós internos em `VSRegTreeItem`; os campos de contexto/estado
  (`node+32`, `node+36`) são copiados para o item (`+20`, `+24`) e serializados.
  Isto confirma que o ficheiro passado a `/leftovers` contém uma árvore de
  candidatos com metadados, não apenas uma lista de caminhos.
- `sub_1400128F0` normaliza nomes de roots para apresentação. `sub_140012F90`
  remove da árvore certos candidatos de `Installer\\UserData\\...\\Components`
  que não correspondem ao ramo `Classes`. `sub_140013460` percorre raízes de
  serviços; a semântica completa dessa filtragem ainda está pendente.
- O caso `SharedDlls` é uma ação especial da UI, não uma simples exclusão
  genérica: `sub_140096CC0` confirma o ramo selecionado e chama
  `sub_140012BC0`. Esta rotina lê o DWORD atual em
  `HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\SharedDlls`, calcula
  a diferença entre dois DWORDs guardados no `VSRegVal` e subtrai essa diferença
  ao contador atual. Se o resultado é zero, usa `RegDeleteValueW`; caso
  contrário, grava o novo DWORD com `RegSetValueExW`. Há variante WOW64.
- Se a escrita/remoção falha com `ERROR_ACCESS_DENIED`, os wrappers
  `sub_140161AA0`, `sub_140162190` e `sub_140162240` chamam
  `sub_140161700` para alterar ACL/owner e tentam novamente. Portanto, esta
  ação pode modificar permissões e dados reais do Registro, mas só no caminho
  especial de remoção de SharedDlls escolhido na UI. Não incluir no protótipo
  read-only.
- `sub_140096CC0` lê `Uninstaller\\BackUpReg` com default `1`, mas ainda falta
  confirmar como esse valor controla a cópia de segurança nesta ação.

### Filtros do módulo Junk Files (separados do Registry scanner)

- `sub_14004A510` constrói a lista de exclusões de ficheiros: adiciona sempre
  `*./` e `*../`, lê `Junk Files\\Exclude\\` e, se ainda não existir uma lista
  guardada, persiste 30 padrões internos inicializados por `sub_1400014D0`.
- A lista interna inclui diretórios de sistema/temporários e pastas de cache ou
  quarentena (por exemplo `*/temporary internet files/`, `*/system32/usmt/`,
  `*/system volume information/`, `*/norton antivirus/quarantine/`), além de
  padrões baseados em variáveis como `%CommonProgramFiles%/` e `%windir%/security/`.
- `sub_14004A700` expande variáveis de ambiente com `ExpandEnvironmentStringsW`
  e normaliza separadores antes de inserir as entradas. `sub_14004A480` também
  acrescenta `*.$$$` se `HKCR\\.$$$` existir.
- `sub_14004AA90` carrega `Junk Files\\Include\\` e adiciona as entradas
  marcadas com DWORD `1` à lista de inclusão. As rotinas de UI persistem as
  listas como nomes de valor por caminho, com DWORD booleano.
- Estes filtros pertencem ao scanner de ficheiros Junk Files; não são a lista
  `RegExclude` e não devem ser confundidos com os predicados de Registry Classes.

## 4. Lacunas que impedem declarar paridade completa

1. Origem e semântica das listas/campos do contexto, incluindo `a1+24`,
   `a1+344` e `a1+384`.
2. Não foi encontrada uma pontuação/confiança de “resíduo vs. falso positivo”.
   A evidência atual aponta para matching por regras + poda de falsos positivos
   + seleção manual na árvore `VSRegTree`. Confirmar se existe algum ranking
   adicional antes da UI.
3. Cobertura dedicada de todos os ramos excluídos, especialmente
   `ActivatableClasses`, `Installer`, `SystemFileAssociations`, `Media Type` e
   `curfile`.
4. Como os resultados do scanner se relacionam com a decisão final de apagar.
5. `Uninstaller\\RegExclude`: writer confirmado no menu do Registry Tree
   (`sub_1400948F0`, command 8696). Guarda cada caminho excluído como nome de
   valor com DWORD `4` sob HKCU `...\\Uninstaller\\RegExclude`; o UI marca
   também descendentes com estado 4. O RTTI `CDlgAddTracedRegExclude` existe,
   mas o construtor não tem xrefs de instanciação; command 8699 é export HTML.
   Ainda não foi encontrado reader da subkey nem prova de que alimente
   `sub_1401822A0` — provável writer legado/código morto, por enquanto.
6. Marcadores `ADCU` / `ADAU`: strings encontradas, mas sem xrefs de código
   confirmados; quem escreve/lê e o formato permanecem desconhecidos.
7. SQLite: o engine estático e strings internas estão presentes, mas não foi
   identificado caminho de DB persistente, schema Revo ou SQL de negócio; validar
   se o uso se limita a UI/property-grid e componentes internos do SQLite.
8. Validar dinamicamente o timing e as regras que associam eventos de criação
   de processos / ProductCode / paths às notificações; explicar a discrepância
   INF `FltMgr`/altitude vs. driver sem APIs de minifilter.
9. Confirmar em ambiente de teste o efeito persistente dos writes a
   `SystemRestorePointCreationFrequency` e `RPSessionInterval`; a análise estática
   mostra gravação de zero e não encontrou restauração. Entender também o fallback
   `LastIndex` e a cobertura de todos os fluxos de desinstalação.
10. Validação dinâmica lado a lado ainda não concluída.
11. Nomes e significado dos estados internos de nó (`+36`) e valor (`+12`),
    incluindo todos os escritores/leitores e a transição para os estados
    finais exibidos na UI.
12. Semântica dos flags/campos auxiliares de `VSRegVal` (`+8`, `+72`, `+80`)
    e do campo de contexto gravado em nó `+32`.
13. Resolver a discrepância INF ActivityMonitor/FltMgr vs. driver WDM sem
    `FltRegisterFilter`; validar o fluxo user-mode de deteção de uninstallers e
    as regras que ligam MSI ProductCode/paths à notificação de leftovers.
14. Confirmar por completo os estados de seleção tri-state (`node+36` e
    `VSRegVal+12`) e mapear `VSRegTreeItem+12/+16`; `+20` já é registry view
    (1=32-bit, 2=64-bit). Fechar também a filtragem de serviços em
    `sub_140013460`.
15. Confirmar quando `BackUpReg` é aplicado à operação especial `SharedDlls` e
    como o Revo guarda/restaura o valor anterior do contador.
16. Fechar a semântica dos 30 padrões de Junk Files e do matcher de caminhos;
    separar definitivamente estas regras das exclusões de Registry Classes.

## 5. Proposta: protótipo Rust em etapas

### Etapa R0 — motor read-only do Registro

Criar um crate Windows Rust independente, sem GUI e sem qualquer API de
exclusão. Responsabilidades:

- abrir roots explicitamente configurados, respeitando registry view 32/64;
- enumerar chaves/valores com APIs Win32 (`RegOpenKeyExW`,
  `RegQueryInfoKeyW`, `RegEnumKeyExW`, `RegEnumValueW`);
- representar cada passagem com `depth_limit`, listas de exclusão e três
  predicados independentes (subkey name, value name, value data);
- suportar os dois sinks observados: coleta intermediária equivalente a
  `sub_140182B20` e inserção direta equivalente a `sub_140182380`;
- implementar comparação ordinal/case-insensitive Windows e substring sem
  confundir os modos;
- expandir `REG_EXPAND_SZ` e decompor `REG_MULTI_SZ` corretamente;
- suportar cancelamento cooperativo e limites de resultados;
- emitir candidatos estruturados com hive, view, caminho, nome do valor,
  tipo, dados, motivo do match, regra usada e profundidade;
- nunca transformar um candidato em ordem de deleção.

### Etapa R1 — testes determinísticos

- criar hives/chaves temporárias com fixtures próprias e valores dos tipos
  suportados;
- testar igualdade vs substring, case-insensitivity, exclusões, expansão de
  ambiente, `MULTI_SZ`, limites de profundidade, cancelamento e acesso negado;
- validar que resultados são reproduzíveis e que nenhum teste escreve fora
  do hive temporário;
- comparar manualmente a saída com pseudocódigo/dumps do IDA, sem chamar isso
  de paridade total.
- deixar o algoritmo de segmentos `sub_140183590` como etapa separada, depois
  de o enumerador comum estar testado.

### Etapa R2 — roots de Classes e correlação

Adicionar roots específicos um a um, apenas quando a chamada correspondente
no IDA estiver documentada. Manter o pós-processamento MSI como módulo
separado e inicialmente observacional. Só avançar quando a semântica dos
campos/estados tiver evidência suficiente.

### Etapa R3 — harness de comparação

Usar o TreeViewer como aplicação descartável previamente escolhida para
experimentos controlados, se/ quando retomarmos a validação dinâmica. Registrar
inventário antes/depois, candidatos, falsos positivos e tempo de execução.
Não desinstalar o Revo nem alterar outros aplicativos/dados.

## 6. Arquitetura Rust sugerida

```text
revo-rs-lab/
  crates/
    registry-engine/   # enumeração Win32, matching, exclusões, cancelamento
    candidate-model/   # Candidate, MatchReason, RegistryView, ScanPass
    revo-roots/        # roots e parâmetros documentados por callsite
    msi-correlator/    # reservado; começa desabilitado/observacional
    scan-cli/          # JSONL/JSON para inspeção e comparação
  tests/
    fixtures/          # hives temporários e dados sintéticos
```

Preferir `windows` ou `windows-sys` para bindings Win32; encapsular handles
RAII e converter strings UTF-16 sem perda. O modelo deve preservar dados
brutos/tipo do Registro em vez de normalizar tudo para texto. A saída JSONL
deve carregar a regra que produziu cada candidato para permitir auditoria.

## 7. Critérios para começar a implementação

- Escopo inicial aprovado: somente scanner read-only de Registro.
- Não implementar remoção, take-ownership, alteração de ACL, driver, TxF ou
  persistência de estado do Revo.
- Primeiro marco de sucesso: testes de fixtures passando e resultados
  explicáveis, não “limpar mais coisas”.
- Qualquer fase destrutiva ou validação de desinstalação exige confirmação
  específica antes de executar.

## 8. Fontes internas da análise

- `REVO_SCAN_PROFILES_AND_ROOTS_2026-12-02.md`
- `REVO_UNINSTALLER_ANALYSIS.md`
- `REVO_UNINSTALLER_PLANO.md`
- `KITLUGIA_VS_REVO_PARITY.md`
- `REVO_REGISTRY_SCANNER_APPENDIX_2026-12-02.md`
- `REVO_SCAN_PROFILES_AND_ROOTS_2026-12-02.md`
- `revo-evidence-2026-12-02/README.txt` e `SHA256-manifest.txt`
- `revo-evidence-2026-12-02/main_registry_candidate_semantics.txt` e
  `main_registry_candidate_model.txt` (novos dumps direcionados do IDA 9.3)
- `revo-evidence-2026-12-02/revosrp_restore_analysis.txt` e
  `revosrp_restore_functions.txt` (implementação de ponto de restauro)
- `revo-evidence-2026-12-02/driver_functions.txt`, `RevoProcessDetector.inf`,
  `helper_driver_paths.txt` e `helper_driver_protocol.txt` (driver e cliente)
- `revo-evidence-2026-12-02/helper_installer_detection.txt` e
  `helper_notification_flow.txt` (heurísticas MSI/uninstaller e notificações)
- `revo-evidence-2026-12-02/main_candidate_region.txt`,
  `main_registry_tree_consumers.txt`, `main_leftovers_ui.txt` e
  `main_shared_dll_postprocess.txt` (árvore serializada, UI e SharedDlls)
- `revo-evidence-2026-12-02/main_registry_scan_entrypoints.txt`,
  `main_registry_scan_context_builders.txt`, `main_registry_scan_orchestration.txt`,
  `main_registry_scan_functions_direct.txt`, `main_registry_scan_context_entry.txt`,
  `main_registry_scan_search_terms.txt`, `main_scan_mode_callers.txt`,
  `main_registry_match_lists.txt`, `main_registry_candidate_insert.txt`,
  `main_scan_thread_setup.txt` e `main_scan_mode_callsite_disasm.txt`

## 9. Implementação iniciada — `revo-rs-lab`

O protótipo independente R0 já foi criado em `revo-rs-lab/`, sem reutilizar nem
alterar `rust_native`. Tem enumeração Registry read-only, views 32/64, matching
de nomes/dados, matcher inicial de segmentos `sub_140183590`, tipos string
suportados, exclusões, limites, cancelamento, JSON e famílias iniciais de roots
(`general`, `classes`, `extended`). Em 02/12/2026: `cargo test` 11/11, Clippy
sem warnings e Release compilado. Teste
real 7-Zip e verificação Procmon documentados em
`REVO_RUST_LAB_PROGRESS_2026-12-02.md`.

Isto é um primeiro motor de enumeração e não paridade com Revo: o matcher
`sub_140183590` tem uma implementação inicial de segmentos, mas faltam validar
seus parâmetros/callsites, roots completos, MSI correlator, pós-processamento,
estados/classificação da árvore e comparação dinâmica de leftovers. Não existe
qualquer API de remoção no protótipo.

