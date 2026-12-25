# Auditoria de configurações e central de controle — 22/12/2026

## Objetivo

Mapear as opções persistentes e os controles de módulos do KitLugia, facilitar a localização das configurações e permitir silenciar separadamente os alertas que não interessam ao usuário. Esta revisão não altera preferências existentes do Windows nem escolhe novos valores padrão para otimizações do sistema.

## Mudanças implementadas

### Central de Configurações

- Adicionadas opções diretas para **Turbo Explorer automático** e **Download Boost**, ligadas às propriedades reais do `TrayIconService` e persistidas em `HKCU\Software\KitLugia\TraySettings`.
- Adicionadas opções individuais de alerta para **RAM alta**, **CPU alta sustentada** e **processo não responsivo**.
- Mantido o interruptor geral **Alertas inteligentes**, que desativa todas as três categorias sem apagar suas preferências individuais.
- Adicionado catálogo de navegação para as páginas dos módulos. As configurações detalhadas continuam nas páginas que são proprietárias dos recursos, evitando cópias de controles com fontes de verdade diferentes.
- A gravação de `settings.json` agora repete a gravação se outra alteração ocorrer enquanto a escrita anterior está em andamento; antes, o segundo pedido era descartado pelo guard `_isSavingSettings`.
- A carga inicial da página agora é protegida por `_isLoadingSettings`, evitando que alterações programáticas dos controles durante a leitura provoquem gravações prematuras.

### Política de alertas

- As três categorias têm chaves independentes: `EnableRamAlerts`, `EnableCpuAlerts` e `EnableUnresponsiveAlerts`.
- Instalações antigas sem essas chaves mantêm o comportamento anterior: todas começam habilitadas.
- CPU continua exigindo três amostras consecutivas acima do limite e rearma após cair abaixo de 85% do limite.
- Todas as categorias agora respeitam cooldown independente de cinco minutos por instância e categoria. O espaçamento global adicional limita a sequência de balões entre processos diferentes.
- O latch de CPU só é armado quando a notificação realmente é emitida. Se o cooldown estiver ativo, o alerta sustentado continua elegível e não é perdido apenas porque o processo permaneceu acima do limite.

## Onde ficam as configurações

| Área | Fonte de verdade | Observação |
|---|---|---|
| Notificações internas (toasts), intro, modo desenvolvedor e ponto de restauração | `%LOCALAPPDATA%\KitLugia\settings.json` | `ShowNotifications` silencia avisos comuns; erros e toasts de progresso continuam visíveis. |
| Alertas de processo, limiares, GameBoost, Explorer Turbo, Download Boost, ISLC e opções do Tray | `HKCU\Software\KitLugia\TraySettings` | As novas categorias de alerta usam chaves próprias. |
| Limites por processo | Arquivo JSON próprio do RAM Limiter | A página Monitor de RAM controla os limites e os modos Direto/Cérebro/Adaptativo. |
| Áreas e parâmetros da limpeza avançada | `HKCU\Software\KitLugia\AdvancedRamClean` | Modified Page List e outros critérios avançados podem causar I/O ou stutter; não são equivalentes a um simples toggle de limpeza. |
| Perfis e opções do GameBoost | Configuração por motor/perfil e TraySettings | ProBalance é configurado por motor; a opção global legada não é a fonte de verdade do motor atual. |
| Tweaks do Windows, serviços e políticas de sistema | Registro, serviços e/ou estado próprio de cada tweak | São alterações no Windows, não preferências cosméticas do Kit. Devem ser avaliadas individualmente e revertidas pelo próprio módulo. |
| Ferramentas de instalação, ISO, disco e reparo | Controles da própria página e parâmetros da operação | Vários controles são opções por execução, não serviços permanentes em segundo plano. |

## Semântica das notificações

1. **Notificações** em Configurações controla os toasts comuns da interface. Não desliga erros nem mensagens de progresso essenciais.
2. **Alertas inteligentes** controla o monitor de processos do Tray.
3. **RAM alta**, **CPU alta sustentada** e **não responsivo** são categorias independentes de balões do Tray.
4. **Detecção de crescimento de memória** (`AntiLeak`) é outro detector; não é a mesma categoria de RAM alta. A descrição da opção deve continuar deixando claro que crescimento é heurística, não prova de vazamento.
5. **Análise de comportamento** classifica padrões e registra no log; não deve ser confundida com uma notificação sonora.

