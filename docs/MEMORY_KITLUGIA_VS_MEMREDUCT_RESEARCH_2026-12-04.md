# Comparação de memória — KitLugia vs. Mem Reduct e pesquisa técnica

**Data:** 04/12/2026  
**Status:** pesquisa e planejamento; nenhum motor de memória foi alterado e nenhuma limpeza/trim real foi executada.  
**Escopo:** comparar os subsistemas de memória do KitLugia com o Mem Reduct e confrontar ambos com documentação atual da Microsoft/.NET.

## 1. Conclusão executiva

O KitLugia e o Mem Reduct não são substitutos diretos:

- **KitLugia** tem controle por aplicativo (RAM Limiter), gerenciamento de memória global (Standby Cleaner e limpador avançado), gerenciamento do próprio heap/WPF e limpeza após navegação.
- **Mem Reduct 3.5.2** concentra-se em métricas e operações globais do gerenciador de memória do Windows: working sets, cache, standby, modified list, registry cache e combinação de páginas.

O KitLugia tem maior amplitude funcional. O Mem Reduct tem um fluxo global de limpeza mais centralizado, com máscara de operações e tratamento de erro por operação. Isso não torna suas operações automaticamente mais seguras ou mais eficazes: várias usam Native API não documentada e podem causar repaginação, I/O ou congelamentos.

**A recomendação não é adicionar mais opções de limpeza.** É transformar os motores existentes em controladores separados, coordenados por pressão real, com identidade de processo estável, telemetria antes/depois e política testável. A melhoria mais urgente fora do RAM Limiter é rever `AggressiveMemoryCleaner.CleanupOrphanedBindings`: hoje ele zera `DataContext` de qualquer `Page` encontrada que não esteja visível, o que não prova que a página foi descartada.

O documento `RAM_LIMITER_REBUILD_PENDING_2026-12-04.md` continua válido e prevalece: o RAM Limiter permanece em investigação/planejamento; não modificar o motor enquanto a AppsPage estiver em estabilização, salvo pedido explícito.

## 2. Matriz comparativa

| Área | KitLugia | Mem Reduct | Avaliação |
|---|---|---|---|
| Controle por aplicativo | Sim, por nome de processo; modo DIRETO e governador | Não é o foco; limpa globalmente | Vantagem funcional do Kit, mas precisa de identidade PID + criação e reconciliação de efeitos |
| Working sets | `EmptyWorkingSet` por PID no RAM Limiter; opção global no `MemoryOptimizer` | Limpeza global de working sets | Ambos solicitam remoção de páginas residentes; não reduzem necessariamente commit/private bytes |
| Memória standby | ISLC-like com pressão e limites; leitura nativa por buckets | Limpeza de standby baixa prioridade e/ou completa | Kit já tem política mais específica; manter standby como cache reutilizável, não como memória desperdiçada |
| Modified list | Operação avançada manual | Operação manual opcional; excluída do padrão | Alto cuidado: pode provocar escrita/I/O; não automatizar sem evidência de pressão e teste |
| Cache de arquivos | Operações globais no `MemoryOptimizer` | System file cache e modified file cache | Mem Reduct oferece cobertura explícita; não prova que limpar cache melhora desempenho |
| Registry cache / combine lists | Operações avançadas nativas disponíveis no Kit (conferir suporte/retorno em cada SO) | Incluídas no menu e máscara do Mem Reduct | São operações globais especializadas; não são “MB garantidos” nem substituem gestão de processos |
| Memória do próprio app | `AggressiveMemoryCleaner`, GC e recursos WPF | Não tem equivalente de gestão de heap WPF do Kit | Domínio exclusivo do Kit; lifecycle explícito é mais importante que forçar GC |
| Diagnóstico | Métricas do Task Manager, MemoryDiagnostics e profiler aproximado | Métricas e histórico de limpeza | Kit tem mais dados por processo; precisa medir efeito sustentado e distinguir métricas |
| Política automática | Vários motores e timers independentes | Um callback central com limiar/cooldown e máscara | Mem Reduct é mais simples de entender; Kit precisa de coordenação entre motores |
| Auditoria de sucesso | Alguns status/API; lacunas de medição antes/depois por PID | Status individual + delta de memória global | Ambos precisam separar sucesso da API, efeito observado e benefício sustentado |

