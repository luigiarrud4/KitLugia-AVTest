using System.Reflection;
using System.Diagnostics;
using System.Threading;
using KitLugia.Core;

// Auditoria automatizada dos limites de escopo da CleanupPage.
// Só cria e remove arquivos dentro de uma pasta temporária exclusiva do teste.
// Não executa limpeza no perfil do usuário nem altera o Registro.

int passed = 0, failed = 0;
void Check(string name, bool condition, string? detail = null)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}{(detail is null ? "" : $" — {detail}")}");
    if (condition) passed++; else failed++;
}

Console.WriteLine("=== RegistryCleaner: só valores nomeados e sem chaves Uninstall ===");
var uninstall = new RegistryCleaner.RegistryIssue(
    "Programas", "MSI entry", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{GUID}",
    "UninstallString", "MsiExec.exe /I{GUID}", IsSafe: true);
var wholeKey = new RegistryCleaner.RegistryIssue(
    "Programas", "App Path", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\app.exe",
    "", @"C:\Missing\app.exe", IsSafe: true);
var namedValue = new RegistryCleaner.RegistryIssue(
    "Inicialização", "Startup value", @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run",
    "MissingApp", @"C:\Missing\app.exe", IsSafe: false);
Check("chave Uninstall nunca elegível", !RegistryCleaner.CanCleanIssue(uninstall));
Check("remoção de chave inteira nunca elegível", !RegistryCleaner.CanCleanIssue(wholeKey));
Check("valor nomeado de Run permanece elegível para revisão", RegistryCleaner.CanCleanIssue(namedValue));

var isMsi = typeof(RegistryCleaner).GetMethod("IsMsiExecCommand", BindingFlags.NonPublic | BindingFlags.Static)!;
Check("MSI sem aspas identificado", (bool)isMsi.Invoke(null, new object[] { "MsiExec.exe /I{GUID}" })!);
Check("MSI entre aspas identificado", (bool)isMsi.Invoke(null, new object[] { "\"msiexec.exe\" /X{GUID}" })!);
Check("MSI com caminho absoluto identificado", (bool)isMsi.Invoke(null, new object[] { "\"C:\\Windows\\System32\\msiexec.exe\" /I{GUID}" })!);
Check("executável de app não classificado como MSI", !(bool)isMsi.Invoke(null, new object[] { "app-uninstall.exe /S" })!);

