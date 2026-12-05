# Auditoria de memória — Mem Reduct e subsistemas do KitLugia

**Data:** 04/12/2026  
**Status:** auditoria documental; nenhum código funcional do KitLugia foi alterado e nenhuma operação de limpeza/trim foi executada nesta análise.

## 1. Escopo e limites

Foram inspecionados o repositório de referência `Downloads/MemReduct-Reference` e os principais componentes de memória do KitLugia: `MemoryOptimizer`, `TrayIconService`, `AggressiveMemoryCleaner`, `MemoryDiagnostics`, `MemoryLeakProfiler`, páginas de configuração, métricas do Dashboard/Task Manager e documentação/harnesses existentes.

O working tree já continha numerosas alterações do usuário antes desta tarefa. Elas foram preservadas. Este relatório é um arquivo novo; não foi feito checkout, reset, limpeza nem substituição de arquivos existentes.

O documento `RAM_LIMITER_REBUILD_PENDING_2026-12-04.md` continua sendo a autoridade de escopo: reconstrução pendente, investigação e planejamento apenas; não executar APIs destrutivas nem modificar o motor enquanto a AppsPage estiver em estabilização.

## 2. Mem Reduct — fluxo e implementação

Repositório de referência: `Downloads/MemReduct-Reference` (projeto GPL-3.0). O código foi estudado como referência técnica; nenhuma implementação foi copiada para o KitLugia. Incorporar código GPL exige uma decisão explícita sobre compatibilidade/licenciamento.

### 2.1 Fluxo automático

- `src/main.h`: `TIMER = 1000`, limiar automático padrão de 90%, intervalo padrão de 30 minutos para a opção de intervalo e cooldown mínimo de 30 segundos para limpezas automáticas por uso.
- `src/main.c::_app_timercallback`: atualiza métricas e decide se o percentual de RAM usado excedeu o limite e se o cooldown permite nova limpeza.
- `src/main.c::_app_memoryclean`: aplica a máscara de operações solicitadas, mede a memória global antes/depois, registra erros individuais e atualiza o histórico de limpeza.
- O timer de 1 s é de monitoramento; não significa que a limpeza ocorra a cada segundo.

### 2.2 Operações disponíveis

| Operação | API/ação | Escopo e observação |
|---|---|---|
| Working sets | `MemoryEmptyWorkingSets` | Global: solicita esvaziar working sets de processos do sistema. |
| System file cache | `SystemFileCacheInformationEx` | Global: atua no cache de arquivos. |
| Standby baixa prioridade | `MemoryPurgeLowPriorityStandbyList` | Global: descarta páginas de baixa prioridade. |
| Standby inteira | `MemoryPurgeStandbyList` | Global: descarta a lista standby. |
| Modified list | `MemoryFlushModifiedList` | Global: solicita flush das páginas modificadas; pode provocar I/O. |
| Modified file cache | flush de volumes | Percorre volumes montados e solicita flush. |
| Registry cache | `SystemRegistryReconciliationInformation` | Global: solicita reconciliação do cache do Registro. |
| Combine memory lists | `SystemCombinePhysicalMemoryInformation` | Solicita combinar páginas físicas idênticas; não equivale a liberar RAM de um processo. |

`REDUCT_MASK_DEFAULT` exclui `REDUCT_STANDBYLIST` e `REDUCT_MODIFIEDLIST`. `REDUCT_MASK_FREEZES` identifica justamente essas duas operações. Na limpeza automática, o código retira essas flags quando `IsAllowStandbyListCleanup` não está habilitado. A política automática é, portanto, mais conservadora que a limpeza manual.

### 2.3 Limitações e detalhes encontrados

1. A medição antes/depois é de memória física global. A diferença pode ser afetada por atividade concorrente do Windows e de outros processos; não atribui bytes liberados a cada operação.
2. As operações são tentadas individualmente e o fluxo prossegue após falhas. O status de cada chamada é registrado, mas a diferença global não identifica qual operação teve efeito.
3. `StatisticLastReduct` é atualizado no caminho de limpeza, inclusive quando as chamadas individuais falham; assim, o cooldown pode ser reiniciado sem redução efetiva.
4. O flush de volumes agrega tentativas, mas seu resultado não constitui uma medição isolada de memória recuperada.
5. A limpeza é acionada a partir do callback de timer/UI nessa implementação; operações lentas podem ocupar o fluxo de mensagens.
6. `MemoryEmptyWorkingSets` é global e não deve ser usado como substituto de uma intervenção direcionada ao Opera/Discord.

