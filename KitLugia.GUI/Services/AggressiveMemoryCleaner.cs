using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Threading;

using Logger = KitLugia.Core.Logger;

namespace KitLugia.GUI.Services
{
    /// <summary>
    /// Só limpa quando o uso de memória atinge o limite configurado
    /// </summary>
    public static class AggressiveMemoryCleaner
    {
        private static DispatcherTimer? _monitorTimer;
        private static DateTime _lastCleanup = DateTime.MinValue;
        private static readonly object _cleanupLock = new();
        private static EventHandler? _monitorTickHandler;

        // Configurações
        private static long _memoryLimitMB = 150; // Limite padrão: 150MB
        private static long _memoryLimitBytes => _memoryLimitMB * 1024 * 1024;
        private static int _checkIntervalSeconds = 30;

        // Estatísticas
        public static long TotalMemoryFreed { get; private set; }
        public static int CleanupCount { get; private set; }
        public static DateTime LastCleanupTime { get; private set; }
        public static long MemoryLimitMB => _memoryLimitMB;

        /// <summary>
        /// Define o limite de memória em MB para acionar limpeza
        /// </summary>
        public static void SetMemoryLimit(long limitMB)
        {
            _memoryLimitMB = Math.Max(50, limitMB); // Mínimo 50MB
            Logger.Log($"🧹 Limite de memória definido: {_memoryLimitMB} MB");
        }

        /// <summary>
        /// Inicia monitoramento inteligente de memória
        /// </summary>
        public static void StartIntelligentMonitoring(int checkIntervalSeconds = 30, long memoryLimitMB = 150)
        {
            StopIntelligentMonitoring();

            _memoryLimitMB = memoryLimitMB;
            _checkIntervalSeconds = checkIntervalSeconds;

            _monitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(_checkIntervalSeconds)
            };

            _monitorTickHandler = (s, e) => CheckMemoryAndCleanupIfNeeded();
            _monitorTimer.Tick += _monitorTickHandler;
            _monitorTimer.Start();

            Logger.Log($"🧹 Monitoramento inteligente iniciado - Limite: {_memoryLimitMB}MB, Verificação: {_checkIntervalSeconds}s");
        }

        /// <summary>
        /// Para monitoramento
        /// </summary>
        public static void StopIntelligentMonitoring()
        {
            if (_monitorTimer != null && _monitorTickHandler != null)
            {
                _monitorTimer.Tick -= _monitorTickHandler;
            }
            _monitorTimer?.Stop();
            _monitorTimer = null;
            _monitorTickHandler = null;
        }

        /// <summary>
        /// Verifica uso de memória e limpa se necessário
        /// </summary>
        // ─── Anti-spam + backoff quando o limite e' inalcancavel (06/10/2026) ───
        //
        // O log repetia "Iniciando limpeza..." a cada 60 s porque (a) o log vinha antes
        // da guarda de 30 s e (b) o heap gerenciado nunca caia abaixo do teto: 539 MB
        // contra um limite de 200 MB. Resultado: GC forcado eterno, log eterno, e
        // nenhuma memoria liberada. Agora:
        //   - a guarda de throttle roda ANTES do log (o log nunca mente);
        //   - o log de inicio e' rate-limitado;
        //   - se N limpezas seguidas nao liberam nada, o motor PARA de tentar por um
        //     intervalo que cresce, e avisa UMA vez que o limite esta inalcancavel.
        private static readonly TimeSpan MinCleanupInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StartLogWindow = TimeSpan.FromMinutes(5);
        private static int _consecutiveNoEffect;
        private static int _noEffectWarned;
        private static DateTime _retryNotBefore = DateTime.MinValue;
        private static DateTime _lastStartLog = DateTime.MinValue;
        private static bool _cleanupInFlight;

