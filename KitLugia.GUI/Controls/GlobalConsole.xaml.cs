using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using KitLugia.GUI.Logging;

// Resolve ambiguidades
using UserControl = System.Windows.Controls.UserControl;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;

namespace KitLugia.GUI.Controls
{
    public sealed class LogLineBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            string line = value as string ?? "";
            if (GlobalConsole.IsErrorLine(line)) return System.Windows.Media.Brushes.IndianRed;
            if (GlobalConsole.IsWarningLine(line)) return System.Windows.Media.Brushes.Orange;
            if (GlobalConsole.IsSuccessLine(line)) return System.Windows.Media.Brushes.LightGreen;
            if (line.Contains("[DISK]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[BACKGROUND TASK]", StringComparison.OrdinalIgnoreCase)) return System.Windows.Media.Brushes.LightSkyBlue;
            return new SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 210, 210));
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => System.Windows.Data.Binding.DoNothing;
    }

    public partial class GlobalConsole : UserControl
    {
        // Evento para avisar a MainWindow que o usuário quer fechar o console
        public event EventHandler? RequestClose;

        // Auto-scroll inteligente: só acompanha se o usuário estiver no rodapé.
        private bool _stickToBottom = true;
        private bool _copyAllInFlight;
        private bool _refreshScheduled;
        private bool _refreshShouldScroll;

        public GlobalConsole()
        {
            InitializeComponent();

            LogList.ItemsSource = ConsoleManager.Logs;

            // ScrollChanged é evento do ScrollViewer interno do template do ListBox (roteado).
            LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(LogList_ScrollChanged));

            // Captura Ctrl+C / Ctrl+A em QUALQUER parte do console (tunneling), mesmo
            // quando o foco está na barra de ferramentas e não no ListBox.
            PreviewKeyDown += GlobalConsole_PreviewKeyDown;

            // Sincroniza com o ConsoleManager
            ConsoleManager.OnLogAdded += OnLogAdded;

            UpdateStatusDisplay();
        }

        // Anexa ao dispatcher (barato) e bate o scroll no fim somente quando o usuário
        // estiver no rodapé — investigar logs antigos não é mais roubado pelo auto-scroll.
        private void OnLogAdded(bool shouldScroll)
        {
            if (Application.Current?.Dispatcher == null || Application.Current.Dispatcher.HasShutdownFinished) return;
            _refreshShouldScroll |= shouldScroll;
            if (_refreshScheduled) return;
            _refreshScheduled = true;

            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _refreshScheduled = false;
                bool shouldScrollNow = _refreshShouldScroll;
                _refreshShouldScroll = false;
                try
                {
                    TxtCount.Text = FormatCount();

                    if (shouldScrollNow && IsVisible && _stickToBottom && LogList.Items.Count > 0)
                        LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Erro no console: {ex.Message}");
                }
            }));
        }

        private string FormatCount()
        {
            long total = LogStore.TotalLines;
            if (total == 0) return "0 linhas";
            return $"{LogList.Items.Count:N0} visíveis | {total:N0} na sessão";
        }

        // Scroll "inteligente": detecta quando o usuário sobe para investigar algo.
        private void LogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            var sv = e.OriginalSource as ScrollViewer;
            if (sv == null) return;

            if (e.VerticalChange != 0 || e.ExtentHeightChange != 0)
            {
                // Usuário no rodapé? (tolerância de ~24px evita oscilar no wrap)
                _stickToBottom = sv.VerticalOffset + sv.ViewportHeight >= sv.ExtentHeight - 24.0;
            }
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilters();
        }

        private void CmbLevelFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogList != null) ApplyFilters();
        }

        private void ApplyFilters()
        {
            var view = CollectionViewSource.GetDefaultView(LogList.ItemsSource);
            if (view == null) return;

            string term = TxtSearch.Text.Trim();
            string level = (CmbLevelFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
            view.Filter = item => item is string line
                && (string.IsNullOrEmpty(term) || line.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                && MatchesLevel(line, level);
            view.Refresh();

            TxtTitleStatus.Text = string.IsNullOrEmpty(term) && level == "all"
                ? " | Logs da sessão"
                : $" | Filtro: {(level == "all" ? "todos" : level)}{(string.IsNullOrEmpty(term) ? "" : $" + {term}")}";
            TxtTitleStatus.Foreground = string.IsNullOrEmpty(term) && level == "all"
                ? System.Windows.Media.Brushes.Gray : System.Windows.Media.Brushes.Orange;
            TxtCount.Text = FormatCount();
        }

        private static bool MatchesLevel(string line, string level) => level switch
        {
            "error" => IsErrorLine(line),
            "warning" => IsWarningLine(line),
            "success" => IsSuccessLine(line),
            "action" => line.Contains("[STARTUP]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[BACKGROUND TASK]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[SERVIÇO]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[EXEC]", StringComparison.OrdinalIgnoreCase),
            _ => true
        };

        internal static bool IsErrorLine(string line) =>
            line.Contains("[ERRO]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("❌", StringComparison.Ordinal);

        internal static bool IsWarningLine(string line) =>
            line.Contains("[AVISO]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("⚠️", StringComparison.Ordinal);

        internal static bool IsSuccessLine(string line) =>
            line.Contains("[OK]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("SUCESSO", StringComparison.OrdinalIgnoreCase)
            || line.Contains("CONCLUÍD", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Habilitado", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Desabilitado", StringComparison.OrdinalIgnoreCase);

        private static readonly System.Threading.SemaphoreSlim ClipboardWriteGate = new(1, 1);

        private static Task<bool> TrySetClipboardTextAsync(string text)
        {
            // Clipboard do Windows pode bloquear dentro da chamada COM. Execute em
            // uma thread STA dedicada para nunca congelar o Dispatcher do WPF.
            var completion = new System.Threading.Tasks.TaskCompletionSource<bool>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new System.Threading.Thread(() =>
            {
                bool gateAcquired = false;
                try
                {
                    ClipboardWriteGate.Wait();
                    gateAcquired = true;

                    // Serializa cópias concorrentes e mantém o conteúdo independente
                    // do processo chamador. Dá mais tempo a clipboard managers ocupados.
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        try
                        {
                            Clipboard.SetDataObject(text, true);
                            completion.TrySetResult(true);
                            return;
                        }
                        catch (ExternalException)
                        {
                            if (attempt == 19) break;
                            System.Threading.Thread.Sleep(Math.Min(250 + attempt * 100, 750));
                        }
                    }
                    completion.TrySetResult(false);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    if (gateAcquired) ClipboardWriteGate.Release();
                }
            })
            {
                IsBackground = true,
                Name = "KitLugia-Clipboard-STA"
            };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }
        private static string SaveClipboardFallback(string text)
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KitLugia", "Logs");
            Directory.CreateDirectory(logDir);
            string path = Path.Combine(logDir,
                $"KitLugiaConsole-export-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.txt");
            File.WriteAllText(path, text, Encoding.UTF8);
            return path;
        }

        private async void BtnCopySelection_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                int count = LogList.SelectedItems.Count;
                if (count == 0)
                {
                    ConsoleManager.WriteStatusLine("Nenhuma linha selecionada. Ctrl+clique ou arraste para selecionar.");
                    return;
                }

                var sb = new StringBuilder();
                foreach (var item in LogList.SelectedItems)
                {
                    if (item is string s)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(s);
                    }
                }

                string selectedText = sb.ToString();
                if (await TrySetClipboardTextAsync(selectedText))
                    ConsoleManager.WriteStatusLine($"Copiadas {count} linha(s) selecionada(s).");
                else
                {
                    var fallbackPath = await System.Threading.Tasks.Task.Run(() => SaveClipboardFallback(selectedText));
                    ConsoleManager.WriteStatusLine($"Clipboard ocupado. Seleção salva em: {fallbackPath}");
                }
            }
            catch (Exception ex)
            {
                ConsoleManager.WriteStatusLine($"Falha ao copiar seleção: {ex.Message}");
            }
        }

        // Ctrl+C copia a seleção do log mesmo com o foco no botão/barra; Ctrl+A seleciona
        // tudo; Esc limpa a busca.
        private void GlobalConsole_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

            if (e.Key == Key.C && ctrl)
            {
                if (TxtSearch.IsKeyboardFocusWithin)
                {
                    // Deixa o TextBox de busca copiar o próprio texto (comportamento nativo).
                    return;
                }
                if (LogList.SelectedItems.Count > 0)
                {
                    BtnCopySelection_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
            else if (ctrl && e.Key == Key.A)
            {
                if (TxtSearch.IsKeyboardFocusWithin) return; // deixa o nativo do TextBox
                LogList.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && !string.IsNullOrEmpty(TxtSearch.Text))
            {
                TxtSearch.Clear();
                e.Handled = true;
            }
        }

        private async void BtnCopyAll_Click(object sender, RoutedEventArgs e)
        {
            if (_copyAllInFlight) return;
            _copyAllInFlight = true;
            try
            {
                // Lê o log COMPLETO do arquivo (não da UI) — o limite de 500 não existe mais.
                var fullText = await System.Threading.Tasks.Task.Run(() => LogStore.GetFullText());

                if (string.IsNullOrEmpty(fullText))
                {
                    ConsoleManager.WriteStatusLine("Nenhum log disponível para copiar.");
                    return;
                }

                int lines = CountLines(fullText);
                if (await TrySetClipboardTextAsync(fullText))
                    ConsoleManager.WriteStatusLine($"Copiado log completo ({lines:N0} linhas) para a área de transferência.");
                else
                {
                    var fallbackPath = await System.Threading.Tasks.Task.Run(() => SaveClipboardFallback(fullText));
                    ConsoleManager.WriteStatusLine($"Clipboard permaneceu ocupado após 10 tentativas. Log completo salvo em: {fallbackPath}");
                }
            }
            catch (Exception ex)
            {
                ConsoleManager.WriteStatusLine($"Erro ao copiar log completo: {ex.Message}");
            }
            finally
            {
                _copyAllInFlight = false;
            }
        }

        private static int CountLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int n = 1;
            foreach (char c in text)
                if (c == '\n') n++;
            return n;
        }

        // ---- Menu de contexto (clique com o botão direito no log) ----

        private void MnuCopySelection_Click(object sender, RoutedEventArgs e)
        {
            BtnCopySelection_Click(sender, e);
        }

        private void MnuCopyAll_Click(object sender, RoutedEventArgs e)
        {
            BtnCopyAll_Click(sender, e);
        }

        private void MnuSelectAll_Click(object sender, RoutedEventArgs e)
        {
            LogList.SelectAll();
        }

        private void MnuClear_Click(object sender, RoutedEventArgs e)
        {
            BtnClear_Click(sender, e);
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ConsoleManager.Clear();
                ConsoleManager.WriteLine("Console limpo.");
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Erro ao limpar console: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateStatusDisplay()
        {
            TxtTitleStatus.Text = " | Logs da sessão";
            TxtTitleStatus.Foreground = System.Windows.Media.Brushes.Gray;
            TxtCount.Text = FormatCount();
        }

        // Boa prática: Desinscrever eventos ao destruir o controle para não vazar memória
        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            ConsoleManager.OnLogAdded -= OnLogAdded;
            PreviewKeyDown -= GlobalConsole_PreviewKeyDown;
        }
    }
}
