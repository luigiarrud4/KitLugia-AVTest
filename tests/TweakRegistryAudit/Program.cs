using KitLugia.GUI.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("=== TweakRegistry read-only audit ===");
Console.WriteLine("Somente IsApplied é executado; nenhum Apply/Revert é chamado e nenhum Registro é escrito.\n");

int passed = 0;
int failed = 0;
foreach (var (name, definition) in TweakRegistry.Tweaks.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
{
    try
    {
        bool active = definition.IsApplied();
        Console.WriteLine($"[OK] {name}: {(active ? "aplicado" : "padrão/não aplicado")}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
        failed++;
    }
}

Console.WriteLine($"\nTotal: {TweakRegistry.Tweaks.Count}; leituras concluídas: {passed}; exceções: {failed}.");
return failed == 0 && passed == TweakRegistry.Tweaks.Count ? 0 : 1;
