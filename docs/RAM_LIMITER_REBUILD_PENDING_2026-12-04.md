# RAM Limiter — reconstrução planejada (PENDENTE)

Data do registro: 04/12/2026  
Status: **ESCOPO ALTERADO PELO USUÁRIO EM 04/12/2026 — implementação incremental autorizada; ver adendo ao final.**

## Contexto e objetivo

O RAM Limiter do KitLugia começou como uma solução inspirada no Firemin e no Mem Reduct, mas acumulou mecanismos e caminhos de execução que hoje precisam ser auditados. A meta não é adicionar mais heurísticas ao código atual: é recuperar um comportamento previsível, mensurável e conservador, preservando as partes que comprovadamente funcionam.

O código deve ser avaliado separadamente do fluxo da AppsPage. Não alterar o RAM Limiter enquanto o trabalho atual da AppsPage e seus testes estiverem em andamento.

## Referências e distinção de responsabilidades

- **Firemin** (`https://github.com/Sylfaen2/Firemin`): referência para controle de working set de processos selecionados, com monitoramento por aplicativo. `EmptyWorkingSet` reduz páginas residentes no working set; não impõe um teto rígido à memória privada/commit do processo.
- **Mem Reduct** (`https://github.com/henrypp/memreduct`): referência para métricas e limpeza de memória do sistema, incluindo working sets, cache e listas de páginas Standby. Não deve ser confundido com limite por processo.
- A documentação e o comportamento do Windows precisam ser consultados novamente durante a implementação. Nenhum mecanismo deve ser descrito como equivalente ao outro apenas por ambos tratarem de memória.

## Evidência observada no log de 03/12/2026

Na inicialização às 22:25:17, a configuração carregada registrou:

| Processo | Limite | Enabled |
|---|---:|---|
| Discord | 300 MB | Sim |
| Opera | 200 MB | Sim |
| Firefox | 500 MB | Sim |
| RobloxPlayerBeta | 1.000 MB | Não |

Em seguida, o modo `RAM Limiter DIRETO` informou:

- Discord: aproximadamente 1.074 MB, 9 processos esvaziados.
- Opera: aproximadamente 4.962 MB, 54 processos esvaziados.
- O cooldown observado no caminho direto é muito curto (2 segundos) e o timer geral verifica em intervalos de 500 ms.
- O caminho direto chama `EmptyWorkingSet` nos processos associados e aplica prioridade de memória muito baixa. Ele retorna antes de passar pelo governador avançado, portanto as proteções desse governador não protegem essa execução.
- Às 22:25:28 houve outra operação, separada, que devolveu 270 MB após navegação.
- Às 22:25:49 o Standby Cleaner registrou 12.110 MB para 0 MB. É limpeza global de Standby, não o mesmo mecanismo do RAM Limiter por aplicativo.

Esses eventos precisam continuar separados na telemetria e na arquitetura.

## Achados iniciais no código atual

1. O modo direto pode atingir todas as instâncias de um aplicativo multiprocessos (por exemplo, Opera), sem distinguir renderizadores ativos, processos auxiliares ou processos recém-criados.
2. O caminho direto não herda as proteções do governador avançado (atividade, page faults, tempestade e backoff).
3. `EmptyWorkingSet` não representa redução garantida de memória privada nem um teto real de consumo; páginas podem precisar ser lidas novamente, com possível custo de I/O e responsividade.
4. A prioridade de memória parece ser rastreada por estado agregado, embora processos filhos possam nascer e morrer individualmente. Revisar a aplicação/restauração por PID.
5. O JSON de limites persiste campos que parecem ser estado transitório de execução (ex.: `LastTrimTime`, `ConsecutiveTrimCount`, `MemPriorityApplied`, contadores e baselines). Separar configuração durável de telemetria/estado efêmero e validar migração compatível.
6. O resultado do corte precisa ser medido após a chamada; não basta contar retorno positivo de uma API como memória efetivamente liberada.
7. Limites muito baixos (Opera 200 MB, Discord 300 MB) podem causar ciclos repetidos de descarte e recuperação sem serem atingíveis de forma estável.

## Arquitetura proposta

