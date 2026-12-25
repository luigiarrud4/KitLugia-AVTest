using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.Versioning;

namespace KitLugia.Core
{
    
    [SupportedOSPlatform("windows")]
    public static class OptimizationOrchestrator
    {
        public static async Task RunOptimizationAsync(OptimizationSettings settings, IProgress<string> progress)
        {
            await Task.Run(() =>
            {
                // Helper para enviar logs para a UI e para o Console Interno
                void Report(string msg)
                {
                    progress?.Report(msg);
                    Logger.Log(msg);
                }

                var failures = new List<string>();

                Report("=== APLICANDO OTIMIZAÇÃO DE PERFORMANCE ESSENCIAL ===");
                Thread.Sleep(300);

                // [1/5] REGISTRO E CACHE — mesmos metodos da TweaksPage (Cache L2 + Bing)
                if (settings.ApplyRegistryTweaks)
                {
                    Report("[1/5] Aplicando Tweaks de Registro Seguros...");
                    bool cacheOk = SystemTweaks.TryApplyAutoCacheTweak(out int cacheKb);
                    if (!cacheOk) failures.Add("Cache L2/L3");
                    SystemTweaks.ApplyLastClickTweak();
                    SystemTweaks.ApplyBingTweak();
                    bool bingOk = SystemTweaks.IsBingDisabled();
                    if (!bingOk) failures.Add("Pesquisa Bing");

                    Report(cacheOk
                        ? $"   - Cache de CPU (L2/L3) aplicado ({cacheKb} KB)."
                        : "   - Falha ao aplicar o Cache de CPU (L2/L3).");
                    Report(bingOk
                        ? "   - Sugestões do Bing desativadas (Explorer)."
                        : "   - Falha ao desativar as sugestões do Bing.");
                    Thread.Sleep(500);
                }

                // [2/5] PLANO DE ENERGIA
                if (settings.ApplyPowerPlan)
                {
                    Report("[2/5] Importando e Ativando Plano de Energia...");
                    var bitsumResult = Toolbox.ImportAndActivateBitsumPlan();
                    if (bitsumResult.Success)
                    {
                        Report("   - Plano 'Bitsum Highest Performance' ativado!");
                    }
                    else
                    {
                        var fallback = Toolbox.UnlockAndActivateUltimatePerformance();
                        if (fallback.Success)
                            Report("   - Plano 'Desempenho Máximo' ativado (Fallback).");
                        else
                        {
                            failures.Add("Plano de energia");
                            Report("   - Falha ao ativar um plano de energia de alto desempenho.");
                        }
                    }
                    Thread.Sleep(500);
                }

                // [3/5] GAME MODE — mesma chamada do toggle "Ativar Game Mode" da TweaksPage
                if (settings.ApplyGamingOptimizations)
                {
                    Report("[3/5] Ativando o Game Mode do Windows (GameBar)...");
                    SystemTweaks.ApplyGamingOptimizations();
                    bool gameOk = SystemTweaks.IsGamingOptimized();
                    if (!gameOk) failures.Add("Game Mode");
                    Report(gameOk
                        ? "   - Game Mode automático do Windows ativado."
                        : "   - Falha ao ativar o Game Mode automático.");
                    Thread.Sleep(500);
                }

                // [4/5] BOOT VERBOSE — mesma chamada do toggle da TweaksPage
                if (settings.ApplyVerboseBoot)
                {
                    Report("[4/5] Ativando Mensagens Detalhadas de Boot...");
                    SystemTweaks.EnableVerboseStatus();
                    bool verboseOk = SystemTweaks.IsVerboseStatusEnabled();
                    if (!verboseOk) failures.Add("Mensagens de boot");
                    Report(verboseOk
                        ? "   - Mensagens detalhadas no boot ativadas."
                        : "   - Falha ao ativar as mensagens detalhadas de boot.");
                    Thread.Sleep(500);
                }

                // [5/5] VRAM DEDICADA — mesmo caminho da TweaksPage (SetVramTweakForGpu)
                if (settings.ApplyVramTweak)
                {
                    Report("[5/5] Ajustando VRAM para a GPU Selecionada...");
                    try
                    {
                        int recommended = SystemTweaks.GetRecommendedVramMb(SystemUtils.GetTotalSystemRamGB());
                        int sizeMb = settings.VramSizeMb > 0 ? settings.VramSizeMb : recommended;

                        if (!string.IsNullOrWhiteSpace(settings.TargetGpuPnpDeviceId))
                        {
                            bool ok = SystemTweaks.SetVramTweakForGpu(settings.TargetGpuPnpDeviceId, true, sizeMb);
                            if (ok)
                                Report($"   - VRAM ajustada para {sizeMb} MB (recomendado: {recommended} MB).");
                            else
                            {
                                failures.Add("VRAM");
                                Report("   - Falha ao ajustar a VRAM da GPU selecionada.");
                            }
                        }
                        else
                        {
                            SystemTweaks.ApplyAutomaticVramTweak();
                            if (SystemTweaks.IsVramTweakApplied())
                                Report($"   - VRAM ajustada automaticamente ({sizeMb} MB).");
                            else
                            {
                                failures.Add("VRAM");
                                Report("   - Falha ao ajustar a VRAM automaticamente.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add("VRAM");
                        Report($"   - Falha no ajuste de VRAM: {ex.Message}");
                    }
                    Thread.Sleep(500);
                }

                // MODO EXTREME (VISUAIS) — mesmo ajuste do toggle "Desativar Animações Visuais" da TweaksPage
                if (settings.UseExtremeProfile)
                {
                    Report("\n=== INICIANDO MÓDULO EXTREME (VISUAIS) ===");
                    Thread.Sleep(500);
                    Report("   > [VISUAL] Desativando animações visuais (VisualFXSetting=2)...");
                    SystemTweaks.OptimizeVisualFX();

                    if (SystemTweaks.IsVisualFXOptimized())
                    {
                        Report("   ✔ [SUCESSO] Efeitos visuais desativados e validados.");
                    }
                    else
                    {
                        failures.Add("Efeitos visuais");
                        Report("   ⚠ [FALHA] O Windows não confirmou a desativação dos efeitos visuais.");
                    }
                    Report("--- MODO EXTREME APLICADO! ---");
                }

                if (failures.Count > 0)
                {
                    Report($"\n--- OTIMIZAÇÃO PARCIAL: não foi possível confirmar: {string.Join(", ", failures)} ---");
                    throw new InvalidOperationException("Não foi possível confirmar: " + string.Join(", ", failures));
                }

                Report("\n--- OTIMIZAÇÃO CONCLUÍDA ---");
                Report("Reinicie o computador para garantir que todos os tweaks entrem em vigor.");
            });
        }

        public static async Task RevertAllOptimizationsAsync(IProgress<string> progress)
        {
            await Task.Run(() =>
            {
                void Report(string msg) { progress?.Report(msg); Logger.Log(msg); }

                Report("=== REVERTENDO TODAS AS OTIMIZAÇÕES (VOLTANDO AO NORMAL) ===");
                
                Report("-> Restaurando VRAM original para todas as GPUs...");
                SystemTweaks.RevertVramTweaks();

                Report("-> Removendo Otimizações de Agendamento...");
                SystemTweaks.RevertGamingOptimizations();
                SystemTweaks.DisableVerboseStatus();
                SystemTweaks.RevertVisualFX();

                Report("-> Revertendo Tweaks de Registro e Cache...");
                SystemTweaks.RevertRegistryValue(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "SecondLevelDataCache");
                SystemTweaks.RevertRegistryValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LastActiveClick");
                SystemTweaks.EnableWebSearch();

                Report("--- REVERSÃO CONCLUÍDA ---");
                Report("Reinicie o sistema para restaurar completamente o estado original.");
            });
        }
    }
}