## Achados da auditoria

- `RAMMonitorEnabled` no `AppSettings` é mantido por compatibilidade. A limpeza automática real usa `TrayIconService.AutoCleanEnabled`.
- `CloseToTray` e `MinimizeToTray` são gravados como `true` por compatibilidade; o comportamento atual é fixo e não oferece controles para desligá-los.
- `ProBalance` é uma chave legada. As opções `GameBoostProBalanceAuto/V1/V2/V3/V4` e o perfil customizado determinam o estado real do motor.
- `IslcAutoTune` é mantido por compatibilidade, mas o cálculo atual do ISLC é obrigatório e recalculado a partir da RAM física; não deve ser apresentado como uma escolha efetiva de modo manual.
- `DpcMonitorEnabled` existe como propriedade, mas nesta revisão não foi encontrado fluxo completo de persistência e consumo. Não foi exposto na central para evitar um controle sem efeito comprovado.
- `TimerBoost` e `NetworkBoost` aparecem tanto em configurações legadas quanto em perfis por processo. Os controles atuais de GameBoost são a interface adequada para esses recursos; não foram duplicados como toggles globais.
- O catálogo de Configurações é um índice de acesso. A existência de um botão não significa que todas as opções da página de destino sejam globais ou persistentes; algumas são por operação.

## Verificações

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 avisos e 0 erros após as alterações.
- `git diff --check`: sem erros de whitespace. O Git ainda apresenta avisos gerais de normalização LF/CRLF em arquivos locais já modificados.
- Build confirma compilação e resolução dos handlers XAML, mas não comprova comportamento visual nem emissão real dos balões. A nova tela e os alertas ainda precisam de teste manual com o Kit aberto.

## Teste manual recomendado

1. Abrir Configurações e confirmar que os toggles refletem os valores salvos.
2. Desligar somente CPU e confirmar que RAM e não responsivo continuam habilitados.
3. Desligar Alertas inteligentes e confirmar que as três categorias ficam inativas sem perder suas escolhas.
4. Reabrir a página e confirmar persistência dos três toggles e dos limiares.
5. Abrir os destinos do catálogo e confirmar navegação, especialmente RAM/ISLC, GameBoost, Tweaks e Serviços.
6. Com um processo de teste controlado, validar cooldown de cinco minutos e a regra de três amostras para CPU. Não usar processos críticos do Windows para provocar alertas.

## Limites desta rodada

O inventário percorreu as páginas WPF e os principais mecanismos persistentes. Não foi feita uma revisão semântica individual de cada tweak de Registro/serviço, nem foram aplicadas alterações em massa a esses recursos. Essa revisão deve continuar por famílias, comparando cada valor com seu mecanismo de reversão e estado observado no Windows.

---

## Consolidação comparativa — v2.0.67, v2.0.68 e desenvolvimento

### Referências e método

- Versão estável: tag `v2.0.67`, commit `5d6a361`.
- Versão publicada: `v2.0.68`, commit `0c11100` (`Deploy v2.0.68`). Entre os dois commits há um commit de publicação e 135 caminhos alterados.
- Desenvolvimento: working tree da branch `aaa`, comparado diretamente com `0c11100`. O estado já continha dezenas de alterações locais e arquivos não rastreados antes desta consolidação; nenhum deles foi descartado.
- AVTest: os snapshots locais foram tratados como evidência histórica auxiliar. O snapshot chamado `KitLugia-AVTest-main` declara 2.0.68, mas não contém `.git`; a pasta `KitLugia-AVTest-2.0.67` declara 2.0.62 e a pasta `KitLugia-AVTest-2.0.60` declara 2.0.29. Portanto, os nomes das pastas não comprovam a versão interna nem o commit de origem.

### Mudanças relevantes da publicação v2.0.68

