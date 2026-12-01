// VramProbe — diagnóstico READ-ONLY do tweak de VRAM da TweaksPage.
// Reproduz exatamente o caminho da UI: GetAllGpuInfo (filtro de GPU virtual +
// resolucao PNP-first) -> leitura de DedicatedSegmentSize -> GetRecommendedVramMb.
// Nao escreve nada no registro.
using System;
using System.Collections.Generic;
using Microsoft.Win32;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine($"[{(ok ? "OK" : "FALHA")}] {name}: {detail}");
        if (ok) _pass++; else _fail++;
    }

    [STAThread]
    private static int Main()
    {
        Console.WriteLine("=== VRAM PROBE (read-only) ===\n");

        // 1. Enumeracao crua do WMI (o mesmo SELECT do EnumerateRealVideoControllers)
        var raw = new List<(string Name, string PnpId)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController");
            foreach (System.Management.ManagementObject obj in searcher.Get())
                using (obj)
                    raw.Add((obj["Name"]?.ToString() ?? "(vazio)", obj["PNPDeviceID"]?.ToString() ?? ""));
        }
        catch (Exception ex) { Console.WriteLine($"WMI ERRO: {ex.Message}"); }
        Console.WriteLine($"[WMI] {raw.Count} controlador(es) de video:");
        foreach (var (name, pnp) in raw)
        {
            bool virtualAdapter = KitLugia.Core.SystemTweaks.IsVirtualDisplayAdapter(name, pnp);
            Console.WriteLine($"      - {name} | PNP={pnp} | {(virtualAdapter ? "VIRTUAL (filtrado)" : "real")}");
        }
        Console.WriteLine();

        // 2. O caminho EXATO da TweaksPage: GetAllGpuInfo
        var gpus = KitLugia.Core.SystemTweaks.GetAllGpuInfo();
        Console.WriteLine($"[GetAllGpuInfo] {gpus.Count} GPU(s) listada(s) na pagina:");
        double ram = KitLugia.Core.SystemUtils.GetTotalSystemRamGB();
        int rec = KitLugia.Core.SystemTweaks.GetRecommendedVramMb(ram);
        Console.WriteLine($"      RAM total: {ram:F1} GB -> recomendado: {rec} MB");

        foreach (var gpu in gpus)
        {
            Console.WriteLine($"\n   GPU: {gpu.Name}");
            Console.WriteLine($"      PNP:  {gpu.PnpDeviceId}");
            Console.WriteLine($"      RegPath: {(string.IsNullOrEmpty(gpu.RegPath) ? "(NAO ENCONTRADO)" : gpu.RegPath)}");

            if (string.IsNullOrEmpty(gpu.RegPath))
            {
                Check("ResolveRegPath", false, "UI mostrara 'será criado ao ativar' e o toggle usara o fluxo CREATE:");
                continue;
            }

            var val = Registry.GetValue(gpu.RegPath, "DedicatedSegmentSize", null);
            Console.WriteLine($"      DedicatedSegmentSize: {(val == null ? "(ausente)" : $"{Convert.ToInt32(val)} MB")}");
            Check("LeituraVram", true, val == null ? "valor ausente (estado Padrao)" : $"{Convert.ToInt32(val)} MB");
        }

        // 3. Resolucao manual dos slots de classe de video (para comparar com o WMI)
        Console.WriteLine("\n[Slots de classe] HKLM\\SYSTEM\\...\\Class\\{4d36e968-...}:");
        string regBase = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(regBase);
            if (baseKey == null) Console.WriteLine("      (chave base ausente)");
            else
                foreach (var slot in baseKey.GetSubKeyNames())
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(slot, @"^\d{4}$")) continue;
                    using var k = baseKey.OpenSubKey(slot);
                    if (k == null) continue;
                    string desc = k.GetValue("DriverDesc")?.ToString() ?? "";
                    string devInst = k.GetValue("DeviceInstance")?.ToString() ?? "";
                    string matchId = k.GetValue("MatchingDeviceId")?.ToString() ?? "";
                    var seg = k.GetValue("DedicatedSegmentSize");
                    Console.WriteLine($"      {slot}: {desc}");
                    if (devInst.Length > 0) Console.WriteLine($"           DeviceInstance={devInst}");
                    if (matchId.Length > 0) Console.WriteLine($"           MatchingDeviceId={matchId}");
                    if (seg != null) Console.WriteLine($"           DedicatedSegmentSize={Convert.ToInt32(seg)} MB");
                }
        }
        catch (Exception ex) { Console.WriteLine($"      ERRO: {ex.Message}"); }

        Console.WriteLine($"\n=== RESULTADO: {_pass} OK / {_fail} FALHA ===");
        return _fail == 0 ? 0 : 1;
    }
}
