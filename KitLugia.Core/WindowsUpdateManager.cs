using System;
using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Linq;

namespace KitLugia.Core
{
    public class WindowsUpdateStatus
    {
        public int CurrentBuild { get; set; }
        public string? CurrentVersion { get; set; }
        public string? DisplayVersion { get; set; }
        public string? UBR { get; set; }
        public bool IsWUServiceRunning { get; set; }
        public bool IsUSOServiceRunning { get; set; }
        public bool IsFlightingServiceRunning { get; set; }
        public DateTime? LastCheckTime { get; set; }
        public bool IsPaused { get; set; }
        public int PauseDaysRemaining { get; set; }
        public string? TargetReleaseVersion { get; set; }
        public string? TargetReleaseVersionInfo { get; set; }
        public string? DeferralBranch { get; set; }
        public int DeferralDays { get; set; }
        public bool IsElevated { get; set; }
        public bool IsInsiderEnrolled { get; set; }
        public string? InsiderChannel { get; set; }
        public bool FlightSigningEnabled { get; set; }
    }

    public static class WindowsUpdateManager
    {
        private const string PauseSnapshotPath = @"Software\KitLugia\WindowsUpdatePauseSnapshot";
        private static readonly string[] PauseUxNames = { "IsPaused", "PauseMax", "PauseEnd", "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime", "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime" };
        private static readonly string[] PausePolicyNames = { "PauseFeatureUpdates", "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime", "PauseQualityUpdates", "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime" };
        public static WindowsUpdateStatus GetStatus()
        {
            var status = new WindowsUpdateStatus();
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (nt != null)
            {
                if (nt.GetValue("CurrentBuildNumber") is string b && int.TryParse(b, out var bld))
                    status.CurrentBuild = bld;
                status.CurrentVersion = nt.GetValue("CurrentVersion") as string;
                status.DisplayVersion = nt.GetValue("DisplayVersion") as string;
                status.UBR = nt.GetValue("UBR")?.ToString();
            }

            using var wu = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings");
            if (wu != null)
            {
                if (wu.GetValue("IsPaused") is int paused)
                    status.IsPaused = paused == 1;
                if (wu.GetValue("PauseMax") is int pauseMax && wu.GetValue("PauseEnd") is string pauseEndStr)
                {
                    if (DateTime.TryParse(pauseEndStr, out var pauseEnd))
                    {
                        var remaining = (pauseEnd - DateTime.UtcNow).Days;
                        status.PauseDaysRemaining = Math.Max(0, remaining);
                    }
                }
                // ANTIGO: DateTime.TryParse(lastChecked, out _) descartava o valor —
                // o campo LastCheckTime nunca era preenchido (bug silencioso no card).
                if (wu.GetValue("LastChecked") is string lastChecked &&
                    DateTime.TryParse(lastChecked, out var parsedLastCheck))
                {
                    status.LastCheckTime = parsedLastCheck;
                }
            }

            using var policies = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            if (policies != null)
            {
                status.TargetReleaseVersion = policies.GetValue("TargetReleaseVersion")?.ToString();
                status.TargetReleaseVersionInfo = policies.GetValue("TargetReleaseVersionInfo") as string;
                status.DeferralBranch = policies.GetValue("BranchReadinessLevel")?.ToString();
                if (policies.GetValue("DeferQualityUpdatesPeriodInDays") is int dq)
                    status.DeferralDays = dq;
            }

            using var shApplicability = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\Applicability");
            if (shApplicability != null)
            {
                status.IsInsiderEnrolled = shApplicability.GetValue("IsBuildFlightingEnabled") is int en && en == 1;
                status.InsiderChannel = shApplicability.GetValue("BranchName") as string;
            }

            try
            {
                // ANTIGO: ReadToEnd() antes de WaitForExit sem timeout — se o bcdedit
                // pendurasse, GetStatus nunca retornava. ProcessRunner.Run tem timeout
                // e lê output/error com encoding OEM (padrão do restante do Core).
                var bcd = ProcessRunner.Run("bcdedit", "/enum {current}", 10000);
                status.FlightSigningEnabled = System.Text.RegularExpressions.Regex.IsMatch(bcd.Output,
                    @"^flightsigning\s+Yes$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            try { using var wuauserv = new ServiceController("wuauserv"); status.IsWUServiceRunning = wuauserv.Status == ServiceControllerStatus.Running; }
            catch { }
            try { using var usosvc = new ServiceController("usosvc"); status.IsUSOServiceRunning = usosvc.Status == ServiceControllerStatus.Running; }
            catch { }
            try { using var wisvc = new ServiceController("wisvc"); status.IsFlightingServiceRunning = wisvc.Status == ServiceControllerStatus.Running; }
            catch { }

            return status;
        }

        public static (bool Success, string Message) PauseUpdates(int days)
        {
            EnsureElevated();
            if (days is < 1 or > 35) return (false, "O período de pausa deve ficar entre 1 e 35 dias.");
            return WithUpdateServicesStopped(() =>
            {
                try
                {
                    DateTime now = DateTime.UtcNow;
                    string start = now.ToString("yyyy-MM-ddTHH:mm:ssZ");
                    string end = now.AddDays(days).ToString("yyyy-MM-ddTHH:mm:ssZ");
                    using var ux = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings");
                    using var policies = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
                    if (ux == null || policies == null) return (false, "Não foi possível abrir as chaves de pausa do Windows Update.");
                    var uxApplied = new Dictionary<string, (object Value, RegistryValueKind Kind)>
                    {
                        ["IsPaused"] = (1, RegistryValueKind.DWord), ["PauseMax"] = (days, RegistryValueKind.DWord),
                        ["PauseEnd"] = (end, RegistryValueKind.String), ["PauseFeatureUpdatesStartTime"] = (start, RegistryValueKind.String),
                        ["PauseFeatureUpdatesEndTime"] = (end, RegistryValueKind.String), ["PauseQualityUpdatesStartTime"] = (start, RegistryValueKind.String),
                        ["PauseQualityUpdatesEndTime"] = (end, RegistryValueKind.String)
                    };
                    var policyApplied = new Dictionary<string, (object Value, RegistryValueKind Kind)>
                    {
                        ["PauseFeatureUpdates"] = (1, RegistryValueKind.DWord), ["PauseFeatureUpdatesStartTime"] = (start, RegistryValueKind.String),
                        ["PauseFeatureUpdatesEndTime"] = (end, RegistryValueKind.String), ["PauseQualityUpdates"] = (1, RegistryValueKind.DWord),
                        ["PauseQualityUpdatesStartTime"] = (start, RegistryValueKind.String), ["PauseQualityUpdatesEndTime"] = (end, RegistryValueKind.String)
                    };
                    if (!SavePauseSnapshot(ux, policies, uxApplied, policyApplied))
                        return (false, "Não foi possível salvar o estado anterior das preferências de pausa. Nenhuma preferência foi alterada.");
                    foreach (var pair in uxApplied) ux.SetValue(pair.Key, pair.Value.Value, pair.Value.Kind);
                    foreach (var pair in policyApplied) policies.SetValue(pair.Key, pair.Value.Value, pair.Value.Kind);
                    bool verified = uxApplied.All(pair => RegistryValueKindMatches(ux, pair.Key, pair.Value.Kind) &&
                            RegistryValueMatches(ux.GetValue(pair.Key), pair.Value.Value, pair.Value.Kind)) &&
                        policyApplied.All(pair => RegistryValueKindMatches(policies, pair.Key, pair.Value.Kind) &&
                            RegistryValueMatches(policies.GetValue(pair.Key), pair.Value.Value, pair.Value.Kind));
                    return verified ? (true, $"Updates pausados por {days} dias.") : (false, "O Registro não confirmou todas as preferências de pausa.");
                }
                catch (Exception ex) { return (false, $"Falha ao pausar updates: {ex.Message}"); }
            });
        }

        public static (bool Success, string Message) ResumeUpdates()
        {
            EnsureElevated();
            return WithUpdateServicesStopped(() =>
            {
                try
                {
                    if (TryRestorePauseSnapshot(out bool hadSnapshot, out string snapshotMessage))
                        return (true, snapshotMessage);
                    if (hadSnapshot) return (false, snapshotMessage);

                    // Compatibilidade com pausas criadas por versões antigas, que não
                    // mantinham snapshot. Remove somente os valores conhecidos do Kit.
                    using var ux = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", true);
                    using var policies = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", true);
                    foreach (string name in PauseUxNames) ux?.DeleteValue(name, throwOnMissingValue: false);
                    foreach (string name in PausePolicyNames) policies?.DeleteValue(name, throwOnMissingValue: false);
                    bool verified = (ux?.GetValue("IsPaused") == null) && (policies?.GetValue("PauseFeatureUpdates") == null) && (policies?.GetValue("PauseQualityUpdates") == null);
                    return verified ? (true, "Updates retomados (fallback de compatibilidade para pausa antiga sem snapshot).") : (false, "O Registro ainda contém flags de pausa.");
                }
                catch (Exception ex) { return (false, $"Falha ao retomar updates: {ex.Message}"); }
            });
        }

        public static void SetTargetVersion(string version, string? releaseId = null)
        {
            EnsureElevated();
            using var policies = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            policies?.SetValue("TargetReleaseVersion", 1, RegistryValueKind.DWord);
            policies?.SetValue("TargetReleaseVersionInfo", version, RegistryValueKind.String);
            if (!string.IsNullOrEmpty(releaseId))
                policies?.SetValue("ProductVersion", releaseId, RegistryValueKind.String);
            else
                policies?.DeleteValue("ProductVersion", throwOnMissingValue: false);
        }

        public static void ClearTargetVersion()
        {
            EnsureElevated();
            using var policies = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            policies?.DeleteValue("TargetReleaseVersion", throwOnMissingValue: false);
            policies?.DeleteValue("TargetReleaseVersionInfo", throwOnMissingValue: false);
            policies?.DeleteValue("ProductVersion", throwOnMissingValue: false);
        }

        public static (bool Success, string Message) RefreshScan()
        {
            EnsureElevated();
            var scan = RunProcessChecked("UsoClient", "StartScan");
            if (!scan.Success) return scan;
            var refresh = RunProcessChecked("UsoClient", "RefreshSettings");
            return refresh.Success ? (true, "Scan de updates solicitado e configurações atualizadas.") : refresh;
        }

        public static (bool Success, string Message) ScanInstallWait()
        {
            EnsureElevated();
            return RunProcessChecked("UsoClient", "ScanInstallWait");
        }

        private static (bool Success, string Message) WithUpdateServicesStopped(Func<(bool Success, string Message)> action)
        {
            var restart = new List<string>();
            var failures = new List<string>();
            string operationMessage = string.Empty;
            try
            {
                foreach (string name in new[] { "wuauserv", "usosvc" })
                {
                    try
                    {
                        using var service = new ServiceController(name);
                        if (service.Status == ServiceControllerStatus.Running)
                        {
                            restart.Add(name);
                            service.Stop();
                            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                        }
                        else if (service.Status == ServiceControllerStatus.StopPending)
                            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                    catch (Exception ex) { failures.Add($"Parada de {name}: {ex.Message}"); break; }
                }

                if (failures.Count == 0)
                {
                    var result = action();
                    if (!result.Success) failures.Add(result.Message);
                    else operationMessage = result.Message;
                }
            }
            catch (Exception ex) { failures.Add(ex.Message); }
            finally
            {
                foreach (string name in restart)
                {
                    try
                    {
                        using var service = new ServiceController(name);
                        if (service.Status != ServiceControllerStatus.Running)
                        {
                            service.Start();
                            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                        }
                    }
                    catch (Exception ex) { failures.Add($"Reinício de {name}: {ex.Message}"); }
                }
            }
            return failures.Count == 0 ? (true, string.IsNullOrWhiteSpace(operationMessage)
                    ? "Operação concluída e serviços restaurados ao estado anterior."
                    : operationMessage + " Serviços restaurados ao estado anterior.")
                : (false, string.Join(" | ", failures));
        }

        private static bool SavePauseSnapshot(RegistryKey ux, RegistryKey policies,
            IReadOnlyDictionary<string, (object Value, RegistryValueKind Kind)> uxApplied,
            IReadOnlyDictionary<string, (object Value, RegistryValueKind Kind)> policyApplied)
        {
            try
            {
                using var root = Registry.CurrentUser.CreateSubKey(PauseSnapshotPath);
                if (root == null) return false;
                if (Convert.ToInt32(root.GetValue("Complete", 0)) == 1) return true; // preserva o primeiro baseline
                using var uxGroup = root.CreateSubKey("UX");
                using var policyGroup = root.CreateSubKey("Policies");
                if (uxGroup == null || policyGroup == null) return false;
                if (!SaveRegistryKeySnapshot(ux, uxGroup, uxApplied) ||
                    !SaveRegistryKeySnapshot(policies, policyGroup, policyApplied))
                    return false;
                root.SetValue("Version", 1, RegistryValueKind.DWord);
                root.SetValue("Complete", 1, RegistryValueKind.DWord);
                return Convert.ToInt32(root.GetValue("Complete", 0)) == 1;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("WindowsUpdate", $"Falha ao salvar baseline das preferências de pausa: {ex.Message}");
                return false;
            }
        }

        private static bool SaveRegistryKeySnapshot(RegistryKey source, RegistryKey group,
            IReadOnlyDictionary<string, (object Value, RegistryValueKind Kind)> appliedValues)
        {
            using var original = group.CreateSubKey("Original");
            using var applied = group.CreateSubKey("Applied");
            if (original == null || applied == null) return false;
            foreach (var pair in appliedValues)
            {
                object? originalValue = source.GetValue(pair.Key, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                bool present = originalValue != null;
                original.SetValue("Present_" + pair.Key, present ? 1 : 0, RegistryValueKind.DWord);
                if (present)
                {
                    RegistryValueKind originalKind = source.GetValueKind(pair.Key);
                    original.SetValue("Kind_" + pair.Key, (int)originalKind, RegistryValueKind.DWord);
                    original.SetValue(pair.Key, originalValue!, originalKind);
                }
                applied.SetValue("Kind_" + pair.Key, (int)pair.Value.Kind, RegistryValueKind.DWord);
                applied.SetValue(pair.Key, pair.Value.Value, pair.Value.Kind);
            }
            return true;
        }

        private static bool TryRestorePauseSnapshot(out bool hadSnapshot, out string message)
        {
            hadSnapshot = false;
            message = string.Empty;
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(PauseSnapshotPath, writable: true);
                if (root == null) return false;
                hadSnapshot = true;
                if (Convert.ToInt32(root.GetValue("Complete", 0)) != 1)
                { message = "O backup das preferências de pausa está incompleto; os valores atuais foram preservados."; return false; }

                using var ux = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: true);
                using var policies = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", writable: true);
                using var uxGroup = root.OpenSubKey("UX");
                using var policyGroup = root.OpenSubKey("Policies");
                if (ux == null || policies == null || uxGroup == null || policyGroup == null)
                { message = "Não foi possível abrir todas as chaves necessárias para restaurar a pausa anterior."; return false; }

                string uxError = string.Empty;
                string policyError = string.Empty;
                int uxSkipped = 0;
                int policySkipped = 0;
                bool uxRestored = RestoreRegistryKeySnapshot(ux, uxGroup, PauseUxNames, out uxSkipped, out uxError);
                bool policyRestored = RestoreRegistryKeySnapshot(policies, policyGroup, PausePolicyNames, out policySkipped, out policyError);
                if (!uxRestored || !policyRestored)
                {
                    message = string.Join(" | ", new[] { uxError, policyError }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    return false;
                }

                int skipped = uxSkipped + policySkipped;
                uxGroup.Dispose();
                policyGroup.Dispose();
                root.DeleteSubKeyTree("UX", throwOnMissingSubKey: false);
                root.DeleteSubKeyTree("Policies", throwOnMissingSubKey: false);
                root.DeleteValue("Complete", throwOnMissingValue: false);
                root.DeleteValue("Version", throwOnMissingValue: false);
                message = skipped == 0
                    ? "Preferências de pausa anteriores restauradas."
                    : $"Preferências anteriores restauradas; {skipped} valor(es) alterado(s) externamente foram preservados.";
                return true;
            }
            catch (Exception ex) { message = ex.Message; return false; }
        }

        private static bool RestoreRegistryKeySnapshot(RegistryKey target, RegistryKey group,
            IReadOnlyList<string> names, out int skipped, out string error)
        {
            skipped = 0;
            error = string.Empty;
            using var original = group.OpenSubKey("Original");
            using var applied = group.OpenSubKey("Applied");
            if (original == null || applied == null) { error = "Snapshot de Registro incompleto."; return false; }
            try
            {
                foreach (string name in names)
                {
                    object? expected = applied.GetValue(name);
                    if (expected == null) { error = $"Snapshot sem valor aplicado: {name}."; return false; }
                    var expectedKind = (RegistryValueKind)Convert.ToInt32(applied.GetValue("Kind_" + name, (int)RegistryValueKind.String));
                    if (!RegistryValueKindMatches(target, name, expectedKind) ||
                        !RegistryValueMatches(target.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), expected, expectedKind))
                    { skipped++; continue; } // valor modificado pelo usuário/Windows depois da pausa

                    bool wasPresent = Convert.ToInt32(original.GetValue("Present_" + name, 0)) == 1;
                    if (wasPresent)
                    {
                        object? originalValue = original.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        var originalKind = (RegistryValueKind)Convert.ToInt32(original.GetValue("Kind_" + name, (int)RegistryValueKind.String));
                        if (originalValue == null) { error = $"Snapshot sem valor original: {name}."; return false; }
                        target.SetValue(name, originalValue, originalKind);
                        if (!RegistryValueMatches(target.GetValue(name), originalValue, originalKind))
                        { error = $"Falha ao confirmar restauração de {name}."; return false; }
                    }
                    else
                    {
                        target.DeleteValue(name, throwOnMissingValue: false);
                        if (target.GetValue(name) != null) { error = $"Falha ao remover {name}."; return false; }
                    }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private static bool RegistryValueMatches(object? actual, object? expected, RegistryValueKind kind)
        {
            if (actual == null || expected == null) return actual == expected;
            try
            {
                return kind switch
                {
                    RegistryValueKind.DWord or RegistryValueKind.QWord => Convert.ToInt64(actual) == Convert.ToInt64(expected),
                    RegistryValueKind.Binary => actual is byte[] a && expected is byte[] e && a.SequenceEqual(e),
                    RegistryValueKind.MultiString => actual is string[] a && expected is string[] e && a.SequenceEqual(e, StringComparer.Ordinal),
                    RegistryValueKind.String or RegistryValueKind.ExpandString => string.Equals(Convert.ToString(actual), Convert.ToString(expected), StringComparison.Ordinal),
                    _ => Equals(actual, expected)
                };
            }
            catch { return false; }
        }

        private static bool RegistryValueKindMatches(RegistryKey key, string name, RegistryValueKind expectedKind)
        {
            try { return key.GetValueKind(name) == expectedKind; }
            catch { return false; }
        }

        private static (bool Success, string Message) RunProcessChecked(string file, string args)
        {
            var (exitCode, output, error) = ProcessRunner.Run(file, args, 30000);
            if (exitCode != 0)
                return (false, $"{file} {args} falhou (código {exitCode}): {error} {output}".Trim());
            return (true, string.IsNullOrWhiteSpace(output) ? $"{file} concluído." : output.Trim());
        }

        private static void EnsureElevated()
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Esta operacao requer privilegios de administrador.");
        }

        private static void RunProcess(string file, string args)
        {
            var result = RunProcessChecked(file, args);
            if (!result.Success) Logger.LogWarning("WindowsUpdate", result.Message);
        }

        public static async System.Threading.Tasks.Task RunProcessAsync(string file, string args, int timeoutMs = 30000)
        {
            await System.Threading.Tasks.Task.Run(() => ProcessRunner.Run(file, args, timeoutMs));
        }
    }
}
