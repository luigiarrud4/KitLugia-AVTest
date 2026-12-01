// Mede o PISO real de WorkingSet do kit após o trim de navegação, para provar
// que o alvo ~66 MB é atingível. Reproduz a sequência exata de
// MainWindow.CleanupAndNavigate: GC.Collect(MaxGeneration, Optimized, true) +
// WaitForPendingFinalizers + MemoryHelper.TrimWorkingSet(), e mostra o gate
// UiPerformance.PostNavTrimThresholdMb (se o idle dispara o trim ou não).
//
// Uso: dotnet run --project tests/IdleTrimFloor -c Release
// Somente-leitura: constrói páginas e mede RAM; nada altera o sistema.

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KitLugia.GUI;

internal static class Program
{
    private static Application _app = null!;

    [STAThread]
    private static int Main()
    {
        _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            _app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/KitLugia.GUI;component/Themes/Generic.xaml")
            });
        }
        catch (Exception ex) { Console.WriteLine($"AVISO recursos: {ex.Message}"); }
        _app.DispatcherUnhandledException += (s, e) => { e.Handled = true; };
        TaskScheduler.UnobservedTaskException += (s, e) => e.SetObserved();
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        Console.WriteLine("=== IdleTrimFloor — piso de WorkingSet após o trim de navegação ===");
        Console.WriteLine($"gate atual PostNavTrimThresholdMb = {UiPerformance.PostNavTrimThresholdMb} MB | delay = {UiPerformance.PostNavTrimDelayMs} ms");
        Console.WriteLine();

        // 1) Idle: página inicial (Dashboard) assentada.
        var dash = new KitLugia.GUI.Pages.DashboardPage();
        RaiseLoaded(dash);
        Pump(2500);
        long idleWs = Environment.WorkingSet;
        Console.WriteLine($"IDLE (Dashboard assentada):        WS = {Mb(idleWs),6:F1} MB");
        Console.WriteLine($"   trim dispara no idle? {(idleWs >= UiPerformance.PostNavTrimThresholdMb * 1024L * 1024L ? "SIM" : "NÃO (gate alto demais — RAM não é devolvida)")}");

        // 2) Trim exato da navegação.
        TrimLikeNavigation();
        Pump(1500);
        long floorWs = Environment.WorkingSet;
        Console.WriteLine($"APÓS GC+TrimWorkingSet (piso):     WS = {Mb(floorWs),6:F1} MB   (devolveu {Mb(idleWs - floorWs):F1} MB)");
        Console.WriteLine();

        // 3) Simula cliques/navegação que empilham RAM: Services + Tweaks + Apps(pesada).
        var services = new KitLugia.GUI.Pages.ServicesPage();
        RaiseLoaded(services); Pump(1200);
        var tweaks = new KitLugia.GUI.Pages.TweaksPage();
        RaiseLoaded(tweaks); Pump(1200);
        var apps = new KitLugia.GUI.Pages.AppsPage();
        // dispara a carga real de Programs (como o clique na aba)
        var lp = apps.GetType().GetMethod("LoadPrograms", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        lp?.Invoke(apps, null);
        Pump(6000);
        long grownWs = Environment.WorkingSet;
        Console.WriteLine($"APÓS navegar Services+Tweaks+Apps: WS = {Mb(grownWs),6:F1} MB   (subiu {Mb(grownWs - floorWs):F1} MB)");
        Console.WriteLine($"   trim dispara agora? {(grownWs >= UiPerformance.PostNavTrimThresholdMb * 1024L * 1024L ? "SIM" : "NÃO")}");

        // 4) Cleanup das páginas + trim de novo (como voltar ao Dashboard).
        foreach (var p in new Page[] { apps, tweaks, services })
            try { p.GetType().GetMethod("Cleanup")?.Invoke(p, null); } catch { }
        TrimLikeNavigation();
        Pump(1500);
        long floor2 = Environment.WorkingSet;
        Console.WriteLine($"APÓS Cleanup+Trim (piso 2):        WS = {Mb(floor2),6:F1} MB   (devolveu {Mb(grownWs - floor2):F1} MB)");
        Console.WriteLine();
        Console.WriteLine($"RESUMO: idle {Mb(idleWs):F1} MB -> piso {Mb(floorWs):F1} MB | pico navegação {Mb(grownWs):F1} MB -> piso {Mb(floor2):F1} MB");
        Console.WriteLine($"Alvo do usuário ~66 MB: piso medido = {Mb(Math.Min(floorWs, floor2)):F1} MB");
        return 0;
    }

    private static void TrimLikeNavigation()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, true);
        GC.WaitForPendingFinalizers();
        MemoryHelper.TrimWorkingSet();
    }

    private static void RaiseLoaded(Page p)
    {
        try { p.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent)); } catch { }
    }

    private static double Mb(long bytes) => bytes / 1048576.0;

    private static void Pump(int ms)
    {
        var limite = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < limite)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
    }
}