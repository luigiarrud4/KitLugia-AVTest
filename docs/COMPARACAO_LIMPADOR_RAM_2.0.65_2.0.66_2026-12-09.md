# Comparação do limpador de RAM — KitLugia 2.0.65, 2.0.66 e atual

Data: 2026-12-09
Branch de trabalho: `aaa` (HEAD `0c11100`, Deploy v2.0.68)

## Referências históricas verificadas

- `2.0.65` → commit `867e3337d26e881e8bb974689588aa742b271e3b` (2026-11-13; mensagem do commit: `Deploy v2.0.66`).
- `v2.0.66` → commit `9ec508ec9684e497659715f033cb311b1903c0a9` (2026-11-18; `Deploy v2.0.66`).
- Atenção à nomenclatura: a tag `v2.0.65` aponta para `148ce602` (2026-11-07; mensagem `Deploy v2.0.64`). Para esta comparação, foi usada a referência literal `2.0.65`, não `v2.0.65`.

## Resultado principal

O `KitLugia.Core/MemoryOptimizer.cs` é byte-a-byte idêntico entre as referências `2.0.65` e `v2.0.66` (mesmo blob Git `4001af83...`). A lógica RAM de `TrayIconService.cs` também não tem alterações entre essas duas referências; o diff do arquivo contém mudanças de auto-start e registro de executável, não uma reconstrução do limpador.

Portanto, 2.0.65 e 2.0.66 representam essencialmente o mesmo limpador de RAM. Não existe uma diferença funcional entre elas que explique, por si só, a sensação de que o limpador atual ficou desorganizado.

## Como funcionava o limpador antigo

Arquivo: `KitLugia.Core/MemoryOptimizer.cs`.

`Optimize(mode)` executava uma sequência fixa por nível:

- **Leve:** `MemoryEmptyWorkingSets` (comando 2 da classe `SystemMemoryListInformation`).
- **Normal:** Leve + tentativa de reduzir o System File Cache (`SystemFileCacheInformation`, classe 21) + `MemoryFlushModifiedList` (comando 3).
- **Alta:** Normal + `MemoryPurgeStandbyList` (comando 4).
- **Bruta:** Alta + `MemoryPurgeLowPriorityStandbyList` (comando 5) + enumeração de todos os processos acessíveis e `SetProcessWorkingSetSize(-1, -1)`.

Era um fluxo curto e fácil de entender, mas tinha problemas importantes:

- Chamadas nativas e NTSTATUS eram ignorados em vários pontos; o método podia retornar sucesso mesmo quando operações individuais falhavam.
- A limpeza Bruta tentava reduzir o working set de todos os processos sem uma política por PID, identidade de processo ou proteção de estado original.
- A estrutura nativa de `SYSTEM_FILECACHE_INFORMATION` usava tipos/tamanhos fixos em vez de `SIZE_T` dependente da arquitetura.
- O estado dos privilégios era habilitado por chamadas independentes; o escopo anterior não era restaurado de forma consistente.
- O fallback antigo de trim por processo podia usar limites de working set inconsistentes quando `EmptyWorkingSet` falhava.

## Sistemas automáticos antigos no Tray

O antigo `TrayIconService.cs` também misturava responsabilidades que não eram o limpador global:

- `RunSafetyProfiler` executava uma limpeza Leve no início quando `AutoCleanEnabled` estava ligado, antes de esperar o limiar de RAM.
- `DetectAndTrimLeaks` alterava prioridade de memória, tetos de working set e, em algumas condições, chamava `EmptyWorkingSet` em processos grandes. Crescimento de working set não prova vazamento.
- `ApplyFireminOptimizations` fazia outro ciclo de trim em processos VIP, também alterando prioridade e limites.
- `CleanRamNow` chamava `MemoryOptimizer.Optimize(SelectedCleaningMode)` em background e apresentava o resultado na bandeja.
- O RAM Limiter era outro subsistema, com timer próprio e lógica por processo; não deve ser confundido com `MemoryOptimizer`.

## Diferenças do limpador atual em relação ao antigo

Arquivo: `KitLugia.Core/MemoryOptimizer.cs` na branch `aaa`.

