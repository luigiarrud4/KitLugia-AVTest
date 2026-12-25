using System.Diagnostics;

namespace KitLugia.Core.TaskManager
{
    /// <summary>
    /// Leitura agregada do disco (contadores de desempenho PhysicalDisk/_Total).
    /// Usada pelo card "Disco por processo" do Monitor de RAM. Reutiliza as
    /// instancias de PerformanceCounter para nao pagar o custo de init a cada tick.
    /// </summary>
    public static class DiskMetrics
    {
        public readonly record struct DiskSample(double BusyPercent, double LatencyMs, double BytesPerSec);

        private static PerformanceCounter? _busy;
        private static PerformanceCounter? _latency;
        private static PerformanceCounter? _bytes;
        private static readonly object _sync = new();

        public static DiskSample Read()
        {
            lock (_sync)
            {
                try
                {
                    _busy ??= new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total");
                    _latency ??= new PerformanceCounter("PhysicalDisk", "Avg. Disk sec/Transfer", "_Total");
                    _bytes ??= new PerformanceCounter("PhysicalDisk", "Disk Bytes/sec", "_Total");

                    double busy = _busy.NextValue();
                    if (double.IsNaN(busy) || double.IsInfinity(busy) || busy < 0) busy = 0;
                    double latency = _latency.NextValue() * 1000.0; // segundos -> ms
                    if (double.IsNaN(latency) || double.IsInfinity(latency) || latency < 0) latency = 0;
                    double bytes = _bytes.NextValue();
                    if (double.IsNaN(bytes) || double.IsInfinity(bytes) || bytes < 0) bytes = 0;

                    return new DiskSample(System.Math.Min(100, busy), latency, bytes);
                }
                catch
                {
                    return new DiskSample(0, 0, 0);
                }
            }
        }
    }
}
