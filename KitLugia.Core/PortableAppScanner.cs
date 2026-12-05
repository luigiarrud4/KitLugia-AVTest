using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace KitLugia.Core
{
    public class PortableAppEntry
    {
        public string Name { get; set; } = string.Empty;
        public string FolderPath { get; set; } = string.Empty;
        public string MainExecutable { get; set; } = string.Empty;
        public long TotalSizeBytes { get; set; }
        public string TotalSizeFormatted => TotalSizeBytes switch
        {
            >= 1_073_741_824 => $"{TotalSizeBytes / 1_073_741_824.0:N1} GB",
            >= 1_048_576 => $"{TotalSizeBytes / 1_048_576.0:N1} MB",
            >= 1_024 => $"{TotalSizeBytes / 1_024.0:N1} KB",
            _ => $"{TotalSizeBytes} B"
        };
        public DateTime LastModified { get; set; }
        public int Confidence { get; set; }
        public string ConfidenceLabel => Confidence switch
        {
            >= 80 => "Alta",
            >= 50 => "Média",
            _ => "Baixa"
        };
    }

    public static class PortableAppScanner
    {
        private static readonly HashSet<string> _excludedFolderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "System32", "SysWOW64", "Program Files", "Program Files (x86)",
            "ProgramData", "AppData", "Application Data", "Config.Msi", "PerfLogs",
            "Recovery", "System Volume Information", "$Recycle.Bin", "$WinREAgent",
            "Microsoft", "Common Files", "MSBuild", "Microsoft.NET", "Assembly",
            "node_modules", ".git", ".svn", ".vs", "packages",
            "Packages", "Temp", "IsolatedStorage", "MicrosoftEdge", "cache",
            "Caches", "Logs", "logs", "Temporary Internet Files"
        };

        private static readonly HashSet<string> _installerExePrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "setup", "install", "uninstall", "vcredist", "dotnet", "dxsetup",
            "directx", "oemsetup", "autorun"
        };

        private static readonly HashSet<string> _subtreeSkipNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", ".svn", ".vs", "packages", "Package Cache",
            "cache", "Caches", "Logs", "logs", "Temp", "IsolatedStorage",
            "$Recycle.Bin", "System Volume Information", "Config.Msi", "Windows",
            "System32", "SysWOW64", "ProgramData", "Program Files", "Program Files (x86)",
            "Recovery", "MSBuild", "Microsoft.NET", "Assembly", "MicrosoftEdge",
            "Temporary Internet Files",
            "Application Data", "Local Settings", "My Documents", "NetHood",
            "PrintHood", "Recent", "SendTo", "Templates", "Start Menu"
        };

        private const int MaxDepth = 10;

        private const int FILE_ATTRIBUTE_DIRECTORY = 0x10;
        private const int FILE_ATTRIBUTE_HIDDEN = 0x2;
        private const int FILE_ATTRIBUTE_SYSTEM = 0x4;
        private const int FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
        private const int SkippedAttributes = FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_REPARSE_POINT;
        private const uint FIND_FIRST_EX_LARGE_FETCH = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct Win32FindData
        {
            public uint dwFileAttributes;
            public long ftCreationTime;
            public long ftLastAccessTime;
            public long ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(
            string lpFileName, int fInfoLevelId, out Win32FindData lpFindFileData,
            int fSearchOp, IntPtr lpSearchFilter, uint dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr hFindFile, out Win32FindData lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr hFindFile);

        private static readonly IntPtr InvalidHandleValue = new(-1);

        private static IEnumerable<(string Name, long Size, bool IsDir, long LastWriteFileTime)> EnumerateDirNative(string dir)
        {
            IntPtr handle = FindFirstFileExW(
                dir + "\\*", 1 /*FindExInfoBasic*/, out var data, 1 /*FindExSearchNameMatch*/,
                IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);

            if (handle == InvalidHandleValue) yield break;

            try
            {
                do
                {
                    if ((data.dwFileAttributes & SkippedAttributes) != 0) continue;
                    if (data.cFileName == "." || data.cFileName == "..") continue;
                    bool isDir = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    long size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                    yield return (data.cFileName, size, isDir, data.ftLastWriteTime);
                }
                while (FindNextFileW(handle, out data));
            }
            finally
            {
                FindClose(handle);
            }
        }

        private readonly struct Candidate
        {
            public readonly bool IsMft;
            public readonly uint Rec;
            public readonly string FolderPath;
            public readonly MftIndex? Index;

            public Candidate(bool isMft, uint rec, string folderPath, MftIndex? index)
            {
                IsMft = isMft;
                Rec = rec;
                FolderPath = folderPath;
                Index = index;
            }
        }

        // includeUserProfile: pastas do usuario no drive de sistema (Desktop,
        // Downloads, Documentos, AppData). driveRoots: raizes de disco extras a
        // varrer ("D:\\"). driveRoots=null mantem o comportamento antigo (todos
        // os discos fixos exceto o de sistema); array vazio = so o perfil.
        public static List<PortableAppEntry> Scan(Action<int, int>? progress = null, CancellationToken ct = default, Action<string>? status = null, bool includeUserProfile = true, string[]? driveRoots = null)
        {
            // Cancelado ANTES de comecar (o usuario ja trocou de pagina): nao faz nem o
            // scan de MFT (na primeira vez leva ~20 s) e devolve vazio na hora.
            if (ct.IsCancellationRequested) return new List<PortableAppEntry>();

            // Heap limpo antes do scan: o parse do MFT aloca centenas de MB e o
            // primeiro GC cairia bem no meio dele. Coletar agora (background)
            // atrasa a primeira coleta para depois do pico de alocacao.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var installedPaths = GetInstalledProgramPaths();
            var scanLocations = GetScanLocations(includeUserProfile, driveRoots);
            Logger.Log($"[Portatil] Scan iniciado: {scanLocations.Length} local(is) de scan");
            var scannedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<Candidate>();
            var results = new List<PortableAppEntry>();

            // Preferencial: percorre o indice persistente e calcula os resumos
            // inteiramente no Rust. O MFT completo nao vira MftEntry[] no C#.
            var volumeGroups = scanLocations
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .GroupBy(l => (Path.GetPathRoot(l) ?? l).TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase);
            foreach (var volumeGroup in volumeGroups)
            {
                string volumeRoot = volumeGroup.Key;
                string[] groupLocations = volumeGroup.ToArray();
                if (ct.IsCancellationRequested) break;

                bool nativeOk = NativeMft.TryScanPortableCandidates(
                    volumeRoot, groupLocations, _excludedFolderNames, _subtreeSkipNames,
                    ct, status, progress, out var nativeCandidates, out var prefixStatus,
                    out bool nativeCancelled);

                if (nativeOk && (prefixStatus.Length == groupLocations.Length || nativeCancelled))
                {
                    Logger.Log($"[Portatil] {volumeRoot} -> Rust direto: {nativeCandidates.Count:N0} resumo(s), sem copiar o índice MFT para C#.");
                    if (prefixStatus.Length == groupLocations.Length)
                    {
                        for (int i = 0; i < groupLocations.Length; i++)
                        {
                            string root = groupLocations[i];
                            if (!Directory.Exists(root)) continue;
                            if (prefixStatus[i] == 0)
                            {
                                Logger.Log($"[Portatil] {root} -> scan clássico (prefixo MFT não resolvido)");
                                if (!nativeCancelled && !ct.IsCancellationRequested)
                                    CollectClassicCandidates(root, installedPaths, scannedFolders, candidates);
                            }
                            else
                            {
                                Logger.Log($"[Portatil] {root} -> candidatos analisados no Rust");
                            }
                        }
                    }

                    foreach (var candidate in nativeCandidates)
                    {
                        if ((uint)candidate.PrefixIndex >= (uint)groupLocations.Length) continue;
                        string folderPath = Path.Combine(groupLocations[candidate.PrefixIndex], candidate.FolderName);
                        string fullPath;
                        try { fullPath = Path.GetFullPath(folderPath).TrimEnd('\\'); }
                        catch { continue; }
                        if (installedPaths.Contains(fullPath) || !scannedFolders.Add(fullPath)) continue;

                        // O scanner MFT anterior também retornava FolderPath
                        // quando havia EXE não-instalador de tamanho zero e
                        // nenhum executável podia vencer mainExeSize (0).
                        // Path.Combine com relativo vazio preserva esse caso.
                        string mainExePath = Path.Combine(folderPath, candidate.MainExecutableRelativePath);
                        DateTime lastModified = DateTime.MinValue;
                        if (candidate.LastWriteFileTime != 0)
                        {
                            try { lastModified = DateTime.FromFileTimeUtc(unchecked((long)candidate.LastWriteFileTime)).ToLocalTime(); }
                            catch (ArgumentOutOfRangeException) { }
                        }
                        if (lastModified == DateTime.MinValue && Directory.Exists(folderPath))
                        {
                            try { lastModified = new DirectoryInfo(folderPath).LastWriteTime; }
                            catch { }
                        }

                        var entry = BuildPortableEntry(folderPath, installedPaths,
                            candidate.ExeTopCount, candidate.NonInstallerExeCount,
                            candidate.DllCount, candidate.FileCount, candidate.TotalSizeBytes,
                            mainExePath, candidate.HasUninstaller, candidate.HasConfigFiles,
                            lastModified);
                        if (entry != null) results.Add(entry);
                    }
                    if (nativeCancelled || ct.IsCancellationRequested) break;
                    continue;
                }

                if (nativeOk)
                    Logger.LogWarning("MFT", $"Prefixos inconsistentes em {volumeRoot}; fallback C#.");

                // Fallback por volume: conserva a análise MFT gerenciada antiga.
                var vol = NativeMft.TryScanVolume(volumeRoot, groupLocations, status);
                if (vol == null || vol.VolumeFailed || vol.Index == null)
                {
                    foreach (var root in groupLocations)
                    {
                        if (!Directory.Exists(root)) continue;
                        Logger.Log($"[Portatil] {root} -> scan clássico (volume MFT indisponível)");
                        CollectClassicCandidates(root, installedPaths, scannedFolders, candidates);
                    }
                    continue;
                }

                for (int li = 0; li < groupLocations.Length; li++)
                {
                    string root = groupLocations[li];
                    if (!Directory.Exists(root)) continue;
                    if (li >= vol.PrefixRecs.Length || vol.PrefixRecs[li] == NativeMft.PrefixNotFound)
                    {
                        Logger.Log($"[Portatil] {root} -> scan clássico (prefixo MFT não resolvido)");
                        CollectClassicCandidates(root, installedPaths, scannedFolders, candidates);
                        continue;
                    }
                    uint pr = vol.PrefixRecs[li];
                    Logger.Log($"[Portatil] {root} -> MFT gerenciado (prefixo rec {pr})");
                    var idx = vol.Index;
                    if (pr + 2 >= (uint)idx.Starts.Length)
                    {
                        Logger.Log($"[Portatil] {root} -> scan clássico (prefixo rec {pr} fora dos limites)");
                        CollectClassicCandidates(root, installedPaths, scannedFolders, candidates);
                        continue;
                    }
                    int s = idx.Starts[(int)pr + 1];
                    int e = idx.Starts[(int)pr + 2];
                    if (e > idx.Entries.Length) e = idx.Entries.Length;
                    for (int j = s; j < e; j++)
                    {
                        var child = idx.Entries[j];
                        if ((child.Flags & (MftFlags.Reparse | MftFlags.HiddenSystem)) != 0) continue;
                        if ((child.Flags & MftFlags.Directory) == 0) continue;
                        if (child.Name.StartsWith(".")) continue;
                        if (_excludedFolderNames.Contains(child.Name)) continue;
                        string full = Path.Combine(root, child.Name);
                        if (installedPaths.Contains(Path.GetFullPath(full).TrimEnd('\\'))) continue;
                        if (!scannedFolders.Add(full)) continue;
                        candidates.Add(new Candidate(true, child.Rec, full, idx));
                    }
                }
            }

            if (candidates.Count == 0)
                return results.OrderByDescending(r => r.Confidence)
                              .ThenByDescending(r => r.TotalSizeBytes).ToList();

            Logger.Log($"[Portatil] {candidates.Count} candidato(s) fallback em {sw.Elapsed.TotalSeconds:N1}s - analisando...");
            status?.Invoke($"{candidates.Count:N0} pastas candidatas — analisando fallback...");
            int total = candidates.Count;
            int done = 0;
            var gate = new object();

            // CANCELAMENTO NAO PODE ESCAPAR (25/10/2026). Clicar em Atualizar (ou
            // navegar para outra pagina) no meio do scan cancela o token, e o
            // Parallel.ForEach + os ct.ThrowIfCancellationRequested() de dentro lancam
            // OperationCanceledException. Ela saia daqui, virava a task do chamador e
            // chegava ao handler global/debugger como erro real:
            //   System.OperationCanceledException ... PortableAppScanner.Scan (linha 210)
            //   ... AppsPage.LoadPortableApps (linha 1322)
            // Agora o cancelamento devolve o que JA foi analisado (lista parcial, sem
            // excecao nenhuma) — o usuario vê o resultado em vez de um aviso de erro.
            // A fase de analise tambem aloca muito (decode preguicoso de nomes
            // do MftNameBlob + strings de caminho por pasta). SustainedLowLatency
            // aqui tambem: pausas de GC curtas em vez de freezes de ~2s na UI.
            var prevLatency = System.Runtime.GCSettings.LatencyMode;
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            try
            {
                // Metade dos nucleos na analise: junto com os workers do MFT
                // (que ja usam ~75%), isso deixava a UI sem CPU — a animacao de
                // loading parava junto com a tela.
                var po = new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2)
                };
                Parallel.ForEach(candidates, po, c =>
                {
                    var entry = c.IsMft
                        ? AnalyzeFolderMft(c.Rec, c.FolderPath, c.Index!, installedPaths, ct)
                        : AnalyzeFolder(c.FolderPath, installedPaths, ct);
                    if (entry != null)
                    {
                        lock (gate) results.Add(entry);
                    }
                    if (progress != null)
                    {
                        int d = Interlocked.Increment(ref done);
                        if ((d & 0x3F) == 0 || d == total) progress(d, total);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                Logger.Log($"[Portatil] Scan cancelado pelo usuario ({results.Count} app(s) antes do cancelamento).");
            }
            finally
            {
                System.Runtime.GCSettings.LatencyMode = prevLatency;
            }

            Logger.Log($"[Portatil] {results.Count} app(s) detectado(s) em {sw.Elapsed.TotalSeconds:N1}s");
            return results.OrderByDescending(r => r.Confidence)
                          .ThenByDescending(r => r.TotalSizeBytes)
                          .ToList();
        }

        private static void CollectClassicCandidates(string root, HashSet<string> installedPaths,
            HashSet<string> scannedFolders, List<Candidate> candidates)
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    if (ShouldSkipFolder(dir, installedPaths)) continue;
                    if (scannedFolders.Add(dir)) candidates.Add(new Candidate(false, 0, dir, null));
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        public static (bool success, string message) DeletePortableApp(PortableAppEntry entry)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.FolderPath) || !Directory.Exists(entry.FolderPath))
                    return (false, "Pasta não encontrada.");

                // ANTES: Directory.Delete(folder, true) — permanente, sem backup, sem
                // lixeira e sem guards. Agora vai pelo PerformCleanup (limpeza manual):
                // guards (IsProhibitedLocation / IsTooBroadForDeletion / IsKitLugiaSelfPath
                // / IsExcludedPath), backup obrigatório e envio para a LIXEIRA.
                var r = new DeepUninstaller.UninstallResult();
                DeepUninstaller.PerformCleanup(
                    new List<string> { entry.FolderPath }, new List<string>(), r,
                    displayName: entry.Name, installLocation: entry.FolderPath, forceToRecycleBin: true);

                if (r.DeleteErrors != null && r.DeleteErrors.Count > 0)
                    return (false, $"Erro ao remover {entry.Name}: {string.Join("; ", r.DeleteErrors.Take(2))}");
                return (true, $"{entry.Name} enviado para a Lixeira ({r.FilesDeleted} item(ns)).");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao remover {entry.Name}: {ex.Message}");
            }
        }

        private static string[] GetScanLocations(bool includeUserProfile, string[]? driveRoots)
        {
            var locations = new List<string>();
            string systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\', '/');
            if (includeUserProfile)
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string downloads = Path.Combine(userProfile, "Downloads");
                string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                locations.Add(desktop);
                locations.Add(downloads);
                if (documents != desktop && documents != downloads)
                    locations.Add(documents);

                string localPrograms = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
                if (Directory.Exists(localPrograms))
                    locations.Add(localPrograms);

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData) && Directory.Exists(localAppData))
                    locations.Add(localAppData);

                string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(roamingAppData) && Directory.Exists(roamingAppData))
                    locations.Add(roamingAppData);
            }

            // Raizes de disco: as escolhidas pelo usuario no dialogo, ou (null)
            // todos os fixos prontos exceto o de sistema — comportamento antigo.
            IEnumerable<string> roots;
            if (driveRoots != null)
            {
                roots = driveRoots.Where(r => !string.IsNullOrWhiteSpace(r));
            }
            else
            {
                roots = DriveInfo.GetDrives()
                    .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                    .Select(d => d.RootDirectory.FullName);
            }

            foreach (var root in roots)
            {
                string trimmed = root.TrimEnd('\\', '/');
                if (trimmed.Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                    continue; // a cobertura do drive de sistema e' o perfil do usuario
                if (!Directory.Exists(root)) continue;
                string full = root.EndsWith("\\") || root.EndsWith("/") ? root : root + "\\";
                if (locations.Any(l => string.Equals(l.TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase)))
                    continue;
                locations.Add(full);
            }

            return locations.ToArray();
        }

        private static HashSet<string> GetInstalledProgramPaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            RegistryView[] regViews = { RegistryView.Registry64, RegistryView.Registry32 };

            foreach (var view in regViews)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey? uninstallKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstallKey != null)
                    {
                        foreach (var sub in uninstallKey.GetSubKeyNames())
                        {
                            try
                            {
                                using RegistryKey? appKey = uninstallKey.OpenSubKey(sub);
                                if (appKey != null)
                                {
                                    string? installPath = appKey.GetValue("InstallLocation") as string;
                                    if (!string.IsNullOrEmpty(installPath) && Directory.Exists(installPath))
                                        paths.Add(Path.GetFullPath(installPath).TrimEnd('\\'));
                                }
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return paths;
        }

        private static bool ShouldSkipFolder(string folderPath, HashSet<string> installedPaths)
        {
            string folderName = Path.GetFileName(folderPath);

            if (_excludedFolderNames.Contains(folderName)) return true;

            if (installedPaths.Contains(Path.GetFullPath(folderPath).TrimEnd('\\'))) return true;

            var dirInfo = new DirectoryInfo(folderPath);
            if ((dirInfo.Attributes & FileAttributes.Hidden) == FileAttributes.Hidden ||
                (dirInfo.Attributes & FileAttributes.System) == FileAttributes.System)
                return true;

            if (dirInfo.Name.StartsWith(".")) return true;

            return false;
        }

        private static PortableAppEntry? AnalyzeFolder(string folderPath, HashSet<string> installedPaths, CancellationToken ct = default)
        {
            try
            {
                int exeTopCount = 0, nonInstallerExeCount = 0, dllCount = 0, fileCount = 0;
                long totalBytes = 0, mainExeSize = 0;
                string mainExePath = "";
                bool hasUninsExe = false, hasConfigFiles = false;

                var stack = new Stack<(string Dir, int Depth)>();
                stack.Push((folderPath, 0));

                while (stack.Count > 0)
                {
                    var (dir, depth) = stack.Pop();
                    if (depth > MaxDepth) continue;
                    ct.ThrowIfCancellationRequested();

                    foreach (var (name, size, isDir, _) in EnumerateDirNative(dir))
                    {
                        if (isDir)
                        {
                            string sub = Path.Combine(dir, name);
                            if (ShouldSkipSubtree(sub)) continue;
                            stack.Push((sub, depth + 1));
                            continue;
                        }

                        totalBytes += size;
                        fileCount++;
                        string ext = Path.GetExtension(name);
                        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) dllCount++;
                        else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            if (depth == 0) exeTopCount++;
                            if (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) hasUninsExe = true;
                            bool isInstaller = _installerExePrefixes.Any(p =>
                                name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                            if (!isInstaller)
                            {
                                nonInstallerExeCount++;
                                if (size > mainExeSize)
                                {
                                    mainExeSize = size;
                                    mainExePath = Path.Combine(dir, name);
                                }
                            }
                        }
                        if (IsConfigFile(name)) hasConfigFiles = true;
                    }
                }

                DateTime lastModified = Directory.Exists(folderPath)
                    ? new DirectoryInfo(folderPath).LastWriteTime
                    : DateTime.MinValue;
                return BuildPortableEntry(folderPath, installedPaths, exeTopCount, nonInstallerExeCount,
                    dllCount, fileCount, totalBytes, mainExePath, hasUninsExe, hasConfigFiles,
                    lastModified);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        private static PortableAppEntry? AnalyzeFolderMft(uint dirRec, string folderPath,
            MftIndex index, HashSet<string> installedPaths, CancellationToken ct = default)
        {
            try
            {
                int exeTopCount = 0, nonInstallerExeCount = 0, dllCount = 0, fileCount = 0;
                long totalBytes = 0, mainExeSize = 0;
                string mainExeName = "", mainExeRelPath = "";
                bool hasUninsExe = false, hasConfigFiles = false;

                var stack = new Stack<(uint Rec, int Depth, string RelDir)>();
                stack.Push((dirRec, 0, ""));

                while (stack.Count > 0)
                {
                    var (rec, depth, relDir) = stack.Pop();
                    if (depth > MaxDepth) continue;
                    ct.ThrowIfCancellationRequested();

                    int s = index.Starts[(int)rec + 1];
                    int e = index.Starts[(int)rec + 2];
                    if (e > index.Entries.Length) e = index.Entries.Length;
                    for (int j = s; j < e; j++)
                    {
                        var c = index.Entries[j];
                        if ((c.Flags & (MftFlags.Reparse | MftFlags.HiddenSystem)) != 0) continue;
                        if ((c.Flags & MftFlags.Directory) != 0)
                        {
                            if (_subtreeSkipNames.Contains(c.Name) || c.Name.StartsWith(".")) continue;
                            stack.Push((c.Rec, depth + 1, relDir + c.Name + "\\"));
                            continue;
                        }

                        totalBytes += (long)c.Size;
                        fileCount++;
                        string ext = Path.GetExtension(c.Name);
                        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) dllCount++;
                        else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            if (depth == 0) exeTopCount++;
                            if (c.Name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) hasUninsExe = true;
                            bool isInstaller = _installerExePrefixes.Any(p =>
                                c.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                            if (!isInstaller)
                            {
                                nonInstallerExeCount++;
                                if ((long)c.Size > mainExeSize)
                                {
                                    mainExeSize = (long)c.Size;
                                    mainExeName = c.Name;
                                    mainExeRelPath = relDir;
                                }
                            }
                        }
                        if (IsConfigFile(c.Name)) hasConfigFiles = true;
                    }
                }

                string mainExePath = Path.Combine(folderPath, mainExeRelPath, mainExeName);
                int self = index.RecToIdx[(int)dirRec];
                DateTime lastModified;
                if (self >= 0)
                {
                    lastModified = DateTime.FromFileTimeUtc(
                        (long)index.Entries[self].LastWrite).ToLocalTime();
                }
                else if (Directory.Exists(folderPath))
                {
                    lastModified = new DirectoryInfo(folderPath).LastWriteTime;
                }
                else
                {
                    lastModified = DateTime.MinValue;
                }
                return BuildPortableEntry(folderPath, installedPaths, exeTopCount, nonInstallerExeCount,
                    dllCount, fileCount, totalBytes, mainExePath, hasUninsExe, hasConfigFiles, lastModified);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        private static PortableAppEntry? BuildPortableEntry(string folderPath,
            HashSet<string> installedPaths, int exeTopCount, int nonInstallerExeCount,
            int dllCount, int fileCount, long totalBytes, string mainExePath,
            bool hasUninsExe, bool hasConfigFiles, DateTime lastModified)
        {
            if (exeTopCount == 0) return null;
            if (nonInstallerExeCount == 0) return null;
            if (totalBytes < 1_048_576) return null;

            int confidence = 0;
            if (dllCount >= 3) confidence += 30;
            else if (dllCount >= 1) confidence += 15;

            if (nonInstallerExeCount >= 1 && fileCount >= 10) confidence += 20;
            if (totalBytes >= 10_485_760) confidence += 15;
            else if (totalBytes >= 5_242_880) confidence += 10;

            if (hasUninsExe) confidence -= 30;

            if (hasConfigFiles) confidence += 10;

            if (exeTopCount == 1) confidence += 10;

            if (installedPaths.Contains(Path.GetFullPath(folderPath).TrimEnd('\\')))
                return null;

            confidence = Math.Clamp(confidence, 0, 100);
            if (confidence < 30) return null;

            string appName = Path.GetFileNameWithoutExtension(Path.GetFileName(mainExePath));
            if (appName.Length < 2) appName = Path.GetFileName(folderPath);

            return new PortableAppEntry
            {
                Name = appName,
                FolderPath = folderPath,
                MainExecutable = mainExePath,
                TotalSizeBytes = totalBytes,
                LastModified = lastModified,
                Confidence = confidence
            };
        }

        private static bool ShouldSkipSubtree(string dir)
        {
            string name = Path.GetFileName(dir);
            return _subtreeSkipNames.Contains(name) || name.StartsWith('.');
        }

        private static bool IsConfigFile(string name)
        {
            return name.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("settings.ini", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase);
        }
    }
}
