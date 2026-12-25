using KitLugia.Core.TaskManager;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("=== CPU Temperature: fonte real + estado de atualização ===");
Console.WriteLine("Amostragem por 50 segundos; nenhuma configuração de hardware será alterada.");

double? last = null;
for (int i = 0; i <= 50; i++)
{
    double? current = NativeMetricsHelper.GetCpuTemperatureC();
    var state = NativeMetricsHelper.CpuTemperatureHealth;
    if (current.HasValue) last = current;

    if (i % 5 == 0 || i == 50)
        Console.WriteLine($"t={i,2}s | temperatura={(current.HasValue ? $"{current.Value:F1} °C" : "N/D"),-10} | estado={state}");

    if (i < 50) Thread.Sleep(1000);
}

var finalState = NativeMetricsHelper.CpuTemperatureHealth;
if (last.HasValue && finalState == CpuTemperatureHealthState.Unchanged)
{
    Console.WriteLine($"PASS: {last.Value:F1} °C preservados e classificados como N/D (sem atualização).");
    return 0;
}

if (!last.HasValue && finalState == CpuTemperatureHealthState.Unavailable)
{
    Console.WriteLine("PASS: fonte indisponível identificada como N/D.");
    return 0;
}

Console.WriteLine($"INFO: a fonte variou ou não permaneceu constante durante o teste (estado final: {finalState}).");
return finalState == CpuTemperatureHealthState.Updating ? 0 : 1;
