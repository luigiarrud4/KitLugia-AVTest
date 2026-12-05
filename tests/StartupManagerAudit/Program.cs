// StartupManagerAudit — SOMENTE-LEITURA: imprime a lista de inicialização que a ServicesPage
// mostra, com os campos novos (Fabricante / caminho resolvido / rótulo curto / data de alteração).
// Serve para conferir, sem abrir a GUI, o que o enriquecimento e a leitura de StartupApproved
// produziram nesta máquina. Não altera nada (nenhuma escrita de registro).
//
// Uso: dotnet run --project tests/StartupManagerAudit -c Release
using KitLugia.Core;
using Microsoft.Win32;
using System.Reflection;

Console.OutputEncoding = System.Text.Encoding.UTF8;
int safetyChecksOk = 0;
int safetyChecksFailed = 0;
void Check(string name, bool condition, string detail)
{
    if (condition) { safetyChecksOk++; Console.WriteLine($"[OK] {name}: {detail}"); }
    else { safetyChecksFailed++; Console.WriteLine($"[FALHA] {name}: {detail}"); }
}

// Regressões puras da identidade de origem. Não acessam nem alteram Registro/Agendador.
var buildSourceTag = typeof(StartupManager).GetMethod("BuildTaskSourceTag", BindingFlags.NonPublic | BindingFlags.Static);
var applySourceTag = typeof(StartupManager).GetMethod("ApplyTaskSourceTag", BindingFlags.NonPublic | BindingFlags.Static);
var backupPrefixMethod = typeof(StartupManager).GetMethod("GetRunBackupPrefix", BindingFlags.NonPublic | BindingFlags.Static);
var makeKeyMethod = typeof(StartupManager).GetMethod("MakeKey", BindingFlags.NonPublic | BindingFlags.Static);
var bootTrayBackupNamesMethod = typeof(StartupManager).GetMethod("GetBootTraySourceBackupValueNames", BindingFlags.NonPublic | BindingFlags.Static);
var resolveBootTrayMetadataMethod = typeof(StartupManager).GetMethod("ResolveBootTraySourceMetadata", BindingFlags.NonPublic | BindingFlags.Static);
var applyRemovedTaskMetadataMethod = typeof(StartupManager).GetMethod("ApplyRemovedTaskSourceMetadata", BindingFlags.NonPublic | BindingFlags.Static);
var setTaskXmlEnabledMethod = typeof(StartupManager).GetMethod("SetScheduledTaskXmlEnabled", BindingFlags.NonPublic | BindingFlags.Static);
var sourceSample = new StartupAppDetails("StartupSafetySample", @"C:\Apps\Sample.exe --start", @"HKLM\WOW6432Node\SOFTWARE\Vendor\Run", StartupStatus.Enabled)
{
    StartupRegistryHive = "HKLM",
    StartupRegistryPath = @"SOFTWARE\WOW6432Node\Vendor\Run",
    StartupRegistryValueName = "Sample Value",
    StartupRegistryValueKind = RegistryValueKind.ExpandString
};
string sourceTag = (string?)buildSourceTag?.Invoke(null, new object?[] { sourceSample }) ?? "";
var restoredSource = new StartupAppDetails("StartupSafetySample", sourceSample.FullCommand, "Agendador de Tarefas (KitLugia)", StartupStatus.Elevated);
applySourceTag?.Invoke(null, new object?[] { restoredSource, "Descrição da tarefa" + sourceTag });
Check("TaskSourceTag round-trip", restoredSource.StartupRegistryHive == "HKLM"
    && restoredSource.StartupRegistryPath == sourceSample.StartupRegistryPath
    && restoredSource.StartupRegistryValueName == sourceSample.StartupRegistryValueName
    && restoredSource.StartupRegistryValueKind == RegistryValueKind.ExpandString,
    "preserva hive, caminho, nome e tipo ExpandString");
