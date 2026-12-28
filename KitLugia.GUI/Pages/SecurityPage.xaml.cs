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
            bool loadSucceeded = false;
            TxtSecurityScore.Text = "Calculando...";

            try
            {
                // Todas as leituras de registro/servico/Defender rodam no worker;
                // o await retorna ao Dispatcher para atualizar a UI sem Invoke bloqueante.
                var state = await Task.Run(() => (
                    DefenderDisabled: SystemTweaks.IsMSDefenderDisabled(),
                    VbsEnabled: SystemTweaks.IsVbsEnabled(),
                    TelemetryDisabled: IsTelemetryDisabled(),
                    ActivityHistoryDisabled: IsActivityHistoryDisabled(),
                    AdIdDisabled: IsAdIdDisabled(),
                    LocationDisabled: IsLocationDisabled(),
                    RemoteRegistryDisabled: IsRemoteRegistryDisabled(),
                    RdpDisabled: IsRdpDisabled(),
                    FirewallEnabled: IsFirewallEnabled(),
                    RealtimeDisabled: IsRealtimeProtectionDisabled(),
                    SmartScreenEnabled: IsSmartScreenEnabled(),
                    UacLevel: GetUACLevel()));

                bool defenderDisabled = state.DefenderDisabled;
                bool vbsEnabled = state.VbsEnabled;
                bool telemetryDisabled = state.TelemetryDisabled;
                bool activityHistoryDisabled = state.ActivityHistoryDisabled;
                bool adIdDisabled = state.AdIdDisabled;
                bool locationDisabled = state.LocationDisabled;
                bool remoteRegistryDisabled = state.RemoteRegistryDisabled;
                bool rdpDisabled = state.RdpDisabled;
                bool firewallEnabled = state.FirewallEnabled;
                bool realtimeDisabled = state.RealtimeDisabled;
                bool smartScreenEnabled = state.SmartScreenEnabled;
                int uacLevel = state.UacLevel;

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

                loadSucceeded = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("SecurityPage.LoadStateAsync", ex.Message);
                if (IsLoaded) TxtSecurityScore.Text = "Erro ao ler o estado";
            }
            finally
            {
                // Libera os toggles so quando a leitura terminou com sucesso;
                // BtnRefresh_Click dispara uma nova leitura para recuperar.
                _isLoading = !loadSucceeded;
            }
        }

        // Aplica em background, rele o estado real e so anuncia sucesso quando o Windows
        // confirma; sincroniza o CheckBox inclusive quando a aplicacao falha.
        private async Task ApplyVerifiedToggleAsync(
            string title,
            CheckBox checkBox,
            bool requested,
            Func<(bool Success, string Message)> apply,
            Func<bool> verify,
            string successTitle,
            string? successMessage,
            bool refreshState = false)
        {
            if (_isLoading)
            {
                checkBox.IsChecked = !requested;
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("SEGURANÇA", "A página ainda está carregando os estados reais. Aguarde e tente novamente; o controle não foi alterado.");
                return;
            }
            checkBox.IsEnabled = false;
            try
            {
                var result = await Task.Run(apply);
                bool actual = await Task.Run(verify);
                checkBox.IsChecked = actual;
                if (!result.Success || actual != requested)
                {
                    string msg = string.IsNullOrWhiteSpace(result.Message)
                        ? "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real."
                        : result.Message + " O estado real foi relido e o controle foi sincronizado.";
                    if (Application.Current.MainWindow is MainWindow errorWindow)
                        errorWindow.ShowError(title, msg);
                    else
                        ShowNotification($"❌ {title}", msg);
                    return;
                }

                ShowNotification(successTitle, successMessage ?? result.Message);
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em {title}: {ex.Message}");
                bool actual = !requested;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx) { Logger.LogWarning("Security", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                checkBox.IsChecked = actual;
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError($"❌ {title}", ex.Message);
                else
                    ShowNotification($"❌ {title}", ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
                if (refreshState) await LoadStateAsync();
            }
        }

        // ─── Toggle Handlers ────────────────────────────────────────────────────

        private async void ChkDefender_Click(object sender, RoutedEventArgs e)
        {
            bool enable = ChkDefender.IsChecked == true;
            await ApplyVerifiedToggleAsync("Defender", ChkDefender, enable,
                () =>
                {
                    if (enable) return SystemTweaks.EnableMSDefender();
                    SystemTweaks.DisableMSDefender();
                    return (true, "Defender desativado por política.");
                },
                () => !SystemTweaks.IsMSDefenderDisabled(),
                enable ? "✅ Políticas do Defender" : "⚠️ Defender Desativado",
                enable ? null : "Windows Defender foi desativado. Seu PC está vulnerável.",
                refreshState: true);
        }

        private async void ChkRealtimeProtection_Click(object sender, RoutedEventArgs e)
        {
            bool enable = ChkRealtimeProtection.IsChecked == true;
            await ApplyVerifiedToggleAsync("Proteção em Tempo Real", ChkRealtimeProtection, enable,
                () =>
                {
                    string keyPath = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection";
                    Registry.SetValue(keyPath, "DisableRealtimeMonitoring", enable ? 0 : 1, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => !IsRealtimeProtectionDisabled(),
                enable ? "✅ Proteção em Tempo Real Ativada" : "⚠️ Proteção em Tempo Real Desativada",
                "");
        }

        private async void ChkVBS_Click(object sender, RoutedEventArgs e)
        {
            bool enable = ChkVBS.IsChecked == true;
            await ApplyVerifiedToggleAsync("VBS", ChkVBS, enable,
                () => SystemTweaks.SetVbsEnabled(enable),
                () => SystemTweaks.IsVbsEnabled(),
                "🔄 VBS Alterado", null);
        }

        private async void ChkSmartScreen_Click(object sender, RoutedEventArgs e)
        {
            bool enable = ChkSmartScreen.IsChecked == true;
            await ApplyVerifiedToggleAsync("SmartScreen", ChkSmartScreen, enable,
                () =>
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
                    return (true, "");
                },
                () => IsSmartScreenEnabled(),
                enable ? "✅ SmartScreen Ativado" : "⚠️ SmartScreen Desativado",
                "");
        }

        private async void ChkFirewall_Click(object sender, RoutedEventArgs e)
        {
            bool enable = ChkFirewall.IsChecked == true;
            await ApplyVerifiedToggleAsync("Firewall", ChkFirewall, enable,
                () =>
                {
                    string action = enable ? "on" : "off";
                    var proc = SystemUtils.RunExternalProcessWithCode("netsh", $"advfirewall set allprofiles state {action}", hidden: true);
                    return (proc.ExitCode == 0, proc.ExitCode == 0 ? "" : "O comando netsh falhou ao alterar o Firewall.");
                },
                () => IsFirewallEnabled(),
                enable ? "✅ Firewall Ativado" : "⚠️ Firewall Desativado",
                "",
                refreshState: true);
        }

        private async void ChkRemoteRegistry_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkRemoteRegistry.IsChecked == true; // checked = desativado (mais seguro)
            await ApplyVerifiedToggleAsync("Registro Remoto", ChkRemoteRegistry, disable,
                () =>
                {
                    string action = disable ? "disabled" : "auto";
                    var config = SystemUtils.RunExternalProcessWithCode("sc", $"config RemoteRegistry start= {action}", hidden: true);
                    if (disable && config.ExitCode == 0)
                        SystemUtils.RunExternalProcess("sc", "stop RemoteRegistry", hidden: true);
                    return (config.ExitCode == 0, config.ExitCode == 0 ? "" : "Não foi possível alterar a inicialização do serviço RemoteRegistry.");
                },
                () => IsRemoteRegistryDisabled(),
                disable ? "✅ Registro Remoto Desativado" : "⚠️ Registro Remoto Ativado",
                "");
        }

        private async void ChkRDP_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkRDP.IsChecked == true; // checked = desativado (mais seguro)
            await ApplyVerifiedToggleAsync("RDP", ChkRDP, disable,
                () =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server",
                        "fDenyTSConnections", disable ? 1 : 0, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => IsRdpDisabled(),
                disable ? "✅ RDP Desativado" : "⚠️ RDP Ativado",
                "");
        }

        private async void ChkTelemetry_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkTelemetry.IsChecked == true;
            await ApplyVerifiedToggleAsync("Telemetria", ChkTelemetry, disable,
                () =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DataCollection",
                        "AllowTelemetry", disable ? 0 : 3, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection",
                        "AllowTelemetry", disable ? 0 : 3, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => IsTelemetryDisabled(),
                disable ? "✅ Telemetria Desativada" : "ℹ️ Telemetria Ativada",
                "");
        }

        private async void ChkActivityHistory_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkActivityHistory.IsChecked == true;
            await ApplyVerifiedToggleAsync("Histórico de Atividades", ChkActivityHistory, disable,
                () =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "PublishUserActivities", disable ? 0 : 1, RegistryValueKind.DWord);
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                        "UploadUserActivities", disable ? 0 : 1, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => IsActivityHistoryDisabled(),
                disable ? "✅ Histórico de Atividades Desativado" : "ℹ️ Histórico de Atividades Ativado",
                "");
        }

        private async void ChkAdID_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkAdID.IsChecked == true;
            await ApplyVerifiedToggleAsync("ID de Publicidade", ChkAdID, disable,
                () =>
                {
                    Registry.SetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
                        "Enabled", disable ? 0 : 1, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => IsAdIdDisabled(),
                disable ? "✅ ID de Publicidade Desativado" : "ℹ️ ID de Publicidade Ativado",
                "");
        }

        private async void ChkLocation_Click(object sender, RoutedEventArgs e)
        {
            bool disable = ChkLocation.IsChecked == true;
            await ApplyVerifiedToggleAsync("Localização", ChkLocation, disable,
                () =>
                {
                    Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors",
                        "DisableLocation", disable ? 1 : 0, RegistryValueKind.DWord);
                    return (true, "");
                },
                () => IsLocationDisabled(),
                disable ? "✅ Localização Desativada" : "ℹ️ Localização Ativada",
                "");
        }

        private async void CmbUACLevel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (CmbUACLevel.SelectedItem is not ComboBoxItem item) return;
            if (!int.TryParse(item.Tag?.ToString(), out int level)) return;

            CmbUACLevel.IsEnabled = false;
            try
            {
                bool uacApplied = await Task.Run(() => SetUACLevel(level));
                if (uacApplied)
                    ShowNotification("🔑 UAC Atualizado", $"Nível: {item.Content}. Reinicie para aplicar.");
                else
                {
                    int actualLevel = await Task.Run(GetUACLevel);
                    SetUACComboSelection(actualLevel);
                    ShowNotification("❌ UAC", "Não foi possível confirmar a alteração no Registro.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[SECURITY] Erro em CmbUACLevel_SelectionChanged: {ex.Message}");
                try { SetUACComboSelection(await Task.Run(GetUACLevel)); } catch { }
                ShowNotification("❌ UAC", ex.Message);
            }
            finally { CmbUACLevel.IsEnabled = true; }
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
