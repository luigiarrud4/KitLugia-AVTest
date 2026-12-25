# Auditoria integrada — Smart Alerts, AntiLeak e AutoFixTweaks

Data: 22/12/2026  
Branch observada: `aaa`  
Escopo: código atual confrontado com o log de inicialização da sessão 22:13–22:23.

## Contrato de cooldown consolidado

- A identidade do processo é sempre `(PID, CreationTimeUtcTicks)`. Reutilizar o mesmo PID não reutiliza o cooldown da instância anterior.
- Smart Alerts e AntiLeak usam uma única instância de `ProcessAlertThrottle` no `TrayIconService`.
- O cooldown individual é de 5 minutos por identidade + categoria. O espaçamento global compartilhado é de 60 segundos para qualquer categoria.
- A reserva de lote do Smart Alerts é atômica: reserva somente categorias elegíveis, e só atualiza timestamps se a janela global também puder ser reservada. Uma reserva bloqueada globalmente não consome cooldown individual.
- Não existe cooldown de notificação por nome de processo. AntiLeak não mantém `LastAlertUtc` próprio; o throttle compartilhado é a única autoridade.
- Supressão não interrompe coleta, amostragem, atualização de baseline ou avaliação. AntiLeak mantém `LastWorkingSetBytes` e `LastSeenUtc` enquanto aguarda a janela de entrega.
- Entradas individuais expiradas são podadas; identidade encerrada é removida quando a amostra/cache é descartada. O timestamp global não é removido junto com uma instância.
- Mensagens de espera do Smart Alerts/AntiLeak usam `Logger.LogOnce` com chave de identidade e categoria, assinatura do motivo e heartbeat de 300 s. O estado de log é reiniciado quando o evento é efetivamente emitido.

## Correções Smart Alerts / AntiLeak

1. Criado `ProcessAlertThrottle`, com lock único para reserva individual/global, reserva em lote, remoção por identidade e poda de entradas expiradas.
2. `CheckSmartAlerts` deixou de possuir dicionário/lock próprio e usa a reserva compartilhada. Categorias de RAM, CPU e não responsivo permanecem independentes.
3. AntiLeak passou a indexar amostras por `ProcessInstanceKey`, e não apenas PID. O campo `CreationTimeUtcTicks` duplicado e o `LastAlertUtc` independente foram removidos.
4. AntiLeak reserva a categoria `MemoryGrowth` no mesmo throttle; o baseline só é reiniciado após uma notificação efetivamente reservada. Quando a janela global bloqueia, o crescimento continua sendo observado e fica elegível depois.
5. A supressão de AntiLeak deixou de usar `memory-leak-throttled|<nome>`; usa PID + creation time + categoria. Isso impede que processos homônimos compartilhem contadores de log.
6. Behavior Analysis também deixou de agregar baseline/cooldown por nome: agora usa identidade da instância e `LogOnce` com heartbeat. A coleta continua ocorrendo a cada ciclo.

### Interpretação de `x81 em 5 min`

O sufixo `x81 em 5 min sem mudar` é a contagem de avaliações suprimidas por `Logger.LogOnce`, não 81 notificações entregues. O heartbeat de 300 s emitiu uma linha agregada. O defeito confirmado era a chave por nome e a separação entre cooldown de AntiLeak e Smart Alerts, não 81 balões. A nova chave é por instância/categoria.

## AutoFixTweaks — Telemetry Scheduled Tasks

- Apply e IsApplied agora serializam o acesso ao Task Scheduler com `TelemetryTaskSync`. Isso elimina a corrida entre o caminho legado `AutoFixCommunityProcesses` e `TweakRegistry.AutoFixTweaks`, ambos capazes de reaplicar a preferência no startup.
- Causa concreta da falha observada: `TelemetryTaskFolders` tinha barra invertida final. `TaskService.GetFolder` retornava `null` para ambos os caminhos com barra final, embora os diretórios existissem; a leitura diagnóstica no host mostrou que as mesmas pastas sem a barra final resolvem corretamente (Application Experience: 5 tarefas, 4 habilitadas; CEIP: 2 tarefas, 0 habilitadas). As constantes foram corrigidas e há teste de contrato para impedir a regressão.
- Falha ao enumerar uma pasta ou suas tarefas é registrada isoladamente; a outra pasta continua sendo processada. Falhas por tarefa são contadas e registradas. O resultado de Apply não é tratado como prova de sucesso: AutoFix ainda executa IsApplied depois.
- Pastas ausentes em uma versão/SKU são tratadas como não aplicáveis. Se todas as pastas existentes foram enumeradas sem erro e nenhuma tarefa alvo está habilitada, o estado é considerado aplicado. Erro de enumeração continua fail-closed.
- O caminho legado `TelemetryTasksDisabled` permanece porque é uma preferência independente, honrada mesmo com manutenção geral desligada. O lock compartilhado torna a duplicidade idempotente e serializada; não foi removida essa preferência.
- Leitura somente no host durante a auditoria encontrou tarefas habilitadas em Application Experience (MareBackup, Microsoft Compatibility Appraiser Exp, PcaPatchDbTask e SdbinstMergeDbTask), enquanto StartupAppTask e as duas tarefas CEIP estavam desabilitadas. Portanto `AreTelemetryTasksDisabled() == false` neste host é um estado real incompleto, não um falso negativo. Não foi executado Apply durante a auditoria.

