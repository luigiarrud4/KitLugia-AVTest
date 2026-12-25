# Auditoria adicional — TweaksPage e manutenção de estado (2026-12-16)

## Escopo e método

- Revisão estática de `TweaksPage.xaml`, `TweaksPage.xaml.cs`, `SystemTweaks.cs` e `TweakRegistry.cs`.
- Comparação de pontos da página com a cópia histórica `KitLugia-AVTest-2.0.68` e consulta ao histórico Git local.
- Verificação de handlers XAML: 75 eventos distintos, todos resolvidos para métodos existentes; nenhum handler órfão. `VramToggle_Click` é dinâmico e ligado em runtime, portanto não aparece no XAML.
- Nenhuma alteração de Registro foi feita durante esta auditoria.

## Achados confirmados

### P1 — Reverter Activity Feed apaga políticas de outros recursos

`SystemTweaks.EnableActivityFeed()` remove a subárvore inteira `HKLM\SOFTWARE\Policies\Microsoft\Windows\System` com `DeleteSubKeyTree` (linhas próximas de 10200). O tweak só escreve três valores próprios nessa chave: `EnableActivityFeed`, `PublishUserActivities` e `UploadUserActivities`.

A mesma subárvore também contém valores usados por outros recursos do Kit: `EnableSmartScreen` (SmartScreen do sistema) e `RSoPLogging` (RSoP Logging). Portanto, reverter Activity Feed pode apagar configurações independentes de SmartScreen, RSoP e políticas de terceiros. O correto é remover apenas os três valores pertencentes ao Activity Feed.

### P1 — Seletor de GPU não controla os quatro tweaks de agendamento

A ComboBox `ChkGpuSelector` promete selecionar a GPU-alvo para FrameQueue, Preemption, GPU Idle e GPU Power Latency. O handler apenas grava `_selectedGpuIndex` e `_selectedGpuRegPath`; busca textual confirma que esses campos nunca são lidos depois. Os quatro handlers chamam métodos sem argumento, que escrevem em chaves globais `GraphicsDrivers\Scheduler` e `GraphicsDrivers\Power`.

Resultado: trocar a GPU selecionada não altera o destino de nenhum desses quatro ajustes. Ou o seletor precisa ser removido/renomeado para explicar que os ajustes são globais, ou os recursos precisam realmente operar por adaptador se o Windows/driver oferecer suporte.

### P1 — Manutenção de VRAM não representa o controle individual por GPU

A página cria um switch por GPU e grava somente `RecordTweak("Vram", targetActive)`, um único booleano global. `TweakRegistry` define `Vram.IsApplied = IsVramTweakApplied` e `Apply = ApplyAutomaticVramTweak`.

`IsVramTweakApplied()` só retorna true quando todas as GPUs detectadas têm `DedicatedSegmentSize`; `ApplyAutomaticVramTweak()` aplica o valor recomendado em todas. Assim, em sistemas com mais de uma GPU:
- ativar uma GPU salva `Vram=true`, mas o AutoFix do boot pode aplicar o tweak em todas;
- desativar uma GPU salva `Vram=false`, deixando de manter as outras que ainda estejam ativas;
- estados mistos não podem ser representados pelo booleano global.

Na máquina auditada, o probe read-only encontrou uma GPU física (RTX 5070 Ti) e filtrou um adaptador virtual; portanto o caso multi-GPU foi comprovado pelo contrato do código, não reproduzido neste host.

### P2 — Quatro tweaks de GPU podem reportar sucesso e persistir estado incorreto

`ApplyLowLatencyFrameQueue`, `EnableGpuPreemption`, `DisableGpuIdleSchedule` e `SetGpuPowerLatency` capturam exceções internamente e retornam `void`. Os handlers atualizam a UI via `RefreshGpuSectionAsync()`, mas depois chamam `RecordTweak` e mostram toast usando `targetActive`, sem comparar o estado relido com o solicitado.

Se a escrita falhar (por exemplo, permissão/registro), o refresh pode mostrar o switch no estado real antigo, enquanto o toast e a persistência dizem que foi aplicado. A persistência deve usar o estado efetivamente relido e a UI deve reportar falha quando não houver confirmação.

### P2 — VBS e MemoryUsage ignoram o resultado de escrita

`SystemTweaks.ToggleVbs()` e `ToggleMemoryUsage()` retornam `(Success, Message)`. `ChkVBS_Click` e `ChkMemoryUsage_Click` ignoram `Success`, mantêm o checkbox conforme o clique e registram o estado solicitado com `RecordTweak`, mesmo se a escrita falhar. Devem reverter o checkbox e não persistir sucesso quando `Success=false`; idealmente reler o Registro após a operação.

### P2 — Handlers SmartScreen não têm try/finally

