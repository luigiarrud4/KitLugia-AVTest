# Otimização das atividades em segundo plano — 2026-12-21

## Escopo e preservação

Revisão integrada de `TrayIconService`, `MainWindow`, `BackgroundTaskTracker`, `AggressiveMemoryCleaner` e `UiFreezeWatchdog`. As preferências existentes foram mantidas; nenhum valor do Registro, JSON de limites, plano de energia, serviço do Windows ou configuração de usuário foi alterado deliberadamente. Nenhuma publicação, commit, reset, clean ou checkout foi executado.

## Alterações implementadas

### Ciclos e watchers

- **BackgroundTaskTracker:** o timer de duração de 1 s não inicia com o singleton. Ele é ligado na primeira tarefa ativa e desligado quando a última tarefa sai. A UI continua recebendo a duração em tempo real durante tarefas ativas, sem acordar o Dispatcher em idle.
- **ShowWindowMonitor:** substituído o `WaitOne(1000)` em loop por `WaitHandle.WaitAny` sem timeout, aguardando o evento nomeado ou o cancelamento. A thread continua dedicada e bloqueada em espera, mas deixa de acordar uma vez por segundo sem solicitação.
- **Monitor Avançado:** `EnableSmartAlerts` e `EnableBehaviorAnalysis` agora sincronizam o ciclo de vida com a preferência efetiva. No cold-start, depois de `LoadSettings` e da inicialização do Tray, o monitor começa se pelo menos uma opção estiver ligada; desligar ambas o para. Safe Mode e Dispose continuam tendo precedência. `ResumeMonitoring` continua chamando o start, mas o próprio método agora respeita flags/safe mode.
- **GameBoost / ProBalance:** o timer de 3 s só existe enquanto GameBoost está ligado e a preferência ProBalance do motor atualmente selecionado está ativa. Troca de motor, configuração personalizada, toggle e inicialização atualizam o timer; desativar ProBalance para o polling e mantém a restauração de processos contidos.
- **Acesso ao NotifyIcon:** alertas e atualização de tooltip vindos do worker do Monitor Avançado agora são encaminhados ao Dispatcher do WPF antes de tocar no `NotifyIcon`, evitando acesso concorrente ao objeto WinForms durante Dispose/atualização.
- **Behavior Analysis:** anomalia persistente para o mesmo processo agora gera no máximo um aviso por cinco minutos; a contagem de anomalias continua e a análise segue ativa.

## Revisão dos motores

| Motor | Comportamento verificado | Decisão |
|---|---|---|
| RAM Limiter | Timer configurável (no estado observado, 500 ms); ciclos em `Task.Run`, guarda `Interlocked` impede sobreposição. O Direct mantém cooldown mínimo próprio de 2 s; Governador tem backoff; Adaptativo usa sinal de baixa memória e restauração reversível. Cada grupo configurado faz descoberta por nome e leitura de Working Set/commit/faults. | Mantido contínuo enquanto há limites configurados: a amostragem é necessária para detectar cruzamento de alvo, mudança de foreground e pressão. Não foi reduzida a cadência nem alterado o algoritmo de trim, pois isso mudaria a reatividade/semântica do usuário. Trabalho caro permanece fora da UI e ciclos não se empilham. |
| Monitor principal do Tray | Timer de 5 s despacha ciclo ao pool e descarta tick sobreposto. Faz estatísticas de RAM, perfis de processos, detecção passiva opcional, standby, Focus Assist e log CSV. | Mantido: contém funções independentes e recursos opt-in; a cadência está configurada pelo usuário. |
| GameBoost foreground | Usa `SetWinEventHook` quando disponível; polling de 250 ms é somente fallback se o hook falhar. Hook encaminha a checagem à UI. | Mantido orientado a eventos no caminho normal. Fallback contínuo permanece necessário quando o hook não é suportado. |
| ProBalance | Antes, timer de 3 s era criado sempre que GameBoost iniciava, mesmo se a opção daquele motor estivesse desligada. O ciclo pode enumerar processos, amostrar CPU e operar sob `_throttleLock`. | Timer agora é sob demanda por motor. Quando ligado, mantém amostragem de 3 s e a lógica de 3 amostras/cooldown; não foi removida a reavaliação necessária para contenção e recuperação. |
| MemoryCleaner | Timer de 30 s consulta `GC.GetTotalMemory(false)`, não o Working Set do processo. Só tenta GC otimizado quando o heap gerenciado supera o teto e a pressão de memória do GC justifica; tem throttle/backoff após ciclos sem efeito. | Mantido em baixa frequência, pois corresponde à preferência ativa. Não forçar GC nem reduzir o teto; a métrica não deve ser interpretada como RAM total devolvida ao Windows. |
| UI Freeze Watchdog | Thread dedicada abaixo da prioridade normal; probe de Dispatcher a cada 500 ms. `DispatcherOperation.Wait` evita criar um `WaitHandle` por probe. | Mantido contínuo: é o detector que mede bloqueios reais da UI. O custo é um post/espera por amostra; não faz enumeração de processos. |
| BackgroundTaskTracker | Atualização de duração a cada 1 s enquanto há tarefas. | Agora suspenso sem tarefas ativas. |
| Explorer Turbo | Watcher de 2 s só enquanto procura Explorer/primeira janela após reinício; após aplicar pausa até `Process.Exited`. | Mantido conforme ajuste anterior; invisível, sem fallback visível e sem ativar/roubar foco. |
| Standby clean | Avaliação é chamada pelo ciclo principal; o motor mantém seus próprios limites, respeito ao foreground e intervalo mínimo ISLC. | Mantido: o tick de 5 s é uma oportunidade de avaliação, não uma purga a cada 5 s. |
| ShowWindowMonitor | Thread aguardava evento nomeado com timeout de 1 s. | Agora aguarda evento ou cancelamento sem polling temporal. |

