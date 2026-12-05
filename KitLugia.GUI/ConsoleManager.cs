using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using KitLugia.GUI.Logging;

// --- CORREÇÃO CRÍTICA: Resolve a ambiguidade ---
using Application = System.Windows.Application;

namespace KitLugia.GUI
{
    public static class ConsoleManager
    {
        // Linhas que aparecem no terminal. Limitada a um teto alto (MaxMirrorLines)
        // apenas para a UI virtualizada nunca precisar materializar tudo.
        public static ObservableCollection<string> Logs { get; } = new ObservableCollection<string>();

        // Evento para avisar a UI para rolar para o final
        public static event Action<bool>? OnLogAdded;

        public static bool IsDebugEnabled { get; set; } = false;

        private readonly record struct PendingLog(string? Key, string Line, bool ScrollToEnd = true);
        private static readonly ConcurrentQueue<PendingLog> _pending = new();
        // Índices das linhas "vivas" (LogOnce). Atualizações substituem a linha
        // existente no mesmo lugar, em vez de empilhar uma nova entrada.
        private static readonly Dictionary<string, int> _liveLineIndexes = new(StringComparer.Ordinal);
        private static bool _flushScheduled;
        private const int BatchSize = 50;
        // Teto da fila pendente: num flood de log (scan verboso), milhares de linhas
        // enfileiravam + backlog no dispatcher = pico de RAM + UI lenta. Passou do
        // teto, descarta as mais antigas e registra quantas foram suprimidas.
        private const int MaxPending = 3000;
        private static int _droppedLines;
        // Teto do espelho em memória. O arquivo guarda tudo (LogStore) — "copiar tudo"
        // não depende deste teto. 20k linhas na memória = ~3 MB, sem estourar RAM.
        // A interface mantém apenas uma janela pequena; o histórico completo fica no arquivo.
        private const int MaxMirrorLines = LogStore.MaxInMemoryLines;
        // Cauda de gravação em disco: continuations encadeadas preservam a ordem entre lotes
        private static Task _logWriteTail = Task.CompletedTask;

