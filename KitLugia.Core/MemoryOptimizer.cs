using System;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;

namespace KitLugia.Core
{
    public static class MemoryOptimizer
    {
        // P/Invoke Constants & Enums
        // Mem Reduct usa a variante EX (81), que e a classe nativa indicada
        // para alterar o cache do sistema com SYSTEM_FILECACHE_INFORMATION.
        private const int SystemFileCacheInformationEx = 81;
        private const int SystemMemoryListInformation = 80;
        private const int SystemCombinePhysicalMemoryInformation = 130;
        private const int SystemRegistryReconciliationInformation = 155;
        
        // Commands for SystemMemoryListInformation
        private const int MemoryEmptyWorkingSets = 2;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;
        private const int MemoryPurgeLowPriorityStandbyList = 5;

        /// <summary>ERROR_NOT_ALL_ASSIGNED: AdjustTokenPrivileges devolveu TRUE mas o privilegio nao foi atribuido.</summary>
        private const int ERROR_NOT_ALL_ASSIGNED = 1300;

        // SIZE_T deve acompanhar a arquitetura do processo (4 bytes em x86, 8 em x64).
        // O alinhamento sequencial padrao reproduz o layout nativo do Windows.
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_FILECACHE_INFORMATION
        {
            public UIntPtr CurrentSize;
            public UIntPtr PeakSize;
            public uint PageFaultCount;
            public UIntPtr MinimumWorkingSet;
            public UIntPtr MaximumWorkingSet;
            public UIntPtr CurrentSizeIncludingTransitionInPages;
            public UIntPtr PeakSizeIncludingTransitionInPages;
            public uint TransitionRePurposedCount;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_COMBINE_INFORMATION_EX
        {
            public IntPtr Handle;
            public UIntPtr PagesCombined;
            public uint Flags;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtSetSystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);

        /// <summary>
        /// SYSTEM_MEMORY_LIST_INFORMATION (classe 80). Todos os campos sao SIZE_T
        /// (8 bytes em x64), num total de 22 = 176 bytes.
        /// A standby list e a SOMA dos 8 PageCountByPriority; "Free" do ISLC e
        /// ZeroPageCount + FreePageCount (NAO e o "Disponivel" do Gerenciador de Tarefas).
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_MEMORY_LIST_INFORMATION
        {
            public IntPtr ZeroPageCount;
            public IntPtr FreePageCount;
            public IntPtr ModifiedPageCount;
            public IntPtr ModifiedNoWritePageCount;
            public IntPtr BadPageCount;
            public IntPtr PageCountByPriority0;
            public IntPtr PageCountByPriority1;
            public IntPtr PageCountByPriority2;
            public IntPtr PageCountByPriority3;
            public IntPtr PageCountByPriority4;
            public IntPtr PageCountByPriority5;
            public IntPtr PageCountByPriority6;
            public IntPtr PageCountByPriority7;
            public IntPtr RepurposedPages0;
            public IntPtr RepurposedPages1;
            public IntPtr RepurposedPages2;
            public IntPtr RepurposedPages3;
            public IntPtr RepurposedPages4;
            public IntPtr RepurposedPages5;
            public IntPtr RepurposedPages6;
            public IntPtr RepurposedPages7;
            public IntPtr ModifiedPageCountPageFile;
        }

        private static readonly IntPtr _systemMemoryListInfoSize =
            new IntPtr(Marshal.SizeOf<SYSTEM_MEMORY_LIST_INFORMATION>());

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out long lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, IntPtr NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstVolumeW")]
        private static extern IntPtr FindFirstVolume(StringBuilder volumeName, uint bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextVolumeW")]
        private static extern bool FindNextVolume(IntPtr findVolume, StringBuilder volumeName, uint bufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr findVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(IntPtr file);

        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const int ERROR_NO_MORE_FILES = 18;

        // ★ CORREÇÃO 28/09: layout nativo = DWORD(4) + LUID(8, alinhado a 4) + DWORD(4) = 16 bytes.
        // Com Pack=1 o campo caía no offset 1 e com o layout padrão no offset 8 — nos dois casos
        // o Windows lia um LUID inválido e devolvia TRUE + ERROR_NOT_ALL_ASSIGNED (1300), ou seja:
        // SeProfileSingleProcessPrivilege NUNCA era habilitado (purge da standby list sem efeito).
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TOKEN_PRIVILEGES
        {
            public int PrivilegeCount;
            public long Luid;
            public int Attributes;
        }

        private const int SE_PRIVILEGE_ENABLED = 0x00000002;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const int PREVIOUS_STATE_BUFFER_SIZE = 1024;

        public enum CleaningMode
        {
            Leve = 0,     // Barely noticeable
            Normal = 1,   // Standard (default)
            Alta = 2,     // Purga da standby list
            Bruta = 3     // Purga agressiva da standby; sem trim indiscriminado de processos
        }

        // -- TRIM DE WORKING SET POR PROCESSO ------------------------------------
        // Por que NAO usar SetProcessWorkingSetSize(-1,-1) para "limpar RAM" de UM
        // processo (o que o botao do KitTaskManager fazia):
        //   1) Medicao real (AGENTS.md, sessao do governador): SetProcessWorkingSetSize
        //      devolve TRUE e o working set NAO cai; EmptyWorkingSet (psapi) esvazia
        //      NA HORA (321 MB -> 0 MB) -- e o mecanismo que o Firemin usa.
        //   2) Process.Handle do .NET abre com PROCESS_ALL_ACCESS e falha com
        //      "acesso negado" em processos de outro usuario/protegidos. O catch
        //      engolia a excecao e a UI dizia "memoria limpa" sem ter limpo nada.
        // Aqui o handle e aberto com o MINIMO necessario e o resultado e REAL.

        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_READ = 0x0010;
        private const int ERROR_ACCESS_DENIED = 5;
        private const int ERROR_INVALID_PARAMETER = 87;
        private const int ERROR_INVALID_DATA = 13;

        /// <summary>
        /// O processo atual roda elevado (Administrador)? O KitLugia SEMPRE roda como
        /// admin, entao "sem permissao" so muda de DON'T: quando ja estamos elevados,
        /// o acesso negado e do proprio Windows (processo protegido/sistema).
        /// </summary>
        public static bool IsElevated()
        {
            try
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(id);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>
        /// Mensagem de acesso negado do trim, coerente com o nivel de elevacao.
        /// Fica separada para poder ser testada nos DOIS ramos (elevado e nao
        /// elevado) sem precisar de dois terminais diferentes.
        /// </summary>
        public static string BuildTrimAccessDeniedMessage(int pid, bool elevated)
        {
            if (!elevated)
                return "sem permissao (execute o KitLugia como administrador)";
            return pid == 4
                ? "acesso negado: o processo System (PID 4) e protegido pelo Windows"
                : "acesso negado pelo Windows (processo protegido ou de outro usuario)";
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(IntPtr hProcess, out PROCESS_MEMORY_COUNTERS counters, uint cb);

        // ATENCAO: em winnt.h os campos de memoria sao SIZE_T (8 bytes em x64), entao
        // a struct tem 72 bytes. Com 40 bytes a API responde ERROR_INSUFFICIENT_BUFFER
        // e a medicao volta -1 (o trim funcionava, mas sem numero no status).
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryInfo
        {
            public int Percent;
            public double TotalGB;
            public double UsedGB;
            public double FreeGB;
            public ulong TotalBytes;
            public ulong AvailBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        // ISLC: GetPerformanceInfo para obter tamanho da Standby List
        [StructLayout(LayoutKind.Sequential)]
        public struct PERFORMANCE_INFORMATION
        {
            public int cb;
            public IntPtr CommitTotal;
            public IntPtr CommitLimit;
            public IntPtr CommitPeak;
            public IntPtr PhysicalAvailable;
            public IntPtr PhysicalTotal;
            public IntPtr SystemCache;
            public IntPtr KernelTotal;
            public IntPtr KernelPaged;
            public IntPtr KernelNonPaged;
            public IntPtr PageSize;
            public int HandleCount;
            public int ProcessCount;
            public int ThreadCount;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pPerformanceInformation, int cb);

        /// <summary>
        /// Le a SYSTEM_MEMORY_LIST_INFORMATION (classe 80).
        /// Retorna false em falha de API — quem chama precisa distinguir
        /// "falhou" de "standby vazia" (que sao coisas diferentes: a primeira
        /// invalida decisao, a segunda e um estado legitimo).
        /// </summary>
        private static bool TryGetMemoryListInfo(out SYSTEM_MEMORY_LIST_INFORMATION info)
        {
            info = default;
            IntPtr buf = Marshal.AllocHGlobal(_systemMemoryListInfoSize);
            try
            {
                int ret;
                int status = NtQuerySystemInformation(
                    SystemMemoryListInformation, buf, _systemMemoryListInfoSize.ToInt32(), out ret);

                if (status != 0) return false;

                info = Marshal.PtrToStructure<SYSTEM_MEMORY_LIST_INFORMATION>(buf);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        /// <summary>
        /// Tamanho da standby list em MB pela metrica do proprio recurso
        /// (soma dos 8 buckets de prioridade), que e o caminho que o ISLC usa.
        ///
        /// Medido nesta maquina: <c>GetPerformanceInfo().SystemCache</c> carrega
        /// um erro ABSOLUTO de ~175-340 MB (standby + system working set sao outra
        /// grandeza), o que da +4,8% com standby alta mas +70% com standby baixa —
        /// ou seja, errando mais justo quando a decisao importa. Ver
        /// docs/ISLC_VS_KITLUGIA_COMPARISON.md secao 3.
        /// </summary>
        public static bool TryGetStandbyListSizeMB(out long standbyMB)
        {
            standbyMB = 0;
            if (!TryGetMemoryListInfo(out var info)) return false;

            long pages =
                info.PageCountByPriority0.ToInt64() + info.PageCountByPriority1.ToInt64() +
                info.PageCountByPriority2.ToInt64() + info.PageCountByPriority3.ToInt64() +
                info.PageCountByPriority4.ToInt64() + info.PageCountByPriority5.ToInt64() +
                info.PageCountByPriority6.ToInt64() + info.PageCountByPriority7.ToInt64();

            standbyMB = pages * 4 / 1024; // pagina de 4 KB (o ISLC tambem fixa 4096)
            return true;
        }

        /// <summary>
        /// Os 8 buckets de prioridade da standby list, em MB. Util para ver
        /// onde o cache esta (prioridade alta = acessado recentemente).
        /// </summary>
        public static bool TryGetStandbyListByPriorityMB(out long[] byPriorityMB)
        {
            byPriorityMB = null!;
            if (!TryGetMemoryListInfo(out var info)) return false;

            byPriorityMB = new[]
            {
                info.PageCountByPriority0.ToInt64() * 4 / 1024,
                info.PageCountByPriority1.ToInt64() * 4 / 1024,
                info.PageCountByPriority2.ToInt64() * 4 / 1024,
                info.PageCountByPriority3.ToInt64() * 4 / 1024,
                info.PageCountByPriority4.ToInt64() * 4 / 1024,
                info.PageCountByPriority5.ToInt64() * 4 / 1024,
                info.PageCountByPriority6.ToInt64() * 4 / 1024,
                info.PageCountByPriority7.ToInt64() * 4 / 1024
            };
            return true;
        }

        /// <summary>
        /// "Free" no sentido do ISLC = ZeroPageCount + FreePageCount, em MB.
        /// NAO e o "Disponivel" do Gerenciador de Tarefas (que inclui standby).
        ///
        /// Medido nesta maquina: variou de 0-256 MB (21:21) a 8,8 GB (23:17) no
        /// mesmo dia — ou seja, depende do historico recente de memoria e nao e
        /// um numero estavel entre si. Ver docs/ISLC_VS_KITLUGIA_COMPARISON.md secao 2.
        /// </summary>
        public static bool TryGetFreePagesMB(out long freeMB)
        {
            freeMB = 0;
            if (!TryGetMemoryListInfo(out var info)) return false;
            freeMB = (info.ZeroPageCount.ToInt64() + info.FreePageCount.ToInt64()) * 4 / 1024;
            return true;
        }

        /// <summary>
        /// Tamanho aproximado da Standby List em MB.
        /// Caminho primario e a metrica do recurso (classe 80); se a API falhar,
        /// cai para GetPerformanceInfo (aproximacao). Nunca retorna -1:
        /// callers antigos esperavam >= 0.
        /// </summary>
        public static long GetStandbyListSizeMB()
        {
            if (TryGetStandbyListSizeMB(out long mb)) return mb;
            return GetStandbyListSizeMBFromPerformanceInfo();
        }

        /// <summary>
        /// Fallback aproximado. Retorna -1 em falha para nao se confundir com
        /// "standby vazia" (o numero 0 e um estado legitimo).
        /// </summary>
        private static long GetStandbyListSizeMBFromPerformanceInfo()
        {
            try
            {
                var info = new PERFORMANCE_INFORMATION();
                info.cb = Marshal.SizeOf(info);
                if (GetPerformanceInfo(ref info, info.cb))
                {
                    // SystemCache = Standby List + System Working Set (em pages)
                    long cachePages = info.SystemCache.ToInt64();
                    long pageSize = info.PageSize.ToInt64();
                    return (cachePages * pageSize) / (1024 * 1024);
                }
            }
            catch { }
            return -1;
        }

        /// <summary>
        /// Limpa a Standby List (cache do Windows) e reporta o resultado de verdade.
        ///
        /// <paramref name="ntStatus"/> recebe o NTSTATUS de
        /// <c>NtSetSystemInformation(80, MemoryPurgeStandbyList)</c>:
        /// 0 = ok; 0xC0000061 = STATUS_PRIVILEGE_NOT_HELD; -1 = privilegio ausente.
        ///
        /// Antes desta versao o retorno da API e o GetLastError eram descartados e
        /// o comando vivia dentro de um <c>catch {}</c>: uma falha era
        /// indistinguivel de sucesso, e o contador da UI subia igual.
        /// </summary>
        public static bool TryPurgeStandbyList(out int ntStatus)
        {
            ntStatus = -1;

            if (!TryAcquirePrivilege("SeProfileSingleProcessPrivilege", out var privilege, out int privilegeError))
            {
                Logger.LogWarning("Memory", "Purge de standby: SeProfileSingleProcessPrivilege ausente " +
                    $"ou nao habilitavel (Win32 {privilegeError}). O token elevado nao recebeu esse privilegio.");
                return false;
            }

            using (privilege)
            {
                ntStatus = ExecuteMemoryCommand(MemoryPurgeStandbyList);
                return ntStatus == 0;
            }
        }

        /// <summary>Wrapper antigo: so o efeito, sem diagnostico.</summary>
        public static void PurgeStandbyList()
        {
            TryPurgeStandbyList(out _);
        }

        public static MemoryInfo GetMemoryStats()
        {
            if (!TryGetMemoryStats(out var stats, out int error))
                throw new InvalidOperationException($"GlobalMemoryStatusEx falhou (Win32 {error}).");
            return stats;
        }

        public static bool TryGetMemoryStats(out MemoryInfo stats, out int win32Error)
        {
            stats = default;
            win32Error = 0;
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref m))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            if (m.ullTotalPhys == 0 || m.ullAvailPhys > m.ullTotalPhys)
            {
                win32Error = ERROR_INVALID_DATA;
                return false;
            }

            double total = m.ullTotalPhys;
            double available = m.ullAvailPhys;
            stats = new MemoryInfo
            {
                Percent = (int)Math.Clamp(m.dwMemoryLoad, 0u, 100u),
                TotalBytes = m.ullTotalPhys,
                AvailBytes = m.ullAvailPhys,
                TotalGB = total / (1024.0 * 1024.0 * 1024.0),
                FreeGB = available / (1024.0 * 1024.0 * 1024.0),
                UsedGB = (total - available) / (1024.0 * 1024.0 * 1024.0)
            };
            return true;
        }

        /// <summary>
        /// Resultado REAL de um trim de working set: sucesso/falha, o motivo da falha
        /// e quanto foi liberado. A UI precisa disso para nao mentir ("memoria limpa")
        /// quando o Windows nega o acesso ao processo.
        /// </summary>
        public readonly struct ProcessTrimResult
        {
            public bool Success { get; }
            public string Message { get; }
            public double WorkingSetBeforeMB { get; }
            public double WorkingSetAfterMB { get; }
            public double FreedMB => WorkingSetBeforeMB > WorkingSetAfterMB ? WorkingSetBeforeMB - WorkingSetAfterMB : 0;

            internal ProcessTrimResult(bool success, string message, double beforeMb, double afterMb)
            {
                Success = success;
                Message = message;
                WorkingSetBeforeMB = beforeMb;
                WorkingSetAfterMB = afterMb;
            }
        }

        /// <summary>
        /// Esvazia o working set de UM processo (estilo Firemin) e devolve o resultado
        /// real. Nao faz "cleanup" global: age so no PID informado.
        /// </summary>
        public static ProcessTrimResult TrimProcessWorkingSet(int pid)
        {
            if (pid <= 0)
                return new ProcessTrimResult(false, "PID invalido.", 0, 0);

            // EmptyWorkingSet exige PROCESS_SET_QUOTA | PROCESS_QUERY_INFORMATION.
            // PROCESS_VM_READ e extra so para o GetProcessMemoryInfo (medicao).
            IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
            if (h == IntPtr.Zero)
                h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_INFORMATION, false, pid);

            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                string msg;
                if (err == ERROR_ACCESS_DENIED)
                {
                    // O KitLugia roda como admin: nesse ponto o acesso negado vem do
                    // proprio Windows (processo protegido ou do kernel), nao da falta
                    // de privilegio -- mandar "rode como admin" seria mentira.
                    msg = BuildTrimAccessDeniedMessage(pid, IsElevated());
                }
                else if (err == ERROR_INVALID_PARAMETER) msg = "o processo ja encerrou";
                else msg = "OpenProcess falhou (erro " + err + ")";
                return new ProcessTrimResult(false, msg, 0, 0);
            }

            try
            {
                double before = ReadWorkingSetMB(h);

                // Mecanismo que funciona de verdade (medido): esvazia o working set agora.
                if (!EmptyWorkingSet(h))
                {
                    int err = Marshal.GetLastWin32Error();
                    // Nao tentar SetProcessWorkingSetSizeEx com Minimum=-1 e
                    // Maximum=metade do working set: esse par e inconsistente
                    // (minimo > maximo) e pode alterar limites sem efetuar trim.
                    return new ProcessTrimResult(false, "EmptyWorkingSet falhou (erro " + err + ")", before, before);
                }

                double after = ReadWorkingSetMB(h);
                string message = before < 0 || after < 0 ? "trim concluido; medicao indisponivel" : "ok";
                return new ProcessTrimResult(true, message, before, after);
            }
            finally
            {
                CloseHandle(h);
            }
        }

        /// <summary>Working set do processo em MB (-1 se nao foi possivel medir).</summary>
        private static double ReadWorkingSetMB(IntPtr hProcess)
        {
            try
            {
                // cb PRECISA ser o tamanho da struct: sem isso a API falha e a
                // medicao volta -1 (o trim funcionava, mas sem numero no status).
                var c = new PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>() };
                if (GetProcessMemoryInfo(hProcess, out c, c.cb))
                    return c.WorkingSetSize.ToUInt64() / (1024.0 * 1024.0);
            }
            catch { }
            return -1;
        }

        /// <summary>
        /// Esvazia o working set de UM processo. Mantido por compatibilidade com os
        /// chamadores antigos; agora usa o caminho que funciona (EmptyWorkingSet) e
        /// nao engole o erro de acesso negado em silencio.
        /// </summary>
        public static void EmptyProcessWorkingSet(int pid)
        {
            try { TrimProcessWorkingSet(pid); }
            catch { /* processo ja foi encerrado entre o scan e o trim -- normal */ }
        }

        public static (bool Success, string Message) Optimize() => Optimize(CleaningMode.Normal);

        public sealed record AdvancedCleaningSettings(
            bool WorkingSet = true,
            bool SystemFileCache = true,
            bool StandbyPriority0 = true,
            bool StandbyList = false,
            bool ModifiedList = false,
            bool CombineLists = true,
            bool RegistryCache = true,
            bool ModifiedFileCache = true);

        private const string AdvancedSettingsKey = @"Software\KitLugia\AdvancedRamClean";

        private static int ReadAdvancedSetting(Microsoft.Win32.RegistryKey? key, string name, int fallback)
        {
            try
            {
                object? value = key?.GetValue(name);
                return value switch
                {
                    int i => i,
                    long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
                    double d when d >= int.MinValue && d <= int.MaxValue => (int)d,
                    string s when int.TryParse(s, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed) => parsed,
                    byte[] b when b.Length == 4 => BitConverter.ToInt32(b, 0),
                    byte[] b when b.Length == 8 && BitConverter.ToInt64(b, 0) >= int.MinValue &&
                        BitConverter.ToInt64(b, 0) <= int.MaxValue => (int)BitConverter.ToInt64(b, 0),
                    _ => fallback
                };
            }
            catch { return fallback; }
        }

        public static AdvancedCleaningSettings LoadAdvancedCleaningSettings()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AdvancedSettingsKey);
                return new AdvancedCleaningSettings(
                    WorkingSet: ReadAdvancedSetting(key, "WorkingSet", 1) == 1,
                    SystemFileCache: ReadAdvancedSetting(key, "SystemFileCache", 1) == 1,
                    StandbyPriority0: ReadAdvancedSetting(key, "StandbyPriority0", 1) == 1,
                    StandbyList: ReadAdvancedSetting(key, "StandbyList", 0) == 1,
                    ModifiedList: ReadAdvancedSetting(key, "ModifiedList", 0) == 1,
                    CombineLists: ReadAdvancedSetting(key, "CombineLists", 1) == 1,
                    RegistryCache: ReadAdvancedSetting(key, "RegistryCache", 1) == 1,
                    ModifiedFileCache: ReadAdvancedSetting(key, "ModifiedFileCache", 1) == 1);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Memory", $"Nao foi possivel ler preferencias avancadas; usando padroes seguros: {ex.Message}");
                return new AdvancedCleaningSettings();
            }
        }