## 3. KitLugia — mapa dos componentes de memória

O projeto já tem subsistemas distintos. Eles não devem ser fundidos em um único “limpador de RAM”.

| Componente | Arquivo principal | Responsabilidade real |
|---|---|---|
| RAM Limiter por aplicativo | `KitLugia.GUI/Services/TrayIconService.cs` | Mede e intervém em processos selecionados pelo nome. |
| Standby Cleaner / ISLC-like | `TrayIconService.cs` + `KitLugia.Core/MemoryOptimizer.cs` | Monitora pressão global e pode purgar a standby list global. |
| Limpador avançado manual | `MemoryOptimizer.cs` + `AdvancedRamCleanSettingsPage` | Executa operações globais selecionadas pelo usuário. |
| Cleaner do próprio Kit | `KitLugia.GUI/Services/AggressiveMemoryCleaner.cs` | Atua no heap gerenciado e em referências WPF do próprio processo. |
| Trim pós-navegação | `KitLugia.GUI/MainWindow.xaml.cs`, `MemoryHelper.cs`, `UiPerformance.cs` | Tenta reduzir o working set do próprio Kit após navegação, condicionado por gate/delay. |
| Diagnóstico de memória | `MemoryDiagnostics.cs` | Acompanha working set do Kit, picos e navegações. |
| Profiler de leaks | `MemoryLeakProfiler.cs` | Diagnóstico aproximado de objetos WPF e referências. |
| Métricas do sistema | `DashboardManager.cs`, `SystemUtils.cs`, `NativeMetricsHelper.cs` | Leitura de RAM total/disponível/uso, sem limpeza. |
| Task Manager | `KitTaskManager.Performance.cs` e `NativeMetricsHelper.cs` | Exibe working set, commit, pico, page faults e métricas do sistema. |

## 4. RAM Limiter — comportamento atual observado no código

### 4.1 Monitoramento e seleção

- A configuração é armazenada por nome de processo em `_processRamLimits` e persistida em JSON/registro.
- `RamLimiterIntervalMs` controla o timer; o setter e os caminhos de carregamento precisam ser considerados em conjunto, pois o histórico registra alterações de intervalo mínimo em diferentes sessões.
- `StartRamLimiterTimer` usa `DispatcherTimer`; `QueueRamLimiterCycle` agenda o ciclo fora da UI e impede sobreposição por meio de estado de execução.
- A descoberta usa `Process.GetProcessesByName`, soma `WorkingSet64` das instâncias e coleta também dados como commit/private bytes, pico e contagem acumulada de page faults.
- A UI apresenta “Atual” como soma de working set e, no governador, mostra commit separadamente. Esse é um ponto positivo, mas o rótulo “limite de RAM” ainda pode ser interpretado como limite rígido de memória privada, o que a API não garante.

### 4.2 Modo DIRETO

- O padrão de criação de `ProcessRamLimit` define `DirectMode = true`.
- Se o total de working set excede o limite e o processo monitorado não está em foreground, o caminho DIRETO chama `EmptyWorkingSet` para cada instância encontrada.
- O cooldown direto é `max(2000 ms, intervalo do timer)`; ele não passa pelas proteções completas do governador.
- A prioridade de memória VERY_LOW pode ser aplicada ao conjunto de processos. O estado `MemPriorityApplied` é agregado no objeto por nome, não é um registro completo por PID/tempo de criação.
- O código conta PIDs cujo `EmptyWorkingSet` retornou sucesso, mas não mede o working set de cada PID imediatamente antes/depois nesse caminho. Portanto, “N processos esvaziados” comprova retorno positivo da API, não quantidade efetiva de MB recuperada nem estabilidade após recrescimento.
- Se o processo tem múltiplas instâncias, renderizadores, auxiliares e processos recém-criados podem receber a mesma ação, sem classificar criticidade individual.