| Subsistema | Mudanças observadas de v2.0.67 para v2.0.68 | Decisão de auditoria |
|---|---|---|
| Limpeza e armazenamento | Ampliação de `CleanupManager`, `BrowserCacheManager`, `NativeCleanupEnumerator`, `NativeMft`, `NativeDiskIo` e integração MFT/Rust; novos diagnósticos de locks de limpeza. | Preservar os mecanismos novos; manter as verificações de segurança e não substituir limpeza nativa por rotinas antigas sem prova de paridade. |
| Aplicativos e desinstalação | Expansão de `AppsPage`, `DeepUninstaller`, `RegistryProgram`, `PortableAppScanner` e ferramentas de sobras; implementação de paridade inspirada no Revo. | Preservar melhorias; operações destrutivas devem continuar com identificação e confirmação explícitas. |
| Inicialização | Expansão grande de `StartupManager`, Boot Tray e gestão de entradas de inicialização. | Preservar; reconciliação deve ser pontual (startup ou mudança de configuração), não um polling periódico. |
| Disco e mídia inicializável | Ampliação de `BootableMediaManager`, Winboot/WinPE, Rufus e páginas de partição; integração de terceiros. | Preservar validação física do USB antes de DiskPart/raw write. `FormatDrive` valida a letra escolhida contra o disco e revalida antes do comando destrutivo. A lista Rufus ainda expõe apenas a primeira partição com letra por disco. |
| Memória | Novo `AdaptiveProcessMemoryController`, mudanças em `AggressiveMemoryCleaner`, `MemoryDiagnostics` e `MemoryLeakProfiler`. | Preservar Adaptativo e melhorias de observação; não reintroduzir trim indiscriminado ou hard limits sem restauração segura. |
| Latência e energia | Refatoração de `LatencyAnalyzer`, novo perfil de energia para jogos e módulos HOP firmware/offline shrink. | Preservar como ferramentas especializadas; aplicar e restaurar estado Windows com baseline e validação. |
| Interface | Mudanças amplas em Dashboard, Apps, Cleanup, Partitions, Services, Updates, toasts, terminal e temas. | Preservar as melhorias visuais e de responsividade; validar fluxos de tarefa e resultados, não apenas aparência. |
| Rust | Crescimento do `rust_native` (cleanup scan/MFT/index) e laboratório Revo-RS. | Preservar integração e testes de paridade; laboratório/protótipo não é automaticamente caminho de produção. |

### Estado de desenvolvimento e central de Configurações

- O catálogo da central cobre 47 destinos `PageType` distintos (Dashboard é a página inicial, não uma configuração). A verificação encontrou 47 tags no XAML, correspondentes aos 47 destinos únicos; a rota `Optimization` foi adicionada sem renumerar valores anteriores do enum.
- A central apresenta opções com efeito global comprovado, como inicialização, intro, limpeza automática de RAM, GameBoost Pro, Turbo Boot/Shutdown, Standby Clean, Explorer Turbo, Download Boost, Anti-Stutter e alertas inteligentes. Opções avançadas permanecem nas páginas proprietárias e são acessíveis pelo catálogo, evitando duplicar fontes de verdade.
- Configurações por operação (formatação, reparo, limpeza selecionada, tarefas de inicialização e escolhas por perfil) não foram convertidas em toggles globais fictícios.
- O carregamento inicial dos controles precede a conexão efetiva com persistência; `_isLoadingSettings` evita gravações prematuras. `_savePending` repete uma gravação se outra alteração ocorrer enquanto a anterior está em andamento.
- Defaults das três categorias de alerta permanecem `true` para instalações antigas sem as chaves, preservando comportamento anterior. Desligar o controle geral não apaga as três preferências individuais.

### Política final de alertas inteligentes

- O cache de processos, estado de alertas e amostras de CPU usam `ProcessInstanceKey` (PID + `CreationTimeUtcTicks`), não apenas nome ou PID. Processos sem `StartTime` acessível não recebem identidade durável nem entram no cache de alertas, evitando associar uma instância reciclada ao estado anterior.
- O cache poda processos ausentes, PIDs reciclados, alertas e amostras de CPU. O detector de CPU usa deltas por instância.
- RAM alta, CPU sustentada e não responsivo têm cooldown independente de cinco minutos por instância e categoria. CPU exige três amostras consecutivas acima do limite e rearma abaixo de 85% do threshold. O latch só é armado quando a notificação correspondente é reservada para emissão.
- O limitador global é compartilhado com o detector de crescimento anormal de memória e limita balões a um por minuto. A reserva é atômica sob `_smartAlertThrottleLock`; um alerta adiado permanece elegível nos próximos ciclos. Não existe cooldown extra por nome do executável, pois isso bloquearia PIDs diferentes e categorias independentes.
- O detector de crescimento continua heurístico/observacional, com janela mínima de cinco minutos, crescimento relevante e amostras consecutivas; não altera prioridade, working set ou memória de terceiros.
- Os balões são notificações do Windows; não há som individual configurável por categoria. Alertas inteligentes são registrados no histórico de notificações. Análise comportamental continua registrando anomalias no log, sem emitir um segundo balão.