        private static void ScheduleFlush()
        {
            if (_flushScheduled) return;
            _flushScheduled = true;

            if (Application.Current?.Dispatcher == null || Application.Current.Dispatcher.HasShutdownFinished)
            {
                _flushScheduled = false;
                return;
            }
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushBatch));
        }

        private static void FlushBatch()
        {
            _flushScheduled = false;
            var batch = new List<PendingLog>(BatchSize);

            while (_pending.TryDequeue(out var msg))
            {
                batch.Add(msg);
                if (batch.Count >= BatchSize) break;
            }

            if (batch.Count == 0) return;

            int dropped = System.Threading.Interlocked.Exchange(ref _droppedLines, 0);
            if (dropped > 0)
                batch.Insert(0, new PendingLog(null, $"[{DateTime.Now:HH:mm:ss}] ... {dropped} linhas suprimidas (flood de log) ..."));

            bool appendedAny = false;
            bool shouldScroll = false;
            foreach (var entry in batch)
            {
                if (entry.Key != null && _liveLineIndexes.TryGetValue(entry.Key, out int index)
                    && index >= 0 && index < Logs.Count)
                {
                    // Substitui no lugar original: o console permanece compacto e
                    // a ordem dos assuntos não muda a cada heartbeat.
                    Logs[index] = entry.Line;
                }
                else
                {
                    if (entry.Key != null) _liveLineIndexes[entry.Key] = Logs.Count;
                    Logs.Add(entry.Line);
                    appendedAny = true;
                    shouldScroll |= entry.ScrollToEnd;
                }
            }

            // Persistência em disco FORA da UI thread; continuations encadeadas
            // garantem que lotes de threads diferentes nunca saiam de ordem.
            var snapshot = new List<string>(batch.Count);
            foreach (var entry in batch) snapshot.Add(entry.Line);
            _logWriteTail = _logWriteTail.ContinueWith(_ => LogStore.AppendLines(snapshot), TaskScheduler.Default);

            // Trim do espelho da UI: remove do INÍCIO mantendo as mais recentes.
            if (Logs.Count > MaxMirrorLines)
            {
                int remove = Logs.Count - MaxMirrorLines;
                for (int i = 0; i < remove; i++)
                    Logs.RemoveAt(0);

                if (_liveLineIndexes.Count > 0)
                {
                    var keys = new List<string>(_liveLineIndexes.Keys);
                    foreach (var key in keys)
                    {
                        int index = _liveLineIndexes[key] - remove;
                        if (index < 0) _liveLineIndexes.Remove(key);
                        else _liveLineIndexes[key] = index;
                    }
                }
            }

            // Atualizações de linhas existentes não exigem scroll nem atualização
            // do contador. Evita trabalho de layout em cada heartbeat do monitor.
            if (appendedAny) OnLogAdded?.Invoke(shouldScroll);

            // Cada despacho processa no máximo BatchSize linhas. Agenda o próximo lote
            // imediatamente para não deixar backlog parado até o próximo evento de log.
            if (!_pending.IsEmpty) ScheduleFlush();
        }

        public static void WriteLine(string message)
        {
            _pending.Enqueue(new PendingLog(null, $"[{DateTime.Now:HH:mm:ss}] {message}"));
            if (_pending.Count > MaxPending && _pending.TryDequeue(out _))
                System.Threading.Interlocked.Increment(ref _droppedLines);
            ScheduleFlush();
        }

        // Mensagens de confirmação do console (ex.: resultado de copiar logs) são
        // registradas normalmente, mas não devem forçar layout/rolagem da lista.
        public static void WriteStatusLine(string message)
        {
            _pending.Enqueue(new PendingLog(null, $"[{DateTime.Now:HH:mm:ss}] {message}", false));
            if (_pending.Count > MaxPending && _pending.TryDequeue(out _))
                System.Threading.Interlocked.Increment(ref _droppedLines);
            ScheduleFlush();
        }

        public static void WriteError(string error)
        {
            _pending.Enqueue(new PendingLog(null, $"[{DateTime.Now:HH:mm:ss}] [ERRO] {error}"));
            if (_pending.Count > MaxPending && _pending.TryDequeue(out _))
                System.Threading.Interlocked.Increment(ref _droppedLines);
            ScheduleFlush();
        }

        public static void UpsertLine(string key, string message)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                WriteLine(message);
                return;
            }

            _pending.Enqueue(new PendingLog(key, $"[{DateTime.Now:HH:mm:ss}] {message}"));
            if (_pending.Count > MaxPending && _pending.TryDequeue(out _))
                System.Threading.Interlocked.Increment(ref _droppedLines);
            ScheduleFlush();
        }

        public static void Clear()
        {
            if (Application.Current?.Dispatcher == null || Application.Current.Dispatcher.HasShutdownFinished) return;
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Logs.Clear();
                _liveLineIndexes.Clear();
                _pending.Clear();
                System.Threading.Interlocked.Exchange(ref _droppedLines, 0);
                LogStore.Clear();
            }));
        }

        // Método para otimizar performance - retorna logs recentes
        public static List<string> GetRecentLogs(int count)
        {
            var recentLogs = new List<string>();
            int startIndex = Math.Max(0, Logs.Count - count);

            for (int i = startIndex; i < Logs.Count; i++)
            {
                recentLogs.Add(Logs[i]);
            }

            return recentLogs;
        }

        // O limite de 500 linhas foi substituído pela virtualização + LogStore completo.
        // Mantido pelo console por compatibilidade; agora informa a realidade.
        public static void HandleConsoleCommand(string command)
        {
            if (command.Trim().ToLower() == "loglimit")
            {
                WriteLine("🔓 Logs são ILIMITADOS por design: arquivo completo em disco + virtualização na interface.");
                WriteLine($"📁 Arquivo de log: {LogStore.FilePath}");
            }
        }
    }
}
