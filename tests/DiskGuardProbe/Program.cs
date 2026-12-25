using KitLugia.Core.TaskManager;

var proc = System.Diagnostics.Process.Start("notepad.exe")!;
try
{
    Console.WriteLine($"notepad pid={proc.Id} vivo={!proc.HasExited}");
    bool ok = DiskIoGuard.ThrottleManually(proc.Id, "notepad");
    Console.WriteLine($"ThrottleManually={ok} IsManual={DiskIoGuard.IsManualThrottled(proc.Id)}");
    Thread.Sleep(700);
    Console.WriteLine($"apos 700ms: vivo={!proc.HasExited} IsThrottled={DiskIoGuard.IsThrottled(proc.Id)}");
    DiskIoGuard.ReleaseManual(proc.Id);
    Thread.Sleep(300);
    Console.WriteLine($"apos liberar: IsManual={DiskIoGuard.IsManualThrottled(proc.Id)} IsThrottled={DiskIoGuard.IsThrottled(proc.Id)}");

    // Limite salvo por processo (DiskLimitStore -> SetConfiguredProcesses)
    DiskIoGuard.SetConfiguredProcesses(new (string, int)[] { ("notepad", 40) });
    Thread.Sleep(400);
    Console.WriteLine($"config 40%: IsThrottled={DiskIoGuard.IsThrottled(proc.Id)} IsManual={DiskIoGuard.IsManualThrottled(proc.Id)}");
    DiskIoGuard.SetConfiguredProcesses(Array.Empty<(string, int)>());
    Thread.Sleep(400);
    Console.WriteLine($"config removida: IsThrottled={DiskIoGuard.IsThrottled(proc.Id)}");
}
finally
{
    try { if (!proc.HasExited) proc.Kill(); } catch { }
}
