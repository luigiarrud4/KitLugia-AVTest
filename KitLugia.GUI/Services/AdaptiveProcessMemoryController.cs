using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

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
    private static readonly object NotificationLock = new();
    private static IntPtr _lowMemoryNotification;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryPriorityInformation { public uint MemoryPriority; }

    private sealed record AppliedState(string ProcessName, long CreationTimeUtcTicks,
        uint OriginalPriority, uint AppliedPriority);
    internal sealed record ProcessSample(int ProcessId, long CreationTimeUtcTicks,
        long WorkingSetBytes, long PrivateBytes, uint PageFaults, double PageFaultsPerSecond)
    {
        internal DateTime SampledAtUtc { get; init; }
        internal string ProcessName { get; init; } = string.Empty;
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
        bool requestedDeprioritize = shouldDeprioritize;
        IntPtr handle = IntPtr.Zero;
        try
        {
            int pid = process.Id;
            long creationTicks = process.StartTime.ToUniversalTime().Ticks;
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
            if (handle == IntPtr.Zero) return false;

            bool hasSample = TryReadSample(handle, pid, creationTicks, out var sample);
            if (hasSample) Samples[pid] = sample with { ProcessName = processName };
            // Uma instância com rajada de faults não recebe prioridade menor: isso
            // poderia agravar repaginação justamente quando ela está ativa.
            if (shouldDeprioritize && hasSample && sample.PageFaultsPerSecond > 100)
                shouldDeprioritize = false;

            if (Applied.TryGetValue(pid, out var old) && old.CreationTimeUtcTicks != creationTicks)
            {
                // O PID foi reciclado. Nunca restaurar estado de outra instância.
                Applied.TryRemove(pid, out _);
                old = null;
            }

            if (shouldDeprioritize)
            {
                if (old != null) return true;
                if (!TryGetPriority(handle, out uint original)) return false;
                if (original == MemoryPriorityBelowNormal) return false; // não assumir estado aplicado por outro componente
                if (!TrySetPriority(handle, MemoryPriorityBelowNormal)) return false;
                Applied[pid] = new AppliedState(processName, creationTicks, original, MemoryPriorityBelowNormal);
                return true;
            }

            if (old == null) return !requestedDeprioritize;
            bool restored = TryGetPriority(handle, out uint current) &&
                (current != old.AppliedPriority || TrySetPriority(handle, old.OriginalPriority));
            if (restored) Applied.TryRemove(pid, out _);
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
                Samples.TryRemove(pair.Key, out _);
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
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
            if (handle == IntPtr.Zero) return; // mantém o estado para uma possível nova tentativa
            using (var process = Process.GetProcessById(pid))
            {
                if (process.StartTime.ToUniversalTime().Ticks != state.CreationTimeUtcTicks)
                {
                    // PID reciclado: descartar o registro antigo sem tocar na nova instância.
                    Applied.TryRemove(pid, out _);
                    Samples.TryRemove(pid, out _);
                    return;
                }
            }
            if (!TryGetPriority(handle, out uint current)) return;
            if (current == state.AppliedPriority && !TrySetPriority(handle, state.OriginalPriority))
                return; // não descartar o registro se a restauração falhou
            Applied.TryRemove(pid, out _);
            Samples.TryRemove(pid, out _);
        }
        catch { }
        finally { if (handle != IntPtr.Zero) CloseHandle(handle); }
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