## 3. O que o Mem Reduct faz melhor — e o que não devemos copiar

### Pontos aproveitáveis como referência

1. **Máscara explícita de operações:** cada ação pode ser habilitada/desabilitada independentemente. Isso facilita saber o que foi pedido e registrar falhas por operação.
2. **Política automática mais conservadora:** a máscara padrão exclui standby completa e modified list; essas ações têm aviso/controle separado.
3. **Cooldown e limiar separados:** o timer de 1 segundo monitora; não significa limpar a cada segundo. O cooldown automático por uso é de 30 segundos e o intervalo programado é configurável.
4. **Histórico/relato:** a rotina central registra as operações e mede o estado global antes/depois.
5. **Cobertura global:** inclui modified file cache, registry cache e combine memory lists, além das operações mais conhecidas.

### Limitações do Mem Reduct

- A versão publicada mais recente encontrada é **v3.5.2 (01/04/2025)**. A release lista inclusão de limpeza do modified file cache e correção da exibição do pagefile. O repositório continua acessível, mas não encontrei release posterior publicada na página oficial consultada.
- O próprio README descreve o uso de recursos internos não documentados do Windows para algumas operações. Essas chamadas podem mudar de comportamento entre versões e builds do Windows.
- A diferença de memória global antes/depois não isola a contribuição de cada operação; outros processos e o próprio Windows continuam alocando/liberando memória.
- O histórico `LastReduct` pode ser atualizado mesmo quando uma ou mais operações falham. Cooldown não deve ser confundido com sucesso efetivo.
- A rotina de limpeza é chamada no caminho do callback da aplicação. No Kit, operações potencialmente lentas devem ficar fora da thread de UI e ter cancelamento/timeout quando aplicável.
- `MemoryEmptyWorkingSets` é global. Não usar como substituto do controle individual do Opera, Discord ou outros aplicativos.
- A licença do repositório é GPL-3.0. A referência deve continuar sendo estudo conceitual; copiar/portar código exige avaliação explícita de compatibilidade e obrigações da licença.

## 4. Pesquisa atual: APIs e práticas que valem considerar

### 4.1 Métricas por processo: usar o conjunto certo de números

`GetProcessMemoryInfo` com `PROCESS_MEMORY_COUNTERS_EX` fornece Working Set, pico, page faults e `PrivateUsage`/commit privado. A documentação distingue claramente Working Set (páginas residentes) de commit privado. A medição do RAM Limiter deve registrar ambos antes e depois, sem chamar um de limite do outro.

**Melhoria proposta:** para cada PID, guardar snapshot com `PID`, tempo de criação, nome, Working Set, Private Bytes/Commit, page faults acumulados e timestamp. Calcular delta de page faults por segundo entre amostras; não usar o contador acumulado isoladamente como taxa. Revalidar identidade antes de aplicar ou restaurar qualquer configuração para não atingir um PID reutilizado.

