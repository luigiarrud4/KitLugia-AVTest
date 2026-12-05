using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;

namespace KitLugia.Core
{
    /// <summary>
    /// Gerencia limpeza de cache de navegadores populares.
    /// Suporta Chrome, Edge, Firefox, Opera, Brave e Vivaldi.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class BrowserCacheManager
    {
        public record BrowserCacheResult(string BrowserName, long BytesFreed, int FilesDeleted, bool Found, string Message, int FailedItems = 0);

        /// <summary>
        /// Retorna todos os navegadores detectados no sistema com seus tamanhos de cache.
        /// </summary>
        public static List<BrowserInfo> GetDetectedBrowsers()
        {
            var browsers = new List<BrowserInfo>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            var definitions = GetBrowserDefinitions(localAppData, appData);

            foreach (var def in definitions)
            {
                long cacheSize = 0;
                bool found = false;

                foreach (var cachePath in def.CachePaths)
                {
                    if (Directory.Exists(cachePath))
                    {
                        found = true;
                        cacheSize += GetDirectorySize(cachePath);
                    }
                }

                if (found)
                {
                    browsers.Add(new BrowserInfo
                    {
                        Name = def.Name,
                        Icon = def.Icon,
                        CacheSizeBytes = cacheSize,
                        CachePaths = def.CachePaths,
                        IsInstalled = found
                    });
                }
            }

            return browsers;
        }

        /// <summary>
        /// Limpa o cache de um navegador específico.
        /// </summary>
        public static BrowserCacheResult CleanBrowserCache(string browserName, Action<string>? progress = null)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            var definitions = GetBrowserDefinitions(localAppData, appData);
            var def = definitions.Find(d => d.Name.Equals(browserName, StringComparison.OrdinalIgnoreCase));

            if (def == null)
                return new BrowserCacheResult(browserName, 0, 0, false, $"Navegador '{browserName}' não encontrado.");

            long totalBytes = 0;
            int totalFiles = 0;
            int failedItems = 0;
            bool anyFound = false;

            foreach (var cachePath in def.CachePaths)
            {
                if (!Directory.Exists(cachePath)) continue;
                anyFound = true;
                progress?.Invoke($"Limpando {def.Name}: {Path.GetFileName(cachePath)}...");

                var result = Toolbox.CleanDirectory(cachePath, $"{def.Name} Cache", progress, minimumAge: TimeSpan.FromHours(1));
                totalBytes += result.BytesFreed;
                totalFiles += result.FilesDeleted;
                failedItems += CountBlockedItems(result.BlockedFiles);
            }

            if (!anyFound)
                return new BrowserCacheResult(browserName, 0, 0, false, $"{browserName} não está instalado ou cache não encontrado.");

            string sizeMb = (totalBytes / 1024.0 / 1024.0).ToString("N2");
            string message = $"{browserName}: {totalFiles} arquivos removidos ({sizeMb} MB liberados).";
            if (failedItems > 0) message += $" {failedItems} arquivo(s)/pasta(s) não removido(s) — em uso ou sem permissão.";
            return new BrowserCacheResult(browserName, totalBytes, totalFiles, true, message, failedItems);
        }

        private static int CountBlockedItems(List<string> blocked)
        {
            if (blocked.Count == 0) return 0;
            string? summary = blocked.Find(line => line.StartsWith("... e mais ", StringComparison.Ordinal));
            if (summary == null) return blocked.Count;

            string[] parts = summary.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int additional = parts.Length > 3 && int.TryParse(parts[3], out int parsed) ? parsed : 0;
            return Math.Max(0, blocked.Count - 1) + additional;
        }

        /// <summary>
        /// Limpa o cache de todos os navegadores detectados.
        /// </summary>
        public static (long TotalBytes, int TotalFiles, List<BrowserCacheResult> Results) CleanAllBrowserCaches(Action<string>? progress = null)
        {
            var browsers = GetDetectedBrowsers();
            var results = new List<BrowserCacheResult>();
            long totalBytes = 0;
            int totalFiles = 0;

            foreach (var browser in browsers)
            {
                progress?.Invoke($"Limpando {browser.Name}...");
                var result = CleanBrowserCache(browser.Name, progress);
                results.Add(result);
                totalBytes += result.BytesFreed;
                totalFiles += result.FilesDeleted;
            }

            return (totalBytes, totalFiles, results);
        }

        // ─── Helpers ────────────────────────────────────────────────────────────