string prefixHkcu = (string?)backupPrefixMethod?.Invoke(null, new object[] { "Sample", "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Run" }) ?? "";
string prefixHklm = (string?)backupPrefixMethod?.Invoke(null, new object[] { "Sample", "HKLM", @"Software\Microsoft\Windows\CurrentVersion\Run" }) ?? "";
Check("Registry backup identity", !string.IsNullOrWhiteSpace(prefixHkcu) && !string.Equals(prefixHkcu, prefixHklm, StringComparison.Ordinal),
    "HKCU e HKLM com o mesmo nome geram backups distintos");
string rowHkcu = (string?)makeKeyMethod?.Invoke(null, new object?[] { "Duplicate", @"C:\Apps\A.exe|HKCU|Software\Vendor\Run" }) ?? "";
string rowHklm = (string?)makeKeyMethod?.Invoke(null, new object?[] { "Duplicate", @"C:\Apps\A.exe|HKLM|Software\Vendor\Run" }) ?? "";
Check("Duplicate startup row identity", !string.IsNullOrWhiteSpace(rowHkcu) && !string.Equals(rowHkcu, rowHklm, StringComparison.Ordinal),
    "mesmo nome e executável em HKCU/HKLM continuam como linhas distintas");
var bootTrayBackupNames = (string[]?)bootTrayBackupNamesMethod?.Invoke(null, new object[] { "HERMES_GATEWAY" }) ?? Array.Empty<string>();
Check("Boot Tray source backup fields", bootTrayBackupNames.SequenceEqual(new[]
    {
        "HERMES_GATEWAY__BootTraySourceHive", "HERMES_GATEWAY__BootTraySourcePath",
        "HERMES_GATEWAY__BootTraySourceValueName", "HERMES_GATEWAY__BootTraySourceKind",
        "HERMES_GATEWAY__BootTraySourceTaskPath", "HERMES_GATEWAY__BootTraySourceTaskXml"
    }, StringComparer.Ordinal),
    "o backup preserva identidade Registry e XML/caminho integral de tarefas externas");
string restoredTaskPathFromBackup = (string?)resolveBootTrayMetadataMethod?.Invoke(null, new object?[] { "", @"\HERMES_GATEWAY" }) ?? "";
string restoredTaskXmlFromBackup = (string?)resolveBootTrayMetadataMethod?.Invoke(null, new object?[] { null, "<Task><Actions><Exec /></Actions></Task>" }) ?? "";
string currentTaskXmlWins = (string?)resolveBootTrayMetadataMethod?.Invoke(null, new object?[] { "<Task id='current' />", "<Task id='stale' />" }) ?? "";
Check("Boot Tray undo metadata fallback", restoredTaskPathFromBackup == @"\HERMES_GATEWAY"
    && restoredTaskXmlFromBackup == "<Task><Actions><Exec /></Actions></Task>"
    && currentTaskXmlWins == "<Task id='current' />",
    "o desfazer recupera caminho/XML do backup após remoção e prioriza metadados atuais");
var disabledHermes = new StartupAppDetails("HERMES_GATEWAY [Desabilitado]", "wscript.exe //B Hermes_Gateway.vbs",
    "Agendador de Tarefas", StartupStatus.Disabled);
applyRemovedTaskMetadataMethod?.Invoke(null, new object?[] { disabledHermes, @"\HERMES_GATEWAY" });
var unrelatedDisabled = new StartupAppDetails("Sample [Desabilitado]", "sample.exe", "HKCU\\Run", StartupStatus.Disabled);
applyRemovedTaskMetadataMethod?.Invoke(null, new object?[] { unrelatedDisabled, @"\SHOULD_NOT_ATTACH" });
Check("Removed scheduled task reattaches original path", disabledHermes.StartupTaskPath == @"\HERMES_GATEWAY"
    && unrelatedDisabled.StartupTaskPath == null,
    "item desabilitado recuperado do backup legado recebe StartupTaskPath somente para origem do Agendador");