Fonte: [Process Memory Usage Information](https://learn.microsoft.com/en-us/windows/win32/psapi/process-memory-usage-information), [PROCESS_MEMORY_COUNTERS_EX](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex).

### 4.2 `EmptyWorkingSet` não é um limitador de memória

A documentação diz que `EmptyWorkingSet` remove o máximo possível de páginas do working set. A operação é descrita como útil principalmente para teste e ajuste. Páginas podem voltar quando o processo acessá-las; falhas suaves podem ser resolvidas sem disco, mas hard faults podem exigir leitura do armazenamento.

**Melhoria proposta:** substituir mensagens como “limite atingido/liberado” por estados objetivos:

- `API aceitou`: chamada retornou sucesso;
- `redução observada`: Working Set caiu após a ação;
- `redução sustentada`: queda ainda existe após uma janela de observação;
- `custo`: aumento de page faults, I/O e/ou latência associado à ação.

Não declarar economia real com base apenas no retorno positivo da API ou em uma queda instantânea.

Fonte: [EmptyWorkingSet](https://learn.microsoft.com/pt-br/windows/win32/api/psapi/nf-psapi-emptyworkingset), [Working Set](https://learn.microsoft.com/pt-br/windows/win32/memory/working-set).

### 4.3 `SetProcessWorkingSetSizeEx` é política de residência, não teto rígido

A função define mínimos/máximos desejados do working set; por padrão, o sistema não garante que a memória permaneça residente nem que o máximo seja sempre respeitado. Os flags de hard limit alteram esse comportamento e podem prejudicar outros processos e operações do sistema.

**Melhoria proposta:** manter a abordagem atual conservadora de não prometer um teto rígido. Não ativar `QUOTA_LIMITS_HARDWS_*` como atalho para “limitar RAM”; testar separadamente qualquer experimento, com rollback e medição de falhas/latência.

Fonte: [SetProcessWorkingSetSizeEx](https://learn.microsoft.com/pt-br/windows/win32/api/memoryapi/nf-memoryapi-setprocessworkingsetsizeex).

### 4.4 Prioridade de memória: dica ao Memory Manager

`MEMORY_PRIORITY_INFORMATION` e `SetProcessInformation(ProcessMemoryPriority)` são APIs documentadas. Prioridades menores fazem páginas serem candidatas a trim antes de páginas com prioridade maior; a documentação chama isso de *hint*, não de limite de alocação/commit. Há também prioridade por thread, que pode ser mais adequada para trabalho de background quando o próprio aplicativo controla esses threads.

**Melhoria proposta:** preservar a prioridade como mecanismo secundário e reversível, nunca como limitador principal. Registrar o valor original por PID/tempo de criação e restaurar somente se o valor atual ainda for o que o Kit aplicou, para não sobrescrever mudanças de outro gerenciador. Coordenar com GameBoost/ProBalance para evitar dois donos alterando a mesma propriedade.

Fonte: [MEMORY_PRIORITY_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/ns-processthreadsapi-memory_priority_information), [SetProcessInformation](https://learn.microsoft.com/pt-br/windows/win32/api/processthreadsapi/nf-processthreadsapi-setprocessinformation).

### 4.5 Pressão global: não usar Standby como sinônimo de memória ocupada

`GetPerformanceInfo` fornece `CommitTotal`, `CommitLimit`, `PhysicalAvailable`, `SystemCache` e pools do kernel. A documentação define `PhysicalAvailable` como soma das listas standby, free e zero; `SystemCache` é standby + system working set. Isso confirma que `SystemCache` não é uma leitura exata da standby list.

**Melhoria proposta:** a decisão do Standby Cleaner deve combinar `PhysicalAvailable`, pressão/commit global, tendência e atividade de I/O. A leitura nativa por buckets da standby continua sendo a métrica específica; `SystemCache` deve permanecer explicitamente marcado como fallback aproximado. Usar histerese e cooldown diferentes para tentativa e sucesso confirmado.

Fonte: [PERFORMANCE_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-performance_information), [MEMORYSTATUSEX](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/ns-sysinfoapi-memorystatusex).

### 4.6 Notificação de baixa memória para o próprio Kit

`CreateMemoryResourceNotification(LowMemoryResourceNotification)` cria um objeto sinalizado quando a memória física disponível está baixa. A documentação cita explicitamente que aplicativos podem usar isso para reduzir o próprio working set.

**Melhoria proposta:** estudar uma notificação/evento para o Kit reduzir recursos internos de forma cooperativa em pressão real, em vez de depender somente de um limite fixo de heap de 150 MB e timer de 30 segundos. Isso é um gatilho, não autorização para chamar `EmptyWorkingSet` global nem purgar Standby.

Fonte: [CreateMemoryResourceNotification](https://learn.microsoft.com/en-us/windows/win32/api/memoryapi/nf-memoryapi-creatememoryresourcenotification).

### 4.7 GC .NET: APIs melhores para decidir; não significa forçar coleta

No .NET 10 já existe `GC.GetGCMemoryInfo()`. `GCMemoryInfo` expõe, entre outros, `HeapSizeBytes`, `TotalCommittedBytes`, `MemoryLoadBytes`, `HighMemoryLoadThresholdBytes`, `FragmentedBytes`, `PauseTimePercentage` e duração das pausas. São métricas melhores para entender o heap e a pressão observada pelo GC do que `GC.GetTotalMemory(false)` sozinho.

`GCLatencyMode.SustainedLowLatency` reduz a intrusividade de certas coletas de primeiro plano, mas é uma política de latência, não um modo de liberar mais memória. Pode manter heap maior e aumentar fragmentação; não deve ser ativado como etapa de um “limpador”.

**Melhoria proposta:** usar `GC.GetGCMemoryInfo` para diagnóstico e decisão; manter GC natural como padrão; se uma coleta controlada for necessária, justificá-la por pressão e medir pausa/heap antes/depois. Evitar alterar `GCSettings.LatencyMode` globalmente durante uma tarefa em background sem um motivo de latência claramente delimitado.

Fonte: [GC.GetGCMemoryInfo (.NET 10)](https://learn.microsoft.com/en-us/dotnet/api/system.gc.getgcmemoryinfo?view=net-10.0), [GCMemoryInfo (.NET 10)](https://learn.microsoft.com/en-us/dotnet/api/system.gcmemoryinfo?view=net-10.0), [Latency Modes](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/latency).

### 4.8 Diagnóstico profissional: WPR/WPA e ETW

O Windows Performance Toolkit oferece Windows Performance Recorder (WPR) para capturar ETW e Windows Performance Analyzer (WPA) para analisar traces. Os perfis documentados incluem Heap usage, Pool usage e VAlloc usage. A Microsoft também documenta análise de *reference set*, que é mais informativa sobre impacto real do processo no sistema do que observar somente o Working Set instantâneo.

**Melhoria proposta:** usar WPR/WPA para validar cenários de navegação e crescimento do Kit antes de inventar heurísticas no `MemoryLeakProfiler`. Para suspeita de leak WPF/.NET, correlacionar alocações, heap, handles, eventos, timers e referência viva; não rotular `instances.Count > 2` como vazamento.

Fontes: [Windows Performance Toolkit](https://learn.microsoft.com/en-us/windows-hardware/test/wpt), [Recording for Resource-based Analysis](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-for-resource-based-analysis), [Reference sets](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/wpa-reference-set), [Recording for Heap Analysis](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-for-heap-analysis).

## 5. Achados concretos adicionais no código do KitLugia

### Prioridade crítica — `AggressiveMemoryCleaner.CleanupOrphanedBindings`

O código percorre as páginas da árvore visual e executa `page.DataContext = null` quando `!page.IsVisible`. `IsVisible == false` só descreve visibilidade naquele instante; não comprova que a página foi removida do ciclo de navegação, que não será reutilizada, ou que o contexto está órfão. Além disso, o método é executado pelo timer de monitoramento normal, não apenas por uma ferramenta de diagnóstico.

**Recomendação:** não zerar DataContext automaticamente por visibilidade. Primeiro mapear o lifecycle real da navegação e definir uma marca explícita de descarte/retention. A limpeza deve ocorrer no evento de descarte definitivo da página, com contrato próprio (`Dispose`/`OnNavigatedFrom` ou equivalente) e testes de retorno/reuso. Até isso ser validado, tratar o trecho como risco real de regressão funcional, não como leak confirmado.

### Alta — política de GC e medição do cleaner

- O limite padrão de 150 MB é aplicado a `GC.GetTotalMemory(false)`, isto é, heap gerenciado, não RAM total do Kit.
- `StartIntelligentMonitoring` recebe um limite vindo de `TrayIconService`; o nome/configuração deve deixar explícito que é heap gerenciado.
- O cleaner registra `TotalMemoryFreed` somente quando a diferença supera 1 MB. Essa diferença é delta de heap entre duas leituras, não prova de bytes devolvidos ao Windows.
- `ForceLightGC` muda `GCSettings.LatencyMode` para `SustainedLowLatency`, aguarda 50 ms, tenta Gen 1 e restaura o modo. A documentação do .NET explica que o modo reduz certas pausas, não que aumenta a recuperação; pode manter heap maior/fragmentado.
- `PerformIntelligentCleanup()` público e o timer compartilham o core; a reserva de `_cleanupInFlight`/intervalo precisa ser coberta por testes concorrentes, inclusive quando há retorno antecipado.

**Recomendação:** substituir o gatilho cego por observação baseada em `GCMemoryInfo` + pressão global; não forçar GC apenas porque o heap cruzou um número absoluto. Separar métricas `heap usado`, `heap comprometido`, `working set`, `private bytes`, `pausa de GC` e `memória física disponível`.

### Alta — coordenação entre motores

Há RAM Limiter, Standby Cleaner, `MemoryOptimizer`, GameBoost/ProBalance e trims pós-navegação com efeitos que podem se sobrepor. A prioridade de memória é um estado compartilhado do processo e a restauração por nome de processo é insuficiente para processos que morrem/renascem.

**Recomendação:** criar um registro central de efeitos aplicados (PID + creation time + propriedade + valor original + valor aplicado + dono + timestamp). Se GameBoost e RAM Limiter solicitarem valores incompatíveis, arbitrar por uma política única; não permitir que o último timer vença por acaso.

### Média — `MemoryDiagnostics` e `MemoryLeakProfiler`

- `MemoryDiagnostics.TrackNavigation` compara Working Set antes/depois de GC em background; o delta pode refletir paginação/atividade concorrente, não leak.
- `MemoryLeakProfiler.GetAliveInstances` só vê objetos registrados manualmente por `TrackObject`; não enumera o heap real. A regra de mais de duas instâncias é apenas heurística.
- `MemoryLeakProfiler` faz GC agressivo em seu timer e usa reflection (`GetTypes`) sem isolamento de `ReflectionTypeLoadException`; deve continuar inativo por padrão.

**Recomendação:** transformar essas classes em ferramentas de diagnóstico explícitas e opt-in; preferir ETW/WPR para investigações de leak. Corrigir a semântica dos alertas para “suspeita” e não “leak detectado”.

## 6. Arquitetura-alvo recomendada

Manter quatro domínios independentes e uma coordenação mínima:

1. **Process Working Set Controller** — RAM Limiter, por PID + creation time; política pura, dry-run, proteção foreground/atividade, page faults, cooldown/backoff e medição sustentada.
2. **System Memory Pressure Controller** — Standby Cleaner e ações globais; guiado por pressão real, disponibilidade física, commit e I/O; nunca pelo tamanho de standby isoladamente.
3. **Kit Managed Memory/Lifecycle Controller** — heap .NET, páginas WPF, timers, eventos, bindings e recursos próprios; lifecycle explícito e GC natural como padrão.
4. **Memory Telemetry** — snapshots unificados, sem executar limpeza; métricas com nomes/semânticas claras e exportação para CSV/ETW.

O coordenador não deve “limpar tudo”. Deve apenas evitar ações simultâneas conflitantes, aplicar cooldown/histerese e registrar quem possui cada efeito reversível.

## 7. Ordem de melhoria recomendada

| Ordem | Melhoria | Prioridade | Motivo / aceite |
|---:|---|---|---|
| 1 | Auditar lifecycle e remover a regra implícita `!IsVisible => DataContext = null` | Crítica | Nenhuma página reutilizável perde contexto; testes de navegar/voltar/reabrir |
| 2 | Telemetria de processo por PID + creation time | Alta | Diferenciar API aceita, queda de WS, commit e queda sustentada; lidar com PID reutilizado |
| 3 | Registro/restauração central de prioridades e limites | Alta | Nenhum processo fica com estado aplicado pelo Kit após remoção, saída ou renascimento |
| 4 | RAM Limiter dry-run e política pura testável | Alta | Cobrir foreground, browser multiprocessos, faults, storm, cooldown e exceções sem tocar processos reais |
| 5 | Pressão global e histerese para Standby Cleaner | Alta | Não purgar por tamanho; registrar tentativa, sucesso NTSTATUS e delta sustentado separadamente |
| 6 | `GCMemoryInfo` e gatilho de baixa memória no Kit | Média | Evitar GC por teto fixo isolado; acompanhar heap, pausas e pressão |
| 7 | ETW/WPR para diagnóstico do Kit | Média | Capturar cenário reproduzível e provar leak/fragmentação/IO antes de mexer no lifecycle |
| 8 | Rever operações globais avançadas do `MemoryOptimizer` | Média | Documentar API suportada vs Native API, privilégio, versão do Windows, risco e métrica de sucesso |
| 9 | Interface e textos | Média | Dizer “limite de Working Set”/“teto de heap gerenciado”, nunca “limite rígido de RAM” |

## 8. Plano de validação incremental

1. Preservar estado atual e manter o escopo pendente do RAM Limiter.
2. Escrever testes de política e inventário com processos simulados; sem `EmptyWorkingSet`, sem prioridade real e sem purge.
3. Instrumentar snapshots antes/depois por PID e snapshots globais de `GetPerformanceInfo`.
4. Medir efeito imediato e após 5–30 segundos, registrando page faults, I/O e tempo de resposta.
5. Testar navegador multiprocessos, foreground, processos que encerram/renascem, acesso negado e PID reutilizado.
6. Investigar lifecycle WPF com WPR/WPA em sequência fixa: abrir página, navegar, voltar, repetir, idle; comparar heap/WS/private bytes e referências vivas.
7. Só após aprovar critérios, implementar uma mudança isolada por vez, com rollback e harness próprio.

**Não executar durante a fase atual:** limpeza global, `EmptyWorkingSet` em processos reais, purge de Standby, alteração de prioridades, hard working-set limits ou coleta agressiva como teste automático.

## 9. Fontes consultadas

### Projeto Mem Reduct

- [Releases oficiais](https://github.com/henrypp/memreduct/releases) — v3.5.2, 01/04/2025.
- [CHANGELOG oficial](https://github.com/henrypp/memreduct/blob/master/CHANGELOG.md) — modified file cache e correção do pagefile em 3.5.2; registry cache/mitigations em 3.5.
- [README oficial](https://github.com/henrypp/memreduct) — Native API não documentada, Windows suportados e licença GPL-3.0.

### Microsoft Learn — Windows

- [Process Memory Usage Information](https://learn.microsoft.com/en-us/windows/win32/psapi/process-memory-usage-information)
- [PROCESS_MEMORY_COUNTERS_EX](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex)
- [EmptyWorkingSet](https://learn.microsoft.com/pt-br/windows/win32/api/psapi/nf-psapi-emptyworkingset)
- [Working Set](https://learn.microsoft.com/pt-br/windows/win32/memory/working-set)
- [SetProcessWorkingSetSizeEx](https://learn.microsoft.com/pt-br/windows/win32/api/memoryapi/nf-memoryapi-setprocessworkingsetsizeex)
- [MEMORY_PRIORITY_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/ns-processthreadsapi-memory_priority_information)
- [SetProcessInformation](https://learn.microsoft.com/pt-br/windows/win32/api/processthreadsapi/nf-processthreadsapi-setprocessinformation)
- [PERFORMANCE_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-performance_information)
- [MEMORYSTATUSEX](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/ns-sysinfoapi-memorystatusex)
- [CreateMemoryResourceNotification](https://learn.microsoft.com/en-us/windows/win32/api/memoryapi/nf-memoryapi-creatememoryresourcenotification)

### Microsoft Learn — .NET e diagnóstico

- [GC.GetGCMemoryInfo (.NET 10)](https://learn.microsoft.com/en-us/dotnet/api/system.gc.getgcmemoryinfo?view=net-10.0)
- [GCMemoryInfo (.NET 10)](https://learn.microsoft.com/en-us/dotnet/api/system.gcmemoryinfo?view=net-10.0)
- [Latency Modes](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/latency)
- [Windows Performance Toolkit](https://learn.microsoft.com/en-us/windows-hardware/test/wpt)
- [Recording for Resource-based Analysis](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-for-resource-based-analysis)
- [Reference sets](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/wpa-reference-set)
- [Recording for Heap Analysis](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-for-heap-analysis)

---

## 10. Estado desta pesquisa

- Comparação e pesquisa web concluídas em 04/12/2026.
- Nenhum código funcional foi modificado.
- Nenhuma operação de limpeza/trim/prioridade foi executada.
- Alterações preexistentes no working tree foram preservadas.
- Próxima ação técnica recomendada: auditar e testar o lifecycle de páginas WPF que alimenta `CleanupOrphanedBindings`, sem alterar o RAM Limiter nesta fase.