### A. RAM Limiter por aplicativo (inspirado no Firemin)

- Responsabilidade única: monitorar aplicativos explicitamente configurados e decidir se uma intervenção localizada é justificável.
- Separar descoberta de processos, medição, política/decisão e execução nativa.
- Considerar árvore de processos, PID/tempo de criação, processo em primeiro plano, atividade recente, page faults, I/O e pressão global de memória.
- Implementar histerese, cooldown por PID, backoff progressivo e proteção contra tempestade.
- Não intervir em processos ativos/foreground ou em fases críticas de carga; processos recém-criados devem passar por período de estabilização.
- Medir working set e memória privada/commit separadamente. Explicar na UI o que o limite realmente controla.
- Restaurar prioridade de memória de forma confiável por PID e em todos os caminhos de saída/erro.
- Não prometer teto rígido de RAM se a técnica usada só descarta páginas do working set.

### B. Memory Cleaner do próprio KitLugia

- Responsabilidade exclusiva pelo heap gerenciado e recursos do próprio processo KitLugia.
- Não enumerar nem modificar working sets de outros aplicativos.
- Evitar GC forçado frequente; medir alocação, heap, LOH, pressão e latência antes de executar coleta.

### C. Standby Cleaner (inspirado no Mem Reduct/ISLC)

- Responsabilidade exclusiva pelas listas globais de memória do Windows.
- Medir memória livre/disponível, Standby, Modified e pressão global.
- Não limpar cache apenas porque existe uma quantidade grande de Standby: Standby é cache reutilizável.
- Exigir pressão real e critérios configuráveis, cooldown, histerese e telemetria antes/depois.
- Não competir com o RAM Limiter por aplicativo nem executar limpezas redundantes durante carga de disco.

### D. Navigation Memory Cleanup

- Responsabilidade exclusiva por recursos internos do KitLugia liberados ao trocar de página.
- Cancelável, assíncrono e sem chamar limpeza global de memória do Windows.

## Plano de implementação (ainda pendente)

1. Preservar snapshots do código atual, configuração e histórico do Git antes de editar.
2. Mapear commits e versões que introduziram modo direto, governador, prioridade de memória, Standby Cleaner e limpeza após navegação.
3. Escrever testes de unidade para política/decisão, sem chamar APIs destrutivas ou alterar processos reais.
4. Separar estado persistente de configuração do estado transitório por PID; projetar migração sem descartar os limites já configurados pelo usuário.
5. Reconstruir primeiro o motor por aplicativo com modo observação/dry-run e telemetria, sem intervenção real por padrão durante validação.
6. Adicionar cenários sintéticos de navegadores multiprocessos, processos que renascem, foreground, carga intensa, page faults, erros de acesso e processos que terminam durante a medição.
7. Validar com medições comparáveis: Working Set, Private Bytes/commit, page faults, I/O, tempo de resposta e falsos positivos.
8. Só então avaliar a reativação gradual de intervenções reais e ajustar a interface para descrever corretamente o que é limitado.
9. Auditar os três mecanismos adjacentes (Memory Cleaner, Standby Cleaner e Navigation Cleanup) separadamente, sem os fundir novamente.

## Critérios de aceitação futuros

- Nenhum corte em processo em primeiro plano ou em fase crítica sem uma política explícita e validada.
- Cooldown e backoff efetivos em todos os caminhos, inclusive modo direto (ou remoção do modo direto).
- Rastreamento/restauração de prioridade por PID e tempo de criação, sem deixar processos órfãos com prioridade alterada.
- Telemetria distingue Working Set, Private Bytes/commit e memória global; não chama working set de limite rígido de RAM.
- Nenhuma limpeza de Standby sem pressão real e sem registrar métricas antes/depois.
- Testes automatizados determinísticos, modo observação e validação de responsividade antes de habilitar intervenção por padrão.
- Configuração existente preservada e migrada de forma compatível.

## Não fazer nesta fase

- Não alterar limites do usuário nem desativar silenciosamente as entradas atuais.
- Não executar `EmptyWorkingSet`, alterar prioridades, limpar Standby ou encerrar processos durante testes de política.
- Não modificar o motor do RAM Limiter enquanto a AppsPage estiver sendo estabilizada, salvo pedido explícito para trocar o escopo.