const string disabledTaskXml = "<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'><Settings><Enabled>false</Enabled><Hidden>false</Hidden></Settings><Actions /></Task>";
string enabledTaskXml = (string?)setTaskXmlEnabledMethod?.Invoke(null, new object?[] { disabledTaskXml, true }) ?? "";
string disabledAgainTaskXml = (string?)setTaskXmlEnabledMethod?.Invoke(null, new object?[] { enabledTaskXml, false }) ?? "";
var enabledTaskDocument = System.Xml.Linq.XDocument.Parse(enabledTaskXml);
var disabledTaskDocument = System.Xml.Linq.XDocument.Parse(disabledAgainTaskXml);
Check("Restore removed scheduled task XML", enabledTaskDocument.Descendants().FirstOrDefault(x => x.Name.LocalName == "Enabled")?.Value == "true"
    && disabledTaskDocument.Descendants().FirstOrDefault(x => x.Name.LocalName == "Enabled")?.Value == "false"
    && enabledTaskXml.Contains("http://schemas.microsoft.com/windows/2004/02/mit/task", StringComparison.Ordinal),
    "reativação altera Enabled no namespace Task Scheduler sem perder a estrutura XML");
Check("Task source metadata helpers", buildSourceTag != null && applySourceTag != null && backupPrefixMethod != null && makeKeyMethod != null
    && bootTrayBackupNamesMethod != null && resolveBootTrayMetadataMethod != null && applyRemovedTaskMetadataMethod != null
    && setTaskXmlEnabledMethod != null,
    "helpers internos encontrados para serialização e identidade");

var sw = System.Diagnostics.Stopwatch.StartNew();
var fast = StartupManager.GetStartupAppsFast();
Console.WriteLine($"[FAST] {fast.Count} itens em {sw.ElapsedMilliseconds} ms");
sw.Restart();

var all = StartupManager.GetStartupAppsWithDetails(true);
Console.WriteLine($"[FULL] {all.Count} itens em {sw.ElapsedMilliseconds} ms\n");
var hermesDisabledEntry = all.FirstOrDefault(a => a.Name.Equals("HERMES_GATEWAY [Desabilitado]", StringComparison.OrdinalIgnoreCase));
if (hermesDisabledEntry != null)
    Check("Live HERMES recovery metadata", hermesDisabledEntry.StartupTaskPath == @"\HERMES_GATEWAY",
        $"linha desabilitada recebeu StartupTaskPath='{hermesDisabledEntry.StartupTaskPath ?? "(null)"}' do backup persistido");

int comFabricante = all.Count(a => !string.IsNullOrWhiteSpace(a.Publisher));
int comCaminho = all.Count(a => !string.IsNullOrWhiteSpace(a.FilePath));
int comData = all.Count(a => a.StateChangeDate.HasValue);
int desabilitados = all.Count(a => a.Status == StartupStatus.Disabled);
int comIcone = all.Count(a => !string.IsNullOrWhiteSpace(a.IconFilePath));
int iconePorBusca = all.Count(a => !string.IsNullOrWhiteSpace(a.IconFilePath)
                                    && string.IsNullOrWhiteSpace(a.FilePath));

Console.WriteLine($"fabricante preenchido : {comFabricante}/{all.Count}");
Console.WriteLine($"caminho resolvido     : {comCaminho}/{all.Count}");
Console.WriteLine($"data de alteração     : {comData}/{all.Count}");
Console.WriteLine($"desabilitados         : {desabilitados}/{all.Count}");
Console.WriteLine($"arquivo de ícone      : {comIcone}/{all.Count} (por busca na pasta: {iconePorBusca})\n");

// Itens sem caminho resolvido mas COM candidata de ícone: prova o fallback "procura na pasta".
Console.WriteLine("Icone diferente do binario do item (launcher -> exe do app):");
foreach (var a in all.Where(x => !string.IsNullOrWhiteSpace(x.FilePath) && !string.IsNullOrWhiteSpace(x.IconFilePath)
                            && !x.IconFilePath.Equals(x.FilePath, StringComparison.OrdinalIgnoreCase)).Take(15))
    Console.WriteLine($"  {Trunc(a.Name, 22),-22} item={Trunc(Path.GetFileName(a.FilePath), 26),-26} icone={Path.GetFileName(a.IconFilePath)}");