### 4.3 Governador

O modo governador contém mais proteções:

- calcula CPU por PID usando delta de `TotalProcessorTime`;
- calcula taxa de page faults usando diferença entre contadores acumulados;
- usa atividade/idle e memória livre global para decidir se esvazia working set;
- mantém thresholds de CPU/faults, baseline, storm/backoff e cooldown progressivo;
- aplica `MEMORY_PRIORITY_VERY_LOW` quando excede e restaura NORMAL quando normaliza;
- calcula piso/teto distribuídos entre instâncias com base no working set observado;
- tenta liberar o teto aplicado com `SetProcessWorkingSetSizeEx(-1,-1,0)` quando o consumo volta ao normal.

O código também documenta medições anteriores mostrando que `SetProcessWorkingSetSizeEx` é uma preferência/solicitação do gerenciador de working set, não um limite rígido previsível. Pode não reduzir nada ou produzir redução muito abaixo do piso pretendido. A prioridade de memória é uma dica ao Windows, não um limitador de commit.

### 4.4 Riscos e pontos para a reconstrução

1. Estado e contadores são agregados por nome de processo; prioridade e teto são efeitos aplicados a processos/PIDs individuais. Se processos morrem/renascem, o estado agregado pode ficar dessincronizado do conjunto real.
2. O modo DIRETO não tem a mesma análise de storm/backoff que o governador, embora ambos usem o mesmo limite nominal.
3. O modo DIRETO não mede bytes recuperados por PID; precisa separar “API aceitou” de “working set caiu” e de “queda persistiu”.
4. O limite é comparado com working set somado, mas commit/private bytes é outra grandeza. Não prometer teto de memória privada/commit.
5. A política de foreground precisa ser confirmada no caminho completo de enumeração; a interface indica pausa em foco, e o ciclo deve manter isso como invariante em ambos os modos.
6. Limites pequenos podem ser estruturalmente inalcançáveis para apps multiprocessos. A UI deve mostrar quando o piso calculado supera o teto configurado.
7. A persistência serializa `ProcessRamLimit` e inclui propriedades de estado transitório (faults, baselines, contadores, timestamps, flags). É preferível separar configuração durável de telemetria efêmera, preservando compatibilidade com os JSON existentes.
8. A restauração de prioridade e de teto precisa cobrir remoção/desativação do limite, processo encerrado, exceções, encerramento do Tray e renascimento de PID.
9. O ciclo percorre `_processRamLimits.Values` enquanto a UI pode adicionar/remover/editar limites. A estrutura é concorrente, mas cada `ProcessRamLimit` contém propriedades mutáveis; é necessário confirmar sincronização entre edição da UI, serialização e ciclo de background.
10. Quando não encontra processos, o código zera alguns campos de sessão, mas não há reconciliação explícita de todos os efeitos externos de cada PID que desapareceu. Isso reforça a necessidade de inventário transitório por PID/start-time e reconciliação de órfãos.

## 5. Standby Cleaner e MemoryOptimizer

### 5.1 Medição

`MemoryOptimizer.TryGetStandbyListSizeMB` consulta `NtQuerySystemInformation(SystemMemoryListInformation = 80)` e soma os oito buckets `PageCountByPriority0..7`. `TryGetFreePagesMB` soma `ZeroPageCount + FreePageCount`. Ambos diferenciam falha da API de uma leitura válida igual a zero.

`GetStandbyListSizeMB` mantém fallback para `GetPerformanceInfo().SystemCache`, mas esse fallback é aproximado: inclui Standby + System Working Set. A documentação de auditoria `ISLC_VS_KITLUGIA_COMPARISON.md` registra erro absoluto de aproximadamente 175–340 MB nas medições feitas, chegando a 70% quando a standby estava baixa. Não usar o fallback como se fosse a medida exata da standby.

### 5.2 Purge e privilégios

`TryPurgeStandbyList(out ntStatus)` habilita `SeProfileSingleProcessPrivilege`, verifica `ERROR_NOT_ALL_ASSIGNED`, executa `NtSetSystemInformation` e devolve sucesso/NTSTATUS. O `PrivilegeLease` preserva e restaura o estado anterior do privilégio. Isso corrige o comportamento antigo que descartava erros silenciosamente.

