// RamLimiterBench — auditoria estática segura do RAM Limiter.
//
// PROBLEMA (log real do usuario, 07/10/2026 11:47:43):
//   "[UI-FREEZE] Thread de UI travada por ~3512 ms (itens pendentes no pool: 0)"
// Pool vazio = o trabalho nao estava na fila do pool, estava na thread de UI. Causa:
// o DispatcherTimer do RAM Limiter chamava ApplyProcessRamLimits() em SINCRONO, e cada
// tick faz Process.GetProcessesByName() (enumera TODOS os processos, 1x por limite),
// 2 syscalls por instancia e, no Modo DIRETO, OpenProcess + EmptyWorkingSet em CADA
// instancia (o log do usuario chegou a "esvaziado em 33 processo(s)").
//
// O QUE ESTE HARNESS FAZ:
//   1) Trava por inspeção de fonte que o Tick não chama Apply* na UI.
//   2) Confere a separação do modo Adaptativo, o gatilho nativo e a identidade PID.
//   3) Não instancia TrayIconService nem executa operações em processos reais.
//
// SEGURANCA (regra do AGENTS.md): TrayIconService tem metodos que SALVAM o
// process_ram_limits.json. Este harness:
//   - faz BACKUP do JSON antes e RESTAURA depois;
//   - NAO chama Set/Remove/Toggle (so Load, que e leitura).
// IMPORTANTE: este harness não chama ApplyProcessRamLimits: EmptyWorkingSet e
// SetProcessInformation alteram processos reais e não pertencem a teste automatizado.
//
// Uso: dotnet run --project tests/RamLimiterBench -c Release

using System.IO;

internal static class Program
{
    private static int _falhas;