        private const int NoEffectStreakBeforeBackoff = 3;
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Verifica uso de memória e limpa se necessário
        /// </summary>
        private static void CheckMemoryAndCleanupIfNeeded()
        {
            try
            {
                long currentMemory = GC.GetTotalMemory(false);

                // 1. Abaixo do limite: nada a fazer (e nada a logar).
                if (currentMemory <= _memoryLimitBytes) return;

                // 2. Em backoff: o limite esta comprovadamente inalcancavel com o que
                //    temos. Tentar de novo seria desperdicio de CPU.
                if (DateTime.UtcNow < _retryNotBefore) return;

                // 3. Throttle — ANTES do log, para a linha nunca dizer "iniciando"
                //    quando a chamada vai ser descartada.
                lock (_cleanupLock)
                {
                    if (_cleanupInFlight) return;
                    if (DateTime.Now - _lastCleanup < MinCleanupInterval) return;
                    _lastCleanup = DateTime.Now;
                    _cleanupInFlight = true;
                }

                var agora = DateTime.UtcNow;
                if (agora - _lastStartLog >= StartLogWindow)
                {
                    _lastStartLog = agora;
                    Logger.Log($"🧹 Memória gerenciada: {currentMemory / 1024 / 1024:F1}MB - Teto: {_memoryLimitMB}MB - Iniciando limpeza...");
                }
                else if (Logger.VerboseCheckLogs)
                {
                    Logger.Log($"🧹 Memória gerenciada: {currentMemory / 1024 / 1024:F1}MB acima do teto - limpeza adiada pelo intervalo mínimo.");
                }

                _ = PerformIntelligentCleanupCore(reservationOwnedByCaller: true);
            }
            catch (Exception ex) { Logger.LogWarning("Unknown", $"CheckMemory: {ex.Message}"); }
        }

        /// <summary>
        /// Executa uma limpeza de memória agora (usado pelo botão "limpar agora" e pelo
        /// timer). Respeita o intervalo mínimo entre passadas.
        /// </summary>
        public static async Task<(long MemoryBefore, long MemoryAfter, long Freed)> PerformIntelligentCleanup()
        {
            return await PerformIntelligentCleanupCore(reservationOwnedByCaller: false);
        }

        /// <summary>
        /// Executa a limpeza. O chamador pode ja ter reservado a janela (o timer faz isso
        /// antes de logar), entao nao devolvemos a reserva aqui.
        /// </summary>
        private static async Task<(long MemoryBefore, long MemoryAfter, long Freed)> PerformIntelligentCleanupCore(bool reservationOwnedByCaller)
        {
            lock (_cleanupLock)
            {
                if (!reservationOwnedByCaller)
                {
                    if (_cleanupInFlight) return (0, 0, 0);
                    if (DateTime.Now - _lastCleanup < MinCleanupInterval)
                        return (0, 0, 0); // Evita limpezas muito frequentes
                    _lastCleanup = DateTime.Now;
                    _cleanupInFlight = true;
                }
            }

            var before = GC.GetTotalMemory(false);

            try
            {
                // DataContext de uma Page invisível não é prova de referência órfã.
                // O lifecycle de navegação é o proprietário do descarte; nunca zerar
                // DataContext de páginas reutilizáveis a partir de um timer global.

                // Coleta otimizada não bloqueante; as métricas do GC são registradas
                // separadamente do Working Set/Private Bytes do processo.
                bool collectionRequested = await ForceLightGC();

                var after = GC.GetTotalMemory(false);
                var freed = before - after;

                if (!collectionRequested)
                {
                    _retryNotBefore = DateTime.UtcNow + MinCleanupInterval;
                    return (before, after, 0);
                }

                if (freed > 1024 * 1024) // Só loga se liberou mais de 1MB
                {
                    TotalMemoryFreed += freed;
                    CleanupCount++;
                    LastCleanupTime = DateTime.Now;
                    _consecutiveNoEffect = 0;
                    _retryNotBefore = DateTime.MinValue;

                    Logger.Log($"🧹 Heap gerenciado: delta observado {freed / 1024 / 1024:F1}MB (não equivale a RAM devolvida ao Windows; total acumulado de deltas: {TotalMemoryFreed / 1024 / 1024:F1}MB)");
                }
                else
                {
                    // Nada saiu. Se isso se repetir, o teto esta inalcancavel com GC:
                    // parar de forcar a cada minuto e dizer isso uma unica vez.
                    _consecutiveNoEffect++;
                    if (_consecutiveNoEffect >= NoEffectStreakBeforeBackoff)
                    {
                        var backoff = TimeSpan.FromSeconds(Math.Min(
                            MaxBackoff.TotalSeconds,
                            MinCleanupInterval.TotalSeconds * Math.Pow(2, _consecutiveNoEffect - NoEffectStreakBeforeBackoff)));
                        _retryNotBefore = DateTime.UtcNow + backoff;

                        if (_noEffectWarned < 2)
                        {
                            _noEffectWarned++;
                            Logger.Log(
                                $"⚠️ Memória gerenciada ({after / 1024 / 1024:F1}MB) acima do teto de {_memoryLimitMB}MB há " +
                                $"{_consecutiveNoEffect} limpezas sem efeito. O que está acima do teto é heap VIVO (referenciado), " +
                                $"não lixo: forçar GC não baixa. Pausando as tentativas por {backoff.TotalMinutes:F0} min. " +
                                $"Se quiser reduzir mesmo assim, feche as páginas abertas ou aumente o teto.");
                        }
                    }
                }

                return (before, after, freed);
            }
            catch (Exception ex) { Logger.LogWarning("Unknown", $"PerformIntelligentCleanup: {ex.Message}"); return (before, before, 0); }
            finally { lock (_cleanupLock) { _cleanupInFlight = false; } }
        }