### 5.3 Decisão automática

`TrayIconService.CheckAndCleanStandby` combina limiar de tamanho da standby com limiar de páginas livres/pressão de RAM e condições de segurança. A página de configurações mostra ambos os números e o motivo de não limpar. O serviço possui `_isPurgingStandby`/`IsPurgeStandbyInFlight` para expor operação em andamento; a documentação histórica registra que a ausência de guarda de concorrência foi um problema e que harnesses foram ajustados para aguardar a transição real do flag.

O ponto conceitual permanece: Standby é cache reutilizável, não memória “perdida”. Um valor alto isoladamente não justifica purgar. A lista pode se repovoar logo após a limpeza, então o delta instantâneo não é um ganho permanente.

**Detalhe adicional:** `CheckAndCleanStandby` atualiza `IslcLastCleanTime` depois de executar a tentativa, antes de decidir se o NTSTATUS foi sucesso ou se houve queda mensurável da standby. Assim, uma tentativa recusada/sem efeito também pode consumir o intervalo mínimo. É uma política defensiva possível, mas o nome `LastCleanTime` não descreve exatamente o evento; idealmente separar `LastAttemptTime` de `LastSuccessfulPurgeTime`.

### 5.4 Limpador manual avançado

`MemoryOptimizer.Optimize(mode, settings)` expõe `Leve`, `Normal`, `Alta` e `Bruta`, e usa `AdvancedRamClean` no Registro para persistir escolhas. As configurações padrão deixam Standby inteira e Modified list desligadas; `Alta` pode purgar standby inteira se marcada, senão usa prioridade 0. O método recolhe sucessos e falhas por operação e informa NTSTATUS, em vez de assumir sucesso global.

Observação importante: `Optimize` com `WorkingSet = true` chama `MemoryEmptyWorkingSets`, que é global. Não confundir essa opção com `TrimProcessWorkingSet(pid)`, que é por PID.

## 6. Memory Cleaner do próprio Kit

`AggressiveMemoryCleaner` monitora `GC.GetTotalMemory(false)` (heap gerenciado), não o working set total do processo nem RAM global. Tem timer, limite padrão 150 MB, intervalo mínimo de 30 s, trava contra execução simultânea, backoff depois de três tentativas sem efeito e limite de backoff de 15 min.

O fluxo chama `CleanupOrphanedBindings`, que percorre páginas na árvore visual e zera `DataContext` de páginas consideradas inativas, depois executa `ForceLightGC` em `Task.Run`, temporariamente define `GCLatencyMode.SustainedLowLatency` e tenta uma coleta Gen 1 otimizada.

Esse serviço **está ativo em produção**: `MainWindow` chama `StartIntelligentMonitoring(30, TrayIconService.GetKitMemoryLimitStatic())` durante a inicialização e o interrompe no fechamento. O botão de limpeza manual também chama `PerformAggressiveCleanup`.

Riscos a manter em vista:

- `page.IsVisible == false` não é, isoladamente, prova de que o `DataContext` é órfão. Zerar contexto pode quebrar páginas preservadas/reutilizadas se o ciclo de navegação não garantir que a página foi descartada.
- O método público `PerformIntelligentCleanup()` chama o core diretamente; a guarda de intervalo está no core, mas o controle de `_cleanupInFlight` e os retornos antecipados merecem testes de concorrência e de janela reservada pelo timer.
- `TotalMemoryFreed` mede diferença de heap gerenciado (`GC.GetTotalMemory`), não bytes devolvidos ao sistema operacional.
- O relatório detalhado mede GC heap, working set e private memory separadamente — boa distinção que deve ser preservada.

## 7. Limpeza pós-navegação do próprio Kit

`RAM_IDLE_INVESTIGATION_18-11.md` registra que `UiPerformance.PostNavTrimThresholdMb` foi mantido em 140 MB por decisão do usuário. `MainWindow.CleanupAndNavigate` executa GC e `MemoryHelper.TrimWorkingSet`/`EmptyWorkingSet` do próprio processo KitLugia após atraso/gate. Não é RAM Limiter de terceiros nem Standby Cleaner.

