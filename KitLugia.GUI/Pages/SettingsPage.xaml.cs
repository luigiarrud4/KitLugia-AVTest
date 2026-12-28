using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using System.Windows;
using System.Windows.Controls;
using KitLugia.Core;
using KitLugia.GUI.Helpers;
using KitLugia.GUI.Services;
using Task = System.Threading.Tasks.Task;
using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    public partial class SettingsPage : Page
    {
        //  CORRE?fO: Usar LocalApplicationData em vez de ApplicationData (Roaming)
        // LocalApplicationData não depende de Roaming e é mais seguro
        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia",
            "settings.json");
        
        private const string AutoStartRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "KitLugia";

        private bool _isSavingSettings;
        private bool _savePending;
        private bool _isLoadingSettings;
        private bool _loadCompleted;

        private void RejectIfLoading(System.Windows.Controls.Primitives.ToggleButton control)
        {
            control.IsChecked = !(control.IsChecked == true);
            if (Application.Current.MainWindow is MainWindow loadingWindow)
                loadingWindow.ShowError("CONFIGURAÇÕES", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        public SettingsPage()
        {
            InitializeComponent();
            AddToggleEvents();
            _ = LoadSettingsAsync();

            // 🧹 LIMPEZA: Liberar recursos ao sair da página
            this.Unloaded += SettingsPage_Unloaded;

        }

        // 📁 CORREÇÃO: Cleanup público para ser chamado via reflection pelo MainWindow
        public void Cleanup()
        {
            SaveSettings();
            ToggleStartup.Click -= ToggleStartup_ClickHandler;
            ToggleNotifications.Click -= OnToggleNotifications;
            ToggleVerboseLogging.Click -= OnToggleVerboseLogging;
            ToggleRAMMonitor.Click -= OnToggleRAMMonitor;
            ToggleGameBoost.Click -= OnToggleGameBoost;
            ToggleTurboBoot.Click -= OnToggleTurboBoot;
            ToggleTurboShutdown.Click -= OnToggleTurboShutdown;
            ToggleStandbyClean.Click -= OnToggleStandbyClean;
            ToggleAudioAntiStutter.Click -= OnToggleAudioAntiStutter;
            ToggleExplorerAutoTurbo.Click -= OnToggleExplorerAutoTurbo;
            ToggleDownloadBoost.Click -= OnToggleDownloadBoost;
            ToggleRamAlerts.Click -= OnToggleRamAlerts;
            ToggleCpuAlerts.Click -= OnToggleCpuAlerts;
            ToggleUnresponsiveAlerts.Click -= OnToggleUnresponsiveAlerts;
            ToggleIntroAnimation.Click -= OnToggleIntroAnimation;
            ToggleRestorePoint.Click -= OnSaveOnlyToggle;
            ToggleAskRestorePoint.Click -= OnSaveOnlyToggle;
            IntroDurationSlider.ValueChanged -= OnIntroDurationSlider_ValueChanged;
            ToggleUnloadUiAfterClose.Click -= OnToggleUnloadUiAfterClose;
            CmbUnloadUiDelay.SelectionChanged -= CmbUnloadUiDelay_SelectionChanged;
            this.Unloaded -= SettingsPage_Unloaded;

            // 🧹 LIMPEZA: Limpa DataContext para liberar bindings
            this.DataContext = null;

            // 🧹 LIMPEZA: Força GC para liberar memória imediatamente

            // 🧹 LIMPEZA: Força Windows a liberar Working Set (reduz RAM no Task Manager)
        }

        private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }
        
        private void AddToggleEvents()
        {
            // Adicionar eventos para salvar automaticamente ao mudar
            ToggleStartup.Click += ToggleStartup_ClickHandler;
            ToggleNotifications.Click += OnToggleNotifications;
            ToggleVerboseLogging.Click += OnToggleVerboseLogging;

            ToggleRAMMonitor.Click += OnToggleRAMMonitor;
            ToggleGameBoost.Click += OnToggleGameBoost;
            ToggleTurboBoot.Click += OnToggleTurboBoot;
            ToggleTurboShutdown.Click += OnToggleTurboShutdown;
            ToggleStandbyClean.Click += OnToggleStandbyClean;
            ToggleAudioAntiStutter.Click += OnToggleAudioAntiStutter;
            ToggleExplorerAutoTurbo.Click += OnToggleExplorerAutoTurbo;
            ToggleDownloadBoost.Click += OnToggleDownloadBoost;
            ToggleRamAlerts.Click += OnToggleRamAlerts;
            ToggleCpuAlerts.Click += OnToggleCpuAlerts;
            ToggleUnresponsiveAlerts.Click += OnToggleUnresponsiveAlerts;

            // Estes dois NAO tinham nenhum evento: o valor era lido na carga e
            // gravado no SaveSettings, mas nada disparava o SaveSettings ao
            // clicar. Desmarcava, saia da pagina e a preferencia nao persistia
            // (so voltava a ser gravada por acaso, ao mexer em outro toggle).
            ToggleRestorePoint.Click += OnSaveOnlyToggle;
            ToggleAskRestorePoint.Click += OnSaveOnlyToggle;

            // Intro Animation
            ToggleIntroAnimation.Click += OnToggleIntroAnimation;
            IntroDurationSlider.ValueChanged += OnIntroDurationSlider_ValueChanged;
            ToggleUnloadUiAfterClose.Click += OnToggleUnloadUiAfterClose;
        }

        private void OnToggleUnloadUiAfterClose(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted || _isLoadingSettings) return;
            var tray = Tray;
            if (tray == null) return;
            tray.UnloadUiAfterClose = ToggleUnloadUiAfterClose.IsChecked == true;
            CmbUnloadUiDelay.IsEnabled = tray.UnloadUiAfterClose;
            tray.SaveSettings();
            Logger.Log($"[SETTINGS] Descarga temporizada da interface: {(tray.UnloadUiAfterClose ? "ativada" : "desativada")}, prazo={tray.UnloadUiDelayMinutes} min.");
        }

        private void CmbUnloadUiDelay_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loadCompleted || _isLoadingSettings || CmbUnloadUiDelay.SelectedValue == null) return;
            var tray = Tray;
            if (tray == null) return;
            if (int.TryParse(CmbUnloadUiDelay.SelectedValue.ToString(), out int minutes))
            {
                tray.UnloadUiDelayMinutes = Math.Clamp(minutes, 0, 60);
                tray.SaveSettings();
            }
        }

        private void ToggleStartup_ClickHandler(object s, RoutedEventArgs e) => _ = ToggleStartup_ClickAsync();

        private void GuardJsonToggle(object s)
        {
            if (!_loadCompleted || _isLoadingSettings)
            {
                if (s is System.Windows.Controls.Primitives.ToggleButton tb) RejectIfLoading(tb);
                return;
            }
            SaveSettings();
        }

        private void OnToggleNotifications(object s, RoutedEventArgs e) => GuardJsonToggle(s);

        /// <summary>Handler para toggles que so vivem no AppSettings (JSON).</summary>
        private void OnSaveOnlyToggle(object s, RoutedEventArgs e) => GuardJsonToggle(s);
        private void OnToggleVerboseLogging(object s, RoutedEventArgs e) => GuardJsonToggle(s);
        private void OnToggleRAMMonitor(object s, RoutedEventArgs e) => ToggleRAMMonitor_Click();
        private void OnToggleGameBoost(object s, RoutedEventArgs e) => ToggleGameBoost_Click();
        private void OnToggleTurboBoot(object s, RoutedEventArgs e) => ToggleTurboBoot_Click();
        private void OnToggleTurboShutdown(object s, RoutedEventArgs e) => ToggleTurboShutdown_Click();
        private void OnToggleStandbyClean(object s, RoutedEventArgs e) => ToggleStandbyClean_Click();
        private void OnToggleAudioAntiStutter(object s, RoutedEventArgs e) => ToggleAudioAntiStutter_Click();
        private void OnToggleIntroAnimation(object s, RoutedEventArgs e) => GuardJsonToggle(s);
        private void OnIntroDurationSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
        {
            IntroDurationText.Text = $"{IntroDurationSlider.Value:F1} segundos";
            GuardJsonToggle(s);
        }

        private async Task LoadSettingsAsync()
        {
            _isLoadingSettings = true;
            _loadCompleted = false;
            try
            {
                // Leituras de registro/servico (AutoStart, TurboBoot/Shutdown) rodam no worker.
                bool autoStartEnabled = false;
                bool turboBoot = false;
                bool turboShutdown = false;
                bool audioAutoRecover = false;
                var traySnapshot = Tray;
                await Task.Run(() =>
                {
                    autoStartEnabled = KitLugia.GUI.Services.TrayIconService.IsAutoStartEnabled();
                    audioAutoRecover = KitLugia.Core.TaskManager.AudioGlitchMonitor.Instance.AutoRecover;
                    if (traySnapshot != null)
                    {
                        turboBoot = traySnapshot.TurboBootEnabled;
                        turboShutdown = traySnapshot.TurboShutdownEnabled;
                    }
                });

                // [i] VERIFICAR AUTO-START REAL DO SISTEMA - usa novo método que verifica o caminho
                ToggleStartup.IsChecked = autoStartEnabled;

                //  CARREGAR ESTADO DOS MÓDULOS DO TRAYSERVICE
                // (X da janela sempre minimiza p/ o tray — CloseToTray forçado no Core, sem toggle)
                if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
                {
                    if (mainWindow.TrayService != null)
                    {
                        var tray = mainWindow.TrayService;

                        // Carregar todos os módulos do TrayService (ícone do tray é sempre visível — sem toggle)
                        ToggleUnloadUiAfterClose.IsChecked = tray.UnloadUiAfterClose;
                        CmbUnloadUiDelay.SelectedValue = Math.Clamp(tray.UnloadUiDelayMinutes, 0, 60).ToString();
                        CmbUnloadUiDelay.IsEnabled = tray.UnloadUiAfterClose;
                        ToggleGameBoost.IsChecked = tray.GamePriorityEnabled;
                        ToggleTurboBoot.IsChecked = turboBoot;
                        ToggleTurboShutdown.IsChecked = turboShutdown;
                        ToggleStandbyClean.IsChecked = tray.StandbyCleanEnabled;
                        // Fonte da verdade = o TrayIconService (igual Standby).
                        // Ler o JSON aqui fazia o checkbox discordar da pagina de RAM.
                        ToggleRAMMonitor.IsChecked = tray.AutoCleanEnabled;

                        // MONITORAMENTO AVANÇADO: todos estes são do TrayIconService
                        // e nao tinham NENHUMA tela — o usuario recebia alerta de
                        // RAM/CPU sem poder desligar nem ajustar o limite.
                        ToggleSmartAlerts.IsChecked = tray.EnableSmartAlerts;
                        ToggleRamAlerts.IsChecked = tray.EnableRamAlerts;
                        ToggleCpuAlerts.IsChecked = tray.EnableCpuAlerts;
                        ToggleUnresponsiveAlerts.IsChecked = tray.EnableUnresponsiveAlerts;
                        TxtHighRamThreshold.Text = tray.HighRamThresholdMB.ToString();
                        TxtHighCpuThreshold.Text = tray.HighCpuThresholdPercent.ToString("0");
                        ToggleAntiLeak.IsChecked = tray.MemoryLeakDetectionEnabled;
                        ToggleBehaviorAnalysis.IsChecked = tray.EnableBehaviorAnalysis;
                        ToggleFocusAssist.IsChecked = tray.FocusAssistEnabled;
                        ToggleDiskGuard.IsChecked = tray.DiskGuardEnabled;
                        TxtDiskGuardLimit.Text = tray.DiskGuardMaxPercent.ToString();
                        ToggleExplorerAutoTurbo.IsChecked = tray.ExplorerAutoTurbo;
                        ToggleDownloadBoost.IsChecked = tray.DownloadBoostEnabled;
                        UpdateThresholdStatus();
                    }
                }

                // ANTI-STUTTER DE ÁUDIO: fonte única é o próprio monitor (o TrayIconService
                // aplica o valor salvo no startup), então ler daqui mostra o estado REAL —
                // inclusive quando o checkbox do Gerenciador de Tarefas foi quem mexeu.
                ToggleAudioAntiStutter.IsChecked = audioAutoRecover;
                UpdateAudioStutterStatus();

                // Carregar configurações do arquivo em background
                AppSettings? settings = null;
                try
                {
                    if (File.Exists(ConfigPath))
                    {
                        string json = await Task.Run(() => File.ReadAllText(ConfigPath));
                        settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json);
                    }
                }
                catch { /* arquivo corrompido, usa defaults */ }

                if (settings != null)
                {
                    // X da janela sempre minimiza p/ o tray (CloseToTray forçado no Core)
                    ToggleNotifications.IsChecked = settings.ShowNotifications;
                    ToggleVerboseLogging.IsChecked = settings.VerboseLogging;
                    // ToggleRAMMonitor NAO e lido do JSON: a fonte da verdade e o
                    // TrayIconService.AutoCleanEnabled (lido acima). Este campo
                    // ficou no schema so por compatibilidade com instalacoes antigas.
                    ToggleDeveloperMode.IsChecked = settings.DeveloperMode;
                    ToggleIntroAnimation.IsChecked = settings.IntroAnimationEnabled;
                    IntroDurationSlider.Value = settings.IntroDuration;
                    IntroDurationText.Text = $"{settings.IntroDuration:F1} segundos";

                    ToggleRestorePoint.IsChecked = settings.CreateRestorePointBeforeUninstall;
                    ToggleAskRestorePoint.IsChecked = !settings.RememberRestorePointChoice;
                }
                else
                {
                    ToggleNotifications.IsChecked = true;
                    ToggleVerboseLogging.IsChecked = false;
                    // ToggleRAMMonitor: definido pelo TrayIconService (bloco acima)
                    ToggleDeveloperMode.IsChecked = false;
                    ToggleIntroAnimation.IsChecked = true;
                    IntroDurationSlider.Value = 3.0;
                    IntroDurationText.Text = "3.0 segundos";
                }
                _loadCompleted = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("SettingsPage.LoadSettings", $"Erro ao carregar: {ex.Message}");
            }
            finally
            {
                _isLoadingSettings = false;
                UpdateThresholdStatus();
            }
        }

        private async void SaveSettings()
        {
            if (!_loadCompleted || _isLoadingSettings) return;
            if (_isSavingSettings)
            {
                // Não descartar cliques rápidos: grava novamente o estado mais recente
                // assim que a escrita em andamento terminar.
                _savePending = true;
                return;
            }
            _isSavingSettings = true;
            try
            {
                do
                {
                    _savePending = false;
                    var settings = new AppSettings
                    {
                        StartWithWindows = ToggleStartup.IsChecked ?? false,
                        CloseToTray = true, // X sempre minimiza p/ o tray — opção removida
                        MinimizeToTray = true, // ícone do tray é sempre visível; opção de ocultar removida
                        IntroAnimationEnabled = ToggleIntroAnimation.IsChecked ?? true,
                        IntroDuration = IntroDurationSlider.Value,
                        ShowNotifications = ToggleNotifications.IsChecked ?? true,
                        VerboseLogging = ToggleVerboseLogging.IsChecked ?? false,
                        RAMMonitorEnabled = ToggleRAMMonitor.IsChecked ?? true,
                        DeveloperMode = ToggleDeveloperMode.IsChecked ?? false,
                        CreateRestorePointBeforeUninstall = ToggleRestorePoint.IsChecked ?? true,
                        RememberRestorePointChoice = !(ToggleAskRestorePoint.IsChecked ?? true)
                    };

                    string json = System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions
                    {
                        WriteIndented = true
                    });

                    await Task.Run(() =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                        File.WriteAllText(ConfigPath, json);
                    });

                    ApplySettings(settings);
                } while (_savePending);
            }
            catch (Exception ex)
            {
                Logger.LogError("SettingsPage.SaveSettings", $"Erro ao salvar: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("CONFIGURAÇÕES", $"Não foi possível salvar as preferências: {ex.Message}");
            }
            finally
            {
                _isSavingSettings = false;
            }
        }

        // Executa a apply/read em background, confirma o estado real e so então
        // sincroniza o controle; em caso de falha relê o estado sem deixar await
        // desprotegido escapar para o Dispatcher.
        private async Task ApplyVerifiedToggleAsync(
            System.Windows.Controls.Primitives.ToggleButton checkBox,
            bool requested,
            string nome,
            Func<TrayIconService?, bool?> applyAndVerify,
            Func<TrayIconService?, bool?> verify,
            System.Action? onSuccess = null)
        {
            if (!_loadCompleted || _isLoadingSettings)
            {
                RejectIfLoading(checkBox);
                return;
            }
            var tray = Tray; // capturado na thread de UI antes de qualquer worker
            checkBox.IsEnabled = false;
            try
            {
                bool? actual = await Task.Run(() => applyAndVerify(tray));
                if (!actual.HasValue) return;
                checkBox.IsChecked = actual.Value;
                if (actual.Value != requested)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("CONFIGURAÇÕES", $"Não foi possível confirmar a alteração de {nome}. O controle foi sincronizado com o estado real.");
                    return;
                }
                Logger.Log($"⚙️ {nome}: {(actual.Value ? "ativado" : "desativado")}");
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.LogError("SettingsPage.Toggle", $"{nome}: {ex.Message}");
                bool? actual = null;
                try { actual = await Task.Run(() => verify(tray)); }
                catch (Exception verifyEx) { Logger.LogWarning("SettingsPage.Toggle", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (actual.HasValue) checkBox.IsChecked = actual.Value;
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("CONFIGURAÇÕES", $"Não foi possível alterar {nome}: {ex.Message}");
            }
            finally { checkBox.IsEnabled = true; }
        }

        private void ApplySettings(AppSettings settings)
        {
            // Aplicar modo desenvolvedor
            DeveloperModeManager.IsDeveloperMode = settings.DeveloperMode;
            
            // Log detalhado: o Logger e usado pelo Guardian/verificacoes para logar cada passo
            Logger.VerboseCheckLogs = settings.VerboseLogging;

            // Notificacoes do kit (toasts) — lido pelo MainWindow.ShowNotification
            AppSettingsHelper.ShowNotifications = settings.ShowNotifications;
            
            // Notificar a MainWindow para atualizar visibilidade do menu de debug
            if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
            {
                mainWindow.UpdateDebugMenuVisibility(settings.DeveloperMode);
            }
        }

        #region Teste de Paginas

        private async void BtnTestPages_Click(object sender, RoutedEventArgs e)
        {
            BtnTestPages.IsEnabled = false;
            TxtTestStatus.Text = "Iniciando teste...";

            var pages = (PageType[])Enum.GetValues(typeof(PageType));

            for (int i = 0; i < pages.Length; i++)
            {
                TxtTestStatus.Text = $"Testando {i + 1}/{pages.Length}: {pages[i]}...";
                await Task.Delay(600);

                try
                {
                    NavigationHelper.NavigateTo(pages[i]);
                    await Task.Delay(300);
                }
                catch (Exception ex)
                {
                    TxtTestStatus.Text = $"CRASH em {pages[i]}: {ex.Message}";
                    Logger.LogError("TestPages", $"Crash em {pages[i]}: {ex}");
                    BtnTestPages.IsEnabled = true;
                    return;
                }
            }

            TxtTestStatus.Text = $"Teste concluído! {pages.Length} páginas OK.";
            BtnTestPages.IsEnabled = true;
        }

        #endregion

        #region Event Handlers

        private Task ToggleStartup_ClickAsync()
        {
            bool requested = ToggleStartup.IsChecked == true;
            return ApplyVerifiedToggleAsync(ToggleStartup, requested, "Auto-Start",
                _ =>
                {
                    KitLugia.GUI.Services.TrayIconService.SetAutoStart(requested);
                    return KitLugia.GUI.Services.TrayIconService.IsAutoStartEnabled();
                },
                _ => KitLugia.GUI.Services.TrayIconService.IsAutoStartEnabled());
        }

        private void ToggleGameBoost_Click()
        {
            bool requested = ToggleGameBoost.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleGameBoost, requested, "GameBoost",
                tray =>
                {
                    if (tray == null) return null;
                    tray.GamePriorityEnabled = requested;
                    tray.SaveSettings();
                    return tray.GamePriorityEnabled;
                },
                tray => tray?.GamePriorityEnabled);
        }

        private void ToggleTurboBoot_Click()
        {
            bool requested = ToggleTurboBoot.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleTurboBoot, requested, "Turbo Boot",
                tray =>
                {
                    if (tray == null) return null;
                    tray.TurboBootEnabled = requested;
                    tray.SaveSettings();
                    return tray.TurboBootEnabled;
                },
                tray => tray?.TurboBootEnabled);
        }

        private void ToggleTurboShutdown_Click()
        {
            bool requested = ToggleTurboShutdown.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleTurboShutdown, requested, "Turbo Shutdown",
                tray =>
                {
                    if (tray == null) return null;
                    // O setter do TrayIconService alterna o estado: so chama se diferente.
                    if (SystemTweaks.IsFastShutdownEnabled() != requested)
                        SystemTweaks.ToggleFastShutdown();
                    tray.SaveSettings();
                    return SystemTweaks.IsFastShutdownEnabled();
                },
                _ => SystemTweaks.IsFastShutdownEnabled());
        }

        /// <summary>
        /// Anti-stutter de áudio (recuperação automática do motor de áudio).
        /// Liga/desliga pelo serviço de bandeja para que a preferência valha ENTRE sessões
        /// e mantenha tudo em sincronia com o checkbox da aba Latência do Gerenciador de
        /// Tarefas — mesma chave de registro (TraySettings\AudioAntiStutter).
        /// </summary>
        private void ToggleAudioAntiStutter_Click()
        {
            bool ligado = ToggleAudioAntiStutter.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleAudioAntiStutter, ligado, "Anti-stutter de áudio",
                tray =>
                {
                    if (tray != null)
                    {
                        tray.SetAudioAntiStutter(ligado);
                    }
                    else
                    {
                        // Sem o serviço de bandeja (navegação isolada/teste): aplica só no monitor.
                        var mon = KitLugia.Core.TaskManager.AudioGlitchMonitor.Instance;
                        mon.AutoRecover = ligado;
                        if (ligado) { if (!mon.IsRunning) mon.Start(); }
                        else if (mon.IsRunning) mon.Stop();
                    }
                    return KitLugia.Core.TaskManager.AudioGlitchMonitor.Instance.AutoRecover;
                },
                _ => KitLugia.Core.TaskManager.AudioGlitchMonitor.Instance.AutoRecover,
                UpdateAudioStutterStatus);
        }

        /// <summary>Linha de estado honesta: diz se a escuta está mesmo rodando agora.</summary>
        private void UpdateAudioStutterStatus()
        {
            try
            {
                bool ligado = ToggleAudioAntiStutter.IsChecked == true;
                var mon = KitLugia.Core.TaskManager.AudioGlitchMonitor.Instance;

                string texto =
                    !ligado ? "Desligado: o Kit não toca no motor de áudio."
                    : mon.IsRunning ? "Ativo: escutando o áudio em segundo plano — se dois estalos confirmados ocorrerem em 90s, o motor é ressincronizado sozinho."
                    : "Ativo (salvo): a escuta não subiu agora — o Kit tenta de novo na próxima abertura.";

                TxtAudioStutterStatus.Text = texto;
                TxtAudioStutterStatus.Foreground = ligado
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7C, 0xFC, 0x00))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
            }
            catch { }
        }

        private void ToggleRAMMonitor_Click()
        {
            // O interruptor REAL do monitoramento/limpeza automatica e o
            // TrayIconService.AutoCleanEnabled (o mesmo que a pagina de RAM usa).
            // Antes este toggle so gravava RAMMonitorEnabled no JSON e nada lia
            // esse campo: ligava/desligava e nao acontecia NADA.
            bool on = ToggleRAMMonitor.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleRAMMonitor, on, "Monitoramento de RAM",
                tray =>
                {
                    if (tray == null) return null;
                    tray.AutoCleanEnabled = on;
                    tray.SaveSettings();
                    return tray.AutoCleanEnabled;
                },
                tray => tray?.AutoCleanEnabled,
                () => SaveSettings()); // mantem o JSON antigo em dia (compatibilidade)
        }

        #region Monitoramento avancado

        private TrayIconService? Tray => (System.Windows.Application.Current.MainWindow as MainWindow)?.TrayService;

        private void OnToggleSmartAlerts(object s, RoutedEventArgs e) => ComTray(ToggleSmartAlerts, t => t.EnableSmartAlerts = ToggleSmartAlerts.IsChecked == true, t => t.EnableSmartAlerts, "Alertas inteligentes");
        private void OnToggleRamAlerts(object s, RoutedEventArgs e) => ComTray(ToggleRamAlerts, t => t.EnableRamAlerts = ToggleRamAlerts.IsChecked == true, t => t.EnableRamAlerts, "Alerta de RAM");
        private void OnToggleCpuAlerts(object s, RoutedEventArgs e) => ComTray(ToggleCpuAlerts, t => t.EnableCpuAlerts = ToggleCpuAlerts.IsChecked == true, t => t.EnableCpuAlerts, "Alerta de CPU");
        private void OnToggleUnresponsiveAlerts(object s, RoutedEventArgs e) => ComTray(ToggleUnresponsiveAlerts, t => t.EnableUnresponsiveAlerts = ToggleUnresponsiveAlerts.IsChecked == true, t => t.EnableUnresponsiveAlerts, "Alerta de processo não responsivo");
        // Ligados via Checked/Unchecked no XAML: reverter IsChecked aqui dispararia o evento oposto.
        private void OnToggleAntiLeak(object s, RoutedEventArgs e)
        {
            if (!_loadCompleted || _isLoadingSettings) return;
            ComTray(ToggleAntiLeak, t => t.MemoryLeakDetectionEnabled = ToggleAntiLeak.IsChecked == true, t => t.MemoryLeakDetectionEnabled, "Deteccao de vazamento");
        }
        private void OnToggleBehaviorAnalysis(object s, RoutedEventArgs e) => ComTray(ToggleBehaviorAnalysis, t => t.EnableBehaviorAnalysis = ToggleBehaviorAnalysis.IsChecked == true, t => t.EnableBehaviorAnalysis, "Analise de comportamento");
        private void OnToggleFocusAssist(object s, RoutedEventArgs e)
        {
            if (!_loadCompleted || _isLoadingSettings) return;
            ComTray(ToggleFocusAssist, t => t.FocusAssistEnabled = ToggleFocusAssist.IsChecked == true, t => t.FocusAssistEnabled, "Assistencia de foco");
        }
        private void OnToggleDiskGuard(object s, RoutedEventArgs e) => ComTray(ToggleDiskGuard, t => t.DiskGuardEnabled = ToggleDiskGuard.IsChecked == true, t => t.DiskGuardEnabled, "Proteção de disco");

        private void OnToggleExplorerAutoTurbo(object s, RoutedEventArgs e) => ComTray(ToggleExplorerAutoTurbo, t => t.ExplorerAutoTurbo = ToggleExplorerAutoTurbo.IsChecked == true, t => t.ExplorerAutoTurbo, "Turbo Explorer automático");
        private void OnToggleDownloadBoost(object s, RoutedEventArgs e) => ComTray(ToggleDownloadBoost, t => t.DownloadBoostEnabled = ToggleDownloadBoost.IsChecked == true, t => t.DownloadBoostEnabled, "Download Boost");

        private void OpenSettingsArea_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button button || button.Tag is not string pageName ||
                !Enum.TryParse(pageName, ignoreCase: true, out PageType pageType))
                return;

            if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
                mainWindow.NavigateToPage(pageType);
        }

        private void ComTray(System.Windows.Controls.Primitives.ToggleButton chk,
                             Func<TrayIconService, bool> aplicar,
                             Func<TrayIconService, bool> ler,
                             string nome)
        {
            bool requested = chk.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(chk, requested, nome,
                tray =>
                {
                    if (tray == null) return null;
                    bool actual = aplicar(tray);
                    tray.SaveSettings();
                    return actual;
                },
                tray => tray != null ? ler(tray) : null,
                UpdateThresholdStatus);
        }

        // Campos numericos com o mesmo conforto da barra de busca: seleciona o valor
        // inteiro ao focar (digitar ja substitui) e Enter confirma movendo o foco
        // (o commit continua no LostFocus, que valida e salva).
        private void NumberBox_GotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBox tb)
                tb.SelectAll();
        }

        private void NumberBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            if (sender is System.Windows.Controls.TextBox tb)
                tb.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
            e.Handled = true;
        }

        private void TxtHighRamThreshold_LostFocus(object sender, RoutedEventArgs e)
        {
            // A propriedade ja trava em 512 MB (setter) — aqui so evitamos
            // digitar letra e receber exception do int.Parse.
            var t = sender as System.Windows.Controls.TextBox;
            if (t == null) return;
            if (!long.TryParse(t.Text, out long mb) || mb < 512) { t.Text = Tray?.HighRamThresholdMB.ToString() ?? "2048"; return; }
            var tray = Tray;
            if (tray == null) return;
            tray.HighRamThresholdMB = mb;
            tray.SaveSettings();
            t.Text = tray.HighRamThresholdMB.ToString();
            UpdateThresholdStatus();
        }

        private void TxtHighCpuThreshold_LostFocus(object sender, RoutedEventArgs e)
        {
            var t = sender as System.Windows.Controls.TextBox;
            if (t == null) return;
            if (!double.TryParse(t.Text.Replace(',', '.'), out double pc) || pc < 10 || pc > 100)
            { t.Text = Tray?.HighCpuThresholdPercent.ToString("0") ?? "80"; return; }
            var tray = Tray;
            if (tray == null) return;
            tray.HighCpuThresholdPercent = pc;
            tray.SaveSettings();
            t.Text = tray.HighCpuThresholdPercent.ToString("0");
            UpdateThresholdStatus();
        }

        private void UpdateThresholdStatus()
        {
            var tray = Tray;
            if (tray == null) return;
            var on = tray.EnableSmartAlerts;
            bool ramOn = on && tray.EnableRamAlerts;
            bool cpuOn = on && tray.EnableCpuAlerts;

            // O bloco inteiro escurece junto quando "Alertas inteligentes" esta desligado.
            // A dica "desligados enquanto..." aponta qual chave liga as 3 opcoes do grupo.
            if (AlertTypesGroup != null) AlertTypesGroup.Opacity = on ? 1.0 : 0.55;
            if (TxtAlertTypesHint != null) TxtAlertTypesHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            ToggleRamAlerts.IsEnabled = on;
            ToggleCpuAlerts.IsEnabled = on;
            ToggleUnresponsiveAlerts.IsEnabled = on;

            // Limiar aparece logo abaixo do toggle que o ativa e SOMENTE quando aquele
            // alerta esta ligado (nao polui a tela quando desligado).
            if (PanelRamThreshold != null) PanelRamThreshold.Visibility = ramOn ? Visibility.Visible : Visibility.Collapsed;
            if (PanelCpuThreshold != null) PanelCpuThreshold.Visibility = cpuOn ? Visibility.Visible : Visibility.Collapsed;
            TxtHighRamThreshold.IsEnabled = ramOn;
            TxtHighCpuThreshold.IsEnabled = cpuOn;
            UpdateDiskGuardStatus();
        }

        private void UpdateDiskGuardStatus()
        {
            var tray = Tray;
            if (tray == null) return;
            bool on = tray.DiskGuardEnabled;
            TxtDiskGuardLimit.IsEnabled = on;
            TxtDiskGuardLimit.Opacity = on ? 1.0 : 0.45;
            TxtDiskGuardStatus.Text = on
                ? $"Processos acima do normal ficam limitados a {tray.DiskGuardMaxPercent}% do disco (10–90%)."
                : "Desligado: nenhum processo é limitado. O teto fica guardado.";
        }

        private void TxtDiskGuardLimit_LostFocus(object sender, RoutedEventArgs e)
        {
            var t = sender as System.Windows.Controls.TextBox;
            if (t == null) return;
            if (!int.TryParse(t.Text, out int pct) || pct < 10 || pct > 90)
            {
                t.Text = (Tray?.DiskGuardMaxPercent ?? 50).ToString();
                return;
            }
            var tray = Tray;
            if (tray == null) return;
            tray.DiskGuardMaxPercent = pct;
            tray.SaveSettings();
            t.Text = tray.DiskGuardMaxPercent.ToString();
            UpdateDiskGuardStatus();
        }

        #endregion

        private void ToggleStandbyClean_Click()
        {
            bool requested = ToggleStandbyClean.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ToggleStandbyClean, requested, "Standby Clean",
                tray =>
                {
                    if (tray == null) return null;
                    tray.StandbyCleanEnabled = requested;
                    tray.SaveSettings();
                    return tray.StandbyCleanEnabled;
                },
                tray => tray?.StandbyCleanEnabled);
        }

        private void ToggleDeveloperMode_Checked(object sender, RoutedEventArgs e)
        {
            // Load atribui IsChecked programaticamente; reverter aqui dispararia o evento oposto.
            if (!_loadCompleted || _isLoadingSettings) return;
            Logger.Log("✔ Modo Desenvolvedor ATIVADO");
            SaveSettings();
            
            // Mostrar mensagem
            if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
            {
                mainWindow.ShowSuccess("✔ Modo Desenvolvedor", "Menu de debug agora visível. Reinicie para aplicar todas as mudanças.");
            }
        }

        private void ToggleDeveloperMode_Unchecked(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted || _isLoadingSettings) return;
            Logger.Log("ℹ Modo Desenvolvedor DESATIVADO");
            SaveSettings();
            
            if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
            {
                mainWindow.ShowInfo("ℹ Modo Normal", "Menu de debug oculto.");
            }
        }

        #endregion
    }

    #region Classes de Suporte

    public class AppSettings
    {
        // Inicialização
        public bool StartWithWindows { get; set; }
        public bool CloseToTray { get; set; } = true;
        public bool MinimizeToTray { get; set; } = true;
        public bool IntroAnimationEnabled { get; set; } = true;
        public double IntroDuration { get; set; } = 3.0;

        // Sistema
        public bool ShowNotifications { get; set; } = true;
        public bool VerboseLogging { get; set; }

        // Módulos do Kit (apenas RAMMonitor, os demais são gerenciados pelo TrayService)
        public bool RAMMonitorEnabled { get; set; } = true;

        // Desenvolvedor
        public bool DeveloperMode { get; set; }

        // Desinstalação (Revo-like restore point prompt)
        public bool CreateRestorePointBeforeUninstall { get; set; } = true;
        public bool RememberRestorePointChoice { get; set; }
    }

    public static class AppSettingsHelper
    {
        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia", "settings.json");

        private static bool? _showNotifications;

        /// <summary>
        /// Preferencia "Mostrar notificacoes" com cache: le do disco na 1a consulta
        /// (sem I/O no construtor do MainWindow) e e atualizada pelo SettingsPage.
        /// </summary>
        public static bool ShowNotifications
        {
            get => _showNotifications ??= Load().ShowNotifications;
            set => _showNotifications = value;
        }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath);
                    return System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            return new AppSettings();
        }

        public static void Save(AppSettings settings)
        {
            try
            {
                string json = System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true
                });
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                File.WriteAllText(ConfigPath, json);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }
    }

    /// <summary>
    /// Gerenciador do Modo Desenvolvedor
    /// </summary>
    public static class DeveloperModeManager
    {
        public static bool IsDeveloperMode { get; set; }
        
        public static event EventHandler? DeveloperModeChanged;
        
        public static void Toggle()
        {
            IsDeveloperMode = !IsDeveloperMode;
            DeveloperModeChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    #endregion
}
