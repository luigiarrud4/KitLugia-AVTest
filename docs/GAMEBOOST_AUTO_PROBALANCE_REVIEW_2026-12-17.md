# GameBoost Automático e ProBalance — auditoria e correções (2026-12-17)

## Escopo

Revisão do ciclo de vida do GameBoost iniciado pelo ícone da bandeja, do motor Automático e do ProBalance herdado durante o desenvolvimento do GameBoost. Preservar os motores existentes; não substituir a arquitetura de foco/hook/faixa sustentada.

## Referência Process Lasso / Bitsum

- Instalação inspecionada: `C:\Program Files\Process Lasso`.
- `ProcessGovernor.exe` e `ProcessLasso.exe`: ProductVersion `18.4.0.48`, Company `Bitsum LLC`.
- `ProcessGovernor.exe` estava em execução durante a inspeção (PID 14948).
- Assinatura Authenticode de `ProcessGovernor.exe`: válida, certificado Bitsum Technologies (Bitsum LLC).
- A inspeção do executável instalado foi de metadados, assinatura e processo em execução; não alterei os binários do Process Lasso nem tentei contornar suas proteções. Os detalhes internos não publicados permanecem proprietários, por isso os critérios do Kit foram definidos a partir do comportamento documentado e de uma implementação própria.
- A documentação pública oficial descreve ProBalance como uma proteção de responsividade sob alta carga: identifica processos de fundo que excedem critérios, reduz temporariamente a classe de prioridade (normalmente `BelowNormal`) e restaura quando a condição passa. Não limita CPU, não muda afinidade e não aumenta diretamente FPS.
- A documentação também diz que foreground e processos que já escolheram uma classe de prioridade diferente da `Normal` devem ser preservados. O algoritmo proprietário e seus limiares completos não são publicados; os números do Kit abaixo são uma implementação própria, conservadora, inspirada no comportamento documentado — não uma cópia do algoritmo Bitsum.

Referências oficiais:

- https://bitsum.com/apps/process-lasso/docs/algorithms/probalance/
- https://bitsum.com/how-probalance-works/
- https://bitsum.com/process-lasso-faq/

## Problemas encontrados

1. O clique em GameBoost no Tray só invertia `GamePriorityEnabled` e salvava. Não iniciava/parava o hook e os timers; desligar podia deixar `SetWinEventHook` ativo.
2. Várias telas alteravam `GamePriorityEnabled` diretamente. O ciclo de vida dependia de cada tela lembrar de chamar `InitializeGameBoost`/`ShutdownGameBoost`.
3. O motor Auto só chamava ProBalance durante a reavaliação de cena (~15 s) e ainda dependia do toggle global `ProBalance`, que por padrão podia estar desligado.
4. `ProBalanceTimerTick` chamava o dispatcher genérico, mas o `switch` não tinha caminho Auto.
5. `ApplyAutoProBalance` restaurava todos os processos que não fossem o foreground em cada ciclo. Como os processos candidatos são justamente processos de fundo, eles eram rebaixados/restaurados repetidamente e não permaneciam contidos.
6. O ProBalance antigo aceitava `PriorityClass >= Normal`, o que podia interferir em processos que já escolheram `AboveNormal`/`High`.
7. O Auto também alterava `ThreadMemoryPriority` para `VERY_LOW`, algo que não faz parte do comportamento básico documentado da Bitsum e pode afetar paginação/latência sem necessidade.
8. Desativar o checkbox global ProBalance chamava `RestoreAllThrottledProcesses`, que também revertia os processos do GameBoost. Isso misturava dois controles independentes.

## Correções implementadas

### Ciclo de vida do Tray