`ChkSmartScreenSystem_Click` e `ChkSmartScreenExplorer_Click` desabilitam seus checkboxes e aguardam `Task.Run`, mas não envolvem a operação em `try/catch/finally`. Uma exceção (acesso negado, chave indisponível, erro de I/O) pode deixar o controle desabilitado e escapar de um `async void` para o Dispatcher. Precisam de tratamento de erro, restauração do estado real e reabilitação garantida do controle.

### P2 — Reserved Storage pode ficar permanentemente desabilitado na UI

`ChkReserveStorage_Click` desabilita `ChkReserveStorage` antes de `Task.Run`, mas só o reabilita no caminho de sucesso normal (linha após o await). Se `Task.Run` lançar, o `catch` apenas registra o erro e o `finally` libera `_isLoading`, não reabilita o checkbox nem restaura o estado visual.

### P2 — Top Achados assume sucesso quando não há verificação

`ApplyTopAchado` aceita `verify=null` e trata a operação como sucesso (`verify == null || ...`). Apenas Delivery Optimization e RSoP passam verificador; a maioria dos 15 toggles não verifica o estado real. Há métodos Core que capturam e ignoram exceções internamente (por exemplo App Launch Tracking, Online Speech, WMP Telemetry e Storage Sense), após o que a UI exibe “Aplicado” e persiste o estado solicitado.

A correção adequada é fornecer um verificador por tweak e só persistir/mostrar sucesso após leitura de confirmação. Para operações externas, também verificar exit code/resultado real em vez de apenas invocar o processo.

## Observações adicionais

- A checagem de handlers XAML não encontrou eventos apontando para métodos ausentes.
- `RefreshGpuSectionAsync()` consulta as GPUs e RAM em background, mas `BuildVramRowsFromData()` ainda lê `DedicatedSegmentSize` com `Registry.GetValue` na thread de UI. O custo é pequeno no host atual, mas a leitura deve entrar no snapshot de background para evitar bloqueio se houver muitos adaptadores ou Registro lento.
- O seletor de GPU já era inoperante na versão histórica 2.0.68; os problemas de persistência global e reversão ampla de Activity Feed também são defeitos preexistentes, não regressões introduzidas pela correção recente.
- O escopo não incluiu revisão semântica de cada tweak/impacto no Windows, nem uma matriz de falhas de permissão/driver em múltiplas GPUs.

## Próxima ordem de correção sugerida

1. Corrigir `EnableActivityFeed()` para remover somente seus três valores (preservar toda a subárvore compartilhada).
2. Definir o contrato do seletor: tornar ajustes realmente por GPU ou comunicar claramente que são globais e retirar o estado morto.
3. Substituir a persistência booleana de VRAM por estado por adaptador (identidade PnP estável), mantendo compatibilidade/migração do valor legado `Vram`.
4. Fazer os handlers de GPU, VBS e MemoryUsage verificarem estado real antes de persistir ou anunciar sucesso.
5. Endurecer SmartScreen e Reserved Storage com `try/catch/finally` e restauração do estado real.
6. Adicionar verificadores explícitos aos Top Achados.

## Validação desta auditoria

- Probe VRAM read-only no host: 1 GPU física identificada (NVIDIA GeForce RTX 5070 Ti), 2048 MB configurados; adaptador virtual filtrado.
- UiShotHarness anterior da TweaksPage: 3 capturas, 0 falhas; build Release anterior: 0 avisos/0 erros. Esta auditoria não alterou código executável, portanto não repetiu build.
- `git diff --check` deve ser executado após registrar este documento.
- Nenhuma escrita de Registro, deploy, commit ou push.

## Correções implementadas — 2026-12-17

### VRAM por adaptador (GUID + PnP)

- Mantida a resolução prioritária `Control\Video\{GUID}\0000`. O GUID existente é validado contra `DeviceInstance`, `MatchingDeviceId`, `DriverDesc` ou `HardwareInformation.AdapterString`; quando o slot `0000` está ausente, `ApplyGpuVramTweak` continua usando `CreateSubKey` para recriá-lo sob o GUID validado. Não gerar GUID fictício nem substituir por uma chave global.
- `GpuInfo.PnpDeviceId` é a identidade persistente. Preferências individuais são guardadas em `HKCU\Software\KitLugia\Tweaks\VramAdapters\<PnP codificado>` com `PnpDeviceId`, `Enabled` e `SizeMb`; o caminho de Registro não é persistido porque pode mudar após reinstalação/atualização do driver.
- `SetVramTweakForGpu` relê a lista atual, resolve o PnP para a chave GUID/class válida, aplica ou remove `DedicatedSegmentSize`, verifica a gravação e salva a preferência individual. Falha ao salvar restaura o valor anterior quando possível.
- `ApplyMaintainedVramTweaks` reaplica somente os adaptadores habilitados. `ApplyAutomaticVramTweak` mantém o contrato anterior de otimização explícita: aplica em todos os adaptadores detectados e registra cada PnP. `RevertVramTweaks` mantém a reversão ampla histórica, removendo o valor das GPUs detectadas e desabilitando as preferências persistidas.
- Migração: o antigo `Vram=1` sem preferências por adaptador é convertido uma única vez para os PnP/GUIDs detectados; o valor legado `Vram` continua como gate de compatibilidade do AutoFix.

