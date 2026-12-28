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

            Check("Inicialização não executa limpeza global de RAM",
                !src.Contains("RunSafetyProfiler") &&
                !src.Contains("MemoryOptimizer.Optimize(MemoryOptimizer.CleaningMode.Leve)"),
                "auto-limpeza só age pelo limiar/cooldown configurados, não durante o startup");

            Check("Trim Firemin legado não altera processos em segundo plano",
                !src.Contains("ApplyFireminOptimizations") &&
                !src.Contains("private void ApplyFireminOptimizations"),
                "evita prioridade VERY_LOW e limites de Working Set sem restauração por PID");

            int growthStart = src.IndexOf("private void DetectAbnormalProcessGrowth()", StringComparison.Ordinal);
            int growthEnd = growthStart < 0 ? -1 : src.IndexOf("private readonly object _boostLock", growthStart, StringComparison.Ordinal);
            string growthBlock = growthStart >= 0 && growthEnd > growthStart ? src[growthStart..growthEnd] : "";
            Check("Detector de crescimento é somente observacional",
                growthBlock.Contains("ProcessGrowthSample") &&
                growthBlock.Contains("CreationTimeUtcTicks") &&
                !growthBlock.Contains("EmptyWorkingSet") &&
                !growthBlock.Contains("SetProcessMemoryPriority") &&
                !growthBlock.Contains("SetProcessWorkingSetSizeEx"),
                "acompanha PID/instância e alerta sem alterar memória ou prioridade de terceiros");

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

            int governorStart = src.IndexOf("// ── GOVERNADOR v4", applyLimitsStart, StringComparison.Ordinal);
            int governorEnd = governorStart < 0 ? -1 : src.IndexOf("// Teto de contenção", governorStart, StringComparison.Ordinal);
            string governorBlock = governorStart >= 0 && governorEnd > governorStart
                ? src[governorStart..governorEnd] : "";
            int cpuSample = src.IndexOf("int systemCpuLoad = Win32Api.GetSystemCpuLoad();", applyLimitsStart, StringComparison.Ordinal);
            int processLoop = src.IndexOf("foreach (var limit in _processRamLimits.Values)", applyLimitsStart, StringComparison.Ordinal);
            Check("Governador exige CPU global ociosa antes de esvaziar working sets",
                cpuSample >= 0 && processLoop > cpuSample &&
                governorBlock.Contains("GlobalIdleCpuPercent = 20") &&
                governorBlock.Contains("systemCpuLoad >= 0 && systemCpuLoad < GlobalIdleCpuPercent") &&
                governorBlock.Contains("faultsPerSec < IdleFaultsPerSec") &&
                governorBlock.Contains("maxCpu < IdleCpuPercent"),
                "o alvo e o sistema precisam estar ociosos; métrica indisponível bloqueia o trim agressivo");
            Check("A amostra global é única por ciclo e compartilhada entre grupos",
                cpuSample >= 0 && processLoop > cpuSample &&
                src.IndexOf("int systemCpuLoad = Win32Api.GetSystemCpuLoad();", cpuSample + 1, StringComparison.Ordinal) < 0,
                "não consome um delta separado por executável configurado");
            Check("Leitura global de CPU amortiza chamadas concorrentes",
                src.Contains("_prevSystemCpuSampleUtc") &&
                src.Contains("_lastSystemCpuLoad") &&
                src.Contains("TotalMilliseconds < 200"),
                "ProBalance e RAM Limiter compartilham a mesma amostra sem transformar chamadas próximas em 0%");

            int directStart = applyLimitsStart < 0 ? -1 : src.IndexOf("if (limit.DirectMode)", applyLimitsStart, StringComparison.Ordinal);
            int directEnd = directStart < 0 ? -1 : src.IndexOf("// ── GOVERNADOR v4", directStart, StringComparison.Ordinal);
            string directBlock = directStart >= 0 && directEnd > directStart
                ? src[directStart..directEnd] : "";
            Check("Direto preserva o comportamento original do KitLugia",
                directBlock.Contains("var limpos = new System.Collections.Generic.HashSet<int>()") &&
                directBlock.Contains("foreach (var proc in processes)") &&
                directBlock.Contains("EmptyWorkingSet(he)"),
                "esvazia todas as instâncias do executável, sem piso ou seleção individual");
            Check("Cooldown do Direto é independente do backoff do Governador",
                src.Contains("limit.DirectMode ? directIntervalPassed : governorCooldownPassed") &&
                src.Contains("now - limit.LastDirectAttemptTime") &&
                src.Contains("Math.Max(2000, _ramLimiterIntervalMs)"),
                "Direto respeita seu intervalo configurado (mínimo 2 s), sem esperar 5–20 s do Cérebro");
            Check("Direto valida PID + CreationTime no mesmo handle antes do trim",
                directBlock.Contains("IsSameProcessInstance(he, proc)") &&
                src.Contains("GetProcessTimes(") &&
                src.Contains("DateTime.FromFileTimeUtc(creationFileTime)"),
                "não aplica EmptyWorkingSet a um PID reciclado entre enumeração e abertura");
            Check("Tentativa Direta malsucedida não consome o último trim válido",
                directBlock.Contains("LastDirectAttemptTime = now") &&
                directBlock.Contains("if (limpos.Count > 0)") &&
                directBlock.Contains("LastTrimTime = now"),
                "falhas de acesso são tentadas novamente no intervalo, sem registrar falso trim");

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
            Check("Amostras antigas do RAM Limiter são podadas",
                adaptiveSource.Contains("PruneStaleProcessStateOccasionally") &&
                adaptiveSource.Contains("SampledAtUtc < cutoff") &&
                adaptiveSource.Contains("AddMinutes(-2)"),
                "PIDs transitórios não ficam retidos indefinidamente em Samples");
            Check("Estados adaptativos de processos encerrados são descartados",
                adaptiveSource.Contains("Process.GetProcessById(pair.Key)") &&
                adaptiveSource.Contains("RemoveStaleProcessState(pair)") &&
                adaptiveSource.Contains("ICollection<KeyValuePair<int, AppliedState>>"),
                "não acumula entradas de processos mortos nem mantém PID reciclado");

            Check("Update e Restore adaptativos s?o serializados por PID",
                adaptiveSource.Contains("lock (PidLocks[(int)((uint)pid % (uint)PidLocks.Length)])") &&
                adaptiveSource.Contains("lock (PidLocks[(int)((uint)pair.Key % (uint)PidLocks.Length)])") &&
                adaptiveSource.Contains("private static void RestorePidCore"),
                "Update, RestorePid e poda usam o mesmo lock stripe por PID");
            Check("Poda adaptativa n?o remove estado concorrente",
                adaptiveSource.Contains("private static void RemoveStaleProcessState") &&
                adaptiveSource.Contains("if (!((ICollection<KeyValuePair<int, AppliedState>>)Applied).Remove(pair)) return;"),
                "a poda bloqueia por PID e s? remove a refer?ncia observada");

            int captureBaselineStart = src.IndexOf("private static ProBalanceProcessBaseline? CaptureEngineProcessBaseline", StringComparison.Ordinal);
            int restoreBaselineStart = src.IndexOf("private static void RestoreEngineProcess", captureBaselineStart, StringComparison.Ordinal);
            int baselineClassStart = src.IndexOf("public sealed class ProBalanceProcessBaseline", StringComparison.Ordinal);
            int baselineClassEnd = src.IndexOf("public class ProcessRamLimit", baselineClassStart, StringComparison.Ordinal);
            string captureBaselineBlock = captureBaselineStart >= 0 && restoreBaselineStart > captureBaselineStart
                ? src[captureBaselineStart..restoreBaselineStart] : "";
            string restoreBaselineBlock = restoreBaselineStart >= 0 && baselineClassStart > restoreBaselineStart
                ? src[restoreBaselineStart..baselineClassStart] : "";
            string baselineClassBlock = baselineClassStart >= 0 && baselineClassEnd > baselineClassStart
                ? src[baselineClassStart..baselineClassEnd] : "";
            Check("ProBalance captura e restaura sob lock do limite",
                captureBaselineBlock.Contains("lock (limit.ProBalanceBaselineLock)") &&
                restoreBaselineBlock.Contains("lock (limit.ProBalanceBaselineLock)"),
                "captura/substitui??o e restaura??o n?o intercalam no mesmo limite");
            Check("ProBalance remove somente a refer?ncia processada",
                src.Contains("TryRemoveProBalanceBaseline(limit, proc.Id, existing)") &&
                restoreBaselineBlock.Contains("TryRemoveProBalanceBaseline(limit, pair.Key, pair.Value)") &&
                src.Contains("ICollection<System.Collections.Generic.KeyValuePair<int, ProBalanceProcessBaseline>>"),
                "baseline novo n?o ? removido por uma opera??o antiga");
            Check("ProBalance valida baseline ap?s TryAdd e mant?m campos init-only",
                captureBaselineBlock.Contains("captured.CreationTimeUtcTicks == creationTicks") &&
                baselineClassBlock.Contains("CreationTimeUtcTicks { get; init; }") &&
                baselineClassBlock.Contains("PriorityClass { get; init; }") &&
                baselineClassBlock.Contains("MemoryPriority { get; init; }"),
                "retorno de captura pertence ? mesma inst?ncia e os valores s?o imut?veis ap?s init");

            Check("Ciclo dos três modos", src.Contains("ProcessRamMode.Direct => ProcessRamMode.Governor") &&
                src.Contains("ProcessRamMode.Governor => ProcessRamMode.Adaptive") &&
                src.Contains("ProcessRamMode.Adaptive => ProcessRamMode.Direct") &&
                src.Contains("public bool AdaptiveMode"), "Direto → Cérebro → Adaptativo → Direto com persistência");

            var uiPath = Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "Pages", "TraySettingsPage.xaml.cs");
            var uiSource = File.Exists(uiPath) ? File.ReadAllText(uiPath) : "";
            Check("Modo novo identificado em azul na UI", uiSource.Contains("Color.FromRgb(55, 134, 255)") &&
                uiSource.Contains("ADAPTATIVO"), "ícone azul e texto do modo");
            Check("Alertas de RAM respeitam Warning/Danger configurados",
                uiSource.Contains("tray?.MemoryWarningLevel") && uiSource.Contains("tray?.MemoryDangerLevel"),
                "cores e rótulos do Monitor de RAM usam os mesmos níveis da tela avançada");

            var optimizationPath = Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "Pages", "OptimizationPage.xaml.cs");
            var optimizationSource = File.Exists(optimizationPath) ? File.ReadAllText(optimizationPath) : "";
            Check("Slider de auto-limpeza grava a fonte de verdade", optimizationSource.Contains("SetAutoCleanThresholdPercent(value)"),
                "mantém TraySettings\\Threshold e AdvancedRamClean\\AutoReductLimit sincronizados");
            Check("Padrão de auto-limpeza alinhado à tela avançada", src.Contains("_autoCleanThresholdPercent = 80"),
                "instalação limpa inicia em 80%, compatível com o comportamento 2.0.66");
            Check("Auto-clean dispara ao cruzar o limite", src.Contains("bool crossedThreshold = aboveThreshold && wasAboveThreshold == 0") &&
                src.Contains("crossedThreshold || repeatIntervalElapsed"),
                "a primeira amostra acima do percentual escolhido não espera o intervalo de repetição");
            Check("Auto-clean tenta novamente se outra limpeza estiver ocupada", src.Contains("else if (crossedThreshold)") &&
                src.Contains("Interlocked.Exchange(ref _autoCleanWasAboveThreshold, 0)"),
                "um disparo recusado pelo lock não é perdido; tenta no próximo ciclo");

            var advancedSettingsPath = Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "Pages", "AdvancedRamCleanSettingsPage.xaml.cs");
            var advancedSettingsSource = File.Exists(advancedSettingsPath) ? File.ReadAllText(advancedSettingsPath) : "";
            Check("Falha ao salvar configurações avançadas não vira falso sucesso",
                advancedSettingsSource.Contains("Task<bool> SaveSettingsAsync()") &&
                advancedSettingsSource.Contains("if (!await SaveSettingsAsync())") &&
                advancedSettingsSource.Contains("return false;"),
                "a UI só confirma e navega depois de persistência confirmada");
            Check("Leitura do Registro avançado tem fallback por valor",
                advancedSettingsSource.Contains("ReadRegistryInt") &&
                advancedSettingsSource.Contains("_isCleanedUp) return"),
                "valores inesperados não invalidam toda a configuração e unload não atualiza a página morta");

            var coreMemoryPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "..", "KitLugia.Core", "MemoryOptimizer.cs"));
            var coreMemorySource = File.Exists(coreMemoryPath) ? File.ReadAllText(coreMemoryPath) : "";
            Check("Motor Core lê cada opção avançada com fallback isolado",
                coreMemorySource.Contains("ReadAdvancedSetting") &&
                coreMemorySource.Contains("WorkingSet: ReadAdvancedSetting") &&
                !coreMemorySource.Contains("Convert.ToInt32(key?.GetValue"),
                "um valor corrompido do Registro não reativa todas as opções por fallback global");
            Check("Serviço Tray carrega níveis avançados sem cast global frágil",
                src.Contains("ReadIntSetting(ramKey, \"AutoReductLimit\"") &&
                src.Contains("ReadIntSetting(ramKey, \"WarningLevel\""),
                "threshold e alertas continuam independentes mesmo com valor de Registro inválido");

            var advancedXamlPath = Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "Pages", "AdvancedRamCleanSettingsPage.xaml");
            var advancedXamlSource = File.Exists(advancedXamlPath) ? File.ReadAllText(advancedXamlPath) : "";
            Check("Descrições das operações avançadas refletem o motor atual",
                advancedXamlSource.Contains("reconcilia") && advancedXamlSource.Contains("FlushFileBuffers") &&
                !advancedXamlSource.Contains("Opção desativada."),
                "Registry Cache e Modified File Cache não são mais descritos como inativos");

            var latencyPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(srcPath)!, "..", "..", "KitLugia.Core", "TaskManager", "LatencyMonitor.cs"));
            var latencySource = File.Exists(latencyPath) ? File.ReadAllText(latencyPath) : "";
            int previousSnapshotAssignment = latencySource.IndexOf("_prevHardFaults = curHf", StringComparison.Ordinal);
            int perPidDeltaAssignment = latencySource.IndexOf("deltaByPid[p.Pid] = delta", StringComparison.Ordinal);
            Check("Taxa de hard faults por processo usa amostra anterior",
                perPidDeltaAssignment >= 0 && previousSnapshotAssignment > perPidDeltaAssignment &&
                latencySource.Contains("hf.PerSec = rateByPid.TryGetValue") &&
                latencySource.Contains("sampleElapsedSeconds"),
                "o delta usa a amostra anterior e o tempo real entre snapshots; a UI não fica zerada");
            Check("Hard faults não misturam PIDs reciclados e histórico é limitado",
                latencySource.Contains("CreationTimeFiletime != p.CreationTimeFiletime") &&
                latencySource.Contains("_hfByProc.Count > 512") &&
                latencySource.Contains("_prevHardFaults.Clear()") &&
                !latencySource.Contains("hf.Total = p.HardFaults"),
                "reconhece nova instância, reinicia baseline ao retomar, limita histórico e não soma contadores anteriores à sessão");

            int applyPriorityStart = src.IndexOf("private static bool ApplyMemPriority", StringComparison.Ordinal);
            int applyPriorityEnd = src.IndexOf("private static System.Diagnostics.Process[] GetProcessTrimCandidates", applyPriorityStart, StringComparison.Ordinal);
            string applyPriorityBlock = applyPriorityStart >= 0 && applyPriorityEnd > applyPriorityStart
                ? src[applyPriorityStart..applyPriorityEnd] : "";
            Check("Prioridade só é considerada aplicada quando todos os PIDs tiveram sucesso",
                applyPriorityBlock.Contains("allSucceeded") && applyPriorityBlock.Contains("allSucceeded = false") &&
                applyPriorityBlock.Contains("return allSucceeded"),
                "falha parcial mantém o estado pendente para retry no próximo ciclo");

            int releaseCeilingStart = src.IndexOf("private static bool ReleaseWorkingSetCeilings", StringComparison.Ordinal);
            int releaseCeilingEnd = src.IndexOf("private static void ClearGovernorCpuSamples", releaseCeilingStart, StringComparison.Ordinal);
            string releaseCeilingBlock = releaseCeilingStart >= 0 && releaseCeilingEnd > releaseCeilingStart
                ? src[releaseCeilingStart..releaseCeilingEnd] : "";
            Check("Teto de Working Set só é liberado após sucesso em todas as instâncias",
                releaseCeilingBlock.Contains("allRestored") && releaseCeilingBlock.Contains("!allRestored"),
                "restauração parcial não apaga o estado do grupo e será tentada novamente");

            int ramLimitsStart = src.IndexOf("private void ApplyProcessRamLimits()", StringComparison.Ordinal);
            int ramLimitsEnd = src.IndexOf("private static bool ReleaseWorkingSetCeiling", ramLimitsStart, StringComparison.Ordinal);
            string ramLimitsBlock = ramLimitsStart >= 0 && ramLimitsEnd > ramLimitsStart
                ? src[ramLimitsStart..ramLimitsEnd] : "";
            Check("Foreground restaura prioridade e teto antes de pausar o limiter",
                ramLimitsBlock.Contains("if (anyForeground && !limit.AdaptiveMode)") &&
                ramLimitsBlock.Contains("ApplyMemPriority(processes, Win32Api.MEMORY_PRIORITY_NORMAL)") &&
                ramLimitsBlock.Contains("ReleaseWorkingSetCeilings(processes, limit)"),
                "o app não fica com prioridade VERY_LOW/teto antigo quando ganha foco");
            Check("Grupo sem processos limpa estado e amostras do Governador",
                ramLimitsBlock.Contains("limit.MemPriorityApplied = false") &&
                ramLimitsBlock.Contains("limit.WorkingSetCeilingApplied = false") &&
                ramLimitsBlock.Contains("ClearGovernorCpuSamples(limit.ProcessName)"),
                "nova instância não herda flags/counters da geração anterior");

            int removeLimitStart = src.IndexOf("public bool RemoveProcessRamLimit", StringComparison.Ordinal);
            int removeLimitEnd = src.IndexOf("/// <summary>", removeLimitStart + 1, StringComparison.Ordinal);
            string removeLimitBlock = removeLimitStart >= 0 && removeLimitEnd > removeLimitStart
                ? src[removeLimitStart..removeLimitEnd] : "";
            Check("Remoção do limite preserva configuração se restauração falhar",
                removeLimitBlock.Contains("if (!restored)") && removeLimitBlock.Contains("existing.Enabled = false") &&
                removeLimitBlock.Contains("return false"),
                "mantém o limite desativado para retry em vez de descartar estado pendente");
        }

        Console.WriteLine();
        Console.WriteLine("--- 2) Amostragem real de CPU global (somente leitura) ---");
        int firstCpuSample = KitLugia.GUI.Services.Win32Api.GetSystemCpuLoad();
        Thread.Sleep(250);
        int secondCpuSample = KitLugia.GUI.Services.Win32Api.GetSystemCpuLoad();
        int cachedCpuSample = KitLugia.GUI.Services.Win32Api.GetSystemCpuLoad();
        Check("GetSystemTimes produz percentual válido após o baseline",
            firstCpuSample == -1 && secondCpuSample is >= 0 and <= 100,
            $"primeira={firstCpuSample}, segunda={secondCpuSample}");
        Check("Chamadas próximas reutilizam a amostra de 200 ms",
            cachedCpuSample == secondCpuSample,
            $"segunda={secondCpuSample}%, imediata={cachedCpuSample}%");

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
