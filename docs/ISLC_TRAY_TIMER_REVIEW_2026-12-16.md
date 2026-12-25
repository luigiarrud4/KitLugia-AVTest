# ISLC, Tray e Timer — revisão e correções (2026-12-16)

## O que o Kit já tinha

- `TrayIconService` mantém um `DispatcherTimer` enquanto o processo permanece ativo no tray.
- `RunMonitorCycle()` executa o monitoramento fora da thread de UI e chama `CheckAndCleanStandby()` quando `StandbyCleanEnabled` está ligado.
- `MemoryOptimizer` já implementa a parte central do ISLC: leitura de `SYSTEM_MEMORY_LIST_INFORMATION` (classe 80), soma dos oito buckets de Standby, leitura de páginas Zero+Free e purge via `NtSetSystemInformation` com `SeProfileSingleProcessPrivilege`.
- O purge já tinha os dois gates do ISLC (Standby acima do limite **e** Zero+Free abaixo do limite), além de intervalo mínimo, execução assíncrona, guarda contra concorrência, status NTSTATUS e medição antes/depois.
- AutoTune usa RAM total / 8 para Standby, RAM total / 16 para Zero+Free e intervalo de 30 s. Em 32 GB, os limites ficam em aproximadamente 4 GB e 2 GB.
- O cálculo agora é obrigatório e refeito a cada ciclo do monitor: Standby = max(1.024 MB, RAM física / 8), Zero+Free = max(512 MB, RAM física / 16). Foram removidos os tetos fixos que impediam a escala em máquinas acima de 128 GB. Intervalo: 60 s até 16 GB, 30 s até 64 GB e 15 s acima disso.
- A limpeza continua opt-in: `StandbyCleanEnabled` inicia `false`. Não foi ativada automaticamente para todos os usuários.

## Correções aplicadas

### 1. Foreground não pode bloquear todos os aplicativos

O teste antigo `GetForegroundWindow() != IntPtr.Zero` bloqueava o purge sempre que existia uma janela em primeiro plano — situação normal durante praticamente todo o uso do Windows. Com a opção marcada por padrão, isso tornava o recurso quase inoperante durante jogos e aplicativos.

Agora a opção pausa a limpeza somente quando a própria janela do KitLugia está em primeiro plano. Um jogo ou outro aplicativo pode continuar elegível, mas o purge ainda exige os dois gates de memória, respeita o intervalo e nunca roda em paralelo com outro purge.

O texto e o tooltip da opção foram ajustados para explicar essa semântica. O harness ganhou casos puros para Kit em foco, jogo em foco e opção desligada.

### 2. Solicitação de timer compartilhada e balanceada

Antes, o GameBoost usava `NtSetTimerResolution` diretamente e tentava "restaurar" a resolução anterior fazendo outra solicitação `SetResolution=true`. Isso não libera corretamente a solicitação original e podia manter um pedido ativo. Também havia risco de o GameBoost liberar o timer enquanto o toggle da página Tweaks ainda precisava dele.

Agora `SystemTweaks` mantém um conjunto de proprietários da solicitação `timeBeginPeriod(1)`:

- o primeiro recurso chama `timeBeginPeriod(1)`;
- recursos adicionais compartilham a solicitação sem duplicá-la;
- cada recurso libera somente sua própria referência;
- `timeEndPeriod(1)` só é chamado quando o último proprietário sai.

O toggle da página Tweaks e o GameBoost usam o mesmo gerenciador. O harness verifica que liberar GameBoost não desativa a solicitação ainda mantida pelo toggle Tweaks.

Enquanto existir pelo menos um proprietário, o gerenciador também usa `SetProcessInformation(ProcessPowerThrottling)` para desativar explicitamente `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION` no próprio Kit. Isso instrui o Windows 11 a continuar honrando o pedido do processo mesmo quando a janela estiver minimizada/ocluída. Ao sair o último proprietário, o controle volta ao gerenciamento padrão do Windows. A chamada foi executada com sucesso no harness desta máquina.

### 3. Descrição honesta do Timer Boost

Desde Windows 10 2004, `timeBeginPeriod` é uma solicitação por processo. Portanto, quando chamado pelo KitLugia, altera a resolução de espera do **processo KitLugia**, não força 1 ms no jogo monitorado.

O tooltip do GameBoost foi corrigido para não prometer alteração do timer do jogo. O GameBoost configura separadamente o processo-alvo para não ignorar uma solicitação de timer feita pelo próprio jogo (`PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION` desligado).

Não foi adicionada solicitação global via Registro, BCD ou HPET.

## Validação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: 0 avisos, 0 erros.
- `tests/IslcPageVis`: 38 OK / 0 falhas; XAML e controles da página Tray validados.
- `tests/TrayIslcLab --logic-only`: 9 OK / 0 falhas; regras de foreground e leases de timer validadas sem executar purge de memória.

## Limitações / próximo teste real

- A limpeza continua desligada por padrão; o usuário precisa ativar Standby Clean nas configurações do tray.
- Valores `IslcAutoTune=false` e limites manuais gravados por versões antigas são migrados em memória para o modo automático. A interface mostra o cálculo e mantém os campos somente leitura.
- O purge pode provocar recarregamento de páginas que estavam em cache. Por isso só ocorre sob pressão (os dois gates), não apenas porque a Standby List está grande.
- Ainda falta observar o comportamento do pedido `timeBeginPeriod(1)` com a janela principal minimizada/ocluída no Windows 11. O pedido pertence ao Kit, não ao jogo, e o Windows pode limitar seu efeito em segundo plano.
- A validação de timer em um jogo deve observar o pedido feito pelo próprio jogo e o comportamento em foreground; o timer do Kit não é uma medida válida do timer do jogo.
