using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace KitLugia.GUI.Services;

/// <summary>
/// Modo Adaptativo do RAM Limiter. Só reduz a prioridade de memória quando o
/// processo excede o alvo E o Windows sinaliza pouca memória física disponível.
/// Não faz trim, não define working-set hard limit e restaura o valor original.
/// </summary>
internal static class AdaptiveProcessMemoryController
{
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessMemoryPriority = 0;
    private const uint MemoryPriorityBelowNormal = 4;
    private const uint LowMemoryResourceNotification = 0;

    private static readonly ConcurrentDictionary<int, AppliedState> Applied = new();
    private static readonly ConcurrentDictionary<int, ProcessSample> Samples = new();
    private static readonly object[] PidLocks = CreatePidLocks();
    private static int _updatesSincePrune;
    private static readonly object NotificationLock = new();
    private static IntPtr _lowMemoryNotification;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryPriorityInformation { public uint MemoryPriority; }

    private sealed class AppliedState
    {
        internal AppliedState(string processName, long creationTimeUtcTicks, uint originalPriority, uint appliedPriority)
        {
            ProcessName = processName;
            CreationTimeUtcTicks = creationTimeUtcTicks;
            OriginalPriority = originalPriority;
            AppliedPriority = appliedPriority;
        }
        internal string ProcessName { get; }
        internal long CreationTimeUtcTicks { get; }
        internal uint OriginalPriority { get; }
        internal uint AppliedPriority { get; }
    }
    internal sealed class ProcessSample
    {
        internal ProcessSample(int processId, long creationTimeUtcTicks, long workingSetBytes,
            long privateBytes, uint pageFaults, double pageFaultsPerSecond)
        {
            ProcessId = processId;
            CreationTimeUtcTicks = creationTimeUtcTicks;
            WorkingSetBytes = workingSetBytes;
            PrivateBytes = privateBytes;
            PageFaults = pageFaults;
            PageFaultsPerSecond = pageFaultsPerSecond;
        }
        internal int ProcessId { get; }
        internal long CreationTimeUtcTicks { get; }
        internal long WorkingSetBytes { get; }
        internal long PrivateBytes { get; }
        internal uint PageFaults { get; }
        internal double PageFaultsPerSecond { get; }
        internal DateTime SampledAtUtc { get; set; }
        internal string ProcessName { get; set; } = string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint cb;
        public uint PageFaultCount;
        public ulong PeakWorkingSetSize;
        public ulong WorkingSetSize;
        public ulong QuotaPeakPagedPoolUsage;
        public ulong QuotaPagedPoolUsage;
        public ulong QuotaPeakNonPagedPoolUsage;
        public ulong QuotaNonPagedPoolUsage;
        public ulong PagefileUsage;
        public ulong PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creationTime,
        out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass,
        IntPtr information, uint informationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int informationClass,
        IntPtr information, uint informationSize);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateMemoryResourceNotification(uint notificationType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryMemoryResourceNotification(IntPtr notification,
        [MarshalAs(UnmanagedType.Bool)] out bool state);

    /// <summary>True somente quando o objeto nativo de baixa memória está sinalizado.</summary>
    internal static bool IsSystemUnderLowMemoryPressure()
    {
        try
        {
            IntPtr handle = GetNotificationHandle();
            return handle != IntPtr.Zero && QueryMemoryResourceNotification(handle, out bool state) && state;
        }
        catch { return false; }
    }

    /// <summary>
    /// Aplica ou remove a dica de prioridade para uma instância específica.
    /// A identidade inclui PID + tempo de criação para não atingir PID reutilizado.
    /// </summary>
    internal static bool Update(Process process, string processName, bool shouldDeprioritize)
    {
        int pid;
        try { pid = process.Id; }
        catch { return false; }
        lock (PidLocks[(int)((uint)pid % (uint)PidLocks.Length)])
            return UpdateCore(process, processName, shouldDeprioritize);
    }

    private static bool UpdateCore(Process process, string processName, bool shouldDeprioritize)
    {
        bool requestedDeprioritize = shouldDeprioritize;
        IntPtr handle = IntPtr.Zero;
        try
        {
            int pid = process.Id;
            // Captura a identidade do objeto enumerado ANTES de abrir o PID. Se ele
            // encerrar e o número for reciclado antes de OpenProcess, a criação do
            // handle não corresponderá a esta instância e nenhuma prioridade será alterada.
            long expectedCreationTicks = process.StartTime.ToUniversalTime().Ticks;
            if (expectedCreationTicks <= 0) return false;
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
            if (handle == IntPtr.Zero) return false;

            // A identidade é lida do MESMO handle que receberá SetProcessInformation.
            // Ler Process.StartTime antes de OpenProcess deixava uma janela de corrida:
            // o PID podia ser reciclado e a prioridade aplicada à nova instância.
            if (GetProcessId(handle) != (uint)pid || !TryGetCreationTimeUtcTicks(handle, out long creationTicks) ||
                creationTicks != expectedCreationTicks)
                return false;

            bool hasSample = TryReadSample(handle, pid, creationTicks, out var sample);
            if (hasSample)
            {
                sample.ProcessName = processName;
                Samples[pid] = sample;
            }
            PruneStaleProcessStateOccasionally();
            // Uma instância com rajada de faults não recebe prioridade menor: isso
            // poderia agravar repaginação justamente quando ela está ativa.
            if (shouldDeprioritize && hasSample && sample.PageFaultsPerSecond > 100)
                shouldDeprioritize = false;

            if (Applied.TryGetValue(pid, out var old) && old.CreationTimeUtcTicks != creationTicks)
            {
                // O PID foi reciclado. Nunca restaurar estado de outra instância.
                TryRemoveAppliedExact(pid, old);
                old = null;
            }

            if (shouldDeprioritize)
            {
                if (old != null)
                {
                    if (TryGetPriority(handle, out uint currentApplied) && currentApplied == old.AppliedPriority)
                        return true;
                    // Outro motor/usuário mudou a prioridade. Cede a propriedade e não
                    // sobrescreve a alteração externa com a dica Adaptativa.
                    TryRemoveAppliedExact(pid, old);
                    return false;
                }
                if (!TryGetPriority(handle, out uint original)) return false;
                if (original == MemoryPriorityBelowNormal) return false; // não assumir estado aplicado por outro componente
                if (!TrySetPriority(handle, MemoryPriorityBelowNormal)) return false;
                Applied[pid] = new AppliedState(processName, creationTicks, original, MemoryPriorityBelowNormal);
                return true;
            }

            if (old == null) return !requestedDeprioritize;
            bool restored = TryGetPriority(handle, out uint current) &&
                (current != old.AppliedPriority || TrySetPriority(handle, old.OriginalPriority));
            if (restored) TryRemoveAppliedExact(pid, old);
            return restored;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.ArgumentException)
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }
    }

