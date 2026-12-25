using System;
using System.Collections.Generic;
using System.Threading;
using KitLugia.Core;
using KitLugia.GUI.Pages;
using Microsoft.Win32;

namespace KitLugia.GUI.Services
{
    /// <summary>
    /// Definition of a single tweak that can be maintained across reboots.
    /// </summary>
    public sealed class TweakDef
    {
        /// <summary>Returns true if the tweak is currently applied (active).</summary>
        public Func<bool> IsApplied { get; init; } = () => false;

        /// <summary>Re-applies the tweak. Idempotent — safe to call even if already applied.</summary>
        public Action Apply { get; init; } = () => { };

        /// <summary>Human-readable description for logging.</summary>
        public string Description { get; init; } = "";
    }

    /// <summary>
    /// Central registry of all TweaksPage tweaks. To add a new tweak to the
    /// "maintain after reboot" system, simply add an entry to <see cref="Tweaks"/>.
    /// No changes needed in AutoFixTweaks or the persistence helpers.
    /// </summary>
    public static class TweakRegistry
    {
        private const string RegistryPath = @"Software\KitLugia\Tweaks";

        public static readonly Dictionary<string, TweakDef> Tweaks = new(StringComparer.OrdinalIgnoreCase)
        {
            // === Performance ===
            ["GameMode"] = new() { IsApplied = SystemTweaks.IsGamingOptimized, Apply = SystemTweaks.ApplyGamingOptimizations, Description = "Modo Jogo" },
            ["MPO"] = new() { IsApplied = SystemTweaks.IsMpoDisabled, Apply = () => SystemTweaks.ToggleMpo(), Description = "MPO (Multi-Plane Overlay)" },
            ["VBS"] = new() { IsApplied = () => !SystemTweaks.IsVbsEnabled(), Apply = () => { if (SystemTweaks.IsVbsEnabled()) SystemTweaks.ToggleVbs(); }, Description = "VBS (Virtualization-Based Security)" },
            ["Bing"] = new() { IsApplied = SystemTweaks.IsBingDisabled, Apply = SystemTweaks.ApplyBingTweak, Description = "Bing Search" },
            ["MemoryUsage"] = new() { IsApplied = SystemTweaks.IsMemoryUsageEnabled, Apply = () => SystemTweaks.ToggleMemoryUsage(), Description = "Memory Usage Display" },
            ["TimerResolution"] = new() { IsApplied = SystemTweaks.IsTimerResolutionOptimized, Apply = () => SystemTweaks.ToggleTimerResolution(), Description = "Timer Resolution" },
            ["FastShutdown"] = new() { IsApplied = SystemTweaks.IsFastShutdownEnabled, Apply = SystemTweaks.ToggleFastShutdown, Description = "Fast Shutdown / Turbo Boot" },

            // === Latency Slides ===
            ["SlideInput"] = new() { IsApplied = SystemTweaks.IsInputLatencyOptimized, Apply = () => SystemTweaks.OptimizeInputLatency(), Description = "Input Latency (máximo)" },
            ["SlideUsb"] = new() { IsApplied = SystemTweaks.IsUsbPowerSavingDisabled, Apply = () => SystemTweaks.DisableUsbPowerSaving(), Description = "USB Power Saving" },
            ["SlideGaming"] = new() { IsApplied = SystemTweaks.IsGamingLatencyOptimized, Apply = () => SystemTweaks.OptimizeGamingLatency(), Description = "Gaming Latency (extremo)" },
            ["PciePower"] = new() { IsApplied = SystemTweaks.IsPcieLinkStatePowerManagementDisabled, Apply = () => SystemTweaks.DisablePcieLinkStatePowerManagement(), Description = "PCIe Link State Power" },
            ["Timeout"] = new() { IsApplied = SystemTweaks.IsHardDiskDisplayTimeoutDisabled, Apply = () => SystemTweaks.DisableHardDiskDisplayTimeout(), Description = "Disk/Display Timeout" },

            // === Telemetry & Background ===
            ["BackgroundApps"] = new() { IsApplied = SystemTweaks.IsBackgroundAppsDisabled, Apply = SystemTweaks.DisableBackgroundApps, Description = "Background Apps" },
            ["NDU"] = new() { IsApplied = SystemTweaks.IsNDUDisabled, Apply = SystemTweaks.DisableNDU, Description = "NDU (Network Data Usage)" },
            ["ServiceStartup"] = new() { IsApplied = SystemTweaks.IsServiceStartupOptimized, Apply = SystemTweaks.OptimizeServiceStartup, Description = "Service Startup (Manual)" },
            ["NoAutoReboot"] = new() { IsApplied = SystemTweaks.IsNoAutoRebootEnabled, Apply = SystemTweaks.EnableNoAutoReboot, Description = "No Auto Reboot" },
            ["DiagnosticServices"] = new() { IsApplied = SystemTweaks.IsDiagnosticServicesDisabled, Apply = () => SystemTweaks.DisableDiagnosticServices(), Description = "Diagnostic Services" },
            ["PowerThrottling"] = new() { IsApplied = SystemTweaks.IsPowerThrottlingDisabled, Apply = () => SystemTweaks.DisablePowerThrottling(), Description = "Power Throttling" },
            ["GdiScaling"] = new() { IsApplied = SystemTweaks.IsGdiScalingDisabled, Apply = () => SystemTweaks.DisableGdiScaling(), Description = "GDI Scaling" },

            // === Telemetry Services (also maintained by AutoFixCommunityProcesses, but IsApplied check prevents duplicate work) ===
            ["DiagTrack"] = new() { IsApplied = () => SystemTweaks.IsServiceDisabled("DiagTrack"), Apply = () => SystemTweaks.SetServiceStartup("DiagTrack", true), Description = "Service: DiagTrack" },
            ["Dmwappush"] = new() { IsApplied = () => SystemTweaks.IsServiceDisabled("dmwappushservice"), Apply = () => SystemTweaks.SetServiceStartup("dmwappushservice", true), Description = "Service: dmwappushservice" },
            ["WerSvc"] = new() { IsApplied = () => SystemTweaks.IsServiceDisabled("WerSvc"), Apply = () => SystemTweaks.SetServiceStartup("WerSvc", true), Description = "Service: WerSvc" },
            ["PcaSvc"] = new() { IsApplied = () => SystemTweaks.IsServiceDisabled("PcaSvc"), Apply = () => SystemTweaks.SetServiceStartup("PcaSvc", true), Description = "Service: PcaSvc" },
            ["TelemetryTasks"] = new() { IsApplied = SystemTweaks.AreTelemetryTasksDisabled, Apply = () => SystemTweaks.ApplyTelemetryScheduledTasks(true), Description = "Telemetry Scheduled Tasks" },

            // === SmartScreen ===
            ["SmartScreenSystem"] = new() { IsApplied = TweaksPage.IsSmartScreenSystemDisabled, Apply = ApplySmartScreenSystem, Description = "SmartScreen (System)" },
            ["SmartScreenExplorer"] = new() { IsApplied = TweaksPage.IsSmartScreenExplorerDisabled, Apply = ApplySmartScreenExplorer, Description = "SmartScreen (Explorer)" },

            // === Hardware & Rede ===
            ["L2Cache"] = new() { IsApplied = SystemTweaks.IsSecondLevelDataCacheSet, Apply = SystemTweaks.ApplyAutoCacheTweak, Description = "L2 CPU Cache" },
            ["L3Cache"] = new() { IsApplied = SystemTweaks.IsThirdLevelCacheSet, Apply = SystemTweaks.ApplyThirdLevelCacheTweak, Description = "L3 CPU Cache" },
            ["RmCacheLoc"] = new() { IsApplied = SystemTweaks.IsRmCacheLocSet, Apply = () => SystemTweaks.ToggleRmCacheLocTweak(), Description = "RmCacheLoc (NVIDIA)" },
            ["Nagle"] = new() { IsApplied = SystemTweaks.IsNagleAlgorithmDisabled, Apply = () => SystemTweaks.DisableNagleAlgorithm(), Description = "Nagle Algorithm" },
            ["CoreParking"] = new() { IsApplied = SystemTweaks.IsCoreParkingDisabled, Apply = () => SystemTweaks.DisableCoreParking(), Description = "Core Parking mínimo AC (100%)" },

            // === GPU ===
            ["FrameQueue"] = new() { IsApplied = SystemTweaks.IsFrameQueueModeSet, Apply = () => _ = SystemTweaks.ApplyLowLatencyFrameQueue(), Description = "Frame Queue (Low Latency)" },
            ["Preemption"] = new() { IsApplied = SystemTweaks.IsPreemptionEnabled, Apply = () => _ = SystemTweaks.EnableGpuPreemption(), Description = "GPU Preemption" },
            ["GpuIdle"] = new() { IsApplied = SystemTweaks.IsGpuIdleDisabled, Apply = () => _ = SystemTweaks.DisableGpuIdleSchedule(), Description = "GPU Idle" },
            ["PowerLatency"] = new() { IsApplied = SystemTweaks.IsGpuPowerLatencySet, Apply = () => _ = SystemTweaks.SetGpuPowerLatency(), Description = "GPU Power Latency" },
            ["Hags"] = new() { IsApplied = SystemTweaks.IsHagsEnabled, Apply = () => { _ = SystemTweaks.EnableHags(); }, Description = "HAGS (Hardware Accelerated GPU Scheduling)" },
            ["Tdr"] = new() { IsApplied = SystemTweaks.IsTdrDelayIncreased, Apply = SystemTweaks.IncreaseTdrDelay, Description = "TDR Delay (10s)" },
            ["IoLock"] = new() { IsApplied = SystemTweaks.IsIoPageLockLimitSet, Apply = SystemTweaks.SetIoPageLockLimit, Description = "IoPageLockLimit (8192 KB)" },
            ["InputQueue"] = new() { IsApplied = SystemTweaks.IsInputQueueSizeIncreased, Apply = SystemTweaks.IncreaseInputQueueSize, Description = "Input Queue Size (200)" },
            ["Vram"] = new() { IsApplied = SystemTweaks.IsVramTweakApplied, Apply = SystemTweaks.ApplyMaintainedVramTweaks, Description = "VRAM dedicada (DedicatedSegmentSize)" },
            ["PowerMizer"] = new() { IsApplied = SystemTweaks.IsNvidiaPowerMizerMaxPerformance, Apply = SystemTweaks.ApplyNvidiaPowerMizerMaxPerformance, Description = "NVIDIA PowerMizer" },
            ["NvMe"] = new() { IsApplied = SystemTweaks.IsNvMeLatencyOptimized, Apply = SystemTweaks.ApplyNvMeLatencyTweaks, Description = "NVMe Latency" },
            ["DpcLatency"] = new() { IsApplied = SystemTweaks.IsGpuDpcLatencyLow, Apply = SystemTweaks.ApplyGpuDpcLatencyTweaks, Description = "GPU DPC Latency" },
            ["MemPriority"] = new() { IsApplied = SystemTweaks.IsMemoryPrioritizationDse, Apply = SystemTweaks.ApplyMemoryPrioritizationDse, Description = "Memory Prioritization" },

            // === Startup ===
            ["StartupDelay"] = new() { IsApplied = SystemTweaks.IsStartupDelayOptimized, Apply = SystemTweaks.OptimizeStartupDelay, Description = "Startup Delay" },
            ["FastStartup"] = new() { IsApplied = SystemTweaks.IsFastStartupDisabled, Apply = SystemTweaks.DisableFastStartup, Description = "Fast Startup" },
            ["BootMenu"] = new() { IsApplied = SystemTweaks.IsBootMenuTimeoutZero, Apply = SystemTweaks.SetBootMenuTimeoutZero, Description = "Boot Menu Timeout" },
            ["NumLock"] = new() { IsApplied = SystemTweaks.IsNumLockOnStartupEnabled, Apply = SystemTweaks.EnableNumLockOnStartup, Description = "NumLock On Startup" },

            // === Shutdown ===
            ["WaitToKillService"] = new() { IsApplied = SystemTweaks.IsWaitToKillServiceOptimized, Apply = SystemTweaks.OptimizeWaitToKillService, Description = "WaitToKillService (2s)" },
            ["QuickAppKill"] = new() { IsApplied = SystemTweaks.IsQuickAppKillApplied, Apply = SystemTweaks.ApplyQuickAppKill, Description = "Quick App Kill" },
            ["ClearPageFile"] = new() { IsApplied = SystemTweaks.IsClearPageFileDisabled, Apply = SystemTweaks.DisableClearPageFile, Description = "Clear PageFile" },
            ["VerboseStatus"] = new() { IsApplied = SystemTweaks.IsVerboseStatusEnabled, Apply = SystemTweaks.EnableVerboseStatus, Description = "Verbose Status" },

            // === Interface & Explorer ===
            ["MenuDelay"] = new() { IsApplied = SystemTweaks.IsMenuShowDelayOptimized, Apply = SystemTweaks.OptimizeMenuShowDelay, Description = "Menu Show Delay (0ms)" },
            ["VisualFX"] = new() { IsApplied = SystemTweaks.IsVisualFXOptimized, Apply = SystemTweaks.OptimizeVisualFX, Description = "Visual FX (Maximum)" },
            ["IconCache"] = new() { IsApplied = SystemTweaks.IsIconCacheIncreased, Apply = SystemTweaks.IncreaseIconCache, Description = "Icon Cache (8192 KB)" },
            ["PCA"] = new() { IsApplied = SystemTweaks.IsPCADisabled, Apply = SystemTweaks.DisablePCA, Description = "PCA (Program Compatibility)" },
            // === Top Achados (chaves = mesmos nomes que ApplyTopAchado grava) ===
            ["Sleep Study"] = new() { IsApplied = SystemTweaks.IsSleepStudyDisabled, Apply = SystemTweaks.DisableSleepStudy, Description = "Sleep Study" },
            ["NTFS Performance"] = new() { IsApplied = SystemTweaks.IsNtfsOptimized, Apply = SystemTweaks.OptimizeNtfsPerformance, Description = "NTFS Performance (fsutil)" },
            ["Fault Tolerant Heap"] = new() { IsApplied = SystemTweaks.IsFthDisabled, Apply = SystemTweaks.DisableFaultTolerantHeap, Description = "Fault Tolerant Heap" },
            ["Recall/IA"] = new() { IsApplied = SystemTweaks.IsWindowsAIAnalysisDisabled, Apply = SystemTweaks.DisableWindowsAIAnalysis, Description = "Recall/IA" },
            ["Delivery Optimization"] = new() { IsApplied = SystemTweaks.IsDeliveryOptimizationRestricted, Apply = SystemTweaks.RestrictDeliveryOptimization, Description = "Delivery Optimization" },
            ["Activity Feed"] = new() { IsApplied = SystemTweaks.IsActivityFeedDisabled, Apply = SystemTweaks.DisableActivityFeed, Description = "Activity Feed" },
            ["App Launch Tracking"] = new() { IsApplied = SystemTweaks.IsAppLaunchTrackingDisabled, Apply = SystemTweaks.DisableAppLaunchTracking, Description = "App Launch Tracking" },
            ["Fala Online"] = new() { IsApplied = SystemTweaks.IsOnlineSpeechRecognitionDisabled, Apply = SystemTweaks.DisableOnlineSpeechRecognition, Description = "Fala Online" },
            ["Câmera Lock Screen"] = new() { IsApplied = SystemTweaks.IsLockScreenCameraDisabled, Apply = SystemTweaks.DisableLockScreenCamera, Description = "Câmera Lock Screen" },
            ["PerfTrack"] = new() { IsApplied = SystemTweaks.IsPerfTrackDisabled, Apply = SystemTweaks.DisablePerfTrack, Description = "PerfTrack" },
            ["Experimentação MS"] = new() { IsApplied = SystemTweaks.IsExperimentationDisabled, Apply = SystemTweaks.DisableExperimentation, Description = "Experimentação MS" },
            ["RSoP Logging"] = new() { IsApplied = SystemTweaks.IsRsopLoggingDisabled, Apply = SystemTweaks.DisableRsopLogging, Description = "RSoP Logging" },
            ["Telemetria WMP"] = new() { IsApplied = SystemTweaks.IsWmpTelemetryDisabled, Apply = SystemTweaks.DisableWmpTelemetry, Description = "Telemetria WMP" },
            ["Manutenção Automática"] = new() { IsApplied = SystemTweaks.IsAutomaticMaintenanceConfigured, Apply = SystemTweaks.ConfigureAutomaticMaintenance, Description = "Manutenção Automática" },
            ["Storage Sense"] = new() { IsApplied = SystemTweaks.IsStorageSenseDisabled, Apply = SystemTweaks.DisableStorageSense, Description = "Storage Sense" },
            ["Reserved Storage"] = new() { IsApplied = SystemTweaks.IsReservedStorageDisabled, Apply = () => SystemTweaks.DisableReservedStorage(), Description = "Reserved Storage (DISM)" },
        };

