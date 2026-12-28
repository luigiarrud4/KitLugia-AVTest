# Descarga da interface ao fechar para a bandeja — 2026-12-27

## Estado da análise

Foi solicitado que clicar no X descarregue a interface WPF da memória, mantendo o KitLugia ativo na bandeja. A análise confirmou que isso é viável, mas exige separar o ciclo de vida da interface do ciclo de vida do processo/tray.

## Backup pré-alteração

Cópias integrais criadas antes de qualquer edição em:
`backups\2026-12-27_TrayUiUnload_pre\`

Arquivos preservados:
- `App.xaml.cs`
- `MainWindow.xaml.cs`
- `TrayIconService.cs`
- `Program.cs`

## Diagnóstico do código atual

- `MainWindow.Window_Closing` intercepta o X, define `e.Cancel = true` e chama `Hide()`.
- `MainWindow` instancia e possui `_trayService`.
- Os eventos `OnOpenMainWindow`, `OnOpenSettings`, `OnOpenTaskManager` e `OnNavigateTo` são conectados com lambdas que capturam a instância atual da janela.
- `MainWindow.Cleanup()` descarta `_trayService`, interrompe timers e tarefas, remove handlers globais e encerra também o processo GoodbyeDPI mantido pela janela.
- `OnClosed()` chama `Cleanup()`; portanto, fechar de verdade a janela atual também encerra componentes que precisam sobreviver no modo tray.
- A abertura pela bandeja hoje reaproveita a mesma janela oculta; não existe fábrica de `MainWindow` para recriar a interface.

## Implementação necessária

1. Transferir a propriedade do `TrayIconService` para um componente de ciclo de vida do aplicativo (`App` ou serviço singleton de sessão), sem recriá-lo a cada janela.
2. Retirar callbacks da bandeja que capturam a janela antiga e encaminhá-los para a janela atual por um controlador/fábrica.
3. Separar `CleanupUi()` de `ShutdownSession()`: a primeira libera páginas, timers e handlers exclusivos da janela; a segunda só roda ao encerrar o processo.
4. Ao clicar no X, salvar a página/estado necessário, executar `CleanupUi()`, remover a janela de `Application.Current.MainWindow`, fechar a janela real e manter o dispatcher/tray vivos.
5. Ao abrir pelo ícone/menu da bandeja, criar uma nova `MainWindow`, restaurar o estado salvo e conectar os eventos à nova instância.
6. Garantir que `ShutdownMode` não encerre o processo quando não houver janela visível; o encerramento explícito deve continuar funcionando pelo comando Sair/ForceShutdown.
7. Proteger operações em andamento: não descarregar a janela enquanto uma operação depender de controles/dispatcher da UI; cancelar/aguardar somente tarefas que sejam realmente propriedade da janela.

## Critérios de validação

- Clicar X: janela destruída, ícone continua visível e monitores/serviços de tray continuam ativos.
- Memória privada/working set medidos antes e depois, aguardando coleta e estabilização; não assumir que o Windows devolve imediatamente todas as páginas ao sistema.
- Duplo clique no tray: janela nova abre sem processo duplicado e restaura a navegação.
- Testar menu de contexto do tray, configurações, Task Manager, IPC `--unlock`/`--takeown`, `--tray` no boot, recuperação do Explorer e encerramento explícito.
- Confirmar que GoodbyeDPI e outros serviços persistentes não são encerrados ao descarregar apenas a UI.

## Decisão de segurança

Nenhuma alteração funcional foi aplicada nesta etapa. O código atual mistura propriedade da bandeja e da janela; implementar apenas um `Close()` ou forçar GC seria uma falsa descarga e poderia quebrar o tray. O backup acima permite comparar/restaurar os quatro arquivos centrais. A implementação deve ser feita como refatoração controlada, seguida de build e testes de ciclo de vida completos.## Implementa??o aplicada ? build de teste

A refatora??o foi aplicada sem alterar `TrayIconService.cs` ou o execut?vel instalado:

- `App` agora ? propriet?ria do `TrayIconService`, do health check, do `AggressiveMemoryCleaner` e do evento nomeado de segunda inst?ncia.
- `ShutdownMode.OnExplicitShutdown` mant?m o dispatcher/sess?o vivos quando n?o existe `MainWindow`.
- Startup `--tray` inicializa tray e servi?os sem executar `new MainWindow()`. A UI ? constru?da sob demanda pelo clique do tray, IPC ou sinal de segunda inst?ncia.
- Callbacks do tray s?o encaminhados pela `App` ? janela atual; n?o mant?m lambdas presas ? janela antiga.
- O X fecha a janela WPF de verdade. `MainWindow.Cleanup()` cancela tarefas/timers exclusivos da UI e remove inscri??es; n?o descarta o tray, n?o para o cleaner da sess?o e n?o encerra GoodbyeDPI.
- `App` limpa a refer?ncia da janela fechada e agenda GC + `MemoryHelper.TrimWorkingSet()` em idle. Ao encerrar explicitamente, `App.OnExit()` para IPC/health check, salva limites e descarta o tray.
- IPC `--unlock`/`--takeown` cria a janela sob demanda, inclusive ap?s o X. O evento `KitLugia_ShowWindow` tamb?m foi movido para a sess?o, ent?o segunda inst?ncia pode reabrir a UI sem janela existente.
- Se `CloseToTray` estiver desativado, o X mant?m o comportamento de encerramento completo.

### Backups

- Backup original pr?-an?lise: `backups\2026-12-27_TrayUiUnload_pre\` (inclui tamb?m `TrayIconService.cs` e `Program.cs`).
- Backup imediatamente anterior ao patch funcional: `backups\2026-12-27_TrayUiUnload_testpatch_pre\` (`App.xaml.cs`, `MainWindow.xaml.cs`, `UnlockIpcServer.cs`).

### Build e teste de runtime

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore -v:minimal`: **0 erros, 0 avisos** na compila??o final.
- Execut?vel de teste: `%LOCALAPPDATA%\KitLugia\DevBuild\bin\Debug\net10.0-windows10.0.26100.0\KitLugia.GUI.exe`. A instala??o est?vel n?o foi substitu?da.
- Iniciado com `--tray`: processo PID `32708` permaneceu ativo, `MainWindowHandle=0x0`, private bytes ~29,5 MB e working set ~98,2 MB ? prova de que a janela n?o foi constru?da no startup.
- Sinal `KitLugia_ShowWindow`: a UI foi criada no mesmo PID (`32708`), HWND `0x2404AC`, t?tulo `Kit Lugia - Gold Edition`.
- Enviado `WM_CLOSE` ? janela: o processo permaneceu ativo, HWND voltou a `0x0`, o log confirmou `MainWindow descarregada` e `Coleta da UI concluida`. O working set caiu de ~225,2 MB para ~41,1 MB ap?s a coleta; private bytes ficaram em ~142,2 MB (o CLR pode manter heap comprometido reservado mesmo ap?s coletar objetos).
- Sinal enviado novamente: a UI foi recriada no mesmo PID com HWND novo `0xE07A0`. Isso valida ciclo fechar/reabrir sem duplicar processo.
- A inst?ncia de desenvolvimento permanece aberta com a nova janela para teste manual.

