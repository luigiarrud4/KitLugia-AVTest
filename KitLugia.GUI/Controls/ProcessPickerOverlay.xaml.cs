using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Resolve ambiguidades WPF vs WinForms
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Image = System.Windows.Controls.Image;
using KitLugia.Core;

namespace KitLugia.GUI.Controls
{
    /// <summary>
    /// Overlay estilo Cheat Engine / Extreme Injector para selecionar processos.
    /// Lista todos os processos rodando, agrupa subprocessos, mostra ícones reais,
    /// e permite adicionar por arquivo .exe.
    /// </summary>
    public enum ProcessPickerMode
    {
        Ram,
        Disk
    }

    public partial class ProcessPickerOverlay : UserControl
    {
        // Evento disparado quando o usuário confirma: (processNames, limitValue)
        public event Action<List<string>, long>? ProcessSelected;

        // Evento disparado quando o overlay é fechado sem confirmar
        public event Action? OverlayClosed;

        private readonly ProcessPickerMode _mode;
        private List<ProcessEntry> _allEntries = new();
        private readonly HashSet<ProcessEntry> _selectedEntries = new();

        // Cor de destaque para item selecionado
        private static readonly SolidColorBrush _selectedBg =
            new(Color.FromArgb(40, 255, 215, 0));
        private static readonly SolidColorBrush _hoverBg =
            new(Color.FromArgb(20, 255, 255, 255));
        private static readonly SolidColorBrush _normalBg =
            new(Colors.Transparent);

        public ProcessPickerOverlay(ProcessPickerMode mode = ProcessPickerMode.Ram)
        {
            _mode = mode;
            InitializeComponent();
            ApplyModeUi();
        }