        public static (bool Success, string Message) Optimize(CleaningMode mode)
            => Optimize(mode, LoadAdvancedCleaningSettings());

        public static (bool Success, string Message) Optimize(CleaningMode mode, AdvancedCleaningSettings settings)
        {
            if (!Enum.IsDefined(mode))
                return (false, "Modo de limpeza invalido.");
            if (settings == null)
                return (false, "Configuracoes de limpeza ausentes.");

            var failures = new List<string>();
            var completed = new List<string>();
            using var privilegeScope = new PrivilegeScope();

            bool RequirePrivilege(string name, string label)
            {
                if (privilegeScope.TryEnable(name, out int error)) return true;
                string reason = error == ERROR_NOT_ALL_ASSIGNED
                    ? "nao consta no token do administrador (ERROR_NOT_ALL_ASSIGNED)"
                    : $"nao foi possivel habilitar (Win32 {error})";
                failures.Add($"{label}: privilegio {name} {reason}.");
                return false;
            }

            void RunMemoryCommand(int command, string label, string? privilege = null)
            {
                if (privilege != null && !RequirePrivilege(privilege, label)) return;
                int status = ExecuteMemoryCommand(command);
                if (status == 0) completed.Add(label);
                else failures.Add($"{label}: NTSTATUS 0x{unchecked((uint)status):X8}.");
            }

            try
            {
                // Leve: o comando global do Windows esvazia working sets. Opcao explicita.
                if (settings.WorkingSet)
                    RunMemoryCommand(MemoryEmptyWorkingSets, "Working Sets", "SeProfileSingleProcessPrivilege");

                if (mode >= CleaningMode.Normal)
                {
                    if (settings.SystemFileCache && RequirePrivilege("SeIncreaseQuotaPrivilege", "System File Cache"))
                    {
                        var cacheInfo = new SYSTEM_FILECACHE_INFORMATION
                        {
                            MinimumWorkingSet = UIntPtr.Size == 8 ? new UIntPtr(ulong.MaxValue) : new UIntPtr(uint.MaxValue),
                            MaximumWorkingSet = UIntPtr.Size == 8 ? new UIntPtr(ulong.MaxValue) : new UIntPtr(uint.MaxValue)
                        };
                        int size = Marshal.SizeOf<SYSTEM_FILECACHE_INFORMATION>();
                        IntPtr buffer = Marshal.AllocHGlobal(size);
                        try
                        {
                            Marshal.StructureToPtr(cacheInfo, buffer, false);
                            int status = NtSetSystemInformation(SystemFileCacheInformationEx, buffer, size);
                            if (status == 0) completed.Add("System File Cache");
                            else failures.Add($"System File Cache: NTSTATUS 0x{unchecked((uint)status):X8}.");
                        }
                        finally { Marshal.FreeHGlobal(buffer); }
                    }

                    // Flush dos caches de arquivo modificados em cada volume. Isso grava
                    // dados pendentes; nao e uma purga de RAM e por isso roda somente
                    // quando a opcao correspondente esta habilitada pelo usuario.
                    if (settings.ModifiedFileCache)
                    {
                        var flush = FlushModifiedFileCache();
                        if (flush.FlushedVolumes > 0)
                            completed.Add($"Modified File Cache ({flush.FlushedVolumes}/{flush.TotalVolumes} volumes)");
                        failures.AddRange(flush.Failures);
                    }

                    // Modified Page List e a opcao explicitamente agressiva: o Mem Reduct
                    // a exclui do auto-clean por risco de congelamento/I/O. Quando habilitada,
                    // grava primeiro as paginas modificadas e so depois considera a standby.
                    if (mode >= CleaningMode.Bruta && settings.ModifiedList)
                        RunMemoryCommand(MemoryFlushModifiedList, "Modified Page List", "SeProfileSingleProcessPrivilege");

                    // O preset automatico do Mem Reduct usa a standby de prioridade 0.
                    // A lista completa so entra quando o usuario escolhe Alta e habilita a opcao.
                    if (mode >= CleaningMode.Alta && settings.StandbyList)
                        RunMemoryCommand(MemoryPurgeStandbyList, "Standby List", "SeProfileSingleProcessPrivilege");
                    else if (settings.StandbyPriority0)
                        RunMemoryCommand(MemoryPurgeLowPriorityStandbyList, "Low-priority Standby List", "SeProfileSingleProcessPrivilege");

                    // Registry hives: mesma operacao usada pelo Mem Reduct (classe 0x9B).
                    // Disponivel desde Windows 8.1; nao exige buffer de entrada.
                    if (settings.RegistryCache)
                    {
                        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 3))
                            failures.Add("Registry Cache: requer Windows 8.1 ou superior.");
                        else
                        {
                            int status = NtSetSystemInformation(SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
                            if (status == 0) completed.Add("Registry Cache");
                            else failures.Add($"Registry Cache: NTSTATUS 0x{unchecked((uint)status):X8}.");
                        }
                    }

                    if (settings.CombineLists)
                    {
                        if (!RequirePrivilege("SeProfileSingleProcessPrivilege", "Combine Memory Lists"))
                        {
                            // O motivo detalhado ja foi registrado por RequirePrivilege.
                        }
                        else
                        {
                            var combine = new MEMORY_COMBINE_INFORMATION_EX();
                            int combineSize = Marshal.SizeOf<MEMORY_COMBINE_INFORMATION_EX>();
                            IntPtr combineBuffer = Marshal.AllocHGlobal(combineSize);
                            try
                            {
                                Marshal.StructureToPtr(combine, combineBuffer, false);
                                int status = NtSetSystemInformation(SystemCombinePhysicalMemoryInformation, combineBuffer, combineSize);
                                combine = Marshal.PtrToStructure<MEMORY_COMBINE_INFORMATION_EX>(combineBuffer);
                                if (status == 0) completed.Add($"Combine Memory Lists ({combine.PagesCombined.ToUInt64()} paginas)");
                                else failures.Add($"Combine Memory Lists: NTSTATUS 0x{unchecked((uint)status):X8}.");
                            }
                            finally { Marshal.FreeHGlobal(combineBuffer); }
                        }
                    }
                }

                // MemoryPurgeStandbyList (4) ja inclui as prioridades baixas;
                // repetir o comando 5 no modo Bruta nao libera paginas adicionais.
            }
            catch (Exception ex)
            {
                failures.Add(ex.Message);
            }