### Ciclo de vida, concorrência e restauração

- Tarefas de startup de `TrayIconService` são rastreadas; `LoadProcessLimits` e lançamento do Boot Tray não devem publicar callbacks de timer depois de Dispose. O encerramento aguarda workers rastreados antes de liberar recursos centrais.
- O watchdog do Explorer aguarda callbacks iniciados terminarem antes de capturar/aguardar a task de aplicação F11, fechando a janela em que uma task podia ser publicada depois do snapshot de encerramento.
- `ProcessMonitorPage` rastreia todas as custom optimizations em andamento e aguarda o conjunto completo antes de restaurar. `ProcessOptimizationManager` serializa captura/restauração de baseline.
- `AdaptiveProcessMemoryController` serializa Update, Restore e poda por stripe de PID; remoções são condicionais à referência observada. ProBalance captura/restaura sob lock do limite, compara a referência exata e valida a identidade após `TryAdd`.
- A restauração de prioridade/memory priority é condicional: se o usuário ou outro motor mudou o valor depois da aplicação, a restauração não sobrescreve a alteração externa. Falhas transitórias mantêm baseline pendente para nova tentativa.
- Presets de serviços incluem os serviços de terceiros também no caminho Restore; itens desmarcados permanecem intocados. O resultado da UI diferencia sucesso completo de operação parcial/falha.
- `OOShutUpManager` normaliza tipos de Registro (`DWORD`, `QWORD`, `BINARY`, `MULTI_SZ` e string) e verifica readback; serviços guardam tipo de inicialização e estado running/stopped antes de aplicar e tentam restaurar ambos.
- O helper de pausa do Windows Update guarda snapshots de UX e Policies e preserva valores modificados externamente; restauração não deve tratar uma chave parcialmente gravada como baseline completo.

### Fontes de notificações e semântica

| Fonte | Canal | Histórico | Controle |
|---|---|---|---|
| RAM/CPU/não responsivo | Balloon do Tray/Windows | Sim | Geral + toggle por categoria; cooldown individual e global. |
| Crescimento anormal de memória | Balloon do Tray/Windows | Sim | Detector observacional; cooldown local da amostra e espaçamento global compartilhado. |
| Análise comportamental | Log | Não é um segundo toast | `EnableBehaviorAnalysis` no serviço; não confundir com alerta inteligente. |
| Toasts comuns | Toast visual WPF | Sim | `ShowNotifications` em `settings.json`; erros e progresso essencial continuam visíveis. |
| Progresso de tarefas | Toast de progresso e `BackgroundTaskTracker` | Resultado final conforme fluxo | Não descartar toast de progresso ativo ao abrir espaço; `MakeRoomForToast` pode exceder temporariamente o limite se todos os visíveis forem progresso. |
| Notificações operacionais | Toast/diálogo do módulo | Depende do fluxo | Falhas, confirmações e operações que exigem atenção não são silenciadas pelo toggle comum. |
| Histórico | `NotificationHistoryManager` | Até 50 itens em memória | Volátil; não há persistência após reiniciar nesta rodada. |

### Correções, riscos e itens preservados

- Corrigida a exceção de cooldown que permitia CPU ignorar o intervalo de cinco minutos. O latch não é armado enquanto o slot global está ocupado.
- Corrigida a colisão de múltiplos processos com mesmo nome e a permanência de alertas após exit; PID reciclado recebe chave de instância distinta.
- Mantida a amostragem de CPU sustentada para filtrar picos rápidos; o limitador global foi elevado de 15 para 60 segundos para evitar rajadas entre processos distintos.
- Corrigida a restauração de prioridade/memory priority para não apagar baseline após falha transitória e não sobrescrever mudanças externas.
- Corrigidos falsos sucessos de operação de serviços e validação de política do Defender. A confirmação de segurança máxima exige o retorno bem-sucedido do helper de política do Defender, firewall, VBS e demais verificações; isso confirma políticas, não garante que o serviço Defender esteja ativo se outro antivírus assumir o modo passivo.
- Corrigida validação de formatação USB por letra/partição e revalidação do disco físico imediatamente antes de DiskPart. A UI Rufus ainda seleciona uma partição por disco; isso é uma limitação de apresentação, não da API de formatação.
- Preservados modos Direto, Cérebro e Adaptativo do RAM Limiter, a proteção contra picos, os controles legados necessários à compatibilidade e o cálculo atual do ISLC. `IslcAutoTune`, `RAMMonitorEnabled`, `ProBalance`, `CloseToTray` e `MinimizeToTray` continuam tratados conforme a fonte de verdade descrita anteriormente, não expostos como controles sem efeito.

