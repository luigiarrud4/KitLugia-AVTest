# Revo Uninstaller — perfis e roots do scanner de resíduos

> Atualizado em 2026-12-02. Complementa `REVO_UNINSTALLER_ANALYSIS.md` e
> `REVO_RUST_PROTOTYPE_READINESS_2026-12-02.md`. Base: descompilação estática
> de `RevoUnin.exe` 2.7.2 no IDA Pro 9.3 / Hex-Rays 9.3.

## 1. Dispatcher e perfis

`sub_140181FF0(context, mode)` grava `context+16 = mode` e inicia uma thread
MFC (`AfxBeginThread`) cujo entrypoint `sub_140180CA0` chama
`sub_140182060`. Os chamadores obtêm `mode` de campos da UI, em alguns casos
subtraindo 1; os rótulos exatos das opções ainda não foram ligados aos valores.

`sub_140182060` despacha o scan conforme os campos do contexto:

| Campo | Significado observado |
|---|---|
| `a1+16` | perfil `0`, `1` ou `2` |
| `a1+756` | flag adicional definida para Chrome, Firefox e Opera |
| `a1+800` | nome do aplicativo alvo |
| `a1+900` | profundidade configurada para várias passagens |
| `a1+904` | árvore de resultados `VSRegTree` |
| `a1+976` | seleciona o fluxo especial AppModel/WindowsApps (`sub_1401A0A20`) |

- Perfil 0: `sub_140184130` — passagens gerais de resíduos (`sub_14019F600`,
  `sub_14018C0E0`, `sub_140189470`, `sub_14018BB10` e varreduras de caminhos).
- Perfil 1: `sub_1401843A0` — repete as passagens gerais e acrescenta o scanner
  especializado `SOFTWARE\Classes` (`sub_14018DA70`), correlação MSI
  (`sub_140194BA0`) e fallback `sub_14018D510` quando os dois workers
  `sub_14018BB10` / `sub_14018CDE0` não encontram resultados.
- Perfil 2: `sub_140184410` — caminho alternativo extenso, com varredura
  recursiva de HKCU/HKLM `SOFTWARE`, TaskCache, Services, Eventlog, Control Panel
  Cpls, COM/Classes, MIME, Shell Extensions e Internet Explorer. Usa
  `sub_140182380` e `sub_140183590` diretamente, sem chamar o orquestrador
  `sub_14018DA70`.
- Flag `a1+976`: `sub_1401A0A20` — fluxo específico para AppModel/WindowsApps,
  com roots de pacotes, tarefas agendadas e dados de aplicações modernas.
- Todos os perfis passam pelo pós-processamento comum `sub_1401A0790`.

## 2. Como o contexto constrói os padrões

- `a1+24` é uma `CStringArray` de termos de pesquisa associados à aplicação.
  `sub_140183D80` adiciona strings válidas e únicas, depois de validação por
  `sub_140183DE0` e deduplicação.
- `a1+344` contém caminhos de instalação originais recolhidos do contexto.
- `a1+384` contém variantes normalizadas usadas em pesquisas de Registro.
  `sub_140186B60` pode adicionar caminho original, short path, expansão de
  variável de ambiente, forma não expandida e long path. `sub_140186B40` copia
  essa lista para passagens que procuram dados de valores.
- `sub_14019F600` contém exceções hard-coded para aplicações específicas
  (incluindo Adobe Flash/Dreamweaver, LDPlayer, 360 Total Security, Viber,
  Microsoft Edge, Lightspeed e Java Update). Estas exceções acrescentam termos
  ou caminhos; não são regras universais.

## 3. Roots principais observados

### 3.1 Passagens gerais de Uninstall / SOFTWARE (`sub_140189470`)

O mesmo worker `sub_140182B20` é reutilizado com combinações diferentes de
view, profundidade, limite de resultados e flags de matching. Roots observados:

- HKCU/HKLM `SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`, incluindo
  variantes `WOW6432Node`.
- HKCU Explorer `MenuOrder\Start Menu2\Programs`.
- HKLM `App Management\ARPCache`.
- `RegisteredApplications` e `Clients`, incluindo WOW6432Node.
- `Microsoft\Windows NT\CurrentVersion\Print\Printers` (WOW6432Node).
- `Microsoft\Shared Tools\MSConfig\startupreg`.
- HKCU Explorer `FeatureUsage`.
- HKLM `App Paths`, incluindo WOW6432Node.
- HKCU/HKLM `Run`, `RunServices`, `RunServicesOnce` e
  `Policies\Explorer\Run`.