        private void ApplyModeUi()
        {
            if (_mode != ProcessPickerMode.Disk) return;

            PickerPanel.Width = 700;
            DiskHeader.Visibility = Visibility.Visible;

            TxtHeaderTitle.Text = "\U0001F4BD Selecionar Processo para Monitorar";
            TxtHeaderDesc.Inlines.Clear();
            TxtHeaderDesc.Inlines.Add(new System.Windows.Documents.Run("O KitLugia limita o uso de disco "));
            TxtHeaderDesc.Inlines.Add(new System.Windows.Documents.Run("de forma segura")
            {
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA))
            });
                            TxtHeaderDesc.Inlines.Add(new System.Windows.Documents.Run(" ao percentual escolhido (10–90%), preservando o funcionamento do app. A coluna DISCO mostra o uso atual em MB/s; a lista está ordenada do maior consumo acumulado para o menor."));
            TxtLimitLabel.Text = "Limite de Disco:";
            TxtLimitMB.Text = "50";
            TxtLimitUnit.Text = " %";
        }

        // ───────────────────────────────────────────────────────────────

        public async void Open()
        {
            try
            {
                Visibility = Visibility.Visible;
                TxtSearch.Text = "";
                _selectedEntries.Clear();
                UpdateFooterText();
                BtnConfirm.IsEnabled = false;
                await RefreshAsync();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Visibility = Visibility.Collapsed;
            OverlayClosed?.Invoke();
        }

 // "?"📋 Carregar processos "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private async Task RefreshAsync()
        {
            ProcessListPanel.Children.Clear();
            ProcessListPanel.Children.Add(new TextBlock
            {
                Text = "⏳ Carregando processos...",
                Foreground = new SolidColorBrush(Color.FromRgb(136, 136, 136)),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            });

            _allEntries = await Task.Run(() => LoadProcesses(_mode));
            RenderList(_allEntries);
        }

        private static List<ProcessEntry> LoadProcesses(ProcessPickerMode mode)
        {
            var grouped = new Dictionary<string, ProcessEntry>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        if (proc.WorkingSet64 < 512 * 1024) { proc.Dispose(); continue; } // < 512KB
                        string name = proc.ProcessName.ToLowerInvariant();
                        if (name is "idle" or "system" or "registry") { proc.Dispose(); continue; }

                        long ramMB = proc.WorkingSet64 / (1024 * 1024);
                        ulong diskBytes = 0;
                        double readBps = 0, writeBps = 0, iops = 0;
                        if (mode == ProcessPickerMode.Disk)
                        {
                            try
                            {
                                var io = KitLugia.Core.TaskManager.ProcessIoHelper.SampleProcessIo(proc.Id);
                                diskBytes = io.TotalReadBytes + io.TotalWriteBytes;
                                readBps = io.ReadBytesPerSec;
                                writeBps = io.WriteBytesPerSec;
                                iops = io.ReadOpsPerSec + io.WriteOpsPerSec;
                            }
                            catch { }
                        }
                        string? exePath = null;
                        try { exePath = proc.MainModule?.FileName; } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                        if (grouped.TryGetValue(name, out var existing))
                        {
                            existing.TotalRamMB += ramMB;
                            existing.TotalDiskBytes += diskBytes;
                            existing.ReadBps += readBps;
                            existing.WriteBps += writeBps;
                            existing.Iops += iops;
                            existing.InstanceCount++;
                            existing.Pids.Add(proc.Id);
                        }
                        else
                        {
                            grouped[name] = new ProcessEntry
                            {
                                ProcessName = name,
                                ExePath = exePath,
                                TotalRamMB = ramMB,
                                TotalDiskBytes = diskBytes,
                                ReadBps = readBps,
                                WriteBps = writeBps,
                                Iops = iops,
                                InstanceCount = 1,
                                Pid = proc.Id,
                                Pids = new List<int> { proc.Id }
                            };
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    finally { proc.Dispose(); }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            if (mode == ProcessPickerMode.Disk)
            {
                // Segunda amostra (apos ~350 ms) para calcular a taxa atual em MB/s,
                // igual ao Gerenciador de Tarefas do Windows.
                try
                {
                    System.Threading.Thread.Sleep(350);
                    foreach (var e in grouped.Values)
                    {
                        double readBps = 0, writeBps = 0;
                        foreach (int pid in e.Pids)
                        {
                            try
                            {
                                var io = KitLugia.Core.TaskManager.ProcessIoHelper.SampleProcessIo(pid);
                                readBps += io.ReadBytesPerSec;
                                writeBps += io.WriteBytesPerSec;
                            }
                            catch { }
                        }
                        e.ReadBps = readBps;
                        e.WriteBps = writeBps;
                    }
                }
                catch { }
            }

            return mode == ProcessPickerMode.Disk
                ? grouped.Values
                    .OrderByDescending(e => e.TotalDiskBytes)
                    .ThenByDescending(e => e.TotalBps)
                    .ThenByDescending(e => e.TotalRamMB)
                    .ToList()
                : grouped.Values
                    .OrderByDescending(e => e.TotalRamMB)
                    .ToList();
        }

 // "?"🖥️ Renderizar lista "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private void RenderList(List<ProcessEntry> entries)
        {
            ProcessListPanel.Children.Clear();

            if (entries.Count == 0)
            {
                ProcessListPanel.Children.Add(new TextBlock
                {
                    Text = "Nenhum processo encontrado.",
                    Foreground = new SolidColorBrush(Color.FromRgb(85, 85, 85)),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 20, 0, 0)
                });
                return;
            }

            foreach (var entry in entries)
            {
                var row = BuildProcessRow(entry);
                ProcessListPanel.Children.Add(row);
            }
        }

        private Border BuildProcessRow(ProcessEntry entry)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 1, 0, 1),
                Background = _normalBg,
                Cursor = Cursors.Hand,
                Tag = entry
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });

            if (_mode == ProcessPickerMode.Disk)
            {
                grid.ColumnDefinitions.Clear();
                foreach (int w in new[] { 36, 0, 100, 92, 20 })
                    grid.ColumnDefinitions.Add(new ColumnDefinition
                    {
                        Width = w == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w)
                    });
            }

            // Ícone
            var iconBorder = new Border
            {
                Width = 28, Height = 28,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromRgb(42, 42, 42)),
                VerticalAlignment = VerticalAlignment.Center
            };
            var img = new System.Windows.Controls.Image
            {
                Width = 20, Height = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            // Carrega ícone em background para não travar a UI
            if (entry.ExePath != null)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        var icon = System.Drawing.Icon.ExtractAssociatedIcon(entry.ExePath);
                        if (icon != null)
                        {
                            var src = Imaging.CreateBitmapSourceFromHIcon(
                                icon.Handle, Int32Rect.Empty,
                                BitmapSizeOptions.FromEmptyOptions());
                            src.Freeze();
                            icon.Dispose();
                            Dispatcher.Invoke(() => img.Source = src);
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
            }
            iconBorder.Child = img;
            Grid.SetColumn(iconBorder, 0);
            grid.Children.Add(iconBorder);

            // Nome + detalhes
            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };

            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            nameRow.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13
            });

            // Badge de instâncias múltiplas
            if (entry.InstanceCount > 1)
            {
                nameRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(51, 51, 51)),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = $"×{entry.InstanceCount}",
                        Foreground = new SolidColorBrush(Color.FromRgb(136, 136, 136)),
                        FontSize = 10
                    }
                });
            }
            nameStack.Children.Add(nameRow);

            // Caminho ou detalhes
            string detail = entry.ExePath != null
                ? Path.GetDirectoryName(entry.ExePath) ?? entry.ProcessName
                : entry.ProcessName + ".exe";
            nameStack.Children.Add(new TextBlock
            {
                Text = detail,
                Foreground = new SolidColorBrush(Color.FromRgb(85, 85, 85)),
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });

            Grid.SetColumn(nameStack, 1);
            grid.Children.Add(nameStack);

            if (_mode == ProcessPickerMode.Disk)
            {
                bool running = entry.InstanceCount > 0;
                double currentBps = entry.ReadBps + entry.WriteBps;
                Color rateColor = !running || currentBps < 1024
                    ? Color.FromRgb(154, 154, 154)
                    : currentBps >= 10 * 1024 * 1024 ? Color.FromRgb(255, 215, 0)
                    : Color.FromRgb(220, 220, 220);
                AddDiskColumn(grid, 2, running ? FormatRate(currentBps) : "—", rateColor, null);
            }

            // Métrica à direita: RAM ou I/O total de disco
            string metricLabel;
            Color metricColor;
            if (_mode == ProcessPickerMode.Disk)
            {
                metricLabel = FormatBytes(entry.TotalDiskBytes);
                metricColor = entry.TotalDiskBytes switch
                {
                    >= 10UL * 1024 * 1024 * 1024 => Color.FromRgb(255, 85, 85),
                    >= 1UL * 1024 * 1024 * 1024 => Color.FromRgb(255, 165, 0),
                    >= 200UL * 1024 * 1024 => Color.FromRgb(255, 215, 0),
                    _ => Color.FromRgb(136, 136, 136)
                };
            }
            else
            {
                metricLabel = $"{entry.TotalRamMB} MB";
                metricColor = entry.TotalRamMB switch
                {
                    > 2000 => Color.FromRgb(255, 85, 85),
                    > 1000 => Color.FromRgb(255, 165, 0),
                    > 500 => Color.FromRgb(255, 215, 0),
                    _ => Color.FromRgb(136, 136, 136)
                };
            }
            var metricText = new TextBlock
            {
                Text = metricLabel,
                Foreground = new SolidColorBrush(metricColor),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            if (_mode == ProcessPickerMode.Disk)
            {
                metricText.HorizontalAlignment = HorizontalAlignment.Right;
                metricText.Margin = new Thickness(0, 0, 8, 0);
            }
            Grid.SetColumn(metricText, _mode == ProcessPickerMode.Disk ? 3 : 2);
            grid.Children.Add(metricText);

            // Check mark (oculto por padrão)
            var check = new TextBlock
            {
                Text = "✓",
                Foreground = new SolidColorBrush(Color.FromRgb(255, 215, 0)),
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Tag = "check"
            };
            Grid.SetColumn(check, _mode == ProcessPickerMode.Disk ? 4 : 3);
            grid.Children.Add(check);

            row.Child = grid;

            // Hover
            row.MouseEnter += (s, e) =>
            {
                if (row.Tag is ProcessEntry pe && !_selectedEntries.Contains(pe))
                    row.Background = _hoverBg;
            };
            row.MouseLeave += (s, e) =>
            {
                if (row.Tag is ProcessEntry pe && !_selectedEntries.Contains(pe))
                    row.Background = _normalBg;
            };

            // Click: Ctrl segurado = toggle multi-selecao; senao = selecao unica
            row.MouseLeftButtonDown += (s, e) =>
            {
                if (row.Tag is ProcessEntry pe)
                {
                    bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                    SelectEntry(pe, row, toggle: ctrl);
                }
            };

 // Double-click confirma direto
            row.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2 && row.Tag is ProcessEntry pe)
                {
                    bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                    SelectEntry(pe, row, toggle: ctrl);
                    BtnConfirm_Click(this, new RoutedEventArgs());
                }
            };

            entry.RowBorder = row;
            return row;
        }

 // "?"✅ Seleção "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private void SelectEntry(ProcessEntry entry, Border row, bool toggle = false)
        {
            if (toggle)
            {
                // Ctrl+click: alternar seleção
                if (_selectedEntries.Contains(entry))
                {
                    _selectedEntries.Remove(entry);
                    row.Background = _normalBg;
                    row.BorderThickness = new Thickness(0);
                    HideCheck(row);
                }
                else
                {
                    _selectedEntries.Add(entry);
                    row.Background = _selectedBg;
                    row.BorderBrush = new SolidColorBrush(Color.FromArgb(100, 255, 215, 0));
                    row.BorderThickness = new Thickness(1);
                    ShowCheck(row);
                }
            }
            else
            {
                // Clique normal: limpa tudo e seleciona só este
                ClearAllSelections();
                _selectedEntries.Add(entry);
                row.Background = _selectedBg;
                row.BorderBrush = new SolidColorBrush(Color.FromArgb(100, 255, 215, 0));
                row.BorderThickness = new Thickness(1);
                ShowCheck(row);
            }

            UpdateFooterText();

            // Sugere limite inteligente baseado no tipo + uso atual (apenas modo RAM)
            if (_mode == ProcessPickerMode.Ram && _selectedEntries.Count > 0)
            {
                long maxRam = _selectedEntries.Max(e => e.TotalRamMB);
                long suggested = SuggestSmartLimit(_selectedEntries, maxRam);
                TxtLimitMB.Text = suggested.ToString();
                // Mostra aviso se o limite sugerido é menor que o uso atual
                if (suggested < maxRam)
                {
                    TxtSelectedProcess.Text += $"\n\u26A0\uFE0F Aviso: limite ({suggested}MB) < uso atual ({maxRam}MB). " +
                        "O KitLugia usará o commit size como floor para evitar crash.";
                }
            }
        }

        private void ClearAllSelections()
        {
            foreach (var e in _selectedEntries)
            {
                if (e.RowBorder != null)
                {
                    e.RowBorder.Background = _normalBg;
                    e.RowBorder.BorderThickness = new Thickness(0);
                    HideCheck(e.RowBorder);
                }
            }
            _selectedEntries.Clear();
        }

        /// <summary>
        /// Sugere limite inteligente baseado no tipo do processo.
        /// Electron/Chromium precisam de mais folga para não quebrar.
        /// </summary>
        private static long SuggestSmartLimit(HashSet<ProcessEntry> selected, long maxRamMB)
        {
            // Pega o nome do maior consumidor
            string name = selected.OrderByDescending(e => e.TotalRamMB).First().ProcessName.ToLowerInvariant();

            // Electron/Chromium: 2x o uso atual ou mínimo 300MB (apps crasham abaixo disso)
            if (name is "discord" or "slack" or "teams" or "code" or "spotify" or
                "telegram" or "signal" or "whatsapp" or "notion" or "figma" or "obsidian" or
                "electron" || name.Contains("opera") || name.Contains("chrome") ||
                name.Contains("msedge") || name.Contains("brave") || name.Contains("vivialdi") ||
                name.Contains("chromium") || name.Contains("firefox"))
            {
                return maxRamMB > 0 ? Math.Max(300, (long)(maxRamMB * 2.0)) : 500;
            }

            // Heavy apps (games, creative): 1.5x ou mínimo 400MB
            if (name.Contains("steam") || name.Contains("epicgames") || name.Contains("unity") ||
                name.Contains("blender") || name.Contains("photoshop"))
            {
                return maxRamMB > 0 ? Math.Max(400, (long)(maxRamMB * 1.5)) : 600;
            }

            // Apps comuns: 1.5x ou mínimo 200MB
            return maxRamMB > 0 ? Math.Max(200, (long)(maxRamMB * 1.5)) : 400;
        }

        private void UpdateFooterText()
        {
            if (_selectedEntries.Count == 0)
            {
                TxtSelectedProcess.Text = "Nenhum processo selecionado";
                BtnConfirm.Content = "\u2705 Adicionar Limite";
                BtnConfirm.IsEnabled = false;
            }
            else if (_selectedEntries.Count == 1)
            {
                var e = _selectedEntries.First();
                TxtSelectedProcess.Text = _mode == ProcessPickerMode.Disk
                    ? $"Selecionado: {e.DisplayName}  ({FormatBytes(e.TotalDiskBytes)} I/O total)"
                    : $"Selecionado: {e.DisplayName}  ({e.TotalRamMB} MB em uso)";
                BtnConfirm.Content = "\u2705 Adicionar Limite";
                BtnConfirm.IsEnabled = true;
            }
            else
            {
                TxtSelectedProcess.Text = _mode == ProcessPickerMode.Disk
                    ? $"Selecionados: {_selectedEntries.Count} processos  ({FormatBytes(SumDiskBytes(_selectedEntries))} I/O total)"
                    : $"Selecionados: {_selectedEntries.Count} processos  ({_selectedEntries.Sum(e => e.TotalRamMB)} MB em uso)";
                BtnConfirm.Content = $"\u2705 Adicionar {_selectedEntries.Count} Limites";
                BtnConfirm.IsEnabled = true;
            }
        }

        private static ulong SumDiskBytes(IEnumerable<ProcessEntry> entries)
        {
            ulong total = 0;
            foreach (var e in entries) total += e.TotalDiskBytes;
            return total;
        }

        private static void AddDiskColumn(Grid grid, int column, string text, Color color, double? rightMargin)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(color),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            Grid.SetColumn(tb, column);
            grid.Children.Add(tb);
        }

        private static string FormatRate(double bytesPerSec)
        {
            double mb = bytesPerSec / (1024.0 * 1024);
            if (mb >= 1024) return $"{mb / 1024.0:0.00} GB/s";
            return $"{mb:0.0} MB/s";
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes >= 1024UL * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";
            if (bytes >= 1024UL * 1024) return $"{bytes / (1024.0 * 1024):0} MB";
            if (bytes >= 1024UL) return $"{bytes / 1024.0:0} KB";
            return "0 B";
        }

        private static void ShowCheck(Border row)
        {
            foreach (var child in GetAllChildren(row))
                if (child is TextBlock tb && tb.Tag?.ToString() == "check")
                    tb.Visibility = Visibility.Visible;
        }

        private static void HideCheck(Border row)
        {
            foreach (var child in GetAllChildren(row))
                if (child is TextBlock tb && tb.Tag?.ToString() == "check")
                    tb.Visibility = Visibility.Collapsed;
        }

        private static IEnumerable<DependencyObject> GetAllChildren(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var grandchild in GetAllChildren(child))
                    yield return grandchild;
            }
        }

 // "?"🎯 Handlers "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            string q = TxtSearch.Text.Trim();
            if (string.IsNullOrEmpty(q))
            {
                RenderList(_allEntries);
            }
            else
            {
                var filtered = _allEntries
                    .Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase)
                             || p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                RenderList(filtered);
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            _selectedEntries.Clear();
            UpdateFooterText();
            await RefreshAsync();
        }

        /// <summary>
        /// Abre o File Explorer para o usuário selecionar um .exe manualmente.
        /// Não precisa que o processo esteja rodando.
        /// </summary>
        private void BtnBrowseExe_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Selecione o executável do processo",
                Filter = "Executáveis (*.exe)|*.exe",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };

            if (dialog.ShowDialog() != true) return;

            string exePath = dialog.FileName;
            string processName = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();

            // Verifica se já existe na lista
            var existing = _allEntries.FirstOrDefault(
                e => e.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
 // Já existe só seleciona
                if (existing.RowBorder != null)
                    SelectEntry(existing, existing.RowBorder);
            }
            else
            {
                // Cria entrada manual
                var entry = new ProcessEntry
                {
                    ProcessName = processName,
                    ExePath = exePath,
                    TotalRamMB = 0,
                    InstanceCount = 0, // Não está rodando agora
                    Pid = -1
                };
                _allEntries.Insert(0, entry);
                RenderList(_allEntries);

                // Seleciona o recém-adicionado
                if (entry.RowBorder != null)
                    SelectEntry(entry, entry.RowBorder);
            }
        }

        private void BtnConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntries.Count == 0) return;

            if (_mode == ProcessPickerMode.Disk)
            {
                if (!int.TryParse(TxtLimitMB.Text?.Trim(), out int pct) || pct < 10 || pct > 90)
                {
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("❌ Limite inválido", "Digite um percentual de disco entre 10 e 90%.");
                    return;
                }

                var diskNames = _selectedEntries.Select(e => e.ProcessName).ToList();
                ProcessSelected?.Invoke(diskNames, pct);
                Visibility = Visibility.Collapsed;
                return;
            }

            if (!long.TryParse(TxtLimitMB.Text?.Trim(), out long limitMB) || limitMB < 50)
            {
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("❌ Limite inválido", "Digite um valor em MB (mínimo 50).");
                return;
            }

            var names = _selectedEntries.Select(e => e.ProcessName).ToList();
            ProcessSelected?.Invoke(names, limitMB);
            Visibility = Visibility.Collapsed;
        }
    }

 // "?"📊 Modelo de dados "?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?"?

    public class ProcessEntry
    {
        public string ProcessName { get; set; } = "";
        public string? ExePath { get; set; }
        public long TotalRamMB { get; set; }
        public ulong TotalDiskBytes { get; set; }
        public double ReadBps { get; set; }
        public double WriteBps { get; set; }
        public double Iops { get; set; }
        public double DiskPercent { get; set; }
        public double TotalBps => ReadBps + WriteBps;
        public List<int> Pids { get; set; } = new List<int>();
        public int InstanceCount { get; set; }
        public int Pid { get; set; }

        // Referência ao Border na UI para poder atualizar o visual
        public Border? RowBorder { get; set; }

        public string DisplayName
        {
            get
            {
                if (ExePath != null && File.Exists(ExePath))
                {
                    try
                    {
                        var info = FileVersionInfo.GetVersionInfo(ExePath);
                        if (!string.IsNullOrEmpty(info.ProductName) &&
                            !info.ProductName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
                            return info.ProductName;
                        if (!string.IsNullOrEmpty(info.FileDescription))
                            return info.FileDescription;
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
                // Capitaliza
                return ProcessName.Length > 0
                    ? char.ToUpper(ProcessName[0]) + ProcessName.Substring(1)
                    : ProcessName;
            }
        }
    }
}