### Demais correções

- Activity Feed agora remove apenas `EnableActivityFeed`, `PublishUserActivities` e `UploadUserActivities`, preservando o restante de `Windows\System`.
- Experimentação MS agora remove somente `AllowExperimentation`/`AllowMessageExperiments` de suas chaves, sem apagar a subárvore compartilhada `PolicyManager\current\device\System`; a verificação exige os três valores de desativação.
- O seletor falso de GPU foi removido. O card explica corretamente que FrameQueue, Preemption, GPU Idle e Power Latency são políticas globais em `GraphicsDrivers\Scheduler/Power`; VRAM continua por GPU.
- Os quatro ajustes de scheduling retornam sucesso/falha e confirmam o Registro. A página relê o estado real antes de persistir e exibir sucesso.
- Corrigido `IsFrameQueueModeSet`: valor ausente significa padrão/desligado, não Low Latency (antes o default 0 fazia o switch aparecer ligado mesmo sem valor no Registro).
- VBS e MemoryUsage agora respeitam o campo `Success` e sincronizam o controle com a leitura real.
- SmartScreen System/Explorer usam `try/catch/finally`, confirmação de estado e reabilitação garantida dos controles. O estado do Explorer considera seu próprio override, não apenas o SmartScreen global.
- Todos os 15 Top Achados agora exigem uma função de verificação (`Func<bool>` não opcional) antes de persistir/anunciar sucesso. Verificadores de Activity Feed, App Launch Tracking, Online Speech e Experimentation confirmam todos os valores que os respectivos tweaks escrevem.
- Reserved Storage confirma o estado real e sempre reabilita o checkbox no `finally`.
- `RunWevtutilQuery` não interpreta saída vazia/erro como log desativado.

### Validação das correções

- Build Release: 0 avisos / 0 erros.
- UiShotHarness: AllTweaksPage, ExmTweaksPage e TweaksPage — 3 capturas / 0 falhas; TweaksPage inspecionada visualmente. FrameQueue aparece corretamente em Padrão quando o valor não existe.
- VramProbe somente leitura: 1 OK / 0 falhas; RTX 5070 Ti resolvida para `HKLM\SYSTEM\CurrentControlSet\Control\Video\{613FB3D0-CD90-11F1-80BD-02D044C03207}\0000`, DedicatedSegmentSize 2048 MB; adaptador virtual filtrado.
- `git diff --check` limpo.
- Não foram clicados toggles que escrevem no Registro durante a validação; portanto, a confirmação final de aplicação/reversão em tempo real ainda deve ser feita no aplicativo, com privilégios administrativos. Nenhuma publicação.

## Auditoria integrada TweakRegistry — 2026-12-22

### Gaming Latency e contratos de estado

- `OptimizeGamingLatency()` agora confirma a leitura conjunta dos valores que aplica: `Win32PrioritySeparation`, `NetworkThrottlingIndex`, `SystemResponsiveness`, perfil `Tasks\Games` quando a chave existe, DWM e os três controles GameDVR. A chave `Tasks\Games` é opcional; quando ausente em uma instalação/edição, o restante do perfil continua verificável.
- `IsGamingLatencyOptimized()` deixou de usar somente `Win32PrioritySeparation`. Uma aplicação parcial não é considerada íntegra e `AutoFixTweaks` volta a tentar reaplicar quando a manutenção está habilitada.
- `RevertGamingLatency()` remove a política `AllowgameDVR` criada pelo próprio ajuste e confirma os valores restaurados antes de reportar sucesso.
- `ChkSlideGaming_Click` passou a usar o helper comum `ApplyVerifiedSlideAsync`: captura `Success/Message`, relê o estado, atualiza checkbox/label com o valor real e só persiste quando a operação foi confirmada.
- Game Mode foi separado de Gaming Latency: `ApplyGamingOptimizations`/`RevertGamingOptimizations` agora controlam apenas `GameBar\AllowAutoGameMode` e `AutoGameModeEnabled`. Os quatro valores `Tasks\Games` pertencem ao perfil Gaming Latency, evitando que reverter Game Mode desfaça esse perfil.

### Outros perfis e verificadores