Console.WriteLine();
Console.WriteLine("=== Limpeza por padrão: escopo limitado ===");
string root = Path.Combine(Path.GetTempPath(), "KitLugia-CleanupSafetyAudit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    string pf = Path.Combine(root, "sample.pf");
    string other = Path.Combine(root, "keep.tmp");
    string nestedDir = Path.Combine(root, "nested");
    Directory.CreateDirectory(nestedDir);
    string nestedPf = Path.Combine(nestedDir, "nested.pf");
    File.WriteAllText(pf, "prefetch fixture");
    File.WriteAllText(other, "keep fixture");
    File.WriteAllText(nestedPf, "nested fixture");

    var nativeEnumeratorType = typeof(Toolbox).Assembly.GetType("KitLugia.Core.NativeCleanupEnumerator")!;
    var nativeEnumerate = nativeEnumeratorType.GetMethod("TryEnumerate", BindingFlags.Public | BindingFlags.Static)!;
    object?[] nativeArgs = { root, null };
    bool nativeEnumerated = (bool)nativeEnumerate.Invoke(null, nativeArgs)!;
    var nativeEntries = ((System.Collections.IEnumerable)nativeArgs[1]!).Cast<object>().ToList();
    bool nativeMetadataMatches = nativeEntries.Any(entry =>
        (string)entry.GetType().GetProperty("Name")!.GetValue(entry)! == "sample.pf" &&
        (long)entry.GetType().GetProperty("Size")!.GetValue(entry)! == new FileInfo(pf).Length &&
        !(bool)entry.GetType().GetProperty("IsDirectory")!.GetValue(entry)!);
    Check("Rust enumera filhos em lote e retorna metadados corretos",
        nativeEnumerated && nativeMetadataMatches && nativeEntries.Count == 3,
        $"native={nativeEnumerated}; entradas={nativeEntries.Count}");

    var browserSizeMethod = typeof(BrowserCacheManager).GetMethod("GetDirectorySize", BindingFlags.NonPublic | BindingFlags.Static)!;
    long browserExpectedSize = new FileInfo(pf).Length + new FileInfo(other).Length + new FileInfo(nestedPf).Length;
    long browserMeasuredSize = (long)browserSizeMethod.Invoke(null, new object[] { root })!;
    Check("preview de cache do navegador soma metadados Rust em subpastas", browserMeasuredSize == browserExpectedSize,
        $"{browserMeasuredSize}/{browserExpectedSize} bytes");

    var cleaner = typeof(Toolbox).GetMethod("CleanFilesByPattern", BindingFlags.NonPublic | BindingFlags.Static)!;
    var result = ((long BytesFreed, int FilesDeleted, string Message, List<string> BlockedFiles))
        cleaner.Invoke(null, new object?[] { root, "*.pf", "Prefetch test", null })!;

    Check("remove somente o padrão *.pf na raiz", result.FilesDeleted == 1 && !File.Exists(pf));
    Check("preserva arquivos com outra extensão", File.Exists(other));
    Check("não recursa em subpastas", File.Exists(nestedPf));
    Check("mensagem informa o padrão utilizado", result.Message.Contains("*.pf", StringComparison.Ordinal));

    string thumbRoot = Path.Combine(root, "thumbs");
    Directory.CreateDirectory(thumbRoot);
    string thumb = Path.Combine(thumbRoot, "thumbcache_256.db");
    string icon = Path.Combine(thumbRoot, "iconcache_256.db");
    File.WriteAllText(thumb, "thumbnail fixture");
    File.WriteAllText(icon, "icon fixture");
    var thumbResult = ((long BytesFreed, int FilesDeleted, string Message, List<string> BlockedFiles))
        cleaner.Invoke(null, new object?[] { thumbRoot, "thumbcache*.db", "Thumbnail test", null })!;
    Check("remove somente thumbcache*.db", thumbResult.FilesDeleted == 1 && !File.Exists(thumb));
    Check("preserva iconcache*.db", File.Exists(icon));

    var driveRoot = Path.GetPathRoot(root)!;
    var rootGuard = Toolbox.CleanDirectory(driveRoot, "Drive root audit");
    Check("bloqueia caminho raiz de unidade", rootGuard.FilesDeleted == 0 && rootGuard.Message.Contains("raiz", StringComparison.OrdinalIgnoreCase));

    string perfRoot = Path.Combine(root, "many-files");
    Directory.CreateDirectory(perfRoot);
    const int perfFileCount = 5000;
    for (int i = 0; i < perfFileCount; i++)
        File.WriteAllText(Path.Combine(perfRoot, $"fixture-{i:D5}.tmp"), "cleanup perf fixture");

    var nativeScanTimer = Stopwatch.StartNew();
    object?[] largeNativeArgs = { perfRoot, null };
    bool largeNativeEnumerated = (bool)nativeEnumerate.Invoke(null, largeNativeArgs)!;
    int largeNativeCount = ((System.Collections.IEnumerable)largeNativeArgs[1]!).Cast<object>().Count();
    nativeScanTimer.Stop();
    var managedScanTimer = Stopwatch.StartNew();
    int managedNativeCount = 0;
    foreach (var file in Directory.EnumerateFiles(perfRoot, "*", SearchOption.TopDirectoryOnly))
    {
        var info = new FileInfo(file);
        _ = info.Attributes;
        _ = info.Length;
        _ = info.LastWriteTime;
        managedNativeCount++;
    }
    managedScanTimer.Stop();
    Check("Rust enumera diretório grande sem cair no fallback", largeNativeEnumerated && largeNativeCount == perfFileCount,
        $"{largeNativeCount}/{perfFileCount} itens; Rust {nativeScanTimer.Elapsed.TotalMilliseconds:N1} ms / .NET {managedScanTimer.Elapsed.TotalMilliseconds:N1} ms");
    Check("enumeração gerenciada de referência cobre os mesmos arquivos", managedNativeCount == perfFileCount,
        $"{managedNativeCount}/{perfFileCount} itens");

    int progressUpdates = 0;
    var perfTimer = System.Diagnostics.Stopwatch.StartNew();
    var perfResult = Toolbox.CleanDirectory(perfRoot, "Cleanup progress audit", _ => progressUpdates++);
    perfTimer.Stop();
    Check("processa lote grande sem perder arquivos", perfResult.FilesDeleted == perfFileCount,
        $"{perfResult.FilesDeleted}/{perfFileCount} em {perfTimer.Elapsed.TotalSeconds:N2}s");
    Check("progresso não inunda a interface", progressUpdates <= 20, $"{progressUpdates} atualizações para {perfFileCount} arquivos");

    string lockRoot = Path.Combine(root, "lock-diagnostic");
    Directory.CreateDirectory(lockRoot);
    string lockedPath = Path.Combine(lockRoot, "locked-by-child.tmp");
    string readyPath = Path.Combine(lockRoot, "child-ready.txt");
    string scriptPath = Path.Combine(lockRoot, "hold-lock.ps1");
    File.WriteAllText(lockedPath, "locked fixture");
    File.WriteAllText(scriptPath,
        "$stream = [System.IO.File]::Open($args[0], [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)\n" +
        "[System.IO.File]::WriteAllText($args[1], 'ready')\n" +
        "Start-Sleep -Seconds 30\n" +
        "$stream.Dispose()\n");

    using (var child = Process.Start(new ProcessStartInfo("powershell.exe")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, lockedPath, readyPath }
    }))
    {
        try
        {
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(readyPath) && child != null && !child.HasExited && wait.Elapsed < TimeSpan.FromSeconds(8))
                Thread.Sleep(50);

            Check("processo auxiliar abriu o arquivo de fixture", File.Exists(readyPath) && child != null && !child.HasExited);
            if (File.Exists(readyPath) && child != null && !child.HasExited)
            {
                using var capture = CleanupLockDiagnostics.BeginCapture();
                var lockedResult = Toolbox.CleanDirectory(lockRoot, "Cleanup lock diagnostic audit");
                var captured = capture.GetBlockedPaths();
                Check("captura o caminho completo do arquivo ocupado",
                    captured.Any(item => string.Equals(item.Path, lockedPath, StringComparison.OrdinalIgnoreCase)),
                    $"capturados={captured.Count}; bloqueados no resultado={lockedResult.BlockedFiles.Count}");
                Check("não remove arquivo mantido aberto pelo processo auxiliar", File.Exists(lockedPath));

                var analysis = CleanupLockDiagnostics.Analyze(captured);
                Check("Restart Manager identifica o PID que mantém o arquivo aberto",
                    analysis.Processes.Any(item => item.ProcessId == child.Id), analysis.Message);
                Check("diagnóstico enriquece o processo com Rust quando a DLL está disponível",
                    !File.Exists(Path.Combine(AppContext.BaseDirectory, "rust_native.dll")) ||
                    (analysis.RustNativeUsed && analysis.Processes.FirstOrDefault(item => item.ProcessId == child.Id)?.ExecutablePath.Length > 0),
                    analysis.RustNativeUsed ? "rust_native.dll utilizada" : "DLL ausente; fallback gerenciado");
            }
        }
        finally
        {
            if (child != null && !child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
    }
}
finally
{
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
}

Console.WriteLine();
Console.WriteLine($"RESULTADO: {passed} PASS / {failed} FAIL");
Console.WriteLine("Escopo: fixtures temporárias e testes somente de leitura do Registro; nenhuma limpeza real foi executada.");
return failed == 0 ? 0 : 1;