- `SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy`.
- HKCU `ShellNoRoam\MUICache` e `Microsoft\Windows\HTML Help`.
- HKCU/HKLM `AppCompatFlags\Layers` e
  `Compatibility Assistant\Persisted`.
- HKCU/HKLM `Windows\CurrentVersion\UFH\SHC` e `UFH\ARP`.
- HKLM `Windows\CurrentVersion\SharedDLLs` e variante WOW6432Node.
- Windows Installer: `Installer\UserData\...\Products`, `Patches`,
  `Features`, `Components`, `Folders`, `Assemblies`, e `UpgradeCodes` em
  HKLM `SOFTWARE\Classes`, HKLM `SOFTWARE\Microsoft\Windows\CurrentVersion`
  e HKCU `SOFTWARE\Microsoft\Installer`.

### 3.2 Serviços, tarefas e raízes de sistema (`sub_14018BB10`)

- Busca por componentes de caminho em HKCU/HKLM `SOFTWARE`, usando
  `sub_140183590` (matcher de segmentos de subchave, distinto do worker de
  valores `sub_140182B20`).
- Task Scheduler: `SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree`,
  `Tasks`, `Plain`, `Logon` e `Boot`.
- HKLM `SOFTWARE\Microsoft\Windows\CurrentVersion\Control Panel\Cpls`.
- `SYSTEM\CurrentControlSet\Services`, subchaves `Enum` dos serviços e
  `SYSTEM\CurrentControlSet\Services\Eventlog\Application` / `System`.
- Para serviços, lê `Count` e os valores indexados da subkey `Enum`, depois
  normaliza caminhos `REGISTRY\HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Enum`.

### 3.3 Perfil AppModel / WindowsApps (`sub_1401A0A20`)

Roots e dados observados incluem:

- HKCU `Software\Classes\Local Settings\MrtCache`.
- HKCU/HKLM `Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages`.
- HKLM `SOFTWARE\Microsoft\Windows\CurrentVersion\AppModel\PackageRepository\Packages`.
- `AppModel\Deployment\Package`, `SystemAppData`, `InstallService\State\CategoryCache`,
  `AppContainer\Storage`, `SettingSync`, `UserData\UninstallTimes` e
  `SettingSync\Telemetry\SaveKnowledgeLastSuccess`.
- `TaskCache` e `Control Panel\Cpls` também são consultados neste fluxo.
- Há pesquisa de diretórios de pacotes sob `WindowsApps` e dados locais de
  pacotes; existem condições específicas para Edge e BlueMail.

### 3.4 Perfil 2: varredura alternativa (`sub_140184410`)

Além de TaskCache/Services/Cpls, este perfil percorre roots COM e de shell:

- HKCU/HKLM `SOFTWARE\Classes` e `SOFTWARE\Classes\Applications`;
- `CLSID`, `AppID`, `Interface`, `TypeLib`, `Record` e variantes
  `WOW6432Node\Classes` / `Classes\WOW6432Node`;
- `SOFTWARE\Classes\MIME\Database\Content Type`;
- `Software\Microsoft\Windows\CurrentVersion\Ext`;
- Explorer Browser Helper Objects, Internet Explorer Extensions, Explorer Bars
  e Toolbar.

O perfil usa `sub_140182380` e `sub_140183590` com parâmetros próprios; não é
simplesmente uma chamada duplicada a `sub_14018DA70`.

### 3.5 Scanner especializado Registry Classes (`sub_14018DA70`)

Ver a lista de roots e o comportamento detalhado em
`REVO_REGISTRY_SCANNER_APPENDIX_2026-12-02.md`. Este é um perfil dedicado,
além das passagens gerais acima.

## 4. Pós-processamento comum

`sub_1401A0790` remove falsos positivos conhecidos da árvore:

- HKCU `Software\Classes\Local Settings\MrtCache`;
- HKCU `Software\Microsoft\Tracing\WPPMediaPerApp`;
- caminhos AppModel/AppContainer sob HKCU e HKLM;
- determinados filhos sob HKCU `Software\Classes` cujo nome começa por
  `App`, exceto `Applications`.

Isto é uma poda posterior dos resultados, distinta das exclusões internas
passadas ao worker.

Depois da poda, os candidatos são apresentados numa árvore com estados de
inclusão/seleção e exclusão definidos pela UI. Até agora não foi localizado um
score automático de confiança para classificar cada candidato como resíduo ou
falso positivo; a decisão final parece ser baseada nas regras de matching,
nas podas e na seleção do usuário.