- Input Latency: `IsInputLatencyOptimized` verifica todos os valores escritos (kbdclass, mouclass, teclado, mouse e parâmetros do controller), não somente a prioridade do teclado. O Apply captura os valores originais por chave e o Revert restaura o snapshot exato; instalações que já tinham o tweak aplicado antes da introdução do snapshot mantêm o fallback de reversão histórico.
- USB Power Saving: a verificação percorre todas as instâncias VID enumeradas e exige os nove valores escritos, incluindo WDF. O Apply captura os valores originais por instância; o Revert restaura esses snapshots. Instâncias legadas sem snapshot usam o fallback histórico de três valores.
- PCIe Power e Timeout: handlers agora compartilham `ApplyVerifiedSlideAsync`, verificando o retorno dos métodos e o estado AC/DC efetivo antes de persistir.
- RmCacheLoc e NVIDIA PowerMizer: verificadores agora exigem que todos os adaptadores encontrados estejam configurados, em vez de aceitar o primeiro adaptador que coincidir. PowerMizer também confere os cinco valores que o Apply escreve.
- NVMe: o estado exige `D3Handoff=1` em todos os caminhos de serviço NVMe existentes. O Apply não cria chaves de serviços ausentes. Foi removida a tentativa antiga de escrever `AllowIdle1InD3` por `Enum\PCI\Device Parameters`: ela não enumerava instâncias de dispositivos, não tinha verificação nem reversão e era inoperante na estrutura normal do Enum.
- Input Queue agora exige mouse **e** teclado. Memory Prioritization exige `LargeSystemCache` e `DisablePagingExecutive`.
- Startup Delay não trata mais chave ausente como valor zero/aplicado.
- Sleep Study exige os três canais de eventos desativados e a tarefa `AnalyzeSystem` desativada quando presente; um único canal não basta.
- Recall/IA exige os quatro valores escritos (HKLM + HKCU). Manutenção Automática exige `WakeUp`, `RandomDelay` e `Activation Border`.
- WMP Telemetry verifica os dois valores escritos e a reversão restaura ambos.
- Boot Menu verifica `{bootmgr}`, o objeto que corresponde ao `/timeout` global usado pelo Apply/Revert, em vez de consultar `{current}`.
- `ServiceStartup` persiste o estado verificado, não a intenção do clique. Os quatro handlers de serviços de telemetria verificam `Start=4`, preservam a preferência em caso de falha e reabilitam o controle no `finally`; Telemetry Tasks também tem reabilitação garantida e só persiste após confirmação.
- Top Achados restaura checkbox/label usando nova leitura do verificador quando Apply/Revert falha, em vez de presumir `!targetActive`.
- Timer informa falha de persistência quando a preferência de manutenção não pode ser salva. A solicitação de timer continua process-local e é readquirida pelo AutoFix no startup, conforme contrato existente.
- FastShutdown, QuickAppKill e WaitToKillService passaram a registrar propriedade separada em `HKCU\Software\KitLugia\Tweaks\ProfileOwnership`; ao reverter um perfil, os valores compartilhados são preservados quando outro perfil ainda os possui. `IsFastShutdownEnabled` exige o conjunto completo, evitando falso positivo por `AutoEndTasks` isolado.
- SmartScreen System e SmartScreen Explorer foram separados: System não escreve/remove mais `Explorer\SmartScreenEnabled` nem valores do Attachment Manager; Explorer controla somente seu override próprio. Os helpers de AutoFix e verificadores foram alinhados com esse contrato, evitando que a reversão de um perfil apague a política do outro.

### Testes e validação

- `dotnet build KitLugia.sln -c Release --no-restore`: sucesso, 0 avisos / 0 erros após as alterações integradas.
- `tests/UiShotHarness` (`--only Tweaks`, saída `tests/UiShotHarness/out/tweaks-audit-final`): AllTweaksPage, ExmTweaksPage e TweaksPage — 3 capturas / 0 falhas. O harness é visual/read-only; não clica nos toggles.
- `tests/TweakRegistryAudit`: novo harness read-only executado em Release; 72/72 chamadas `IsApplied` concluídas, 0 exceções. Nenhum Apply/Revert e nenhuma escrita no Registro.
- `git diff --check`: sem erros de whitespace; Git emitiu somente avisos conhecidos de normalização LF/CRLF em arquivos modificados preexistentes.
- Nenhum toggle que escreve no Registro, alteração de plano de energia, BCD ou serviço foi executado durante a auditoria. Não houve commit, deploy ou publicação.

### Limitações remanescentes

- A reversão de Input Latency e USB Power Saving restaura exatamente os valores capturados nas novas aplicações. Em instalações que já tinham esses perfis aplicados por versões antigas, não existe snapshot histórico; nesses casos permanece o fallback de reversão legado, que não consegue reconstruir todos os valores originais desconhecidos.
- O teste read-only de `IsApplied` e as capturas WPF não substituem teste manual de Apply/Revert com privilégios administrativos. Não foi alterado o Registro real nesta rodada.