- `GamePriorityEnabled` agora centraliza a ativação/desativação do motor quando `TrayIconService` já está inicializado.
- Mudanças vindas de threads secundárias são encaminhadas ao Dispatcher WPF.
- Startup continua seguro: `LoadSettings` carrega o valor antes de `IsInitialized`, e `Initialize()` inicia o motor uma única vez depois.
- `InitializeGameBoost` ficou idempotente para evitar hooks/timers duplicados.
- `ShutdownGameBoost` fecha a porta primeiro (flag desativada), remove hook, para timers e restaura processos; callbacks já enfileirados verificam o estado antes de aplicar boost.
- `CheckForegroundWindow` e `ApplyBoostModern` também verificam o toggle mestre para impedir reaplicações após desligar.

### ProBalance do motor Automático

- O timer dedicado de 3 s executa o Auto mesmo quando o checkbox global dos motores legados está desligado.
- O PID foreground é consultado novamente no tick, evitando confiar apenas no último evento do hook.
- A reavaliação de cena do Auto não dispara mais uma segunda varredura de ProBalance; a amostragem fica centralizada no timer de 3 s.
- Entrada em contenção: carga total do sistema >= 70%, processo de fundo da sessão atual, prioridade exatamente `Normal`, acima de 8% da CPU total normalizada por processadores lógicos em 3 amostras consecutivas (~9 s).
- Saída: foreground, processo protegido/encerrado, prioridade alterada por outro agente, carga total abaixo de 60% (histerese) ou CPU do processo <= 5% em 2 amostras (~6 s).
- Cooldown de 30 s após recuperação para evitar oscilação.
- O processo precisa permitir leitura de `StartTime`; a identidade da instância é guardada para evitar que PID reciclado receba uma restauração indevida.
- A ação do Auto altera somente `ProcessPriorityClass` (`Normal` → `BelowNormal` → `Normal`). Não mexe em memory priority, afinidade, EcoQoS ou working set.
- Processos já geridos pela faixa do GameBoost (`_boostTargets`) não são candidatos.
- A gravação do arquivo de resgate ocorre quando o conjunto de processos alterados muda, não em toda amostra.

### Outros motores e interface

- O dispatcher de ProBalance reconhece Auto e configurações personalizadas mesmo quando o toggle global legado está desligado.
- A lógica legada agora mantém processos contidos entre ticks, libera foreground/protegidos e usa duas amostras de recuperação; só altera processos com prioridade exatamente `Normal`.
- Trocar o motor restaura os processos contidos pelo motor anterior e reaplica o perfil ao foreground que já pertencia à faixa do GameBoost.
- Desativar o checkbox global restaura apenas os processos geridos pelo ProBalance global/legado; não desfaz a faixa de boost nem o balanceamento interno do Auto.

## Utilidade e limites

Manter o ProBalance no Automático é útil como proteção de responsividade quando tarefas em segundo plano competem com o jogo. Não se espera ganho de FPS quando não existe contenção de CPU; também não resolve gargalos de GPU, VRAM, disco ou RAM. O jogo em foreground nunca é rebaixado. O limiar de 70% e os thresholds por processo são heurísticas do Kit e precisam ser observados em uso real antes de qualquer ajuste mais agressivo.

## Validação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 warnings, 0 errors após as correções.
- `dotnet run --project tests/TrayMenuVis -c Release -- "$env:TEMP\KitLugiaTrayMenuGameBoostAuditFinal"`: 48 verificações OK, 0 falhas; estados visuais do GameBoost (off/Auto/V4/V1) e cablagem do menu preservados.
- `git diff --check`: sem erros de whitespace (Git apenas reportou avisos de normalização LF/CRLF em outros arquivos já modificados no working tree).
- Não foi executado um teste de carga artificial nem foram alteradas prioridades de processos reais durante esta auditoria.
- Próxima validação manual recomendada: iniciar o Kit elevado, ligar/desligar GameBoost pelo Tray, alternar janelas, manter um processo CPU-bound em segundo plano e confirmar nos logs a transição `Normal → BelowNormal → Normal`, além de confirmar que o foreground nunca é rebaixado.