        private static long GetDirectorySize(string path)
        {
            try
            {
                DirectoryInfo? ancestor = new DirectoryInfo(Path.GetFullPath(path));
                while (ancestor != null)
                {
                    if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                        return 0;
                    ancestor = ancestor.Parent;
                }

                long size = 0;
                var pending = new Stack<(string Path, int Depth)>();
                pending.Push((path, 0));
                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    if (current.Depth > 50) continue;

                    // Reutiliza o lote Win32/Rust também no preview de tamanho:
                    // os metadados já vêm da enumeração, evitando FileInfo por
                    // arquivo. O fallback abaixo preserva o comportamento .NET.
                    if (NativeCleanupEnumerator.TryEnumerate(current.Path, out var nativeEntries))
                    {
                        foreach (var entry in nativeEntries)
                        {
                            if (entry.IsDirectory || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            size += entry.Size;
                        }

                        foreach (var entry in nativeEntries)
                        {
                            if (!entry.IsDirectory || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            pending.Push((Path.Combine(current.Path, entry.Name), current.Depth + 1));
                        }
                        continue;
                    }

                    foreach (var file in Directory.EnumerateFiles(current.Path, "*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                                size += info.Length;
                        }
                        catch { /* arquivo inacessível durante enumeração — ignora */ }
                    }

                    foreach (var directory in Directory.EnumerateDirectories(current.Path, "*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var info = new DirectoryInfo(directory);
                            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push((directory, current.Depth + 1));
                        }
                        catch { /* junction, pasta inacessível ou removida durante a varredura */ }
                    }
                }
                return size;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // Pasta protegida/em uso — irrelevante para o cálculo do cache
                return 0;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Unknown", $"GetDirectorySize({path}): {ex.Message}");
                return 0;
            }
        }

        private record BrowserDefinition(string Name, string Icon, List<string> CachePaths);

        private static List<BrowserDefinition> GetBrowserDefinitions(string localAppData, string appData)
        {
            return new List<BrowserDefinition>
            {
                new("Google Chrome", "🌐", new List<string>
                    (GetChromiumCachePaths(Path.Combine(localAppData, @"Google\Chrome\User Data")))),
                new("Microsoft Edge", "🔷", new List<string>
                    (GetChromiumCachePaths(Path.Combine(localAppData, @"Microsoft\Edge\User Data")))),
                new("Mozilla Firefox", "🦊", new List<string>
                    (GetFirefoxCachePaths())),
                new("Opera", "🎭", new List<string>
                    (GetOperaCachePaths(appData))),
                new("Brave", "🦁", new List<string>
                    (GetChromiumCachePaths(Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\User Data")))),
                new("Vivaldi", "🎵", new List<string>
                    (GetChromiumCachePaths(Path.Combine(localAppData, @"Vivaldi\User Data")))),
                new("Internet Explorer", "🌍", new List<string>
                {
                    Path.Combine(localAppData, @"Microsoft\Windows\INetCache"),
                    Path.Combine(localAppData, @"Microsoft\Windows\Temporary Internet Files"),
                }),
            };
        }

        private static List<string> GetChromiumCachePaths(string userDataPath)
        {
            var paths = new List<string>();
            if (!Directory.Exists(userDataPath)) return paths;

            paths.Add(Path.Combine(userDataPath, "ShaderCache"));
            paths.Add(Path.Combine(userDataPath, "GrShaderCache"));

            foreach (var profilePath in Directory.EnumerateDirectories(userDataPath))
            {
                string profileName = Path.GetFileName(profilePath);
                bool isUserProfile =
                    profileName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    profileName.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase) ||
                    profileName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);

                if (!isUserProfile) continue;

                paths.Add(Path.Combine(profilePath, "Cache"));
                paths.Add(Path.Combine(profilePath, "Code Cache"));
                paths.Add(Path.Combine(profilePath, "GPUCache"));
                paths.Add(Path.Combine(profilePath, "Media Cache"));
            }

            return paths;
        }

        private static List<string> GetOperaCachePaths(string appData)
        {
            var paths = new List<string>();
            string operaRoot = Path.Combine(appData, "Opera Software");
            if (!Directory.Exists(operaRoot)) return paths;

            foreach (var profilePath in Directory.EnumerateDirectories(operaRoot))
            {
                paths.Add(Path.Combine(profilePath, "Cache"));
                paths.Add(Path.Combine(profilePath, "Code Cache"));
                paths.Add(Path.Combine(profilePath, "GPUCache"));
            }

            return paths;
        }

        private static List<string> GetFirefoxCachePaths()
        {
            var paths = new List<string>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string profilesPath = Path.Combine(localAppData, @"Mozilla\Firefox\Profiles");
            if (!Directory.Exists(profilesPath)) return paths;

            foreach (var dir in Directory.EnumerateDirectories(profilesPath))
            {
                string cachePath = Path.Combine(dir, "cache2");
                string startupCachePath = Path.Combine(dir, "startupCache");
                if (Directory.Exists(cachePath)) paths.Add(cachePath);
                if (Directory.Exists(startupCachePath)) paths.Add(startupCachePath);
            }
            return paths;
        }
    }

    public class BrowserInfo
    {
        public string Name { get; set; } = "";
        public string Icon { get; set; } = "🌐";
        public long CacheSizeBytes { get; set; }
        public List<string> CachePaths { get; set; } = new();
        public bool IsInstalled { get; set; }
        public string CachePathsFormatted => string.Join(Environment.NewLine, CachePaths);
        public string CacheSizeFormatted => CacheSizeBytes switch
        {
            >= 1_073_741_824 => $"{CacheSizeBytes / 1_073_741_824.0:N1} GB",
            >= 1_048_576 => $"{CacheSizeBytes / 1_048_576.0:N1} MB",
            >= 1_024 => $"{CacheSizeBytes / 1_024.0:N1} KB",
            _ => $"{CacheSizeBytes} B"
        };
    }
}