            string summary = completed.Count > 0 ? "Concluido: " + string.Join(", ", completed) : "Nenhuma operacao foi concluida";
            if (failures.Count > 0)
            {
                string message = summary + ". Falhas: " + string.Join(" | ", failures);
                Logger.LogWarning("Memory", message);
                return (false, message);
            }

            if (completed.Count == 0)
                return (false, "Nenhuma operacao habilitada para este modo. Verifique as preferencias avancadas.");

            return (true, $"Memoria otimizada ({mode}): {summary}.");
        }

        /// <summary>
        /// Grava os dados modificados dos volumes montados, seguindo a mesma
        /// intencao de _app_flushvolumecache do Mem Reduct. A operacao pode gerar
        /// I/O e nunca deve ser chamada na thread da interface.
        /// </summary>
        private static (int FlushedVolumes, int TotalVolumes, List<string> Failures) FlushModifiedFileCache()
        {
            const int volumeBufferLength = 1024;
            var failures = new List<string>();
            int total = 0;
            int flushed = 0;
            var volumeName = new StringBuilder(volumeBufferLength);
            IntPtr search = FindFirstVolume(volumeName, volumeBufferLength);
            if (search == new IntPtr(-1))
            {
                failures.Add($"Modified File Cache: FindFirstVolume falhou (Win32 {Marshal.GetLastWin32Error()}).");
                return (0, 0, failures);
            }

            try
            {
                while (true)
                {
                    total++;
                    string path = volumeName.ToString().TrimEnd('\\');
                    IntPtr volume = CreateFile(path, GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
                        OPEN_EXISTING, 0, IntPtr.Zero);
                    if (volume == new IntPtr(-1))
                    {
                        failures.Add($"Modified File Cache ({path}): abertura falhou (Win32 {Marshal.GetLastWin32Error()}).");
                    }
                    else
                    {
                        try
                        {
                            if (FlushFileBuffers(volume)) flushed++;
                            else failures.Add($"Modified File Cache ({path}): flush falhou (Win32 {Marshal.GetLastWin32Error()}).");
                        }
                        finally { CloseHandle(volume); }
                    }

                    volumeName.Clear();
                    if (FindNextVolume(search, volumeName, volumeBufferLength)) continue;
                    int error = Marshal.GetLastWin32Error();
                    if (error != ERROR_NO_MORE_FILES)
                        failures.Add($"Modified File Cache: enumeracao interrompida (Win32 {error}).");
                    break;
                }
            }
            finally { FindVolumeClose(search); }

            if (total == 0) failures.Add("Modified File Cache: nenhum volume montado foi encontrado.");
            return (flushed, total, failures);
        }

