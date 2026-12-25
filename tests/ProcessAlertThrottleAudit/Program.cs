using KitLugia.GUI.Services;
using KitLugia.Core;
using System.Reflection;

int passed = 0, failed = 0;
void Check(string name, bool condition, string? detail = null)
{
    Console.WriteLine($"[{(condition ? "PASS" : "FAIL")}] {name}{(detail == null ? "" : $" — {detail}")}");
    if (condition) passed++; else failed++;
}

var start = new DateTime(2026, 12, 22, 22, 0, 0, DateTimeKind.Utc);
var throttle = new ProcessAlertThrottle();
var a = new ProcessAlertIdentity(100, 1000);
var b = new ProcessAlertIdentity(100, 2000); // PID reciclado: outra instância.

Check("primeiro alerta Smart Alerts é reservado", throttle.TryReserve(a, "Ram", start, out _));
Check("mesma identidade/categoria bloqueada por 5 min", !throttle.TryReserve(a, "Ram", start.AddMinutes(4), out var r1), r1);
Check("mesma identidade/categoria liberada após 5 min", throttle.TryReserve(a, "Ram", start.AddMinutes(5), out _));
Check("categoria diferente da mesma instância respeita global 60 s", !throttle.TryReserve(a, "MemoryGrowth", start.AddMinutes(5).AddSeconds(30), out var r2), r2);
Check("global libera aos 60 s sem cooldown de nome", throttle.TryReserve(a, "MemoryGrowth", start.AddMinutes(6), out _));
Check("PID reciclado é identidade independente, mas compartilha global", !throttle.TryReserve(b, "Ram", start.AddMinutes(6).AddSeconds(30), out var r3), r3);
Check("AntiLeak e Smart Alerts compartilham identidade/categoria", !throttle.TryReserve(a, "MemoryGrowth", start.AddMinutes(10), out var r4), r4);
Check("categoria AntiLeak não bloqueia categoria Smart Alerts após global", throttle.TryReserve(a, "Cpu", start.AddMinutes(11), out _));

var batch = new ProcessAlertThrottle();
Check("batch reserva múltiplas categorias atomicamente", batch.TryReserveBatch(a, new[] { "Ram", "Cpu" }, start, out var reserved, out _) && reserved.Count == 2);
Check("batch não reserva categoria quando global está bloqueado", !batch.TryReserveBatch(b, new[] { "Ram", "Cpu" }, start.AddSeconds(59), out var blocked, out _) && blocked.Count == 0);
Check("batch permite categoria nova após global e não repete categoria em cooldown",
    batch.TryReserveBatch(a, new[] { "Ram", "Unresponsive" }, start.AddMinutes(2), out var partial, out _) &&
    partial.Count == 1 && partial[0] == "Unresponsive");

var concurrent = new ProcessAlertThrottle();
int winners = 0;
Parallel.For(0, 64, i =>
{
    if (concurrent.TryReserve(a, "MemoryGrowth", start, out _)) Interlocked.Increment(ref winners);
});
Check("concorrência: somente uma reserva global/instância vence", winners == 1, $"winners={winners}");

var cleanup = new ProcessAlertThrottle();
cleanup.TryReserve(a, "Ram", start, out _);
cleanup.TryReserve(b, "Ram", start.AddMinutes(1).AddSeconds(1), out _);
cleanup.RemoveInstance(a);
Check("limpeza remove apenas identidade exata", cleanup.TryReserve(a, "Ram", start.AddMinutes(2).AddSeconds(2), out _));
Check("poda expira entradas antigas", cleanup.PruneExpired(start.AddMinutes(7)) == 1);

int logEvents = 0;
void OnUpsert(string key, string message) => Interlocked.Increment(ref logEvents);
Logger.OnLogUpsertReceived += OnUpsert;
string logKey = $"process-alert-audit|{Guid.NewGuid():N}";
Logger.LogOnce(logKey, "condição monitorada aguardando cooldown", heartbeatSeconds: 3600, signature: "global");
for (int i = 0; i < 100; i++)
    Logger.LogOnce(logKey, "condição monitorada aguardando cooldown", heartbeatSeconds: 3600, signature: "global");
Check("supressão recorrente gera uma única linha de log", logEvents == 1, $"logs={logEvents}");
Logger.ResetLogState(logKey);
Logger.LogOnce(logKey, "novo evento legítimo após liberação", heartbeatSeconds: 3600, signature: "new-event");
Check("novo evento legítimo volta a ser registrado", logEvents == 2, $"logs={logEvents}");
Logger.OnLogUpsertReceived -= OnUpsert;

var disabledParser = typeof(SystemTweaks).GetMethod("IsScheduledTaskDisabledOutput",
    BindingFlags.NonPublic | BindingFlags.Static)!;
bool IsDisabled(string output) => (bool)disabledParser.Invoke(null, new object[] { output })!;
Check("Sleep Study reconhece Status: Desabilitado (Windows pt-BR)", IsDisabled("Status: Desabilitado"));
Check("Sleep Study reconhece Status: Disabled (Windows en-US)", IsDisabled("Status: Disabled"));
Check("Sleep Study não confunde Status: Pronto com desabilitado", !IsDisabled("Status: Pronto"));

try
{
    Check("TelemetryTaskFolders não termina com barra (TaskService.GetFolder)",
        SystemTweaks.TelemetryTaskFolders.Length > 0 &&
        SystemTweaks.TelemetryTaskFolders.All(path => !path.EndsWith('\\')));
}
catch (Exception ex) { Check("TelemetryTaskFolders path contract", false, ex.Message); }

Console.WriteLine($"\nTotal: {passed + failed}; aprovados: {passed}; falhas: {failed}.");
return failed == 0 ? 0 : 1;
