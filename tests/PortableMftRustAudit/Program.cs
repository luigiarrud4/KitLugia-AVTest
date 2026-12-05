using System.Reflection;
using System.Security.Principal;
using System.Threading;
using KitLugia.Core;

int passed = 0;
int failed = 0;
void Check(bool condition, string name, string detail = "")
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? " — " + detail : "")}");
    if (condition) passed++; else failed++;
}

var nativeMethod = typeof(NativeMft).GetMethod("TryScanPortableCandidates", BindingFlags.NonPublic | BindingFlags.Static)!;
var excluded = (IEnumerable<string>)typeof(PortableAppScanner)
    .GetField("_excludedFolderNames", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
var subtree = (IEnumerable<string>)typeof(PortableAppScanner)
    .GetField("_subtreeSkipNames", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

// Cancellation before acquiring the MFT gate must be handled without entering Rust.
object?[] cancelledArgs =
{
    "C:", new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) },
    excluded, subtree, new CancellationToken(true), null, null, null, null, null
};
bool cancelledCall = (bool)nativeMethod.Invoke(null, cancelledArgs)!;
Check(cancelledCall && (bool)cancelledArgs[9]!, "cancelamento prévio não inicia scan MFT");

bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
string[] locations =
{
    Path.Combine(profile, "Downloads"),
    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
};
locations = locations.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

if (!elevated)
{
    Console.WriteLine("SKIP scan real: o acesso bruto à MFT exige execução elevada; teste sintético Rust cobre a lógica e ABI.");
}
else if (locations.Length == 0)
{
    Console.WriteLine("SKIP scan real: nenhum local de perfil disponível.");
}
else
{
    string volumeRoot = (Path.GetPathRoot(locations[0]) ?? "C:\\").TrimEnd('\\', '/');
    var timer = System.Diagnostics.Stopwatch.StartNew();
    object?[] argsCall =
    {
        volumeRoot, locations, excluded, subtree, CancellationToken.None,
        (Action<string>)(message => Console.WriteLine("  " + message)),
        (Action<int, int>)((done, total) => Console.WriteLine($"  análise Rust: {done}/{total}")),
        null, null, null
    };
    bool available = (bool)nativeMethod.Invoke(null, argsCall)!;
    timer.Stop();
    if (!available)
    {
        Check(false, "FFI Rust do PortableAppScanner disponível", "retornou fallback; consulte o erro de MFT/acesso acima");
    }
    else
    {
        var candidateObjects = ((System.Collections.IEnumerable)argsCall[7]!).Cast<object>().ToList();
        var prefixStatus = (int[])argsCall[8]!;
        bool cancelled = (bool)argsCall[9]!;
        bool indexesValid = candidateObjects.All(candidate =>
        {
            int prefixIndex = (int)candidate.GetType().GetProperty("PrefixIndex")!.GetValue(candidate)!;
            string folderName = (string)candidate.GetType().GetProperty("FolderName")!.GetValue(candidate)!;
            string executable = (string)candidate.GetType().GetProperty("MainExecutableRelativePath")!.GetValue(candidate)!;
            int exeTop = (int)candidate.GetType().GetProperty("ExeTopCount")!.GetValue(candidate)!;
            return prefixIndex >= 0 && prefixIndex < locations.Length &&
                   !string.IsNullOrWhiteSpace(folderName) && !Path.IsPathRooted(folderName) &&
                   !Path.IsPathRooted(executable) && exeTop >= 0;
        });
        Check(prefixStatus.Length == locations.Length && prefixStatus.All(value => value is 0 or 1),
            "status dos prefixos corresponde às raízes", string.Join(",", prefixStatus));
        Check(indexesValid, "resumos FFI possuem offsets/índices e caminhos relativos válidos",
            $"{candidateObjects.Count} candidatos");
        Check(!cancelled, "scan MFT real terminou sem cancelamento");
        Console.WriteLine($"Scan MFT Rust: {candidateObjects.Count} candidatos em {timer.Elapsed.TotalSeconds:N2}s; locais={locations.Length}");

        var productionTimer = System.Diagnostics.Stopwatch.StartNew();
        var productionResults = PortableAppScanner.Scan(
            status: message => Console.WriteLine("  [PortableAppScanner] " + message),
            includeUserProfile: true);
        productionTimer.Stop();
        bool productionPathsValid = productionResults.All(entry =>
            Path.IsPathRooted(entry.FolderPath) &&
            !string.IsNullOrWhiteSpace(entry.MainExecutable) && Path.IsPathRooted(entry.MainExecutable));
        bool noDuplicateFolders = productionResults.Select(entry => Path.GetFullPath(entry.FolderPath))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() == productionResults.Count;
        Check(productionResults.Count > 0, "fluxo público do PortableAppScanner encontra aplicativos",
            $"{productionResults.Count} resultados em {productionTimer.Elapsed.TotalSeconds:N2}s");
        Check(productionPathsValid, "resultados públicos possuem caminhos existentes e executável principal válido");
        Check(noDuplicateFolders, "resultados públicos não duplicam pastas");
        foreach (var entry in productionResults.Take(8))
            Console.WriteLine($"  APP {entry.Confidence,3}% | {entry.Name} | {entry.TotalSizeFormatted} | {entry.FolderPath}");
    }
}

Console.WriteLine($"RESULTADO: {passed} PASS / {failed} FAIL");
return failed == 0 ? 0 : 1;