As medições documentadas indicam Private Bytes estáveis em idle (~103–105 MB) enquanto Working Set varia com carregamento das páginas; o “66 MB” histórico era working set depois de trim, não commit/private bytes. A investigação encontrou que o aumento ao navegar era carga transitória de páginas, não vazamento demonstrado.

Não reduzir o gate de 140 MB nem adicionar trim periódico em idle sem novo pedido e medição: o documento registra a decisão explícita de manter 140 MB para evitar repaginação/stutter em SSD lento.

## 8. Diagnóstico e telemetria do próprio processo

### MemoryDiagnostics

`MemoryDiagnostics` usa `DispatcherTimer` e `Process.GetCurrentProcess().WorkingSet64`; registra picos, navegações e crescimento de working set. `TrackNavigation` dispara GC otimizado em background após um segundo e compara working set antes/depois. Isso não mede exclusivamente objetos gerenciados nem prova vazamento: o working set pode subir mesmo com heap/private bytes estáveis.

`ForceGarbageCollection` força duas coletas agressivas e mede working set antes/depois. É uma ferramenta diagnóstica/operacional intrusiva; não deve ser chamada automaticamente em ciclos frequentes.

`MemoryDiagnostics` aparece no relatório diagnóstico do Task Manager (`KitTaskManager.Diagnostic`), mas a busca de call sites não encontrou inicialização regular de `StartMonitoring` nem chamadas de `TrackNavigation`. Assim, a classe parece ser usada como fonte de relatório, não como monitor contínuo atualmente ativo.

### MemoryLeakProfiler

`MemoryLeakProfiler` executa GC agressivo no timer e tenta identificar páginas WPF por WeakReference, eventos, bindings e campos timer. Entretanto, `GetAliveInstances` só conhece objetos previamente registrados em `_trackedObjects`; não enumera o heap real. A própria implementação reconhece que a enumeração é aproximada. A regra `instances.Count > 2` é heurística, não prova de leak. `GetTypes()` por assembly também pode falhar com tipos não carregáveis/reflection exceptions e precisa ser isolado se esse profiler voltar a ser usado.

A busca de referências no código não encontrou chamadas a `MemoryLeakProfiler.StartProfiling`, `TrackObject` ou `ForceAnalysis`; portanto, não há evidência de que esse profiler rode no fluxo normal. Deve ser tratado como ferramenta diagnóstica inativa até confirmação em runtime.

## 9. Métricas e outros consumidores de RAM

- `DashboardManager` e `SystemUtils.GetTotalSystemRamGB` usam `GlobalMemoryStatusEx` como caminho nativo prioritário; isso é leitura de RAM física, não intervenção.
- `NativeMetricsHelper` concentra métricas do Task Manager: uso físico, disponível, working set, commit/private bytes, pico e page faults. Cuidado para não comparar contadores com semânticas diferentes.
- `KitTaskManager` agrega processos e pode exibir Working Set e Commit; page faults são contadores acumulados, enquanto o RAM Limiter calcula taxa por diferença temporal.
- `ProcessPickerOverlay` lista processos usando `WorkingSet64` para ajudar na seleção; não executa limpeza.
- GameBoost/ProBalance também usa prioridade de memória em caminhos de thread/processo. Isso pode competir com o RAM Limiter se ambos aplicarem prioridades ao mesmo processo; a restauração de prioridade precisa considerar propriedade/autoridade de cada motor, e não simplesmente voltar para NORMAL sem saber se outro motor ainda requer LOW.
- `WinbootManager` usa RAM para decidir se cabe carregar `install.wim` em RAM disk; é lógica de capacidade de instalação/WinPE, não parte dos limpadores.

## 10. Achados transversais prioritários

