using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KitLugia.Core.TaskManager
{
    /// <summary>
    /// Proteção de disco (I/O Guard): detecta processos que estão saturando o disco
    /// (ex.: Windows Search num NVMe) e limita o uso deles a um teto percentual
    /// (padrão 50%) usando ciclos de suspender/retomar (duty-cycle), além de baixar
    /// a prioridade de I/O para "Muito Baixa" enquanto o limite está ativo.
    ///
    /// Por que não usar SetIoRateControlInformationJobObject? A Microsoft documenta
    /// que essa API (limite duro de I/O por job object) NÃO é suportada a partir do
    /// Windows 10 1607 (inclui Windows 11). As alternativas são: prioridade de I/O
    /// via NtSetInformationProcess (ProcessIoPriority) e o duty-cycle de suspensão
    /// (a mesma técnica de "hard throttling" usada por ferramentas como Process Lasso).
    ///
    /// O serviço é opt-in: só roda quando habilitado nas Configurações.
    /// </summary>
    public static class DiskIoGuard
    {
        #region Win32

        private const uint PROCESS_SUSPEND_RESUME = 0x0800;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint PROCESS_SET_INFORMATION = 0x0200;
        private const int ProcessIoPriority = 33; // ULONG (0=VeryLow .. 3=High)

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr processHandle);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr processHandle);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationProcess(IntPtr processHandle, int processInformationClass, ref int processInformation, int processInformationLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, out int processInformation, int processInformationLength, out int returnLength);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        #endregion

        private sealed class ThrottleState
        {
            public int Pid;
            public string Name = "";
            public DateTime LastSeenAbove;
            public bool Suspended;
            public int OriginalIoPriority = 2;
            public bool PriorityChanged;
            public bool Manual; // limite pedido pelo usuario (nao e' liberado pelo sampler)
            public bool FromConfig; // veio de um limite salvo por processo (DiskLimitStore)
            public int PercentOverride; // 0 = usa o teto global
            public int SessionId = 1; // 0 = servico/sessao do sistema: nunca suspender
        }

        private static readonly object _sync = new();
        private static readonly Dictionary<int, ThrottleState> _throttled = new();
        private static CancellationTokenSource? _cts;
        private static Task? _loop;
        private static volatile bool _enabled;
        private static volatile int _maxPercent = 50;
        private static volatile int _diskBusyThreshold = 85;
        private static long _minProcessBytesPerSec = 30L * 1024 * 1024; // 30 MB/s
        private static PerformanceCounter? _diskBusyCounter;
        private static DateTime _lastSample = DateTime.MinValue;
        private static DateTime _lastConfigSync = DateTime.MinValue;
        private static DateTime _lastBusyCheck = DateTime.MinValue;
        private static double _lastDiskBusy = 0;
        private static readonly HashSet<int> _samplePids = new();
        private static string _lastAction = "";

        // Nomes que nunca devem ser suspensos (processos críticos do Windows/Kit).
        private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "System", "Idle", "Registry", "Memory Compression", "Secure System",
            "smss", "csrss", "wininit", "services", "lsass", "lsaiso", "winlogon",
            "fontdrvhost", "dwm", "audiodg", "svchost", "explorer", "MSMpEng",
            "NisSrv", "SecurityHealthService", "KitLugia", "KitLugia.GUI", "Taskmgr",
            "SearchUI", "SearchIndexer", "SearchHost", "SearchProtocolHost", "SearchFilterHost", "WSearch"
        };

        private static bool IsNoSuspendProcess(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            if (ProtectedNames.Contains(name)) return true;
            // Servicos de indexacao/pesquisa do Windows: suspender trava Explorer/Task Manager.
            return name.StartsWith("search", StringComparison.OrdinalIgnoreCase)
                || name.Equals("wsearch", StringComparison.OrdinalIgnoreCase)
                || name.Equals("sppsvc", StringComparison.OrdinalIgnoreCase);
        }

        public static bool Enabled => _enabled;
        public static int MaxPercent => _maxPercent;
        public static string LastAction { get { lock (_sync) return _lastAction; } }
        public static int ThrottledCount { get { lock (_sync) return _throttled.Count; } }

        /// <summary>Liga/desliga o guardião e atualiza o teto. Idempotente.</summary>
        public static void Configure(bool enabled, int maxPercent)
        {
            _maxPercent = Math.Clamp(maxPercent, 10, 90);
            _enabled = enabled;
            if (enabled || HasAnyThrottled())
                EnsureLoopStarted();
            else
                ReleaseAllAuto();
        }

        /// <summary>True se o PID esta limitado (manual ou automatico) neste momento.</summary>
        public static bool IsThrottled(int pid) { lock (_sync) return _throttled.ContainsKey(pid); }

        /// <summary>True se o PID foi limitado manualmente pelo usuario.</summary>
        public static bool IsManualThrottled(int pid) { lock (_sync) return _throttled.TryGetValue(pid, out var st) && st.Manual; }

        /// <summary>Limita um processo especifico pelo teto atual (duty-cycle + prioridade de I/O baixa).</summary>
        public static bool ThrottleManually(int pid, string name, int percent = 0)
        {
            if (pid <= 4) return false;
            int pct = percent > 0 ? Math.Clamp(percent, 10, 90) : _maxPercent;
            lock (_sync)
            {
                if (_throttled.TryGetValue(pid, out var existing))
                {
                    existing.Manual = true;
                    existing.PercentOverride = pct;
                    existing.LastSeenAbove = DateTime.UtcNow;
                }
                else
                {
                    var st = new ThrottleState { Pid = pid, Name = name, LastSeenAbove = DateTime.UtcNow, Manual = true, PercentOverride = pct };
                    try { using var pr = Process.GetProcessById(pid); st.SessionId = pr.SessionId; } catch { }
                    st.OriginalIoPriority = QueryIoPriority(pid);
                    ApplyIoPriority(pid, 0);
                    st.PriorityChanged = true;
                    _throttled[pid] = st;
                }
                _lastAction = $"{name}: limitado manualmente a {pct}%";
            }
            EnsureLoopStarted();
            Logger.Log($"[DISK-GUARD] Limitacao manual de {name} ({pid}) a {pct}%");
            return true;
        }

        // ── Limites por processo salvos (DiskLimitStore) ─────────────────────
        private static List<(string Name, int Percent)> _configured = new();

        /// <summary>Define os processos com limite salvo (nome + percentual) e aplica aos que ja rodam.</summary>
        public static void SetConfiguredProcesses(IEnumerable<(string Name, int Percent)> configs)
        {
            lock (_sync)
            {
                _configured = configs?.Where(c => !string.IsNullOrWhiteSpace(c.Name)).ToList() ?? new();
            }
            SyncConfiguredProcesses();
            if (HasAnyThrottled() || _configured.Count > 0) EnsureLoopStarted();
        }

        /// <summary>Aplica os configurados aos PIDs existentes e libera os que sairam da lista.</summary>
        private static void SyncConfiguredProcesses()
        {
            try
            {
                List<(string Name, int Percent)> cfgs;
                lock (_sync) cfgs = _configured.ToList();
                var wantedNames = new HashSet<string>(cfgs.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

                // 1) libera limites vindos de config que nao existem mais
                lock (_sync)
                {
                    foreach (var kv in _throttled.Where(kv => kv.Value.FromConfig && !wantedNames.Contains(kv.Value.Name)).ToList())
                        ReleaseOne(kv.Key);
                }

                // 2) aplica aos PIDs rodando de cada processo configurado
                foreach (var (name, percent) in cfgs)
                {
                    try
                    {
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try
                            {
                                if (p.Id <= 4) continue;
                                lock (_sync)
                                {
                                    if (!_throttled.ContainsKey(p.Id))
                                    {
                                        var st = new ThrottleState
                                        {
                                            Pid = p.Id, Name = name, LastSeenAbove = DateTime.UtcNow,
                                            Manual = true, FromConfig = true,
                                            PercentOverride = Math.Clamp(percent, 10, 90)
                                        };
                                        st.OriginalIoPriority = QueryIoPriority(p.Id);
                                        try { st.SessionId = p.SessionId; } catch { }
                                        ApplyIoPriority(p.Id, 0);
                                        st.PriorityChanged = true;
                                        _throttled[p.Id] = st;
                                        Logger.Log($"[DISK-GUARD] Limite configurado: {name} ({p.Id}) a {st.PercentOverride}%");
                                    }
                                    else if (_throttled[p.Id].FromConfig)
                                    {
                                        _throttled[p.Id].PercentOverride = Math.Clamp(percent, 10, 90);
                                    }
                                }
                            }
                            catch { }
                            finally { try { p.Dispose(); } catch { } }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Logger.LogWarning("DiskIoGuard", ex.Message); }
        }

        /// <summary>Libera um processo limitado manualmente.</summary>
        public static void ReleaseManual(int pid)
        {
            lock (_sync)
            {
                if (_throttled.TryGetValue(pid, out var st) && st.Manual)
                {
                    // Liberacao explicita: deixa de ser "configurado" para o Sync nao reaplicar.
                    st.FromConfig = false;
                    st.Manual = false;
                    ReleaseOne(pid);
                }
            }
        }

        /// <summary>Libera e remove qualquer limite de um processo pelo nome (usado ao remover config).</summary>
        public static void ReleaseByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (_sync)
            {
                foreach (var kv in _throttled.Where(kv => kv.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    kv.Value.FromConfig = false;
                    kv.Value.Manual = false;
                    ReleaseOne(kv.Key);
                }
            }
        }

        public static void Stop()
        {
            _enabled = false;
            try { _cts?.Cancel(); } catch { }
            _cts = null;
            _loop = null;
            lock (_sync) _configured = new();
            ReleaseAllThrottles();
        }

        private static void EnsureLoopStarted()
        {
            lock (_sync)
            {
                if (_loop != null && !_loop.IsCompleted) return;
                _cts = new CancellationTokenSource();
                CancellationToken cancel = _cts.Token;
                _loop = Task.Factory.StartNew(() => Loop(cancel), cancel,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }

        private static void Loop(CancellationToken cancel)
        {
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    bool anyThrottled = HasAnyThrottled();
                    bool hasConfig = false;
                    lock (_sync) hasConfig = _configured.Count > 0;
                    if (!_enabled && !anyThrottled && !hasConfig)
                    {
                        Thread.Sleep(300);
                        continue;
                    }

                    if (hasConfig && (DateTime.UtcNow - _lastConfigSync) >= TimeSpan.FromSeconds(3))
                    {
                        _lastConfigSync = DateTime.UtcNow;
                        SyncConfiguredProcesses();
                        anyThrottled = HasAnyThrottled();
                    }

                    if (_enabled)
                    {
                        bool sampleNow = (DateTime.UtcNow - _lastSample) >= TimeSpan.FromSeconds(1);
                        if (sampleNow)
                        {
                            _lastSample = DateTime.UtcNow;
                            SampleAndDecide();
                        }
                    }

                    // Suspensao (duty-cycle) so quando o disco esta realmente saturado.
                    // Com o disco calmo o processo fica apenas com I/O em prioridade baixa,
                    // sem pausar servicos (ex.: SearchIndexer), o que podia travar o sistema.
                    if ((DateTime.UtcNow - _lastBusyCheck) >= TimeSpan.FromSeconds(1))
                    {
                        _lastBusyCheck = DateTime.UtcNow;
                        try { _lastDiskBusy = KitLugia.Core.TaskManager.DiskMetrics.Read().BusyPercent; }
                        catch { _lastDiskBusy = 0; }
                    }
                    bool canSuspend = _lastDiskBusy >= _diskBusyThreshold;

                    // Duty-cycle por processo: cada um respeita seu proprio percentual
                    // (global ou configurado). Célula de 200 ms.
                    const int cycleMs = 200;
                    List<ThrottleState> snapshot;
                    lock (_sync) snapshot = _throttled.Values.ToList();
                    bool any = false;
                    foreach (var st in snapshot)
                    {
                        if (!canSuspend || st.SessionId == 0 || IsNoSuspendProcess(st.Name)) continue;
                        int pct = st.PercentOverride > 0 ? st.PercentOverride : _maxPercent;
                        pct = Math.Clamp(pct, 10, 100);
                        if (pct >= 100) continue;
                        int allowedMs = Math.Max(20, (int)Math.Round(cycleMs * (pct / 100.0)));
                        int suspendMs = Math.Max(0, cycleMs - allowedMs);

                        IntPtr h = OpenProcess(PROCESS_SUSPEND_RESUME | PROCESS_QUERY_LIMITED_INFORMATION, false, st.Pid);
                        if (h == IntPtr.Zero) continue;
                        bool suspended = false;
                        try
                        {
                            if (NtSuspendProcess(h) == 0)
                            {
                                suspended = true;
                                st.Suspended = true;
                                any = true;
                                if (suspendMs > 0) Thread.Sleep(suspendMs);
                                NtResumeProcess(h);
                                st.Suspended = false;
                                Thread.Sleep(allowedMs);
                            }
                        }
                        finally
                        {
                            if (st.Suspended)
                            {
                                try { NtResumeProcess(h); } catch { }
                                st.Suspended = false;
                            }
                            CloseHandle(h);
                        }
                    }
                    if (!any) Thread.Sleep(150);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Log($"[DISK-GUARD] loop: {ex.Message}"); }
            finally { ReleaseAllThrottles(); }
        }

        private static void SampleAndDecide()
        {
            try
            {
                // 1) Disco ocupado? (% Disk Time, _Total). Se o contador falhar, usa a
                // soma das taxas dos processos como aproximação.
                double busy = -1;
                try
                {
                    _diskBusyCounter ??= new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total");
                    busy = _diskBusyCounter.NextValue();
                }
                catch { _diskBusyCounter = null; }

                bool diskSaturated = busy < 0 || busy >= _diskBusyThreshold;
                if (!diskSaturated)
                {
                    // Disco folgado: libera apenas os limites automaticos.
                    ReleaseAllAuto();
                    return;
                }

                // 2) Processos acima do limite de taxa (MB/s).
                uint fgPid = 0;
                try { GetWindowThreadProcessId(GetForegroundWindow(), out fgPid); } catch { }
                var rates = new List<(int Pid, string Name, double BytesPerSec)>();
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        if (proc.Id <= 4 || (uint)proc.Id == fgPid) continue;
                        if (ProtectedNames.Contains(proc.ProcessName)) continue;
                        var io = ProcessIoHelper.SampleProcessIo(proc.Id);
                        double rate = io.ReadBytesPerSec + io.WriteBytesPerSec;
                        if (rate >= _minProcessBytesPerSec)
                            rates.Add((proc.Id, proc.ProcessName, rate));
                    }
                    catch { }
                    finally { try { proc.Dispose(); } catch { } }
                }

                if (rates.Count == 0)
                {
                    ReleaseAllAuto();
                    return;
                }

                // Só considera ofensores quem está claramente acima (maior taxa).
                var now = DateTime.UtcNow;
                var offenders = rates.OrderByDescending(r => r.BytesPerSec).Take(3).ToList();
                lock (_sync)
                {
                    foreach (var o in offenders)
                    {
                        if (!_throttled.TryGetValue(o.Pid, out var st))
                        {
                            st = new ThrottleState { Pid = o.Pid, Name = o.Name, LastSeenAbove = now };
                            st.OriginalIoPriority = QueryIoPriority(o.Pid);
                            ApplyIoPriority(o.Pid, 0); // Very Low
                            st.PriorityChanged = true;
                            _throttled[o.Pid] = st;
                            Logger.Log($"[DISK-GUARD] Limitando {o.Name} ({o.Pid}) — {o.BytesPerSec / (1024.0 * 1024.0):0.0} MB/s (disco {busy:0}%, teto {_maxPercent}%)");
                            _lastAction = $"{o.Name}: {o.BytesPerSec / (1024.0 * 1024.0):0.0} MB/s → limitado a {_maxPercent}%";
                        }
                        else
                        {
                            st.LastSeenAbove = now;
                        }
                    }

                    // Libera quem ficou abaixo do limite por mais de 3 s (ou sumiu).
                    foreach (var kv in _throttled.ToList())
                    {
                        if (kv.Value.Manual) continue; // limite manual so sai pelo botao do usuario
                        bool stillOffender = offenders.Any(o => o.Pid == kv.Key);
                        if (!stillOffender && (now - kv.Value.LastSeenAbove).TotalSeconds >= 3)
                            ReleaseOne(kv.Key);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning("DiskIoGuard", ex.Message);
            }
        }

        private static int QueryIoPriority(int pid)
        {
            try
            {
                IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return 2;
                try
                {
                    if (NtQueryInformationProcess(h, ProcessIoPriority, out int prio, sizeof(int), out _) == 0)
                        return prio;
                }
                finally { CloseHandle(h); }
            }
            catch { }
            return 2;
        }

        private static void ApplyIoPriority(int pid, int priority)
        {
            try
            {
                IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return;
                try { NtSetInformationProcess(h, ProcessIoPriority, ref priority, sizeof(int)); }
                finally { CloseHandle(h); }
            }
            catch { }
        }

        private static void ReleaseOne(int pid)
        {
            try
            {
                if (_throttled.TryGetValue(pid, out var st))
                {
                    if (st.Suspended)
                    {
                        IntPtr h = OpenProcess(PROCESS_SUSPEND_RESUME, false, st.Pid);
                        if (h != IntPtr.Zero) { NtResumeProcess(h); CloseHandle(h); }
                        st.Suspended = false;
                    }
                    if (st.PriorityChanged)
                        ApplyIoPriority(st.Pid, st.OriginalIoPriority);
                    _throttled.Remove(pid);
                    Logger.Log($"[DISK-GUARD] Liberado {st.Name} ({pid}) — uso de disco normalizado.");
                    _lastAction = $"{st.Name}: liberado";
                }
            }
            catch { }
        }

        private static bool HasAnyThrottled() { lock (_sync) return _throttled.Count > 0; }

        private static void ReleaseAllAuto()
        {
            lock (_sync)
            {
                foreach (var pid in _throttled.Where(kv => !kv.Value.Manual).Select(kv => kv.Key).ToList())
                    ReleaseOne(pid);
            }
        }

        private static void ReleaseAllThrottles()
        {
            lock (_sync)
            {
                foreach (var pid in _throttled.Keys.ToList())
                    ReleaseOne(pid);
            }
        }
    }
}