### Limites do teste atual

Foi validado o ciclo `--tray` ? cria??o sob demanda ? X/fechamento real ? GC/trim ? recria??o. Ainda falta teste manual do menu completo do tray, Task Manager, `--unlock`/`--takeown`, rein?cio do Explorer e sa?da expl?cita pelo menu. A p?gina selecionada n?o ? persistida nesta primeira vers?o; a janela recriada inicia no Dashboard.


## Configuracao opcional de descarga com temporizador

- A descarga da janela apos o X agora e opt-in: `UnloadUiAfterClose` tem padrao `false`; instalacoes existentes sem esse valor tambem permanecem desligadas.
- O intervalo e persistido em `HKCU\Software\KitLugia\TraySettings\UnloadUiDelayMinutes`, padrao de 10 minutos e faixa validada de 1 a 60. A interface oferece 1, 5, 10, 15, 30 e 60 minutos.
- Com a opcao desligada, o X apenas oculta a janela no tray e mantem a arvore WPF carregada. Ligada, o X oculta a janela e inicia o temporizador; reabrir pelo tray cancela a contagem. Ao vencer, fecha a MainWindow de verdade, executa o cleanup da UI e a coleta/trim ja mantidos pela App.
- O timer pertence a MainWindow e e parado em reabertura e OnClosed. O processo, o TrayIconService e os monitores da sessao permanecem vivos.
- Backup pre-alteracao desta etapa: `backups\2026-12-27_TrayUiUnloadTimer_pre\` (App.xaml.cs, MainWindow.xaml.cs, TrayIconService.cs, TraySettingsPage.xaml e TraySettingsPage.xaml.cs).
- Build Debug: 0 erros, 0 avisos. `git diff --check` sem erros; avisos restantes sao apenas de normalizacao de line endings em arquivos preexistentes nao relacionados.


## Localizacao definitiva das preferencias (engrenagem)

- Correcao solicitada: a opcao de descarga temporizada foi movida para a pagina principal **Configuracoes**, aberta pela engrenagem do Kit, dentro de **Inicializacao**, junto das preferencias de comportamento da janela.
- A pagina **Config. Tray** nao exibe mais esses controles; o `TrayIconService` continua sendo a fonte de verdade e persiste `UnloadUiAfterClose` / `UnloadUiDelayMinutes` no registro.
- O controle da engrenagem carrega os valores existentes, salva imediatamente ao alterar e deixa o seletor de prazo desabilitado quando a opcao esta desligada. Padrao permanece `false`, prazo padrao 10 minutos.
- Removida a referencia invalida `DarkComboBoxStyle` que fazia `TraySettingsPage` falhar no carregamento; os controles de descarga nao pertencem mais a essa pagina.
- Backup antes desta reorganizacao: `backups\2026-12-27_SettingsGearUiUnload_pre\`.
- Build Debug apos a correcao: 0 erros, 0 avisos. Validacao visual/abertura da pagina Configuracoes ainda deve ser confirmada na instancia reiniciada.
## Opcao de descarga imediata (2026-12-27)

- A engrenagem > Configuracoes > Inicializacao agora oferece `Imediatamente (ao fechar)` no seletor de descarga da interface.
- O valor persistido `UnloadUiDelayMinutes=0` representa descarga imediata; valores de 1 a 60 continuam representando minutos de espera. Instalacoes antigas mantem o padrao de 10 minutos e a funcao continua desligada por padrao.
- No fechamento com descarga habilitada e prazo zero, a janela e ocultada e o fechamento real da `MainWindow` e enfileirado no Dispatcher; o processo e o servico da bandeja permanecem ativos. Reabrir durante os prazos positivos continua cancelando o timer.
- Backup pre-alteracao: `backups\2026-12-27_TrayUiUnloadImmediate_pre\`.
- Validacao: `dotnet build KitLugia.GUI\KitLugia.GUI.csproj -c Release` concluiu com 0 erros e 1 aviso preexistente (`DiskIoGuard.cs:347`, CS0219).