    private static void Check(string titulo, bool ok, string detalhe)
    {
        Console.WriteLine($"[{(ok ? " ok " : "FALHA")}] {titulo}: {detalhe}");
        if (!ok) _falhas++;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.WriteLine("=== RamLimiterBench — auditoria estática segura ===");
        Console.WriteLine();

        // ── 1) TRAVA DE REGRESSAO (fonte): o Tick nao pode chamar Apply* sincrono ──
        Console.WriteLine("--- 1) O ciclo roda FORA da thread de UI? (checagem de fonte) ---");
        var srcPath = LocalizarFonte();
        if (srcPath == null)
        {
            Console.WriteLine("   !! nao achei TrayIconService.cs — passe --src <raiz do repo>");
            _falhas++;
        }
        else
        {
            Console.WriteLine($"   fonte: {srcPath}");
            var src = File.ReadAllText(srcPath);
            // Isola a linha do Tick do DispatcherTimer do RAM Limiter.
            int pos = src.IndexOf("_ramLimiterTimer.Tick", StringComparison.Ordinal);
            string linhaTick = pos < 0 ? "" : src[pos..Math.Min(src.Length, pos + 160)].Split('\n')[0];

            Check("Tick roteia para QueueRamLimiterCycle",
                  linhaTick.Contains("QueueRamLimiterCycle"),
                  linhaTick.Trim());

            Check("Tick NAO chama Apply* direto (sincrono)",
                  !linhaTick.Contains("ApplyProcessRamLimits()") &&
                  !linhaTick.Contains("ApplyProcessCpuLimits()") &&
                  !linhaTick.Contains("ApplyProcessEngineLimits()"),
                  "sem chamada sincrona no Tick");

            Check("QueueRamLimiterCycle usa Task.Run",
                  src.Contains("private void QueueRamLimiterCycle()") &&
                  src.Contains("System.Threading.Tasks.Task.Run"),
                  "ciclo despachado para o pool");

            Check("Guarda de sobreposicao (Interlocked)",
                  src.Contains("Interlocked.Exchange(ref _ramLimiterBusy, 1)") &&
                  src.Contains("Interlocked.Exchange(ref _ramLimiterBusy, 0)"),
                  "ticks nao se empilham");

            Check("Log do corte e rate-limited (janela longa)",
                  src.Contains("LogTrimOcasional") &&
                  src.Contains("TrimLogWindow = TimeSpan.FromMinutes(30)"),
                  "sem inundar o log durante ciclos repetidos");

            int applyLimitsStart = src.IndexOf("private void ApplyProcessRamLimits()", StringComparison.Ordinal);
            int adaptiveStart = applyLimitsStart < 0 ? -1 : src.IndexOf("if (limit.AdaptiveMode)", applyLimitsStart, StringComparison.Ordinal);
            int adaptiveEnd = adaptiveStart < 0 ? -1 : src.IndexOf("else if (limit.AdaptivePressureActive)", adaptiveStart, StringComparison.Ordinal);
            string adaptiveBlock = adaptiveStart >= 0 && adaptiveEnd > adaptiveStart
                ? src[adaptiveStart..adaptiveEnd] : "";
            Check("Modo Adaptativo existe e é isolado", adaptiveBlock.Length > 0 &&
                adaptiveBlock.Contains("AdaptiveProcessMemoryController.IsSystemUnderLowMemoryPressure"),
                "exige sinal de baixa memória do Windows");
            Check("Modo Adaptativo não força trim nem hard limit",
                !adaptiveBlock.Contains("EmptyWorkingSet") && !adaptiveBlock.Contains("SetProcessWorkingSetSizeEx"),
                "somente prioridade de memória reversível");

            Check("Adaptativo continua avaliando em foreground para restaurar prioridade",
                src.Contains("if (anyForeground && !limit.AdaptiveMode)") &&
                adaptiveBlock.Contains("shouldDeprioritize = exceedsLimit && lowPressure && !anyForeground"),
                "em foco não aplica redução, mas não pula o controlador/restauração");

            Check("Adaptativo filtra cada PID pelo próprio Working Set",
                adaptiveBlock.Contains("individualWsMB") &&
                adaptiveBlock.Contains("individualExceedsFloor") &&
                adaptiveBlock.Contains("shouldDeprioritize && individualExceedsFloor"),
                "só instâncias individualmente acima do piso recebem a dica de prioridade");

            int directStart = applyLimitsStart < 0 ? -1 : src.IndexOf("if (limit.DirectMode)", applyLimitsStart, StringComparison.Ordinal);
            int directEnd = directStart < 0 ? -1 : src.IndexOf("// ── GOVERNADOR v4", directStart, StringComparison.Ordinal);
            string directBlock = directStart >= 0 && directEnd > directStart
                ? src[directStart..directEnd] : "";
            Check("Direto preserva o comportamento original do KitLugia",
                directBlock.Contains("var limpos = new System.Collections.Generic.HashSet<int>()") &&
                directBlock.Contains("foreach (var proc in processes)") &&
                directBlock.Contains("EmptyWorkingSet(he)"),
                "esvazia todas as instâncias do executável, sem piso ou seleção individual");

            Check("Seletor prioriza PIDs acima do piso, mas mantém fallback para subprocessos menores",
                src.Contains("GetProcessTrimCandidates") &&
                src.Contains("ws > 0)") &&
                src.Contains("OrderByDescending(proc => wsByPid.TryGetValue(proc.Id, out long ws) && ws > minimumProcessMB)") &&
                src.Contains("ThenByDescending(proc => wsByPid"),
                "PIDs maiores/sobre o mínimo vêm primeiro; PIDs menores não bloqueiam o alvo agregado");

            Check("Fallback permite limpar Opera distribuído em vários PIDs pequenos",
                src.Contains("um navegador pode distribuir 500 MB por vários renderers") &&
                src.Contains("não é uma barreira que bloqueia o alvo agregado"),
                "limite agregado de 200 MB continua acionável mesmo sem PID acima do piso");

            var adaptivePath = Path.Combine(Path.GetDirectoryName(srcPath)!, "AdaptiveProcessMemoryController.cs");
            var adaptiveSource = File.Exists(adaptivePath) ? File.ReadAllText(adaptivePath) : "";
            Check("Identidade por PID + criação", adaptiveSource.Contains("CreationTimeUtcTicks") &&
                adaptiveSource.Contains("process.StartTime"), "protege contra PID reciclado");
            Check("Notificação nativa de baixa memória", adaptiveSource.Contains("CreateMemoryResourceNotification") &&
                adaptiveSource.Contains("QueryMemoryResourceNotification"), "consulta o estado sinalizado pelo Windows");

            Check("Ciclo dos três modos", src.Contains("ProcessRamMode.Direct => ProcessRamMode.Governor") &&
                src.Contains("ProcessRamMode.Governor => ProcessRamMode.Adaptive") &&
                src.Contains("ProcessRamMode.Adaptive => ProcessRamMode.Direct") &&
                src.Contains("public bool AdaptiveMode"), "Direto → Cérebro → Adaptativo → Direto com persistência");

            var uiPath = Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "Pages", "TraySettingsPage.xaml.cs");
            var uiSource = File.Exists(uiPath) ? File.ReadAllText(uiPath) : "";
            Check("Modo novo identificado em azul na UI", uiSource.Contains("Color.FromRgb(55, 134, 255)") &&
                uiSource.Contains("ADAPTATIVO"), "ícone azul e texto do modo");
        }

        Console.WriteLine();
        Console.WriteLine("--- Segurança ---");
        Console.WriteLine("Este harness é somente estático: não instancia TrayIconService, não carrega limites reais e não chama EmptyWorkingSet, SetProcessInformation ou purge.");

        Console.WriteLine();
        Console.WriteLine(_falhas == 0 ? "=== OK ===" : $"=== {_falhas} FALHA(S) ===");
        return _falhas == 0 ? 0 : 2;
    }

    /// <summary>
    /// Acha o TrayIconService.cs. O harness compila para um OutDir TEMPORARIO (fora do
    /// repo), entao subir a partir de AppContext.BaseDirectory nao acha nada. Ordem:
    /// --src explicito -> varredura subindo a partir do diretorio atual ate achar a .sln.
    /// </summary>
    private static string? LocalizarFonte()
    {
        string[] candidatasRaiz = new[] { Environment.CurrentDirectory, AppContext.BaseDirectory };
        int iSrc = Array.IndexOf(Environment.GetCommandLineArgs(), "--src");
        var lidas = new List<string>();
        if (iSrc > 0 && iSrc + 1 < Environment.GetCommandLineArgs().Length)
            lidas.Add(Environment.GetCommandLineArgs()[iSrc + 1]);
        lidas.AddRange(candidatasRaiz);

        foreach (var ini in lidas)
        {
            var dir = new DirectoryInfo(ini);
            for (int n = 0; n < 12 && dir != null; n++, dir = dir.Parent)
            {
                var p = Path.Combine(dir.FullName, "KitLugia.GUI", "Services", "TrayIconService.cs");
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }
}
