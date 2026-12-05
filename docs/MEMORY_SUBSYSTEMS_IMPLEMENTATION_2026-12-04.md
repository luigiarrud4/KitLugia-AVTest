# Implementação dos subsistemas de memória — 04/12/2026

## Resumo

Implementação incremental das correções priorizadas nas auditorias `MEMORY_SUBSYSTEMS_AUDIT_2026-12-04.md` e `MEMORY_KITLUGIA_VS_MEMREDUCT_RESEARCH_2026-12-04.md`.

**Importante:** build/testes estáticos não substituem validação de runtime em VM. Nenhuma limpeza global de Standby ou trim de processos foi executada como parte da validação final.

## RAM Limiter: três modos

O botão por processo agora percorre:

1. **⚡ Direto** — comportamento legado preservado.
2. **🧠 Cérebro/Governador** — comportamento legado preservado.
3. **🔵 Adaptativo** — novo modo azul.

O modo é persistido com `AdaptiveMode`; `DirectMode` continua compatível com JSON existente. O alvo mostrado é o Working Set agregado das instâncias, não Private Bytes/commit.

**Decisão posterior (04/12/2026):** o Modo Direto foi restaurado ao algoritmo original do KitLugia. A descrição histórica de seleção individual abaixo registra a experiência intermediária e não descreve mais o Direto vigente. Consulte `docs/RAM_LIMITER_MODOS_E_COMPORTAMENTO_2026-12-04.md` para o contrato atual dos três modos.

### Avaliação individual das instâncias — experiência intermediária (04/12/2026)

Durante uma etapa intermediária, foi testada seleção individual de PIDs. Após teste prático com Opera, essa estratégia foi retirada do Modo Direto. O seletor permanece apenas nos caminhos do Cérebro que já o utilizavam; não é o algoritmo atual do Direto:

- Cada PID tem seu próprio Working Set amostrado e entra numa lista individual de candidatos.
- O limiar mínimo por tipo de aplicativo (`GetEffectiveMinMB`) evita selecionar subprocessos pequenos/auxiliares que não justificam um trim isolado.
- Os candidatos eram ordenados pelo maior excesso individual. Essa estratégia foi removida do Direto; o Direto atual volta a percorrer todas as instâncias.
- O Cérebro usa a mesma seleção individual no caminho de trim em idle + RAM livre.
- O Adaptativo só considera aplicar prioridade reversível aos PIDs cujo Working Set individual supera o limiar, além das condições globais de pressão/foreground e das proteções por page faults.
- O log do Direto registra os PIDs tratados e o Working Set antes/depois (até quatro maiores), mantendo a janela anti-ruído.

O limiar individual é uma preferência de ordenação nos caminhos em que o seletor continua sendo usado, não uma garantia de que `EmptyWorkingSet` preserve aquele volume de memória depois da chamada. O controlador não identifica semanticamente cada função interna do navegador (renderer/GPU/utility).

### Modo Adaptativo

Implementado em `Services/AdaptiveProcessMemoryController.cs` e integrado em `TrayIconService.ApplyProcessRamLimits`:

- Observa a notificação nativa `LowMemoryResourceNotification` por `CreateMemoryResourceNotification` e `QueryMemoryResourceNotification`.
- Lê Working Set, Private Bytes/commit e page faults por processo.
- Associa alterações a PID + tempo de criação para proteger contra reutilização de PID.
- Só aplica prioridade de memória `BELOW_NORMAL` se o alvo foi excedido, o Windows sinaliza baixa memória e a instância não está em primeiro plano nem apresenta rajada de page faults.
- Não chama `EmptyWorkingSet`, não define hard working-set limits e não limpa a Standby.
- Guarda prioridade original e só restaura se o valor atual ainda for o que o Adaptativo aplicou.
- `GameBoost`/`ProBalance` notificam o controlador antes de aplicar suas próprias prioridades; processos gerenciados por esses motores não recebem a intervenção adaptativa concorrente.
- Restaura ao sair do modo, desativar/remover o limite e encerrar o serviço.

O modo é deliberadamente conservador: prioridade é uma dica ao Memory Manager, não um teto rígido nem promessa de redução imediata.

## Outros subsistemas corrigidos

