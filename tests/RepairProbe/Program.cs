using KitLugia.Core;

// Sonda read-only do catálogo de reparos:
//   - conta reparos/categorias
//   - acha nomes duplicados, Execute nulo, Verify que estoura
//   - imprime o resultado das checagens (sem alterar nada)

var reparos = GeneralRepairManager.GetAllRepairs();

// Uso: RepairProbe --dll-probe -> inventário read-only de exports DllRegisterServer.
int dllProbe = Array.IndexOf(args, "--dll-probe");
if (dllProbe >= 0)
{
    string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    var roots = new[] { Path.Combine(windows, "System32"), Path.Combine(windows, "SysWOW64") }
        .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
    int inspected = 0, candidates = 0, invalid = 0;
    foreach (string root in roots)
    {
        foreach (string dll in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly))
        {
            inspected++;
            try
            {
                if (SystemDllRegistrationRepair.ExportsDllRegisterServer(dll))
                {
                    candidates++;
                    Console.WriteLine($"CANDIDATA {dll}");
                }
            }
            catch { invalid++; }
        }
    }
    Console.WriteLine($"DLL probe read-only: {inspected} inspecionadas; {candidates} exportam DllRegisterServer; {invalid} ilegíveis/inválidas.");
    return candidates > 0 ? 0 : 1;
}

// Uso: RepairProbe --run "Flush DNS (Limpar Cache)"  -> executa UM reparo escolhido
// (serve para provar que o lambda do Core não estoura; use só nomes inofensivos).
int iRun = Array.IndexOf(args, "--run");
if (iRun >= 0 && iRun + 1 < args.Length)
{
    var alvo = reparos.FirstOrDefault(r => r.Name.Equals(args[iRun + 1], StringComparison.OrdinalIgnoreCase));
    if (alvo == null) { Console.WriteLine($"Nao achei o reparo '{args[iRun + 1]}'"); return 2; }
    Console.WriteLine($"Executando: {alvo.Name} ({alvo.Category})");
    try
    {
        alvo.Execute?.Invoke();
        Console.WriteLine("Execute: OK");
        if (alvo.Verify != null)
            Console.WriteLine("Verify: " + (alvo.Verify.Invoke() ?? "sem problemas"));
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Execute ESTOUROU: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

Console.WriteLine($"Total: {reparos.Count} reparos, {reparos.Select(r => r.Category).Distinct().Count()} categorias");
Console.WriteLine();

var duplicados = reparos.GroupBy(r => r.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
Console.WriteLine(duplicados.Count == 0
    ? "Nomes duplicados: nenhum"
    : "Nomes duplicados: " + string.Join(" | ", duplicados));

var semExec = reparos.Where(r => r.Execute == null).Select(r => r.Name).ToList();
Console.WriteLine(semExec.Count == 0 ? "Sem Execute: nenhum" : "Sem Execute: " + string.Join(" | ", semExec));

var comDescricaoVazia = reparos.Where(r => string.IsNullOrWhiteSpace(r.Description)).Select(r => r.Name).ToList();
Console.WriteLine(comDescricaoVazia.Count == 0 ? "Sem descricao: nenhum" : "Sem descricao: " + string.Join(" | ", comDescricaoVazia));
Console.WriteLine();

Console.WriteLine("== Categorias ==");
foreach (var g in reparos.GroupBy(r => r.Category).OrderBy(g => g.Key))
    Console.WriteLine($"  {g.Key,-18} {g.Count(),3}   (perigosos: {g.Count(r => r.IsDangerous)}, lentos: {g.Count(r => r.IsSlow)})");
Console.WriteLine();

var comVerify = reparos.Where(r => r.Verify != null).ToList();
Console.WriteLine($"== Verificacao ({comVerify.Count}) ==");
foreach (var r in comVerify)
{
    try
    {
        var problema = r.Verify!.Invoke();
        Console.WriteLine($"  {(problema == null ? "OK      " : "PROBLEMA")}  {r.Name}"
                          + (problema == null ? "" : $"\n              -> {problema}"));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  ESTOUROU  {r.Name}: {ex.GetType().Name}: {ex.Message}");
    }
}

return 0;