## 5. Worker recursivo — contrato útil para Rust

`sub_140182B20` recebe, além do hive/root/caminho e das listas de padrões,
parâmetros independentes para registry view, profundidade, limite de resultados,
matching de nome de subchave, nome de valor e dados, igualdade/sub-string e
supressão de matching de dados apenas no root atual. O mapeamento completo
dos 16 parâmetros está em `REVO_RUST_PROTOTYPE_READINESS_2026-12-02.md` §2.

`sub_140182380` usa praticamente os mesmos parâmetros (sem `a16`) e insere
diretamente na árvore `VSRegTree` via `sub_14017E160` / `sub_14017E1C0`, ao
contrário do `sub_140182B20`, que agrega candidatos numa lista intermediária.
Nos dois workers, `a9 != 0` abre com `KEY_READ | KEY_WOW64_64KEY` e guarda view
`2`; `a9 == 0` abre com `KEY_READ | KEY_WOW64_32KEY` e guarda view `1`. Em
`sub_140182380`, `a10` controla a recursão, `a11` limita matches restantes,
`a12/a13/a14` habilitam respetivamente matching de nome de subchave, nome de
valor e dados do valor.

`sub_140183590` é outro worker: percorre subchaves e compara segmentos de
caminho contra uma lista de strings. Não o reduzir ao mesmo algoritmo de
matching de valores; exige que um número configurado de segmentos corresponda
exatamente e remove cada segmento satisfeito da lista temporária.

Detalhe confirmado no dump `main_registry_classes_callgraph.txt`:

- O caminho acumulado é dividido por `\\` (`sub_140044EC0` usa `wcsspn` /
  `wcscspn`); cada segmento é comparado por `StrCmpIW` com os padrões ainda
  disponíveis numa cópia da `CStringArray`.
- Ao encontrar um padrão, remove-o da cópia (`CStringArray::RemoveAt`) e
  incrementa o contador de segmentos correspondentes. O mesmo padrão não pode
  ser reutilizado duas vezes no mesmo caminho; a ordem dos padrões não precisa
  ser a ordem dos segmentos.
- Quando o contador atinge `a9`, insere o caminho na árvore (`sub_14017E160`),
  decrementa `a13` e incrementa o contador de resultados. Caso contrário,
  enumera recursivamente as subchaves com `a12 - 1`.
- `a10` é passado a `sub_1401822A0` para excluir nomes de subchave (modo 1);
  `a11 != 0` abre a view 64-bit (`0x20119`) e `a11 == 0` a view 32-bit
  (`0x20219`). A espera do evento de cancelamento é verificada no loop.
- `a14` é encaminhado sem alteração na recursão, mas não é lido diretamente
  nesta função; o seu significado continua desconhecido.

## 6. O que ainda não está resolvido

- `node+32` / `VSRegTreeItem+20` é registry view (`1`=32-bit, `2`=64-bit).
  `node+36` / `VSRegTreeItem+24` e `VSRegVal+12` são estados de seleção/merge
  da UI, não classificação de confiança. Inferência atual: nó 1 selecionado,
  2 desmarcado, 4 excluído, 5 parcial; valor 2 selecionado, 3 desmarcado,
  5 parcial/conflito, negativo ignorado.
- Relação exata entre os três perfis `a1+16` e as opções/estados da UI.
- Leitor de `Uninstaller\RegExclude`; só o writer de exclusões da árvore foi
  localizado.
- Matching completo de `sub_140183590` e flags de todas as chamadas.
- Regras específicas de cada exceção em `sub_14019F600`.
- Validação dinâmica comparando roots/candidatos do Revo com um laboratório.

## 7. Evidência

- `revo-evidence-2026-12-02/main_registry_scan_entrypoints.txt`
- `revo-evidence-2026-12-02/main_registry_scan_context_builders.txt`
- `revo-evidence-2026-12-02/main_registry_scan_functions_direct.txt`
- `revo-evidence-2026-12-02/main_registry_scan_context_entry.txt`
- `revo-evidence-2026-12-02/main_registry_scan_search_terms.txt`
- `revo-evidence-2026-12-02/main_scan_mode_callers.txt`
- `revo-evidence-2026-12-02/main_scan_thread_setup.txt` and
  `main_scan_mode_callsite_disasm.txt`
- `revo-evidence-2026-12-02/main_registry_candidate_insert.txt`
- `revo-evidence-2026-12-02/main_registry_candidate_status.txt`
