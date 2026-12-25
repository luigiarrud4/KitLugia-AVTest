using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KitLugia.Core;
using KitLugia.GUI.Services;
using Microsoft.Win32;

using CheckBox = System.Windows.Controls.CheckBox;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;

namespace KitLugia.GUI.Pages
{
    public partial class SecurityPage : Page
    {
        private bool _isLoading = true;

        public SecurityPage()
        {
            InitializeComponent();
            this.Unloaded += SecurityPage_Unloaded;
            this.Loaded += SecurityPage_Loaded;
        }

        public void Cleanup()
        {
            this.Unloaded -= SecurityPage_Unloaded;
            this.Loaded -= SecurityPage_Loaded;
            this.DataContext = null;
        }

        private void SecurityPage_Unloaded(object sender, RoutedEventArgs e) => Cleanup();

        private async void SecurityPage_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadStateAsync();
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            _ = LoadStateAsync();
        }

        private async Task LoadStateAsync()
        {
            _isLoading = true;
            TxtSecurityScore.Text = "Calculando...";

            try
            {
            await Task.Run(() =>
            {
                bool defenderDisabled = SystemTweaks.IsMSDefenderDisabled();
                bool vbsEnabled = SystemTweaks.IsVbsEnabled();
                bool telemetryDisabled = IsTelemetryDisabled();
                bool activityHistoryDisabled = IsActivityHistoryDisabled();
                bool adIdDisabled = IsAdIdDisabled();
                bool locationDisabled = IsLocationDisabled();
                bool remoteRegistryDisabled = IsRemoteRegistryDisabled();
                bool rdpDisabled = IsRdpDisabled();
                bool firewallEnabled = IsFirewallEnabled();
                bool realtimeDisabled = IsRealtimeProtectionDisabled();
                bool smartScreenEnabled = IsSmartScreenEnabled();
                int uacLevel = GetUACLevel();

                Dispatcher.Invoke(() =>
                {
                    // Defender
                    ChkDefender.IsChecked = !defenderDisabled;
                    TxtDefenderStatus.Text = defenderDisabled ? "⚠️ Desativado — sistema vulnerável" : "✅ Ativo e protegendo";
                    TxtDefenderStatus.Foreground = defenderDisabled
                        ? new SolidColorBrush(Color.FromRgb(255, 80, 80))
                        : new SolidColorBrush(Color.FromRgb(76, 175, 80));

                    // Realtime
                    ChkRealtimeProtection.IsChecked = !realtimeDisabled;

                    // VBS — checkbox "ativo" = VBS habilitado
                    ChkVBS.IsChecked = vbsEnabled;

                    // SmartScreen
                    ChkSmartScreen.IsChecked = smartScreenEnabled;

                    // Firewall
                    ChkFirewall.IsChecked = firewallEnabled;
                    TxtFirewallStatus.Text = firewallEnabled ? "✅ Ativo" : "⚠️ Desativado";
                    TxtFirewallStatus.Foreground = firewallEnabled
                        ? new SolidColorBrush(Color.FromRgb(76, 175, 80))
                        : new SolidColorBrush(Color.FromRgb(255, 80, 80));

                    // Remote Registry — checkbox "ativo" = serviço desativado (mais seguro)
                    ChkRemoteRegistry.IsChecked = remoteRegistryDisabled;

                    // RDP — checkbox "ativo" = RDP desativado (mais seguro)
                    ChkRDP.IsChecked = rdpDisabled;

                    // Privacidade
                    ChkTelemetry.IsChecked = telemetryDisabled;
                    ChkActivityHistory.IsChecked = activityHistoryDisabled;
                    ChkAdID.IsChecked = adIdDisabled;
                    ChkLocation.IsChecked = locationDisabled;

                    // UAC
                    TxtUACLevel.Text = $"Nível atual: {GetUACLevelName(uacLevel)}";
                    SetUACComboSelection(uacLevel);

                    // Score
                    int score = CalculateSecurityScore(
                        !defenderDisabled, !realtimeDisabled, vbsEnabled, smartScreenEnabled,
                        firewallEnabled, remoteRegistryDisabled, rdpDisabled,
                        telemetryDisabled, adIdDisabled, uacLevel >= 1);
                    TxtSecurityScore.Text = $"{score}/100 — {GetScoreLabel(score)}";
                    TxtSecurityScore.Foreground = score >= 80
                        ? new SolidColorBrush(Color.FromRgb(76, 175, 80))
                        : score >= 50
                            ? new SolidColorBrush(Color.FromRgb(255, 165, 0))
                            : new SolidColorBrush(Color.FromRgb(255, 80, 80));

                });
            });
            }
            catch (Exception ex)
            {
                Logger.LogError("SecurityPage.LoadStateAsync", ex.Message);
                if (IsLoaded) TxtSecurityScore.Text = "Erro ao ler o estado";
            }
            finally
            {
                // Sempre libera os toggles: sem o finally, uma excecao (WMI/Registro)
                // deixaria _isLoading=true para sempre e todos os switches mortos.
                _isLoading = false;
            }
        }