Console.WriteLine();
Console.WriteLine("Discord e afins (comando -> item -> icone):");
foreach (var a in all.Where(x => x.Name.Contains("Discord", StringComparison.OrdinalIgnoreCase)))
    Console.WriteLine($"  {a.Name} | cmd={a.FullCommand} | item={a.FilePath} | icone={a.IconFilePath}");
Console.WriteLine();
Console.WriteLine("Opera/Raycast (comando -> item -> icone):");
foreach (var a in all.Where(x => x.Name.Contains("Opera", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("Raycast", StringComparison.OrdinalIgnoreCase)))
    Console.WriteLine($"  {a.Name} | item={a.FilePath} | icone={a.IconFilePath}");
Console.WriteLine();
Console.WriteLine("cute-borders / HERMES:");
foreach (var a in all.Where(x => x.Name.Contains("cute-borders", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("HERMES", StringComparison.OrdinalIgnoreCase)))
    Console.WriteLine($"  {a.Name} | item={a.FilePath} | icone={a.IconFilePath}");
Console.WriteLine();
Console.WriteLine("Itens com caminho mas SEM arquivo de ícone:");
foreach (var a in all.Where(x => !string.IsNullOrWhiteSpace(x.FilePath) && string.IsNullOrWhiteSpace(x.IconFilePath)).Take(10))
    Console.WriteLine($"  {Trunc(a.Name, 24),-24} | {a.FilePath}");
Console.WriteLine("Sem ícone nenhum:");
foreach (var a in all.Where(x => string.IsNullOrWhiteSpace(x.IconFilePath)).Take(20))
    Console.WriteLine($"  {Trunc(a.Name, 24),-24} | {Trunc(a.LocationShort, 16),-16} | {Trunc(a.FullCommand, 60)}");
Console.WriteLine();
foreach (var a in all.Where(x => !string.IsNullOrWhiteSpace(x.IconFilePath) && string.IsNullOrWhiteSpace(x.FilePath)).Take(15))
    Console.WriteLine($"  {Trunc(a.Name, 26),-26} -> {a.IconFilePath}");
Console.WriteLine();

Console.WriteLine("Sem caminho resolvido (comando cru):");
foreach (var a in all.Where(x => string.IsNullOrWhiteSpace(x.FilePath)).Take(20))
    Console.WriteLine($"  {Trunc(a.Name, 24),-24} | {Trunc(a.LocationShort, 18),-18} | {a.FullCommand}");
Console.WriteLine();

Console.WriteLine($"{"STATUS",-14} {"ORIGEM",-22} {"FABRICANTE",-34} NOME");
Console.WriteLine(new string('-', 140));
Console.WriteLine(new string('-', 140));
foreach (var a in all)
{
    string status = a.Status.ToString();
    string origem = Trunc(a.LocationShort, 22);
    string fab = Trunc(string.IsNullOrWhiteSpace(a.Publisher) ? "-" : a.Publisher, 34);
    Console.WriteLine($"{status,-14} {origem,-22} {fab,-34} {a.Name}");
    if (!string.IsNullOrWhiteSpace(a.Publisher) && string.IsNullOrWhiteSpace(a.FilePath))
        Console.WriteLine($"{"",-14} {"",-22} {"",-34}   (sem caminho resolvido: {a.FullCommand})");
}

// Linhas com data de alteração: prova de que o FILETIME do StartupApproved foi lido.
var comDataList = all.Where(a => a.StateChangeDate.HasValue).Take(8).ToList();
if (comDataList.Count > 0)
{
    Console.WriteLine("\nÚltimas alterações de estado lidas do StartupApproved:");
    foreach (var a in comDataList)
        Console.WriteLine($"  {a.StateChangeDate:dd/MM/yyyy HH:mm}  {a.Status,-10}  {a.Name}");
}

Console.WriteLine($"\nTestes puros de identidade: {safetyChecksOk} OK, {safetyChecksFailed} falha(s).");
if (safetyChecksFailed > 0) Environment.ExitCode = 1;

static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