    internal static void RestoreProcessName(string processName)
    {
        foreach (var pair in Applied)
        {
            if (!pair.Value.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)) continue;
            RestorePid(pair.Key, pair.Value);
        }
        foreach (var pair in Samples)
            if (pair.Value.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
                TryRemoveSampleExact(pair.Key, pair.Value);
    }

    /// <summary>
    /// Chamado por GameBoost/ProBalance antes de alterar prioridade: devolve a prioridade
    /// original do Adaptativo antes que outro motor assuma a propriedade do processo.
    /// </summary>
    internal static void NotifyExternalPriorityChange(IntPtr processHandle)
    {
        try
        {
            uint pid = GetProcessId(processHandle);
            if (pid != 0 && Applied.TryGetValue((int)pid, out var state)) RestorePid((int)pid, state);
        }
        catch { }
    }

    internal static void RestoreAll()
    {
        foreach (var pair in Applied) RestorePid(pair.Key, pair.Value);
    }

    internal static void Shutdown()
    {
        RestoreAll();
        lock (NotificationLock)
        {
            if (_lowMemoryNotification != IntPtr.Zero)
            {
                CloseHandle(_lowMemoryNotification);
                _lowMemoryNotification = IntPtr.Zero;
            }
        }
        Samples.Clear();
    }

    private static void RestorePid(int pid, AppliedState state)
    {
        lock (PidLocks[(int)((uint)pid % (uint)PidLocks.Length)])
            RestorePidCore(pid, state);
    }

