using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KitLugia.Core
{
    /// <summary>
    /// Mede latência DPC/ISR e analisa performance do sistema em tempo real
    /// Similar ao LatencyMon mas integrado ao KitLugia
    /// </summary>
    public static class LatencyAnalyzer
    {
        #region Windows API Imports

        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceFrequency(out long lpFrequency);

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryTimerResolution(out uint MinimumResolution, out uint MaximumResolution, out uint CurrentResolution);

        [DllImport("ntdll.dll")]
        private static extern int NtPowerInformation(int InformationLevel, IntPtr InputBuffer, uint InputBufferLength, IntPtr OutputBuffer, uint OutputBufferLength);

        // SystemInformationClass usados (ntexapi.h / Geoff Chappell):
        //  2  = SystemPerformanceInformation          -> PageFaultCount (page faults do sistema)
        //  8  = SystemProcessorPerformanceInformation  -> DpcTime/InterruptTime reais por CPU (100ns)
        //  23 = SystemInterruptInformation             -> ContextSwitches / DpcCount por CPU
        private const int SystemPerformanceInformation = 2;
        private const int SystemProcessorPerformanceInformation = 8;
        private const int SystemInterruptInformation = 23;
        private const int SystemProcessorInformation = 11;

        /// <summary>Janela (ms) da amostragem de spikes de DPC/ISR (pior janela).</summary>
        private const int SpikeWindowMs = 250;

        /// <summary>
        /// SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION - 48 bytes por CPU.
        /// DpcTime/InterruptTime sao tempo ACUMULADO real, em unidades de 100ns.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessorPerformance
        {
            public long IdleTime;
            public long KernelTime;     // inclui idle
            public long UserTime;
            public long DpcTime;        // 100ns acumulados em DPC
            public long InterruptTime;  // 100ns acumulados em ISR
            public ulong InterruptCount;
        }

        /// <summary>
        /// SYSTEM_INTERRUPT_INFORMATION - 24 bytes por CPU. Campos usados:
        /// ContextSwitches (0x00), DpcCount (0x04) e TimeIncrement (0x0C).
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct InterruptInfo
        {
            public uint ContextSwitches;
            public uint DpcCount;
            public uint DpcRate;
            public uint TimeIncrement;   // 100ns entre ticks do timer
            public uint DpcBypassCount;
            public uint ApcBypassCount;
        }

        /// <summary>
        /// PROCESSOR_POWER_INFORMATION (24 bytes por CPU): velocidade ATUAL/MAXIMA do processador,
        /// lida via NtPowerInformation(SystemProcessorInformation) - mostra throttling real.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessorPower
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        #endregion

        #region Data Models

        /// <summary>
        /// Resultado de UMA medicao. Todo campo vem de fonte real do Windows -
        /// nao existe valor estimado, simulado ou randomico aqui.
        /// </summary>
        public class LatencyMeasurement
        {
            public DateTime Timestamp { get; set; }

            // --- Latencia de despertar: sonda real com QueryPerformanceCounter ---
            public double CurrentLatencyUs { get; set; }   // ultima amostra
            public double MinLatencyUs { get; set; }
            public double AvgLatencyUs { get; set; }       // media aparada (5% de cada ponta)
            public double P95LatencyUs { get; set; }
            public double MaxLatencyUs { get; set; }
            public double StdDevLatencyUs { get; set; }
            public int SampleCount { get; set; }

            // --- DPC/ISR reais (NtQuerySystemInformation) ---
            public double DpcTimeUs { get; set; }          // microssegundos de DPC por segundo de relogio
            public double IsrTimeUs { get; set; }          // microssegundos de ISR por segundo de relogio
            public double DpcPercent { get; set; }         // % do tempo total de CPU gasto em DPC
            public double IsrPercent { get; set; }         // % do tempo total de CPU gasto em ISR
            public double DpcsPerSec { get; set; }
            public double InterruptsPerSec { get; set; }
            public double ContextSwitchesPerSec { get; set; }

            // --- Sistema ---
            public double PageFaultsPerSec { get; set; }     // page faults/s do sistema (todas)
            public double HardPageFaultsPerSec { get; set; } // paginas lidas do DISCO p/ resolver hard faults
            public double MaxHardPageFaultsPerSec { get; set; }
            public double TimerResolutionMs { get; set; }    // resolucao ATUAL do timer do sistema
            public double TimerFinestMs { get; set; }        // menor espera possivel
            public double TimerCoarsestMs { get; set; }      // maior espera possivel

            // --- Percentis extras da sonda de despertar ---
            public double P50LatencyUs { get; set; }         // mediana
            public double P99LatencyUs { get; set; }

            // --- Pior janela (spike) de DPC/ISR: equivalente ao "highest reported" do LatencyMon ---
            public double WorstDpcWindowPercent { get; set; }
            public double WorstIsrWindowPercent { get; set; }
            public int SpikeWindowMs { get; set; }
            public int SpikeWindowCount { get; set; }

            public List<CpuLatencyInfo> Cpus { get; set; } = new();
            public List<string> Sources { get; set; } = new();
            public bool HasDpcData { get; set; }
        }

        /// <summary>Carga real de DPC/ISR por processador logico.</summary>
        public class CpuLatencyInfo
        {
            public int Index { get; set; }
            public double DpcPercent { get; set; }
            public double IsrPercent { get; set; }
            public double InterruptsPerSec { get; set; }
            public double CurrentMhz { get; set; }   // velocidade agora (NtPowerInformation)
            public double MaxMhz { get; set; }       // maxima suportada
        }

        public class SystemLatencyReport
        {
            public LatencyMeasurement Baseline { get; set; } = new();
            public LatencyMeasurement Optimized { get; set; } = new();
            public double ImprovementPercentage { get; set; }
            public string Recommendation { get; set; } = "";
            public Dictionary<string, string> SuggestedTweaks { get; set; } = new();
        }

        /// <summary>Snapshot cru dos contadores do kernel (antes/depois da medicao).</summary>
        private sealed class RawSnapshot
        {
            public ProcessorPerformance[] Cpus { get; set; } = Array.Empty<ProcessorPerformance>();
            public InterruptInfo[] Intr { get; set; } = Array.Empty<InterruptInfo>();
            public long PageFaults { get; set; } = -1;
            public bool HasPerf { get; set; }
            public bool HasIntr { get; set; }
        }

        #endregion

        #region Measurement Methods

        private static long _frequency;
        private static bool _hasFrequency;
        private const int MaxJitterSamples = 20000;

        static LatencyAnalyzer()
        {
            _hasFrequency = QueryPerformanceFrequency(out _frequency) && _frequency > 0;
        }

        /// <summary>
        /// A sonda nao guarda estado entre medicoes (tudo e local). Mantido publico de
        /// proposito: o limpador do Kit chama este metodo em vez de acessar campos
        /// privados por reflection (como fazia com _latencySamples/_driverStats).
        /// </summary>
        public static void ReleaseBuffers() { }

        /// <summary>
        /// Mede a latencia REAL do sistema em dois eixos:
        /// 1) latencia de despertar - sonda QPC com Thread.Sleep(1) em thread propria;
        /// 2) carga de DPC/ISR - contadores acumulados do kernel (NtQuerySystemInformation).
        /// Tambem le a resolucao atual do timer (NtQueryTimerResolution).
        /// </summary>
        public static async Task<LatencyMeasurement> MeasureLatencyAsync(int durationSeconds = 10, CancellationToken cancellationToken = default)
        {
            if (durationSeconds < 1) durationSeconds = 1;

            var measurement = new LatencyMeasurement { Timestamp = DateTime.Now };
            measurement.Sources.Add("Despertar: sonda QPC (QueryPerformanceCounter + Thread.Sleep(1))");

            var before = TakeSnapshot();
            var wall = Stopwatch.StartNew();

            // Amostrador paralelo: pior janela (spike) de DPC/ISR + hard page faults reais.
            using var spikeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var spikeTask = SampleSpikesAsync(durationSeconds, spikeCts.Token);

            var samples = await ProbeWakeLatencyAsync(durationSeconds, cancellationToken).ConfigureAwait(false);

            wall.Stop();
            spikeCts.Cancel();
            var spikes = await spikeTask.ConfigureAwait(false);
            var after = TakeSnapshot();

            FillJitterStats(measurement, samples);
            FillCounterStats(measurement, before, after, wall.Elapsed);
            FillSpikeStats(measurement, spikes);
            ReadCpuSpeeds(measurement);
            ReadTimerResolution(measurement);

            Logger.Log($"Latencia medida (real): despertar media={measurement.AvgLatencyUs:F1}us p95={measurement.P95LatencyUs:F1}us max={measurement.MaxLatencyUs:F1}us | " +
                       $"DPC={measurement.DpcPercent:F2}% ISR={measurement.IsrPercent:F2}% | timer={measurement.TimerResolutionMs:F3}ms | amostras={measurement.SampleCount}");

            return measurement;
        }

        /// <summary>
        /// Sonda de latencia de despertar: pede Sleep(1) e mede com QPC quanto o SO
        /// realmente levou para acordar a thread. Roda em thread dedicada com
        /// prioridade AboveNormal (nunca RealTime: poderia travar o sistema).
        /// </summary>
        private static Task<List<double>> ProbeWakeLatencyAsync(int seconds, CancellationToken cancellationToken)
        {
            var samples = new List<double>(4096);
            if (!_hasFrequency) return Task.FromResult(samples);
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<List<double>>(cancellationToken);

            // TaskCompletionSource em vez de Task.Run + thread.Join: a sonda roda em thread
            // dedicada e nenhuma thread do pool fica bloqueada esperando ela terminar.
            var tcs = new TaskCompletionSource<List<double>>(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; }
                catch { Logger.LogWarning("LatencyProbe", "Nao foi possivel elevar a prioridade da sonda"); }

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < seconds && !cancellationToken.IsCancellationRequested && samples.Count < MaxJitterSamples)
                {
                    QueryPerformanceCounter(out long start);
                    Thread.Sleep(1);
                    QueryPerformanceCounter(out long end);

                    double us = (end - start) * 1_000_000.0 / _frequency;
                    if (us > 0 && us < 5_000_000) samples.Add(us);
                }

                if (cancellationToken.IsCancellationRequested) tcs.TrySetCanceled(cancellationToken);
                else tcs.TrySetResult(samples);
            })
            { IsBackground = true, Name = "KitLugia.LatencyProbe" };

            thread.Start();
            return tcs.Task;
        }

        private static void FillJitterStats(LatencyMeasurement m, List<double> samples)
        {
            m.SampleCount = samples.Count;
            if (samples.Count == 0) return;

            m.MinLatencyUs = samples.Min();
            m.MaxLatencyUs = samples.Max();
            m.CurrentLatencyUs = samples[^1];

            var sorted = samples.OrderBy(x => x).ToList();
            m.P50LatencyUs = sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(sorted.Count * 0.50))];
            m.P95LatencyUs = sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(sorted.Count * 0.95))];
            m.P99LatencyUs = sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(sorted.Count * 0.99))];

            // Media aparada: descarta 5% de cada ponta (picos de agendamento do proprio Windows).
            int cut = (int)(sorted.Count * 0.05);
            var trimmed = sorted.Count > cut * 2 ? sorted.Skip(cut).Take(sorted.Count - cut * 2).ToList() : sorted;
            m.AvgLatencyUs = trimmed.Average();

            double mean = m.AvgLatencyUs;
            m.StdDevLatencyUs = Math.Sqrt(trimmed.Sum(v => (v - mean) * (v - mean)) / trimmed.Count);
        }

        private static void FillCounterStats(LatencyMeasurement m, RawSnapshot a, RawSnapshot b, TimeSpan wall)
        {
            double secs = wall.TotalSeconds;
            if (secs <= 1e-6) return;

            if (a.HasPerf && b.HasPerf && a.Cpus.Length > 0 && a.Cpus.Length == b.Cpus.Length)
            {
                int n = a.Cpus.Length;
                double dpcTicks = 0, isrTicks = 0, interrupts = 0;
                double cpuWallTicks = secs * 10_000_000.0;   // 1s = 10.000.000 unidades de 100ns por CPU
                var cpus = new List<CpuLatencyInfo>(n);

                for (int i = 0; i < n; i++)
                {
                    double dpc = Math.Max(0, b.Cpus[i].DpcTime - a.Cpus[i].DpcTime);
                    double isr = Math.Max(0, b.Cpus[i].InterruptTime - a.Cpus[i].InterruptTime);
                    double intr = Math.Max(0, (double)b.Cpus[i].InterruptCount - a.Cpus[i].InterruptCount);

                    dpcTicks += dpc;
                    isrTicks += isr;
                    interrupts += intr;

                    cpus.Add(new CpuLatencyInfo
                    {
                        Index = i,
                        DpcPercent = cpuWallTicks > 0 ? dpc / cpuWallTicks * 100.0 : 0,
                        IsrPercent = cpuWallTicks > 0 ? isr / cpuWallTicks * 100.0 : 0,
                        InterruptsPerSec = intr / secs
                    });
                }

                double totalWallTicks = cpuWallTicks * n;
                m.DpcPercent = totalWallTicks > 0 ? dpcTicks / totalWallTicks * 100.0 : 0;
                m.IsrPercent = totalWallTicks > 0 ? isrTicks / totalWallTicks * 100.0 : 0;
                m.DpcTimeUs = dpcTicks / 10.0 / secs;   // 100ns -> us, por segundo de relogio
                m.IsrTimeUs = isrTicks / 10.0 / secs;
                m.InterruptsPerSec = interrupts / secs;
                m.Cpus = cpus.OrderByDescending(c => c.DpcPercent + c.IsrPercent).ToList();
                m.HasDpcData = true;
                m.Sources.Add("DPC/ISR reais: NtQuerySystemInformation(SystemProcessorPerformanceInformation)");
            }

            if (a.HasIntr && b.HasIntr && a.Intr.Length > 0 && a.Intr.Length == b.Intr.Length)
            {
                double dpcCount = 0, ctx = 0;
                for (int i = 0; i < a.Intr.Length; i++)
                {
                    dpcCount += Math.Max(0, (double)b.Intr[i].DpcCount - a.Intr[i].DpcCount);
                    ctx += Math.Max(0, (double)b.Intr[i].ContextSwitches - a.Intr[i].ContextSwitches);
                }
                m.DpcsPerSec = dpcCount / secs;
                m.ContextSwitchesPerSec = ctx / secs;
                m.Sources.Add("DPCs/context switches: NtQuerySystemInformation(SystemInterruptInformation)");
            }

            if (a.PageFaults >= 0 && b.PageFaults >= a.PageFaults)
            {
                m.PageFaultsPerSec = (b.PageFaults - a.PageFaults) / secs;
                m.Sources.Add("Page faults: NtQuerySystemInformation(SystemPerformanceInformation)");
            }
        }

        /// <summary>Agregado do amostrador de spikes (pior janela + hard faults).</summary>
        private sealed class SpikeStats
        {
            public double WorstDpcPercent { get; set; }
            public double WorstIsrPercent { get; set; }
            public int Windows { get; set; }
            public double HardFaultSum { get; set; }
            public int HardFaultSamples { get; set; }
            public double HardFaultMax { get; set; }
        }

        /// <summary>
        /// Amostra os contadores de DPC/ISR a cada <see cref="SpikeWindowMs"/> ms durante a medicao para
        /// capturar a PIOR janela (spike) - o equivalente do "highest reported DPC/ISR execution time"
        /// do LatencyMon no nivel que da para medir sem driver proprio. Tambem le os hard page faults
        /// reais (Memory\Pages Input/sec = paginas lidas do disco para resolver falhas).
        /// </summary>
        private static async Task<SpikeStats> SampleSpikesAsync(int seconds, CancellationToken cancellationToken)
        {
            var stats = new SpikeStats();
            PerformanceCounter? hardFaults = null;
            try
            {
                try
                {
                    hardFaults = new PerformanceCounter("Memory", "Pages Input/sec");
                    hardFaults.NextValue(); // primeira leitura e sempre 0: serve so para armar o contador
                }
                catch (Exception ex)
                {
                    hardFaults?.Dispose();
                    hardFaults = null;
                    Logger.LogWarning("LatencyHardFaults", $"PerformanceCounter Pages Input/sec indisponivel: {ex.Message}");
                }

                var prev = TakeSnapshot();
                var sw = Stopwatch.StartNew();
                double prevMs = 0;
                while (!cancellationToken.IsCancellationRequested && sw.Elapsed.TotalSeconds < seconds)
                {
                    try { await Task.Delay(SpikeWindowMs, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    double nowMs = sw.Elapsed.TotalMilliseconds;
                    double winSec = (nowMs - prevMs) / 1000.0;
                    prevMs = nowMs;

                    var now = TakeSnapshot();
                    if (winSec > 0.05 && prev.HasPerf && now.HasPerf && prev.Cpus.Length > 0 && prev.Cpus.Length == now.Cpus.Length)
                    {
                        int n = prev.Cpus.Length;
                        double wallTicks = winSec * 10_000_000.0;
                        double dpc = 0, isr = 0;
                        for (int i = 0; i < n; i++)
                        {
                            dpc += Math.Max(0, now.Cpus[i].DpcTime - prev.Cpus[i].DpcTime);
                            isr += Math.Max(0, now.Cpus[i].InterruptTime - prev.Cpus[i].InterruptTime);
                        }
                        double dpcPct = wallTicks > 0 ? dpc / (wallTicks * n) * 100.0 : 0;
                        double isrPct = wallTicks > 0 ? isr / (wallTicks * n) * 100.0 : 0;
                        if (dpcPct > stats.WorstDpcPercent) stats.WorstDpcPercent = dpcPct;
                        if (isrPct > stats.WorstIsrPercent) stats.WorstIsrPercent = isrPct;
                        stats.Windows++;
                    }

                    if (hardFaults != null)
                    {
                        double v = hardFaults.NextValue();
                        stats.HardFaultSum += v;
                        stats.HardFaultSamples++;
                        if (v > stats.HardFaultMax) stats.HardFaultMax = v;
                    }

                    prev = now;
                }
            }
            catch (Exception ex) { Logger.LogWarning("LatencySpikes", ex.Message); }
            finally { hardFaults?.Dispose(); }

            return stats;
        }

        private static void FillSpikeStats(LatencyMeasurement m, SpikeStats s)
        {
            m.SpikeWindowMs = SpikeWindowMs;
            m.SpikeWindowCount = s.Windows;
            m.WorstDpcWindowPercent = s.WorstDpcPercent;
            m.WorstIsrWindowPercent = s.WorstIsrPercent;
            if (s.Windows > 0)
                m.Sources.Add($"Spikes de DPC/ISR: pior janela de {SpikeWindowMs}ms (NtQuerySystemInformation)");
            if (s.HardFaultSamples > 0)
            {
                m.HardPageFaultsPerSec = s.HardFaultSum / s.HardFaultSamples;
                m.MaxHardPageFaultsPerSec = s.HardFaultMax;
                m.Sources.Add("Hard page faults: PerformanceCounter(Memory\\Pages Input/sec)");
            }
        }

        private static void ReadCpuSpeeds(LatencyMeasurement m)
        {
            try
            {
                int cpus = Math.Max(1, Environment.ProcessorCount);
                int size = Marshal.SizeOf<ProcessorPower>();
                IntPtr buf = Marshal.AllocHGlobal(size * cpus);
                try
                {
                    if (NtPowerInformation(SystemProcessorInformation, IntPtr.Zero, 0, buf, (uint)(size * cpus)) == 0)
                    {
                        for (int i = 0; i < cpus; i++)
                        {
                            var info = Marshal.PtrToStructure<ProcessorPower>(IntPtr.Add(buf, i * size));
                            var cpu = m.Cpus.FirstOrDefault(c => c.Index == (int)info.Number);
                            if (cpu != null && info.MaxMhz > 0)
                            {
                                cpu.CurrentMhz = info.CurrentMhz;
                                cpu.MaxMhz = info.MaxMhz;
                            }
                        }
                        m.Sources.Add("Velocidade da CPU: NtPowerInformation(SystemProcessorInformation)");
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { Logger.LogWarning("LatencyCpuSpeed", ex.Message); }
        }

        private static void ReadTimerResolution(LatencyMeasurement m)
        {
            try
            {
                if (NtQueryTimerResolution(out uint min, out uint max, out uint cur) == 0)
                {
                    // Nomes da API sao invertidos em relacao a intuicao:
                    // MinimumResolution = maior espera (15.625ms tipico);
                    // MaximumResolution = menor espera (0.5ms tipico).
                    m.TimerCoarsestMs = min / 10000.0;
                    m.TimerFinestMs = max / 10000.0;
                    m.TimerResolutionMs = cur / 10000.0;
                    m.Sources.Add("Resolucao do timer: NtQueryTimerResolution");
                }
            }
            catch (Exception ex) { Logger.LogWarning("LatencyTimer", ex.Message); }
        }

        private static RawSnapshot TakeSnapshot()
        {
            var snap = new RawSnapshot();
            int cpus = Math.Max(1, Environment.ProcessorCount);

            try
            {
                int size = Marshal.SizeOf<ProcessorPerformance>();
                IntPtr buf = Marshal.AllocHGlobal(size * cpus);
                try
                {
                    if (NtQuerySystemInformation(SystemProcessorPerformanceInformation, buf, size * cpus, out int ret) == 0 && ret >= size)
                    {
                        int got = Math.Min(ret / size, cpus);
                        var arr = new ProcessorPerformance[got];
                        for (int i = 0; i < got; i++) arr[i] = Marshal.PtrToStructure<ProcessorPerformance>(IntPtr.Add(buf, i * size));
                        snap.Cpus = arr;
                        snap.HasPerf = got > 0;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { Logger.LogWarning("LatencyPerfInfo", ex.Message); }

            try
            {
                int size = Marshal.SizeOf<InterruptInfo>();
                IntPtr buf = Marshal.AllocHGlobal(size * cpus);
                try
                {
                    if (NtQuerySystemInformation(SystemInterruptInformation, buf, size * cpus, out int ret) == 0 && ret >= size)
                    {
                        int got = Math.Min(ret / size, cpus);
                        var arr = new InterruptInfo[got];
                        for (int i = 0; i < got; i++) arr[i] = Marshal.PtrToStructure<InterruptInfo>(IntPtr.Add(buf, i * size));
                        snap.Intr = arr;
                        snap.HasIntr = got > 0;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { Logger.LogWarning("LatencyIntrInfo", ex.Message); }

            try
            {
                // SYSTEM_PERFORMANCE_INFORMATION: PageFaultCount fica no offset 60
                // (4 LARGE_INTEGER + 7 ULONG antes dele) e e um contador de 32 bits.
                IntPtr buf = Marshal.AllocHGlobal(512);
                try
                {
                    if (NtQuerySystemInformation(SystemPerformanceInformation, buf, 512, out int ret) == 0 && ret >= 64)
                        snap.PageFaults = Marshal.ReadInt32(IntPtr.Add(buf, 60)) & 0xFFFFFFFFL;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { Logger.LogWarning("LatencyPageFaults", ex.Message); }

            return snap;
        }

        #endregion

        #region Analysis & Recommendations

        public static async Task<SystemLatencyReport> GenerateOptimizationReportAsync(CancellationToken cancellationToken = default)
        {
            var report = new SystemLatencyReport();

            Logger.Log("Iniciando análise de latência do sistema...");

            // Mede baseline (estado atual)
            report.Baseline = await MeasureLatencyAsync(10, cancellationToken);

            // Analisa hardware para recomendações
            var hardwareProfile = AnalyzeHardware();
            
            // Gera recomendações personalizadas
            report.SuggestedTweaks = GenerateTweakRecommendations(report.Baseline, hardwareProfile);
            report.Recommendation = GenerateRecommendationText(report.Baseline, hardwareProfile);

            Logger.Log($"Analise completa (real). Despertar medio: {report.Baseline.AvgLatencyUs:F2}us | DPC: {report.Baseline.DpcPercent:F2}% | ISR: {report.Baseline.IsrPercent:F2}% | timer: {report.Baseline.TimerResolutionMs:F2}ms");

            return report;
        }

        private static HardwareProfile AnalyzeHardware()
        {
            var profile = new HardwareProfile();

            try
            {
                // Detecta CPU
                using (var searcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores FROM Win32_Processor"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            profile.CpuName = obj["Name"]?.ToString() ?? "Unknown";
                            profile.CpuCores = Convert.ToInt32(obj["NumberOfCores"]);
                            break;
                        }
                    }
                }

                // Detecta GPU
                using (var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string gpuName = obj["Name"]?.ToString() ?? "Unknown";
                            if (SystemTweaks.IsVirtualDisplayAdapter(gpuName, null)) continue;
                            if (profile.GpuName == null)
                            {
                                profile.GpuName = gpuName;
                                profile.HasNvidia = gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                                profile.HasAmd = gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || 
                                               gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
                                profile.HasIntel = gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase);
                            }
                        }
                    }
                }

                // Detecta RAM
                using (var searcher = new ManagementObjectSearcher("SELECT Capacity FROM Win32_PhysicalMemory"))
                using (var results = searcher.Get())
                {
                    ulong totalRam = 0;
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            totalRam += Convert.ToUInt64(obj["Capacity"]);
                        }
                    }
                    profile.TotalRamGB = (int)(totalRam / (1024 * 1024 * 1024));
                }

                // Detecta versão do Windows
                try
                {
                    profile.WindowsVersion = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", "Unknown")?.ToString() ?? "Unknown";
                }
                catch
                {
                    profile.WindowsVersion = "Unknown";
                }
                // Windows 11 = build 22000+. API atual (OperatingSystem.*) em vez de
                // ler Environment.OSVersion e comparar build a mao.
                profile.IsWindows11 = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

                Logger.Log($"Hardware detectado: {profile.CpuName}, {profile.GpuName}, {profile.TotalRamGB}GB RAM");
            }
            catch (Exception ex)
            {
                Logger.LogError("AnalyzeHardware", ex.Message);
            }

            return profile;
        }

        private static Dictionary<string, string> GenerateTweakRecommendations(LatencyMeasurement baseline, HardwareProfile hardware)
        {
            var tweaks = new Dictionary<string, string>();

            // Não sugerir gravações genéricas em timer coalescing, SystemResponsiveness
            // ou GlobalTimerResolutionRequests: não são um mecanismo universal de
            // latência e podem não ter efeito no processo/jogo alvo.
            if (hardware.CpuCores >= 6 && baseline.SampleCount >= 20)
                tweaks["CoreParking"] = "TEST_AC_100";

            if (baseline.DpcPercent >= 0.5 || baseline.IsrPercent >= 0.5)
                tweaks["DriverAnalysis"] = "ETW";

            return tweaks;
        }

        private static string GenerateRecommendationText(LatencyMeasurement baseline, HardwareProfile hardware)
        {
            var rec = new List<string>();
            double wakeMs = baseline.AvgLatencyUs / 1000.0;

            if (!baseline.HasDpcData)
                rec.Add("⚠️ Nao foi possivel ler os contadores de DPC/ISR do kernel - parte da analise ficou indisponivel.");

            // O numero que domina a responsividade e a quantizacao do timer.
            if (baseline.TimerResolutionMs >= 15.0)
            {
                rec.Add($"ℹ️ Resolução atual do timer: {baseline.TimerResolutionMs:F2} ms. A sonda Sleep(1) pode acordar no próximo tick (~{wakeMs:F2} ms); isso descreve o despertar desta thread, não o input lag do jogo.");
                rec.Add($"💡 timeBeginPeriod é uma solicitação por processo desde Windows 10 2004. O jogo precisa solicitar a resolução de que necessita e o Windows precisa honrar esse pedido; uma chave global de Registro não substitui isso.");
            }
            else if (baseline.TimerResolutionMs > 1.0)
            {
                rec.Add($"🟡 Timer em {baseline.TimerResolutionMs:F2} ms (alguem ja pediu alta resolucao no sistema). Despertar medido: {wakeMs:F2} ms.");
            }
            else
            {
                rec.Add($"✅ Timer em {baseline.TimerResolutionMs:F2} ms e despertar em {wakeMs:F2} ms - responsividade excelente.");
            }

            if (baseline.DpcPercent >= 1.0)
                rec.Add($"⚠️ DPC consumindo {baseline.DpcPercent:F2}% da CPU ({baseline.DpcTimeUs:F0} us/s com {baseline.InterruptsPerSec:F0} interrupcoes/s): driver de dispositivo pesado no caminho. Atualize GPU/chipset/rede.");
            else if (baseline.DpcPercent > 0.25)
                rec.Add($"ℹ️ DPC em {baseline.DpcPercent:F2}% da CPU - normal, mas vale acompanhar.");

            if (baseline.Cpus.Count > 0)
            {
                var worst = baseline.Cpus[0];
                if (worst.DpcPercent + worst.IsrPercent > 1.0)
                    rec.Add($"⚠️ CPU #{worst.Index} concentra a maior carga (DPC {worst.DpcPercent:F2}% + ISR {worst.IsrPercent:F2}%) - interrupcoes presas em um unico core.");
            }

            if (baseline.HardPageFaultsPerSec > 50)
                rec.Add($"⚠️ Hard page faults: {baseline.HardPageFaultsPerSec:F0}/s (pico {baseline.MaxHardPageFaultsPerSec:F0}/s) - falhas que vao AO DISCO adicionam latencia real; considere mais RAM ou aliviar o disco.");
            if (baseline.WorstDpcWindowPercent >= 2.0 || baseline.WorstIsrWindowPercent >= 2.0)
                rec.Add($"⚠️ Pico de DPC {baseline.WorstDpcWindowPercent:F1}% / ISR {baseline.WorstIsrWindowPercent:F1}% em janela de {baseline.SpikeWindowMs}ms - um driver travou o core por um instante (spike).");

            if (baseline.SampleCount < 20)
                rec.Add("ℹ️ Poucas amostras de despertar - rode a analise novamente fora de um jogo/compilacao.");

            if (hardware.TotalRamGB > 0 && hardware.TotalRamGB < 16)
                rec.Add("💡 RAM abaixo de 16 GB - evite desativar paging.");

            return string.Join("\n", rec);
        }

        #endregion

        #region Profile Classes

        private class HardwareProfile
        {
            public string CpuName { get; set; } = "";
            public int CpuCores { get; set; }
            public string GpuName { get; set; } = "";
            public bool HasNvidia { get; set; }
            public bool HasAmd { get; set; }
            public bool HasIntel { get; set; }
            public int TotalRamGB { get; set; }
            public string WindowsVersion { get; set; } = "";
            public bool IsWindows11 { get; set; }
        }

        #endregion

        #region Auto-Optimization

        public static async Task<(bool Success, string Message, LatencyMeasurement After)> AutoOptimizeAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                // Mantém um único caminho de aplicação: teste A/B real, reversível
                // e limitado ao Core Parking AC. Não aplica valores de registro
                // especulativos nem contabiliza chamadas que engoliram exceções.
                var result = await RunIntelligentBenchmarkAsync(null, cancellationToken).ConfigureAwait(false);
                return (result.Success, result.Report, result.Best.Measurement);
            }
            catch (Exception ex)
            {
                Logger.LogError("AutoOptimize", ex.Message);
                return (false, $"Erro na otimização automática: {ex.Message}", new LatencyMeasurement());
            }
        }

        #endregion

        #region Intelligent Benchmark

        public class BenchmarkProfile
        {
            public string Name { get; set; } = "";
            public string Description { get; set; } = "";
        }

        public class BenchmarkResult
        {
            public BenchmarkProfile Profile { get; set; } = new();
            public LatencyMeasurement Measurement { get; set; } = new();
            public double Score { get; set; }
            public bool IsStable { get; set; }
        }

        public static async Task<(bool Success, List<BenchmarkResult> Results, BenchmarkResult Best, string Report)> RunIntelligentBenchmarkAsync(
            IProgress<string>? progress = null, 
            CancellationToken cancellationToken = default)
        {
            var results = new List<BenchmarkResult>();
            bool adjustmentApplied = false;
            bool keepAdjustment = false;
            string adjustmentMessage = "";
            try
            {
                progress?.Report("Medindo o estado atual: despertar do scheduler, DPC/ISR e timer...");
                var baseline = await MeasureLatencyAsync(8, cancellationToken).ConfigureAwait(false);
                var baselineResult = CreateBenchmarkResult("ATUAL", "Configuração original do plano de energia", baseline);
                results.Add(baselineResult);

                progress?.Report($"Estado atual: despertar {baseline.AvgLatencyUs / 1000.0:F2} ms | DPC {baseline.DpcPercent:F2}% | ISR {baseline.IsrPercent:F2}%.");

                bool canApply = GamingLatencyPowerProfile.TryApplyAcLowLatency(out adjustmentApplied, out adjustmentMessage);
                if (canApply && adjustmentApplied)
                {
                    try
                    {
                        progress?.Report("Teste A/B: Core Parking mínimo AC em 100% (valor original salvo para reversão)...");
                        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                        var candidate = await MeasureLatencyAsync(8, cancellationToken).ConfigureAwait(false);
                        var candidateResult = CreateBenchmarkResult("CORE PARKING AC 100%", "Todos os núcleos disponíveis no plano AC", candidate);
                        results.Add(candidateResult);

                        bool countersAcceptable = !baseline.HasDpcData ||
                            (candidate.HasDpcData &&
                             candidate.DpcPercent <= baseline.DpcPercent + 0.25 &&
                             candidate.IsrPercent <= baseline.IsrPercent + 0.25);
                        bool measurableGain = baseline.SampleCount >= 20 && candidate.SampleCount >= 20 &&
                            baseline.AvgLatencyUs > 0 &&
                            candidate.AvgLatencyUs <= baseline.AvgLatencyUs * 0.97 &&
                            (baseline.P95LatencyUs <= 0 || candidate.P95LatencyUs <= baseline.P95LatencyUs * 1.03) &&
                            countersAcceptable;

                        if (measurableGain)
                        {
                            keepAdjustment = true;
                            adjustmentMessage = $"Ajuste mantido: despertar médio melhorou de {baseline.AvgLatencyUs / 1000.0:F2} ms para {candidate.AvgLatencyUs / 1000.0:F2} ms, sem regressão relevante nos contadores DPC/ISR. O backup permite reverter.";
                        }
                        else
                        {
                            adjustmentMessage = "O teste não demonstrou ganho consistente (média/P95/DPC/ISR). O Kit restaurou automaticamente o valor original do plano de energia.";
                        }
                    }
                    finally
                    {
                        if (!keepAdjustment)
                        {
                            bool restored = GamingLatencyPowerProfile.TryRestore(out string restoreMessage);
                            if (!restored) adjustmentMessage += " ATENÇÃO: " + restoreMessage;
                        }
                    }
                }
                else if (!canApply)
                {
                    adjustmentMessage = string.IsNullOrWhiteSpace(adjustmentMessage)
                        ? "Nenhum ajuste automático foi aplicado."
                        : adjustmentMessage;
                }
                else
                {
                    adjustmentMessage = string.IsNullOrWhiteSpace(adjustmentMessage)
                        ? "Core Parking AC já está em 100%; nenhum ajuste adicional foi necessário."
                        : adjustmentMessage;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var best = keepAdjustment && results.Count > 1 ? results[1] : baselineResult;
                var report = GenerateMeasuredAdjustmentReport(baseline, results.Count > 1 ? results[1].Measurement : null,
                    keepAdjustment, adjustmentMessage);
                progress?.Report(keepAdjustment ? "Ajuste validado e mantido." : "Análise concluída; nenhuma alteração sem ganho foi mantida.");
                Logger.Log($"Latency A/B concluído: mantido={keepAdjustment}; baseline={baseline.AvgLatencyUs:F1}us; candidate={(results.Count > 1 ? results[1].Measurement.AvgLatencyUs : 0):F1}us.");
                return (true, results, best, report);
            }
            catch (Exception ex)
            {
                Logger.LogError("RunIntelligentBenchmark", ex.Message);
                if (adjustmentApplied && !keepAdjustment)
                    GamingLatencyPowerProfile.TryRestore(out _);
                return (false, results, new BenchmarkResult(), $"Erro no benchmark: {ex.Message}");
            }
        }

        private static BenchmarkResult CreateBenchmarkResult(string name, string description, LatencyMeasurement measurement)
        {
            double score = measurement.AvgLatencyUs > 0 ? 1_000_000.0 / measurement.AvgLatencyUs : 0;
            bool stable = measurement.SampleCount >= 20 && measurement.AvgLatencyUs > 0 &&
                          measurement.StdDevLatencyUs / measurement.AvgLatencyUs < 1.0;
            return new BenchmarkResult
            {
                Profile = new BenchmarkProfile { Name = name, Description = description },
                Measurement = measurement,
                Score = score,
                IsStable = stable
            };
        }

        private static string GenerateMeasuredAdjustmentReport(
            LatencyMeasurement baseline,
            LatencyMeasurement? candidate,
            bool kept,
            string adjustmentMessage)
        {
            var sb = new System.Text.StringBuilder(2048);
            sb.AppendLine("ANÁLISE REAL — DESPERTAR DO SCHEDULER E DPC/ISR");
            sb.AppendLine("A sonda QPC + Sleep(1) mede tempo de despertar de uma thread; não é medição de ping, áudio ou latência física do mouse.");
            sb.AppendLine();
            sb.AppendLine($"Estado inicial: média {baseline.AvgLatencyUs / 1000.0:F2} ms | P95 {baseline.P95LatencyUs / 1000.0:F2} ms | máximo {baseline.MaxLatencyUs / 1000.0:F2} ms | amostras {baseline.SampleCount}");
            sb.AppendLine($"DPC {baseline.DpcPercent:F2}% | ISR {baseline.IsrPercent:F2}% | timer {baseline.TimerResolutionMs:F3} ms");
            if (candidate != null)
            {
                sb.AppendLine();
                sb.AppendLine($"Teste Core Parking AC 100%: média {candidate.AvgLatencyUs / 1000.0:F2} ms | P95 {candidate.P95LatencyUs / 1000.0:F2} ms | máximo {candidate.MaxLatencyUs / 1000.0:F2} ms");
                sb.AppendLine($"DPC {candidate.DpcPercent:F2}% | ISR {candidate.IsrPercent:F2}% | timer {candidate.TimerResolutionMs:F3} ms");
            }
            sb.AppendLine();
            sb.AppendLine(kept ? "AJUSTE APLICADO E VALIDADO" : "NENHUM AJUSTE SEM GANHO FOI MANTIDO");
            sb.AppendLine(adjustmentMessage);
            sb.AppendLine();
            sb.AppendLine("O ajuste só altera Core Parking mínimo no plano AC ativo. O perfil DC/bateria e os pedidos de timer de outros processos não são alterados.");
            sb.AppendLine("Para desfazer um ajuste mantido, use REVERTER AJUSTE TESTADO. DPC/ISR altos exigem identificar o driver causador (DRIVERS ETW) e corrigir/atualizar esse driver; não existe chave universal que elimine essa latência.");
            return sb.ToString();
        }

        #endregion
    }
}
