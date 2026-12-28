using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using KitLugia.Core;
using KitLugia.GUI.Services;

using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    public partial class OptimizationPage : Page
    {
        private bool _isLoading = true;
        private bool _isOptimizationOperation;
        private bool _cleanedUp;

        public OptimizationPage()
        {
            InitializeComponent();
            this.Unloaded += OptimizationPage_Unloaded;
            this.Loaded += OptimizationPage_Loaded;
        }

        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            this.Unloaded -= OptimizationPage_Unloaded;
            this.Loaded -= OptimizationPage_Loaded;
            this.DataContext = null;
        }

        private void OptimizationPage_Unloaded(object sender, RoutedEventArgs e) => Cleanup();

        private async void OptimizationPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            try
            {
                await LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("OptimizationPage_Loaded", ex.Message);
            }
            finally
            {
                _isOptimizationOperation = false;
            }
        }

        private async Task LoadStateAsync()
        {
            if (_cleanedUp) return;
            _isLoading = true;
            bool loadSucceeded = false;
            try
            {
                // Snapshot dos settings simples na UI; somente consultas de sistema
                // potencialmente lentas rodam no worker.
                var trayService = GetTrayService();
                bool autoCleanEnabled = trayService?.AutoCleanEnabled ?? false;
                int threshold = trayService?.AutoCleanThresholdPercent ?? 80;
                int interval = trayService?.MonitorIntervalSeconds ?? 30;

                var state = await Task.Run(() =>
                {
                    var memInfo = MemoryOptimizer.GetMemoryStats();
                    double cpuLoad = GetCpuLoad();
                    TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
                    var plans = Toolbox.GetAllPowerPlans();
                    var activePlan = Toolbox.GetActivePowerPlan();
                    bool startWithWindows = TrayIconService.IsAutoStartEnabled();
                    bool turboBoot = SystemTweaks.IsTurboBootEnabled();
                    bool turboShutdown = SystemTweaks.IsFastShutdownEnabled();
                    return (RamPercent: memInfo.Percent, CpuLoad: cpuLoad, Uptime: uptime,
                        Plans: plans, ActivePlan: activePlan, StartWithWindows: startWithWindows,
                        TurboBoot: turboBoot, TurboShutdown: turboShutdown);
                });

                // O await retorna ao Dispatcher; não há Invoke síncrono do worker e
                // nenhuma atualização é aplicada depois que a página foi descarregada.
                if (_cleanedUp || !IsLoaded) return;
                TxtRamUsage.Text = $"{state.RamPercent:F0}%";
                TxtCpuUsage.Text = $"{state.CpuLoad:F0}%";
                TxtAutoCleanStatus.Text = autoCleanEnabled ? "ON" : "OFF";
                TxtUptime.Text = state.Uptime.TotalDays >= 1
                    ? $"{(int)state.Uptime.TotalDays}d {state.Uptime.Hours}h"
                    : $"{state.Uptime.Hours}h {state.Uptime.Minutes}m";

                ChkAutoClean.IsChecked = autoCleanEnabled;
                SliderThreshold.Value = threshold;
                TxtThresholdValue.Text = $"{threshold}%";
                SliderInterval.Value = interval;
                TxtIntervalValue.Text = $"{interval} segundos";

                CmbPowerPlan.Items.Clear();
                foreach (var plan in state.Plans)
                {
                    var item = new ComboBoxItem { Content = plan.Name, Tag = plan.Guid };
                    CmbPowerPlan.Items.Add(item);
                    if (plan.Guid.Equals(state.ActivePlan.Guid, StringComparison.OrdinalIgnoreCase))
                        CmbPowerPlan.SelectedItem = item;
                }

                ChkStartWithWindows.IsChecked = state.StartWithWindows;
                ChkTurboBoot.IsChecked = state.TurboBoot;
                ChkTurboShutdown.IsChecked = state.TurboShutdown;
                loadSucceeded = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("OptimizationPage.LoadStateAsync", ex.Message);
            }
            finally
            {
                // Libera os toggles somente apos uma leitura bem-sucedida;
                // BtnRefreshPowerPlans_Click permite tentar novamente.
                if (!_cleanedUp && IsLoaded) _isLoading = !loadSucceeded;
            }
        }

        // "?"?"🧹 Auto-Clean "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private async void ChkAutoClean_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("OTIMIZAÇÃO", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
                return;
            }
            bool enable = ChkAutoClean.IsChecked == true;
            var tray = GetTrayService();
            ChkAutoClean.IsEnabled = false;
            try
            {
                var actual = await Task.Run(() =>
                {
                    if (tray == null) return (bool?)null;
                    tray.AutoCleanEnabled = enable;
                    tray.SaveSettings();
                    return tray.AutoCleanEnabled;
                });
                if (actual.HasValue)
                {
                    ChkAutoClean.IsChecked = actual.Value;
                    TxtAutoCleanStatus.Text = actual.Value ? "ON" : "OFF";
                    if (actual.Value != enable && Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("OTIMIZAÇÃO", "Não foi possível confirmar a alteração da limpeza automática. O controle foi sincronizado com o estado real.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("ChkAutoClean_Click", ex.Message);
                try
                {
                    bool? actual = await Task.Run(() => tray?.AutoCleanEnabled);
                    if (actual.HasValue)
                    {
                        ChkAutoClean.IsChecked = actual.Value;
                        TxtAutoCleanStatus.Text = actual.Value ? "ON" : "OFF";
                    }
                }
                catch (Exception verifyEx) { Logger.LogWarning("ChkAutoClean_Click", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("OTIMIZAÇÃO", ex.Message);
            }
            finally { ChkAutoClean.IsEnabled = true; }
        }

        private void SliderThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || TxtThresholdValue == null) return;
            int value = (int)e.NewValue;
            TxtThresholdValue.Text = $"{value}%";
            var tray = GetTrayService();
            if (tray != null)
            {
                // Mantém TraySettings\Threshold e AdvancedRamClean\AutoReductLimit
                // sincronizados. LoadSettings lê a segunda chave por último.
                tray.SetAutoCleanThresholdPercent(value);
            }
        }

        private void SliderInterval_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || TxtIntervalValue == null) return;
            int value = (int)e.NewValue;
            TxtIntervalValue.Text = $"{value} segundos";
            var tray = GetTrayService();
            if (tray != null)
            {
                tray.MonitorIntervalSeconds = value;
                tray.SaveSettings();
            }
        }

        // "?"?"⚡ Power Plans "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private async void CmbPowerPlan_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (CmbPowerPlan.SelectedItem is not ComboBoxItem item) return;
            string? guid = item.Tag?.ToString();
            if (string.IsNullOrEmpty(guid)) return;
            string planName = item.Content?.ToString() ?? "selecionado";
            try
            {
                var result = await Task.Run(() => Toolbox.SetActivePowerPlan(guid));
                if (IsLoaded)
                    ShowResult(result.Success
                        ? $"✅. Plano de energia alterado para: {planName}"
                        : $"❌ Não foi possível ativar o plano: {planName}. {result.Message}");
            }
            catch (Exception ex) { Logger.LogError("CmbPowerPlan_SelectionChanged", ex.Message); }
        }

        private async void BtnRefreshPowerPlans_Click(object sender, RoutedEventArgs e)
        {
            await LoadStateAsync();
        }

        private async void BtnUltimatePower_Click(object sender, RoutedEventArgs e)
        {
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            try
            {
                var result = await Task.Run(() => Toolbox.UnlockAndActivateUltimatePerformance());
                ShowResult(result.Success ? $"✅. {result.Message}" : $"✅ {result.Message}");
                if (result.Success) _ = LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnUltimatePower_Click", ex.Message);
            }
            finally
            {
                _isOptimizationOperation = false;
            }
        }

        // "?"?"🚀 Startup "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private async void ChkStartWithWindows_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("OTIMIZAÇÃO", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
                return;
            }
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            bool enable = ChkStartWithWindows.IsChecked == true;
            ChkStartWithWindows.IsEnabled = false;
            try
            {
                bool actual = await Task.Run(() =>
                {
                    TrayIconService.SetAutoStart(enable);
                    return TrayIconService.IsAutoStartEnabled();
                });
                if (_cleanedUp || !IsLoaded) return;
                ChkStartWithWindows.IsChecked = actual;
                if (actual != enable)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("OTIMIZAÇÃO", "O Windows não confirmou a alteração da inicialização com o Windows. O controle foi sincronizado com o estado real.");
                    return;
                }
                ShowResult(actual ? "✅. Inicialização com Windows ativada." : "❌️ Inicialização com Windows desativada.");
            }
            catch (Exception ex)
            {
                Logger.LogError("ChkStartWithWindows_Click", ex.Message);
                bool actual = !enable;
                try { actual = await Task.Run(TrayIconService.IsAutoStartEnabled); }
                catch (Exception verifyEx) { Logger.LogWarning("ChkStartWithWindows_Click", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (IsLoaded) ChkStartWithWindows.IsChecked = actual;
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("OTIMIZAÇÃO", ex.Message);
            }
            finally
            {
                ChkStartWithWindows.IsEnabled = true;
                _isOptimizationOperation = false;
            }
        }

        private async void ChkTurboBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("OTIMIZAÇÃO", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
                return;
            }
            bool enable = ChkTurboBoot.IsChecked == true;
            ChkTurboBoot.IsEnabled = false;
            try
            {
                bool actual = await Task.Run(() =>
                {
                    SystemTweaks.ToggleTurboBoot(enable);
                    return SystemTweaks.IsTurboBootEnabled();
                });
                if (IsLoaded) ChkTurboBoot.IsChecked = actual;
                if (actual != enable)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("OTIMIZAÇÃO", "O Windows não confirmou a alteração do Turbo Boot. O controle foi sincronizado com o estado real.");
                    return;
                }
                var tray = GetTrayService();
                await Task.Run(() =>
                {
                    if (tray != null) { tray.TurboBootEnabled = actual; tray.SaveSettings(); }
                });
                if (IsLoaded) ShowResult(actual ? "✅. Turbo Boot ativado." : "❌️ Turbo Boot desativado.");
            }
            catch (Exception ex)
            {
                Logger.LogError("ChkTurboBoot_Click", ex.Message);
                bool actual = !enable;
                try { actual = await Task.Run(SystemTweaks.IsTurboBootEnabled); }
                catch (Exception verifyEx) { Logger.LogWarning("ChkTurboBoot_Click", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (IsLoaded) ChkTurboBoot.IsChecked = actual;
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("OTIMIZAÇÃO", ex.Message);
            }
            finally { ChkTurboBoot.IsEnabled = true; }
        }

        private async void ChkTurboShutdown_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("OTIMIZAÇÃO", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
                return;
            }
            bool enable = ChkTurboShutdown.IsChecked == true;
            ChkTurboShutdown.IsEnabled = false;
            try
            {
                bool actual = await Task.Run(() =>
                {
                    SystemTweaks.ToggleFastShutdown();
                    return SystemTweaks.IsFastShutdownEnabled();
                });
                if (IsLoaded) ChkTurboShutdown.IsChecked = actual;
                if (actual != enable)
                {
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError("OTIMIZAÇÃO", "O Windows não confirmou a alteração do Turbo Shutdown. O controle foi sincronizado com o estado real.");
                    return;
                }
                var tray = GetTrayService();
                await Task.Run(() =>
                {
                    if (tray != null) { tray.TurboShutdownEnabled = actual; tray.SaveSettings(); }
                });
                if (IsLoaded) ShowResult(actual ? "✅. Turbo Shutdown ativado." : "❌️ Turbo Shutdown desativado.");
            }
            catch (Exception ex)
            {
                Logger.LogError("ChkTurboShutdown_Click", ex.Message);
                bool actual = !enable;
                try { actual = await Task.Run(SystemTweaks.IsFastShutdownEnabled); }
                catch (Exception verifyEx) { Logger.LogWarning("ChkTurboShutdown_Click", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (IsLoaded) ChkTurboShutdown.IsChecked = actual;
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("OTIMIZAÇÃO", ex.Message);
            }
            finally { ChkTurboShutdown.IsEnabled = true; }
        }

        // "?"?"🔧 Tarefas de Manutenção "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private async void BtnQuickCleanTemp_Click(object sender, RoutedEventArgs e)
        {
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            try
            {
                ShowResult("Y Limpando arquivos temporários...");
                var result = await Task.Run(() => Toolbox.CleanTemporaryFiles());
                ShowResult($"✅. Temporários: {result.TotalBytesFreed / 1024 / 1024:N1} MB liberados.");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnQuickCleanTemp_Click", ex.Message);
            }
            finally
            {
                _isOptimizationOperation = false;
            }
        }

        private async void BtnOptimizeRam_Click(object sender, RoutedEventArgs e)
        {
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            try
            {
                ShowResult("Y' Otimizando RAM...");
                var result = await Task.Run(() => MemoryOptimizer.Optimize(MemoryOptimizer.CleaningMode.Normal));
                if (_cleanedUp || !IsLoaded) return;
                var memInfo = MemoryOptimizer.GetMemoryStats();
                ShowResult(result.Success
                    ? $"✅ {result.Message}. Uso atual: {memInfo.Percent:F0}% ({memInfo.UsedGB:F1} GB)."
                    : $"⚠️ Limpeza parcial/falhou: {result.Message}. Uso atual: {memInfo.Percent:F0}% ({memInfo.UsedGB:F1} GB).");
                TxtRamUsage.Text = $"{memInfo.Percent:F0}%";
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnOptimizeRam_Click", ex.Message);
            }
            finally
            {
                _isOptimizationOperation = false;
            }
        }

        private async void BtnCheckDisk_Click(object sender, RoutedEventArgs e)
        {
            ShowResult("Agendando verificação de disco para próxima reinicialização...");
            try
            {
                var result = await Task.Run(() => Toolbox.ScheduleDiskCheck("C:"));
                if (IsLoaded)
                    ShowResult(result.Success
                        ? "✅. CHKDSK agendado para C: na próxima reinicialização."
                        : $"❌ Não foi possível agendar CHKDSK: {result.Message}");
            }
            catch (Exception ex) { Logger.LogError("BtnCheckDisk_Click", ex.Message); if (IsLoaded) ShowResult($"❌ Erro ao agendar CHKDSK: {ex.Message}"); }
        }

        private async void BtnFlushDns_Click(object sender, RoutedEventArgs e)
        {
            if (_isOptimizationOperation) return;
            _isOptimizationOperation = true;
            try
            {
                ShowResult("YO Limpando cache DNS...");
                var result = await Task.Run(() => Toolbox.FlushDnsCache());
                ShowResult($"✅. {result.Message}");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnFlushDns_Click", ex.Message);
            }
            finally
            {
                _isOptimizationOperation = false;
            }
        }

        // "?"?"🛠️ Helpers "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private static TrayIconService? GetTrayService()
        {
            if (Application.Current.MainWindow is MainWindow mw)
                return mw.TrayService;
            return null;
        }

        private static double GetCpuLoad()
        {
            try
            {
                using var counter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                counter.NextValue(); // Primeira leitura sempre retorna 0
                System.Threading.Thread.Sleep(100);
                return counter.NextValue();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return 0; }
        }

        private void ShowResult(string message)
        {
            if (_cleanedUp || !IsLoaded) return;
            TxtActionResult.Text = message;
        }
    }
}
