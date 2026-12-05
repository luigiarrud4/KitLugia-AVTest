using System.Reflection;
using System.IO;
using System.Windows.Media.Imaging;
using KitLugia.Core;
using KitLugia.GUI.Pages;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        int pass = 0;
        int fail = 0;

        void Check(string name, bool condition, string detail = "")
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}{(detail.Length == 0 ? "" : " — " + detail)}");
            if (condition) pass++; else fail++;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== Dashboard previews + latency real audit ===");

        // Carrega os dicionários reais do Kit para que StaticResource das páginas
        // resolvam exatamente como no aplicativo em execução.
        var wpfApp = new KitLugia.GUI.App();
        wpfApp.InitializeComponent();

        var renderer = typeof(DashboardPage).Assembly.GetType("KitLugia.GUI.Helpers.DashboardPagePreviewRenderer");
        var render = renderer?.GetMethod("Render", BindingFlags.Public | BindingFlags.Static);
        Check("Renderer de páginas reais encontrado", renderer != null && render != null);
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        int dwellMs = (int)(typeof(DashboardPage).GetField("DashboardPreviewDwellMs", privateStatic)?.GetRawConstantValue() ?? 0);
        Check("Prévia do Dashboard aguarda 1,5 segundo de hover", dwellMs == 1500, $"{dwellMs} ms");
        Check("Dashboard não instancia mais o indicador de progresso",
            typeof(DashboardPage).GetMethod("ShowDashboardPreviewProgress", privateInstance) == null &&
            typeof(DashboardPage).GetMethod("UpdateDashboardPreviewProgressArc", privateInstance) == null &&
            typeof(DashboardPage).GetMethod("DashboardCard_MouseMove", privateInstance) != null);

        var ring = new KitLugia.GUI.Controls.HoverProgressRing();
        ring.Progress = 0.5;
        Check("Anel reutilizável compacto mede 20x20 e aceita progresso",
            ring.Width == 20 && ring.Height == 20 && Math.Abs(ring.Progress - 0.5) < 0.001);
        ring.Progress = 2;
        Check("Progresso do anel é limitado ao intervalo 0..1", ring.Progress == 1);

        if (render != null)
        {
            string[] titles =
            [
                "Otimizações Avançadas", "Armazenamento e Limpeza", "Bloatware e Aplicativos",
                "GameBoost Pro", "Configurações do Windows", "Tweaks Avançados (EXM)",
                "Kit ISO Editor", "Gerenciador de Discos", "Consertar Windows via ISO Montada",
                "WinBoot (Instalação Windows)", "Instalação Rápida (Quick Install)",
                "Rufus (Pendrive Bootável)", "Reparos do Sistema", "Central de Diagnóstico",
                "Drivers do Sistema", "Otimizador de Rede (Ping)",
                "Privacidade e Telemetria (O&O ShutUp10)", "Segurança do Sistema",
                "Integridade do Sistema (Scan)", "Microsoft Activation Scripts",
                "Configurações do TrayIcon", "Atualizações do Kit Lugia",
                "Tela e Cores (Screen)", "Gerenciador de Planos de Energia",
                "WinTune Optimizations", "Shrink & Recovery (UEFI)",
                "WinPE Tools (Partition Shrink)", "Fresh Install + Preservação de Dados",
                "Windows Update (OfflineInsiderEnroll)"
            ];

            int tallPreviewCount = 0;
            foreach (string title in titles)
            {
                try
                {
                    object? image = render.Invoke(null, [title]);
                    bool intentionallySkipped = title == "Tela e Cores (Screen)";
                    bool valid = intentionallySkipped
                        ? image == null
                        : image is BitmapSource bitmap && bitmap.PixelWidth == 760 && bitmap.PixelHeight >= 390 && bitmap.PixelHeight <= 6000;
                    if (image is BitmapSource renderedBitmap && renderedBitmap.PixelHeight > 390)
                        tallPreviewCount++;
                    string dimensions = image is BitmapSource measuredBitmap
                        ? $"{measuredBitmap.PixelWidth}x{measuredBitmap.PixelHeight}px"
                        : "sem captura";
                    Check($"Preview renderizado: {title}", valid, dimensions);
                    if (title == "Otimizações Avançadas" && image is BitmapSource sample)
                    {
                        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, "dashboard_real_preview_sample.png"));
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(sample));
                        encoder.Save(file);
                    }
                }
                catch (Exception ex)
                {
                    Check($"Preview renderizado: {title}", false, ex.GetBaseException().Message);
                }
            }
            Check("Há páginas com conteúdo além do viewport inicial", tallPreviewCount > 0,
                $"{tallPreviewCount} prévias com mais de 390 px de altura");
        }

        bool readOk = GamingLatencyPowerProfile.TryReadCurrentState(out var powerState, out string powerMessage);
        Check("Leitura real do plano de energia/Core Parking", readOk && powerState != null, powerMessage);
        Check("Nenhuma alteração de energia feita pelo teste", !GamingLatencyPowerProfile.HasPendingAdjustment);
        if (powerState is { AcMinCores: >= 100 })
        {
            bool noOp = GamingLatencyPowerProfile.TryApplyAcLowLatency(out bool changed, out string noOpMessage);
            Check("Ajuste não grava nada quando Core Parking já está em 100%", noOp && !changed, noOpMessage);
            Check("Teste não criou backup nem alterou o plano", !GamingLatencyPowerProfile.HasPendingAdjustment);

            var legacyBefore = ReadLegacyLatencyValues();
            var legacyTimer = SystemTweaks.DisableTimerCoalescing();
            var legacyQueue = SystemTweaks.OptimizeInputQueue();
            var legacyGlobalTimer = SystemTweaks.EnableGlobalTimerResolution();
            var legacyResponsiveness = SystemTweaks.SetSystemResponsivenessGaming();
            var legacyAfter = ReadLegacyLatencyValues();
            Check("Tweaks legados sem garantia são recusados", !legacyTimer.Success && !legacyQueue.Success &&
                !legacyGlobalTimer.Success && !legacyResponsiveness.Success);
            Check("Tweaks legados não alteram o Registro", legacyBefore.SequenceEqual(legacyAfter));

            var fullProfile = SystemTweaks.ApplyFullGamingLatencyProfile();
            Check("Perfil completo usa somente Core Parking AC", fullProfile.Success &&
                fullProfile.Applied.SequenceEqual(["Core Parking mínimo AC = 100%"]));
            Check("Core Parking reportado pelo plano real", SystemTweaks.IsCoreParkingDisabled());
            var revert = SystemTweaks.RevertGamingLatencyProfile();
            Check("Reversão sem backup não altera o plano", revert.Success && !GamingLatencyPowerProfile.HasPendingAdjustment);

            string backupPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KitLugia", "gaming_latency_power_backup.json");
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            File.WriteAllText(backupPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                SchemeGuid = powerState.Scheme.ToString("D"),
                OriginalAcValue = 90u,
                AppliedAcValue = 99u,
                SavedAtUtc = DateTime.UtcNow
            }));
            bool guardedRestore = GamingLatencyPowerProfile.TryRestore(out string guardMessage);
            bool preservedBackup = File.Exists(backupPath);
            if (preservedBackup) File.Delete(backupPath);
            Check("Reversão preserva alteração externa no plano", !guardedRestore && preservedBackup &&
                guardMessage.Contains("alterado externamente", StringComparison.OrdinalIgnoreCase), guardMessage);

            var benchmark = LatencyAnalyzer.RunIntelligentBenchmarkAsync().GetAwaiter().GetResult();
            Check("Fluxo do botão executa análise sem perfis falsos",
                benchmark.Success && benchmark.Best.Profile.Name == "ATUAL" &&
                benchmark.Report.Contains("Core Parking mínimo AC já está em 100%", StringComparison.Ordinal),
                benchmark.Report);
            Check("Benchmark não deixa alterações quando não há ajuste necessário", !GamingLatencyPowerProfile.HasPendingAdjustment);
        }

        try
        {
            var measurement = LatencyAnalyzer.MeasureLatencyAsync(3).GetAwaiter().GetResult();
            Check("Medição real produziu amostras", measurement.SampleCount >= 20,
                $"amostras={measurement.SampleCount}; média={measurement.AvgLatencyUs / 1000.0:F2}ms; p95={measurement.P95LatencyUs / 1000.0:F2}ms");
            Check("Timer consultado pela API nativa", measurement.Sources.Any(s => s.Contains("NtQueryTimerResolution", StringComparison.Ordinal)));
            Check("Contadores DPC/ISR identificados", measurement.HasDpcData,
                $"DPC={measurement.DpcPercent:F3}%; ISR={measurement.IsrPercent:F3}%");
        }
        catch (Exception ex)
        {
            Check("Medição real produziu amostras", false, ex.GetBaseException().Message);
        }

        Console.WriteLine($"\nResultado: {pass} PASS / {fail} FAIL");
        return fail == 0 ? 0 : 1;
    }

    private static object?[] ReadLegacyLatencyValues() =>
    [
        Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "CoalescingTimerInterval", null),
        Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters", "KeyboardDataQueueSize", null),
        Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize", null),
        Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "GlobalTimerResolutionRequests", null),
        Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", null)
    ];
}