1. **Há vários donos de estado de memória:** RAM Limiter, GameBoost/ProBalance, Standby Cleaner, Memory Cleaner e trim de navegação. É necessário definir quem aplica/restaura cada prioridade e cada teto para evitar conflito.
2. **“RAM” representa pelo menos quatro métricas diferentes:** Working Set (residente), Private Bytes/Commit (compromisso privado), heap gerenciado e memória física disponível/global. A UI e os logs precisam nomear a métrica, não usar “RAM liberada” genericamente.
3. **Estado por nome vs efeito por PID:** o RAM Limiter agrega várias instâncias por nome, mas APIs de working set/prioridade/teto agem por processo. Um registro transitório por PID + tempo de criação é mais fiel.
4. **Sucesso de API não é resultado sustentado:** medir antes/depois por PID e após uma janela de estabilização; separar bytes residentes removidos de memória privada liberada (que pode não mudar).
5. **Cooldown precisa ser comum à política de decisão, mas separado por alvo e ação:** modo DIRETO não pode ignorar storm/backoff; limpeza global não deve competir com limpeza por processo.
6. **Restauração é tão importante quanto aplicação:** remover limite, desabilitar, fechar o serviço ou encerrar/recriar processos não pode deixar prioridade/teto alterado sem dono.
7. **Os testes já existentes são uma vantagem:** `tests/AppsLoadSim`, `PagesBench`, `IdleTrimFloor`, `FfiBench`, `TrayIslcLab`, `IslcPageVis`, `LatencyMeterTest`, `gbprobe` e harnesses de RAM/working set documentados em `AGENTS.md` fornecem base para testes sem começar do zero.

## 11. Arquitetura recomendada (sem implementação nesta etapa)

Manter quatro serviços independentes:

1. **Process Working Set Controller (RAM Limiter):** inventário PID/start-time, medição por processo, política foreground/idle/faults/I/O, intervenção localizada e restauração.
2. **System Memory Pressure / Standby Controller:** leitura global, decisão por pressão real, purge global limitado e telemetria de NTSTATUS + before/after.
3. **Kit Managed Memory Manager:** diagnóstico e ações sobre heap/objetos WPF do Kit, sem tocar em processos externos.
4. **Navigation Resource Lifecycle:** cancelamento de tarefas, descarte de páginas e liberação de referências; sem GC agressivo ou limpeza global como substituto de lifecycle correto.

Uma camada de coordenação pode publicar pressão global e arbitrar conflitos, mas não deve misturar as APIs nem os objetivos. Exemplo: pressão global pode tornar o RAM Limiter mais conservador quanto a operações de I/O, enquanto o Standby Controller decide separadamente se existe motivo para purge.

## 12. Próximos passos de investigação

1. Reconstruir a cronologia Git do RAM Limiter, Standby Cleaner, GameBoost memory priority e post-navigation trim (commits e decisões documentadas).
2. Auditar o ciclo completo de desativação/remoção/encerramento para cada motor, incluindo restauração de prioridade e teto em PID que renasce.
3. Extrair a política do RAM Limiter para funções puras testáveis; cenários sintéticos multiprocesso, PID reciclado, foreground, processo novo, falha de OpenProcess, storm e pressão global.
4. Fazer modo observação/dry-run com amostras de Working Set, Private Bytes, page faults/s, CPU, I/O e tempo de resposta, sem chamadas de trim.
5. `AggressiveMemoryCleaner` já foi confirmado como ativo em produção; auditar com prioridade a segurança do `CleanupOrphanedBindings`. `MemoryLeakProfiler` não tem call sites de inicialização encontrados e deve permanecer classificado como ferramenta diagnóstica inativa até confirmação em runtime.
6. Só após revisão e autorização específica, implementar mudanças em pequenos passos com configuração atual preservada e testes de regressão.

## 13. Referências internas

- `docs/RAM_LIMITER_REBUILD_PENDING_2026-12-04.md`
- `docs/RAM_LIMITER_INTELLIGENT.md`
- `docs/ISLC_ANALYSIS.md`
- `docs/ISLC_BINARY_FORENSICS.md`
- `docs/ISLC_VS_KITLUGIA_COMPARISON.md`
- `docs/RAM_IDLE_INVESTIGATION_18-11.md`
- `docs/PAGES_RAM_OPTIMIZATION_PLAN.md`
- `AGENTS.md`, sessões de RAM Limiter/governador, ISLC e telemetria de memória.

## Estado final

**Relatório criado; auditoria documental dos principais subsistemas concluída.** O mapa e os principais caminhos de RAM foram identificados. Não foi feita validação runtime nesta etapa e nenhuma alteração funcional foi aplicada. A reconstrução do RAM Limiter continua pendente.
