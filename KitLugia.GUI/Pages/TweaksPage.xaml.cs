using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Threading.Tasks;
using KitLugia.Core;
using KitLugia.GUI.Services;
using Microsoft.Win32;

// Resolve ambiguidade da Cor
using Color = System.Windows.Media.Color;
using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    public partial class TweaksPage : Page
    {
        // true somente depois que a 1a leitura da pagina terminou: os handlers usam este
        // flag para ignorar cliques durante a carga (operacoes em andamento NAO bloqueiam
        // outros toggles, cada handler desabilita apenas o proprio controle).
        private bool _loadCompleted;
        private readonly SolidColorBrush _colorActive = new SolidColorBrush(Color.FromRgb(108, 203, 95));
        private readonly SolidColorBrush _colorDefault = new SolidColorBrush(Color.FromRgb(150, 150, 150));
        private readonly SolidColorBrush _colorSlideActive = new SolidColorBrush(Color.FromRgb(255, 170, 0)); // Amarelo Escuro para SLIDE

        public TweaksPage()
        {
            InitializeComponent();

            this.Loaded += TweaksPage_Loaded;
            this.Unloaded += TweaksPage_Unloaded;
        }

        private bool _isPageLoaded;
        private List<SystemTweaks.GpuInfo> _vramGpus = new();
        private double _vramTotalRamGb;
        private int _vramRecommendedMb;
        private bool _buildingVramSelector;

        // Nomeado (e nao lambda): a convencao exige poder remover o handler no Cleanup.
        private void TweaksPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isPageLoaded = true;
            _ = LoadCurrentStatus();
        }


        public void Cleanup()
        {
            // A página pode ser reutilizada pelo Frame ao navegar e voltar.
            // Manter os handlers permite uma nova leitura dos estados no Loaded.
            this.DataContext = null;
        }

        private void TweaksPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _isPageLoaded = false;
            Cleanup();
        }

        private async Task LoadCurrentStatus()
        {
            _loadCompleted = false;
            bool loadSucceeded = false;
            try
            {
            await Task.Run(() =>
            {
                // ========== LER TODOS OS REGISTROS NA THREAD DE BACKGROUND ==========
                bool gamesOptimized = SystemTweaks.IsGamingOptimized();
                bool mpoDisabled = SystemTweaks.IsMpoDisabled();
                bool vbsEnabledInSystem = SystemTweaks.IsVbsEnabled();
                bool bingDisabled = SystemTweaks.IsBingDisabled();
                bool memoryUsageEnabled = SystemTweaks.IsMemoryUsageEnabled();
                bool timerOptimized = SystemTweaks.IsTimerResolutionOptimized();
                bool slideInput = SystemTweaks.IsInputLatencyOptimized();
                bool slideUsb = SystemTweaks.IsUsbPowerSavingDisabled();
                bool slideGaming = SystemTweaks.IsGamingLatencyOptimized();
                bool pciePowerDisabled = SystemTweaks.IsPcieLinkStatePowerManagementDisabled();
                bool timeoutDisabled = SystemTweaks.IsHardDiskDisplayTimeoutDisabled();

                bool smartScreenSystemDisabled = IsSmartScreenSystemDisabled();
                bool smartScreenExplorerDisabled = IsSmartScreenExplorerDisabled();
                bool diagTrackOff = SystemTweaks.IsServiceDisabled("DiagTrack");
                bool wapPushOff = SystemTweaks.IsServiceDisabled("dmwappushservice");
                bool werOff = SystemTweaks.IsServiceDisabled("WerSvc");
                bool pcaOffService = SystemTweaks.IsServiceDisabled("PcaSvc");
                bool telTasksCountsOk = SystemTweaks.TryGetTelemetryTaskCounts(out int telTaskTotal, out int telTaskEnabled, out _);
                bool telTasksOff = telTasksCountsOk && telTaskEnabled == 0;
                bool telTasksPartial = telTasksCountsOk && telTaskEnabled > 0 && telTaskEnabled < telTaskTotal;

                bool backgroundApps = SystemTweaks.IsBackgroundAppsDisabled();
                bool ndu = SystemTweaks.IsNDUDisabled();
                bool serviceStartup = SystemTweaks.IsServiceStartupOptimized();
                bool noAutoReboot = SystemTweaks.IsNoAutoRebootEnabled();
                bool diagnosticServices = SystemTweaks.IsDiagnosticServicesDisabled();
                bool powerThrottling = SystemTweaks.IsPowerThrottlingDisabled();
                bool gdiScaling = SystemTweaks.IsGdiScalingDisabled();

                bool l2CacheSet = SystemTweaks.IsSecondLevelDataCacheSet();
                bool rmCacheLocSet = SystemTweaks.IsRmCacheLocSet();
                bool nagleDisabled = SystemTweaks.IsNagleAlgorithmDisabled();
                bool coreParkingDisabled = SystemTweaks.IsCoreParkingDisabled();
                var cpuInfo = SystemTweaks.GetCpuInfo();
                var cacheVal = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "SecondLevelDataCache", 0);
                int cacheKb = cacheVal != null ? Convert.ToInt32(cacheVal) : 0;
                var gpuNames = SystemTweaks.GetAllGpuNames();
                var gpuInfos = SystemTweaks.GetAllGpuInfo();
                double totalRamGb = SystemUtils.GetTotalSystemRamGB();
                int recommendedVramMb = SystemTweaks.GetRecommendedVramMb(totalRamGb);
                var nvmeDrives = SystemTweaks.DetectNvMeDrives();

                bool frameQueue = SystemTweaks.IsFrameQueueModeSet();
                bool preemption = SystemTweaks.IsPreemptionEnabled();
                bool gpuIdle = SystemTweaks.IsGpuIdleDisabled();
                bool powerLatency = SystemTweaks.IsGpuPowerLatencySet();

                bool hags = SystemTweaks.IsHagsEnabled();
                bool tdr = SystemTweaks.IsTdrDelayIncreased();
                bool ioLock = SystemTweaks.IsIoPageLockLimitSet();
                bool inputQueue = SystemTweaks.IsInputQueueSizeIncreased();
                bool powerMizer = SystemTweaks.IsNvidiaPowerMizerMaxPerformance();
                bool nvmeLatency = SystemTweaks.IsNvMeLatencyOptimized();
                bool dpcLatency = SystemTweaks.IsGpuDpcLatencyLow();
                bool memPriority = SystemTweaks.IsMemoryPrioritizationDse();

                bool startupDelay = SystemTweaks.IsStartupDelayOptimized();
                bool fastStartup = SystemTweaks.IsFastStartupDisabled();
                bool bootMenu = SystemTweaks.IsBootMenuTimeoutZero();
                bool numLock = SystemTweaks.IsNumLockOnStartupEnabled();

                bool waitToKillService = SystemTweaks.IsWaitToKillServiceOptimized();
                bool quickAppKill = SystemTweaks.IsQuickAppKillApplied();
                bool clearPageFile = SystemTweaks.IsClearPageFileDisabled();
                bool verboseStatus = SystemTweaks.IsVerboseStatusEnabled();

                bool menuDelay = SystemTweaks.IsMenuShowDelayOptimized();
                bool visualFX = SystemTweaks.IsVisualFXOptimized();
                int explorerLaunchTo = SystemTweaks.GetExplorerLaunchToIndex();
                bool iconCache = SystemTweaks.IsIconCacheIncreased();
                bool pca = SystemTweaks.IsPCADisabled();
                bool explorerThumbnailsDisabled = SystemTweaks.IsExplorerThumbnailsDisabled();
                bool thumbnailCacheDisabled = SystemTweaks.IsThumbnailCacheDisabled();
                bool explorerFolderDiscoveryDisabled = SystemTweaks.IsExplorerFolderDiscoveryDisabled();
                bool explorerHealthDirty = explorerThumbnailsDisabled || thumbnailCacheDisabled || explorerFolderDiscoveryDisabled;
                string explorerHealthCauses = string.Join("; ", new[]
                {
                    explorerThumbnailsDisabled ? "miniaturas desligadas" : null,
                    thumbnailCacheDisabled ? "cache de miniaturas desligado" : null,
                    explorerFolderDiscoveryDisabled ? "agrupamento por data desligado" : null
                }.Where(value => value != null));

                // Top Achados 2025
                bool sleepStudy = SystemTweaks.IsSleepStudyDisabled();
                bool ntfsPerf = SystemTweaks.IsNtfsOptimized();
                bool fthOff = SystemTweaks.IsFthDisabled();
                bool recallAI = SystemTweaks.IsWindowsAIAnalysisDisabled();
                bool deliveryOpt = SystemTweaks.IsDeliveryOptimizationRestricted();
                bool activityFeed = SystemTweaks.IsActivityFeedDisabled();
                bool launchTrack = SystemTweaks.IsAppLaunchTrackingDisabled();
                bool speech = SystemTweaks.IsOnlineSpeechRecognitionDisabled();
                bool lockCam = SystemTweaks.IsLockScreenCameraDisabled();
                bool perfTrack = SystemTweaks.IsPerfTrackDisabled();
                bool experiment = SystemTweaks.IsExperimentationDisabled();
                bool rsop = SystemTweaks.IsRsopLoggingDisabled();
                bool wmp = SystemTweaks.IsWmpTelemetryDisabled();
                bool maintenance = SystemTweaks.IsAutomaticMaintenanceConfigured();
                bool storageSense = SystemTweaks.IsStorageSenseDisabled();
                bool reservedStorage = SystemTweaks.IsReservedStorageDisabled();

                // ========== ATUALIZAR UI NA THREAD PRINCIPAL ==========
                Dispatcher.Invoke(() =>
                {
                    if (!_isPageLoaded) return;

                    ChkMaintainTweaks.IsChecked = TweakRegistry.IsMaintained();

                    ChkGameMode.IsChecked = gamesOptimized;
                    UpdateLabel(StatusGame, gamesOptimized, "Game Mode ON", "Padrão");

                    ChkMPO.IsChecked = mpoDisabled;
                    UpdateLabel(StatusMPO, mpoDisabled, "Corrigido (OFF)", "Padrão (ON)");

                    ChkVBS.IsChecked = !vbsEnabledInSystem;
                    StatusVBS.Text = vbsEnabledInSystem ? "Padrão (Seguro)" : "⚡ Max FPS";
                    StatusVBS.Foreground = vbsEnabledInSystem ? _colorDefault : _colorActive;

                    ChkBing.IsChecked = bingDisabled;
                    UpdateLabel(StatusBing, bingDisabled, "Limpo", "Padrão");

                    ChkMemoryUsage.IsChecked = memoryUsageEnabled;
                    UpdateLabel(StatusMemoryUsage, memoryUsageEnabled, "Otimizado", "Padrão");

                    ChkTimer.IsChecked = timerOptimized;
                UpdateLabel(StatusTimer, timerOptimized, "Solicitado (1 ms)", "Padrão");

                    // SmartScreen
                    UpdateLabel(StatusSmartScreenSystem, smartScreenSystemDisabled, "Desativado", "Ativo");
                    ChkSmartScreenSystem.IsChecked = smartScreenSystemDisabled;

                    UpdateLabel(StatusSmartScreenExplorer, smartScreenExplorerDisabled, "Desativado", "Ativo");
                    ChkSmartScreenExplorer.IsChecked = smartScreenExplorerDisabled;

                    // Telemetria e relatórios
                    UpdateLabel(StatusDiagTrackSvc, diagTrackOff, "Desativado", "Ativo");
                    ChkDiagTrackSvc.IsChecked = diagTrackOff;

                    UpdateLabel(StatusDmwappushSvc, wapPushOff, "Desativado", "Ativo");
                    ChkDmwappushSvc.IsChecked = wapPushOff;

                    UpdateLabel(StatusWerSvc, werOff, "Desativado", "Ativo");
                    ChkWerSvc.IsChecked = werOff;

                    UpdateLabel(StatusPcaSvc, pcaOffService, "Desativado", "Ativo");
                    ChkPcaSvc.IsChecked = pcaOffService;

                    if (telTasksPartial)
                    {
                        ChkTelemetryTasks.IsChecked = true;
                        StatusTelemetryTasks.Text = $"Parcial ({telTaskTotal - telTaskEnabled}/{telTaskTotal})";
                        StatusTelemetryTasks.Foreground = _colorSlideActive;
                    }
                    else
                    {
                        UpdateLabel(StatusTelemetryTasks, telTasksOff, "Desativadas", "Ativas");
                        ChkTelemetryTasks.IsChecked = telTasksOff;
                    }

                    ChkBackgroundApps.IsChecked = backgroundApps;
                    UpdateLabel(StatusBackgroundApps, backgroundApps, "Desativado", "Padrão");

                    ChkNDU.IsChecked = ndu;
                    UpdateLabel(StatusNDU, ndu, "Desativado", "Padrão");

                    ChkServiceStartup.IsChecked = serviceStartup;
                    UpdateLabel(StatusServiceStartup, serviceStartup, "Otimizado", "Padrão");

                    ChkNoAutoReboot.IsChecked = noAutoReboot;
                    UpdateLabel(StatusNoAutoReboot, noAutoReboot, "Ativado", "Padrão");

                    ChkDiagnosticServices.IsChecked = diagnosticServices;
                    UpdateLabel(StatusDiagnosticServices, diagnosticServices, "Desativado", "Padrão");

                    ChkPowerThrottling.IsChecked = powerThrottling;
                    UpdateLabel(StatusPowerThrottling, powerThrottling, "Desativado", "Padrão");

                    ChkGdiScaling.IsChecked = gdiScaling;
                    UpdateLabel(StatusGdiScaling, gdiScaling, "Desativado", "Padrão");

                    ChkSlideInput.IsChecked = slideInput;
                    UpdateSlideLabel(StatusSlideInput, slideInput, "Nível Máximo", "Padrão");

                    ChkSlideUsb.IsChecked = slideUsb;
                    UpdateSlideLabel(StatusSlideUsb, slideUsb, "Desativado", "Padrão");

                    ChkSlideGaming.IsChecked = slideGaming;
                    UpdateSlideLabel(StatusSlideGaming, slideGaming, "Extremo (GameDVR OFF)", "Padrão");

                    ChkPciePower.IsChecked = pciePowerDisabled;
                    UpdateSlideLabel(StatusPciePower, pciePowerDisabled, "Desativado (Off)", "Padrão");

                    ChkTimeout.IsChecked = timeoutDisabled;
                    UpdateSlideLabel(StatusTimeout, timeoutDisabled, "Desativado (0)", "Padrão");

                    // Hardware & Rede
                    ChkL2Cache.IsChecked = l2CacheSet;
                    UpdateLabel(StatusL2Cache, l2CacheSet, "Aplicado", "Padrão");

                    ChkRmCacheLoc.IsChecked = rmCacheLocSet;
                    UpdateLabel(StatusRmCacheLoc, rmCacheLocSet, "Aplicado", "Padrão");
                    InfoRmCacheLoc.Text = rmCacheLocSet
                        ? $"Aplicado: {Environment.ProcessorCount} núcleos lógicos (NVIDIA)."
                        : "Configurado com o numero de nucleos logicos.";

                    string cacheStr = cacheKb > 0 ? $"{cacheKb} KB" : "Não definido";
                    InfoCpu.Text = $"CPU: {cpuInfo.Name}  |  L2: {cpuInfo.L2CacheKb} KB  |  L3: {cpuInfo.L3CacheKb} KB  |  Registry: {cacheStr}";

                    ChkNagle.IsChecked = nagleDisabled;
                    UpdateLabel(StatusNagle, nagleDisabled, "Aplicado", "Padrão");

                    ChkCoreParking.IsChecked = coreParkingDisabled;
                    UpdateLabel(StatusCoreParking, coreParkingDisabled, "Aplicado", "Padrão");

                    // GPU & Scheduling
                    BuildVramRowsFromData(gpuInfos, totalRamGb, recommendedVramMb);

                    ChkFrameQueue.IsChecked = frameQueue;
                    UpdateLabel(StatusFrameQueue, frameQueue, "Low Latency (0)", "Padrão (1)");
                    InfoFrameQueue.Text = frameQueue ? "FrameQueueMode=0 (Low Latency)" : "FrameQueueMode=1 (Padrão Windows)";

                    ChkPreemption.IsChecked = preemption;
                    UpdateLabel(StatusPreemption, preemption, "Ativado", "Padrão");

                    ChkGpuIdle.IsChecked = gpuIdle;
                    UpdateLabel(StatusGpuIdle, gpuIdle, "Desativado", "Ativo");

                    ChkPowerLatency.IsChecked = powerLatency;
                    UpdateLabel(StatusPowerLatency, powerLatency, "Latência (1)", "Padrão (0)");

                    // Hardware & Rede — novos
                    ChkHags.IsChecked = hags;
                    UpdateLabel(StatusHags, hags, "Ativado (2)", "Padrão");

                    ChkTdr.IsChecked = tdr;
                    UpdateLabel(StatusTdr, tdr, "10s (diagnóstico)", "Padrão (2s)");

                    ChkIoLock.IsChecked = ioLock;
                    UpdateLabel(StatusIoLock, ioLock, "8192 KB", "Padrão");

                    ChkInputQueue.IsChecked = inputQueue;
                    UpdateLabel(StatusInputQueue, inputQueue, "200", "Padrão (100)");

                    // Novos hardware-aware tweaks
                    ChkPowerMizer.IsChecked = powerMizer;
                    UpdateLabel(StatusPowerMizer, powerMizer, "Max Perf", "Padrão");

                    ChkNvMe.IsChecked = nvmeLatency;
                    UpdateLabel(StatusNvMe, nvmeLatency, "Otimizado", "Padrão");
                    InfoNvMe.Text = nvmeDrives.Count > 0
                        ? $"NVMe: {string.Join(", ", nvmeDrives.Take(2))} ({nvmeDrives.Count} detectado(s))"
                        : "Nenhum drive NVMe detectado";
                    ChkNvMe.IsEnabled = nvmeDrives.Count > 0;
                    StatusNvMe.Text = nvmeDrives.Count > 0 ? (nvmeLatency ? "Otimizado" : "Padrão") : "Sem NVMe";

                    ChkDpcLatency.IsChecked = dpcLatency;
                    UpdateLabel(StatusDpcLatency, dpcLatency, "IRQ8=1", "Padrão");

                    ChkMemPriority.IsChecked = memPriority;
                    UpdateLabel(StatusMemPriority, memPriority, "Em RAM", "Padrão");

                    // Startup
                    ChkStartupDelay.IsChecked = startupDelay;
                    UpdateLabel(StatusStartupDelay, startupDelay, "Removido", "Padrão");

                    ChkFastStartup.IsChecked = fastStartup;
                    UpdateLabel(StatusFastStartup, fastStartup, "Desativado", "Ativo");

                    ChkBootMenu.IsChecked = bootMenu;
                    UpdateLabel(StatusBootMenu, bootMenu, "0s", "Padrão (30s)");

                    ChkNumLock.IsChecked = numLock;
                    UpdateLabel(StatusNumLock, numLock, "Ativado", "Desativado");

                    // Shutdown
                    ChkWaitToKillService.IsChecked = waitToKillService;
                    UpdateLabel(StatusWaitToKillService, waitToKillService, "2s", "Padrão (5s)");

                    ChkQuickAppKill.IsChecked = quickAppKill;
                    UpdateLabel(StatusQuickAppKill, quickAppKill, "Ativado", "Padrão");

                    ChkClearPageFile.IsChecked = clearPageFile;
                    UpdateLabel(StatusClearPageFile, clearPageFile, "Desativado", "Padrão");

                    ChkVerboseStatus.IsChecked = verboseStatus;
                    UpdateLabel(StatusVerboseStatus, verboseStatus, "Detalhado", "Oculto");

                    // Interface & Explorer (valores ja lidos no worker; nao reler no UI thread)
                    ChkMenuDelay.IsChecked = menuDelay;
                    UpdateLabel(StatusMenuDelay, menuDelay, "0ms", "Padrão (400ms)");

                    ChkVisualFX.IsChecked = visualFX;
                    UpdateLabel(StatusVisualFX, visualFX, "Máximo", "Padrão");

                    // Populate Explorer LaunchTo ComboBox
                    ChkExplorerLaunchTo.Items.Clear();
                    ChkExplorerLaunchTo.Items.Add("Acesso Rápido");
                    ChkExplorerLaunchTo.Items.Add("Este Computador");
                    ChkExplorerLaunchTo.Items.Add("Downloads");
                    ChkExplorerLaunchTo.SelectedIndex = explorerLaunchTo >= 0 && explorerLaunchTo <= 2 ? explorerLaunchTo : 0;

                    ChkIconCache.IsChecked = iconCache;
                    UpdateLabel(StatusIconCache, iconCache, "8192 KB", "Padrão");

                    ChkPCA.IsChecked = pca;
                    UpdateLabel(StatusPCA, pca, "Desativado", "Ativo");



                    bool explorerAutoTurbo = (Application.Current.MainWindow as MainWindow)?.TrayService?.ExplorerAutoTurbo == true;
                    ChkExplorerAutoTurbo.IsChecked = explorerAutoTurbo;
                    UpdateLabel(StatusExplorerAutoTurbo, explorerAutoTurbo, "Automático", "Manual");

                    ChkSleepStudy.IsChecked = sleepStudy;
                    UpdateLabel(StatusSleepStudy, sleepStudy, "Desativado", "Ativo");
                    ChkNtfsPerf.IsChecked = ntfsPerf;
                    UpdateLabel(StatusNtfsPerf, ntfsPerf, "Otimizado", "Padrão");
                    ChkFth.IsChecked = fthOff;
                    UpdateLabel(StatusFth, fthOff, "Desativado", "Ativo");
                    ChkRecallAI.IsChecked = recallAI;
                    UpdateLabel(StatusRecallAI, recallAI, "Bloqueado", "Ativo");
                    ChkDeliveryOpt.IsChecked = deliveryOpt;
                    UpdateLabel(StatusDeliveryOpt, deliveryOpt, "Restrito", "P2P livre");
                    ChkActivityFeed.IsChecked = activityFeed;
                    UpdateLabel(StatusActivityFeed, activityFeed, "Desativado", "Ativo");
                    ChkLaunchTrack.IsChecked = launchTrack;
                    UpdateLabel(StatusLaunchTrack, launchTrack, "Desativado", "Ativo");
                    ChkSpeech.IsChecked = speech;
                    UpdateLabel(StatusSpeech, speech, "Desativado", "Ativo");
                    ChkLockCam.IsChecked = lockCam;
                    UpdateLabel(StatusLockCam, lockCam, "Bloqueada", "Livre");
                    ChkPerfTrack.IsChecked = perfTrack;
                    UpdateLabel(StatusPerfTrack, perfTrack, "Desativado", "Ativo");
                    ChkExperiment.IsChecked = experiment;
                    UpdateLabel(StatusExperiment, experiment, "Desativado", "Ativo");
                    ChkRsop.IsChecked = rsop;
                    UpdateLabel(StatusRsop, rsop, "Desativado", "Ativo");
                    ChkWmp.IsChecked = wmp;
                    UpdateLabel(StatusWmp, wmp, "Desativado", "Ativo");
                    ChkMaintenance.IsChecked = maintenance;
                    UpdateLabel(StatusMaintenance, maintenance, "Configurada", "Padrão");
                    ChkStorageSense.IsChecked = storageSense;
                    UpdateLabel(StatusStorageSense, storageSense, "Desativado", "Ativo");
                    ChkReserveStorage.IsChecked = reservedStorage;
                    UpdateLabel(StatusReserveStorage, reservedStorage, "Liberado", "Reservado");

                    UpdateExplorerHealth(explorerHealthDirty, explorerHealthCauses);
                });
                loadSucceeded = true;
            });
        }
        catch (Exception ex)
        {
            Logger.LogError("TweaksPage.LoadCurrentStatus", $"Falha ao carregar os estados dos tweaks: {ex}");
            if (_isPageLoaded && Application.Current.MainWindow is MainWindow mw)
                mw.ShowInfo("TWEAKS", "Não foi possível consultar todos os estados. Nenhum ajuste foi alterado; volte à página para tentar outra leitura.");
        }
        finally
        {
            // Libera os toggles somente quando a leitura terminou com sucesso: se falhou,
            // os handlers continuam bloqueando cliques (RejectWhileLoading) para nao
            // gravar sobre estados desconhecidos. Voltar a pagina dispara nova leitura.
            _loadCompleted = loadSucceeded;
        }
        }

        private void UpdateLabel(TextBlock label, bool isActive, string textActive, string textInactive)
        {
            label.Text = isActive ? textActive : textInactive;
            label.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "SuccessBrush" : "TextMuted");
        }

        private void UpdateSlideLabel(TextBlock label, bool isActive, string textActive, string textInactive)
        {
            label.Text = isActive ? textActive : textInactive;
            label.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "WarningBrush" : "TextMuted");
        }

        private async Task ApplyVerifiedSlideAsync(
            string name,
            string tweakKey,
            System.Windows.Controls.CheckBox checkBox,
            TextBlock status,
            Func<(bool Success, string Message)> apply,
            Func<(bool Success, string Message)> revert,
            Func<bool> verify,
            string activeText,
            string inactiveText,
            string successMessage)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(checkBox);
                return;
            }
            bool requested = checkBox.IsChecked == true;
            checkBox.IsEnabled = false;
            UpdateSlideLabel(status, requested, "Aplicando...", "Revertendo...");
            try
            {
                var result = await Task.Run(() => requested ? apply() : revert());
                bool actual = await Task.Run(verify);
                checkBox.IsChecked = actual;
                UpdateSlideLabel(status, actual, activeText, inactiveText);
                if (!result.Success || actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(name, string.IsNullOrWhiteSpace(result.Message)
                            ? "O Windows não confirmou o estado solicitado. O controle foi sincronizado com o estado real."
                            : result.Message);
                    return;
                }

                RecordTweak(tweakKey, actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo(name, successMessage);
            }
            catch (Exception ex)
            {
                bool actual = !requested;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx)
                {
                    Logger.LogWarning(name, $"Falha ao reler estado após erro: {verifyEx.Message}");
                }
                checkBox.IsChecked = actual;
                UpdateSlideLabel(status, actual, activeText, inactiveText);
                Logger.LogError(name, ex.Message);
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(name, ex.Message);
            }
            finally { checkBox.IsEnabled = true; }
        }

        private void RejectWhileLoading(object sender)
        {
            if (sender is System.Windows.Controls.CheckBox cb)
                cb.IsChecked = !(cb.IsChecked == true);
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowError("TWEAKS", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        // Executa a escrita fora da thread de UI, rele o estado real do Registro e so
        // persiste/anuncia sucesso quando o Windows confirma. Sem isto a pagina congelava
        // durante gravacoes lentas (sc.exe/bcdedit/fsutil) e o toggle ficava mudo ou mentia.
        private async Task ToggleVerifiedAsync(
            string tweakName,
            System.Windows.Controls.CheckBox checkBox,
            TextBlock status,
            Action<bool> applyOrRevert,
            Func<bool> verify,
            string activeText,
            string inactiveText,
            string messageActive,
            string messageInactive)
        {
            bool requested = checkBox.IsChecked == true;
            if (!_loadCompleted)
            {
                // Operacao em andamento (ou carga inicial): nao deixa o switch mentir.
                checkBox.IsChecked = !requested;
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError(tweakName, "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
                return;
            }
            checkBox.IsEnabled = false;
            UpdateLabel(status, requested, "Aplicando...", "Revertendo...");
            try
            {
                await Task.Run(() => applyOrRevert(requested));
                bool actual = await Task.Run(verify);
                checkBox.IsChecked = actual;
                UpdateLabel(status, actual, activeText, inactiveText);
                if (actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(tweakName, "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak(tweakName, actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo(tweakName, actual ? messageActive : messageInactive);
            }
            catch (Exception ex)
            {
                bool actual = !requested;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx) { Logger.LogWarning(tweakName, $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                checkBox.IsChecked = actual;
                UpdateLabel(status, actual, activeText, inactiveText);
                Logger.LogError(tweakName, ex.Message);
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(tweakName, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }



        // --- CLIQUES ---

        private async void ChkSlideInput_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedSlideAsync("INPUT LATENCY", "SlideInput", ChkSlideInput, StatusSlideInput,
                SystemTweaks.OptimizeInputLatency, SystemTweaks.RevertInputLatency,
                SystemTweaks.IsInputLatencyOptimized, "Nível Máximo", "Padrão",
                "Latência de entrada aplicada/revertida e confirmada. Reinicie o computador para concluir a aplicação.");
        }

        private async void ChkSlideUsb_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedSlideAsync("USB POWER SAVING", "SlideUsb", ChkSlideUsb, StatusSlideUsb,
                SystemTweaks.DisableUsbPowerSaving, SystemTweaks.RevertUsbPowerSaving,
                SystemTweaks.IsUsbPowerSavingDisabled, "Desativado", "Padrão",
                "O estado de economia de energia USB foi verificado nos dispositivos enumerados.");
        }

        private async void ChkSlideGaming_Click(object sender, RoutedEventArgs e)
        {
            bool requested = ChkSlideGaming.IsChecked == true;
            await ApplyVerifiedSlideAsync("GAMING LATENCY", "SlideGaming", ChkSlideGaming, StatusSlideGaming,
                SystemTweaks.OptimizeGamingLatency, SystemTweaks.RevertGamingLatency,
                SystemTweaks.IsGamingLatencyOptimized, "Extremo (DWM/GameDVR OFF)", "Padrão",
                requested
                    ? "Gaming Latency foi aplicado e confirmado. As alterações estruturais de Thread e GameDVR exigem reinicialização."
                    : "Gaming Latency foi revertido e os valores foram confirmados.");
        }

        private async void ChkPciePower_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedSlideAsync("PCIe POWER", "PciePower", ChkPciePower, StatusPciePower,
                SystemTweaks.DisablePcieLinkStatePowerManagement, SystemTweaks.EnablePcieLinkStatePowerManagement,
                SystemTweaks.IsPcieLinkStatePowerManagementDisabled, "Desativado (Off)", "Padrão",
                "Link State Power Management foi alterado e confirmado. O ganho de FPS varia entre sistemas.");
        }

        private async void ChkTimeout_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedSlideAsync("TIMEOUT", "Timeout", ChkTimeout, StatusTimeout,
                SystemTweaks.DisableHardDiskDisplayTimeout, SystemTweaks.EnableHardDiskDisplayTimeout,
                SystemTweaks.IsHardDiskDisplayTimeoutDisabled, "Desativado (0)", "Padrão",
                "Os timeouts de disco e tela foram alterados e confirmados.");
        }

        private async void ChkGameMode_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkGameMode.IsChecked == true;
            ChkGameMode.IsEnabled = false;
            StatusGame.Text = "Aplicando...";
            try
            {
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.ApplyGamingOptimizations();
                    else SystemTweaks.RevertGamingOptimizations();
                });
                bool isActive = await Task.Run(SystemTweaks.IsGamingOptimized);
                ChkGameMode.IsChecked = isActive;
                UpdateLabel(StatusGame, isActive, "Game Mode ON", "Padrão");
                if (isActive != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("MODO JOGO", "O Windows não confirmou a alteração do Game Mode. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak("GameMode", isActive);
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (isActive)
                        mw.ShowSuccess("MODO JOGO", "Game Mode automático do Windows ativado para o usuário atual. Reinicie o jogo para confirmar.");
                    else
                        mw.ShowInfo("MODO JOGO", "Game Mode automático do Windows desativado para o usuário atual.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("GameMode", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsGamingOptimized); } catch { }
                ChkGameMode.IsChecked = actual;
                UpdateLabel(StatusGame, actual, "Game Mode ON", "Padrão");
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("MODO JOGO", ex.Message);
            }
            finally { ChkGameMode.IsEnabled = true; }
        }

        private async void ChkMPO_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkMPO.IsChecked == true;
            ChkMPO.IsEnabled = false;
            StatusMPO.Text = "Aplicando...";
            try
            {
                var state = await Task.Run(() =>
                {
                    var result = SystemTweaks.ToggleMpo();
                    return (Result: result, IsDisabled: SystemTweaks.IsMpoDisabled());
                });
                ChkMPO.IsChecked = state.IsDisabled;
                UpdateLabel(StatusMPO, state.IsDisabled, "Corrigido (OFF)", "Padrão (ON)");
                if (!state.Result.Success || state.IsDisabled != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("MPO", (string.IsNullOrWhiteSpace(state.Result.Message)
                            ? "O Windows não confirmou a alteração do MPO. O controle foi sincronizado com o estado real."
                            : state.Result.Message) + " O estado real foi relido do Registro.");
                    return;
                }
                RecordTweak("MPO", state.IsDisabled);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("REINÍCIO NECESSÁRIO", $"{state.Result.Message}\nO Windows precisa ser reiniciado para aplicar.");
            }
            catch (Exception ex)
            {
                Logger.LogError("MPO", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsMpoDisabled); } catch { }
                ChkMPO.IsChecked = actual;
                UpdateLabel(StatusMPO, actual, "Corrigido (OFF)", "Padrão (ON)");
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("MPO", ex.Message);
            }
            finally { ChkMPO.IsEnabled = true; }
        }

        private async void ChkVBS_Click(object sender, RoutedEventArgs e)
        {
            bool requestedOptimization = ChkVBS.IsChecked == true;
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            ChkVBS.IsEnabled = false;
            StatusVBS.Text = "Aplicando...";
            try
            {
                var result = await Task.Run(() => SystemTweaks.ToggleVbs());
                bool isOptimizationActive = !(await Task.Run(SystemTweaks.IsVbsEnabled));
                ChkVBS.IsChecked = isOptimizationActive;
                StatusVBS.Text = isOptimizationActive ? "⚡ Max FPS" : "Padrão (Seguro)";
                StatusVBS.Foreground = isOptimizationActive ? _colorActive : _colorDefault;
                if (!result.Success || isOptimizationActive != requestedOptimization)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("VBS", result.Message + " O estado real foi relido do Registro e o controle foi sincronizado.");
                    return;
                }
                if (isOptimizationActive) StatusVBS.Text = "⚡ Max FPS (Ao Reiniciar)";
                RecordTweak("VBS", isOptimizationActive);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("REINÍCIO NECESSÁRIO", result.Message + "\nO Windows requer REINICIALIZAÇÃO para mudar este recurso de segurança.");
            }
            catch (Exception ex)
            {
                Logger.LogError("VBS", ex.Message);
                bool current = !requestedOptimization;
                try { current = !(await Task.Run(SystemTweaks.IsVbsEnabled)); } catch { }
                ChkVBS.IsChecked = current;
                StatusVBS.Text = current ? "⚡ Max FPS" : "Padrão (Seguro)";
                StatusVBS.Foreground = current ? _colorActive : _colorDefault;
                if (Application.Current.MainWindow is MainWindow failed) failed.ShowError("VBS", ex.Message);
            }
            finally { ChkVBS.IsEnabled = true; }
        }

        private async void ChkBing_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("Bing", ChkBing, StatusBing,
                target => { if (target) SystemTweaks.ApplyBingTweak(); else SystemTweaks.EnableWebSearch(); },
                SystemTweaks.IsBingDisabled,
                "Limpo", "Padrão",
                "Sugestões do Bing na busca foram desativadas.",
                "Sugestões do Bing na busca foram reativadas.");
        }

        private async void ChkMemoryUsage_Click(object sender, RoutedEventArgs e)
        {
            bool requested = ChkMemoryUsage.IsChecked == true;
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            ChkMemoryUsage.IsEnabled = false;
            UpdateLabel(StatusMemoryUsage, requested, "Aplicando...", "Revertendo...");
            try
            {
                var result = await Task.Run(() => SystemTweaks.ToggleMemoryUsage());
                bool nowActive = await Task.Run(SystemTweaks.IsMemoryUsageEnabled);
                ChkMemoryUsage.IsChecked = nowActive;
                UpdateLabel(StatusMemoryUsage, nowActive, "Otimizado", "Padrão");
                if (!result.Success || nowActive != requested)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("Memory Usage", result.Message + " O estado real foi restaurado no controle.");
                    return;
                }
                RecordTweak("MemoryUsage", nowActive);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("REINÍCIO NECESSÁRIO", $"{result.Message}\nO Windows precisa ser reiniciado para aplicar.");
            }
            catch (Exception ex)
            {
                Logger.LogError("MemoryUsage", ex.Message);
                bool actual = !requested;
                try { actual = await Task.Run(SystemTweaks.IsMemoryUsageEnabled); } catch { }
                ChkMemoryUsage.IsChecked = actual;
                UpdateLabel(StatusMemoryUsage, actual, "Otimizado", "Padrão");
                if (Application.Current.MainWindow is MainWindow failed) failed.ShowError("Memory Usage", ex.Message);
            }
            finally { ChkMemoryUsage.IsEnabled = true; }
        }

        private async void ChkTimer_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkTimer.IsChecked == true;
            ChkTimer.IsEnabled = false;
            StatusTimer.Text = "Aplicando...";
            try
            {
                var state = await Task.Run(() =>
                {
                    var result = SystemTweaks.ToggleTimerResolution();
                    return (Result: result, IsActive: SystemTweaks.IsTimerResolutionOptimized());
                });
                ChkTimer.IsChecked = state.IsActive;
                UpdateLabel(StatusTimer, state.IsActive, "Solicitado (1 ms)", "Padrão");
                if (!state.Result.Success || state.IsActive != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("TIMER", string.IsNullOrWhiteSpace(state.Result.Message)
                            ? "O Windows não confirmou a alteração do timer. O controle foi sincronizado com o estado real."
                            : state.Result.Message);
                    return;
                }
                if (!TweakRegistry.SaveTweakState("TimerResolution", state.IsActive) && TweakRegistry.IsMaintained())
                {
                    if (Application.Current.MainWindow is MainWindow saveError)
                        saveError.ShowError("TIMER", "O timer foi alterado nesta sessão, mas não foi possível persistir a preferência para a próxima inicialização.");
                    return;
                }
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("TIMER", state.Result.Message);
            }
            catch (Exception ex)
            {
                Logger.LogError("TIMER", ex.Message);
                bool current = !targetActive;
                try { current = await Task.Run(SystemTweaks.IsTimerResolutionOptimized); } catch { }
                ChkTimer.IsChecked = current;
                UpdateLabel(StatusTimer, current, "Solicitado (1 ms)", "Padrão");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("TIMER", ex.Message);
            }
            finally { ChkTimer.IsEnabled = true; }
        }


        private async void ChkBackgroundApps_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("BackgroundApps", ChkBackgroundApps, StatusBackgroundApps,
                target => { if (target) SystemTweaks.DisableBackgroundApps(); else SystemTweaks.EnableBackgroundApps(); },
                SystemTweaks.IsBackgroundAppsDisabled,
                "Desativado", "Padrão",
                "Apps em segundo plano desabilitados via GPEDIT.",
                "Apps em segundo plano habilitados.");
        }

        private async void ChkNDU_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("NDU", ChkNDU, StatusNDU,
                target => { if (target) SystemTweaks.DisableNDU(); else SystemTweaks.EnableNDU(); },
                SystemTweaks.IsNDUDisabled,
                "Desativado", "Padrão",
                "Serviço NDU desabilitado (fix memory leak).",
                "Serviço NDU habilitado.");
        }

        private async void ChkServiceStartup_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("ServiceStartup", ChkServiceStartup, StatusServiceStartup,
                target => { if (target) SystemTweaks.OptimizeServiceStartup(); else SystemTweaks.RevertServiceStartup(); },
                SystemTweaks.IsServiceStartupOptimized,
                "Manual (original salvo)", "Padrão",
                "Serviços originalmente Automáticos foram alterados para Manual; o valor Start original foi salvo para restauração exata.",
                "Os serviços com backup foram restaurados ao tipo de inicialização original. Serviços sem backup não foram forçados para Automático.");
        }

        private async void ChkNoAutoReboot_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("NoAutoReboot", ChkNoAutoReboot, StatusNoAutoReboot,
                target => { if (target) SystemTweaks.EnableNoAutoReboot(); else SystemTweaks.DisableNoAutoReboot(); },
                SystemTweaks.IsNoAutoRebootEnabled,
                "Ativado", "Padrão",
                "Reinício automático impedido quando usuário está logado.",
                "Reinício automático habilitado.");
        }

        private async void ChkDiagnosticServices_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("DiagnosticServices", ChkDiagnosticServices, StatusDiagnosticServices,
                target => { if (target) SystemTweaks.DisableDiagnosticServices(); else SystemTweaks.EnableDiagnosticServices(); },
                SystemTweaks.IsDiagnosticServicesDisabled,
                "Desativado", "Padrão",
                "Diagnósticos desabilitados (DPS, WdiServiceHost, WdiSystemHost).",
                "Diagnósticos habilitados (DPS=Auto, WdiHost=Demand, WdiSysHost=Demand).");
        }

        private async void ChkPowerThrottling_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("PowerThrottling", ChkPowerThrottling, StatusPowerThrottling,
                target => { if (target) SystemTweaks.DisablePowerThrottling(); else SystemTweaks.EnablePowerThrottling(); },
                SystemTweaks.IsPowerThrottlingDisabled,
                "Desativado", "Padrão",
                "Power Throttling desativado. CPU rodará em performance máxima.",
                "Power Throttling restaurado para padrão Windows.");
        }

        private async void ChkGdiScaling_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("GdiScaling", ChkGdiScaling, StatusGdiScaling,
                target => { if (target) SystemTweaks.DisableGdiScaling(); else SystemTweaks.EnableGdiScaling(); },
                SystemTweaks.IsGdiScalingDisabled,
                "Desativado", "Padrão",
                "GDI Scaling desativado. Aplicativos legados sem scaling automático.",
                "GDI Scaling restaurado para o padrão Windows.");
        }

        // --- SMARTCREEN — SCANNING MULTI-SOURCE ---

        private static int ReadRegDword(string keyPath, string valueName, int defaultValue = 0)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key == null) return defaultValue;
                var val = key.GetValue(valueName);
                return val is int i ? i : defaultValue;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return defaultValue; }
        }

        private static int ReadRegDwordHive(RegistryHive hive, string subKey, string valueName, int defaultValue = 0)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(subKey);
                if (key == null) return defaultValue;
                var val = key.GetValue(valueName);
                return val is int i ? i : defaultValue;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return defaultValue; }
        }

        private static string? ReadRegString(string keyPath, string valueName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key == null) return null;
                var val = key.GetValue(valueName);
                return val?.ToString();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        private static string? ReadRegStringHive(RegistryHive hive, string subKey, string valueName)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(subKey);
                if (key == null) return null;
                var val = key.GetValue(valueName);
                return val?.ToString();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        internal static bool IsSmartScreenSystemDisabled()
        {
            int votes = 0, total = 0;

            // 1. HKLM System EnableSmartScreen (DWORD) — controle principal
            total++;
            if (ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1) == 0)
                votes++;

            // 2. HKCU AppHost EnableWebContentEvaluation (DWORD) — Store Apps
            total++;
            if (ReadRegDwordHive(RegistryHive.CurrentUser,
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppHost",
                    "EnableWebContentEvaluation", 1) == 0)
                votes++;

            // 3. HKLM Edge PhishingFilter EnabledV9 (DWORD) — Microsoft Edge
            total++;
            if (ReadRegDword(@"SOFTWARE\Policies\Microsoft\MicrosoftEdge\PhishingFilter", "EnabledV9", 1) == 0)
                votes++;

            // 4. HKLM Defender SpynetReporting (DWORD) — 0 = desliga nuvem (reduz SmartScreen)
            total++;
            if (ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows Defender\Spynet", "SpynetReporting", 1) == 0)
                votes++;

            return votes == total;
        }

        internal static bool IsSmartScreenExplorerDisabled()
        {
            // A opção Explorer representa somente seu override próprio. Não pode ser
            // considerada aplicada apenas porque o SmartScreen global foi desativado.
            return ReadRegString(@"SOFTWARE\Policies\Microsoft\Windows\Explorer", "SmartScreenEnabled") == "Off";
        }

        private async void ChkSmartScreenSystem_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool disable = ChkSmartScreenSystem.IsChecked == true;
            ChkSmartScreenSystem.IsEnabled = false;
            try
            {
            await Task.Run(() =>
            {
                if (disable)
                {
                    // SmartScreen System não altera o override separado do Explorer
                    // nem políticas do Attachment Manager.
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "EnableSmartScreen", 0, RegistryValueKind.DWord);
                    using (var appKey = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppHost"))
                        appKey?.SetValue("EnableWebContentEvaluation", 0, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\MicrosoftEdge\PhishingFilter",
                        "EnabledV9", 0, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender\Spynet",
                        "SpynetReporting", 0, RegistryValueKind.DWord);
                }
                else
                {
                    // Reativar (remover restrições ou restaurar padrão)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "EnableSmartScreen", 1, RegistryValueKind.DWord);
                    using (var appKey = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppHost"))
                        appKey?.SetValue("EnableWebContentEvaluation", 1, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\MicrosoftEdge\PhishingFilter",
                        "EnabledV9", 1, RegistryValueKind.DWord);
                    using (var defKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows Defender\Spynet"))
                        try { defKey?.DeleteValue("SpynetReporting", false); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            });
            bool actual = await Task.Run(IsSmartScreenSystemDisabled);
            ChkSmartScreenSystem.IsChecked = actual;
            UpdateLabel(StatusSmartScreenSystem, actual, "Desativado", "Ativo");
            if (actual != disable)
            {
                if (Application.Current.MainWindow is MainWindow error) error.ShowError("SmartScreen", "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                return;
            }

            RecordTweak("SmartScreenSystem", disable);
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowInfo("SmartScreen", disable
                    ? "Filtro SmartScreen desativado em todas as camadas. Recomenda-se manter um antivírus ativo."
                    : "SmartScreen reativado em todas as camadas.");
            }
            catch (Exception ex)
            {
                Logger.LogError("SmartScreenSystem", ex.Message);
                bool actual = !disable;
                try { actual = await Task.Run(IsSmartScreenSystemDisabled); }
                catch (Exception readEx)
                {
                    Logger.LogWarning("SmartScreenSystem", $"Falha ao reler estado após erro: {readEx.Message}");
                }
                ChkSmartScreenSystem.IsChecked = actual;
                UpdateLabel(StatusSmartScreenSystem, actual, "Desativado", "Ativo");
                if (Application.Current.MainWindow is MainWindow error) error.ShowError("SmartScreen", ex.Message);
            }
            finally { ChkSmartScreenSystem.IsEnabled = true; }
        }

        private async void ChkSmartScreenExplorer_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool disable = ChkSmartScreenExplorer.IsChecked == true;
            ChkSmartScreenExplorer.IsEnabled = false;
            try
            {
            await Task.Run(() =>
            {
                if (disable)
                {
                    using var expKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer");
                    expKey?.SetValue("SmartScreenEnabled", "Off", RegistryValueKind.String);
                }
                else
                {
                    using var expKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer");
                    expKey?.DeleteValue("SmartScreenEnabled", false);
                }
            });
            bool actual = await Task.Run(IsSmartScreenExplorerDisabled);
            ChkSmartScreenExplorer.IsChecked = actual;
            UpdateLabel(StatusSmartScreenExplorer, actual, "Desativado", "Ativo");
            if (actual != disable)
            {
                if (Application.Current.MainWindow is MainWindow error) error.ShowError("SmartScreen Explorer", "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                return;
            }

            RecordTweak("SmartScreenExplorer", disable);
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowInfo("SmartScreen Explorer", disable
                    ? "SmartScreen do Explorer desativado. A marcação de arquivos baixados e a verificação antivírus de anexos permanecem no padrão do Windows."
                    : "Proteção do Explorer reativada.");
            }
            catch (Exception ex)
            {
                Logger.LogError("SmartScreenExplorer", ex.Message);
                bool actual = !disable;
                try { actual = await Task.Run(IsSmartScreenExplorerDisabled); }
                catch (Exception readEx)
                {
                    Logger.LogWarning("SmartScreenExplorer", $"Falha ao reler estado após erro: {readEx.Message}");
                }
                ChkSmartScreenExplorer.IsChecked = actual;
                UpdateLabel(StatusSmartScreenExplorer, actual, "Desativado", "Ativo");
                if (Application.Current.MainWindow is MainWindow error) error.ShowError("SmartScreen Explorer", ex.Message);
            }
            finally { ChkSmartScreenExplorer.IsEnabled = true; }
        }

        // --- TELEMETRIA E RELATÓRIOS ---

        private void SaveTelemetryPreference(string property, bool value)
        {
            try
            {
                var tray = (Application.Current.MainWindow as MainWindow)?.TrayService;
                if (tray == null) return;
                switch (property)
                {
                    case "DiagTrack": tray.DiagTrackSvcDisabled = value; break;
                    case "Dmwappush": tray.DmwappushSvcDisabled = value; break;
                    case "WerSvc": tray.WerSvcDisabled = value; break;
                    case "PcaSvc": tray.PcaSvcDisabled = value; break;
                    case "TelemetryTasks": tray.TelemetryTasksDisabled = value; break;
                }
                tray.SaveSettings();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private async void ChkDiagTrackSvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedTelemetryServiceAsync("DiagTrack", ChkDiagTrackSvc, StatusDiagTrackSvc);
        }

        private async void ChkDmwappushSvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedTelemetryServiceAsync("dmwappushservice", ChkDmwappushSvc, StatusDmwappushSvc);
        }

        private async void ChkWerSvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedTelemetryServiceAsync("WerSvc", ChkWerSvc, StatusWerSvc);
        }

        private async void ChkPcaSvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedTelemetryServiceAsync("PcaSvc", ChkPcaSvc, StatusPcaSvc);
        }

        private async Task ApplyVerifiedTelemetryServiceAsync(string service, System.Windows.Controls.CheckBox checkBox, TextBlock status)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(checkBox);
                return;
            }
            bool requestedDisabled = checkBox.IsChecked == true;
            checkBox.IsEnabled = false;
            try
            {
                await Task.Run(() => SystemTweaks.SetServiceStartup(service, requestedDisabled));
                bool actualDisabled = await Task.Run(() => SystemTweaks.IsServiceDisabled(service));
                checkBox.IsChecked = actualDisabled;
                UpdateLabel(status, actualDisabled, "Desativado", "Ativo");
                if (actualDisabled != requestedDisabled)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(service, "O Windows não confirmou o tipo de inicialização solicitado. A preferência anterior foi preservada.");
                    return;
                }

                RecordTweak(service.Equals("dmwappushservice", StringComparison.OrdinalIgnoreCase) ? "Dmwappush" : service,
                    actualDisabled);
                string preferenceName = service.Equals("dmwappushservice", StringComparison.OrdinalIgnoreCase) ? "Dmwappush" : service;
                SaveTelemetryPreference(preferenceName, actualDisabled);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo(service, actualDisabled
                        ? "Serviço desativado. A preferência será reaplicada a cada inicialização."
                        : "Serviço restaurado.");
            }
            catch (Exception ex)
            {
                bool actualDisabled = false;
                try { actualDisabled = await Task.Run(() => SystemTweaks.IsServiceDisabled(service)); }
                catch { }
                checkBox.IsChecked = actualDisabled;
                UpdateLabel(status, actualDisabled, "Desativado", "Ativo");
                Logger.LogError("TweaksPage", $"{service}: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(service, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }

        private async void ChkTelemetryTasks_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool disable = ChkTelemetryTasks.IsChecked == true;
            ChkTelemetryTasks.IsEnabled = false;
            try
            {
                await Task.Run(() => SystemTweaks.ApplyTelemetryScheduledTasks(disable));
                var counts = await Task.Run(() =>
                {
                    bool ok = SystemTweaks.TryGetTelemetryTaskCounts(out int t, out int e, out string m);
                    return (Ok: ok, Total: t, Enabled: e, Message: m);
                });
                if (!counts.Ok)
                {
                    ChkTelemetryTasks.IsChecked = false;
                    StatusTelemetryTasks.Text = "Erro de leitura";
                    StatusTelemetryTasks.Foreground = _colorDefault;
                    if (Application.Current.MainWindow is MainWindow readWindow)
                        readWindow.ShowError("Tarefas de Telemetria", $"A alteração foi enviada, mas não foi possível reler o estado das tarefas: {counts.Message}");
                    return;
                }

                int total = counts.Total;
                int enabled = counts.Enabled;
                if (total == 0)
                {
                    // Nenhuma pasta/tarefa monitorada nesta edicao: mantem o mesmo estado
                    // da carga inicial (Desativadas) para nao contradizer a UI nem a persistencia.
                    ChkTelemetryTasks.IsChecked = true;
                    UpdateLabel(StatusTelemetryTasks, true, "Desativadas", "Ativas");
                    RecordTweak("TelemetryTasks", true);
                    SaveTelemetryPreference("TelemetryTasks", true);
                    if (Application.Current.MainWindow is MainWindow noTasks)
                        noTasks.ShowInfo("Tarefas de Telemetria", "Nenhuma tarefa monitorada foi encontrada nesta edição do Windows; não há o que desativar ou reativar.");
                    return;
                }

                bool allOff = enabled == 0;
                bool partial = enabled > 0 && enabled < total;
                bool anyDisabled = enabled < total;
                ChkTelemetryTasks.IsChecked = anyDisabled;
                if (partial)
                {
                    StatusTelemetryTasks.Text = $"Parcial ({total - enabled}/{total})";
                    StatusTelemetryTasks.Foreground = _colorSlideActive;
                }
                else
                {
                    UpdateLabel(StatusTelemetryTasks, allOff, "Desativadas", "Ativas");
                }

                RecordTweak("TelemetryTasks", anyDisabled);
                SaveTelemetryPreference("TelemetryTasks", disable);

                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (disable && allOff)
                        mw.ShowInfo("Tarefas de Telemetria", "Todas as tarefas de telemetria monitoradas foram desativadas (Application Experience + CEIP). A preferência será reaplicada a cada inicialização.");
                    else if (!disable && !anyDisabled)
                        mw.ShowInfo("Tarefas de Telemetria", "Tarefas de telemetria reativadas.");
                    else if (partial)
                        mw.ShowError("Tarefas de Telemetria", disable
                            ? $"Alteração parcial: {total - enabled} de {total} tarefa(s) desativada(s). {enabled} continuam ativas mesmo após a tentativa direta e a tentativa protegida via SYSTEM. O controle mostra o estado real (parcial)."
                            : $"Reativação parcial: {total - enabled} de {total} tarefa(s) continuam desativadas mesmo após a tentativa direta e a tentativa protegida via SYSTEM. O controle mostra o estado real (parcial).");
                    else
                        mw.ShowError("Tarefas de Telemetria", disable
                            ? "Nenhuma tarefa de telemetria pôde ser desativada."
                            : "Nenhuma tarefa de telemetria pôde ser reativada.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("TelemetryTasks", ex.Message);
                try
                {
                    var state = await Task.Run(() =>
                    {
                        bool ok = SystemTweaks.TryGetTelemetryTaskCounts(out int t, out int e, out _);
                        return (Ok: ok, Total: t, Enabled: e);
                    });
                    if (state.Ok)
                    {
                        if (state.Total > 0 && state.Enabled > 0 && state.Enabled < state.Total)
                        {
                            ChkTelemetryTasks.IsChecked = true;
                            StatusTelemetryTasks.Text = $"Parcial ({state.Total - state.Enabled}/{state.Total})";
                            StatusTelemetryTasks.Foreground = _colorSlideActive;
                        }
                        else
                        {
                            bool off = state.Enabled == 0;
                            ChkTelemetryTasks.IsChecked = state.Total == 0 || off;
                            UpdateLabel(StatusTelemetryTasks, off, "Desativadas", "Ativas");
                        }
                    }
                }
                catch (Exception verifyEx)
                {
                    Logger.LogWarning("TelemetryTasks", $"Falha ao reler estado após erro: {verifyEx.Message}");
                }
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("Tarefas de Telemetria", ex.Message);
            }
            finally { ChkTelemetryTasks.IsEnabled = true; }
        }

        // --- HARDWARE & REDE ---

        // Recarrega a secao GPU & Scheduling com os dados REAIS do registro/WMI.
        // Chamada apos cada alteracao para a UI mostrar o estado de fato (sem recarregar a pagina).
        private async Task RefreshGpuSectionAsync()
        {
            var state = await Task.Run(() => new
            {
                FrameQueue = SystemTweaks.IsFrameQueueModeSet(),
                Preemption = SystemTweaks.IsPreemptionEnabled(),
                GpuIdle = SystemTweaks.IsGpuIdleDisabled(),
                PowerLatency = SystemTweaks.IsGpuPowerLatencySet(),
                Gpus = SystemTweaks.GetAllGpuInfo(),
                TotalRam = SystemUtils.GetTotalSystemRamGB()
            });
            if (!_isPageLoaded) return;
            int recommended = SystemTweaks.GetRecommendedVramMb(state.TotalRam);

            ChkFrameQueue.IsChecked = state.FrameQueue;
            UpdateLabel(StatusFrameQueue, state.FrameQueue, "Low Latency (0)", "Padr\u00E3o (1)");
            InfoFrameQueue.Text = state.FrameQueue ? "FrameQueueMode=0 (Low Latency)" : "FrameQueueMode=1 (Padr\u00E3o Windows)";

            ChkPreemption.IsChecked = state.Preemption;
            UpdateLabel(StatusPreemption, state.Preemption, "Ativado", "Padr\u00E3o");

            ChkGpuIdle.IsChecked = state.GpuIdle;
            UpdateLabel(StatusGpuIdle, state.GpuIdle, "Desativado", "Ativo");

            ChkPowerLatency.IsChecked = state.PowerLatency;
            UpdateLabel(StatusPowerLatency, state.PowerLatency, "Lat\u00EAncia (1)", "Padr\u00E3o (0)");

            // A leitura de VRAM também precisa ser refeita após aplicar/remover o tweak.
            // Sem isso, o switch e os valores de RAM/VRAM permanecem com o snapshot do Loaded.
            BuildVramRowsFromData(state.Gpus, state.TotalRam, recommended);
        }

        private void BuildVramRowsFromData(List<SystemTweaks.GpuInfo> gpus, double totalRam, int recommended)
        {
            _vramGpus = gpus;
            _vramTotalRamGb = totalRam;
            _vramRecommendedMb = recommended;
            string? previouslySelectedPnpId = (CmbVramGpu.SelectedItem as SystemTweaks.GpuInfo)?.PnpDeviceId;
            _buildingVramSelector = true;
            CmbVramGpu.ItemsSource = null;
            CmbVramGpu.ItemsSource = _vramGpus;
            CmbVramGpu.DisplayMemberPath = nameof(SystemTweaks.GpuInfo.Name);
            CmbVramGpu.IsEnabled = _vramGpus.Count > 0;
            if (_vramGpus.Count > 0)
            {
                int preservedIndex = _vramGpus.FindIndex(x => x.PnpDeviceId.Equals(previouslySelectedPnpId, StringComparison.OrdinalIgnoreCase));
                CmbVramGpu.SelectedIndex = preservedIndex >= 0 ? preservedIndex : 0;
            }
            else if (_vramGpus.Count == 0)
                CmbVramGpu.SelectedIndex = -1;
            _buildingVramSelector = false;

            VramContainer.Children.Clear();

            if (gpus.Count == 0)
            {
                VramContainer.Children.Add(new TextBlock
                {
                    Text = "Nenhuma GPU detectada.",
                    Margin = new Thickness(20),
                    FontSize = 13
                });
                ((TextBlock)VramContainer.Children[^1]).SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
                VramSeparator.Visibility = Visibility.Collapsed;
                return;
            }

            var selectedGpu = CmbVramGpu.SelectedItem as SystemTweaks.GpuInfo ?? gpus[0];
            var displayedGpus = new List<SystemTweaks.GpuInfo> { selectedGpu };
            for (int i = 0; i < displayedGpus.Count; i++)
            {
                var gpu = displayedGpus[i];
                int vramMb = 0;
                if (!string.IsNullOrEmpty(gpu.RegPath))
                {
                    var val = Registry.GetValue(gpu.RegPath, "DedicatedSegmentSize", 0);
                    vramMb = val != null ? Convert.ToInt32(val) : 0;
                }
                bool isApplied = vramMb > 0;
                string displayName = gpu.Name.Length > 50 ? gpu.Name[..50] + "..." : gpu.Name;
                bool hasRegPath = !string.IsNullOrEmpty(gpu.RegPath);

                var grid = new Grid { Margin = new Thickness(20) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Info button
                var infoBtn = new System.Windows.Controls.Button
                {
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Width = 30,
                    Height = 30,
                    Cursor = System.Windows.Input.Cursors.Help,
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new TextBlock
                    {
                        Text = "\u2139\uFE0F",
                        FontSize = 16,
                        Opacity = 0.6
                    }
                };
                ((TextBlock)infoBtn.Content).Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(170, 136, 255));
                ToolTipService.SetInitialShowDelay(infoBtn, 0);
                ToolTipService.SetShowDuration(infoBtn, 20000);
                infoBtn.ToolTip = new System.Windows.Controls.ToolTip
                {
                    Content = hasRegPath
                        ? $"Aumenta a VRAM dedicada (DedicatedSegmentSize) no registro para esta GPU.{Environment.NewLine}Caminho: {gpu.RegPath}{Environment.NewLine}Recomendado: {recommended} MB baseado em {totalRam:F1} GB de RAM.{Environment.NewLine}Útil para GPUs integradas e jogos que reportam pouca VRAM."
                        : $"Não foi possível identificar uma chave ou GUID de vídeo pertencente a esta GPU. O Kit não criará um GUID sem vínculo com o adaptador.{Environment.NewLine}GPU: {gpu.Name}{Environment.NewLine}Recomendado: {recommended} MB."
                };
                Grid.SetColumn(infoBtn, 0);
                grid.Children.Add(infoBtn);

                // GPU name
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var nameBlock = new TextBlock
                {
                    Text = displayName,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                };
                nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                stack.Children.Add(nameBlock);

                // Mantém os dados explícitos mesmo no padrão e reconstrói a linha em cada refresh.
                string statusPart = isApplied ? $"Aplicado: {vramMb} MB" : "Não aplicado (padrão)";
                string regPart = hasRegPath ? "" : " (chave do driver não encontrada)";
                var vramLine = new TextBlock
                {
                    Text = $"VRAM: {statusPart}  |  RAM: {totalRam:F1} GB  |  Recomendado: {recommended} MB{regPart}",
                    FontSize = 11,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                vramLine.Foreground = !hasRegPath
                    ? new SolidColorBrush(Color.FromRgb(255, 183, 77))
                    : isApplied
                        ? new SolidColorBrush(Color.FromRgb(80, 220, 120))
                        : new SolidColorBrush(Color.FromRgb(187, 153, 255));
                stack.Children.Add(vramLine);
                Grid.SetColumn(stack, 1);
                grid.Children.Add(stack);

                // Status badge
                var border = new Border
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(8, 3, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 15, 0)
                };
                border.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 10, 64));
                border.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(119, 68, 204));
                var statusLabel = new TextBlock
                {
                    Text = isApplied ? "Aplicado" : "Padr\u00E3o",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12
                };
                statusLabel.Foreground = new System.Windows.Media.SolidColorBrush(isApplied
                    ? System.Windows.Media.Color.FromRgb(80, 220, 120)
                    : System.Windows.Media.Color.FromRgb(187, 153, 255));
                border.Child = statusLabel;
                Grid.SetColumn(border, 2);
                grid.Children.Add(border);

                // Habilita quando PnP, descrição ou GUID Control\Video identificam a GPU.
                var toggle = new System.Windows.Controls.CheckBox
                {
                    Style = (System.Windows.Style)FindResource("ToggleSwitchStyle"),
                    IsChecked = isApplied,
                    Tag = gpu.PnpDeviceId,
                    IsEnabled = hasRegPath,
                    Margin = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 1.0
                };
                if (!hasRegPath)
                    toggle.ToolTip = "Não foi possível vincular uma chave de registro a esta GPU. Verifique a instalação do driver.";
                toggle.Click += VramToggle_Click;
                Grid.SetColumn(toggle, 3);
                grid.Children.Add(toggle);

                VramContainer.Children.Add(grid);

                if (i < displayedGpus.Count - 1)
                {
                    VramContainer.Children.Add(new Separator
                    {
                        Opacity = 0.4,
                        Margin = new Thickness(20, 0, 20, 0)
                    });
                    ((Separator)VramContainer.Children[^1]).Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(85, 34, 136));
                }
            }

            VramSeparator.Visibility = gpus.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CmbVramGpu_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_buildingVramSelector || !_isPageLoaded || _vramGpus.Count == 0) return;
            BuildVramRowsFromData(_vramGpus, _vramTotalRamGb, _vramRecommendedMb);
        }

        private async void VramToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.CheckBox toggle) return;
            bool targetRequested = toggle.IsChecked == true;
            if (!_loadCompleted)
            {
                RejectWhileLoading(toggle);
                return;
            }
            // Tag ausente/vazio significa GPU sem identidade PnP: antes o handler caia
            // fora do if e o clique nao fazia absolutamente nada.
            string pnpDeviceId = toggle.Tag as string ?? string.Empty;
            if (string.IsNullOrWhiteSpace(pnpDeviceId))
            {
                toggle.IsChecked = !targetRequested;
                if (Application.Current.MainWindow is MainWindow missingId)
                    missingId.ShowError("VRAM", "Esta GPU não tem identificador PnP disponível. O estado não foi alterado.");
                return;
            }
            {
                try
                {
                    bool targetActive = toggle.IsChecked == true;
                    var row = toggle.Parent as Grid;
                    string gpuName = row != null && row.Children.Count > 1
                           && row.Children[1] is StackPanel sp && sp.Children.Count > 0
                           && sp.Children[0] is TextBlock nameTb ? nameTb.Text.TrimEnd('.') : "GPU";

                    // Dá feedback imediato antes da operação de registro em background.
                    toggle.IsEnabled = false;
                    if (row != null)
                    {
                        var status = row.Children.OfType<Border>().FirstOrDefault()?.Child as TextBlock;
                        if (status != null)
                        {
                            status.Text = "Aplicando...";
                            status.Foreground = new SolidColorBrush(Color.FromRgb(255, 193, 7));
                        }
                        if (row.Children.OfType<StackPanel>().FirstOrDefault() is StackPanel details && details.Children.Count > 1 && details.Children[1] is TextBlock detailsLine)
                            detailsLine.Text = "Gravando DedicatedSegmentSize...";
                    }
                    await Task.Yield();

                    var result = await Task.Run(() =>
                    {
                        if (string.IsNullOrWhiteSpace(pnpDeviceId))
                            return (Success: false, Message: "O identificador PnP desta GPU está indisponível.");
                        int sizeToSet = SystemTweaks.GetRecommendedVramMb(SystemUtils.GetTotalSystemRamGB());
                        bool success = SystemTweaks.SetVramTweakForGpu(pnpDeviceId, targetActive, sizeToSet);
                        return success
                            ? (Success: true, Message: "")
                            : (Success: false, Message: "O Windows não confirmou a gravação da chave GUID desta GPU ou a preferência individual não pôde ser salva.");
                    });

                    if (result.Success)
                    {
                    }
                    else
                    {
                        toggle.IsChecked = !targetActive;
                        if (Application.Current.MainWindow is MainWindow errorWindow)
                            errorWindow.ShowError("VRAM", result.Message);
                    }

                    await RefreshGpuSectionAsync();

                    if (result.Success && Application.Current.MainWindow is MainWindow mw)
                        mw.ShowInfo("VRAM", targetActive
                            ? $"VRAM ajustada em {gpuName}"
                            : $"VRAM removida de {gpuName}");
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("VramToggle_Click", ex.Message);
                    if (_isPageLoaded)
                    {
                        try { await RefreshGpuSectionAsync(); }
                        catch { toggle.IsEnabled = true; }
                    }
                    else
                    {
                        toggle.IsEnabled = true;
                    }
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("VRAM", $"Não foi possível concluir a atualização: {ex.Message}");
                }
                finally
                {
                    if (toggle.IsLoaded) toggle.IsEnabled = true;
                }
            }
        }

        private async void ChkFrameQueue_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkFrameQueue.IsChecked == true;
            try
            {
                bool success = await Task.Run(() =>
                {
                    bool written = targetActive ? SystemTweaks.ApplyLowLatencyFrameQueue() : SystemTweaks.RevertFrameQueue();
                    return written && SystemTweaks.IsFrameQueueModeSet() == targetActive;
                });
                await RefreshGpuSectionAsync();
                // RefreshGpuSectionAsync ja leu o estado real em background e sincronizou o controle.
                bool actual = ChkFrameQueue.IsChecked == true;
                if (!success || actual != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow error) error.ShowError("GPU FrameQueue", "O Registro não confirmou a alteração. O controle foi restaurado ao estado real.");
                    return;
                }
                RecordTweak("FrameQueue", actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", targetActive ? "FrameQueueMode: Low Latency" : "FrameQueueMode: Padrão");
            }
            catch (Exception ex)
            {
                Logger.LogError("FrameQueue", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsFrameQueueModeSet); } catch { }
                ChkFrameQueue.IsChecked = actual;
                UpdateLabel(StatusFrameQueue, actual, "Low Latency (0)", "Padrão (1)");
                if (Application.Current.MainWindow is MainWindow error)
                    error.ShowError("GPU FrameQueue", ex.Message);
            }
        }

        private async void ChkPreemption_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkPreemption.IsChecked == true;
            try
            {
                bool success = await Task.Run(() =>
                {
                    bool written = targetActive ? SystemTweaks.EnableGpuPreemption() : SystemTweaks.RevertGpuPreemption();
                    return written && SystemTweaks.IsPreemptionEnabled() == targetActive;
                });
                await RefreshGpuSectionAsync();
                bool actual = ChkPreemption.IsChecked == true;
                if (!success || actual != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow error) error.ShowError("GPU Preemption", "O Registro não confirmou a alteração. O controle foi restaurado ao estado real.");
                    return;
                }
                RecordTweak("Preemption", actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", targetActive ? "Preempção de GPU ativada" : "Preempção de GPU: Padrão");
            }
            catch (Exception ex)
            {
                Logger.LogError("Preemption", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsPreemptionEnabled); } catch { }
                ChkPreemption.IsChecked = actual;
                UpdateLabel(StatusPreemption, actual, "Ativado", "Padrão");
                if (Application.Current.MainWindow is MainWindow error)
                    error.ShowError("GPU Preemption", ex.Message);
            }
        }

        private async void ChkGpuIdle_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkGpuIdle.IsChecked == true;
            try
            {
                bool success = await Task.Run(() =>
                {
                    bool written = targetActive ? SystemTweaks.DisableGpuIdleSchedule() : SystemTweaks.RevertGpuIdleSchedule();
                    return written && SystemTweaks.IsGpuIdleDisabled() == targetActive;
                });
                await RefreshGpuSectionAsync();
                bool actual = ChkGpuIdle.IsChecked == true;
                if (!success || actual != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow error) error.ShowError("GPU Idle", "O Registro não confirmou a alteração. O controle foi restaurado ao estado real.");
                    return;
                }
                RecordTweak("GpuIdle", actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", targetActive ? "GPU Idle desativado" : "GPU Idle: Padrão");
            }
            catch (Exception ex)
            {
                Logger.LogError("GpuIdle", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsGpuIdleDisabled); } catch { }
                ChkGpuIdle.IsChecked = actual;
                UpdateLabel(StatusGpuIdle, actual, "Desativado", "Ativo");
                if (Application.Current.MainWindow is MainWindow error)
                    error.ShowError("GPU Idle", ex.Message);
            }
        }

        private async void ChkPowerLatency_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            bool targetActive = ChkPowerLatency.IsChecked == true;
            try
            {
                bool success = await Task.Run(() =>
                {
                    bool written = targetActive ? SystemTweaks.SetGpuPowerLatency() : SystemTweaks.RevertGpuPowerLatency();
                    return written && SystemTweaks.IsGpuPowerLatencySet() == targetActive;
                });
                await RefreshGpuSectionAsync();
                bool actual = ChkPowerLatency.IsChecked == true;
                if (!success || actual != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow error) error.ShowError("GPU Power Latency", "O Registro não confirmou a alteração. O controle foi restaurado ao estado real.");
                    return;
                }
                RecordTweak("PowerLatency", actual);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", targetActive ? "GPU Power Latency: Priorizar Latência" : "GPU Power Latency: Padrão");
            }
            catch (Exception ex)
            {
                Logger.LogError("PowerLatency", ex.Message);
                bool actual = !targetActive;
                try { actual = await Task.Run(SystemTweaks.IsGpuPowerLatencySet); } catch { }
                ChkPowerLatency.IsChecked = actual;
                UpdateLabel(StatusPowerLatency, actual, "Latência (1)", "Padrão (0)");
                if (Application.Current.MainWindow is MainWindow error)
                    error.ShowError("GPU Power Latency", ex.Message);
            }
        }

        private async void ChkL2Cache_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkL2Cache.IsChecked == true;
                Logger.Log($"[TWEAK] L2Cache clique: alvo={(targetActive ? "aplicar" : "reverter")}");
                var result = await Task.Run(() =>
                {
                    if (targetActive)
                    {
                        bool success = SystemTweaks.TryApplyAutoCacheTweak(out int sizeKb);
                        return (Success: success, Message: success ? $"Cache L2 aplicado: {sizeKb} KB." : "Não foi possível detectar e gravar o cache L2 da CPU.");
                    }

                    SystemTweaks.RevertRegistryValue(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "SecondLevelDataCache");
                    bool reverted = !SystemTweaks.IsSecondLevelDataCacheSet();
                    return (Success: reverted, Message: reverted ? "Cache L2 restaurado para o padrão." : "O Windows não confirmou a remoção do valor L2.");
                });
                Logger.Log($"[TWEAK] L2Cache resultado: sucesso={result.Success} mensagem={result.Message}");
                if (!result.Success)
                {
                    ChkL2Cache.IsChecked = !targetActive;
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("CACHE L2", result.Message);
                    return;
                }

                UpdateLabel(StatusL2Cache, targetActive, "Aplicado", "Padrão");
                TweakRegistry.SaveTweakState("L2Cache", targetActive);
                RecordTweak("L2Cache", targetActive);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("CACHE L2", result.Message);
            }
            catch (Exception ex)
            {
                Logger.LogError("L2Cache", ex.Message);
                bool actual = false;
                try { actual = await Task.Run(SystemTweaks.IsSecondLevelDataCacheSet); } catch { }
                ChkL2Cache.IsChecked = actual;
                UpdateLabel(StatusL2Cache, actual, "Aplicado", "Padrão");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("CACHE L2", ex.Message);
            }
        }

        private async void ChkRmCacheLoc_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkRmCacheLoc.IsChecked == true;
                var result = await Task.Run(() => SystemTweaks.ToggleRmCacheLocTweak());
                if (!result.Success)
                {
                    bool actual = !targetActive;
                    try { actual = await Task.Run(SystemTweaks.IsRmCacheLocSet); } catch { }
                    ChkRmCacheLoc.IsChecked = actual;
                    UpdateLabel(StatusRmCacheLoc, actual, "Aplicado", "Padrão");
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("RMCACHELOC", result.Message);
                }
                else
                {
                    UpdateLabel(StatusRmCacheLoc, targetActive, "Aplicado", "Padrão");

                RecordTweak("RmCacheLoc", targetActive);
                    InfoRmCacheLoc.Text = targetActive
                        ? $"Aplicado: {Environment.ProcessorCount} núcleos lógicos (NVIDIA)."
                        : "Configurado com o numero de nucleos logicos.";
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowInfo("RMCACHELOC", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("RmCacheLoc", ex.Message);
                bool actual = false;
                try { actual = await Task.Run(SystemTweaks.IsRmCacheLocSet); } catch { }
                ChkRmCacheLoc.IsChecked = actual;
                UpdateLabel(StatusRmCacheLoc, actual, "Aplicado", "Padrão");
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("RMCACHELOC", ex.Message);
            }
        }

        private async void ChkNagle_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkNagle.IsChecked == true;
                var result = await Task.Run(() => targetActive
                    ? SystemTweaks.DisableNagleAlgorithm()
                    : SystemTweaks.RevertNagleAlgorithm());
                if (!result.Success)
                {
                    bool actual = !targetActive;
                    try { actual = await Task.Run(SystemTweaks.IsNagleAlgorithmDisabled); } catch { }
                    ChkNagle.IsChecked = actual;
                    UpdateLabel(StatusNagle, actual, "Aplicado", "Padrão");
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("NAGLE", result.Message);
                }
                else
                {
                    UpdateLabel(StatusNagle, targetActive, "Aplicado", "Padrão");

                    RecordTweak("Nagle", targetActive);
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowInfo("NAGLE", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Nagle", ex.Message);
                bool actual = false;
                try { actual = await Task.Run(SystemTweaks.IsNagleAlgorithmDisabled); } catch { }
                ChkNagle.IsChecked = actual;
                UpdateLabel(StatusNagle, actual, "Aplicado", "Padrão");
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("NAGLE", ex.Message);
            }
        }

        private async void ChkCoreParking_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("CoreParking", ChkCoreParking, StatusCoreParking,
                target =>
                {
                    if (target)
                    {
                        var result = SystemTweaks.DisableCoreParking();
                        if (!result.Success)
                            throw new InvalidOperationException(result.Message);
                    }
                    else if (GamingLatencyPowerProfile.HasPendingAdjustment)
                    {
                        if (!GamingLatencyPowerProfile.TryRestore(out string message))
                            throw new InvalidOperationException(message);
                    }
                    else
                    {
                        // O plano atual pode já vir com 100% (ex.: Bitsum) sem o Kit ter
                        // alterado nada. Nesse caso o clique em "desligar" precisa reativar
                        // o Core Parking de verdade, e não desaparecer sem explicação.
                        if (!GamingLatencyPowerProfile.TryEnableCoreParkingDefault(out _, out string message))
                            throw new InvalidOperationException(message);
                    }
                },
                SystemTweaks.IsCoreParkingDisabled,
                "Aplicado", "Padrão",
                "Core Parking desativado. Todos os núcleos permanecem ativos.",
                "Core Parking restaurado para padrão.");
        }

        private async void ChkHags_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkHags.IsChecked == true;
                var result = await Task.Run(() =>
                {
                    if (targetActive) return SystemTweaks.EnableHags();
                    SystemTweaks.RevertHags();
                    return (Success: !SystemTweaks.IsHagsEnabled(), Message: "HAGS voltou ao padrão do Windows.");
                });
                bool actual = await Task.Run(SystemTweaks.IsHagsEnabled);
                ChkHags.IsChecked = actual;
                if (!result.Success || actual != targetActive)
                {
                    UpdateLabel(StatusHags, actual, "Ativado (2)", "Não compatível / padrão");
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("HAGS", result.Success ? "O Windows não confirmou a alteração do HAGS. O controle foi sincronizado com o estado real." : result.Message);
                    return;
                }
                UpdateLabel(StatusHags, targetActive, "Solicitado (reiniciar)", "Padrão");

                RecordTweak("Hags", targetActive);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", result.Message);
            }
            catch (Exception ex)
            {
                Logger.LogError("HAGS", ex.Message);
                bool actual = false;
                try { actual = await Task.Run(SystemTweaks.IsHagsEnabled); } catch { }
                ChkHags.IsChecked = actual;
                UpdateLabel(StatusHags, actual, "Ativado (2)", "Não compatível / padrão");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("HAGS", ex.Message);
            }
        }

        private async void ChkTdr_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkTdr.IsChecked == true;
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.IncreaseTdrDelay();
                    else SystemTweaks.RevertTdrDelay();
                });
                bool applied = await Task.Run(SystemTweaks.IsTdrDelayIncreased);
                if (applied != targetActive)
                {
                    ChkTdr.IsChecked = applied;
                    UpdateLabel(StatusTdr, applied, "10s (diagnóstico)", "Padrão (2s)");
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("TDR", "O Windows não confirmou a alteração de TdrDelay. O controle foi sincronizado com o estado real.");
                    return;
                }
                UpdateLabel(StatusTdr, applied, "10s (diagnóstico)", "Padrão (2s)");

                RecordTweak("Tdr", applied);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("GPU", targetActive
                        ? "TdrDelay definido para 10s. Reinicie para aplicar; isso pode prolongar o congelamento se a GPU realmente travar."
                        : "TdrDelay voltou ao padrão do Windows.");
            }
            catch (Exception ex)
            {
                Logger.LogError("Tdr", ex.Message);
                bool applied = false;
                try { applied = await Task.Run(SystemTweaks.IsTdrDelayIncreased); } catch { }
                ChkTdr.IsChecked = applied;
                UpdateLabel(StatusTdr, applied, "10s (diagnóstico)", "Padrão (2s)");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("TDR", ex.Message);
            }
        }

        private async void ChkIoLock_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("IoLock", ChkIoLock, StatusIoLock,
                target => { if (target) SystemTweaks.SetIoPageLockLimit(); else SystemTweaks.RevertIoPageLockLimit(); },
                SystemTweaks.IsIoPageLockLimitSet,
                "8192 KB", "Padrão",
                "IoPageLockLimit=8192 KB",
                "IoPageLockLimit: Padrão");
        }

        private async void ChkInputQueue_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("InputQueue", ChkInputQueue, StatusInputQueue,
                target => { if (target) SystemTweaks.IncreaseInputQueueSize(); else SystemTweaks.RevertInputQueueSize(); },
                SystemTweaks.IsInputQueueSizeIncreased,
                "200", "Padrão (100)",
                "Fila de input aumentada para 200",
                "Fila de input: Padrão");
        }

        // --- NVIDIA PowerMizer ---
        private async void ChkPowerMizer_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkPowerMizer.IsChecked == true;
                ChkPowerMizer.IsEnabled = false;
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.ApplyNvidiaPowerMizerMaxPerformance();
                    else SystemTweaks.RevertNvidiaPowerMizer();
                });
                bool newState = await Task.Run(() => SystemTweaks.IsNvidiaPowerMizerMaxPerformance());
                UpdateLabel(StatusPowerMizer, newState, "Max Perf", "Padrão");
                ChkPowerMizer.IsChecked = newState;
                if (newState != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("NVIDIA PowerMizer", "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak("PowerMizer", newState);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("NVIDIA", newState ? "PowerMizer: Máximo desempenho (reinício necessário)" : "PowerMizer restaurado");
            }
            catch (Exception ex)
            {
                Logger.LogError("PowerMizer", ex.Message);
                bool newState = false;
                try { newState = await Task.Run(SystemTweaks.IsNvidiaPowerMizerMaxPerformance); } catch { }
                ChkPowerMizer.IsChecked = newState;
                UpdateLabel(StatusPowerMizer, newState, "Max Perf", "Padrão");
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("NVIDIA PowerMizer", ex.Message);
            }
            finally { ChkPowerMizer.IsEnabled = true; }
        }

        // --- NVMe Latency ---
        private async void ChkNvMe_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkNvMe.IsChecked == true;
                ChkNvMe.IsEnabled = false;
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.ApplyNvMeLatencyTweaks();
                    else SystemTweaks.RevertNvMeLatencyTweaks();
                });
                bool newState = await Task.Run(() => SystemTweaks.IsNvMeLatencyOptimized());
                UpdateLabel(StatusNvMe, newState, "Otimizado", "Padrão");
                ChkNvMe.IsChecked = newState;
                if (newState != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("NVMe", "O Windows não confirmou a alteração D3Handoff. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak("NvMe", newState);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("NVME", newState ? "NVMe latency otimizado (D3Handoff=1)" : "NVMe restaurado");
            }
            catch (Exception ex)
            {
                Logger.LogError("NvMe", ex.Message);
                bool newState = false;
                try { newState = await Task.Run(SystemTweaks.IsNvMeLatencyOptimized); } catch { }
                ChkNvMe.IsChecked = newState;
                UpdateLabel(StatusNvMe, newState, "Otimizado", "Padrão");
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("NVMe", ex.Message);
            }
            finally { ChkNvMe.IsEnabled = true; }
        }

        // --- GPU DPC Latency ---
        private async void ChkDpcLatency_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkDpcLatency.IsChecked == true;
                ChkDpcLatency.IsEnabled = false;
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.ApplyGpuDpcLatencyTweaks();
                    else SystemTweaks.RevertGpuDpcLatencyTweaks();
                });
                bool newState = await Task.Run(() => SystemTweaks.IsGpuDpcLatencyLow());
                UpdateLabel(StatusDpcLatency, newState, "IRQ8=1", "Padrão");
                ChkDpcLatency.IsChecked = newState;
                if (newState != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("DPC LATENCY", "O Windows não confirmou a alteração de IRQ8. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak("DpcLatency", newState);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("DPC LATENCY", newState ? "IRQ8 Priority=1 aplicado" : "DPC Latency restaurado");
            }
            catch (Exception ex)
            {
                Logger.LogError("DpcLatency", ex.Message);
                bool newState = false;
                try { newState = await Task.Run(SystemTweaks.IsGpuDpcLatencyLow); } catch { }
                ChkDpcLatency.IsChecked = newState;
                UpdateLabel(StatusDpcLatency, newState, "IRQ8=1", "Padrão");
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("DPC LATENCY", ex.Message);
            }
            finally { ChkDpcLatency.IsEnabled = true; }
        }

        // --- Memory Prioritization ---
        private async void ChkMemPriority_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkMemPriority.IsChecked == true;
                ChkMemPriority.IsEnabled = false;
                await Task.Run(() =>
                {
                    if (targetActive) SystemTweaks.ApplyMemoryPrioritizationDse();
                    else SystemTweaks.RevertMemoryPrioritizationDse();
                });
                bool newState = await Task.Run(() => SystemTweaks.IsMemoryPrioritizationDse());
                UpdateLabel(StatusMemPriority, newState, "Em RAM", "Padrão");
                ChkMemPriority.IsChecked = newState;
                if (newState != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("MEMORIA", "O Windows não confirmou a alteração de Memory Prioritization. O controle foi sincronizado com o estado real.");
                    return;
                }
                RecordTweak("MemPriority", newState);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("MEMORIA", newState ? "Kernel mantido em RAM (reinício necessário)" : "Memory Prioritization restaurado");
            }
            catch (Exception ex)
            {
                Logger.LogError("MemPriority", ex.Message);
                bool newState = false;
                try { newState = await Task.Run(SystemTweaks.IsMemoryPrioritizationDse); } catch { }
                ChkMemPriority.IsChecked = newState;
                UpdateLabel(StatusMemPriority, newState, "Em RAM", "Padrão");
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("MEMORIA", ex.Message);
            }
            finally { ChkMemPriority.IsEnabled = true; }
        }

        private async void ChkStartupDelay_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("StartupDelay", ChkStartupDelay, StatusStartupDelay,
                target => { if (target) SystemTweaks.OptimizeStartupDelay(); else SystemTweaks.RevertStartupDelay(); },
                SystemTweaks.IsStartupDelayOptimized,
                "Removido", "Padrão",
                "Startup delay removido (0ms)",
                "Startup delay: Padrão");
        }

        private async void ChkFastStartup_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("FastStartup", ChkFastStartup, StatusFastStartup,
                target => { if (target) SystemTweaks.DisableFastStartup(); else SystemTweaks.EnableFastStartup(); },
                SystemTweaks.IsFastStartupDisabled,
                "Desativado", "Ativo",
                "Fast Startup desativado (desligamento completo)",
                "Fast Startup: Padrão");
        }

        private async void ChkBootMenu_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("BootMenu", ChkBootMenu, StatusBootMenu,
                target => { if (target) SystemTweaks.SetBootMenuTimeoutZero(); else SystemTweaks.RevertBootMenuTimeout(); },
                SystemTweaks.IsBootMenuTimeoutZero,
                "0s", "Padrão (30s)",
                "Boot menu timeout: 0s",
                "Boot menu timeout: 30s");
        }

        private async void ChkNumLock_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("NumLock", ChkNumLock, StatusNumLock,
                target => { if (target) SystemTweaks.EnableNumLockOnStartup(); else SystemTweaks.DisableNumLockOnStartup(); },
                SystemTweaks.IsNumLockOnStartupEnabled,
                "Ativado", "Desativado",
                "NumLock ativado na inicialização",
                "NumLock desativado na inicialização");
        }

        private async void ChkWaitToKillService_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("WaitToKillService", ChkWaitToKillService, StatusWaitToKillService,
                target => { if (target) SystemTweaks.OptimizeWaitToKillService(); else SystemTweaks.RevertWaitToKillService(); },
                SystemTweaks.IsWaitToKillServiceOptimized,
                "2s", "Padrão (5s)",
                "WaitToKillService: 2s",
                "WaitToKillService: Padrão (5s)");
        }

        private async void ChkQuickAppKill_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("QuickAppKill", ChkQuickAppKill, StatusQuickAppKill,
                target => { if (target) SystemTweaks.ApplyQuickAppKill(); else SystemTweaks.RevertQuickAppKill(); },
                SystemTweaks.IsQuickAppKillApplied,
                "Ativado", "Padrão",
                "Quick App Kill: Ativado",
                "Quick App Kill: Padrão");
        }

        private async void ChkClearPageFile_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("ClearPageFile", ChkClearPageFile, StatusClearPageFile,
                target => { if (target) SystemTweaks.DisableClearPageFile(); else SystemTweaks.EnableClearPageFile(); },
                SystemTweaks.IsClearPageFileDisabled,
                "Desativado", "Padrão",
                "Limpeza de PageFile: Desativada",
                "Limpeza de PageFile: Padrão");
        }

        private async void ChkVerboseStatus_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("VerboseStatus", ChkVerboseStatus, StatusVerboseStatus,
                target => { if (target) SystemTweaks.EnableVerboseStatus(); else SystemTweaks.DisableVerboseStatus(); },
                SystemTweaks.IsVerboseStatusEnabled,
                "Detalhado", "Oculto",
                "VerboseStatus: Ativado (mensagens detalhadas)",
                "VerboseStatus: Oculto");
        }

        private async void ChkMenuDelay_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("MenuDelay", ChkMenuDelay, StatusMenuDelay,
                target => { if (target) SystemTweaks.OptimizeMenuShowDelay(); else SystemTweaks.RevertMenuShowDelay(); },
                SystemTweaks.IsMenuShowDelayOptimized,
                "0ms", "Padrão (400ms)",
                "MenuShowDelay: 0ms (instantâneo)",
                "MenuShowDelay: Padrão (400ms)");
        }

        private async void ChkVisualFX_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("VisualFX", ChkVisualFX, StatusVisualFX,
                target => { if (target) SystemTweaks.OptimizeVisualFX(); else SystemTweaks.RevertVisualFX(); },
                SystemTweaks.IsVisualFXOptimized,
                "Máximo", "Padrão",
                "Animações visuais: Desativadas",
                "Animações visuais: Padrão");
        }

        private async void ChkExplorerLaunchTo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loadCompleted) return;
            try
            {
                int value = ChkExplorerLaunchTo.SelectedIndex;
                await Task.Run(() => SystemTweaks.SetExplorerLaunchTo(value));
                var label = value == 0 ? "Acesso Rápido" : value == 1 ? "Este Computador" : "Downloads";
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("EXPLORER", $"Explorer abre em: {label}");
            }
            catch (Exception ex)
            {
                Logger.LogError("ExplorerLaunchTo", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("EXPLORER", ex.Message);
            }
        }

        private async void ChkIconCache_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("IconCache", ChkIconCache, StatusIconCache,
                target => { if (target) SystemTweaks.IncreaseIconCache(); else SystemTweaks.ResetIconCache(); },
                SystemTweaks.IsIconCacheIncreased,
                "8192 KB", "Padrão",
                "Cache de ícones: 8192 KB",
                "Cache de ícones: Padrão");
        }

        private async void ChkPCA_Click(object sender, RoutedEventArgs e)
        {
            await ToggleVerifiedAsync("PCA", ChkPCA, StatusPCA,
                target => { if (target) SystemTweaks.DisablePCA(); else SystemTweaks.EnablePCA(); },
                SystemTweaks.IsPCADisabled,
                "Desativado", "Ativo",
                "PCA: Desativado",
                "PCA: Ativo (padrão)");
        }

        // ── Switch 💀/✅ de saúde do Explorer ──
        // ✅ direita (verde) = tudo no padrão. Detecção: page load + após cada ação.
        private void UpdateExplorerHealth(bool dirty, string causes = "")
        {
            if (dirty)
            {
                string details = string.IsNullOrWhiteSpace(causes) ? "configuração de visualização alterada" : causes;
                TxtExplorerHealth.Text = $"💀 Explorer prejudicado ({details}). Fotos mostram só o ícone do app e/ou pastas sem Hoje/Ontem. Use REPARAR EXPLORER abaixo.";
                TxtExplorerHealth.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6A, 0x5E));
            }
            else
            {
                TxtExplorerHealth.Text = "✅ Tudo saudável: miniaturas e agrupamento por data funcionando no padrão do Windows.";
                TxtExplorerHealth.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7E, 0xD0, 0x7E));
            }
        }

        // ── Card "VISUAL DO EXPLORER": 1 botão de reparo COMPLETO ──
        // Corrige 'fotos aparecem só com o ícone do app' nas 3 causas reais:
        //   1. IconsOnly / DisableThumbnailCache (opções 'sempre mostrar ícones' e
        //      'não usar cache de miniaturas' desmarcadas);
        //   2. Views por pasta criadas COM os tweaks ligados (a pasta lembra
        //      'icons only') — apagadas com segurança via ResetSavedFolderViews;
        //   3. Cache de miniaturas corrompido (thumbcache_*.db) — apagado.
        // ResetSavedFolderViews preserva o template global (AllFolders) E o bag 1
        // (Bags\1\Desktop) — as POSIÇÕES dos ícones da área de trabalho ficam
        // intactas (fix 06/09). Afeta views, NÃO dados: fotos/arquivos nunca são tocados.
        private async void BtnRestoreExplorerVisual_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                var mw = Application.Current.MainWindow as MainWindow;
                if (mw == null) { return; }

                if (!await mw.ShowConfirmationDialog(
                    "REPARAR EXPLORER?\n\n" +
                    "• Fotos e vídeos voltam a mostrar preview (miniatura).\n" +
                    "• Agrupamento por data (Hoje/Ontem) volta nas pastas.\n" +
                    "• Reconstrói o cache de miniaturas (corrige previews que não carregam).\n" +
                    "• Nenhum arquivo é apagado — só caches e configurações de visual.\n" +
                    "• As posições dos ícones da área de trabalho são preservadas.\n" +
                    "• O explorer.exe será reiniciado ao final (desktop pisca 1x)."))
                {
                    return;
                }

                BtnRestoreExplorerVisual.IsEnabled = false;
                BtnRestoreExplorerVisual.Content = "⏳ Reparando...";
                TxtExplorerHealth.Text = "⏳ Reparando...";
                TxtExplorerHealth.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xB8, 0x4E));

                await Task.Run(() =>
                {
                    // 1. Registro: opções que desligam miniaturas/detecção de tipo
                    SystemTweaks.RestoreExplorerThumbnails();      // IconsOnly + DisableThumbnailCache removidos
                    SystemTweaks.RestoreExplorerFolderDiscovery(); // FolderType=NotSpecified removido
                    // 2. Views por pasta criadas enquanto os tweaks estavam ligados
                    //    (a pasta lembra 'icons only') — preserva o template global
                    SystemTweaks.ResetSavedFolderViews();
                });

                // 3. Cache de miniaturas/ícones corrompido: a sequência encerra e
                // reinicia Explorer, limpa cache e aguarda o shell. Antes, os 3,1 s
                // de Thread.Sleep + processos síncronos eram executados na UI thread.
                var (cachesDeleted, dirty) = await Task.Run(() =>
                {
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(800);
                    int deleted = SystemTweaks.ClearThumbnailAndIconCache();
                    System.Threading.Thread.Sleep(500);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);

                    System.Threading.Thread.Sleep(800);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(1000);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);

                    bool stillDirty = SystemTweaks.IsExplorerFolderDiscoveryDisabled() ||
                        SystemTweaks.IsExplorerThumbnailsDisabled() || SystemTweaks.IsThumbnailCacheDisabled();
                    return (deleted, stillDirty);
                });

                UpdateExplorerHealth(dirty);
                BtnRestoreExplorerVisual.Content = "✔ REPARADO";
                if (dirty) Logger.LogWarning("Explorer", "Reparo executado mas valores de tweak ainda detectados — outra ferramenta pode tê-los regravado.");

                mw.ShowSuccess("EXPLORER", $"Explorer reparado! Miniaturas, agrupamento por data e cache reconstruídos ({cachesDeleted} arquivos de cache apagados). Nenhum arquivo foi apagado.");

                // Reabilita o botão após alguns segundos (pode ser preciso reparar de novo
                // se outra ferramenta regravar os valores)
                await Task.Delay(4000);
                BtnRestoreExplorerVisual.IsEnabled = true;
                BtnRestoreExplorerVisual.Content = "REPARAR EXPLORER";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); BtnRestoreExplorerVisual.IsEnabled = true; BtnRestoreExplorerVisual.Content = "REPARAR EXPLORER"; }
        }

        private async void ChkExplorerAutoTurbo_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool targetActive = ChkExplorerAutoTurbo.IsChecked == true;
                var tray = (Application.Current.MainWindow as MainWindow)?.TrayService;
                if (tray == null)
                {
                    ChkExplorerAutoTurbo.IsChecked = !targetActive;
                    if (Application.Current.MainWindow is MainWindow noTrayWindow)
                        noTrayWindow.ShowError("EXPLORER", "O serviço da bandeja não está disponível nesta janela; o Turbo Explorer automático não foi alterado.");
                    return;
                }
                ChkExplorerAutoTurbo.IsEnabled = false;
                await Task.Run(() =>
                {
                    tray.ExplorerAutoTurbo = targetActive;
                    tray.SaveSettings();
                });
                bool actual = tray.ExplorerAutoTurbo;
                ChkExplorerAutoTurbo.IsChecked = actual;
                UpdateLabel(StatusExplorerAutoTurbo, actual, "Automático", "Manual");
                if (actual != targetActive)
                {
                    if (Application.Current.MainWindow is MainWindow notSaved)
                        notSaved.ShowError("EXPLORER", "O serviço da bandeja não confirmou a preferência do Turbo Explorer automático. O controle foi sincronizado com o estado real.");
                    return;
                }

                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("EXPLORER", targetActive
                        ? "Turbo Explorer automático ATIVADO — quando o explorer.exe reiniciar (login/crash), o Kit aplica o F11 re-render sozinho na 1ª pasta aberta. 'Ir direto ao arquivo' continua instantâneo após reboot."
                        : "Turbo Explorer automático DESATIVADO — o F11 só será aplicado manualmente (item ⚡ Turbo Explorer do tray ou Ctrl+F11).");
            }
            catch (Exception ex)
            {
                Logger.LogError("ExplorerAutoTurbo", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("EXPLORER", ex.Message);
            }
            finally { ChkExplorerAutoTurbo.IsEnabled = true; }
        }

        // ── Seção Privacidade & Telemetria (recolhível) ───────────────

        private void TglPrivacySection_Click(object sender, RoutedEventArgs e)
        {
            bool expand = PanelPrivacySection.Visibility == Visibility.Collapsed;
            PanelPrivacySection.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            if (FindName("PrivacyChevron") is System.Windows.Controls.TextBlock chevron)
                chevron.Text = expand ? "▼" : "▶";
        }

        // ── Top Achados 2025 ──────────────────────────────────────────

        private async void ApplyTopAchado(string name, Action apply, Action revert, TextBlock status, System.Windows.Controls.CheckBox chk, Func<bool> verify)
        {
            bool targetActive = chk.IsChecked == true;
            if (!_loadCompleted)
            {
                RejectWhileLoading(chk);
                return;
            }
            chk.IsEnabled = false;
            UpdateLabel(status, false, "Processando...", "Processando...");
            try
            {
                await Task.Run(() => { if (targetActive) apply(); else revert(); });
                bool success = await Task.Run(verify) == targetActive;
                if (!success)
                {
                    bool actualState = await Task.Run(verify);
                    chk.IsChecked = actualState;
                    UpdateLabel(status, actualState, "Aplicado", "Padrão");
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(name, "O Windows não confirmou o estado solicitado. A opção visual foi restaurada.");
                    return;
                }
                UpdateLabel(status, targetActive, "Aplicado", "Padrão");
                RecordTweak(name, targetActive);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowInfo("TOP ACHADOS", $"{name}: {(targetActive ? "aplicado" : "revertido ao padrão")}");
            }
            catch (Exception ex)
            {
                bool actualState = !targetActive;
                try { actualState = await Task.Run(verify); }
                catch (Exception verifyEx)
                {
                    Logger.LogWarning("TweaksPage", $"Não foi possível reler {name} após falha: {verifyEx.Message}");
                }
                chk.IsChecked = actualState;
                UpdateLabel(status, actualState, "Aplicado", "Padrão");
                Logger.LogError("TweaksPage", $"{name}: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(name, ex.Message);
            }
            finally { chk.IsEnabled = true; }
        }

        private void ChkSleepStudy_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Sleep Study",
            () => SystemTweaks.DisableSleepStudy(), () => SystemTweaks.EnableSleepStudy(), StatusSleepStudy, ChkSleepStudy,
            () => SystemTweaks.IsSleepStudyDisabled());

        private void ChkNtfsPerf_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("NTFS Performance",
            () => SystemTweaks.OptimizeNtfsPerformance(), () => SystemTweaks.RevertNtfsPerformance(), StatusNtfsPerf, ChkNtfsPerf,
            () => SystemTweaks.IsNtfsOptimized());

        private void ChkFth_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Fault Tolerant Heap",
            () => SystemTweaks.DisableFaultTolerantHeap(), () => SystemTweaks.EnableFaultTolerantHeap(), StatusFth, ChkFth,
            () => SystemTweaks.IsFthDisabled());

        private void ChkRecallAI_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Recall/IA",
            () => SystemTweaks.DisableWindowsAIAnalysis(), () => SystemTweaks.EnableWindowsAIAnalysis(), StatusRecallAI, ChkRecallAI,
            () => SystemTweaks.IsWindowsAIAnalysisDisabled());

        private void ChkDeliveryOpt_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Delivery Optimization",
            () => SystemTweaks.RestrictDeliveryOptimization(), () => SystemTweaks.RevertDeliveryOptimization(), StatusDeliveryOpt, ChkDeliveryOpt,
            () => SystemTweaks.IsDeliveryOptimizationRestricted());

        private void ChkActivityFeed_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Activity Feed",
            () => SystemTweaks.DisableActivityFeed(), () => SystemTweaks.EnableActivityFeed(), StatusActivityFeed, ChkActivityFeed,
            () => SystemTweaks.IsActivityFeedDisabled());

        private void ChkLaunchTrack_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("App Launch Tracking",
            () => SystemTweaks.DisableAppLaunchTracking(), () => SystemTweaks.EnableAppLaunchTracking(), StatusLaunchTrack, ChkLaunchTrack,
            () => SystemTweaks.IsAppLaunchTrackingDisabled());

        private void ChkSpeech_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Fala Online",
            () => SystemTweaks.DisableOnlineSpeechRecognition(), () => SystemTweaks.EnableOnlineSpeechRecognition(), StatusSpeech, ChkSpeech,
            () => SystemTweaks.IsOnlineSpeechRecognitionDisabled());

        private void ChkLockCam_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Câmera Lock Screen",
            () => SystemTweaks.DisableLockScreenCamera(), () => SystemTweaks.EnableLockScreenCamera(), StatusLockCam, ChkLockCam,
            () => SystemTweaks.IsLockScreenCameraDisabled());

        private void ChkPerfTrack_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("PerfTrack",
            () => SystemTweaks.DisablePerfTrack(), () => SystemTweaks.EnablePerfTrack(), StatusPerfTrack, ChkPerfTrack,
            () => SystemTweaks.IsPerfTrackDisabled());

        private void ChkExperiment_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Experimentação MS",
            () => SystemTweaks.DisableExperimentation(), () => SystemTweaks.EnableExperimentation(), StatusExperiment, ChkExperiment,
            () => SystemTweaks.IsExperimentationDisabled());

        private void ChkRsop_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("RSoP Logging",
            () => SystemTweaks.DisableRsopLogging(), () => SystemTweaks.EnableRsopLogging(), StatusRsop, ChkRsop,
            () => SystemTweaks.IsRsopLoggingDisabled());

        private void ChkWmp_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Telemetria WMP",
            () => SystemTweaks.DisableWmpTelemetry(), () => SystemTweaks.EnableWmpTelemetry(), StatusWmp, ChkWmp,
            () => SystemTweaks.IsWmpTelemetryDisabled());

        private void ChkMaintenance_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Manutenção Automática",
            () => SystemTweaks.ConfigureAutomaticMaintenance(), () => SystemTweaks.RevertAutomaticMaintenance(), StatusMaintenance, ChkMaintenance,
            () => SystemTweaks.IsAutomaticMaintenanceConfigured());

        private void ChkStorageSense_Click(object sender, RoutedEventArgs e) => ApplyTopAchado("Storage Sense",
            () => SystemTweaks.DisableStorageSense(), () => SystemTweaks.EnableStorageSense(), StatusStorageSense, ChkStorageSense,
            () => SystemTweaks.IsStorageSenseDisabled());

        private async void ChkReserveStorage_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(sender);
                return;
            }
            try
            {
                bool disable = ChkReserveStorage.IsChecked == true;
                ChkReserveStorage.IsEnabled = false;
                UpdateLabel(StatusReserveStorage, false, "Processando...", "Processando...");
                var (ok, msg) = await Task.Run(() => disable
                    ? SystemTweaks.DisableReservedStorage()
                    : SystemTweaks.EnableReservedStorage());
                bool actual = await Task.Run(SystemTweaks.IsReservedStorageDisabled);
                if (ok && actual == disable)
                {
                    ChkReserveStorage.IsChecked = actual;
                    UpdateLabel(StatusReserveStorage, actual, "Liberado", "Reservado");
                    RecordTweak("Reserved Storage", actual);
                    if (Application.Current.MainWindow is MainWindow mw) mw.ShowInfo("RESERVED STORAGE", msg);
                }
                else
                {
                    // reverte o checkbox visual se falhou
                    ChkReserveStorage.IsChecked = actual;
                    UpdateLabel(StatusReserveStorage, actual, "Liberado", "Reservado");
                    if (Application.Current.MainWindow is MainWindow mw) mw.ShowError("RESERVED STORAGE", ok ? "O estado real não corresponde ao solicitado." : msg);
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Unknown", $"ReservedStorage: {ex.Message}");
                try
                {
                    bool actual = await Task.Run(SystemTweaks.IsReservedStorageDisabled);
                    ChkReserveStorage.IsChecked = actual;
                    UpdateLabel(StatusReserveStorage, actual, "Liberado", "Reservado");
                }
                catch { Logger.LogWarning("ReservedStorage", "Não foi possível reler o estado após a falha."); }
                if (Application.Current.MainWindow is MainWindow error) error.ShowError("RESERVED STORAGE", ex.Message);
            }
            finally { ChkReserveStorage.IsEnabled = true; }
        }

        // ── Manter Tweaks Apos Reboot ──────────────────────────────────

        private async void ChkMaintainTweaks_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = ChkMaintainTweaks.IsChecked == true;
            // Salvar todos os estados percorre dezenas de chaves: fora da thread de UI
            // para o clique nao parecer travado.
            ChkMaintainTweaks.IsEnabled = false;
            try
            {
                bool salvo = await Task.Run(() => TweakRegistry.SetMaintained(enabled));
                if (!salvo)
                {
                    ChkMaintainTweaks.IsChecked = !enabled;
                    if (Application.Current.MainWindow is MainWindow saveError)
                        saveError.ShowError("TWEAKS", "Não foi possível salvar a preferência de manutenção no Registro. A opção visual foi revertida.");
                    return;
                }
                if (enabled)
                {
                    var result = await Task.Run(() => TweakRegistry.SaveAllTweakStates());
                    if (Application.Current.MainWindow is MainWindow mw)
                    {
                        if (result.Failed == 0)
                            mw.ShowSuccess("TWEAKS", $"{result.Saved} estados salvos. Os tweaks ativos serão verificados e reaplicados a cada inicialização.");
                        else
                            mw.ShowInfo("TWEAKS", $"Atenção: {result.Saved} estados salvos; {result.Failed} não puderam ser lidos ou gravados. Consulte o log antes de confiar na manutenção automática.");
                    }
                }
                else
                {
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowInfo("TWEAKS", "Manutenção automática desativada. Tweaks não serão reaplicados no boot.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("TWEAKS", ex.Message);
                ChkMaintainTweaks.IsChecked = TweakRegistry.IsMaintained();
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("TWEAKS", ex.Message);
            }
            finally
            {
                ChkMaintainTweaks.IsEnabled = true;
            }
        }

        /// <summary>
        /// Records the current state of a tweak for persistence.
        /// Call at the end of each tweak Click handler when maintenance is enabled.
        /// </summary>
        private void RecordTweak(string name, bool active)
        {
            if (TweakRegistry.IsMaintained())
            {
                if (!TweakRegistry.SaveTweakState(name, active))
                    Logger.LogWarning("Tweaks", $"Não foi possível persistir o estado de {name}.");
            }
        }
    }
}
