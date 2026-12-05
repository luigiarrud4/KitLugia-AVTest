using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using KitLugia.Core.TaskManager;

namespace KitLugia.Core
{
    public sealed record CleanupBlockedPath(string Path, string Reason);

    public sealed record CleanupBlockingProcess(
        int ProcessId,
        string ProcessName,
        string ExecutablePath,
        uint SessionId,
        bool Restartable,
        long ProcessStartTimeFileTime = 0);

    public sealed record CleanupLockAnalysis(
        int FilesAnalyzed,
        IReadOnlyList<CleanupBlockingProcess> Processes,
        bool RustNativeUsed,
        string Message);

    /// <summary>
    /// Captura apenas falhas de exclusão que indicam compartilhamento/bloqueio real.
    /// A análise usa Restart Manager em modo consulta e nunca fecha handles ou processos.
    /// </summary>
    public static class CleanupLockDiagnostics
    {
        private const int ErrorSuccess = 0;
        private const int ErrorMoreData = 234;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const int ErrorUserMappedFile = 1224;
        private const int MaxCapturedPaths = 256;
        private const int MaxRegisteredPaths = 64;
        private const int MaxProcesses = 256;

        private static readonly AsyncLocal<Capture?> CurrentCapture = new();

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint sessionHandle, int flags, string sessionKey);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint sessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint sessionHandle,
            uint fileCount,
            string[] fileNames,
            uint applicationCount,
            IntPtr applications,
            uint serviceCount,
            IntPtr serviceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(
            uint sessionHandle,
            out uint processInfoNeeded,
            ref uint processInfoCount,
            [In, Out] RmProcessInfo[]? processInfo,
            ref uint rebootReasons);

        [StructLayout(LayoutKind.Sequential)]
        private struct RmUniqueProcess
        {
            public int ProcessId;
            public uint StartTimeLow;
            public uint StartTimeHigh;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RmProcessInfo
        {
            public RmUniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? ServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint SessionId;
            [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
        }

        public sealed class CaptureScope : IDisposable
        {
            private readonly Capture? _previous;
            private readonly Capture _capture;
            private bool _disposed;

            internal CaptureScope(Capture capture, Capture? previous)
            {
                _capture = capture;
                _previous = previous;
            }

            public IReadOnlyList<CleanupBlockedPath> GetBlockedPaths() => _capture.Snapshot();

            public void Dispose()
            {
                if (_disposed) return;
                if (ReferenceEquals(CurrentCapture.Value, _capture))
                    CurrentCapture.Value = _previous;
                _disposed = true;
            }
        }

        internal sealed class Capture
        {
            private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);

            public void Add(string path, string reason)
            {
                if (_paths.Count >= MaxCapturedPaths || string.IsNullOrWhiteSpace(path)) return;
                _paths.TryAdd(path, reason);
            }

            public IReadOnlyList<CleanupBlockedPath> Snapshot() =>
                _paths.Select(pair => new CleanupBlockedPath(pair.Key, pair.Value)).ToArray();
        }

        public static CaptureScope BeginCapture()
        {
            var capture = new Capture();
            var previous = CurrentCapture.Value;
            CurrentCapture.Value = capture;
            return new CaptureScope(capture, previous);
        }

        /// <summary>Registra somente códigos Win32 que representam arquivo realmente ocupado.</summary>
        public static void RecordFileLock(string path, IOException exception)
        {
            int code = exception.HResult & 0xFFFF;
            string? reason = code switch
            {
                ErrorSharingViolation => "Compartilhamento negado: outro processo mantém o arquivo aberto.",
                ErrorLockViolation => "Bloqueio de região de arquivo mantido por outro processo.",
                ErrorUserMappedFile => "Arquivo mapeado em memória por outro processo.",
                _ => null
            };

            if (reason != null)
                CurrentCapture.Value?.Add(path, reason);
        }