A implementação atual substituiu a sequência fixa por operações configuráveis e verificáveis:

- `AdvancedCleaningSettings` controla Working Sets, System File Cache, Standby Priority 0, Standby List, Modified Page List e Combine Memory Lists.
- A estrutura de System File Cache usa `UIntPtr`/`SIZE_T` e alinhamento nativo dependente da arquitetura.
- A classe 130 (`SystemCombinePhysicalMemoryInformation`) foi adicionada para Combine Memory Lists.
- As operações são registradas individualmente como concluídas ou falhas; NTSTATUS deixa de ser descartado silenciosamente.
- A aquisição de privilégios usa leases/escopo que preservam e restauram o estado anterior.
- A leitura de memória passou a ter `TryGetMemoryStats`, com validação explícita do resultado.
- O trim por processo deixou de tentar o fallback de limites incompatíveis quando `EmptyWorkingSet` falha.

O código atual é tecnicamente mais defensivo, mas também tem mais opções e regras cruzadas. A complexidade da configuração não deve ser confundida com o RAM Limiter: são responsabilidades diferentes.

## Direção recomendada para reorganizar

Não restaurar integralmente o código antigo. Ele era mais simples, mas também reportava sucesso sem comprovar todas as operações e tinha a limpeza Bruta indiscriminada.

A melhor base é preservar os primitives e as correções de segurança atuais, mas voltar a uma arquitetura mais linear:

1. Um único `MemoryCleaner`/`MemoryOptimizer` responsável somente por limpeza global.
2. Um plano explícito por modo (Leve, Normal, Alta, Bruta), com lista visível de operações de cada nível.
3. Opções avançadas apenas como overrides desse plano, sem duplicar a lógica de execução.
4. Um resultado estruturado por operação: tentada, concluída, ignorada por configuração, falha e motivo/NTSTATUS.
5. RAM Limiter isolado em serviço próprio por processo/PID, sem compartilhar flags ou estado com a limpeza global.
6. Anti-Leak apenas como detector passivo de crescimento sustentado; não aplicar prioridades ou tetos como se crescimento fosse prova de vazamento.
7. Auto-clean somente quando a configuração estiver habilitada e o limiar/intervalo forem atendidos; nunca fazer uma limpeza oculta apenas para calibrar o profiler no boot.

## Escopo e segurança desta comparação

- Somente leitura dos objetos Git das tags e do HEAD; nenhuma troca de branch, checkout, reset ou alteração de código de produção.
- A branch `aaa` e as modificações locais existentes foram preservadas.
- Nenhuma limpeza real de RAM, purge de standby, flush de volume ou alteração de prioridade de processos foi executada.
- A comparação descreve o código-fonte histórico; não é uma validação runtime dessas versões antigas.

## Correção de regressão do gatilho automático — 2026-12-09

Após a comparação, foi corrigido o comportamento do auto-clean sem reintroduzir os primitives antigos inseguros:

- O padrão de instalação limpa voltou de 90% para 80%, igual ao comportamento histórico 2.0.66. Valores personalizados já salvos continuam preservados.
- O primeiro ciclo que detecta RAM no limite dispara a limpeza imediatamente, mesmo que ainda exista um cooldown de uma limpeza anterior.
- O intervalo avançado passa a limitar somente repetições enquanto a RAM permanece acima do limite; não atrasa a primeira reação ao cruzamento.
- Se outra limpeza estiver em andamento, o cruzamento não é perdido: o estado é liberado e o próximo ciclo tenta novamente.
- Ao desligar/ligar a auto-limpeza ou alterar o percentual, a detecção de cruzamento é reiniciada.
- O modo escolhido pelo usuário (SelectedCleaningMode) continua sendo respeitado. Nenhum modo seguro é imposto como obrigatório; a seleção do modo permanece opcional.
- O lock _memoryCleanBusy continua impedindo duas limpezas globais simultâneas.

Validação desta correção: build Debug e Release da solução sem avisos/erros; RamLimiterBench OK; RamUsageHarness ALL-PASS. Nenhuma limpeza de RAM foi disparada para testar o gatilho; o harness valida a medição e a fonte de forma segura.