        // ─── Toggle Handlers ────────────────────────────────────────────────────

        private async void ChkDefender_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool enable = ChkDefender.IsChecked == true;
            ChkDefender.IsEnabled = false;
            try
            {

                var defenderResult = await Task.Run(() =>
                {
                    if (enable) return SystemTweaks.EnableMSDefender();
                    SystemTweaks.DisableMSDefender();
                    return (true, "Defender desativado por política.");
                });

                if (!defenderResult.Item1)
                {
                    ChkDefender.IsChecked = false;
                    ChkDefender.IsEnabled = true;
                    ShowNotification("❌ Defender", defenderResult.Item2);
                    return;
                }

                ChkDefender.IsEnabled = true;
                ShowNotification(enable ? "✅ Políticas do Defender" : "⚠️ Defender Desativado",
                    enable ? defenderResult.Item2 : "Windows Defender foi desativado. Seu PC está vulnerável.");
                _ = LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkDefender_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkRealtimeProtection_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool enable = ChkRealtimeProtection.IsChecked == true;
            ChkRealtimeProtection.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    string keyPath = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection";
                    Registry.SetValue(keyPath, "DisableRealtimeMonitoring", enable ? 0 : 1, RegistryValueKind.DWord);
                });

                ChkRealtimeProtection.IsEnabled = true;
                ShowNotification(enable ? "✅ Proteção em Tempo Real Ativada" : "⚠️ Proteção em Tempo Real Desativada", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkRealtimeProtection_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkVBS_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool enable = ChkVBS.IsChecked == true;
            ChkVBS.IsEnabled = false;

            try
            {
                var result = await Task.Run(() => SystemTweaks.SetVbsEnabled(enable));
                if (!result.Success)
                {
                    ChkVBS.IsChecked = !enable;
                    ShowNotification("❌ VBS", result.Message);
                    return;
                }
                ShowNotification("🔄 VBS Alterado", result.Message);
            }
            catch (Exception ex)
            {
                // Reverte o checkbox para o estado real se o toggle falhar
                ChkVBS.IsChecked = !enable;
                Logger.Log($"VBS toggle FALHOU: {ex.Message}");
                ShowNotification("❌ VBS", $"Falha ao alterar VBS: {ex.Message}");
            }
            finally
            {
                ChkVBS.IsEnabled = true;
            }
        }

        private async void ChkSmartScreen_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool enable = ChkSmartScreen.IsChecked == true;
            ChkSmartScreen.IsEnabled = false;
            try
            {
            await Task.Run(() =>
            {
                // SmartScreen para apps e arquivos
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                    "EnableSmartScreen", enable ? 1 : 0, RegistryValueKind.DWord);
                // SmartScreen do Explorer (Win11)
                if (enable)
                {
                    using var expKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer");
                    if (expKey != null)
                        try { expKey.DeleteValue("SmartScreenEnabled"); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
                else
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\Explorer",
                        "SmartScreenEnabled", "Off", RegistryValueKind.String);
                }
                // SmartScreen para Edge
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\MicrosoftEdge\PhishingFilter",
                    "EnabledV9", enable ? 1 : 0, RegistryValueKind.DWord);
            });

            ChkSmartScreen.IsEnabled = true;
            ShowNotification(enable ? "✅ SmartScreen Ativado" : "⚠️ SmartScreen Desativado", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkSmartScreen_Click: {ex.Message}");
                ChkSmartScreen.IsChecked = !enable;
                ShowNotification("❌ Erro", ex.Message);
            }
            finally
            {
                ChkSmartScreen.IsEnabled = true;
            }
        }

        private async void ChkFirewall_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool enable = ChkFirewall.IsChecked == true;
            ChkFirewall.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    string action = enable ? "on" : "off";
                    SystemUtils.RunExternalProcess("netsh", $"advfirewall set allprofiles state {action}", hidden: true);
                });

                ChkFirewall.IsEnabled = true;
                ShowNotification(enable ? "✅ Firewall Ativado" : "⚠️ Firewall Desativado", "");
                _ = LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkFirewall_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkRemoteRegistry_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkRemoteRegistry.IsChecked == true; // checked = desativado (mais seguro)
            ChkRemoteRegistry.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    string action = disable ? "disabled" : "auto";
                    SystemUtils.RunExternalProcess("sc", $"config RemoteRegistry start= {action}", hidden: true);
                    if (disable)
                        SystemUtils.RunExternalProcess("sc", "stop RemoteRegistry", hidden: true);
                });

                ChkRemoteRegistry.IsEnabled = true;
                ShowNotification(disable ? "✅ Registro Remoto Desativado" : "⚠️ Registro Remoto Ativado", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkRemoteRegistry_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkRDP_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkRDP.IsChecked == true; // checked = desativado (mais seguro)
            ChkRDP.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server",
                        "fDenyTSConnections", disable ? 1 : 0, RegistryValueKind.DWord);
                });

                ChkRDP.IsEnabled = true;
                ShowNotification(disable ? "✅ RDP Desativado" : "⚠️ RDP Ativado", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkRDP_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkTelemetry_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkTelemetry.IsChecked == true;
            ChkTelemetry.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection",
                        "AllowTelemetry", disable ? 0 : 3, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection",
                        "AllowTelemetry", disable ? 0 : 3, RegistryValueKind.DWord);
                });

                ChkTelemetry.IsEnabled = true;
                ShowNotification(disable ? "✅ Telemetria Desativada" : "ℹ️ Telemetria Ativada", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkTelemetry_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkActivityHistory_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkActivityHistory.IsChecked == true;
            ChkActivityHistory.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "PublishUserActivities", disable ? 0 : 1, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "UploadUserActivities", disable ? 0 : 1, RegistryValueKind.DWord);
                });

                ChkActivityHistory.IsEnabled = true;
                ShowNotification(disable ? "✅ Histórico de Atividades Desativado" : "ℹ️ Histórico de Atividades Ativado", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkActivityHistory_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkAdID_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkAdID.IsChecked == true;
            ChkAdID.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
                        "Enabled", disable ? 0 : 1, RegistryValueKind.DWord);
                });

                ChkAdID.IsEnabled = true;
                ShowNotification(disable ? "✅ ID de Publicidade Desativado" : "ℹ️ ID de Publicidade Ativado", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkAdID_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void ChkLocation_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading)
            {
                if (sender is System.Windows.Controls.CheckBox cb) cb.IsChecked = !(cb.IsChecked == true);
                return;
            }
            bool disable = ChkLocation.IsChecked == true;
            ChkLocation.IsEnabled = false;
            try
            {

                await Task.Run(() =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors",
                        "DisableLocation", disable ? 1 : 0, RegistryValueKind.DWord);
                });

                ChkLocation.IsEnabled = true;
                ShowNotification(disable ? "✅ Localização Desativada" : "ℹ️ Localização Ativada", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em ChkLocation_Click: {ex.Message}");
                ShowNotification("❌ Erro", ex.Message);
                if (sender is System.Windows.Controls.Control c) c.IsEnabled = true;
            }
        }

        private async void CmbUACLevel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (CmbUACLevel.SelectedItem is not ComboBoxItem item) return;
            if (!int.TryParse(item.Tag?.ToString(), out int level)) return;

            bool uacApplied = await Task.Run(() => SetUACLevel(level));
            if (uacApplied)
                ShowNotification("🔑 UAC Atualizado", $"Nível: {item.Content}. Reinicie para aplicar.");
            else
            {
                SetUACComboSelection(GetUACLevel());
                ShowNotification("❌ UAC", "Não foi possível confirmar a alteração no Registro.");
            }
        }

        // ─── Ações Rápidas ───────────────────────────────────────────────────────

        private async void BtnMaxSecurity_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            if (!await mw.ShowConfirmationDialog(
                "Isso ativará TODAS as proteções:\n• Windows Defender\n• Firewall\n• SmartScreen\n• VBS\n• UAC Máximo\n• Desativa Telemetria, RDP e Registro Remoto\n\nAlgumas mudanças requerem reinicialização. Continuar?"))
                return;

            string taskId = Guid.NewGuid().ToString();
            BackgroundTaskTracker.Instance.RegisterTask(taskId, "Máxima Segurança", "Security");
            _isLoading = true;
            try
            {
            var securityResult = await Task.Run(() =>
            {
                var defender = SystemTweaks.EnableMSDefender();
                var firewall = SystemUtils.RunExternalProcessWithCode("netsh", "advfirewall set allprofiles state on", hidden: true);
                var vbs = SystemTweaks.SetVbsEnabled(true);
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1, RegistryValueKind.DWord);
                using (var expKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer"))
                    try { expKey?.DeleteValue("SmartScreenEnabled"); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                bool smartScreen = IsSmartScreenEnabled();
                bool telemetry = SetRegistryDwordVerified(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                bool rdp = SetRegistryDwordVerified(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1);
                bool remoteRegistry = DisableRemoteRegistryService();
                bool uac = SetUACLevel(2);
                return (Defender: defender, FirewallSuccess: firewall.ExitCode == 0, Vbs: vbs,
                    SmartScreen: smartScreen, Telemetry: telemetry, Rdp: rdp,
                    RemoteRegistry: remoteRegistry, Uac: uac);
            });

            bool securitySuccess = securityResult.Defender.Success && securityResult.FirewallSuccess && securityResult.Vbs.Success &&
                securityResult.SmartScreen && securityResult.Telemetry && securityResult.Rdp && securityResult.RemoteRegistry && securityResult.Uac;
            BackgroundTaskTracker.Instance.CompleteTask(taskId, securitySuccess,
                securitySuccess ? "Políticas de segurança confirmadas" :
                    $"Defender: {securityResult.Defender.Message}; Firewall: {(securityResult.FirewallSuccess ? "OK" : "falhou")}; VBS: {securityResult.Vbs.Message}; " +
                    $"SmartScreen={securityResult.SmartScreen}; Telemetria={securityResult.Telemetry}; RDP={securityResult.Rdp}; RemoteRegistry={securityResult.RemoteRegistry}; UAC={securityResult.Uac}");
            if (securitySuccess)
                mw.ShowSuccess("🛡️ Políticas de Segurança Confirmadas", "Defender, Firewall, SmartScreen, VBS, UAC e controles de rede confirmados. O Defender pode permanecer passivo se outro antivírus estiver registrado; reinicie para aplicar VBS.");
            else
                mw.ShowError("Segurança incompleta", $"Defender: {securityResult.Defender.Message}. Firewall: {(securityResult.FirewallSuccess ? "OK" : "falhou")}. VBS: {securityResult.Vbs.Message}. " +
                    $"SmartScreen={securityResult.SmartScreen}; Telemetria={securityResult.Telemetry}; RDP={securityResult.Rdp}; RemoteRegistry={securityResult.RemoteRegistry}; UAC={securityResult.Uac}.");
            await LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnMaxSecurity_Click", ex.Message);
            }
            finally
            {
                _isLoading = false;
            }
        }

        private async void BtnGamingMode_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            if (!await mw.ShowConfirmationDialog(
                "Modo Gaming desativa VBS, Telemetria e Advertising ID para priorizar performance.\n⚠️ Isso reduz a segurança/privacidade do sistema e exige reinicialização para aplicar VBS.\n\nContinuar?"))
                return;

            string taskId = Guid.NewGuid().ToString();
            BackgroundTaskTracker.Instance.RegisterTask(taskId, "Modo Gaming", "Security");
            _isLoading = true;
            try
            {
            var vbsResult = await Task.Run(() =>
            {
                // Desativa VBS para ganho de FPS
                var vbs = SystemTweaks.SetVbsEnabled(false);
                // Desativa telemetria
                bool telemetry = SetRegistryDwordVerified(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                // Desativa ID de publicidade
                bool advertising = SetRegistryDwordVerified(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
                return (Vbs: vbs, Telemetry: telemetry, Advertising: advertising);
            });

            bool gamingSuccess = vbsResult.Vbs.Success && vbsResult.Telemetry && vbsResult.Advertising;
            BackgroundTaskTracker.Instance.CompleteTask(taskId, gamingSuccess,
                $"VBS: {vbsResult.Vbs.Message}; Telemetria={vbsResult.Telemetry}; Advertising ID={vbsResult.Advertising}");
            if (gamingSuccess)
                mw.ShowSuccess("🎮 Modo Gaming Aplicado", "VBS, Telemetria e Advertising ID confirmados. Reinicie para aplicar VBS.");
            else
                mw.ShowError("Modo Gaming parcial", $"VBS: {vbsResult.Vbs.Message}; Telemetria={vbsResult.Telemetry}; Advertising ID={vbsResult.Advertising}");
            await LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnGamingMode_Click", ex.Message);
            }
            finally
            {
                _isLoading = false;
            }
        }

        private async void BtnRestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            if (!await mw.ShowConfirmationDialog(
                "Esta ação ajusta as políticas do Defender (incluindo proteção em tempo real), Firewall, telemetria, RDP, Advertising ID e UAC para os valores definidos pelo Kit. Não altera VBS, SmartScreen, RemoteRegistry, localização ou histórico de segurança. Continuar?"))
                return;

            string taskId = Guid.NewGuid().ToString();
            BackgroundTaskTracker.Instance.RegisterTask(taskId, "Restaurar Padrões", "Security");
            _isLoading = true;
            try
            {
            var restoreResult = await Task.Run(() =>
            {
                var defender = SystemTweaks.EnableMSDefender();
                var firewall = SystemUtils.RunExternalProcessWithCode("netsh", "advfirewall set allprofiles state on", hidden: true);
                bool telemetry = SetRegistryDwordVerified(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 3);
                bool rdp = SetRegistryDwordVerified(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1);
                bool advertising = SetRegistryDwordVerified(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 1);
                bool uac = SetUACLevel(1);
                return (Defender: defender, Firewall: firewall.ExitCode == 0, Telemetry: telemetry,
                    Rdp: rdp, Advertising: advertising, Uac: uac);
            });

            bool restoreSuccess = restoreResult.Defender.Success && restoreResult.Firewall && restoreResult.Telemetry &&
                restoreResult.Rdp && restoreResult.Advertising && restoreResult.Uac;
            BackgroundTaskTracker.Instance.CompleteTask(taskId, restoreSuccess,
                $"Defender: {restoreResult.Defender.Message}; Firewall={restoreResult.Firewall}; Telemetria={restoreResult.Telemetry}; " +
                $"RDP={restoreResult.Rdp}; Advertising ID={restoreResult.Advertising}; UAC={restoreResult.Uac}");
            if (restoreSuccess)
                mw.ShowSuccess("↩️ Padrões Restaurados", "Defender, Firewall, telemetria, RDP, Advertising ID e UAC ajustados. VBS e SmartScreen foram preservados. O Defender pode permanecer passivo com antivírus de terceiros.");
            else
                mw.ShowError("Restauração parcial", $"Defender: {restoreResult.Defender.Message}; Firewall={restoreResult.Firewall}; Telemetria={restoreResult.Telemetry}; " +
                    $"RDP={restoreResult.Rdp}; Advertising ID={restoreResult.Advertising}; UAC={restoreResult.Uac}");
            await LoadStateAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRestoreDefaults_Click", ex.Message);
            }
            finally
            {
                _isLoading = false;
            }
        }

        // ─── Leitura de Estado ───────────────────────────────────────────────────

        private static bool IsTelemetryDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 3);
                return val != null && Convert.ToInt32(val) == 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsActivityHistoryDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 1);
                return val != null && Convert.ToInt32(val) == 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsAdIdDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 1);
                return val != null && Convert.ToInt32(val) == 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsLocationDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 0);
                return val != null && Convert.ToInt32(val) == 1;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsRemoteRegistryDisabled()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\RemoteRegistry");
                var start = key?.GetValue("Start");
                return start != null && Convert.ToInt32(start) == 4; // 4 = Disabled
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsRdpDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1);
                return val != null && Convert.ToInt32(val) == 1;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return true; }
        }

        private static bool IsFirewallEnabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile", "EnableFirewall", 1);
                return val == null || Convert.ToInt32(val) == 1;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return true; }
        }

        private static bool IsRealtimeProtectionDisabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection", "DisableRealtimeMonitoring", 0);
                return val != null && Convert.ToInt32(val) == 1;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool IsSmartScreenEnabled()
        {
            try
            {
                var val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1);
                bool systemEnabled = val == null || Convert.ToInt32(val) == 1;
                if (!systemEnabled) return false;
                var explorerVal = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\Explorer", "SmartScreenEnabled", null);
                if (explorerVal is string s && s.Equals("Off", StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return true; }
        }

        private static int GetUACLevel()
        {
            try
            {
                var consent = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5);
                int level = consent != null ? Convert.ToInt32(consent) : 5;
                return level switch
                {
                    5 => 2,  // Sempre notificar
                    3 => 1,  // Notificar mudanças de apps
                    2 => 0,  // Notificar sem escurecer
                    0 => -1, // Nunca notificar
                    _ => 1
                };
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return 1; }
        }

        private static bool SetUACLevel(int level)
        {
            try
            {
                int consentValue = level switch
                {
                    2 => 5,   // Sempre notificar
                    1 => 3,   // Notificar mudanças de apps
                    0 => 2,   // Notificar sem escurecer
                    -1 => 0,  // Nunca notificar
                    _ => 3
                };
                Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
                    "ConsentPromptBehaviorAdmin", consentValue, RegistryValueKind.DWord);
                return Convert.ToInt32(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", -1)) == consentValue;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static bool SetRegistryDwordVerified(string path, string name, int value)
        {
            try
            {
                Registry.SetValue(path, name, value, RegistryValueKind.DWord);
                return Convert.ToInt32(Registry.GetValue(path, name, -1)) == value;
            }
            catch (Exception ex) { Logger.LogWarning("Security", $"Falha ao confirmar {name}: {ex.Message}"); return false; }
        }

        private static bool DisableRemoteRegistryService()
        {
            try
            {
                var config = SystemUtils.RunExternalProcessWithCode("sc", "config RemoteRegistry start= disabled", hidden: true);
                if (config.ExitCode != 0) return false;
                using var service = new System.ServiceProcess.ServiceController("RemoteRegistry");
                if (service.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                {
                    service.Stop();
                    service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                return service.Status == System.ServiceProcess.ServiceControllerStatus.Stopped;
            }
            catch (Exception ex) { Logger.LogWarning("Security", $"RemoteRegistry: {ex.Message}"); return false; }
        }

        private static string GetUACLevelName(int level) => level switch
        {
            2 => "Sempre Notificar (Máximo)",
            1 => "Notificar Mudanças de Apps",
            0 => "Notificar Sem Escurecer",
            -1 => "Nunca Notificar (Desativado)",
            _ => "Desconhecido"
        };

        private void SetUACComboSelection(int level)
        {
            foreach (ComboBoxItem item in CmbUACLevel.Items)
            {
                if (item.Tag?.ToString() == level.ToString())
                {
                    CmbUACLevel.SelectedItem = item;
                    return;
                }
            }
            CmbUACLevel.SelectedIndex = 1; // Padrão
        }

        private static int CalculateSecurityScore(
            bool defenderOn, bool realtimeOn, bool vbsOn, bool smartScreenOn,
            bool firewallOn, bool remoteRegDisabled, bool rdpDisabled,
            bool telemetryDisabled, bool adIdDisabled, bool uacEnabled)
        {
            int score = 0;
            if (defenderOn) score += 20;
            if (realtimeOn) score += 15;
            if (firewallOn) score += 15;
            if (vbsOn) score += 10;
            if (smartScreenOn) score += 10;
            if (remoteRegDisabled) score += 8;
            if (rdpDisabled) score += 7;
            if (telemetryDisabled) score += 5;
            if (adIdDisabled) score += 5;
            if (uacEnabled) score += 5;
            return Math.Min(score, 100);
        }

        private static string GetScoreLabel(int score) => score switch
        {
            >= 90 => "Excelente 🛡️",
            >= 70 => "Bom ✅",
            >= 50 => "Moderado ⚠️",
            _ => "Vulnerável ❌"
        };

        private void ShowNotification(string title, string message)
        {
            if (Application.Current.MainWindow is MainWindow mw)
            {
                if (!string.IsNullOrEmpty(message))
                    mw.ShowInfo(title, message);
                else
                    mw.ShowSuccess(title, "Configuração aplicada.");
            }
        }
    }
}