### `AggressiveMemoryCleaner`

- Removida a rotina que zerava `DataContext` de qualquer `Page` invisível. Visibilidade não comprova descarte definitivo; páginas podem ser reutilizadas.
- Coleta Gen 1 otimizada e não bloqueante só é solicitada quando o heap ultrapassa o limite configurado e `GCMemoryInfo` reporta pressão alta.
- Não altera `GCSettings.LatencyMode` global nem aguarda finalizadores no caminho automático.
- Concorrência corrigida: uma chamada manual não inicia uma segunda limpeza quando o timer já reservou o ciclo.
- Mensagens identificam deltas do heap gerenciado; não dizem que o mesmo volume foi devolvido ao Windows.
- Relatório inclui heap comprometido e memory load do GC.

### Navegação e diagnóstico

- `MemoryDiagnostics.TrackNavigation` não força GC durante navegação e não chama crescimento de Working Set de vazamento confirmado; registra observação e métricas de heap/Private Bytes.
- `ForceGarbageCollection` (API explícita) mede heap gerenciado, não Working Set.
- `MemoryLeakProfiler` não força GC no timer/ForceAnalysis, executa a análise fora da UI, trata assemblies parcialmente carregáveis e usa “suspeita” em vez de “leak detectado”.
- O trim pós-navegação em `MainWindow.CleanupAndNavigate` foi preservado, inclusive o limiar de 140 MB definido anteriormente.

### Standby Cleaner

- `_islcLastAttemptTime` controla intervalo entre tentativas.
- `IslcLastCleanTime` só é atualizado quando a chamada foi bem-sucedida e a queda da Standby foi medida. Falha/sem efeito não é reportado como limpeza bem-sucedida.

## Arquivos alterados

- `KitLugia.GUI/Services/AdaptiveProcessMemoryController.cs` (novo)
- `KitLugia.GUI/Services/TrayIconService.cs`
- `KitLugia.GUI/Pages/TraySettingsPage.xaml`
- `KitLugia.GUI/Pages/TraySettingsPage.xaml.cs`
- `KitLugia.GUI/Services/AggressiveMemoryCleaner.cs`
- `KitLugia.GUI/Services/MemoryDiagnostics.cs`
- `KitLugia.GUI/Services/MemoryLeakProfiler.cs`
- `KitLugia.GUI/MainWindow.xaml.cs` (rótulos e semântica do resultado do cleaner)
- `tests/RamLimiterBench/Program.cs` (agora somente estático; sem mutação de processos reais)
- `docs/RAM_LIMITER_REBUILD_PENDING_2026-12-04.md`

## Validação

- Build GUI: `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore`.
- Harness estático: `dotnet run --project tests\RamLimiterBench -c Release`.
- O harness verifica o ciclo fora da UI, o modo adaptativo, a ausência de trim/hard limit no bloco adaptativo, identidade PID/creation time, notificações de baixa memória e seleção individual/ordenação dos PIDs candidatos.
- Não se declara validado o comportamento do kernel em pressão real; isso exige uma VM com processo de teste controlado.

### Nota de segurança sobre a primeira execução do harness antigo

Na primeira tentativa de executar a versão antiga de `RamLimiterBench`, descobri pelo próprio resultado que ela invocava `ApplyProcessRamLimits` sobre os limites reais carregados (Discord/Opera), portanto realizou trims de Working Set em processos reais durante aquela execução. Isso não apaga dados dos aplicativos, mas pode fazer páginas serem carregadas novamente e causar repaginação temporária. Interrompi o uso desse harness, removi a execução de métodos que alteram processos reais e substituí o teste por inspeção estática. A execução atual passou 16 verificações sem instanciar `TrayIconService` ou chamar APIs de alteração de memória.

## Limites deliberados

- Não copiar código GPL do Mem Reduct.
- Não ativar `MemoryPurgeStandbyList`, `MemoryFlushModifiedList` ou limpeza global automática como parte do RAM Limiter.
- Não mudar o limiar pós-navegação de 140 MB.
- Não transformar Working Set em promessa de limite de Private Bytes/commit.
- O modo Direto permanece disponível por compatibilidade; o Adaptativo é a nova alternativa azul e conservadora.
