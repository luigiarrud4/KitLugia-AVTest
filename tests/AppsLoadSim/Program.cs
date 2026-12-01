// Simulação direcionada do carregamento REAL da aba "Programas" do AppsPage.
// O PagesBench (modo loaded) só levanta o evento Loaded — mas a carga pesada do
// AppsPage (~1100 programas + ícones + enriquecimento + tamanho via MFT) é disparada
// pelo CLIQUE NA ABA (MainTabs_SelectionChanged -> LoadPrograms). Por isso o bench
// não reproduzia os >200 MB. Aqui invocamos LoadPrograms() por reflexão e amostramos
// memória gerenciada / WorkingSet / CPU ao longo do tempo, como o usuário vê na prática.
//
// Uso: dotnet run --project tests/AppsLoadSim -c Release [-- seconds 45]
// Nada aqui altera o sistema: LoadPrograms é somente-leitura (registro + ícones + MFT).

using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        int maxSeconds = 45;
        int i = Array.IndexOf(args, "--seconds");
        if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int s)) maxSeconds = s;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/KitLugia.GUI;component/Themes/Generic.xaml")
            });
        }
        catch (Exception ex) { Console.WriteLine($"AVISO recursos: {ex.Message}"); }

        app.DispatcherUnhandledException += (s, e) =>
        {
            Console.WriteLine($"   [exceção UI absorvida] {e.Exception.GetType().Name}: {e.Exception.Message}");
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (s, e) => e.SetObserved();
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var tipo = typeof(KitLugia.GUI.App).Assembly.GetType("KitLugia.GUI.Pages.AppsPage")!;
        var pagina = Activator.CreateInstance(tipo)!;
        var fldColl = tipo.GetField("ProgramsCollection", BindingFlags.NonPublic | BindingFlags.Instance);
        var fldFiltered = tipo.GetField("FilteredProgramsCollection", BindingFlags.NonPublic | BindingFlags.Instance);
        var loadPrograms = tipo.GetMethod("LoadPrograms", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var cleanup = tipo.GetMethod("Cleanup", BindingFlags.Public | BindingFlags.Instance);

        int Count()
        {
            var c = fldColl?.GetValue(pagina) as System.Collections.ICollection;
            return c?.Count ?? 0;
        }

        var proc = Process.GetCurrentProcess();
        long baseManaged = GC.GetTotalMemory(true);
        proc.Refresh();
        long baseWs = proc.WorkingSet64;
        Console.WriteLine("=== AppsLoadSim — carga real da aba Programas (LoadPrograms via reflexão) ===");
        Console.WriteLine($"baseline: managed={baseManaged / 1048576.0:F1} MB  WS={baseWs / 1048576.0:F1} MB");
        Console.WriteLine();
        Console.WriteLine($"{"tempo",7} {"progs",6} {"managedMB",10} {"Δmanaged",9} {"WS_MB",7} {"CPU%1core",10}");
        Console.WriteLine(new string('-', 60));

        // Dispara o carregamento real (async void): scan registro -> ícones -> enrich -> MFT.
        loadPrograms.Invoke(pagina, null);

        var sw = Stopwatch.StartNew();
        long peakManaged = baseManaged, peakWs = baseWs;
        double peakCpu = 0;
        long lastCpu = (long)proc.TotalProcessorTime.TotalMilliseconds;
        long lastSample = 0;
        int lastCount = -1, stable = 0;
        int cores = Environment.ProcessorCount;

        while (sw.ElapsedMilliseconds < maxSeconds * 1000L)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(80);

            long now = sw.ElapsedMilliseconds;
            if (now - lastSample < 500) continue;
            double dt = now - lastSample;
            lastSample = now;
            proc.Refresh();
            long nowCpu = (long)proc.TotalProcessorTime.TotalMilliseconds;
            double cpu = (nowCpu - lastCpu) / dt * 100.0;
            lastCpu = nowCpu;
            long managed = GC.GetTotalMemory(false);
            long ws = proc.WorkingSet64;
            peakManaged = Math.Max(peakManaged, managed);
            peakWs = Math.Max(peakWs, ws);
            peakCpu = Math.Max(peakCpu, cpu);
            int cnt = Count();
            Console.WriteLine($"{sw.Elapsed.TotalSeconds,6:F1}s {cnt,6} {managed / 1048576.0,10:F1} {(managed - baseManaged) / 1048576.0,9:F1} {ws / 1048576.0,7:F1} {cpu,10:F1}");

            if (cnt == lastCount && cnt > 0) stable++; else stable = 0;
            lastCount = cnt;
            // carga assentou: contagem estável por ~3s e já passou o scan inicial
            if (stable >= 6 && now > 8000) break;
        }

        Console.WriteLine(new string('-', 60));
        Console.WriteLine($"PICO managed: {peakManaged / 1048576.0:F1} MB  (Δ {(peakManaged - baseManaged) / 1048576.0:F1} MB sobre baseline)");
        Console.WriteLine($"PICO WorkingSet: {peakWs / 1048576.0:F1} MB  (Δ {(peakWs - baseWs) / 1048576.0:F1} MB)");
        Console.WriteLine($"PICO CPU: {peakCpu:F1}% de 1 core ({peakCpu / cores:F1}% do total de {cores} cores)");
        Console.WriteLine($"programas na coleção: {Count()}");
        Console.WriteLine();

        // Cleanup + GC: quanto libera?
        try { cleanup?.Invoke(pagina, null); } catch (Exception ex) { Console.WriteLine($"Cleanup falhou: {ex.InnerException?.Message ?? ex.Message}"); }
        for (int k = 0; k < 10; k++)
        {
            var f = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => f.Continue = false));
            Dispatcher.PushFrame(f);
            Thread.Sleep(100);
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        proc.Refresh();
        long afterManaged = GC.GetTotalMemory(true);
        Console.WriteLine($"APÓS Cleanup+GC: managed={afterManaged / 1048576.0:F1} MB  WS={proc.WorkingSet64 / 1048576.0:F1} MB");
        Console.WriteLine($"liberado managed: {(peakManaged - afterManaged) / 1048576.0:F1} MB do pico");
        return 0;
    }
}