### Validação efetiva desta consolidação

- `dotnet build KitLugia.sln -c Release --no-restore`: sucesso, 0 avisos e 0 erros após concluir a migração por identidade de processo e as correções de ciclo de vida. Builds intermediários falharam durante edição concorrente do mesmo arquivo/obj; foram repetidos sequencialmente após estabilizar os arquivos.
- `cargo test --manifest-path rust_native\Cargo.toml --lib`: 23 passaram, 0 falharam, 5 ignorados por exigirem volume bruto/admin ou diagnóstico real do C:.
- `dotnet build tests\RustParity\RustParity.csproj -c Release --no-restore`: sucesso, 0 avisos e 0 erros; `dotnet run --project tests\RustParity\RustParity.csproj -c Release --no-build`: sucesso, gravou `parity_new.txt`.
- `dotnet run --project tests\RamLimiterBench -c Release --no-restore`: sucesso. Harness estático reportou OK em verificações de modos, cooldown, identidade, restauração, Adaptativo e ProBalance; explicitamente não executa trim, `SetProcessInformation` nem purge real.
- `dotnet run --project tests\TrayIslcLab -c Release --no-restore -- --logic-only`: 9 OK / 0 falhas; validou guardas de foco e ownership compartilhado do timer entre GameBoost/Tweaks, com backup e restauração do estado de Registro/arquivos. Não executou purge real da Standby List.
- `UiShotHarness` capturou `SettingsPage`, `AdvancedRamCleanSettingsPage` e `TraySettingsPage`: 3 capturas, 0 falhas. A captura da central confirmou visualmente os grupos e toggles principais. Não foi feita interação física em cada toggle nem teste end-to-end com processos provocando alertas.
- `git diff --check`: sem erros de whitespace; permanecem apenas avisos de normalização LF/CRLF em arquivos modificados.
- Não foram executados reset, clean, checkout destrutivo, commit ou publicação.

### Pendências que dependem de runtime/Windows

1. Testar com KitLugia aberto, na sessão normal do usuário, persistência individual dos toggles RAM/CPU/não responsivo e o estado preservado quando o geral é desligado/religado.
2. Validar em runtime alertas com dois PIDs do mesmo executável, PID reciclado, CPU sustentada por três amostras, categoria em cooldown e segundo processo aguardando o espaçamento global. O harness atual cobre fonte/estrutura, não emite balões reais.
3. Validar inicialização e encerramento reais dos timers Tray/ISLC/RAM Limiter e callbacks do Explorer, incluindo encerramento durante operação de background.
4. Validar restauração de serviço e políticas em Windows elevado, com snapshots preexistentes e mudanças externas simuladas. Não executar esses testes sobre serviços críticos ou preferências reais sem ponto de restauração e janela de manutenção.
5. A UI Rufus ainda não permite selecionar uma segunda partição com letra no mesmo disco; a API `FormatDrive` aceita a letra e valida o disco, mas a lista de escolha permanece por disco.
6. O histórico de notificações permanece em memória e se perde ao fechar o Kit. Persistência durável do histórico não foi introduzida para não mudar comportamento/privacidade sem requisito explícito.
7. Não foi feita auditoria semântica exaustiva de cada um dos Tweaks de Registro e serviços em todas as versões do Windows; os módulos especializados e seus mecanismos de rollback permanecem necessários.

## Atualização 24/12/2026

- O padrão "todas as categorias começam habilitadas" foi **substituído por opt-in**
  (`EnableSmartAlerts`, `EnableRamAlerts`, `EnableCpuAlerts`, `EnableUnresponsiveAlerts`
  e `EnableBehaviorAnalysis` nascem `false`, com migração única `SmartAlertsOptInMigrated`).
- A página de Configurações foi reorganizada (ícones de informação só nas linhas, grupo
  de alertas conectado ao master, limiares dentro do grupo e visíveis só quando ativos).
- Detalhes do estado final em `docs/SETTINGS_PAGE_UX_2026-12-24.md`.