    private static void RestorePidCore(int pid, AppliedState state)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
            if (handle == IntPtr.Zero) return; // mantém o estado para uma possível nova tentativa
            if (GetProcessId(handle) != (uint)pid ||
                !TryGetCreationTimeUtcTicks(handle, out long currentCreationTicks) ||
                currentCreationTicks != state.CreationTimeUtcTicks)
            {
                // PID reciclado: descartar o registro antigo sem tocar na nova instância.
                TryRemoveAppliedExact(pid, state);
                if (Samples.TryGetValue(pid, out var staleSample) &&
                    staleSample.CreationTimeUtcTicks == state.CreationTimeUtcTicks)
                    TryRemoveSampleExact(pid, staleSample);
                return;
            }
            if (!TryGetPriority(handle, out uint current)) return;
            if (current == state.AppliedPriority && !TrySetPriority(handle, state.OriginalPriority))
                return; // não descartar o registro se a restauração falhou
            TryRemoveAppliedExact(pid, state);
            if (Samples.TryGetValue(pid, out var sample) && sample.CreationTimeUtcTicks == state.CreationTimeUtcTicks)
                TryRemoveSampleExact(pid, sample);
        }
        catch { }
        finally { if (handle != IntPtr.Zero) CloseHandle(handle); }
    }

    private static bool TryRemoveAppliedExact(int pid, AppliedState state) =>
        ((ICollection<KeyValuePair<int, AppliedState>>)Applied).Remove(new KeyValuePair<int, AppliedState>(pid, state));

    private static bool TryRemoveSampleExact(int pid, ProcessSample sample) =>
        ((ICollection<KeyValuePair<int, ProcessSample>>)Samples).Remove(new KeyValuePair<int, ProcessSample>(pid, sample));

    private static object[] CreatePidLocks()
    {
        var locks = new object[256];
        for (int i = 0; i < locks.Length; i++) locks[i] = new object();
        return locks;
    }

    private static bool TryGetCreationTimeUtcTicks(IntPtr process, out long creationTimeUtcTicks)
    {
        creationTimeUtcTicks = 0;
        try
        {
            if (!GetProcessTimes(process, out long creationFileTime, out _, out _, out _) || creationFileTime <= 0)
                return false;
            creationTimeUtcTicks = DateTime.FromFileTimeUtc(creationFileTime).Ticks;
            return creationTimeUtcTicks > 0;
        }
        catch { return false; }
    }

    private static bool TryGetPriority(IntPtr process, out uint priority)
    {
        var info = new MemoryPriorityInformation();
        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<MemoryPriorityInformation>());
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!GetProcessInformation(process, ProcessMemoryPriority, buffer,
                    (uint)Marshal.SizeOf<MemoryPriorityInformation>()))
            { priority = 0; return false; }
            priority = Marshal.PtrToStructure<MemoryPriorityInformation>(buffer).MemoryPriority;
            return priority is >= 1 and <= 5;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool TryReadSample(IntPtr process, int pid, long creationTicks, out ProcessSample sample)
    {
        var counters = new ProcessMemoryCounters { cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        if (!GetProcessMemoryInfo(process, out counters, counters.cb))
        { sample = null!; return false; }

        double faultsPerSecond = 0;
        if (Samples.TryGetValue(pid, out var previous) && previous.CreationTimeUtcTicks == creationTicks)
        {
            double elapsed = (DateTime.UtcNow - previous.SampledAtUtc).TotalSeconds;
            if (elapsed > 0.25 && counters.PageFaultCount >= previous.PageFaults)
                faultsPerSecond = (counters.PageFaultCount - previous.PageFaults) / elapsed;
        }
        sample = new ProcessSample(pid, creationTicks, (long)counters.WorkingSetSize,
            (long)counters.PagefileUsage, counters.PageFaultCount, faultsPerSecond)
        { SampledAtUtc = DateTime.UtcNow };
        return true;
    }

    /// <summary>
    /// O RAM Limiter pode observar milhares de instâncias transitórias (por exemplo,
    /// renderers de navegador). Sem poda, Samples guardava para sempre cada PID que
    /// já passou pelo controlador enquanto ao menos um processo do grupo permanecia
    /// ativo. Remove amostras antigas e estados de PIDs que já morreram/foram reciclados.
    /// </summary>
    private static void PruneStaleProcessStateOccasionally()
    {
        if ((Interlocked.Increment(ref _updatesSincePrune) & 0x3F) != 0) return;

        DateTime cutoff = DateTime.UtcNow.AddMinutes(-2);
        foreach (var pair in Samples)
        {
            if (pair.Value.SampledAtUtc < cutoff)
                ((ICollection<KeyValuePair<int, ProcessSample>>)Samples).Remove(pair);
        }

        foreach (var pair in Applied)
        {
            try
            {
                using var process = Process.GetProcessById(pair.Key);
                if (process.StartTime.ToUniversalTime().Ticks != pair.Value.CreationTimeUtcTicks)
                    RemoveStaleProcessState(pair);
            }
            catch (ArgumentException)
            {
                // O PID já não existe. Não há processo vivo a quem restaurar a prioridade.
                RemoveStaleProcessState(pair);
            }
            catch (InvalidOperationException)
            {
                RemoveStaleProcessState(pair);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Sem permissão para verificar: manter o estado para não perder a
                // possibilidade de restaurar a prioridade posteriormente.
            }
        }
    }

    private static void RemoveStaleProcessState(KeyValuePair<int, AppliedState> pair)
    {
        // Pruning also participates in the same per-PID synchronization protocol.
        // Compare-remove protects replacement references; the lock also prevents
        // pruning from interleaving with the Update/Restore transaction.
        lock (PidLocks[(int)((uint)pair.Key % (uint)PidLocks.Length)])
        {
            if (!((ICollection<KeyValuePair<int, AppliedState>>)Applied).Remove(pair)) return;
            if (Samples.TryGetValue(pair.Key, out var sample) &&
                sample.CreationTimeUtcTicks == pair.Value.CreationTimeUtcTicks)
            {
                ((ICollection<KeyValuePair<int, ProcessSample>>)Samples).Remove(
                    new KeyValuePair<int, ProcessSample>(pair.Key, sample));
            }
        }
    }

    private static bool TrySetPriority(IntPtr process, uint priority)
    {
        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<MemoryPriorityInformation>());
        try
        {
            Marshal.StructureToPtr(new MemoryPriorityInformation { MemoryPriority = priority }, buffer, false);
            return SetProcessInformation(process, ProcessMemoryPriority, buffer,
                (uint)Marshal.SizeOf<MemoryPriorityInformation>());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IntPtr GetNotificationHandle()
    {
        if (_lowMemoryNotification != IntPtr.Zero) return _lowMemoryNotification;
        lock (NotificationLock)
        {
            if (_lowMemoryNotification == IntPtr.Zero)
                _lowMemoryNotification = CreateMemoryResourceNotification(LowMemoryResourceNotification);
            return _lowMemoryNotification;
        }
    }
}