## Estado

**PENDENTE.** Este documento registra hipóteses e plano de auditoria; não é uma declaração de que a reconstrução foi implementada ou validada.

## Adendo — implementação autorizada pelo usuário (04/12/2026)

O usuário autorizou corrigir os subsistemas de memória do KitLugia e preservar os dois modos existentes do RAM Limiter, adicionando um terceiro modo azul que use os mecanismos modernos pesquisados. A restrição anterior de não editar o RAM Limiter foi substituída por este pedido; alterações não relacionadas em AppsPage continuam fora do escopo.

### Implementado nesta rodada

- Novo modo **Adaptativo (azul)**: `AdaptiveMode` persistido junto às configurações existentes. Ciclo visual: Direto → Cérebro/Governador → Adaptativo → Direto. `DirectMode` antigo continua sendo lido para compatibilidade.
- Novo `AdaptiveProcessMemoryController`: usa `CreateMemoryResourceNotification`/`QueryMemoryResourceNotification`, mede Working Set/Private Bytes/page faults por PID, associa estado ao tempo de criação do processo, e só aplica prioridade `BELOW_NORMAL` quando o processo excede o alvo e o Windows sinaliza baixa memória. Não chama `EmptyWorkingSet` nem aplica hard working-set limit.
- Restauração condicional: guarda prioridade original e só a restaura se o valor atual ainda for o aplicado pelo Adaptativo. Processos com prioridade alterada por GameBoost/ProBalance são coordenados por notificação antes das alterações externas; processos em boost/configuração de prioridade própria não recebem a política adaptativa.
- Ao desativar/remover limite, trocar de modo ou encerrar o Tray, o Adaptativo tenta restaurar os estados que possui.
- `AggressiveMemoryCleaner`: removida a limpeza automática de `DataContext` baseada em `Page.IsVisible`; GC Gen 1 otimizado e não bloqueante só é solicitado quando heap ultrapassa o limite e o GC reporta pressão alta. Métricas e mensagens agora distinguem heap de RAM do processo.
- `MemoryDiagnostics`: navegação não força GC nem classifica crescimento isolado de Working Set como leak; a coleta explícita mede heap gerenciado.
- `MemoryLeakProfiler`: timer não força GC, análise ocorre fora da UI e resultados são descritos como suspeitas; `GetTypes` trata `ReflectionTypeLoadException`.
- `Standby Cleaner`: intervalo de tentativas separado do timestamp de sucesso mensurável; falhas não fingem uma limpeza bem-sucedida.
- `RamLimiterBench` tornou-se estático e seguro: não instancia `TrayIconService` nem chama operações de memória em processos reais.
- UI do RAM Limiter agora identifica o valor como alvo de Working Set agregado, não teto de Private Bytes/commit.

### Ainda precisa validação

- A build compila, mas o modo Adaptativo ainda precisa de validação runtime controlada em uma VM/processos de teste, especialmente o comportamento real do objeto de baixa memória e `GetProcessInformation(ProcessMemoryPriority)` nas versões de Windows suportadas.
- A prioridade é restaurada apenas se o valor atual coincidir com o aplicado. Mudanças externas que ocorram com o mesmo valor numérico exigem coordenação; por isso as rotinas Win32Api do GameBoost notificam o controlador antes de alterar prioridade.
- O modo Direto permanece agressivo por compatibilidade e pode provocar repaginação; o modo Cérebro mantém seu algoritmo atual. O modo novo é a opção conservadora baseada em pressão real.
- O limite configurado continua sendo um alvo de Working Set agregado, não um teto de commit/Private Bytes.
- O trim pós-navegação e o limiar `UiPerformance.PostNavTrimThresholdMb = 140 MB` foram preservados.

### Testes desta rodada

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore`: sucesso final, 0 avisos e 0 erros.
- `dotnet run --project tests\RamLimiterBench -c Release`: passou 11 verificações estáticas; o harness foi alterado para não executar trims reais.
- Não foi executado teste de pressão real, purge de Standby, alteração de prioridade em processos de usuário ou benchmark destrutivo nesta validação final.