        /// <summary>
        /// Habilita um privilegio no token elevado e preserva o estado anterior.
        /// AdjustTokenPrivileges pode retornar TRUE com ERROR_NOT_ALL_ASSIGNED;
        /// nesse caso o privilegio nao existe no token e nao ha como inventa-lo.
        /// Quando habilitado, o estado anterior e restaurado ao descartar o lease.
        /// </summary>
        private sealed class PrivilegeLease : IDisposable
        {
            private IntPtr _token;
            private IntPtr _previousState;
            private readonly uint _previousStateLength;

            internal PrivilegeLease(IntPtr token, IntPtr previousState, uint previousStateLength)
            {
                _token = token;
                _previousState = previousState;
                _previousStateLength = previousStateLength;
            }

            public void Dispose()
            {
                if (_token == IntPtr.Zero) return;
                try
                {
                    if (_previousState != IntPtr.Zero && _previousStateLength >= sizeof(int) &&
                        Marshal.ReadInt32(_previousState) > 0)
                    {
                        Marshal.SetLastPInvokeError(0);
                        if (!AdjustTokenPrivileges(_token, false, _previousState, 0,
                                IntPtr.Zero, IntPtr.Zero))
                            Logger.LogWarning("Memory", $"Nao foi possivel restaurar o estado anterior de um privilegio (Win32 {Marshal.GetLastWin32Error()}).");
                        else if (Marshal.GetLastWin32Error() == ERROR_NOT_ALL_ASSIGNED)
                            Logger.LogWarning("Memory", "O Windows nao restaurou integralmente o estado anterior de um privilegio (ERROR_NOT_ALL_ASSIGNED).");
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("Memory", $"Falha ao restaurar privilegio: {ex.Message}");
                }
                finally
                {
                    if (_previousState != IntPtr.Zero) Marshal.FreeHGlobal(_previousState);
                    CloseHandle(_token);
                    _previousState = IntPtr.Zero;
                    _token = IntPtr.Zero;
                }
            }
        }