        // Mantém o método antigo para compatibilidade (chama o novo)
        public static async Task<(long MemoryBefore, long MemoryAfter, long Freed)> PerformAggressiveCleanup()
        {
            return await PerformIntelligentCleanup();
        }

        /// <summary>
        /// Mais eficiente que GC.Collect() - permite que o GC trabalhe naturalmente
        /// </summary>
        private static async Task<bool> ForceLightGC()
        {
            return await Task.Run(() =>
            {
                try
                {
                    var info = GC.GetGCMemoryInfo();
                    bool gcPressure = info.HighMemoryLoadThresholdBytes > 0 &&
                        info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes * 0.85;
                    if (GC.GetTotalMemory(false) <= _memoryLimitBytes || !gcPressure)
                        return false;
                    GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("Unknown", $"ForceLightGC: {ex.Message}");
                    return false;
                }
            });
        }
        
        /// <summary>
        /// Obtém relatório detalhado do estado da memória
        /// </summary>
        public static string GetDetailedMemoryReport()
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                var gcInfo = GC.GetGCMemoryInfo();
                var gcMemory = GC.GetTotalMemory(false);
                var workingSet = proc.WorkingSet64;
                var privateMemory = proc.PrivateMemorySize64;

                return $"""
                    === RELATÓRIO DE MEMÓRIA INTELIGENTE ===

                    📊 GC Memory: {gcMemory / 1024 / 1024:F1} MB
                    🧱 GC Heap comprometido: {gcInfo.TotalCommittedBytes / 1024 / 1024:F1} MB
                    📈 GC Memory Load: {gcInfo.MemoryLoadBytes / 1024 / 1024:F1} / {gcInfo.HighMemoryLoadThresholdBytes / 1024 / 1024:F1} MB
                    🏠 Working Set: {workingSet / 1024 / 1024:F1} MB
                    🔒 Private Memory: {privateMemory / 1024 / 1024:F1} MB

                    📈 Gerações GC:
                       Gen 0: {GC.CollectionCount(0)} coleções
                       Gen 1: {GC.CollectionCount(1)} coleções
                       Gen 2: {GC.CollectionCount(2)} coleções

                    🎯 Limite Configurado: {_memoryLimitMB} MB
                    🧹 Limpezas Realizadas: {CleanupCount}
                    💾 Total Liberado: {TotalMemoryFreed / 1024 / 1024:F1} MB
                    ⏰ Última Limpeza: {LastCleanupTime:HH:mm:ss}
                    ===========================================
                    """;
            }
            catch (Exception ex)
            {
                return $"Erro ao gerar relatório: {ex.Message}";
            }
        }
    }
}
