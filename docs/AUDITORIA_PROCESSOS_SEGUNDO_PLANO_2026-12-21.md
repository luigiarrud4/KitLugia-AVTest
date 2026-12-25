# Auditoria de atividades em segundo plano — 21/12/2026

## Escopo e método

Auditoria estática do ciclo de inicialização, TrayIconService, timers, workers e monitores do Core/GUI. Leitura somente: nenhuma configuração, processo, serviço ou preferência do Windows foi alterada.

Também foi consultado o estado persistido em `HKCU\Software\KitLugia\TraySettings` e `%LOCALAPPDATA%\KitLugia\process_ram_limits.json`. A consulta `Get-Process` não retornou uma instância KitLugia no ambiente de inspeção; portanto os intervalos e estados abaixo descrevem o código e as preferências salvas, não uma medição de CPU/RAM ao vivo.

## Atividades recorrentes identificadas

| Atividade | Frequência / condição | Efeito |
|---|---|---|
| Monitor principal do Tray (`MonitorTick` / `RunMonitorCycle`) | Preferência salva: 5 s | Atualiza RAM/ícone, consulta estatísticas e perfis de processos, acompanha boost e lista standby. O ciclo é enviado ao ThreadPool e tem guarda contra sobreposição. |
| RAM Limiter | Preferência salva: 500 ms | Carrega limites persistidos e inicia timer se houver entradas. Faz consultas de processos por nome, soma Working Set e aplica/reverte ações conforme modo e foreground. Há 3 limites habilitados: Discord 300 MB, Opera 200 MB e Firefox 500 MB; Roblox está desabilitado. |
| GameBoost / foreground | `GamePriority=1` | Inicializa hook de mudança de janela (event-driven); se o hook falhar, fallback de polling a cada 250 ms. Ajusta/restaura prioridades conforme janela em foco. |
| ProBalance | Timer de 3 s quando GameBoost está inicializado | A cada tick despacha trabalho para o ThreadPool. O motor Auto está como padrão em código e ProBalance Auto tem default `true` quando a chave não existe; portanto o tick pode varrer processos e aplicar contenção mesmo com a chave legada `ProBalance=0`. |
| Limpeza de standby | `StandbyClean=1`, verificada pelo monitor principal | `CheckAndCleanStandby` é chamado no ciclo de 5 s; a própria rotina controla os critérios/intervalo antes de limpar. |
| MemoryCleaner do próprio Kit | 30 s | Lê heap gerenciado; só solicita GC Gen 1 não bloqueante se exceder 200 MB e houver pressão de memória elevada. Tem throttle e backoff; não é trim de RAM do Windows. |
| Explorer Turbo watchdog | 2 s | Observa reinício do Explorer para aplicar o ajuste na primeira janela. Depois de identificar/aplicar ao PID atual, retorna cedo, mas o timer continua acordando a cada 2 s para verificar a preferência/estado. |
| UI Freeze Watchdog | 500 ms | Thread `BelowNormal` posta probe no Dispatcher e mede atraso; não enumera processos. |
| ShowWindowMonitor | espera de até 1 s | Thread bloqueada em `WaitOne` para receber sinal IPC e mostrar a janela; baixo custo quando ociosa. |
| BackgroundTaskTracker | 1 s | Timer WPF atualiza duração das tarefas ativas. A instância é criada no construtor da MainWindow; quando não há tarefas, percorre coleção vazia. |

## Preferências persistidas observadas

- Ligados: GameBoost (`GamePriority=1`), TurboBoot, TurboShutdown, StandbyClean, ExplorerAutoTurbo, Smart Alerts e Behavior Analysis.
- Desligados: AutoClean, DownloadBoost, ProBalance legado, AudioAntiStutter, AntiLeak, FocusAssist, TimerBoost e NetworkBoost.
- `Interval=5`, `RamLimiterIntervalMs=500`, `AdvancedMonitorIntervalMs=2000`, `KitMemoryLimitMB=200`.
- O estado legado `ProBalance=0` não desliga o ProBalance por motor: a chave `GameBoostProBalanceAuto` não estava presente e o default de Auto é `true` no código.
- Os 3 limites de RAM habilitados são Discord/Opera/Firefox; Roblox está desabilitado. O timer é iniciado quando o JSON contém entradas, mesmo que uma entrada individual esteja desabilitada.

## Atividades de inicialização que são pontuais

- Reconciliar auto-start do Kit uma vez por abertura (sem watchdog periódico de auto-start).
- Verificar atualizações após 10 s; limpar backups vencidos após 60 s.
- Verificar/recuperar estado órfão de boost e boost de rede; aplicar correções de menus de contexto e tweaks salvos.
- Iniciar TurboBoot uma vez quando o Kit abre com `--tray`/`--minimized`.
- Pré-aquecer o Kit Task Manager após 4 s; inicializar o índice de busca uma vez.
- A verificação de .NET Runtime é pontual. Não é um loop.

## Funcionalidades sob demanda / não iniciadas globalmente

- `StutterDetector` só inicia quando sua página é aberta e o usuário inicia a medição; usa thread de alta prioridade e amostragem de 1 ms, então merece atenção se ficar ativo.
- `LatencyMonitor` e monitor de áudio do Task Manager são controlados pela janela/páginas do Task Manager. AudioAntiStutter persistido está desligado.
- `MemoryDiagnostics` e `MemoryLeakProfiler` existem, mas não foram encontrados chamadores de inicialização no fluxo atual.
- O Monitor Avançado (2 s) não é iniciado no cold-start pelo `Initialize()`; as chamadas encontradas são retomada do monitor ao reabrir a janela a partir do tray e saída do modo seguro. As preferências Smart Alerts/Behavior Analysis estão ligadas, mas isso não prova que o timer esteja ativo desde o boot.

## Achados e prioridades

1. **Maior atividade contínua potencial: RAM Limiter a cada 500 ms**, com três nomes habilitados. É o primeiro candidato a medir em CPU real; o intervalo foi configurado abaixo do default de 1 s.
2. **GameBoost/ProBalance está ativo**, apesar do valor legado `ProBalance=0`: o motor Auto tem preferência independente e default ligado. O timer acorda a cada 3 s, embora só faça a varredura quando o motor está habilitado.
3. **Monitor principal a cada 5 s** é mais frequente que o default de 30 s. Inclui acompanhamento de perfis de processos e standby; AutoClean está desligado, portanto não há limpeza automática por limiar de RAM nesse caminho.
4. **Explorer watchdog não se encerra após aplicar o Turbo**: passa a retornar cedo, mas continua acordando a cada 2 s. Pode ser convertido em detecção por evento ou timer temporário, desde que preserve detecção de restart do Explorer.
5. **Dois timers de baixa carga permanentes** (UI watchdog 500 ms e BackgroundTaskTracker 1 s), além do ShowWindowMonitor em espera. Não parecem ser os principais consumidores, mas são atividade contínua desnecessária se as métricas mostrarem custo relevante.
6. **Monitor Avançado tem possível inconsistência de ciclo de vida**: preferências de alerta/análise estão ligadas, mas o timer não é iniciado no caminho normal de cold-start conforme as chamadas encontradas. Confirmar intenção antes de alterar.

## Próxima validação recomendada

Fazer amostragem real do Kit aberto por 2–5 minutos, em idle, registrando CPU total do processo, threads, handles e deltas de CPU por intervalo. Repetir com RAM Limiter/GameBoost isolados, sem desativar nada durante esta auditoria. Só depois decidir quais timers devem ser desacelerados, event-driven ou condicionados à janela visível.

Nenhuma implementação foi alterada nesta auditoria.