## AutoFixTweaks — Sleep Study

- Causa confirmada da falha registrada: `schtasks /Query` no host devolve `Status: Desabilitado`, mas o verificador anterior reconhecia somente `Desabilitada` e `Disabled`. O parser agora reconhece as formas pt-BR e en-US.
- `DisableSleepStudy` e `EnableSleepStudy` agora fazem readback completo antes de registrar sucesso. Falha de confirmação é descrita como estado não confirmado, sem afirmar que o tweak foi aplicado.
- `IsSleepStudyDisabled` continua exigindo os três canais de Event Log desativados e a tarefa AnalyzeSystem desativada (ou ausente). `IsSleepStudyEnabled` foi acrescentado para validar a reversão completa.
- Leitura somente no host confirmou os três canais desativados e AnalyzeSystem desabilitada. Após a correção do parser, `TweakRegistryAudit` reportou Sleep Study como aplicado.
- Limitação: a disponibilidade de canais pode variar por versão/SKU e por suporte a Modern Standby. A verificação permanece fail-closed para canais que não podem ser consultados; a ausência da tarefa AnalyzeSystem é tratada como N/A no estado desativado. A matriz real Win10/Win11/S0/S3 não foi executada.

## UI Freeze de 1158 ms

- O watchdog mede atraso real de um probe `DispatcherPriority.Send`. A ocorrência às 22:13:21 confirma que a UI demorou aproximadamente 1158 ms para processar o probe.
- `itens pendentes no pool: 0` mede apenas itens aguardando no ThreadPool; não mede workers ativos e não identifica a causa.
- RAM Limiter já executava cortes no período inicial (Discord 727/300 MB em 7 instâncias; Opera 2090/200 MB em 40 instâncias), e Advanced Monitor enumerava/analisava processos em paralelo. Isso é correlação de carga, não prova de bloqueio da UI.
- `ProBalanceCore` mantém `_throttleLock` durante enumeração e medição de processos; `CheckForegroundWindow` pode chamar `SaveCrashRescue`, que também adquire esse lock, no caminho de foreground despachado à UI. É um mecanismo plausível de contenção, mas o log não contém espera de lock nem troca de foreground correlacionada a 22:13:21.
- As entradas de GameBoost mostradas no log começam às 22:13:36, depois do freeze. Não há base para atribuir a ocorrência a GameBoost ou ProBalance. Não foi feita alteração especulativa no caminho de foreground.

## RAM Limiter e GameBoost

- RAM Limiter mede o Working Set agregado de todas as instâncias com o mesmo nome. O modo Direto faz esvaziamento seletivo, não impõe teto rígido de memória privada/commit. O processo pode voltar a crescer entre ciclos; por isso 727 MB/300 MB e 2090 MB/200 MB são evidência de excedência e ação de trim, não de vazamento nem, isoladamente, de falha do algoritmo.
- O intervalo de 500 ms corresponde à preferência carregada e ao timer configurado. Não foi alterado.
- GameBoost aplica a configuração ao processo em foreground e pode mantê-lo na faixa sustentada após Alt+Tab. As recusas de Thread Efficiency e Game Mode são capacidades específicas recusadas pelo Windows neste build e já são registradas como sem efeito. A tentativa negada em AVGUI também é registrada; não demonstra falha sistêmica do motor.
- Nenhum bug adicional de RAM Limiter/GameBoost foi demonstrado pelo trecho do log. Consumo elevado isolado não foi classificado como leak.

## Validação

- `tests/ProcessAlertThrottleAudit`: 19/19 aprovados — cooldown 5 min, global 60 s, PID reciclado, identidade/categoria, lote atômico, concorrência, limpeza/poda, supressão de log e parser pt-BR/en-US.
- `tests/TweakRegistryAudit`: 72/72 leituras IsApplied concluídas, 0 exceções. Somente leitura; nenhum Apply/Revert foi chamado.
- `dotnet build KitLugia.sln -c Release --no-restore`: sucesso, 0 avisos e 0 erros.
- `git diff --check`: sem erros de whitespace; avisos de normalização LF/CRLF em arquivos preexistentes não relacionados.
- Nenhuma configuração real do Registro, serviço, tarefa agendada, canal de Event Log ou plano de energia foi alterada. Não houve commit, deploy, publicação ou operação Git destrutiva.

## Limitações e próximos testes operacionais

- A correção de concorrência de Task Scheduler foi compilada, mas não foi exercitada por Apply no host por restrição explícita de não modificar o sistema.
- A causa do UI Freeze permanece indeterminada. Para fechar causalidade, instrumentar duração/espera de `_throttleLock`, `SaveCrashRescue`, `CheckForegroundWindow` e início/fim dos workers, e reproduzir sob carga controlada.
- Teste de aplicação/reversão de Sleep Study e Telemetry Scheduled Tasks requer autorização operacional separada, elevação adequada e captura de readback; não foi realizado aqui.
