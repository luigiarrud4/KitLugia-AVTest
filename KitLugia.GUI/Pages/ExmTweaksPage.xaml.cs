using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

using Color = System.Windows.Media.Color;
using Application = System.Windows.Application;
using KitLugia.Core;

namespace KitLugia.GUI.Pages
{
    public partial class ExmTweaksPage : Page
    {
        private bool _isLoading = true;
        private bool _loadedOnce;
        private bool _cleanedUp;
        private CancellationTokenSource? _statusLoadCts;
        // Leitura real de cada toggle (mesma funcao usada na carga inicial e na relevura apos aplicar).
        private readonly Dictionary<System.Windows.Controls.CheckBox, Func<bool>> _toggleReaders = new();

        private static int _sfcProgress;
        private static string _sfcStatus = "";
        private static bool _sfcRunning;
        private static CancellationTokenSource? _sfcCts;
        private static string _sfcLastOutput = "";

        private static int _dismProgress;
        private static string _dismStatus = "";
        private static bool _dismRunning;
        private static CancellationTokenSource? _dismCts;
        private static string _dismLastOutput = "";
        private readonly SolidColorBrush _colorActive = new(Color.FromRgb(108, 203, 95));
        private readonly SolidColorBrush _colorDefault = new(Color.FromRgb(150, 150, 150));

        public ExmTweaksPage()
        {
            InitializeComponent();
            this.Loaded += ExmTweaksPage_Loaded;
            this.Unloaded += ExmTweaksPage_Unloaded;
        }

