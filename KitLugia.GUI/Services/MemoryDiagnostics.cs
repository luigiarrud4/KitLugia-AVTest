using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using KitLugia.GUI.Pages;

namespace KitLugia.GUI.Services
{
    /// <summary>
    /// Serviço de diagnóstico de memory leak para KitLugia
    /// Monitora uso de RAM e detecta vazamentos ao navegar entre páginas
    /// </summary>
    public static class MemoryDiagnostics
    {
        private static DispatcherTimer? _monitorTimer;
        private static long _lastMemoryBytes;
        private static int _navigationCount;
        private static DateTime _startTime;
        
        // Estatísticas
        public static long PeakMemoryBytes { get; private set; }
        public static int NavigationCount => _navigationCount;
        public static TimeSpan Uptime => DateTime.Now - _startTime;
        
        /// <summary>
        /// Inicia monitoramento de memória
        /// </summary>
        public static void StartMonitoring(int intervalSeconds = 5)
        {
            _startTime = DateTime.Now;
            _lastMemoryBytes = GetCurrentMemoryBytes();
            
            _monitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(intervalSeconds)
            };
            
            _monitorTimer.Tick += (s, e) =>
            {
                var currentBytes = GetCurrentMemoryBytes();
                var deltaBytes = currentBytes - _lastMemoryBytes;
                var deltaMB = deltaBytes / (1024.0 * 1024.0);
                
                if (currentBytes > PeakMemoryBytes)
                    PeakMemoryBytes = currentBytes;
                
                // Log se houve crescimento significativo
                if (deltaMB > 10) // Mais de 10MB
                {
                    var msg = $"[MEMORY] +{deltaMB:F1}MB | Total: {currentBytes / (1024.0 * 1024.0):F1}MB | Navegações: {_navigationCount}";
                    System.Diagnostics.Debug.WriteLine(msg);
                    KitLugia.Core.Logger.Log(msg);
                }
                
                _lastMemoryBytes = currentBytes;
            };
            
            _monitorTimer.Start();
            System.Diagnostics.Debug.WriteLine("[MemoryDiagnostics] Monitoramento iniciado");
        }
        
        /// <summary>
        /// Para o monitoramento
        /// </summary>
        public static void StopMonitoring()
        {
            _monitorTimer?.Stop();
            _monitorTimer = null;
        }
        
        public static long GetCurrentMemoryBytes()
        {
            using var proc = Process.GetCurrentProcess();
            return proc.WorkingSet64;
        }
        
        /// <summary>
        /// Obtém informações formatadas de memória
        /// </summary>
        public static string GetMemoryReport()
        {
            var current = GetCurrentMemoryBytes();
            var currentMB = current / (1024.0 * 1024.0);
            var peakMB = PeakMemoryBytes / (1024.0 * 1024.0);
            var uptime = Uptime;
            // GetCurrentProcess retorna um wrapper descartável. Reutilizar uma única
            // instância evita deixar handles de Process abertos a cada relatório.
            using var process = Process.GetCurrentProcess();
            
            return $"""
                === Memory Diagnostics Report ===
                Current: {currentMB:F1} MB
                Peak: {peakMB:F1} MB
                Uptime: {uptime:h\:mm\:ss}
                Navigations: {_navigationCount}
                Process ID: {Environment.ProcessId}
                Threads: {process.Threads.Count}
                Handles: {process.HandleCount}
                =================================
                """;
        }
        
        /// <summary>
        /// Registra uma navegação de página
        /// </summary>
        public static void TrackNavigation(string fromPage, string toPage)
        {
            _navigationCount++;
            var memBefore = GetCurrentMemoryBytes();
            
            // Log da navegação
            var msg = $"[NAVIGATION #{_navigationCount}] {fromPage} -> {toPage} | Mem: {memBefore / (1024.0 * 1024.0):F1}MB";
            System.Diagnostics.Debug.WriteLine(msg);
            KitLugia.Core.Logger.Log(msg);
            
            // Não forçar GC durante navegação: isso altera o cenário medido e pode
            // introduzir pausas. Crescimento de Working Set isolado não prova leak.
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000).ConfigureAwait(false);
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                var memAfter = process.WorkingSet64;
                var privateAfter = process.PrivateMemorySize64;
                var gc = GC.GetGCMemoryInfo();
                var deltaMB = (memAfter - memBefore) / (1024.0 * 1024.0);

                if (deltaMB > 5)
                {
                    var alert = $"[MEMORY OBSERVATION] Pós-navegação: Working Set mudou {deltaMB:+0.0;-0.0} MB; " +
                        $"Private Bytes {privateAfter / 1024.0 / 1024.0:F1} MB; " +
                        $"GC heap {gc.HeapSizeBytes / 1024.0 / 1024.0:F1} MB. Crescimento isolado não confirma leak.";
                    System.Diagnostics.Debug.WriteLine(alert);
                    KitLugia.Core.Logger.Log(alert);
                }
            });
        }
        
        /// <summary>
        /// Força coleta de lixo e retorna estatísticas
        /// </summary>
        public static (long Before, long After, long Freed) ForceGarbageCollection()
        {
            // API explícita de diagnóstico: reporta heap gerenciado, não Working Set.
            var before = GC.GetTotalMemory(false);

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true);

            var after = GC.GetTotalMemory(false);
            var freed = before - after;
            
            return (before, after, freed);
        }
        
        /// <summary>
        /// Indicador de crescimento do Working Set comparado ao baseline; não confirma leak.
        /// </summary>
        public static bool DetectLeak(long baselineBytes, double thresholdPercent = 50)
        {
            if (baselineBytes <= 0 || thresholdPercent < 0) return false;
            var current = GetCurrentMemoryBytes();
            var growthPercent = ((current - baselineBytes) / (double)baselineBytes) * 100;
            
            return growthPercent > thresholdPercent;
        }
    }
    
    /// <summary>
    /// Extensão para Pages implementarem IDisposable corretamente
    /// </summary>
    public interface IDisposablePage : IDisposable
    {
        void OnNavigatedFrom();
        void OnNavigatedTo();
    }
    
    /// <summary>
    /// Helper para gerenciar recursos de páginas
    /// </summary>
    public static class PageResourceHelper
    {
        /// <summary>
        /// Limpa recursos comuns de uma página WPF
        /// NOTA: Cada página deve implementar seu próprio cleanup no evento Unloaded
        /// </summary>
        public static void CleanupPageResources(Page page)
        {
            // Limpeza é feita via evento Unloaded em cada página
            // Este método é um placeholder para extensões futuras
            System.Diagnostics.Debug.WriteLine($"[PageResourceHelper] Navegação de {page?.GetType().Name}");
        }
    }
}