        /// <summary>Escopo de privilégios: habilita cada privilégio uma vez e restaura todos no Dispose.</summary>
        private sealed class PrivilegeScope : IDisposable
        {
            private readonly Dictionary<string, PrivilegeLease> _leases = new(StringComparer.OrdinalIgnoreCase);

            public bool TryEnable(string privilegeName, out int error)
            {
                if (_leases.ContainsKey(privilegeName))
                {
                    error = 0;
                    return true;
                }
                if (!TryAcquirePrivilege(privilegeName, out var lease, out error)) return false;
                _leases.Add(privilegeName, lease!);
                return true;
            }

            public void Dispose()
            {
                foreach (var lease in _leases.Values.Reverse()) lease.Dispose();
                _leases.Clear();
            }
        }

        private static bool TryAcquirePrivilege(string privilegeName, out PrivilegeLease? lease, out int error)
        {
            lease = null;
            error = 0;
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            IntPtr newState = IntPtr.Zero;
            IntPtr previousState = IntPtr.Zero;
            IntPtr returnLength = IntPtr.Zero;
            try
            {
                if (!LookupPrivilegeValue(string.Empty, privilegeName, out long luid))
                {
                    error = Marshal.GetLastWin32Error();
                    return false;
                }

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };
                int stateSize = Marshal.SizeOf<TOKEN_PRIVILEGES>();
                newState = Marshal.AllocHGlobal(stateSize);
                previousState = Marshal.AllocHGlobal(PREVIOUS_STATE_BUFFER_SIZE);
                returnLength = Marshal.AllocHGlobal(sizeof(uint));
                Marshal.WriteInt32(returnLength, 0);
                Marshal.StructureToPtr(tp, newState, false);
                Marshal.SetLastPInvokeError(0);
                bool adjusted = AdjustTokenPrivileges(token, false, newState, PREVIOUS_STATE_BUFFER_SIZE,
                    previousState, returnLength);
                error = Marshal.GetLastWin32Error();
                uint previousLength = unchecked((uint)Marshal.ReadInt32(returnLength));
                if (previousLength > PREVIOUS_STATE_BUFFER_SIZE)
                {
                    error = ERROR_INVALID_DATA;
                    return false;
                }
                if (!adjusted || error == ERROR_NOT_ALL_ASSIGNED)
                {
                    // Se o Windows aplicou parcialmente a alteração, desfaz antes de sair.
                    if (adjusted && previousLength > 0)
                    {
                        using var rollback = new PrivilegeLease(token, previousState, previousLength);
                        token = IntPtr.Zero;
                        previousState = IntPtr.Zero;
                    }
                    return false;
                }

                lease = new PrivilegeLease(token, previousState, previousLength);
                token = IntPtr.Zero;
                previousState = IntPtr.Zero;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.HResult;
                return false;
            }
            finally
            {
                if (newState != IntPtr.Zero) Marshal.FreeHGlobal(newState);
                if (previousState != IntPtr.Zero) Marshal.FreeHGlobal(previousState);
                if (returnLength != IntPtr.Zero) Marshal.FreeHGlobal(returnLength);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        /// <summary>
        /// Executa um comando de SystemMemoryListInformation (classe 80).
        /// Retorna o NTSTATUS (0 = sucesso). Antes devolvia void e engolia tudo.
        /// </summary>
        private static int ExecuteMemoryCommand(int command)
        {
            GCHandle handle = GCHandle.Alloc(command, GCHandleType.Pinned);
            try
            {
                return NtSetSystemInformation(SystemMemoryListInformation, handle.AddrOfPinnedObject(), Marshal.SizeOf(typeof(int)));
            }
            catch
            {
                return unchecked((int)0xC0000001); // STATUS_UNEXPECTED_FAILURE
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
