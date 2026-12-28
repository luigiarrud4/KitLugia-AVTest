using System.Windows;
using System.Windows.Controls;
using KitLugia.Core;
using System.Threading.Tasks;

// Resolve ambiguidades de MessageBox/Application (System.Windows.Forms tambem referenciado)
using MessageBox = System.Windows.MessageBox;
using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    public partial class WinTunePage : Page
    {
        private bool _isWinTuneOperation;
        // true somente apos a 1a leitura real terminar com sucesso; bloqueia cliques
        // durante a carga para nao gravar sobre estados desconhecidos.
        private bool _loadCompleted;
        // Leitura real de cada toggle (mesma funcao usada na carga e na relevura).
        private readonly Dictionary<System.Windows.Controls.CheckBox, Func<bool>> _toggleReaders = new();

        public WinTunePage()
        {
            InitializeComponent();
            this.Unloaded += WinTunePage_Unloaded;
            this.Loaded += WinTunePage_Loaded;

            // Os botoezinhos "i" (InfoButtonStyle) mostram o texto no tooltip ao passar o mouse.
            // Aqui o clique neles abre o mesmo texto numa janela legivel (o conteudo da aba
            // so e materializado quando a aba e aberta, entao o gancho e por evento roteado).
            AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
                       new RoutedEventHandler(WinTunePage_InfoButtonClick), true);
        }

        /// <summary>Redireciona o clique nos botoezinhos "i" para o dialogo de informacao.</summary>
        private void WinTunePage_InfoButtonClick(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not System.Windows.Controls.Button btn) return;
            if (TryFindResource("InfoButtonStyle") is not Style infoStyle || !ReferenceEquals(btn.Style, infoStyle)) return;
            InfoButton_Click(btn, e);
        }

        private async void WinTunePage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isWinTuneOperation) return;
            _isWinTuneOperation = true;
            _loadCompleted = false;
            try
            {
                await LoadCurrentStatus();
            }
            catch (Exception ex)
            {
                Logger.LogError("WinTunePage_Loaded", ex.Message);
            }
            finally
            {
                _isWinTuneOperation = false;
            }
        }

        // Aplica fora da UI, rele o estado real e so mantem o switch ligado quando o
        // Windows confirma o valor solicitado; senao sincroniza com a realidade e avisa.
        private async Task ApplyVerifiedToggleAsync(System.Windows.Controls.CheckBox checkBox, Action<bool> apply)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(checkBox);
                return;
            }
            bool requested = checkBox.IsChecked == true;
            string title = checkBox.Name.StartsWith("Chk", StringComparison.Ordinal) ? checkBox.Name[3..] : checkBox.Name;
            checkBox.IsEnabled = false;
            try
            {
                await Task.Run(() => apply(requested));
                bool actual = await Task.Run(() => _toggleReaders.TryGetValue(checkBox, out var read) && read());
                checkBox.IsChecked = actual;
                if (actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(title, "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(title, ex.Message);
                checkBox.IsChecked = await ReadActualStateAsync(checkBox, !requested);
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(title, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }

        // Releitura protegida para blocos catch de async void: nao deixa excecao escapar ao Dispatcher.
        private async Task<bool> ReadActualStateAsync(System.Windows.Controls.CheckBox checkBox, bool fallback)
        {
            try
            {
                if (_toggleReaders.TryGetValue(checkBox, out var read))
                    return await Task.Run(read);
            }
            catch (Exception verifyEx)
            {
                Logger.LogWarning("Verificação", $"Falha ao reler estado após erro: {verifyEx.Message}");
            }
            return fallback;
        }

        private void RejectWhileLoading(object sender)
        {
            if (sender is System.Windows.Controls.CheckBox cb)
                cb.IsChecked = !(cb.IsChecked == true);
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowError("WIN TUNE", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        // === HANDLERS DE TOGGLE (funcionam na hora) ===

        private async void ChkDisableGameBar_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableGameBar, active =>
            {
                if (active)
                    SystemTweaks.DisableGameBar();
                else
                    SystemTweaks.EnableGameBar();
            });
        }

        private async void ChkAutoEndTasks_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkAutoEndTasks, active =>
            {
                if (active)
                    SystemTweaks.EnableAutoEndTasks();
                else
                    SystemTweaks.DisableAutoEndTasks();
            });
        }

        private async void ChkDisableAeDebug_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAeDebug, active =>
            {
                if (active)
                    SystemTweaks.DisableAeDebug();
                else
                    SystemTweaks.EnableAeDebug();
            });
        }

        private async void ChkDisableAnimationEffectMaxMin_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAnimationEffectMaxMin, active =>
            {
                if (active)
                    SystemTweaks.DisableAnimationEffectMaxMin();
                else
                    SystemTweaks.EnableAnimationEffectMaxMin();
            });
        }

        private async void ChkDisableAutoDefragIdle_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoDefragIdle, active =>
            {
                if (active)
                    SystemTweaks.DisableAutoDefragIdle();
                else
                    SystemTweaks.EnableAutoDefragIdle();
            });
        }

        private async void ChkDisableBackgroundApps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBackgroundApps, active =>
            {
                if (active)
                    SystemTweaks.DisableBackgroundApps();
                else
                    SystemTweaks.EnableBackgroundApps();
            });
        }

        private async void ChkDisableBootOptimize_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBootOptimize, active =>
            {
                if (active)
                    SystemTweaks.DisableBootOptimize();
                else
                    SystemTweaks.EnableBootOptimize();
            });
        }

        private async void ChkDisableCustomInking_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableCustomInking, active =>
            {
                if (active)
                    SystemTweaks.DisableCustomInking();
                else
                    SystemTweaks.EnableCustomInking();
            });
        }

        private async void ChkDisableCrashAutoReboot_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableCrashAutoReboot, active =>
            {
                if (active)
                    SystemTweaks.DisableCrashAutoReboot();
                else
                    SystemTweaks.EnableCrashAutoReboot();
            });
        }

        private async void ChkDisableErrorReporting_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableErrorReporting, active =>
            {
                if (active)
                    SystemTweaks.DisableErrorReporting();
                else
                    SystemTweaks.EnableErrorReporting();
            });
        }

        private async void ChkDisableGoogleUpdateTask_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableGoogleUpdateTask, active =>
            {
                if (active)
                    SystemTweaks.DisableGoogleUpdateTask();
                else
                    SystemTweaks.EnableGoogleUpdateTask();
            });
        }

        private async void ChkDisableLockScreen_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableLockScreen, active =>
            {
                if (active)
                    SystemTweaks.DisableLockScreen();
                else
                    SystemTweaks.EnableLockScreen();
            });
        }

        private async void ChkDisableLowDiskSpaceChecks_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableLowDiskSpaceChecks, active =>
            {
                if (active)
                    SystemTweaks.DisableLowDiskSpaceChecks();
                else
                    SystemTweaks.EnableLowDiskSpaceChecks();
            });
        }

        private async void ChkDisableMemoryPagination_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMemoryPagination, active =>
            {
                if (active)
                    SystemTweaks.DisableMemoryPagination();
                else
                    SystemTweaks.EnableMemoryPagination();
            });
        }

        private async void ChkDisableMenuShowDelay_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMenuShowDelay, active =>
            {
                if (active)
                    SystemTweaks.DisableMenuShowDelay();
                else
                    SystemTweaks.EnableMenuShowDelay();
            });
        }

        private async void ChkDisableMicrosoftEdgeUpdateTask_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMicrosoftEdgeUpdateTask, active =>
            {
                if (active)
                    SystemTweaks.DisableMicrosoftEdgeUpdateTask();
                else
                    SystemTweaks.EnableMicrosoftEdgeUpdateTask();
            });
        }

        private async void ChkDisablePrefetchParameters_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisablePrefetchParameters, active =>
            {
                if (active)
                    SystemTweaks.DisablePrefetchParameters();
                else
                    SystemTweaks.EnablePrefetchParameters();
            });
        }

        private async void ChkDisableScheduledDefrag_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableScheduledDefrag, active =>
            {
                if (active)
                    SystemTweaks.DisableScheduledDefrag();
                else
                    SystemTweaks.EnableScheduledDefrag();
            });
        }

        private async void ChkDisableShortcutText_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableShortcutText, active =>
            {
                if (active)
                    SystemTweaks.DisableShortcutText();
                else
                    SystemTweaks.EnableShortcutText();
            });
        }

        private async void ChkIoPageLockLimit_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkIoPageLockLimit, active =>
            {
                if (active)
                    SystemTweaks.EnableIoPageLockLimit();
                else
                    SystemTweaks.DisableIoPageLockLimit();
            });
        }

        private async void ChkLinkResolveIgnoreLinkInfo_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkLinkResolveIgnoreLinkInfo, active =>
            {
                if (active)
                    SystemTweaks.EnableLinkResolveIgnoreLinkInfo();
                else
                    SystemTweaks.DisableLinkResolveIgnoreLinkInfo();
            });
        }

        private async void ChkMouseHoverTime_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkMouseHoverTime, active =>
            {
                if (active)
                    SystemTweaks.EnableMouseHoverTime();
                else
                    SystemTweaks.DisableMouseHoverTime();
            });
        }

        private async void ChkNoInternetOpenWith_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkNoInternetOpenWith, active =>
            {
                if (active)
                    SystemTweaks.EnableNoInternetOpenWith();
                else
                    SystemTweaks.DisableNoInternetOpenWith();
            });
        }

        private async void ChkNoResolveSearch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkNoResolveSearch, active =>
            {
                if (active)
                    SystemTweaks.EnableNoResolveSearch();
                else
                    SystemTweaks.DisableNoResolveSearch();
            });
        }

        private async void ChkNoResolveTrack_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkNoResolveTrack, active =>
            {
                if (active)
                    SystemTweaks.EnableNoResolveTrack();
                else
                    SystemTweaks.DisableNoResolveTrack();
            });
        }

        private async void ChkNumLockonStartup_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkNumLockonStartup, active =>
            {
                if (active)
                    SystemTweaks.EnableNumLockonStartup();
                else
                    SystemTweaks.DisableNumLockonStartup();
            });
        }

        private async void ChkOptimizeNetworkTransfer_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkOptimizeNetworkTransfer, active =>
            {
                if (active)
                    SystemTweaks.EnableOptimizeNetworkTransfer();
                else
                    SystemTweaks.DisableOptimizeNetworkTransfer();
            });
        }

        private async void ChkOptimizeProcessorPerformance_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkOptimizeProcessorPerformance, active =>
            {
                if (active)
                    SystemTweaks.EnableOptimizeProcessorPerformance();
                else
                    SystemTweaks.DisableOptimizeProcessorPerformance();
            });
        }

        private async void ChkOptimizeRefreshPolicy_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkOptimizeRefreshPolicy, active =>
            {
                if (active)
                    SystemTweaks.EnableOptimizeRefreshPolicy();
                else
                    SystemTweaks.DisableOptimizeRefreshPolicy();
            });
        }

        private async void ChkShutdownAcceleration_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkShutdownAcceleration, active =>
            {
                if (active)
                    SystemTweaks.EnableShutdownAcceleration();
                else
                    SystemTweaks.DisableShutdownAcceleration();
            });
        }

        private async void ChkSnippingPrintScreen_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkSnippingPrintScreen, active =>
            {
                if (active)
                    SystemTweaks.EnableSnippingPrintScreen();
                else
                    SystemTweaks.DisableSnippingPrintScreen();
            });
        }

        // PRIVACY
        private async void ChkDisableWebSearch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWebSearch, active =>
            {
                if (active)
                    SystemTweaks.DisableWebSearch();
                else
                    SystemTweaks.EnableWebSearch();
            });
        }

        private async void ChkDisableMSACloudSearch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMSACloudSearch, active =>
            {
                if (active)
                    SystemTweaks.DisableMSACloudSearch();
                else
                    SystemTweaks.EnableMSACloudSearch();
            });
        }

        private async void ChkDisableAADCloudSearch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAADCloudSearch, active =>
            {
                if (active)
                    SystemTweaks.DisableAADCloudSearch();
                else
                    SystemTweaks.EnableAADCloudSearch();
            });
        }

        private async void ChkDisableDeviceSearchHistory_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableDeviceSearchHistory, active =>
            {
                if (active)
                    SystemTweaks.DisableDeviceSearchHistory();
                else
                    SystemTweaks.EnableDeviceSearchHistory();
            });
        }

        private async void ChkDisableDiagTrack_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableDiagTrack, active =>
            {
                if (active)
                    SystemTweaks.DisableDiagTrack();
                else
                    SystemTweaks.EnableDiagTrack();
            });
        }

        private async void ChkDiagnosticDataOff_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDiagnosticDataOff, active =>
            {
                if (active)
                    SystemTweaks.DiagnosticDataOff();
                else
                    SystemTweaks.DiagnosticDataOn();
            });
        }

        private async void ChkDisableAdsOnLockScreen_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAdsOnLockScreen, active =>
            {
                if (active)
                    SystemTweaks.DisableAdsOnLockScreen();
                else
                    SystemTweaks.EnableAdsOnLockScreen();
            });
        }

        private async void ChkDisableAutoInstallationApps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoInstallationApps, active =>
            {
                if (active)
                    SystemTweaks.DisableAutoInstallationApps();
                else
                    SystemTweaks.EnableAutoInstallationApps();
            });
        }

        private async void ChkDisableAutoplay_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoplay, active =>
            {
                if (active)
                    SystemTweaks.DisableAutoplay();
                else
                    SystemTweaks.EnableAutoplay();
            });
        }

        private async void ChkDisableVBSCodeIntegrity_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableVBSCodeIntegrity, active =>
            {
                if (active)
                    SystemTweaks.DisableVBSCodeIntegrity();
                else
                    SystemTweaks.EnableVBSCodeIntegrity();
            });
        }

        private async void ChkDisableOfferSuggestions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableOfferSuggestions, active =>
            {
                if (active)
                    SystemTweaks.DisableOfferSuggestions();
                else
                    SystemTweaks.EnableOfferSuggestions();
            });
        }

        private async void ChkDisablePersonalizedAdsStoreApps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisablePersonalizedAdsStoreApps, active =>
            {
                if (active)
                    SystemTweaks.DisablePersonalizedAdsStoreApps();
                else
                    SystemTweaks.EnablePersonalizedAdsStoreApps();
            });
        }

        private async void ChkDisableRemoteRegAccess_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableRemoteRegAccess, active =>
            {
                if (active)
                    SystemTweaks.DisableRemoteRegAccess();
                else
                    SystemTweaks.EnableRemoteRegAccess();
            });
        }

        private async void ChkDisableSettingsAppSuggestions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSettingsAppSuggestions, active =>
            {
                if (active)
                    SystemTweaks.DisableSettingsAppSuggestions();
                else
                    SystemTweaks.EnableSettingsAppSuggestions();
            });
        }

        private async void ChkDisableTailoredExperiences_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableTailoredExperiences, active =>
            {
                if (active)
                    SystemTweaks.DisableTailoredExperiences();
                else
                    SystemTweaks.EnableTailoredExperiences();
            });
        }

        private async void ChkDisableTipsAndSuggestions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableTipsAndSuggestions, active =>
            {
                if (active)
                    SystemTweaks.DisableTipsAndSuggestions();
                else
                    SystemTweaks.EnableTipsAndSuggestions();
            });
        }

        private async void ChkDisableWCE_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWCE, active =>
            {
                if (active)
                    SystemTweaks.DisableWCE();
                else
                    SystemTweaks.EnableWCE();
            });
        }

        private async void ChkDisableVisualStudioTelemetry_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableVisualStudioTelemetry, active =>
            {
                if (active)
                    SystemTweaks.DisableVisualStudioTelemetry();
                else
                    SystemTweaks.EnableVisualStudioTelemetry();
            });
        }

        private async void ChkDisableWindowsFeedback_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWindowsFeedback, active =>
            {
                if (active)
                    SystemTweaks.DisableWindowsFeedback();
                else
                    SystemTweaks.EnableWindowsFeedback();
            });
        }

        // EXPLORER
        private async void ChkDisableAutoSuggest_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoSuggest, active =>
            {
                if (active)
                    SystemTweaks.DisableAutoSuggest();
                else
                    SystemTweaks.EnableAutoSuggest();
            });
        }

        private async void ChkDisableAppendCompletion_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAppendCompletion, active =>
            {
                if (active)
                    SystemTweaks.DisableAppendCompletion();
                else
                    SystemTweaks.EnableAppendCompletion();
            });
        }

        private async void ChkShowExtensions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkShowExtensions, active =>
            {
                if (active)
                    SystemTweaks.ShowExtensions();
                else
                    SystemTweaks.HideExtensions();
            });
        }

        private async void ChkShowHidden_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkShowHidden, active =>
            {
                if (active)
                    SystemTweaks.ShowHidden();
                else
                    SystemTweaks.HideHidden();
            });
        }

        private async void ChkShowHiddenSystem_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkShowHiddenSystem, active =>
            {
                if (active)
                    SystemTweaks.ShowHiddenSystem();
                else
                    SystemTweaks.HideHiddenSystem();
            });
        }

        private async void ChkShowThisPC_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkShowThisPC, active =>
            {
                if (active)
                    SystemTweaks.ShowThisPC();
                else
                    SystemTweaks.HideThisPC();
            });
        }

        private async void ChkOpenFileExplorerThisPC_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkOpenFileExplorerThisPC, active =>
            {
                if (active)
                    SystemTweaks.OpenFileExplorerThisPC();
                else
                    SystemTweaks.DisableOpenFileExplorerThisPC();
            });
        }

        private async void ChkIncreaseIconCache_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkIncreaseIconCache, active =>
            {
                if (active)
                    SystemTweaks.IncreaseIconCache();
                else
                    SystemTweaks.ResetIconCache();
            });
        }

        private async void ChkDisableRecentFiles_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableRecentFiles, active =>
            {
                if (active)
                    SystemTweaks.DisableRecentFiles();
                else
                    SystemTweaks.EnableRecentFiles();
            });
        }

        private async void ChkDisableFrequentFolders_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableFrequentFolders, active =>
            {
                if (active)
                    SystemTweaks.DisableFrequentFolders();
                else
                    SystemTweaks.EnableFrequentFolders();
            });
        }

        private async void ChkDisableSyncProviderNotifications_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSyncProviderNotifications, active =>
            {
                if (active)
                    SystemTweaks.DisableSyncProviderNotifications();
                else
                    SystemTweaks.EnableSyncProviderNotifications();
            });
        }

        // START MENU
        private async void ChkDisableStartMenuAppSuggestions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableStartMenuAppSuggestions, active =>
            {
                if (active)
                    SystemTweaks.DisableStartMenuAppSuggestions();
                else
                    SystemTweaks.EnableStartMenuAppSuggestions();
            });
        }

        private async void ChkHideMostUsedApps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideMostUsedApps, active =>
            {
                if (active)
                    SystemTweaks.HideMostUsedApps();
                else
                    SystemTweaks.ShowMostUsedApps();
            });
        }

        private async void ChkHideStartMenuRecentlyAdded_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideStartMenuRecentlyAdded, active =>
            {
                if (active)
                    SystemTweaks.HideStartMenuRecentlyAdded();
                else
                    SystemTweaks.ShowStartMenuRecentlyAdded();
            });
        }

        private async void ChkHideStartMenuRecentlyOpened_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideStartMenuRecentlyOpened, active =>
            {
                if (active)
                    SystemTweaks.HideStartMenuRecentlyOpened();
                else
                    SystemTweaks.ShowStartMenuRecentlyOpened();
            });
        }

        private async void ChkHideStartMenuAccountNotifications_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideStartMenuAccountNotifications, active =>
            {
                if (active)
                    SystemTweaks.HideStartMenuAccountNotifications();
                else
                    SystemTweaks.ShowStartMenuAccountNotifications();
            });
        }

        private async void ChkHideStartMenuRecommendations_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideStartMenuRecommendations, active =>
            {
                if (active)
                    SystemTweaks.HideStartMenuRecommendations();
                else
                    SystemTweaks.ShowStartMenuRecommendations();
            });
        }

        // OPTIONAL
        private async void ChkEnableDarkMode_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkEnableDarkMode, active =>
            {
                if (active)
                    SystemTweaks.EnableDarkMode();
                else
                    SystemTweaks.DisableDarkMode();
            });
        }

        private async void ChkClassicContextMenu_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkClassicContextMenu, active =>
            {
                if (active)
                    SystemTweaks.EnableClassicContextMenu();
                else
                    SystemTweaks.DisableClassicContextMenu();
            });
        }

        private async void ChkAUOptions_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkAUOptions, active =>
            {
                if (active)
                    SystemTweaks.EnableAUOptions();
                else
                    SystemTweaks.DisableAUOptions();
            });
        }

        private async void ChkDisableAutoWindowsUpdates_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoWindowsUpdates, active =>
            {
                if (active)
                    SystemTweaks.DisableAutoWindowsUpdates();
                else
                    SystemTweaks.EnableAutoWindowsUpdates();
            });
        }

        private async void ChkDisableHibernate_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableHibernate, active =>
            {
                if (active)
                    SystemTweaks.DisableHibernate();
                else
                    SystemTweaks.EnableHibernate();
            });
        }

        private async void ChkDisableHybridSleep_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableHybridSleep, active =>
            {
                if (active)
                    SystemTweaks.DisableHybridSleep();
                else
                    SystemTweaks.EnableHybridSleep();
            });
        }

        private async void ChkDisablePrintSpooler_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisablePrintSpooler, active =>
            {
                if (active)
                    SystemTweaks.DisablePrintSpooler();
                else
                    SystemTweaks.EnablePrintSpooler();
            });
        }

        private async void ChkDisableSleep_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSleep, active =>
            {
                if (active)
                    SystemTweaks.DisableSleep();
                else
                    SystemTweaks.EnableSleep();
            });
        }

        private async void ChkDisableSystemRestore_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSystemRestore, active =>
            {
                if (active)
                    SystemTweaks.DisableSystemRestore();
                else
                    SystemTweaks.EnableSystemRestore();
            });
        }

        private async void ChkDisableTurnOffDisplay_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableTurnOffDisplay, active =>
            {
                if (active)
                    SystemTweaks.DisableTurnOffDisplay();
                else
                    SystemTweaks.EnableTurnOffDisplay();
            });
        }

        private async void ChkHideWindowsSecurityNotifications_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideWindowsSecurityNotifications, active =>
            {
                if (active)
                    SystemTweaks.HideWindowsSecurityNotifications();
                else
                    SystemTweaks.ShowWindowsSecurityNotifications();
            });
        }

        private async void ChkHideWindowsSecurityNoncriticalNotifications_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideWindowsSecurityNoncriticalNotifications, active =>
            {
                if (active)
                    SystemTweaks.HideWindowsSecurityNoncriticalNotifications();
                else
                    SystemTweaks.ShowWindowsSecurityNoncriticalNotifications();
            });
        }

        private async void ChkDisableWindowsSearch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWindowsSearch, active =>
            {
                if (active)
                    SystemTweaks.DisableWindowsSearch();
                else
                    SystemTweaks.EnableWindowsSearch();
            });
        }

        private async void ChkUninstallOneDrive_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(ChkUninstallOneDrive);
                return;
            }
            if (ChkUninstallOneDrive.IsChecked == true)
            {
                var result = MessageBox.Show("⚠️ Isso vai desinstalar o OneDrive completamente. Continuar?", "Aviso", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (result != MessageBoxResult.Yes)
                {
                    ChkUninstallOneDrive.IsChecked = false;
                    return;
                }
            }
            await ApplyVerifiedToggleAsync(ChkUninstallOneDrive, active =>
            {
                if (active)
                    SystemTweaks.UninstallOneDrive();
            });
        }

        private async void ChkDisableMSDefender_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectWhileLoading(ChkDisableMSDefender);
                return;
            }
            if (ChkDisableMSDefender.IsChecked == true)
            {
                var result = MessageBox.Show("⚠️ Isso vai desativar o Microsoft Defender. O sistema ficará vulnerável. Continuar?", "Aviso CRÍTICO", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (result != MessageBoxResult.Yes)
                {
                    ChkDisableMSDefender.IsChecked = false;
                    return;
                }
            }
            await ApplyVerifiedToggleAsync(ChkDisableMSDefender, active =>
            {
                if (active)
                    SystemTweaks.DisableMSDefender();
                else
                {
                    var enableResult = SystemTweaks.EnableMSDefender();
                    if (!enableResult.Success)
                        throw new InvalidOperationException("Não foi possível confirmar as políticas do Defender: " + enableResult.Message);
                }
            });
        }

        private async Task LoadCurrentStatus()
        {
            KitLugia.Core.Logger.Log("🔍 WinTune: Carregando estado atual das otimizações...");

            // Captura dos controles na UI; todas as leituras de registro/servico acontecem no worker.
            var readers = new (System.Windows.Controls.CheckBox CheckBox, Func<bool> Read)[]
            {
                (ChkDisableGameBar, SystemTweaks.IsGameBarDisabled),
                (ChkAutoEndTasks, SystemTweaks.IsAutoEndTasksEnabled),
                (ChkDisableAeDebug, SystemTweaks.IsAeDebugDisabled),
                (ChkDisableAnimationEffectMaxMin, SystemTweaks.IsAnimationEffectMaxMinDisabled),
                (ChkDisableAutoDefragIdle, SystemTweaks.IsAutoDefragIdleDisabled),
                (ChkDisableBackgroundApps, SystemTweaks.IsBackgroundAppsDisabled),
                (ChkDisableBootOptimize, SystemTweaks.IsBootOptimizeDisabled),
                (ChkDisableCustomInking, SystemTweaks.IsCustomInkingDisabled),
                (ChkDisableCrashAutoReboot, SystemTweaks.IsCrashAutoRebootDisabled),
                (ChkDisableErrorReporting, SystemTweaks.IsErrorReportingDisabled),
                (ChkDisableGoogleUpdateTask, SystemTweaks.IsGoogleUpdateTaskDisabled),
                (ChkDisableLockScreen, SystemTweaks.IsLockScreenDisabled),
                (ChkDisableLowDiskSpaceChecks, SystemTweaks.IsLowDiskSpaceChecksDisabled),
                (ChkDisableMemoryPagination, SystemTweaks.IsMemoryPaginationDisabled),
                (ChkDisableMenuShowDelay, SystemTweaks.IsMenuShowDelayDisabled),
                (ChkDisableMicrosoftEdgeUpdateTask, SystemTweaks.IsMicrosoftEdgeUpdateTaskDisabled),
                (ChkDisablePrefetchParameters, SystemTweaks.IsPrefetchParametersDisabled),
                (ChkDisableScheduledDefrag, SystemTweaks.IsScheduledDefragDisabled),
                (ChkDisableShortcutText, SystemTweaks.IsShortcutTextDisabled),
                (ChkIoPageLockLimit, SystemTweaks.IsIoPageLockLimitEnabled),
                (ChkLinkResolveIgnoreLinkInfo, SystemTweaks.IsLinkResolveIgnoreLinkInfoEnabled),
                (ChkMouseHoverTime, SystemTweaks.IsMouseHoverTimeEnabled),
                (ChkNoInternetOpenWith, SystemTweaks.IsNoInternetOpenWithEnabled),
                (ChkNoResolveSearch, SystemTweaks.IsNoResolveSearchEnabled),
                (ChkNoResolveTrack, SystemTweaks.IsNoResolveTrackEnabled),
                (ChkNumLockonStartup, SystemTweaks.IsNumLockonStartupEnabled),
                (ChkOptimizeNetworkTransfer, SystemTweaks.IsNetworkTransferOptimized),
                (ChkOptimizeProcessorPerformance, SystemTweaks.IsProcessorPerformanceOptimized),
                (ChkOptimizeRefreshPolicy, SystemTweaks.IsRefreshPolicyOptimized),
                (ChkShutdownAcceleration, SystemTweaks.IsShutdownAccelerationEnabled),
                (ChkSnippingPrintScreen, SystemTweaks.IsSnippingPrintScreenEnabled),
                (ChkDisableWebSearch, SystemTweaks.IsWebSearchDisabled),
                (ChkDisableMSACloudSearch, SystemTweaks.IsMSACloudSearchDisabled),
                (ChkDisableAADCloudSearch, SystemTweaks.IsAADCloudSearchDisabled),
                (ChkDisableDeviceSearchHistory, SystemTweaks.IsDeviceSearchHistoryDisabled),
                (ChkDisableDiagTrack, SystemTweaks.IsDiagTrackDisabled),
                (ChkDiagnosticDataOff, SystemTweaks.IsDiagnosticDataOff),
                (ChkDisableAdsOnLockScreen, SystemTweaks.IsAdsOnLockScreenDisabled),
                (ChkDisableAutoInstallationApps, SystemTweaks.IsAutoInstallationAppsDisabled),
                (ChkDisableAutoplay, SystemTweaks.IsAutoplayDisabled),
                (ChkDisableVBSCodeIntegrity, SystemTweaks.IsVBSCodeIntegrityDisabled),
                (ChkDisableOfferSuggestions, SystemTweaks.IsOfferSuggestionsDisabled),
                (ChkDisablePersonalizedAdsStoreApps, SystemTweaks.IsPersonalizedAdsStoreAppsDisabled),
                (ChkDisableRemoteRegAccess, SystemTweaks.IsRemoteRegAccessDisabled),
                (ChkDisableSettingsAppSuggestions, SystemTweaks.IsSettingsAppSuggestionsDisabled),
                (ChkDisableTailoredExperiences, SystemTweaks.IsTailoredExperiencesDisabled),
                (ChkDisableTipsAndSuggestions, SystemTweaks.IsTipsAndSuggestionsDisabled),
                (ChkDisableWCE, SystemTweaks.IsWCEDisabled),
                (ChkDisableVisualStudioTelemetry, SystemTweaks.IsVisualStudioTelemetryDisabled),
                (ChkDisableWindowsFeedback, SystemTweaks.IsWindowsFeedbackDisabled),
                (ChkDisableAutoSuggest, SystemTweaks.IsAutoSuggestDisabled),
                (ChkDisableAppendCompletion, SystemTweaks.IsAppendCompletionDisabled),
                (ChkShowExtensions, SystemTweaks.IsExtensionsShown),
                (ChkShowHidden, SystemTweaks.IsHiddenShown),
                (ChkShowHiddenSystem, SystemTweaks.IsHiddenSystemShown),
                (ChkShowThisPC, SystemTweaks.IsThisPCShown),
                (ChkOpenFileExplorerThisPC, SystemTweaks.IsFileExplorerThisPCEnabled),
                (ChkIncreaseIconCache, SystemTweaks.IsIconCacheIncreased),
                (ChkDisableRecentFiles, SystemTweaks.IsRecentFilesDisabled),
                (ChkDisableFrequentFolders, SystemTweaks.IsFrequentFoldersDisabled),
                (ChkDisableSyncProviderNotifications, SystemTweaks.IsSyncProviderNotificationsDisabled),
                (ChkDisableStartMenuAppSuggestions, SystemTweaks.IsStartMenuAppSuggestionsDisabled),
                (ChkHideMostUsedApps, SystemTweaks.IsMostUsedAppsHidden),
                (ChkHideStartMenuRecentlyAdded, SystemTweaks.IsStartMenuRecentlyAddedHidden),
                (ChkHideStartMenuRecentlyOpened, SystemTweaks.IsStartMenuRecentlyOpenedHidden),
                (ChkHideStartMenuAccountNotifications, SystemTweaks.IsStartMenuAccountNotificationsHidden),
                (ChkHideStartMenuRecommendations, SystemTweaks.IsStartMenuRecommendationsHidden),
                (ChkEnableDarkMode, SystemTweaks.IsDarkModeEnabled),
                (ChkClassicContextMenu, SystemTweaks.IsClassicContextMenuEnabled),
                (ChkAUOptions, SystemTweaks.IsAUOptionsEnabled),
                (ChkDisableAutoWindowsUpdates, SystemTweaks.IsAutoWindowsUpdatesDisabled),
                (ChkDisableHibernate, SystemTweaks.IsHibernateDisabled),
                (ChkDisableHybridSleep, SystemTweaks.IsHybridSleepDisabled),
                (ChkDisablePrintSpooler, SystemTweaks.IsPrintSpoolerDisabled),
                (ChkDisableSleep, SystemTweaks.IsSleepDisabled),
                (ChkDisableSystemRestore, SystemTweaks.IsSystemRestoreDisabled),
                (ChkDisableTurnOffDisplay, SystemTweaks.IsTurnOffDisplayDisabled),
                (ChkHideWindowsSecurityNotifications, SystemTweaks.IsWindowsSecurityNotificationsHidden),
                (ChkHideWindowsSecurityNoncriticalNotifications, SystemTweaks.IsWindowsSecurityNoncriticalNotificationsHidden),
                (ChkDisableWindowsSearch, SystemTweaks.IsWindowsSearchDisabled),
                (ChkUninstallOneDrive, SystemTweaks.IsOneDriveUninstalled),
                (ChkDisableMSDefender, SystemTweaks.IsMSDefenderDisabled),
            };
            _toggleReaders.Clear();
            foreach (var r in readers)
                _toggleReaders[r.CheckBox] = r.Read;

            bool loadSucceeded = false;
            try
            {
                var states = await Task.Run(() =>
                {
                    var result = new bool[readers.Length];
                    for (int i = 0; i < readers.Length; i++)
                        result[i] = readers[i].Read();
                    return result;
                });
                for (int i = 0; i < readers.Length; i++)
                    if (readers[i].CheckBox != null)
                        readers[i].CheckBox.IsChecked = states[i];

                loadSucceeded = true;
                KitLugia.Core.Logger.Log("✅ WinTune: Estado carregado com sucesso");
            }
            catch (Exception ex)
            {
                Logger.LogError("WinTunePage.LoadCurrentStatus", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("WIN TUNE", "Não foi possível consultar todos os estados. Nenhum ajuste foi alterado; volte à página para tentar outra leitura.");
            }
            finally
            {
                // So libera os cliques se a leitura terminou com sucesso.
                _loadCompleted = loadSucceeded;
            }
        }

        public void Cleanup()
        {
            this.Unloaded -= WinTunePage_Unloaded;
            this.Loaded -= WinTunePage_Loaded;
            this.DataContext = null;
        }

        private void WinTunePage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private void InfoButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn)
            {
                string tooltipText = "";
                if (btn.ToolTip is System.Windows.Controls.ToolTip tip && tip.Content is System.Windows.FrameworkElement fe)
                {
                    var texts = new System.Collections.Generic.List<string>();
                    ExtractTextBlockText(fe, texts);
                    tooltipText = string.Join("\n", texts);
                }

                if (!string.IsNullOrEmpty(tooltipText))
                {
                    var mainWindow = System.Windows.Application.Current.MainWindow as MainWindow;
                    if (mainWindow != null)
                    {
                        _ = mainWindow.ShowConfirmationDialog(tooltipText);
                    }
                    else
                    {
                        System.Windows.MessageBox.Show(tooltipText, "Informa\u00E7\u00E3o");
                    }
                }
            }
        }

        private static void ExtractTextBlockText(DependencyObject parent, System.Collections.Generic.List<string> texts)
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
                    texts.Add(tb.Text);
                else
                    ExtractTextBlockText(child, texts);
            }
        }

        private void BtnRevertWinTune_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Desmarcar todos os checkboxes
                foreach (var child in WinTuneTabControl.Items)
                {
                    if (child is TabItem tabItem)
                    {
                        var content = tabItem.Content;
                        if (content is ScrollViewer scrollViewer)
                        {
                            if (scrollViewer.Content is StackPanel stackPanel)
                            {
                                foreach (var item in stackPanel.Children)
                                {
                                    if (item is System.Windows.Controls.CheckBox checkBox)
                                    {
                                        checkBox.IsChecked = false;
                                    }
                                }
                            }
                        }
                    }
                }

                MessageBox.Show("✅ Todas as seleções foram revertidas.", "Sucesso", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"❌ Erro ao reverter seleções: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // === SELEÇÃO RÁPIDA POR ABA ===

        private void SelectAllInTab(int tabIndex, bool select)
        {
            if (WinTuneTabControl.Items[tabIndex] is TabItem tabItem)
            {
                var content = tabItem.Content;
                if (content is StackPanel stackPanel)
                {
                    // Pular os botões de seleção rápida (primeiros elementos)
                    int startIndex = 0;
                    foreach (var item in stackPanel.Children)
                    {
                        if (item is StackPanel buttonPanel && buttonPanel.Orientation == System.Windows.Controls.Orientation.Horizontal)
                        {
                            startIndex++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    for (int i = startIndex; i < stackPanel.Children.Count; i++)
                    {
                        if (stackPanel.Children[i] is System.Windows.Controls.CheckBox checkBox)
                        {
                            checkBox.IsChecked = select;
                        }
                    }
                }
            }
        }

    }
}