## Concorrência e encerramento

- RAM Limiter, Monitor principal, Monitor Avançado e ProBalance mantêm guards de ciclo em andamento; um tick não cria fila ilimitada.
- `DisposeCore` interrompe timers, desregistra hooks/eventos e descarta `PerformanceCounter`; ciclos já despachados podem terminar, mas guards e checagens de estado impedem novos ciclos após desligamento.
- ShowWindowMonitor recebe cancelamento e acorda pelo `CancellationToken.WaitHandle`; não depende de um timeout para encerrar.
- O `NotifyIcon` é agora tocado no Dispatcher a partir dos resultados do Monitor Avançado.
- O `BackgroundTaskTracker` continua serializando coleções/notificações na UI; seu timer é iniciado/parado na mesma thread.

## O que continua deliberadamente ativo

RAM Limiter (quando há limites configurados), monitor principal do Tray, GameBoost foreground (hook; fallback 250 ms apenas se necessário), ProBalance (somente se habilitado para o motor), MemoryCleaner (30 s), UI Freeze Watchdog (500 ms), Monitor Avançado (quando Smart Alerts ou Behavior Analysis estiverem ligados), e avaliação de standby conforme preferência. Não foi introduzido watchdog global nem reconciliação periódica de auto-start.

## Validação

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 avisos, 0 erros (após as alterações finais).
- `tests/RamLimiterBench`: ALL PASS; auditoria estática confirmou ciclo fora da UI, guarda de sobreposição, modos Direto/Governador/Adaptativo, reversão e segurança de PID.
- `tests/gbengine`: todos os motores e restauração de estado passaram.
- `tests/gbauto`: todos os testes do motor automático passaram; o harness criou um processo `charmap.exe` temporário para validar foreground/faixas e o encerrou, restaurando a prioridade observada para Normal.
- `git diff --check`: exit 0. O Git exibiu avisos de normalização LF/CRLF em arquivos preexistentes não relacionados; não foi executada normalização em massa.
- **Medição live de idle:** não disponível nesta sessão: `Get-Process -Name KitLugia,KitLugia.GUI` não encontrou o Kit em execução. Portanto não há números de CPU/RAM/threads antes/depois. As reduções descritas acima são inferidas da remoção de ticks/esperas e do ciclo de vida do código, não medidas por ETW/PerfMon.
- Não foram forçadas mudanças de janela do Explorer nem ações do GameBoost no desktop real. O teste `gbauto` usou apenas seu processo temporário isolado.

## Limites remanescentes / sem alteração

- RAM Limiter continua consultando instâncias por nome a cada ciclo de 500 ms quando configurado. Isso preserva resposta rápida a crescimento e foreground; reduzir descoberta sem eventos de criação/saída confiáveis poderia atrasar contenção. Não foi implementado watcher WMI global.
- Monitor Avançado ainda enumera processos no intervalo configurado (padrão observado 2 s), porque CPU/RAM/responsividade são amostras necessárias às duas funções. `Responding` continua amostrado a cada cinco ticks, não em todos.
- Monitor principal ainda executa tarefas de monitoramento/log a cada 5 s; recursos opcionais são condicionais, mas não foi substituído o modelo por watchers globais.