        /// <summary>
        /// Consulta os processos associados aos arquivos via Restart Manager.
        /// Não chama RmShutdown, não encerra processos e não fecha handles.
        /// </summary>
        public static CleanupLockAnalysis Analyze(IEnumerable<CleanupBlockedPath> blockedPaths)
        {
            string[] candidates = blockedPaths
                .Where(item => !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
                .Select(item => Path.GetFullPath(item.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string[] files = candidates.Take(MaxRegisteredPaths).ToArray();
            string sampleNote = candidates.Length > files.Length
                ? $" (amostra de {files.Length} entre {candidates.Length} arquivos ainda existentes)"
                : string.Empty;

            if (files.Length == 0)
                return new CleanupLockAnalysis(0, Array.Empty<CleanupBlockingProcess>(), false,
                    "Nenhum arquivo bloqueado ainda existe. Ele pode ter sido liberado desde a limpeza.");

            uint session = 0;
            try
            {
                int start = RmStartSession(out session, 0, Guid.NewGuid().ToString("N"));
                if (start != ErrorSuccess)
                    return new CleanupLockAnalysis(files.Length, Array.Empty<CleanupBlockingProcess>(), false,
                        $"O Windows Restart Manager não iniciou a análise (código {start}).");

                int register = RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, IntPtr.Zero);
                if (register != ErrorSuccess)
                    return new CleanupLockAnalysis(files.Length, Array.Empty<CleanupBlockingProcess>(), false,
                        $"O Windows não conseguiu registrar os arquivos para análise (código {register}).");

                var affected = GetAffectedProcesses(session);
                if (affected.Count == 0)
                    return new CleanupLockAnalysis(files.Length, affected, false,
                        "O Restart Manager não identificou processos associados. O bloqueio pode ser transitório, de permissão ou mantido por um componente que o Restart Manager não reporta.");

                // Confirma a identidade da instância com o FILETIME devolvido pelo RM antes
                // de consultar o PID: evita associar caminho/sessão de um PID reciclado.
                var verifiedPids = new HashSet<int>();
                foreach (var item in affected)
                {
                    try
                    {
                        using var process = Process.GetProcessById(item.ProcessId);
                        long actualStart = process.StartTime.ToUniversalTime().ToFileTimeUtc();
                        if (item.ProcessStartTimeFileTime == 0 || actualStart == item.ProcessStartTimeFileTime)
                            verifiedPids.Add(item.ProcessId);
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // Mantém a identificação feita pelo RM, mas não consulta o PID via Rust.
                    }
                    catch (ArgumentException)
                    {
                        // O processo encerrou entre o scan e o enriquecimento.
                    }
                    catch (InvalidOperationException) { }
                    catch (Exception)
                    {
                        // Falha de consulta: mantém apenas os dados originais do RM.
                    }
                }

                // O inventário Rust já existente fornece PID/sessão em lote; a DLL também
                // resolve os caminhos dos executáveis sem Process.MainModule por processo.
                var rustSnapshot = SafeProcessHelper.TryEnumerateFast();
                var processPaths = SafeProcessHelper.GetProcessPathsBatch(verifiedPids);
                bool rustUsed = rustSnapshot != null && processPaths.Values.Any(value => !string.IsNullOrWhiteSpace(value));

                var enriched = affected.Select(item =>
                {
                    processPaths.TryGetValue(item.ProcessId, out string? executablePath);
                    uint sessionId = item.SessionId;
                    if (verifiedPids.Contains(item.ProcessId) && rustSnapshot != null && rustSnapshot.TryGetValue(item.ProcessId, out var raw))
                        sessionId = raw.SessionId;
                    string processName = item.ProcessName;
                    if (string.IsNullOrWhiteSpace(processName) && verifiedPids.Contains(item.ProcessId))
                    {
                        try
                        {
                            using var process = Process.GetProcessById(item.ProcessId);
                            processName = process.ProcessName;
                        }
                        catch { processName = "Processo não disponível"; }
                    }

                    return item with
                    {
                        ProcessName = processName,
                        ExecutablePath = executablePath ?? string.Empty,
                        SessionId = sessionId
                    };
                }).ToArray();

                string source = rustUsed ? "Inventário de processos enriquecido pela rust_native.dll." :
                    "Inventário Rust indisponível; foram usados os dados do Restart Manager e fallback gerenciado.";
                return new CleanupLockAnalysis(files.Length, enriched, rustUsed,
                    $"{enriched.Length} processo(s) associado(s) a {files.Length} arquivo(s){sampleNote}. {source}");
            }
            catch (DllNotFoundException ex)
            {
                return new CleanupLockAnalysis(files.Length, Array.Empty<CleanupBlockingProcess>(), false,
                    $"Biblioteca do Restart Manager indisponível: {ex.Message}");
            }
            catch (Exception ex)
            {
                return new CleanupLockAnalysis(files.Length, Array.Empty<CleanupBlockingProcess>(), false,
                    $"Falha ao consultar os bloqueios: {ex.Message}");
            }
            finally
            {
                if (session != 0)
                {
                    try { RmEndSession(session); } catch { }
                }
            }
        }

        private static List<CleanupBlockingProcess> GetAffectedProcesses(uint session)
        {
            uint needed = 0;
            uint count = 0;
            uint rebootReasons = 0;
            int status = RmGetList(session, out needed, ref count, null, ref rebootReasons);
            if (status == ErrorSuccess || needed == 0) return new List<CleanupBlockingProcess>();
            if (status != ErrorMoreData) return new List<CleanupBlockingProcess>();

            count = Math.Min(needed, MaxProcesses);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var entries = new RmProcessInfo[count];
                status = RmGetList(session, out needed, ref count, entries, ref rebootReasons);
                if (status == ErrorSuccess)
                {
                    return entries.Take((int)count)
                        .Where(entry => entry.Process.ProcessId > 4 && entry.Process.ProcessId != Environment.ProcessId)
                        .GroupBy(entry => entry.Process.ProcessId)
                        .Select(group => group.First())
                        .Select(entry => new CleanupBlockingProcess(
                            entry.Process.ProcessId,
                            entry.AppName ?? string.Empty,
                            string.Empty,
                            entry.SessionId,
                            entry.Restartable,
                            ((long)entry.Process.StartTimeHigh << 32) | entry.Process.StartTimeLow))
                        .ToList();
                }
                if (status != ErrorMoreData || needed == 0) break;
                count = Math.Min(needed, MaxProcesses);
            }

            return new List<CleanupBlockingProcess>();
        }
    }
}