        // Carregamento movido do construtor para o Loaded (convencao: nada de trabalho
        // pesado no ctor — a pagina pode ser criada fora de uma operacao do dispatcher).
        private void ExmTweaksPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_loadedOnce || _cleanedUp) return;
            _loadedOnce = true;
            _ = LoadCurrentStatus();
        }

        private void ExmTweaksPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            _statusLoadCts?.Cancel();
            _statusLoadCts = null;
            // DISM/SFC são operações de reparo do Windows e precisam sobreviver à
            // navegação: cancelar apenas WaitForExitAsync não encerra o processo filho.
            // Mantemos os tokens das operações ativos; callbacks visuais abaixo verificam
            // IsLoaded e não tentam atualizar uma página já descarregada.
            this.Loaded -= ExmTweaksPage_Loaded;
            this.Unloaded -= ExmTweaksPage_Unloaded;
            this.DataContext = null;
        }

        private async Task LoadCurrentStatus()
        {
            var cts = new CancellationTokenSource();
            _statusLoadCts = cts;
            var token = cts.Token;
            _isLoading = true;
            bool loadSucceeded = false;

            // Os controles são apenas capturados na UI; todas as consultas de Registro
            // e BCDEdit acontecem no worker. O código antigo fazia Task.Run seguido de
            // Dispatcher.Invoke envolvendo TODAS as leituras, bloqueando a interface.
            var toggles = new (System.Windows.Controls.CheckBox CheckBox, TextBlock Status, Func<bool> Read)[]
            {
                (ChkTcpInitialRto, StatusTcpInitialRto, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "InitialRto") == 2000),
                (ChkTcpNonBestEffort, StatusTcpNonBestEffort, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit", -1) == 0),
                (ChkTcpDefaultTtl, StatusTcpDefaultTtl, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "DefaultTTL") == 64),
                (ChkTcp1323, StatusTcp1323, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "TCP1323Opts") == 1),
                (ChkTcpMaxDupAcks, StatusTcpMaxDupAcks, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "MaxDupAcks") == 2),
                (ChkDisableWsd, StatusDisableWsd, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "EnableWsd") == 0),
                (ChkDisableMdns, StatusDisableMdns, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\mDNS", "Start", 3) == 4),
                (ChkDisableLltd, StatusDisableLltd, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\lltdsvc", "Start", 3) == 4),
                (ChkDisableBandwidthThrottle, StatusDisableBandwidthThrottle, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "DisableBandwidthThrottle") == 1),
                (ChkIncreaseUserVa, StatusIncreaseUserVa, () => ReadBcdedit("increaseuserva") == "3072"),
                (ChkX2Apic, StatusX2Apic, () => ReadBcdedit("x2apicpolicy") == "Enable"),
                (ChkDisableDynamicTick, StatusDisableDynamicTick, () => ReadBcdedit("disabledynamictick") == "Yes"),
                (ChkTpmBootEntropy, StatusTpmBootEntropy, () => ReadBcdedit("tpmbootentropy") == "No"),
                (ChkUsePhysicalDest, StatusUsePhysicalDest, () => ReadBcdedit("usephysicaldestination") == "No"),
                (ChkUseLegacyApic, StatusUseLegacyApic, () => ReadBcdedit("uselegacyapic") == "No"),
                (ChkDisableLicenseManager, StatusDisableLicenseManager, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\LicenseManager", "Start", 3) == 4),
                (ChkDisableWlidsvc, StatusDisableWlidsvc, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\wlidsvc", "Start", 3) == 4),
                (ChkDisableShpamsvc, StatusDisableShpamsvc, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\shpamsvc", "Start", 3) == 4),
                (ChkDisableTablet, StatusDisableTablet, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\TabletInputService", "Start", 3) == 4),
                (ChkDisableLockScreen, StatusDisableLockScreen, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Personalization", "NoLockScreen") == 1),
                (ChkDisableToast, StatusDisableToast, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter") == 1),
                (ChkDisableClipboard, StatusDisableClipboard, () => ReadRegCuDword(@"SOFTWARE\Microsoft\Clipboard", "EnableClipboardHistory", 1) == 0),
                (ChkDisableAutoInstall, StatusDisableAutoInstall, () => ReadRegDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsStore\WindowsUpdate", "AutoDownload") == 2),
                (ChkDisableBiometrics, StatusDisableBiometrics, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\WbioSrvc", "Start", 3) == 4),
                (ChkDisableSensors, StatusDisableSensors, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\SensorService", "Start", 3) == 4),
                (ChkDisableVisualAnimations, StatusDisableVisualAnimations, () => ReadRegCuDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting") == 2),
                (ChkKillMenu, StatusKillMenu, () => ReadRegCuDword(@"Control Panel\Desktop", "AutoEndTasks") == 1),
                (ChkHideTaskView, StatusHideTaskView, () => ReadRegCuDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton") == 0),
                (ChkDisableMica, StatusDisableMica, () => ReadRegCuDword(@"SOFTWARE\Microsoft\Windows\Dwm", "MicaEnabled") == 0),
                (ChkDisableSnapAssist, StatusDisableSnapAssist, () => ReadRegCuDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "EnableSnapAssist", 1) == 0),
                (ChkMouseAccel, StatusMouseAccel, () => ReadRegCuDword(@"Control Panel\Mouse", "MouseSpeed") == 0),
                (ChkKeyboard, StatusKeyboard, () => ReadRegCuDword(@"Control Panel\Keyboard", "KeyboardSpeed") == 31),
                (ChkCursorSuppression, StatusCursorSuppression, () => ReadRegCuCursorMask()),
                (ChkDisableMinidumps, StatusDisableMinidumps, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\CrashControl", "CrashDumpEnabled") == 0),
                (ChkDisableAutoRebootCrash, StatusDisableAutoRebootCrash, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\CrashControl", "AutoReboot") == 0),
                (ChkZeroStartupDelay, StatusZeroStartupDelay, () => ReadRegDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec") == 0),
                (ChkDisableBootAnimation, StatusDisableBootAnimation, () => ReadRegDword(@"SOFTWARE\Microsoft\DWM", "EnableMachineBootAnimation") == 0),
                (ChkDisablePrefetch, StatusDisablePrefetch, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnablePrefetcher", 3) == 0),
                (ChkLargeSystemCache, StatusLargeSystemCache, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache", 0) == 1),
                (ChkDisablePagingExecutive, StatusDisablePagingExecutive, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DisablePagingExecutive", 0) == 1),
                (ChkDisableExceptionChain, StatusDisableExceptionChain, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DisableExceptionChainValidation", 0) == 1),
                (ChkDisableCfg, StatusDisableCfg, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "EnableCfg", 1) == 0),
                (ChkDistributeTimers, StatusDistributeTimers, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DistributeTimers", 0) == 1),
                (ChkBlockCortana, StatusBlockCortana, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 1) == 0),
                (ChkDisableActivityFeed, StatusDisableActivityFeed, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 1) == 0),
                (ChkDisableWindowsFeeds, StatusDisableWindowsFeeds, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Windows Feeds", "EnableFeeds", 1) == 0),
                (ChkBlockAdvertisingId, StatusBlockAdvertisingId, () => ReadRegDword(@"Software\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 0) == 1),
                (ChkDisableConsumerFeatures, StatusDisableConsumerFeatures, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 0) == 1),
                (ChkDisableErrorReporting, StatusDisableErrorReporting, () => ReadRegDword(@"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting", "Disabled", 0) == 1),
                (ChkNetworkThrottlingIndex, StatusNetworkThrottlingIndex, () => ReadRegDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10) == -1),
                (ChkDisableSpooler, StatusDisableSpooler, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\Spooler", "Start", 3) == 4),
                (ChkDisableBluetooth, StatusDisableBluetooth, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\BTAGService", "Start", 3) == 4 && ReadRegDword(@"SYSTEM\CurrentControlSet\Services\bthserv", "Start", 3) == 4),
                (ChkDisableMapsBroker, StatusDisableMapsBroker, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\MapsBroker", "Start", 3) == 4),
                (ChkDisableSysMain, StatusDisableSysMain, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\SysMain", "Start", 3) == 4),
                (ChkKeyboardDataQueue, StatusKeyboardDataQueue, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters", "KeyboardDataQueueSize", 0) == 100),
                (ChkMouseDataQueue, StatusMouseDataQueue, () => ReadRegDword(@"SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize", 0) == 100)
            };

            _toggleReaders.Clear();
            foreach (var toggle in toggles)
                _toggleReaders[toggle.CheckBox] = toggle.Read;

            try
            {
                var values = await Task.Run(() =>
                {
                    var result = new bool[toggles.Length];
                    for (int i = 0; i < toggles.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        result[i] = toggles[i].Read();
                    }
                    return result;
                }, token);

                if (token.IsCancellationRequested || !_loadedOnce || !IsLoaded) return;
                for (int i = 0; i < toggles.Length; i++)
                    SetToggle(toggles[i].CheckBox, toggles[i].Status, values[i]);

                UpdateLabel(StatusCleanWuCache, false);
                UpdateLabel(StatusCleanRecent, false);
                UpdateLabel(StatusCleanIeCache, false);
                UpdateLabel(StatusCleanDumpsLogs, false);
                UpdateLabel(StatusFlushNetworkCache, false);

                if (_sfcRunning)
                {
                    ProgressSfc.Visibility = Visibility.Visible;
                    ProgressSfc.IsIndeterminate = _sfcProgress == 0;
                    if (_sfcProgress > 0) ProgressSfc.Value = _sfcProgress;
                    BtnSfcScan.IsEnabled = false;
                    BtnSfcScan.Content = _sfcProgress > 0 ? $"{_sfcProgress}%" : "Executando...";
                    UpdateTransientLabel(StatusSfcScan, true, "Escaneando...");
                }
                else if (!string.IsNullOrEmpty(_sfcStatus))
                {
                    ProgressSfc.Visibility = Visibility.Collapsed;
                    bool ok = _sfcStatus is "OK" or "Reparado";
                    UpdateTransientLabel(StatusSfcScan, ok, ok ? _sfcStatus : "Falhou", "Parado");
                    BtnSfcScan.IsEnabled = true;
                    BtnSfcScan.Content = _sfcStatus;
                }
                if (_dismRunning)
                {
                    ProgressDism.Visibility = Visibility.Visible;
                    ProgressDism.Value = _dismProgress;
                    BtnDism.IsEnabled = false;
                    BtnDism.Content = $"{_dismProgress}%";
                    UpdateTransientLabel(StatusDism, true, "Executando...");
                }
                else if (!string.IsNullOrEmpty(_dismStatus))
                {
                    ProgressDism.Visibility = Visibility.Collapsed;
                    bool ok = _dismStatus == "Concluído";
                    UpdateTransientLabel(StatusDism, ok, ok ? "Concluído" : "Falhou", "Parado");
                    BtnDism.IsEnabled = true;
                    BtnDism.Content = _dismStatus;
                }

                loadSucceeded = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.LogError("ExmTweaksPage.LoadCurrentStatus", ex.ToString());
                if (!token.IsCancellationRequested && IsLoaded && Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("EXM TWEAKS", "Não foi possível consultar todos os estados. Nenhum ajuste foi alterado; volte à página para tentar outra leitura.");
            }
            finally
            {
                if (ReferenceEquals(_statusLoadCts, cts))
                {
                    _statusLoadCts = null;
                    // Só libera os cliques quando a leitura terminou com sucesso.
                    _isLoading = !loadSucceeded;
                }
                cts.Dispose();
            }
        }

        private void UpdateLabel(TextBlock label, bool isActive, string textActive = "Ativo", string textInactive = "Padrão")
        {
            label.Text = isActive ? textActive : textInactive;
            label.Foreground = isActive ? _colorActive : _colorDefault;
        }

        private void SetToggle(System.Windows.Controls.CheckBox chk, TextBlock status, bool isActive, string textActive = "Ativo", string textInactive = "Padrão")
        {
            chk.IsChecked = isActive;
            UpdateLabel(status, isActive, textActive, textInactive);
        }

        // Escrita em background, relevura do estado real e so sincroniza/exibe sucesso
        // quando o Registro (ou bcdedit) confirma o valor solicitado.
        private async Task ApplyVerifiedToggleAsync(
            System.Windows.Controls.CheckBox checkBox,
            TextBlock status,
            Action<bool> apply,
            string title,
            string messageActive,
            string messageInactive)
        {
            if (_isLoading || _cleanedUp)
            {
                RejectWhileLoading(checkBox);
                return;
            }
            bool requested = checkBox.IsChecked == true;
            checkBox.IsEnabled = false;
            try
            {
                await Task.Run(() => apply(requested));
                bool actual = await Task.Run(() => _toggleReaders.TryGetValue(checkBox, out var read) && read());
                SetToggle(checkBox, status, actual);
                if (actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(title, "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }
                ShowInfo(title, requested ? messageActive : messageInactive);
            }
            catch (Exception ex)
            {
                Logger.LogError(title, ex.Message);
                bool actual = await ReadActualStateAsync(checkBox, !requested);
                SetToggle(checkBox, status, actual);
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError(title, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }

        // Releitura protegida para uso dentro de blocos catch de handlers async void:
        // uma excecao aqui nao pode escapar para o Dispatcher.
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
                mw.ShowError("EXM TWEAKS", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        private static int ReadRegDword(string keyPath, string valueName, int defaultValue = 0)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(keyPath);
                if (key == null) return defaultValue;
                return Convert.ToInt32(key.GetValue(valueName, defaultValue));
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return defaultValue; }
        }

        private static int ReadRegCuDword(string keyPath, string valueName, int defaultValue = 0)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(keyPath);
                if (key == null) return defaultValue;
                return Convert.ToInt32(key.GetValue(valueName, defaultValue));
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return defaultValue; }
        }

        private static bool ReadRegCuCursorMask()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(@"Control Panel\Desktop");
                if (key == null) return true;
                var mask = key.GetValue("UserPreferencesMask") as byte[];
                if (mask == null || mask.Length < 1) return true;
                return (mask[0] & 0x10) == 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static string ReadBcdedit(string parameter)
        {
            try
            {
                var psi = new ProcessStartInfo("bcdedit", $"/enum {{current}}")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null) return "";
                // Ler stdout antes de aguardar evita bloquear caso o pipe encha, mas
                // ReadToEnd() síncrono podia esperar indefinidamente antes do timeout.
                var outputTask = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    try { p.WaitForExit(1000); } catch { }
                    return "";
                }
                var output = outputTask.GetAwaiter().GetResult();
                foreach (var line in output.Split('\n'))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith(parameter, StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2) return string.Join(" ", parts, 1, parts.Length - 1);
                    }
                }
                return "";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return ""; }
        }

        private void ShowInfo(string title, string message)
        {
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowInfo(title, message);
        }

        private void ShowSuccess(string title, string message)
        {
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowSuccess(title, message);
        }

        // --- REDE ---

        private async void ChkTcpInitialRto_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkTcpInitialRto, StatusTcpInitialRto, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "InitialRto", 2000, RegistryValueKind.DWord);
                else
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "InitialRto", 3000, RegistryValueKind.DWord);
            }, "TCP InitialRto", "Definido para 2000ms (estabilidade).", "Restaurado para 3000ms (padrão).");
        }

        private async void ChkTcpNonBestEffort_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkTcpNonBestEffort, StatusTcpNonBestEffort, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit", 0, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Psched", true);
                    key?.DeleteValue("NonBestEffortLimit", false);
                }
            }, "QoS", "Política Limit reservable bandwidth habilitada com limite de reserva em 0%.", "Política removida; o Windows volta ao padrão (80% de reserva máxima para solicitações QoS).");
        }

        private async void ChkTcpDefaultTtl_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkTcpDefaultTtl, StatusTcpDefaultTtl, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "DefaultTTL", 64, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", true);
                    key?.DeleteValue("DefaultTTL", false);
                }
            }, "TCP DefaultTTL", "TTL definido para 64.", "Restaurado.");
        }

        private async void ChkTcp1323_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkTcp1323, StatusTcp1323, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "TCP1323Opts", 1, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", true);
                    key?.DeleteValue("TCP1323Opts", false);
                }
            }, "TCP1323", "Timestamps + Window Scaling ativados.", "Restaurado.");
        }

        private async void ChkTcpMaxDupAcks_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkTcpMaxDupAcks, StatusTcpMaxDupAcks, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "MaxDupAcks", 2, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", true);
                    key?.DeleteValue("MaxDupAcks", false);
                }
            }, "MaxDupAcks", "Threshold de ACK duplicado=2.", "Restaurado.");
        }

        private async void ChkDisableWsd_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWsd, StatusDisableWsd, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "EnableWsd", active ? 0 : 1, RegistryValueKind.DWord);
            }, "WSD", "Web Services Discovery desligado.", "WSD ligado.");
        }

        private async void ChkDisableMdns_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMdns, StatusDisableMdns, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mDNS", "Start", active ? 4 : 3, RegistryValueKind.DWord);
            }, "mDNS", "mDNS desativado (Start=4).", "mDNS manual (Start=3).");
        }

        private async void ChkDisableLltd_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableLltd, StatusDisableLltd, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\lltdsvc", "Start", active ? 4 : 3, RegistryValueKind.DWord);
            }, "LLTD", "lltdsvc desativado (Start=4).", "lltdsvc manual (Start=3).");
        }

        private async void ChkDisableBandwidthThrottle_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBandwidthThrottle, StatusDisableBandwidthThrottle, active =>
            {
                if (active)
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "DisableBandwidthThrottle", 1, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", true);
                    key?.DeleteValue("DisableBandwidthThrottle", false);
                }
            }, "Bandwidth Throttle", "Limitação de banda desativada.", "Restaurado.");
        }

        private async void BtnFlushNetworkCache_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _cleanedUp) return;
            var btn = (System.Windows.Controls.Button)sender;
            try
            {
                btn.IsEnabled = false;
                btn.Content = "Limpando...";
                UpdateLabel(StatusFlushNetworkCache, true, "Limpando...");
                await Task.Run(() =>
                {
                    try
                    {
                        foreach (var cmd in new[]
                        {
                            "netsh int ip delete arpcache",
                            "netsh int ip delete destinationcache",
                            "netsh int ip delete routecache",
                            "netsh int ip delete neighbors",
                            "ipconfig /flushdns",
                            "ipconfig /registerdns"
                        })
                        {
                            var psi = new ProcessStartInfo("cmd.exe", $"/c {cmd}")
                            {
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            using var p = Process.Start(psi);
                            p?.WaitForExit(5000);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                UpdateLabel(StatusFlushNetworkCache, true, "Cache Limpo!");
                btn.Content = "Feito!";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("Rede", ex.Message);
                UpdateTransientLabel(StatusFlushNetworkCache, false, "", "Falhou");
                btn.Content = "Falhou";
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("Rede", ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        // --- BCDEDIT ---

        private async void ChkX2Apic_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkX2Apic.IsChecked == true;
            if (_isLoading)
            {
                ChkX2Apic.IsChecked = !active;
                return;
            }
            ChkX2Apic.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "x2apicpolicy Enable" : "x2apicpolicy Default"));
                bool actual = await Task.Run(() => active ? ReadBcdedit("x2apicpolicy") == "Enable" : ReadBcdedit("x2apicpolicy") != "Enable");
                ChkX2Apic.IsChecked = actual;
                UpdateLabel(StatusX2Apic, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "x2APIC habilitado (requer reinicialização)." : "x2APIC restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkX2Apic, !active);
                ChkX2Apic.IsChecked = actual;
                UpdateLabel(StatusX2Apic, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkX2Apic.IsEnabled = true;
            }
        }

        private async void ChkIncreaseUserVa_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkIncreaseUserVa.IsChecked == true;
            if (_isLoading)
            {
                ChkIncreaseUserVa.IsChecked = !active;
                return;
            }
            ChkIncreaseUserVa.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "increaseuserva 3072" : "deletevalue increaseuserva"));
                bool actual = await Task.Run(() => active ? ReadBcdedit("increaseuserva") == "3072" : ReadBcdedit("increaseuserva") != "3072");
                ChkIncreaseUserVa.IsChecked = actual;
                UpdateLabel(StatusIncreaseUserVa, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "User VA aumentado para 3072 MB." : "User VA restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkIncreaseUserVa, !active);
                ChkIncreaseUserVa.IsChecked = actual;
                UpdateLabel(StatusIncreaseUserVa, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkIncreaseUserVa.IsEnabled = true;
            }
        }

        private async void ChkDisableDynamicTick_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkDisableDynamicTick.IsChecked == true;
            if (_isLoading)
            {
                ChkDisableDynamicTick.IsChecked = !active;
                return;
            }
            ChkDisableDynamicTick.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "disabledynamictick Yes" : "deletevalue disabledynamictick"));
                bool actual = await Task.Run(() => ReadBcdedit("disabledynamictick") == "Yes");
                ChkDisableDynamicTick.IsChecked = actual;
                UpdateLabel(StatusDisableDynamicTick, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "Dynamic Tick desligado." : "Dynamic Tick restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkDisableDynamicTick, !active);
                ChkDisableDynamicTick.IsChecked = actual;
                UpdateLabel(StatusDisableDynamicTick, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkDisableDynamicTick.IsEnabled = true;
            }
        }

        private async void ChkTpmBootEntropy_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkTpmBootEntropy.IsChecked == true;
            if (_isLoading)
            {
                ChkTpmBootEntropy.IsChecked = !active;
                return;
            }
            ChkTpmBootEntropy.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "tpmbootentropy No" : "deletevalue tpmbootentropy"));
                bool actual = await Task.Run(() => ReadBcdedit("tpmbootentropy") == "No");
                ChkTpmBootEntropy.IsChecked = actual;
                UpdateLabel(StatusTpmBootEntropy, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "TPM boot entropy desligado." : "TPM boot entropy restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkTpmBootEntropy, !active);
                ChkTpmBootEntropy.IsChecked = actual;
                UpdateLabel(StatusTpmBootEntropy, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkTpmBootEntropy.IsEnabled = true;
            }
        }

        private async void ChkUsePhysicalDest_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkUsePhysicalDest.IsChecked == true;
            if (_isLoading)
            {
                ChkUsePhysicalDest.IsChecked = !active;
                return;
            }
            ChkUsePhysicalDest.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "usephysicaldestination No" : "deletevalue usephysicaldestination"));
                bool actual = await Task.Run(() => ReadBcdedit("usephysicaldestination") == "No");
                ChkUsePhysicalDest.IsChecked = actual;
                UpdateLabel(StatusUsePhysicalDest, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "Physical Destination=No." : "Restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkUsePhysicalDest, !active);
                ChkUsePhysicalDest.IsChecked = actual;
                UpdateLabel(StatusUsePhysicalDest, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkUsePhysicalDest.IsEnabled = true;
            }
        }

        private async void ChkUseLegacyApic_Click(object sender, RoutedEventArgs e)
        {
            bool active = ChkUseLegacyApic.IsChecked == true;
            if (_isLoading)
            {
                ChkUseLegacyApic.IsChecked = !active;
                return;
            }
            ChkUseLegacyApic.IsEnabled = false;
            try
            {
                // bcdedit e' um processo externo (1-4s): fora da thread de UI para o clique nao travar a pagina.
                await Task.Run(() => RunBcdedit(active ? "uselegacyapic No" : "deletevalue uselegacyapic"));
                bool actual = await Task.Run(() => ReadBcdedit("uselegacyapic") == "No");
                ChkUseLegacyApic.IsChecked = actual;
                UpdateLabel(StatusUseLegacyApic, actual);
                ShowInfo("BCDEDIT", actual == active
                    ? (active ? "APIC moderno forçado." : "Restaurado.")
                    : "O Windows não confirmou a alteração no BCD. O controle foi sincronizado com o estado real.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("BCDEDIT", ex.Message);
                bool actual = await ReadActualStateAsync(ChkUseLegacyApic, !active);
                ChkUseLegacyApic.IsChecked = actual;
                UpdateLabel(StatusUseLegacyApic, actual);
                ShowInfo("BCDEDIT", "Falha ao executar bcdedit: " + ex.Message);
            }
            finally
            {
                ChkUseLegacyApic.IsEnabled = true;
            }
        }

        private static void RunBcdedit(string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo("bcdedit", $"/set {{current}} {arguments}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    Verb = "runas"
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(5000);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        // --- SERVICOS ---

        private void SetServiceStart(string serviceName, int startValue)
        {
            Registry.SetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{serviceName}", "Start", startValue, RegistryValueKind.DWord);
        }

        private async void ChkDisableLicenseManager_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableLicenseManager, StatusDisableLicenseManager, active =>
            {
                SetServiceStart("LicenseManager", active ? 4 : 3);
            }, "License Manager", "Licenças da Store desativadas.", "Restaurado.");
        }

        private async void ChkDisableWlidsvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWlidsvc, StatusDisableWlidsvc, active =>
            {
                SetServiceStart("wlidsvc", active ? 4 : 3);
            }, "wlidsvc", "Microsoft Account sign-in desligado.", "Restaurado.");
        }

        private async void ChkDisableShpamsvc_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableShpamsvc, StatusDisableShpamsvc, active =>
            {
                SetServiceStart("shpamsvc", active ? 4 : 3);
            }, "shpamsvc", "Shared PC Account desligado.", "Restaurado.");
        }

        private async void ChkDisableTablet_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableTablet, StatusDisableTablet, active =>
            {
                SetServiceStart("TabletInputService", active ? 4 : 3);
                SetServiceStart("TouchKeyboard", active ? 4 : 3);
            }, "Tablet/Touch", "Serviços tablet e touch desativados.", "Restaurado.");
        }

        // --- WINDOWS SETTINGS ---

        private async void ChkDisableLockScreen_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableLockScreen, StatusDisableLockScreen, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Personalization");
                if (key != null && active)
                    key.SetValue("NoLockScreen", 1, RegistryValueKind.DWord);
                else if (key != null)
                    key.DeleteValue("NoLockScreen", false);
            }, "Lock Screen", "Tela de bloqueio removida.", "Restaurada.");
        }

        private async void ChkDisableToast_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableToast, StatusDisableToast, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer");
                if (key != null && active)
                    key.SetValue("DisableNotificationCenter", 1, RegistryValueKind.DWord);
                else if (key != null)
                    key.DeleteValue("DisableNotificationCenter", false);
            }, "Toast", "Notificações toast desativadas.", "Restauradas.");
        }

        private async void ChkDisableClipboard_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableClipboard, StatusDisableClipboard, active =>
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Clipboard", "EnableClipboardHistory", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Clipboard", "Histórico de clipboard desativado.", "Restaurado.");
        }

        private async void ChkDisableAutoInstall_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoInstall, StatusDisableAutoInstall, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsStore\WindowsUpdate", "AutoDownload", active ? 2 : 0, RegistryValueKind.DWord);
            }, "Store", "Auto-instalação de apps desativada.", "Restaurada.");
        }

        private async void ChkDisableBiometrics_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBiometrics, StatusDisableBiometrics, active =>
            {
                SetServiceStart("WbioSrvc", active ? 4 : 3);
            }, "Biometria", "Serviço biométrico desativado.", "Restaurado.");
        }

        private async void ChkDisableSensors_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSensors, StatusDisableSensors, active =>
            {
                SetServiceStart("SensorService", active ? 4 : 3);
            }, "Sensores", "Serviço de sensores desativado.", "Restaurado.");
        }

        private async void ChkDisableVisualAnimations_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableVisualAnimations, StatusDisableVisualAnimations, active =>
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", active ? 2 : 0, RegistryValueKind.DWord);
                Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "DragFullWindows", active ? 0 : 1, RegistryValueKind.String);
                Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "SmoothScroll", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Visual", "Composição, arrasto e scroll suave desligados.", "Restaurado.");
        }

        private async void ChkKillMenu_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkKillMenu, StatusKillMenu, active =>
            {
                if (active)
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "AutoEndTasks", 1, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "HungAppTimeout", 1000, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WaitToKillAppTimeout", 2000, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "MenuShowDelay", 0, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", 2000, RegistryValueKind.String);
                }
                else
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "AutoEndTasks", 0, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "HungAppTimeout", 5000, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WaitToKillAppTimeout", 5000, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "MenuShowDelay", 400, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", 5000, RegistryValueKind.String);
                }
            }, "Menu Kill", "AutoEndTasks=1, HungApp 1s, WaitToKill 2s, Menu=0.", "Restaurado para padrão.");
        }

        private async void ChkHideTaskView_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkHideTaskView, StatusHideTaskView, active =>
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Task View", "Botão Task View escondido.", "Restaurado.");
        }

        private async void ChkDisableMica_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMica, StatusDisableMica, active =>
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\Dwm", "MicaEnabled", active ? 0 : 1, RegistryValueKind.DWord);
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Mica", "Efeitos Mica e transparência desligados.", "Restaurado.");
        }

        private async void ChkDisableSnapAssist_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSnapAssist, StatusDisableSnapAssist, active =>
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "EnableSnapAssist", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Snap Assist", "Snap Layouts/Assist desativado.", "Restaurado.");
        }

        // --- MOUSE / TECLADO ---

        private async void ChkMouseAccel_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkMouseAccel, StatusMouseAccel, active =>
            {
                if (active)
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseSpeed", 0, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseThreshold1", 0, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseThreshold2", 0, RegistryValueKind.String);
                }
                else
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseSpeed", 1, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseThreshold1", 6, RegistryValueKind.String);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Mouse", "MouseThreshold2", 10, RegistryValueKind.String);
                }
            }, "Mouse", "Aceleração do mouse desativada.", "Restaurada.");
        }

        private async void ChkKeyboard_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkKeyboard, StatusKeyboard, active =>
            {
                if (active)
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Keyboard", "KeyboardSpeed", 31, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Keyboard", "KeyboardDelay", 0, RegistryValueKind.DWord);
                }
                else
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Keyboard", "KeyboardSpeed", 1, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Keyboard", "KeyboardDelay", 1, RegistryValueKind.DWord);
                }
            }, "Teclado", "KeyboardSpeed=31, KeyboardDelay=0.", "Restaurado.");
        }

        private async void ChkCursorSuppression_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkCursorSuppression, StatusCursorSuppression, active =>
            {
                if (active)
                {
                    using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop");
                    var mask = (byte[])key.GetValue("UserPreferencesMask", new byte[] { 0x9E, 0x1E, 0x07, 0x80, 0x12, 0x00, 0x00, 0x00 });
                    if (mask.Length >= 1)
                        mask[0] = (byte)(mask[0] & ~0x10);
                    key.SetValue("UserPreferencesMask", mask, RegistryValueKind.Binary);
                }
                else
                {
                    using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop");
                    var mask = (byte[])key.GetValue("UserPreferencesMask", new byte[] { 0x9E, 0x1E, 0x07, 0x80, 0x12, 0x00, 0x00, 0x00 });
                    if (mask.Length >= 1)
                        mask[0] = (byte)(mask[0] | 0x10);
                    key.SetValue("UserPreferencesMask", mask, RegistryValueKind.Binary);
                }
            }, "Cursor", "Supressão de cursor desativada (cursor não some ao digitar).", "Restaurada.");
        }

        // --- BOOT / CRASH ---

        private async void ChkDisableMinidumps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMinidumps, StatusDisableMinidumps, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CrashControl", "CrashDumpEnabled", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Crash Dump", "Minidumps desativados.", "Restaurado.");
        }

        private async void ChkDisableAutoRebootCrash_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableAutoRebootCrash, StatusDisableAutoRebootCrash, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CrashControl", "AutoReboot", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Auto Reboot", "Auto-reboot pós-crash desativado.", "Restaurado.");
        }

        private async void ChkZeroStartupDelay_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkZeroStartupDelay, StatusZeroStartupDelay, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", active ? 0 : 100, RegistryValueKind.DWord);
            }, "Startup", "Delay de inicialização removido.", "Restaurado.");
        }

        private async void ChkDisableBootAnimation_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBootAnimation, StatusDisableBootAnimation, active =>
            {
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\DWM", "EnableMachineBootAnimation", active ? 0 : 1, RegistryValueKind.DWord);
            }, "Boot", "Animação de boot removida.", "Restaurado.");
        }

        // --- CLEANUP ---

        private void UpdateTransientLabel(TextBlock label, bool active, string activeText, string? inactiveText = null)
        {
            label.Text = active ? activeText : (inactiveText ?? "Parado");
            label.Foreground = active ? _colorActive : _colorDefault;
        }

        private async void BtnCleanWuCache_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _cleanedUp) return;
            var btn = (System.Windows.Controls.Button)sender;
            try
            {
                btn.IsEnabled = false;
                btn.Content = "Limpando...";
                UpdateTransientLabel(StatusCleanWuCache, true, "Limpando...");
                await Task.Run(() =>
                {
                    try
                    {
                        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "SoftwareDistribution", "Download");
                        if (Directory.Exists(dir))
                        {
                            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                                TryDeleteFile(file);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                UpdateTransientLabel(StatusCleanWuCache, true, "Cache Limpo!");
                btn.Content = "Feito!";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("Windows Update", ex.Message);
                UpdateTransientLabel(StatusCleanWuCache, false, "", "Falhou");
                btn.Content = "Falhou";
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("Windows Update", ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void BtnCleanRecent_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _cleanedUp) return;
            var btn = (System.Windows.Controls.Button)sender;
            try
            {
                btn.IsEnabled = false;
                btn.Content = "Limpando...";
                UpdateTransientLabel(StatusCleanRecent, true, "Limpando...");
                await Task.Run(() =>
                {
                    try
                    {
                        var recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                        if (Directory.Exists(recent))
                        {
                            foreach (var file in Directory.GetFiles(recent))
                                TryDeleteFile(file);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                UpdateTransientLabel(StatusCleanRecent, true, "Itens Limpos!");
                btn.Content = "Feito!";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("Recent Items", ex.Message);
                UpdateTransientLabel(StatusCleanRecent, false, "", "Falhou");
                btn.Content = "Falhou";
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("Recent Items", ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void BtnCleanIeCache_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _cleanedUp) return;
            var btn = (System.Windows.Controls.Button)sender;
            try
            {
                btn.IsEnabled = false;
                btn.Content = "Limpando...";
                UpdateTransientLabel(StatusCleanIeCache, true, "Limpando...");
                await Task.Run(() =>
                {
                    try
                    {
                        var ieCache = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            @"Microsoft\Windows\INetCache");
                        if (Directory.Exists(ieCache))
                        {
                            foreach (var file in Directory.GetFiles(ieCache, "*", SearchOption.AllDirectories))
                                TryDeleteFile(file);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                UpdateTransientLabel(StatusCleanIeCache, true, "Cache Limpo!");
                btn.Content = "Feito!";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("IE/Edge Cache", ex.Message);
                UpdateTransientLabel(StatusCleanIeCache, false, "", "Falhou");
                btn.Content = "Falhou";
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("IE/Edge Cache", ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void BtnCleanDumpsLogs_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _cleanedUp) return;
            var btn = (System.Windows.Controls.Button)sender;
            try
            {
                btn.IsEnabled = false;
                btn.Content = "Limpando...";
                UpdateTransientLabel(StatusCleanDumpsLogs, true, "Limpando...");
                await Task.Run(() =>
                {
                    try
                    {
                        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                        DeleteFilesInDir(Path.Combine(winDir, "Minidump"));
                        DeleteFilesInDir(Path.Combine(winDir, "Logs"));
                        var wer = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            @"Microsoft\Windows\WER");
                        if (Directory.Exists(wer))
                        {
                            foreach (var dir in Directory.GetDirectories(wer))
                                TryDeleteDirectory(dir);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                UpdateTransientLabel(StatusCleanDumpsLogs, true, "Limpos!");
                btn.Content = "Feito!";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("Limpeza", ex.Message);
                UpdateTransientLabel(StatusCleanDumpsLogs, false, "", "Falhou");
                btn.Content = "Falhou";
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("Limpeza", ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private async void BtnSfcScan_Click(object sender, RoutedEventArgs e)
        {
            if (_cleanedUp || _isLoading || _sfcRunning || _dismRunning) return;
            var btn = (System.Windows.Controls.Button)sender;
            _sfcRunning = true;
            _sfcProgress = 0;
            _sfcStatus = "Preparando...";
            _sfcLastOutput = "";
            UpdateSfcUi(btn);

            _sfcCts = new CancellationTokenSource();
            var token = _sfcCts.Token;

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Reparo Completo (DISM + SFC)", "ExmTweaks");
            Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Processo em andamento — não feche o KitLugia");

            // Aviso visível no status
            UpdateTransientLabel(StatusSfcScan, true, "⚠️ Processo em andamento — não feche o KitLugia");

            // Etapa 1: DISM RestoreHealth (sempre primeiro na ordem correta)
            Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Etapa 1/3: DISM RestoreHealth...");
            _dismLastOutput = "";
            bool dismOk = await RunDismWithProgress("RestoreHealth", btn, token, taskId);

            // Etapa 2: DISM Cleanup (só se RestoreHealth OK)
            if (dismOk && !token.IsCancellationRequested)
            {
                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Etapa 2/3: DISM Cleanup...");
                dismOk = await RunDismWithProgress("StartComponentCleanup /ResetBase", btn, token, taskId);
            }

            // Etapa 3: SFC (só se DISM OK)
            int sfcExitCode = -1;
            if (dismOk && !token.IsCancellationRequested)
            {
                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Etapa 3/3: SFC /scannow...");
                try { sfcExitCode = await RunSfcProcessAsync(btn, token, taskId); }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }
            else if (!dismOk && !token.IsCancellationRequested)
            {
                _sfcLastOutput = "DISM falhou — execute DISM manualmente antes do SFC";
            }

            _sfcRunning = false;
            _sfcCts?.Dispose();
            _sfcCts = null;

            bool sfcOk = sfcExitCode == 0 || sfcExitCode == 1;
            bool allOk = dismOk && sfcOk;

            if (!IsLoaded || _cleanedUp)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, allOk, allOk
                    ? "Reparo concluído em background após navegação."
                    : "Reparo terminou em background com falha; consulte os logs do Windows.");
                return;
            }
            ProgressSfc.IsIndeterminate = false;
            ProgressSfc.Visibility = System.Windows.Visibility.Collapsed;

            string display = !string.IsNullOrEmpty(_sfcLastOutput) ? _sfcLastOutput : (allOk ? "Concluído" : "Falhou");
            string resultMsg;
            if (allOk)
            {
                resultMsg = "DISM + SFC concluídos. Sistema reparado.";
                ShowSuccess("Reparo Completo", resultMsg);
            }
            else if (dismOk)
            {
                resultMsg = $"DISM OK, SFC falhou (código {sfcExitCode})";
                ShowInfo("Reparo Completo", resultMsg);
            }
            else
            {
                resultMsg = "DISM falhou. Veja o status para detalhes.";
                ShowInfo("Reparo Completo", resultMsg);
            }

            Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, allOk, resultMsg);
            UpdateTransientLabel(StatusSfcScan, allOk, display, "Parado");
            btn.IsEnabled = true;
            btn.Content = allOk ? "Concluído" : "Falhou";
            _sfcStatus = allOk ? "Concluído" : "Falhou";
        }

        private async Task<int> RunSfcProcessAsync(System.Windows.Controls.Button btn, CancellationToken token, string taskId)
        {
            try
            {
                return await RunProcessWithProgressAsync("sfc", "/scannow", btn, token, false, taskId);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return await RunProcessWithProgressAsync("cmd.exe", "/c sfc /scannow", btn, token, true, taskId);
            }
        }

        private async Task<int> RunProcessWithProgressAsync(string exe, string args, System.Windows.Controls.Button btn, CancellationToken token, bool isSfc, string taskId)
        {
            using var p = new Process();
            p.StartInfo.FileName = exe;
            p.StartInfo.Arguments = args;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            p.EnableRaisingEvents = true;

            var progressRegex = new Regex(@"(\d+)%");
            int lastProgress = -1;

            DataReceivedEventHandler handler = (_, args2) =>
            {
                if (args2.Data != null && !token.IsCancellationRequested)
                {
                    // Captura a última linha de saída real do SFC
                    string line = args2.Data.Trim();
                    if (line.Length > 0 && !line.Contains('%'))
                        _sfcLastOutput = line.Length > 80 ? line[..80] + "..." : line;

                    var m = progressRegex.Match(args2.Data);
                    int prog;
                    if (m.Success && int.TryParse(m.Groups[1].Value, out prog))
                    {
                        if (prog != lastProgress)
                        {
                            lastProgress = prog;
                            if (isSfc)
                            {
                                _sfcProgress = prog;
                                _sfcStatus = $"{prog}%";
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (IsLoaded && !token.IsCancellationRequested)
                                        UpdateSfcProgress(btn, prog);
                                }));
                            }
                            // ⬇️ NOVO: Reportar progresso ao tracker
                            Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, $"{prog}%");
                        }
                    }
                }
            };

            p.OutputDataReceived += handler;
            p.ErrorDataReceived += handler;

            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            await p.WaitForExitAsync(token);
            return p.ExitCode;
        }

        private void UpdateSfcUi(System.Windows.Controls.Button btn)
        {
            btn.IsEnabled = false;
            btn.Content = "Executando...";
            UpdateTransientLabel(StatusSfcScan, true, "Escaneando...");
            ProgressSfc.Visibility = System.Windows.Visibility.Visible;
            ProgressSfc.IsIndeterminate = true;
        }

        private void UpdateSfcProgress(System.Windows.Controls.Button btn, int pct)
        {
            if (ProgressSfc.IsIndeterminate)
                ProgressSfc.IsIndeterminate = false;
            btn.Content = $"{pct}%";
            ProgressSfc.Value = pct;
        }

        private async void BtnDism_Click(object sender, RoutedEventArgs e)
        {
            if (_cleanedUp || _isLoading || _dismRunning || _sfcRunning) return;
            var btn = (System.Windows.Controls.Button)sender;
            _dismRunning = true;
            _dismProgress = 0;
            _dismStatus = "Iniciando...";
            _dismLastOutput = "";
            UpdateDismUi(btn);

            _dismCts = new CancellationTokenSource();
            var token = _dismCts.Token;

            // ⬇️ NOVO: Registrar no BackgroundTaskTracker
            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("DISM RestoreHealth + Cleanup", "ExmTweaks");

            bool dismOk = await RunDismWithProgress("RestoreHealth", btn, token, taskId);
            if (dismOk)
                dismOk = await RunDismWithProgress("StartComponentCleanup /ResetBase", btn, token, taskId);

            _dismRunning = false;
            _dismCts?.Dispose();
            _dismCts = null;

            string display = !string.IsNullOrEmpty(_dismLastOutput) ? _dismLastOutput : (dismOk ? "Concluído" : "Falhou");
            Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, dismOk, display);

            if (!IsLoaded || _cleanedUp) return;
            ProgressDism.Visibility = System.Windows.Visibility.Collapsed;

            UpdateTransientLabel(StatusDism, dismOk, display, "Parado");
            btn.IsEnabled = true;
            btn.Content = dismOk ? "Concluído" : "Falhou";
            _dismStatus = dismOk ? "Concluído" : "Falhou";
            if (dismOk)
                ShowSuccess("DISM", "Reparo e limpeza WinSxS concluídos.");
            else
                ShowInfo("DISM", $"Falha: {_dismLastOutput}");
        }

        private async Task<bool> RunDismWithProgress(string args, System.Windows.Controls.Button btn, CancellationToken token, string taskId)
        {
            try
            {
                using var p = new Process();
                p.StartInfo.FileName = "dism";
                p.StartInfo.Arguments = $"/Online /Cleanup-Image /{args}";
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.EnableRaisingEvents = true;

                var dismRegex = new Regex(@"(\d+\.?\d*)%");
                int lastProgress = -1;

                DataReceivedEventHandler handler = (_, args2) =>
                {
                    if (args2.Data != null && !token.IsCancellationRequested)
                    {
                        // Captura a última linha de saída real
                        string line = args2.Data.Trim();
                        if (line.Length > 0 && !line.Contains('%'))
                            _dismLastOutput = line.Length > 80 ? line[..80] + "..." : line;

                        var m = dismRegex.Match(args2.Data);
                        double pct;
                        if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out pct))
                        {
                            int prog = (int)Math.Round(pct);
                            if (prog != lastProgress)
                            {
                                lastProgress = prog;
                                _dismProgress = prog;
                                _dismStatus = $"{prog}%";
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (IsLoaded && !token.IsCancellationRequested)
                                        UpdateDismProgress(btn, prog);
                                }));
                                // ⬇️ NOVO: Reportar progresso ao tracker
                                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, $"{prog}%");
                            }
                        }
                    }
                };

                p.OutputDataReceived += handler;
                p.ErrorDataReceived += handler;

                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                await p.WaitForExitAsync(token);
                return p.ExitCode == 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private void UpdateDismUi(System.Windows.Controls.Button btn)
        {
            btn.IsEnabled = false;
            btn.Content = "0%";
            UpdateTransientLabel(StatusDism, true, "Executando...");
            ProgressDism.Visibility = System.Windows.Visibility.Visible;
            ProgressDism.IsIndeterminate = false;
            ProgressDism.Value = 0;
        }

        private void UpdateDismProgress(System.Windows.Controls.Button btn, int pct)
        {
            btn.Content = $"{pct}%";
            ProgressDism.Value = pct;
        }

        // --- SISTEMA E MEMÓRIA ---

        private async void ChkDisablePrefetch_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisablePrefetch, StatusDisablePrefetch, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
                Registry.SetValue(path, "EnablePrefetcher", active ? 0 : 3, RegistryValueKind.DWord);
                Registry.SetValue(path, "EnableSuperfetch", active ? 0 : 3, RegistryValueKind.DWord);
            }, "Prefetch", "Prefetch e Superfetch desativados (reduz I/O em SSD).", "Restaurado para padrão (3).");
        }

        private async void ChkLargeSystemCache_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkLargeSystemCache, StatusLargeSystemCache, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
                Registry.SetValue(path, "LargeSystemCache", active ? 1 : 0, RegistryValueKind.DWord);
            }, "Large Cache", "LargeSystemCache ativado (mais RAM para cache de arquivos).", "Restaurado.");
        }

        private async void ChkDisablePagingExecutive_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisablePagingExecutive, StatusDisablePagingExecutive, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
                Registry.SetValue(path, "DisablePagingExecutive", active ? 1 : 0, RegistryValueKind.DWord);
            }, "Paging", "DisablePagingExecutive=1 (kernel/drivers fixos na RAM).", "Restaurado.");
        }

        private async void ChkDisableExceptionChain_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableExceptionChain, StatusDisableExceptionChain, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
                if (active)
                    Registry.SetValue(path, "DisableExceptionChainValidation", 1, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(path, true);
                    key?.DeleteValue("DisableExceptionChainValidation", false);
                }
            }, "Exception Chain", "Validação de cadeia de exceção desativada.", "Restaurado.");
        }

        private async void ChkDisableCfg_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableCfg, StatusDisableCfg, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
                Registry.SetValue(path, "EnableCfg", active ? 0 : 1, RegistryValueKind.DWord);
            }, "CFG", "Control Flow Guard desativado (ganho FPS, menos segurança).", "Restaurado.");
        }

        private async void ChkDistributeTimers_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDistributeTimers, StatusDistributeTimers, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
                Registry.SetValue(path, "DistributeTimers", active ? 1 : 0, RegistryValueKind.DWord);
            }, "Timers", "DistributeTimers=1 (timers distribuídos entre núcleos).", "Restaurado.");
        }

        // --- PRIVACIDADE E TELEMETRIA ---

        private async void ChkBlockCortana_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkBlockCortana, StatusBlockCortana, active =>
            {
                using var search = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Windows Search");
                if (search != null && active)
                {
                    search.SetValue("AllowCortana", 0, RegistryValueKind.DWord);
                    search.SetValue("AllowCloudSearch", 0, RegistryValueKind.DWord);
                    search.SetValue("AllowCortanaAboveLock", 0, RegistryValueKind.DWord);
                    search.SetValue("AllowSearchToUseLocation", 0, RegistryValueKind.DWord);
                    search.SetValue("ConnectedSearchUseWeb", 0, RegistryValueKind.DWord);
                    search.SetValue("DisableWebSearch", 1, RegistryValueKind.DWord);
                }
                else if (search != null)
                {
                    search.DeleteValue("AllowCortana", false);
                    search.DeleteValue("AllowCloudSearch", false);
                    search.DeleteValue("AllowCortanaAboveLock", false);
                    search.DeleteValue("AllowSearchToUseLocation", false);
                    search.DeleteValue("ConnectedSearchUseWeb", false);
                    search.DeleteValue("DisableWebSearch", false);
                }
            }, "Cortana", "Cortana bloqueada completamente via política de grupo.", "Restaurado.");
        }

        private async void ChkDisableActivityFeed_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableActivityFeed, StatusDisableActivityFeed, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\System");
                if (key != null && active)
                    key.SetValue("EnableActivityFeed", 0, RegistryValueKind.DWord);
                else if (key != null)
                    key.DeleteValue("EnableActivityFeed", false);
            }, "Activity Feed", "Activity Feed desativado (histórico não é mais coletado).", "Restaurado.");
        }

        private async void ChkDisableWindowsFeeds_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableWindowsFeeds, StatusDisableWindowsFeeds, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Windows Feeds");
                if (key != null && active)
                    key.SetValue("EnableFeeds", 0, RegistryValueKind.DWord);
                else if (key != null)
                    key.DeleteValue("EnableFeeds", false);
            }, "Feeds", "Windows Feeds (News & Interests) desativado.", "Restaurado.");
        }

        private async void ChkBlockAdvertisingId_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkBlockAdvertisingId, StatusBlockAdvertisingId, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"Software\Policies\Microsoft\Windows\AdvertisingInfo");
                if (key != null && active)
                    key.SetValue("DisabledByGroupPolicy", 1, RegistryValueKind.DWord);
                else if (key != null)
                    key.DeleteValue("DisabledByGroupPolicy", false);
            }, "Advertising ID", "Advertising ID bloqueado por política de grupo.", "Restaurado.");
        }

        private async void ChkDisableConsumerFeatures_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableConsumerFeatures, StatusDisableConsumerFeatures, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\CloudContent");
                if (key != null && active)
                {
                    key.SetValue("DisableWindowsConsumerFeatures", 1, RegistryValueKind.DWord);
                    key.SetValue("DisableThirdPartySuggestions", 1, RegistryValueKind.DWord);
                }
                else if (key != null)
                {
                    key.DeleteValue("DisableWindowsConsumerFeatures", false);
                    key.DeleteValue("DisableThirdPartySuggestions", false);
                }
            }, "Consumer Features", "Sugestões e promoções da Microsoft bloqueadas.", "Restaurado.");
        }

        private async void ChkDisableErrorReporting_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableErrorReporting, StatusDisableErrorReporting, active =>
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting");
                if (key != null && active)
                {
                    key.SetValue("Disabled", 1, RegistryValueKind.DWord);
                    key.SetValue("DoReport", 0, RegistryValueKind.DWord);
                    key.SetValue("LoggingDisabled", 1, RegistryValueKind.DWord);
                }
                else if (key != null)
                {
                    key.DeleteValue("Disabled", false);
                    key.DeleteValue("DoReport", false);
                    key.DeleteValue("LoggingDisabled", false);
                }
            }, "WER", "Error Reporting desativado (relatórios não são enviados).", "Restaurado.");
        }

        // --- REDE AVANÇADA ---

        private async void ChkNetworkThrottlingIndex_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkNetworkThrottlingIndex, StatusNetworkThrottlingIndex, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
                if (active)
                {
                    Registry.SetValue(path, "NetworkThrottlingIndex", -1, RegistryValueKind.DWord);
                    Registry.SetValue(path, "SystemResponsiveness", 0, RegistryValueKind.DWord);
                }
                else
                {
                    Registry.SetValue(path, "NetworkThrottlingIndex", 10, RegistryValueKind.DWord);
                    Registry.SetValue(path, "SystemResponsiveness", 20, RegistryValueKind.DWord);
                }
            }, "Network Throttle", "NetworkThrottlingIndex=0xFFFFFFFF (sem limitação) e SystemResponsiveness=0.", "Restaurado.");
        }

        // --- SERVIÇOS DO SISTEMA ---

        private async void ChkDisableSpooler_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSpooler, StatusDisableSpooler, active =>
            {
                SetServiceStart("Spooler", active ? 4 : 3);
            }, "Spooler", "Print Spooler desativado (economiza RAM).", "Restaurado.");
        }

        private async void ChkDisableBluetooth_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableBluetooth, StatusDisableBluetooth, active =>
            {
                int val = active ? 4 : 3;
                SetServiceStart("BTAGService", val);
                SetServiceStart("bthserv", val);
                SetServiceStart("BthAvctpSvc", val);
                SetServiceStart("BluetoothUserService", val);
            }, "Bluetooth", "Serviços Bluetooth desativados.", "Restaurado.");
        }

        private async void ChkDisableMapsBroker_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableMapsBroker, StatusDisableMapsBroker, active =>
            {
                SetServiceStart("MapsBroker", active ? 4 : 3);
            }, "MapsBroker", "MapsBroker desativado (mapas offline não baixam).", "Restaurado.");
        }

        private async void ChkDisableSysMain_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkDisableSysMain, StatusDisableSysMain, active =>
            {
                SetServiceStart("SysMain", active ? 4 : 3);
            }, "SysMain", "SysMain (Superfetch) desativado (recomendado para SSD).", "Restaurado.");
        }

        // --- PERIFÉRICOS ---

        private async void ChkKeyboardDataQueue_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkKeyboardDataQueue, StatusKeyboardDataQueue, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters";
                if (active)
                    Registry.SetValue(path, "KeyboardDataQueueSize", 100, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(path, true);
                    key?.DeleteValue("KeyboardDataQueueSize", false);
                }
            }, "Keyboard Queue", "Fila de dados do teclado=100 (menos input loss).", "Restaurado.");
        }

        private async void ChkMouseDataQueue_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedToggleAsync(ChkMouseDataQueue, StatusMouseDataQueue, active =>
            {
                var path = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters";
                if (active)
                    Registry.SetValue(path, "MouseDataQueueSize", 100, RegistryValueKind.DWord);
                else
                {
                    using var key = Registry.LocalMachine.OpenSubKey(path, true);
                    key?.DeleteValue("MouseDataQueueSize", false);
                }
            }, "Mouse Queue", "Fila de dados do mouse=100 (maior precisão).", "Restaurado.");
        }

        // --- HELPERS ---

        private static void TryDeleteFile(string path)
        {
            try { File.Delete(path); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { Directory.Delete(path, true); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private static void DeleteFilesInDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                TryDeleteFile(file);
            foreach (var sub in Directory.GetDirectories(dir))
                TryDeleteDirectory(sub);
        }

    }
}
