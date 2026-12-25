using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace KitLugia.Core.TaskManager
{
    /// <summary>Configuracao de limite de disco por processo (persistida no Registro).</summary>
    public sealed class DiskProcessLimitConfig
    {
        public string ProcessName { get; set; } = "";
        public int LimitPercent { get; set; } = 50;
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// Guarda os limites de disco por processo em HKCU\Software\KitLugia\DiskGuard\Processes.
    /// Cada subchave e' o nome do processo (sem .exe) com LimitPercent e Enabled.
    /// </summary>
    public static class DiskLimitStore
    {
        private const string RootPath = @"Software\KitLugia\DiskGuard\Processes";

        public static List<DiskProcessLimitConfig> GetAll()
        {
            var list = new List<DiskProcessLimitConfig>();
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(RootPath);
                if (root == null) return list;
                foreach (var name in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(name);
                    if (k == null) continue;
                    list.Add(new DiskProcessLimitConfig
                    {
                        ProcessName = name,
                        LimitPercent = Math.Clamp(Convert.ToInt32(k.GetValue("LimitPercent", 50)), 10, 90),
                        Enabled = Convert.ToInt32(k.GetValue("Enabled", 1)) == 1
                    });
                }
            }
            catch { }
            return list;
        }

        public static DiskProcessLimitConfig? Get(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey($@"{RootPath}\{processName}");
                if (k == null) return null;
                return new DiskProcessLimitConfig
                {
                    ProcessName = processName,
                    LimitPercent = Math.Clamp(Convert.ToInt32(k.GetValue("LimitPercent", 50)), 10, 90),
                    Enabled = Convert.ToInt32(k.GetValue("Enabled", 1)) == 1
                };
            }
            catch { return null; }
        }

        public static void Save(DiskProcessLimitConfig cfg)
        {
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ProcessName)) return;
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey($@"{RootPath}\{cfg.ProcessName}");
                k?.SetValue("LimitPercent", Math.Clamp(cfg.LimitPercent, 10, 90), RegistryValueKind.DWord);
                k?.SetValue("Enabled", cfg.Enabled ? 1 : 0, RegistryValueKind.DWord);
            }
            catch { }
        }

        public static void Remove(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return;
            try { Registry.CurrentUser.DeleteSubKeyTree($@"{RootPath}\{processName}", throwOnMissingSubKey: false); }
            catch { }
        }
    }
}
