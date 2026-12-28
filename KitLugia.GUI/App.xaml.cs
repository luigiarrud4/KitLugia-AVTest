using System.Windows;
using Application = System.Windows.Application;
using System;
using System.Linq;
using System.Threading.Tasks;
// A linha duplicada "using System.Windows;" foi removida daqui
using System.Windows.Interop;
using System.Windows.Media;

namespace KitLugia.GUI
{
    public partial class App : Application
    {
        public bool StartMinimized { get; set; } = false;

        // Flag idempotente: handlers globais são registrados uma ÚNICA vez, mesmo que
        // OnStartup seja re-executado ou janelas registrem os mesmos eventos.
        private static bool _globalHandlersRegistered;

        // A sessao do Kit sobrevive ao fechamento da interface.
        public KitLugia.GUI.Services.TrayIconService? TrayService { get; private set; }
        private MainWindow? _mainWindow;
        private System.Windows.Threading.DispatcherTimer? _trayHealthTimer;
        private System.Threading.EventWaitHandle? _showWindowEvent;
        private System.Threading.CancellationTokenSource? _showWindowCts;
        private System.Threading.Tasks.Task? _showWindowTask;

        public MainWindow EnsureMainWindow(bool show = true)
        {
            if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(() => EnsureMainWindow(show));
            if (_mainWindow == null)
            {
                _mainWindow = new MainWindow();
                MainWindow = _mainWindow;
                _mainWindow.Closed += MainWindow_Closed;
            }
            if (show) _mainWindow.ShowAndActivateFromTray();
            return _mainWindow;
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            if (sender is MainWindow closed && ReferenceEquals(_mainWindow, closed))
            {
                _mainWindow = null;
                if (ReferenceEquals(MainWindow, closed)) MainWindow = null;
                KitLugia.Core.Logger.Log("[LIFECYCLE] MainWindow descarregada; sessao e tray continuam ativos.");
                // A janela e a arvore visual ja foram fechadas. Coleta agora, em idle,
                // para devolver os objetos WPF e reduzir o working set sem afetar a UI.
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                        GC.WaitForPendingFinalizers();
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                        KitLugia.GUI.MemoryHelper.TrimWorkingSet();
                        KitLugia.Core.Logger.Log("[LIFECYCLE] Coleta da UI concluida.");
                    }
                    catch (Exception ex) { KitLugia.Core.Logger.LogError("MainWindow.UnloadGC", ex.Message); }
                }));
            }
        }

        private void InitializeTraySession()
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            TrayService ??= new KitLugia.GUI.Services.TrayIconService();
            TrayService.OnOpenMainWindow += () => Dispatcher.BeginInvoke(new Action(() => EnsureMainWindow()));
            TrayService.OnOpenSettings += () => Dispatcher.BeginInvoke(new Action(() => EnsureMainWindow().NavigateToPage(PageType.TraySettings)));
            TrayService.OnOpenTaskManager += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                try { var w = KitLugia.GUI.Windows.TaskManager.KitTaskManagerWindow.OpenOrActivate(null); w.Show(); }
                catch (Exception ex) { KitLugia.Core.Logger.LogError("TrayTaskManager", ex.ToString()); }
            }));
            TrayService.OnNavigateTo += tag => Dispatcher.BeginInvoke(new Action(() =>
            {
                var window = EnsureMainWindow();
                switch (tag)
                {
                    case "busca": window.FocusSearchFromTray(); break;
                    case "diagnostico": window.NavigateToPage(PageType.Diagnostic); break;
                    case "aplicativos": window.NavigateToPage(PageType.Apps); break;
                    case "reparos": window.NavigateToPage(PageType.Repairs); break;
                    case "tweaks": window.NavigateToPage(PageType.Tweaks); break;
                    case "cfg_ram": window.NavigateToPage(PageType.TraySettings); break;
                    case "cfg_kit": window.OpenKitSettingsFromTray(); break;
                }
            }));

            try { TrayService.Initialize(); }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.LogError("Tray.Initialize", ex.ToString());
                if (StartMinimized) EnsureMainWindow();
            }

            _trayHealthTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _trayHealthTimer.Tick += (_, _) =>
            {
                try { if (TrayService != null && !TrayService.IsTrayIconHealthy()) TrayService.RecoverTrayIcon(); }
                catch (Exception ex) { KitLugia.Core.Logger.LogError("Tray.HealthCheck", ex.Message); }
            };
            _trayHealthTimer.Start();

            // O sinal de segunda instancia pertence a sessao, nao a janela. Funciona tambem
            // quando o Kit iniciou com --tray ou depois que o X descarregou a UI.
            try
            {
                _showWindowEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "Local\\KitLugia_ShowWindow");
                _showWindowCts = new System.Threading.CancellationTokenSource();
                var token = _showWindowCts.Token;
                _showWindowTask = Task.Run(() =>
                {
                    var waits = new System.Threading.WaitHandle[] { _showWindowEvent, token.WaitHandle };
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            int signaled = System.Threading.WaitHandle.WaitAny(waits);
                            if (signaled == 1) break;
                            if (signaled == 0 && !token.IsCancellationRequested) Dispatcher.BeginInvoke(new Action(() => EnsureMainWindow()));
                        }
                        catch (Exception ex) { KitLugia.Core.Logger.LogError("ShowWindowMonitor", ex.Message); }
                    }
                }, token);
            }
            catch (Exception ex) { KitLugia.Core.Logger.LogError("ShowWindowMonitor.Start", ex.ToString()); }

            try { KitLugia.GUI.Services.AggressiveMemoryCleaner.StartIntelligentMonitoring(30, KitLugia.GUI.Services.TrayIconService.GetKitMemoryLimitStatic()); }
            catch (Exception ex) { KitLugia.Core.Logger.LogError("MemoryCleaner.Start", ex.Message); }
        }

        /// <summary>
        /// Crash-proofing GLOBAL: nenhuma exceção de UI (qualquer janela/página/timer)
        /// pode derrubar o app inteiro. Um tick de timer que lança dentro do Kit
        /// TaskManager (ou em qualquer outra janela) agora é LOGADO e contido — antes
        /// ele terminava o processo WPF inteiro ("leva o app junto").
        /// </summary>
        private void RegisterGlobalExceptionHandlers()
        {
            if (_globalHandlersRegistered) return;
            _globalHandlersRegistered = true;

            // Exceções que escapam do dispatcher (UI thread) — event handlers, timer ticks,
            // callbacks postados via BeginInvoke/InvokeAsync. Marcamos Handled para o WPF
            // NÃO encerrar o processo; o app continua vivo e o erro fica no log.
            DispatcherUnhandledException += (_, e) =>
            {
                try
                {
                    var site = e.Exception?.TargetSite?.DeclaringType?.FullName ?? "?";
                    var msg = e.Exception?.GetBaseException()?.Message ?? e.Exception?.Message ?? "(sem mensagem)";
                    KitLugia.Core.Logger.Log($"[APP] Exceção de UI contida ({site}): {msg}");
                    KitLugia.Core.Logger.Log($"[APP] Detalhes: {e.Exception}");
                    e.Handled = true; // app continua rodando
                }
                catch { /* nunca lançar do handler */ }
            };

            // Exceções em threads de background não capturadas (melhor esforço: loga antes do término).
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { KitLugia.Core.Logger.Log($"[APP] UnhandledException (background): {e.ExceptionObject}"); }
                catch { }
            };

            // Tasks esquecidas (fire-and-forget) — observa e loga (não derruba o processo).
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                try
                {
                    // Cancelamento NAO e falha. Toda task com CancellationToken que a
                    // pagina derruba ao sair (navegar = Cleanup) aparece aqui como
                    // "A operação de E/S foi anulada..." / "task was canceled" — isso
                    // enchia o log dezenas de vezes por navegacao e escondia o resto.
                    // so entra no log se o log estiver em modo detalhado.
                    var baseEx = e.Exception?.GetBaseException();
                    bool cancelado =
                        baseEx is System.OperationCanceledException ||
                        (baseEx?.Message?.IndexOf("anulada", StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (baseEx?.Message?.IndexOf("canceled", StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (baseEx?.Message?.IndexOf("cancelada", StringComparison.OrdinalIgnoreCase) >= 0);

                    if (cancelado)
                    {
                        if (KitLugia.Core.Logger.VerboseCheckLogs)
                            KitLugia.Core.Logger.Log($"[APP] Task cancelada (esperado): {baseEx?.Message}");
                    }
                    else
                    {
                        KitLugia.Core.Logger.LogError("Task nao observada",
                            e.Exception?.GetBaseException()?.ToString() ?? "desconhecida");
                    }
                    e.SetObserved();
                }
                catch { }
            };
        }

        private static async Task ResumePendingShrinkSafeAsync()
        {
            try
            {
                var (ok, msg) = await KitLugia.Core.OnlineShrinkManager.ResumePendingShrinkAsync();
                if (!string.IsNullOrEmpty(msg))
                {
                    KitLugia.Core.Logger.Log($"[SHRINK-ONLINE] Resultado da retomada: {msg}");
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            System.Windows.MessageBox.Show(msg, "KitLugia — Shrink sem WinPE",
                                System.Windows.MessageBoxButton.OK,
                                ok ? System.Windows.MessageBoxImage.Information : System.Windows.MessageBoxImage.Warning);
                        }
                        catch { }
                    });
                }
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"[SHRINK-ONLINE] Retomada falhou: {ex.Message}");
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            RegisterGlobalExceptionHandlers();

            // Corrige o Aero Peek legado no primeiro startup em que o valor do usuário
            // estiver explicitamente desativado. O ajuste não depende da janela/tray.
            KitLugia.Core.SystemTweaks.EnsureAeroPeekEnabled();

            // Easter egg estilo YouTube: digitar "awesome" em qualquer campo de texto do
            // Kit deixa as bordas de todas as janelas piscando em arco-íris.
            KitLugia.GUI.Services.EasterEggManager.Start();

            // Watchdog de responsividade: mede/loga travamentos da thread de UI
            // ("app não está respondendo" sob carga). Custo: 1 probe a cada 500 ms.
            KitLugia.GUI.Services.UiFreezeWatchdog.Start();

            // Renderização padrão (DirectWrite/hardware) - necessário para suporte a emojis, acentos e Unicode
            RenderOptions.ProcessRenderMode = RenderMode.Default;

            // ANTI-FLASH BRANCO GLOBAL: sobrescreve as cores do SISTEMA que o WPF usa como
            // fallback em templates default (ListBox/ScrollViewer/ComboBox/ToolTip etc.).
            // Qualquer controle ainda não estilizado mostra essas cores — nunca branco.
            var res = Resources;
            res[System.Windows.SystemColors.WindowBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x11, 0x11));
            res[System.Windows.SystemColors.ControlBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1A, 0x1A, 0x1A));
            res[System.Windows.SystemColors.ControlLightBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x22, 0x22, 0x22));
            res[System.Windows.SystemColors.ControlLightLightBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2A));
            res[System.Windows.SystemColors.MenuBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1A, 0x1A, 0x1A));
            res[System.Windows.SystemColors.AppWorkspaceBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0A, 0x0A, 0x0A));
            res[System.Windows.SystemColors.HighlightBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
            res[System.Windows.SystemColors.InfoBrushKey] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x25, 0x25));

            if (e.Args.Length > 0)
            {
                KitLugia.Core.Logger.Log($"Argumentos recebidos: {string.Join(", ", e.Args)}");
                StartMinimized = StartMinimized || e.Args.Any(arg =>
                    arg.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-tray", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
                KitLugia.Core.Logger.Log($"StartMinimized: {StartMinimized}");
            }

            // Retomada de shrink online agendado (shrink profundo sem WinPE): o RunOnce
            // reinicia o Kit com --resume-shrink, mas a checagem é idempotente — qualquer
            // instância que subir primeiro executa (a segunda é barrada pelo mutex).
            _ = ResumePendingShrinkSafeAsync();

            // Modo auto-update: baixa o ZIP e abre o updater visível, depois fecha
            if (e.Args.Contains("--update"))
            {
                base.OnStartup(e);
                _ = RunAutoUpdateAsync();
                return;
            }

            // Modo --unlock / --takeown: abre a janela Force Stop Unlock diretamente (via context menu)
            string? unlockPath = KitLugia.GUI.Program.UnlockPath;
            string? takeOwnPath = KitLugia.GUI.Program.TakeOwnPath;
            if (!string.IsNullOrEmpty(unlockPath) || !string.IsNullOrEmpty(takeOwnPath))
            {
                bool isTakeOwn = !string.IsNullOrEmpty(takeOwnPath);
                string targetPath = isTakeOwn ? takeOwnPath! : unlockPath!;
                KitLugia.Core.Logger.Log($"[FILE OPS] Modo {(isTakeOwn ? "takeown" : "unlock")} ativado: {targetPath}");
                base.OnStartup(e);
                // IPC e tray pertencem ? sess?o, inclusive no cold-start de file-op.
                InitializeTraySession();
                KitLugia.GUI.Services.UnlockIpcServer.Start();
                _ = Task.Run(() =>
                {
                    KitLugia.Core.SystemTweaks.RefreshContextMenuPathsIfNeeded();
                    // Remove as duplicatas do menu ("Take Ownership Super") antes de reaplicar
                    KitLugia.Core.SystemTweaks.ConsolidateTakeOwnershipMenu();
                    KitLugia.Core.SystemTweaks.ReapplyContextMenuPrefs();
                });
                // Cria MainWindow mas já navega pra aba correta antes de Show
                var mwEarly = EnsureMainWindow(show: true);
                // Aguarda a janela carregar e navega
                _ = Task.Run(async () =>
                {
                    await Task.Delay(600);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (isTakeOwn) mwEarly.NavigateToTakeOwn(targetPath);
                        else mwEarly.NavigateToUnlock(targetPath);
                    });
                });
                return;
            }

            // Modo --kitstore: abre só o KitStore standalone (pasta dedicada KitStore, sem precisar do Kit)
            if (e.Args.Contains("--kitstore") || e.Args.Contains("--store"))
            {
                base.OnStartup(e);
                KitLugia.Core.Logger.Log("[STORE] Modo --kitstore ativado — abrindo KitStore standalone");
                KitLugia.GUI.Services.UnlockIpcServer.Start();
                var sw = new Windows.KitStore.KitStoreWindow();
                sw.Show();
                return;
            }

            base.OnStartup(e);
            InitializeTraySession();

            // Start IPC server to receive --unlock/--takeown commands from other instances
            KitLugia.GUI.Services.UnlockIpcServer.Start();

            // Auto-start: reconcilia Registry Run + Task Scheduler com o executável atual.
            // Regressão v2.0.69 (commit 6f70c45): esta chamada foi removida de App.OnStartup
            // e ficou só dentro do MainWindow, atrás de IsTrayEnabledStatic() — se o tray
            // não inicializasse ou a preferência antiga IsTrayEnabled estivesse 0, o
            // auto-start nunca era garantido. Mantido aqui, uma única vez por arranque,
            // antes de qualquer inicialização pesada da janela.
            _ = Task.Run(() => KitLugia.GUI.Services.TrayIconService.EnsureAutoStartMethods());

            // Sempre verifica .NET Desktop Runtime e oferece instalação direta (sem abrir site) — prompt inline
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!KitLugia.GUI.Services.DotNetDirectInstaller.IsDesktopRuntimeInstalled("10") &&
                        !KitLugia.GUI.Services.DotNetDirectInstaller.IsDesktopRuntimeInstalled("8"))
                    {
                        // InvokeAsync(Func<Task>) retorna uma operação cujo resultado
                        // também é uma Task. Aguardar só a operação externa deixa a
                        // instalação em andamento sem observação pelo chamador.
                        Task installTask = await Dispatcher.InvokeAsync(
                            () => KitLugia.GUI.Services.DotNetDirectInstaller.PromptAndInstallDirectAsync());
                        await installTask;
                    }
                }
                catch (Exception ex)
                {
                    KitLugia.Core.Logger.LogError("Startup .NET Runtime check", ex.ToString());
                }
            });

            _ = Task.Run(() =>
            {
                KitLugia.Core.SystemTweaks.RefreshContextMenuPathsIfNeeded();
                // Consolida as DUAS chaves de Take Ownership numa só ("Take Ownership
                // Super" era registrada à parte e o Explorer listava as duas opções).
                KitLugia.Core.SystemTweaks.ConsolidateTakeOwnershipMenu();
                // Recria os itens de menu de contexto ativos com a configuração MAIS
                // recente (path do exe, comandos, ícones) — "recoloca" os menus no startup
                KitLugia.Core.SystemTweaks.ReapplyContextMenuPrefs();
            });

            // No modo --tray, a sessao inicia sem construir a arvore visual WPF.
            if (!StartMinimized) EnsureMainWindow(show: true);
            else KitLugia.Core.Logger.Log("[LIFECYCLE] Startup --tray: MainWindow nao foi construida.");
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _trayHealthTimer?.Stop(); _trayHealthTimer = null; } catch { }
            try { _showWindowCts?.Cancel(); } catch { }
            try { _showWindowEvent?.Dispose(); _showWindowEvent = null; } catch { }
            try { _showWindowCts?.Dispose(); _showWindowCts = null; } catch { }
            try { KitLugia.GUI.Services.UnlockIpcServer.Stop(); } catch { }
            try { TrayService?.SaveProcessLimits(); } catch { }
            try { TrayService?.Dispose(); } catch (Exception ex) { KitLugia.Core.Logger.LogError("App.TrayDispose", ex.ToString()); }
            TrayService = null;
            try { KitLugia.GUI.Services.AggressiveMemoryCleaner.StopIntelligentMonitoring(); } catch { }
            base.OnExit(e);
        }

        private async void OpenForceStopUnlock(string path)
        {
            // Wait for MainWindow to initialize
            await Task.Delay(500);

            // Navigate within the Kit to ForceStopUnlock page with path
            if (Current.MainWindow is KitLugia.GUI.MainWindow mw)
            {
                mw.NavigateToUnlock(path);
            }
        }

        private async Task RunAutoUpdateAsync()
        {
            try
            {
                KitLugia.Core.Logger.Log("🔄 Modo auto-update ativado");

                // Verifica se há atualização
                var hasUpdate = await KitLugia.Core.GitHubUpdater.CheckForUpdatesAsync();
                if (!hasUpdate)
                {
                    KitLugia.Core.Logger.Log("✅ KitLugia já está atualizado!");
                    Current.Shutdown();
                    return;
                }

                KitLugia.Core.Logger.Log("🔄 Baixando e instalando atualização...");
                var success = await KitLugia.Core.GitHubUpdater.DownloadAndInstallUpdateAsync(visible: true);
                if (success)
                {
                    KitLugia.Core.Logger.Log("🚀 Updater lançado! Fechando...");
                    await Task.Delay(2000);
                }
                else
                {
                    KitLugia.Core.Logger.Log("❌ Falha na atualização");
                    await Task.Delay(5000);
                }
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"❌ Erro: {ex.Message}");
            }
            Current.Shutdown();
        }
    }
}