        // ── Persistence helpers ──────────────────────────────────────────

        public static bool IsMaintained()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
                return key != null && (int)(key.GetValue("TweaksMaintained", 0) ?? 0) == 1;
            }
            catch { return false; }
        }

        public static bool SetMaintained(bool value)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
                if (key == null) return false;
                key.SetValue("TweaksMaintained", value ? 1 : 0, RegistryValueKind.DWord);
                return (int)(key.GetValue("TweaksMaintained", -1) ?? -1) == (value ? 1 : 0);
            }
            catch (Exception ex) { Logger.LogWarning("Tweaks", $"Falha ao salvar preferência de manutenção: {ex.Message}"); return false; }
        }

        public static bool SaveTweakState(string name, bool active)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
                if (key == null) return false;
                key.SetValue(name, active ? 1 : 0, RegistryValueKind.DWord);
                return (int)(key.GetValue(name, -1) ?? -1) == (active ? 1 : 0);
            }
            catch (Exception ex) { Logger.LogWarning("Tweaks", $"Falha ao salvar estado de {name}: {ex.Message}"); return false; }
        }

        public static (int Saved, int Failed) SaveAllTweakStates()
        {
            int saved = 0, failed = 0;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
                if (key == null) return (0, Tweaks.Count);
                foreach (var (name, def) in Tweaks)
                {
                    try
                    {
                        bool active = def.IsApplied();
                        key.SetValue(name, active ? 1 : 0, RegistryValueKind.DWord);
                        if ((int)(key.GetValue(name, -1) ?? -1) == (active ? 1 : 0)) saved++;
                        else failed++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Logger.LogWarning("Tweaks", $"Falha ao capturar estado de {name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) { failed++; Logger.LogWarning("Tweaks", $"Falha ao salvar estados: {ex.Message}"); }
            return (saved, failed);
        }

        // ── Startup fix ──────────────────────────────────────────────────

        /// <summary>
        /// Called from TrayIconService.Initialize() via Task.Run (non-blocking).
        /// Reads saved tweak states and re-applies any that were reverted by Windows Update.
        /// </summary>
        public static void AutoFixTweaks()
        {
            bool maintainAll = IsMaintained();

            try
            {
                var saved = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                int migrated = 0;
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true))
                {
                    if (key != null)
                    {
                        foreach (var (name, def) in Tweaks)
                        {
                            var val = key.GetValue(name);
                            if (val is int i)
                            {
                                saved[name] = i == 1;
                                continue;
                            }

                            // Migra estados ausentes de versões anteriores sem sobrescrever
                            // preferências já salvas (que podem estar temporariamente revertidas
                            // pelo Windows Update). A leitura atual vira baseline apenas para
                            // nomes que nunca tiveram estado persistido.
                            bool seedMissingState = maintainAll ||
                                name.Equals("L2Cache", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("TimerResolution", StringComparison.OrdinalIgnoreCase);
                            if (val == null && seedMissingState)
                            {
                                try
                                {
                                    bool activeNow = def.IsApplied();
                                    key.SetValue(name, activeNow ? 1 : 0, RegistryValueKind.DWord);
                                    saved[name] = activeNow;
                                    migrated++;
                                }
                                catch (Exception ex)
                                {
                                    Logger.LogWarning("Tweaks", $"Não foi possível migrar o estado de {def.Description}: {ex.Message}");
                                }
                            }
                        }
                    }
                }

                int reapplied = 0, alreadyOk = 0, failed = 0;
                foreach (var (name, def) in Tweaks)
                {
                    // L2 e a solicitação de timer têm preferência persistente própria:
                    // reaplicar após reboot mesmo quando "Manter todos os Tweaks" estiver OFF.
                    // L3 não tem controle individual comprovado na UI e só acompanha o master.
                    bool alwaysMaintain = name.Equals("L2Cache", StringComparison.OrdinalIgnoreCase) ||
                                          name.Equals("TimerResolution", StringComparison.OrdinalIgnoreCase);
                    if (!maintainAll && !alwaysMaintain) continue;
                    if (!saved.TryGetValue(name, out bool shouldBeActive)) continue;
                    if (!shouldBeActive) continue; // tweak was OFF when saved — don't re-apply

                    bool currentlyActive;
                    try { currentlyActive = def.IsApplied(); }
                    catch (Exception ex)
                    {
                        failed++;
                        Logger.LogWarning("Tweaks", $"Não foi possível verificar {def.Description} no startup: {ex.Message}");
                        continue;
                    }

                    if (currentlyActive) { alreadyOk++; continue; }

                    try
                    {
                        def.Apply();
                        if (!def.IsApplied())
                        {
                            failed++;
                            Logger.Log($"[Tweaks] Reaplicacao nao confirmada: {def.Description}");
                            continue;
                        }
                        reapplied++;
                        Logger.Log($"[Tweaks] Reaplicado: {def.Description}");
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Logger.Log($"[Tweaks] Falha ao reaplicar {def.Description}: {ex.Message}");
                    }
                }

                Logger.Log($"[Tweaks] Verificacao concluida: {reapplied} reaplicados, {alreadyOk} ja ok, {failed} falhas, {migrated} estados antigos inicializados (manutencao geral={(maintainAll ? "ON" : "OFF")}; L2/Timer mantidos individualmente)");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Tweaks] Erro no AutoFixTweaks: {ex.Message}");
            }
        }

        // ── SmartScreen apply helpers (inlined from TweaksPage Click handlers) ──

        private static void ApplySmartScreenSystem()
        {
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\System",
                "EnableSmartScreen", 0, RegistryValueKind.DWord);
            using (var appKey = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppHost"))
                appKey?.SetValue("EnableWebContentEvaluation", 0, RegistryValueKind.DWord);
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\MicrosoftEdge\PhishingFilter",
                "EnabledV9", 0, RegistryValueKind.DWord);
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender\Spynet",
                "SpynetReporting", 0, RegistryValueKind.DWord);
        }

        private static void ApplySmartScreenExplorer()
        {
            using (var expKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Explorer"))
                expKey?.SetValue("SmartScreenEnabled", "Off", RegistryValueKind.String);
        }
    }
}
