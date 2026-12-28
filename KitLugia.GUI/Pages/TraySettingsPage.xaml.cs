using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KitLugia.Core;
using KitLugia.GUI.Services;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Linq;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBox = System.Windows.Controls.TextBox;
using Cursors = System.Windows.Input.Cursors;
using Microsoft.Win32.TaskScheduler;
using Task = System.Threading.Tasks.Task;

namespace KitLugia.GUI.Pages
{
    public partial class TraySettingsPage : Page
    {
        private DispatcherTimer? _refreshTimer;
        private const string AutoStartRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "KitLugia";

        private bool _isCleaningNow;
        private bool _isLoading;
        private bool _loadCompleted;
        private bool _autoStartLoaded;
        private int _processFilter; // 0=todos, 1=só rodando, 2=só parados

        private void RejectIfLoading(CheckBox cb)
        {
            cb.IsChecked = !(cb.IsChecked == true);
            if (Application.Current.MainWindow is MainWindow loadingWindow)
                loadingWindow.ShowError("CONFIGURAÇÕES", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        private void ShowConfigError(string title, string message)
        {
            if (Application.Current.MainWindow is MainWindow errorWindow)
                errorWindow.ShowError(title, message);
        }
        private KitLugia.GUI.Controls.ProcessPickerOverlay? _currentPicker;
        private KitLugia.GUI.Controls.ProcessPickerOverlay? _currentDiskPicker;

        private static readonly System.Windows.Media.FontFamily _emojiFont =
            new System.Windows.Media.FontFamily("Segoe UI Emoji, Segoe UI, Arial");

        public TraySettingsPage()
        {
            _isLoading = true;
            InitializeComponent();
            LoadSettings();
            LoadProcessLimits();
            _isLoading = false;
            _loadCompleted = true;
            _ = LoadAutoStartStateAsync();

            // Timer criado aqui mas só inicia no Loaded (não disputa com o layout
            // da navegação durante a construção da página)
            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _refreshTimer.Tick += OnRefreshTimerTick;

            this.Loaded += TraySettingsPage_Loaded;
            this.Unloaded += TraySettingsPage_Unloaded;
        }

        private async Task LoadAutoStartStateAsync()
        {
            _autoStartLoaded = false;
            try
            {
                bool enabled = await Task.Run(TrayIconService.IsAutoStartEnabled);
                if (IsLoaded) ChkAutoStart.IsChecked = enabled;
                _autoStartLoaded = true;
            }
            catch (Exception ex) { Logger.LogWarning("TraySettingsPage.LoadAutoStartState", ex.Message); }
        }

        private bool _timersStarted;

        private void TraySettingsPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_timersStarted) return; // evita timers duplicados se Loaded disparar de novo
            _timersStarted = true;

            _refreshTimer?.Start();
            RefreshRamDisplay();
        }


        public void Cleanup()
        {
            // Para o timer de refresh
            if (_refreshTimer != null)
            {
                _refreshTimer.Tick -= OnRefreshTimerTick;
                _refreshTimer.Stop();
            }
            _refreshTimer = null;
            this.Loaded -= TraySettingsPage_Loaded;
            this.Unloaded -= TraySettingsPage_Unloaded;
            _timersStarted = false;


            this.DataContext = null;

            if (_currentPicker != null)
            {
                _currentPicker.ProcessSelected -= OnPickerProcessSelected;
                _currentPicker.OverlayClosed -= OnPickerOverlayClosed;
            }
            if (_currentDiskPicker != null)
            {
                _currentDiskPicker.ProcessSelected -= OnDiskPickerProcessSelected;
                _currentDiskPicker.OverlayClosed -= OnDiskPickerOverlayClosed;
            }
        }

        private void TraySettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private void LoadSettings()
        {
            var tray = GetTrayService();
            if (tray == null) return;

            if (!tray.IsInitialized)
            {
                // Will use defaults, values update when service is ready
            }

            ChkAutoClean.IsChecked = tray.AutoCleanEnabled;
            SliderThreshold.Value = tray.AutoCleanThresholdPercent;
            SliderInterval.Value = tray.MonitorIntervalSeconds;
            TxtThreshold.Text = $"{tray.AutoCleanThresholdPercent}%";
            TxtInterval.Text = FormatInterval((int)SliderInterval.Value);

            // Select active mode
            switch (tray.SelectedCleaningMode)
            {
                case MemoryOptimizer.CleaningMode.Leve: ModeLeve.IsChecked = true; break;
                case MemoryOptimizer.CleaningMode.Normal: ModeNormal.IsChecked = true; break;
                case MemoryOptimizer.CleaningMode.Alta: ModeAlta.IsChecked = true; break;
                case MemoryOptimizer.CleaningMode.Bruta: ModeBruta.IsChecked = true; break;
            }

            // Background Features (ícone do tray é sempre visível — sem toggle)
            // X da janela sempre minimiza p/ o tray (CloseToTray forçado true no Core)
            ChkStandbyClean.IsChecked = tray.StandbyCleanEnabled;
            ChkTurboBoot.IsChecked = tray.TurboBootEnabled;
            ChkTurboShutdown.IsChecked = tray.TurboShutdownEnabled;

            // ISLC: valores CALCULADOS pela RAM (o usuário não digita nada).
            // Os limites ISLC agora são sempre derivados da RAM física instalada.
            PnlIslcSettings.Visibility = tray.StandbyCleanEnabled ? Visibility.Visible : Visibility.Collapsed;
            ChkIslcAuto.IsChecked = tray.IslcAutoTune;
            RefreshIslcFields(tray);
            ChkIslcRespectForeground.IsChecked = tray.IslcRespectForeground;

            // Auto-Start: lido em background por LoadAutoStartStateAsync (sem I/O de registro na UI).
        }

        private void OnRefreshTimerTick(object? s, EventArgs e)
        {
            RefreshRamDisplay();
            RefreshProcessLimitsStatus();
            UpdateIslcStatus();
            if (PanelDiskSection != null && PanelDiskSection.Visibility == Visibility.Visible)
                RefreshDiskProcessList();
        }

        // ── Card "DISCO POR PROCESSO" (recolhível, minimizado por padrão) ──
        private bool _diskRefreshBusy;

        private sealed class DiskProcessSnapshot
        {
            public string Name { get; init; } = "";
            public int LimitPercent { get; init; } = 50;
            public bool Enabled { get; init; } = true;
            public int PrimaryPid { get; init; }
            public int[] Pids { get; init; } = Array.Empty<int>();
            public double ReadBps { get; init; }
            public double WriteBps { get; init; }
            public double Iops { get; init; }
            public double TotalBps => ReadBps + WriteBps;
            public bool IsRunning => Pids.Length > 0;
            public bool IsThrottled { get; init; }
        }

        private sealed class DiskRowRefs
        {
            public required string ProcessName { get; init; }
            public required TextBlock NameTb { get; init; }
            public required TextBlock PctTb { get; init; }
            public required TextBlock ReadTb { get; init; }
            public required TextBlock WriteTb { get; init; }
            public required TextBlock IopsTb { get; init; }
            public required TextBox LimitBox { get; init; }
            public required Button LimitBtn { get; init; }
            public required Button GearBtn { get; init; }
            public required CheckBox Toggle { get; init; }
        }

        private void TglDiskSection_Click(object sender, RoutedEventArgs e)
        {
            bool expand = PanelDiskSection.Visibility != Visibility.Visible;
            PanelDiskSection.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            if (DiskChevron != null) DiskChevron.Text = expand ? "\u25BC" : "\u25B6";
            if (expand)
            {
                LoadDiskProcessLimits();
                RefreshDiskProcessList();
            }
        }

        private void LoadDiskProcessLimits()
        {
            var cfgs = KitLugia.Core.TaskManager.DiskLimitStore.GetAll()
                .OrderBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            DiskProcessPanel.Children.Clear();
            bool hasAny = cfgs.Count > 0;
            DiskHeaderGrid.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
            TxtNoDiskProcesses.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;

            foreach (var cfg in cfgs)
            {
                DiskProcessPanel.Children.Add(BuildDiskRow(new DiskProcessSnapshot
                {
                    Name = cfg.ProcessName,
                    LimitPercent = cfg.LimitPercent,
                    Enabled = cfg.Enabled
                }));
            }
        }

        private async void RefreshDiskProcessList()
        {
            if (_diskRefreshBusy) return;
            _diskRefreshBusy = true;
            try
            {
                var data = await Task.Run(() =>
                {
                    var disk = KitLugia.Core.TaskManager.DiskMetrics.Read();
                    var cfgs = KitLugia.Core.TaskManager.DiskLimitStore.GetAll()
                        .OrderBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var rows = new List<DiskProcessSnapshot>(cfgs.Count);

                    foreach (var cfg in cfgs)
                    {
                        double readBps = 0, writeBps = 0, iops = 0;
                        var pids = new List<int>();
                        bool throttled = false;

                        try
                        {
                            foreach (var proc in System.Diagnostics.Process.GetProcessesByName(cfg.ProcessName))
                            {
                                try
                                {
                                    if (proc.Id <= 4) continue;
                                    pids.Add(proc.Id);
                                    if (KitLugia.Core.TaskManager.DiskIoGuard.IsManualThrottled(proc.Id))
                                        throttled = true;
                                    var io = KitLugia.Core.TaskManager.ProcessIoHelper.SampleProcessIo(proc.Id);
                                    readBps += io.ReadBytesPerSec;
                                    writeBps += io.WriteBytesPerSec;
                                    iops += io.ReadOpsPerSec + io.WriteOpsPerSec;
                                }
                                catch { }
                                finally { try { proc.Dispose(); } catch { } }
                            }
                        }
                        catch { }

                        rows.Add(new DiskProcessSnapshot
                        {
                            Name = cfg.ProcessName,
                            LimitPercent = cfg.LimitPercent,
                            Enabled = cfg.Enabled,
                            PrimaryPid = pids.Count > 0 ? pids[0] : -1,
                            Pids = pids.ToArray(),
                            ReadBps = readBps,
                            WriteBps = writeBps,
                            Iops = iops,
                            IsThrottled = throttled
                        });
                    }

                    return (disk, Rows: rows);
                });

                if (!IsLoaded || PanelDiskSection.Visibility != Visibility.Visible) return;
                UpdateDiskUi(data.disk, data.Rows);
            }
            catch (Exception ex) { Logger.LogWarning("DiskPorProcesso", ex.Message); }
            finally { _diskRefreshBusy = false; }
        }

        private void UpdateDiskUi(KitLugia.Core.TaskManager.DiskMetrics.DiskSample disk,
            List<DiskProcessSnapshot> rows)
        {
            TxtDiskSummary.Text =
                $"Disco: {disk.BusyPercent:0}% de uso  ·  Latência média: {disk.LatencyMs:0.0} ms  ·  Total no disco: {FormatDiskRate(disk.BytesPerSec)}";

            bool hasAny = rows.Count > 0;
            DiskHeaderGrid.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
            TxtNoDiskProcesses.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;

            bool sameLayout = DiskProcessPanel.Children.Count == rows.Count;
            if (sameLayout)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (DiskProcessPanel.Children[i] is not Grid g || g.Tag is not DiskRowRefs refs ||
                        !refs.ProcessName.Equals(rows[i].Name, StringComparison.OrdinalIgnoreCase))
                    {
                        sameLayout = false;
                        break;
                    }
                }
            }

            if (!sameLayout)
            {
                DiskProcessPanel.Children.Clear();
                foreach (var r in rows)
                {
                    var g = BuildDiskRow(r);
                    if (g.Tag is DiskRowRefs refs)
                        ApplyDiskRowValues(refs, r, disk);
                    DiskProcessPanel.Children.Add(g);
                }
                return;
            }

            for (int i = 0; i < rows.Count; i++)
            {
                if (DiskProcessPanel.Children[i] is Grid g && g.Tag is DiskRowRefs refs)
                    ApplyDiskRowValues(refs, rows[i], disk);
            }
        }

        private static string FormatDiskProcessDisplayName(string name, DiskProcessSnapshot r)
        {
            string display = string.IsNullOrEmpty(name)
                ? "?"
                : char.ToUpper(name[0]) + name.Substring(1);
            if (!r.IsRunning) return $"{display} (parado)";
            return r.Pids.Length > 1 ? $"{display} (×{r.Pids.Length})" : $"{display} ({r.PrimaryPid})";
        }

        private Grid BuildDiskRow(DiskProcessSnapshot r)
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(164) });

            var nameTb = new TextBlock
            {
                Text = FormatDiskProcessDisplayName(r.Name, r),
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(r.IsRunning
                    ? System.Windows.Media.Color.FromRgb(0xCC, 0xCC, 0xCC)
                    : System.Windows.Media.Color.FromRgb(0x77, 0x77, 0x77)),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(nameTb, 0);
            grid.Children.Add(nameTb);

            var pctTb = new TextBlock
            {
                Text = "—",
                FontSize = 11,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0x9A, 0x9A))
            };
            Grid.SetColumn(pctTb, 1);
            grid.Children.Add(pctTb);

            var readTb = AddDiskCell(grid, 2, "—");
            var writeTb = AddDiskCell(grid, 3, "—");
            var iopsTb = AddDiskCell(grid, 4, "—");

            var limitBox = new TextBox
            {
                Text = r.LimitPercent.ToString(),
                Width = 44,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 37, 37)),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 215, 0)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(68, 68, 68)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 2, 4, 2),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                TextAlignment = System.Windows.TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = r.Name,
                ToolTip = "Limite de disco deste processo (%)"
            };
            limitBox.LostFocus += DiskLimitBox_LostFocus;

            var pctLabel = new TextBlock
            {
                Text = "%",
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(102, 102, 102)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            var limitPanel = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            limitPanel.Children.Add(limitBox);
            limitPanel.Children.Add(pctLabel);
            Grid.SetColumn(limitPanel, 5);
            grid.Children.Add(limitPanel);

            var actions = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 🎯 / ✔ — aplicar/liberar agora
            var limitBtn = MakeDiskRowButton(
                r.IsThrottled ? "\u2714" : "\uD83C\uDFAF",
                r.IsRunning
                    ? (r.IsThrottled
                        ? "Liberar o limite de disco deste processo"
                        : "Limitar agora este processo ao teto configurado")
                    : "Processo não está rodando",
                r.PrimaryPid, r.Name, DiskRow_Limit_Click,
                r.IsThrottled ? System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)
                              : System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
            limitBtn.IsEnabled = r.IsRunning;
            limitBtn.Opacity = r.IsRunning ? 1.0 : 0.35;
            actions.Children.Add(limitBtn);

            // ⚙️ — menu de configuracoes do processo
            var gearBtn = MakeDiskRowButton(
                "\u2699\uFE0F", "Configurações do processo", r.PrimaryPid, r.Name, DiskRow_Gear_Click,
                System.Windows.Media.Color.FromRgb(0x99, 0x99, 0x99));
            actions.Children.Add(gearBtn);

            // Toggle — ativa/desativa o limite salvo deste processo
            var toggle = new CheckBox
            {
                IsChecked = r.Enabled,
                Style = (Style)FindResource("TrayToggle"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
                Tag = r.Name,
                ToolTip = r.Enabled
                    ? "Limite de disco salvo para este processo está ATIVO"
                    : "Ativar limite de disco salvo para este processo"
            };
            toggle.Click += DiskRow_Toggle_Click;
            actions.Children.Add(toggle);

            // ✕ — remover a configuração salva deste processo
            actions.Children.Add(MakeDiskRowButton(
                "\u2715", "Remover a configuração de disco deste processo", r.PrimaryPid, r.Name,
                DiskRow_Remove_Click, System.Windows.Media.Color.FromRgb(0xD3, 0x2F, 0x2F)));

            Grid.SetColumn(actions, 6);
            grid.Children.Add(actions);

            grid.Tag = new DiskRowRefs
            {
                ProcessName = r.Name,
                NameTb = nameTb,
                PctTb = pctTb,
                ReadTb = readTb,
                WriteTb = writeTb,
                IopsTb = iopsTb,
                LimitBox = limitBox,
                LimitBtn = limitBtn,
                GearBtn = gearBtn,
                Toggle = toggle
            };
            return grid;
        }

        private static void ApplyDiskRowValues(DiskRowRefs refs, DiskProcessSnapshot r,
            KitLugia.Core.TaskManager.DiskMetrics.DiskSample disk)
        {
            refs.NameTb.Text = FormatDiskProcessDisplayName(r.Name, r);
            refs.NameTb.Foreground = new System.Windows.Media.SolidColorBrush(r.IsRunning
                ? System.Windows.Media.Color.FromRgb(0xCC, 0xCC, 0xCC)
                : System.Windows.Media.Color.FromRgb(0x77, 0x77, 0x77));

            if (r.IsRunning)
            {
                double share = disk.BytesPerSec > 0 ? Math.Min(1.0, r.TotalBps / disk.BytesPerSec) : 0;
                double pct = Math.Min(100, disk.BusyPercent * share);
                refs.PctTb.Text = $"{pct:0.0}%";
                refs.PctTb.Foreground = new System.Windows.Media.SolidColorBrush(pct >= 50
                    ? System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00)
                    : System.Windows.Media.Color.FromRgb(0x9A, 0x9A, 0x9A));
                refs.ReadTb.Text = FormatDiskRate(r.ReadBps);
                refs.WriteTb.Text = FormatDiskRate(r.WriteBps);
                refs.IopsTb.Text = $"{r.Iops:0}";
            }
            else
            {
                refs.PctTb.Text = "—";
                refs.PctTb.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55));
                refs.ReadTb.Text = "—";
                refs.WriteTb.Text = "—";
                refs.IopsTb.Text = "—";
            }

            if (!refs.LimitBox.IsKeyboardFocusWithin)
                refs.LimitBox.Text = r.LimitPercent.ToString();

            refs.LimitBtn.Tag = r.PrimaryPid;
            refs.LimitBtn.IsEnabled = r.IsRunning;
            refs.LimitBtn.Opacity = r.IsRunning ? 1.0 : 0.35;
            refs.LimitBtn.Content = r.IsThrottled ? "\u2714" : "\uD83C\uDFAF";
            refs.LimitBtn.Foreground = new System.Windows.Media.SolidColorBrush(r.IsThrottled
                ? System.Windows.Media.Color.FromRgb(0x4C, 0xAF, 0x50)
                : System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
            refs.LimitBtn.ToolTip = r.IsRunning
                ? (r.IsThrottled
                    ? "Liberar o limite de disco deste processo"
                    : "Limitar agora este processo ao teto configurado")
                : "Processo não está rodando";

            refs.GearBtn.Tag = r.PrimaryPid;
            refs.Toggle.IsChecked = r.Enabled;
            refs.Toggle.ToolTip = r.Enabled
                ? "Limite de disco salvo para este processo está ATIVO"
                : "Ativar limite de disco salvo para este processo";
        }

        private static TextBlock AddDiskCell(Grid grid, int column, string text)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 11,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0x9A, 0x9A))
            };
            Grid.SetColumn(tb, column);
            grid.Children.Add(tb);
            return tb;
        }

        private static Button MakeDiskRowButton(string glyph, string tip, int pid, string name,
            RoutedEventHandler handler, System.Windows.Media.Color color)
        {
            var b = new Button
            {
                Content = glyph,
                Width = 26,
                Height = 26,
                Margin = new Thickness(2, 0, 0, 0),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new System.Windows.Media.SolidColorBrush(color),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = tip,
                Tag = pid,
                CommandParameter = name
            };
            try
            {
                if (Application.Current?.TryFindResource("IconButtonTemplate") is ControlTemplate tpl)
                    b.Template = tpl;
            }
            catch { }
            b.Click += handler;
            return b;
        }

        private void BtnOpenDiskProcessPicker_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer == null) return;

            var existing = overlayContainer.Children.OfType<KitLugia.GUI.Controls.ProcessPickerOverlay>().FirstOrDefault();
            if (existing != null)
                overlayContainer.Children.Remove(existing);

            var picker = new KitLugia.GUI.Controls.ProcessPickerOverlay(KitLugia.GUI.Controls.ProcessPickerMode.Disk);
            picker.ProcessSelected += OnDiskPickerProcessSelected;
            picker.OverlayClosed += OnDiskPickerOverlayClosed;
            _currentDiskPicker = picker;

            overlayContainer.Children.Add(picker);
            overlayContainer.Visibility = Visibility.Visible;
            picker.Open();
        }

        private void OnDiskPickerProcessSelected(List<string> names, long limitPercent)
        {
            if (_currentDiskPicker == null) return;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw != null && mw.FindName("OverlayContainer") is System.Windows.Controls.Grid overlayContainer)
            {
                overlayContainer.Children.Remove(_currentDiskPicker);
                overlayContainer.Visibility = Visibility.Collapsed;
            }
            _currentDiskPicker = null;

            int pct = (int)Math.Clamp(limitPercent, 10, 90);
            foreach (var raw in names)
            {
                string name = raw.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(name)) continue;
                KitLugia.Core.TaskManager.DiskLimitStore.Save(new KitLugia.Core.TaskManager.DiskProcessLimitConfig
                {
                    ProcessName = name,
                    LimitPercent = pct,
                    Enabled = true
                });
            }
            GetTrayService()?.ReloadDiskProcessLimits();
            LoadDiskProcessLimits();
            RefreshDiskProcessList();
            ShowDiskCardMessage(names.Count == 1
                ? $"{names[0]} adicionado com limite de {pct}% de disco."
                : $"{names.Count} processos adicionados com limite de {pct}% de disco.");
        }

        private void OnDiskPickerOverlayClosed()
        {
            if (_currentDiskPicker == null) return;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw != null && mw.FindName("OverlayContainer") is System.Windows.Controls.Grid overlayContainer)
            {
                overlayContainer.Children.Remove(_currentDiskPicker);
                overlayContainer.Visibility = Visibility.Collapsed;
            }
            _currentDiskPicker = null;
        }

        private void BtnDiskAddByFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Selecione o executável do processo",
                Filter = "Executáveis (*.exe)|*.exe",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };

            if (dialog.ShowDialog() != true) return;

            string processName = System.IO.Path.GetFileNameWithoutExtension(dialog.FileName)
                .ToLowerInvariant();
            int pct = GetTrayService()?.DiskGuardMaxPercent ?? 50;

            KitLugia.Core.TaskManager.DiskLimitStore.Save(new KitLugia.Core.TaskManager.DiskProcessLimitConfig
            {
                ProcessName = processName,
                LimitPercent = Math.Clamp(pct, 10, 90),
                Enabled = true
            });
            GetTrayService()?.ReloadDiskProcessLimits();
            LoadDiskProcessLimits();
            RefreshDiskProcessList();
            ShowDiskCardMessage($"{processName} → {Math.Clamp(pct, 10, 90)}% de disco (ajuste conforme necessário).");
        }

        private void DiskRow_Limit_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string name = btn.CommandParameter as string ?? "processo";
            try
            {
                var runningPids = new List<int>();
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    try { if (p.Id > 4) runningPids.Add(p.Id); }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                if (runningPids.Count == 0)
                {
                    ShowDiskCardMessage($"{name} não está rodando no momento.");
                    return;
                }

                bool anyLimited = runningPids.Any(KitLugia.Core.TaskManager.DiskIoGuard.IsManualThrottled);
                if (anyLimited)
                {
                    KitLugia.Core.TaskManager.DiskIoGuard.ReleaseByName(name);
                    ShowDiskCardMessage($"{name} liberado do limite de disco.");
                }
                else
                {
                    int pct = KitLugia.Core.TaskManager.DiskLimitStore.Get(name)?.LimitPercent
                        ?? (GetTrayService()?.DiskGuardMaxPercent ?? 50);
                    int applied = 0;
                    foreach (var pid in runningPids)
                    {
                        if (KitLugia.Core.TaskManager.DiskIoGuard.ThrottleManually(pid, name, pct))
                            applied++;
                    }
                    if (applied > 0)
                        ShowDiskCardMessage($"{name} ({applied} {(applied == 1 ? "instância" : "instâncias")}) limitado a {pct}% de disco.");
                }
            }
            catch (Exception ex) { Logger.LogWarning("DiskPorProcesso", ex.Message); }
            RefreshDiskProcessList();
        }

        private void DiskRow_Kill_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not int pid) return;
            string name = btn.CommandParameter as string ?? "processo";
            if (System.Windows.MessageBox.Show($"Encerrar {name} (PID {pid})?\n\nDados não salvos desse processo serão perdidos.",
                    "Encerrar processo", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
                return;
            try
            {
                var p = System.Diagnostics.Process.GetProcessById(pid);
                p.Kill();
                Logger.Log($"⛔ Disco por processo: {name} ({pid}) encerrado pelo usuário.");
                ShowDiskCardMessage($"{name} ({pid}) encerrado.");
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Não foi possível encerrar {name} ({pid}):\n{ex.Message}",
                    "Encerrar processo", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            RefreshDiskProcessList();
        }

        private void DiskRow_Open_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not int pid) return;
            try
            {
                var p = System.Diagnostics.Process.GetProcessById(pid);
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                if (string.IsNullOrEmpty(path))
                {
                    System.Windows.MessageBox.Show("Não foi possível obter o arquivo deste processo (pode ser elevado ou do sistema).",
                        "Abrir local", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                    return;
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Não foi possível abrir o local: {ex.Message}", "Abrir local", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
        }

        private void DiskLimitBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox box || box.Tag is not string name) return;
            var tray = GetTrayService();
            int fallback = tray?.DiskGuardMaxPercent ?? 50;
            if (!int.TryParse(box.Text?.Trim(), out int pct) || pct < 10 || pct > 90)
            {
                box.Text = (KitLugia.Core.TaskManager.DiskLimitStore.Get(name)?.LimitPercent ?? fallback).ToString();
                return;
            }
            var existing = KitLugia.Core.TaskManager.DiskLimitStore.Get(name);
            KitLugia.Core.TaskManager.DiskLimitStore.Save(new KitLugia.Core.TaskManager.DiskProcessLimitConfig
            {
                ProcessName = name,
                LimitPercent = pct,
                Enabled = existing?.Enabled ?? true
            });
            box.Text = pct.ToString();
            tray?.ReloadDiskProcessLimits();
        }

        private void DiskRow_Toggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox chk || chk.Tag is not string name) return;
            bool on = chk.IsChecked == true;
            var tray = GetTrayService();
            _ = ApplyVerifiedToggleAsync(chk, on, $"limite de disco de {name}",
                () =>
                {
                    var existing = KitLugia.Core.TaskManager.DiskLimitStore.Get(name);
                    int pct = existing?.LimitPercent ?? (tray?.DiskGuardMaxPercent ?? 50);
                    KitLugia.Core.TaskManager.DiskLimitStore.Save(new KitLugia.Core.TaskManager.DiskProcessLimitConfig
                    {
                        ProcessName = name,
                        LimitPercent = pct,
                        Enabled = on
                    });
                    if (!on)
                        KitLugia.Core.TaskManager.DiskIoGuard.ReleaseByName(name);
                    tray?.ReloadDiskProcessLimits();
                    return KitLugia.Core.TaskManager.DiskLimitStore.Get(name)?.Enabled;
                },
                () => KitLugia.Core.TaskManager.DiskLimitStore.Get(name)?.Enabled,
                RefreshDiskProcessList);
        }

        private void DiskRow_Remove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.CommandParameter is not string name) return;
            KitLugia.Core.TaskManager.DiskLimitStore.Remove(name);
            KitLugia.Core.TaskManager.DiskIoGuard.ReleaseByName(name);
            GetTrayService()?.ReloadDiskProcessLimits();
            RefreshDiskProcessList();
        }

        private void DiskRow_Gear_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not int pid) return;
            string name = btn.CommandParameter as string ?? "processo";
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;
            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer == null) return;

            var cfg = KitLugia.Core.TaskManager.DiskLimitStore.Get(name);
            var overlay = new Controls.DiskProcessConfigOverlay(name, pid, cfg);
            overlay.ConfigSaved += saved =>
            {
                KitLugia.Core.TaskManager.DiskLimitStore.Save(saved);
                if (!saved.Enabled)
                    KitLugia.Core.TaskManager.DiskIoGuard.ReleaseByName(saved.ProcessName);
                GetTrayService()?.ReloadDiskProcessLimits();
                RefreshDiskProcessList();
                mw.ShowSuccess("Configuração salva", $"Limite de disco de '{saved.ProcessName}' atualizado.");
            };
            overlayContainer.Children.Add(overlay);
            overlayContainer.Visibility = Visibility.Visible;
            overlay.Open();
        }

        private void ShowDiskCardMessage(string message)
        {
            try
            {
                if (Application.Current?.MainWindow is MainWindow mw)
                    mw.ShowInfo("DISCO POR PROCESSO", message);
                else if (TxtDiskSummary != null)
                    TxtDiskSummary.Text = message;
            }
            catch { }
        }

        private static string FormatDiskRate(double bytesPerSec)
        {
            if (bytesPerSec >= 1024.0 * 1024 * 1024) return $"{bytesPerSec / (1024.0 * 1024 * 1024):0.00} GB/s";
            if (bytesPerSec >= 1024.0 * 1024) return $"{bytesPerSec / (1024.0 * 1024):0.0} MB/s";
            if (bytesPerSec >= 1024.0) return $"{bytesPerSec / 1024.0:0} KB/s";
            return $"{bytesPerSec:0} B/s";
        }

        /// <summary>
        /// Atualiza apenas os valores de RAM atual na lista de limites — sem recriar os rows.
        /// Chamado a cada 2s pelo timer para manter os números atualizados.
        /// </summary>
        private void RefreshProcessLimitsStatus()
        {
            var tray = GetTrayService();
            if (tray == null) return;

            var limits = tray.GetProcessRamLimits().ToList();
            if (limits.Count == 0) return;

            foreach (Border row in ProcessLimitsPanel.Children.OfType<Border>())
            {
                if (row.Child is not Grid grid) continue;
                if (grid.Children.Count == 0) continue;
                if (grid.Children[0] is not StackPanel nameStack) continue;
                if (nameStack.Children.Count < 2) continue;
                if (nameStack.Children[0] is not TextBlock nameTb) continue;

                // O DisplayName pode ser capitalizado — converte para lowercase para buscar
                string processName = nameTb.Text.ToLowerInvariant();
                var limit = limits.FirstOrDefault(l =>
                    l.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
                if (limit == null) continue;

                if (nameStack.Children[1] is not TextBlock statusTb) continue;
                statusTb.FontFamily = _emojiFont;

                // Mesmo texto da construção (antes o refresh mostrava SÓ "Atual: X MB" e a
                // linha "piscava" perdendo Pico/Commit a cada 2 s).
                statusTb.Text = BuildStatusText(limit);

                // excedido = vermelho, OK = cinza, foreground = dourado
                bool exceeded = limit.LastKnownMB > limit.LimitMB;
                statusTb.Foreground = exceeded
                    ? new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(255, 85, 85))  // excedido: vermelho
                    : limit.IsForeground
                        ? new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(255, 215, 0))  // em foco: dourado
                        : new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(102, 102, 102));  // OK: cinza

                // Linha 3: badges do motor + estado do governador (mesmo texto da
                // construção — antes o refresh APAGAVA a linha e os badges do gear sumiam).
                if (nameStack.Children.Count >= 3 && nameStack.Children[2] is TextBlock govTb)
                {
                    govTb.Text = BuildGovText(limit);
                }
            }
        }

        private void RefreshRamDisplay()
        {
            try
            {
                var mem = GetMemoryStats();
                var tray = GetTrayService();
                int warningLevel = tray?.MemoryWarningLevel ?? 70;
                int dangerLevel = tray?.MemoryDangerLevel ?? 90;
                TxtPercentMain.Text = $"{mem.Percent}%";
                TxtTotalRam.Text = $"{mem.TotalGB:F1} GB";
                TxtUsedRam.Text = $"{mem.UsedGB:F1} GB";
                TxtFreeRam.Text = $"{mem.FreeGB:F1} GB";

                // Color coding
                if (mem.Percent >= dangerLevel) TxtPercentMain.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 53, 69));
                else if (mem.Percent >= warningLevel) TxtPercentMain.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 193, 7));
                else TxtPercentMain.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 167, 69));

                // Label
                if (mem.Percent >= dangerLevel) TxtStatusText.Text = "ESTADO: CRÍTICO";
                else if (mem.Percent >= warningLevel) TxtStatusText.Text = "ESTADO: ALTO";
                else TxtStatusText.Text = "ESTADO: NORMAL";

                TxtStatusText.Foreground = TxtPercentMain.Foreground;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        // --- EVENT HANDLERS ---

        private async void BtnCleanNow_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaningNow) return;
            _isCleaningNow = true;
            string? taskId = null;
            try
            {
                var tray = GetTrayService();
                if (tray == null) return;

                taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Limpando RAM ({tray.SelectedCleaningMode})", "TraySettings");

                if (Application.Current.MainWindow is MainWindow mw)
                {
                    var outcome = await mw.ExecuteWithLoadingAsync($"Limpando RAM (Modo: {tray.SelectedCleaningMode})...", () =>
                    {
                        var memBefore = GetMemoryStats();
                        var result = MemoryOptimizer.Optimize(tray.SelectedCleaningMode);
                        var memAfter = GetMemoryStats();
                        double freedGB = memAfter.FreeGB - memBefore.FreeGB;
                        return (result.Success, result.Message, FreedGB: freedGB);
                    });

                    TxtFreedLast.Text = $"Última limpeza: {DateTime.Now:HH:mm} ({(outcome.FreedGB > 0 ? outcome.FreedGB : 0):F2} GB)";
                    RefreshRamDisplay();
                    if (outcome.Success)
                        mw.ShowSuccess("Otimizado", outcome.Message);
                    else
                        mw.ShowError("Limpeza parcial/falhou", outcome.Message);
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, outcome.Success, outcome.Message);
                    taskId = null;
                }
                else
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, "Janela principal indisponível.");
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.LogError("TraySettingsPage.BtnCleanNow_Click", ex.ToString());
                if (taskId != null)
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaningNow = false;
            }
        }

        private void Mode_Click(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null || !(sender is System.Windows.Controls.RadioButton rb)) return;

            // Usa o Name do RadioButton para determinar o modo
            string modeStr = "Normal";
            if (rb.Name == "ModeLeve") modeStr = "Leve";
            else if (rb.Name == "ModeNormal") modeStr = "Normal";
            else if (rb.Name == "ModeAlta") modeStr = "Alta";
            else if (rb.Name == "ModeBruta") modeStr = "Bruta";

            Enum.TryParse(modeStr, out MemoryOptimizer.CleaningMode mode);
            tray.SelectedCleaningMode = mode;
            tray.SaveSettings();
        }

        // Executa a escrita em background, rele o estado real e so sincroniza o
        // controle depois; a releitura de erro e protegida para nao derrubar o Dispatcher.
        private async Task ApplyVerifiedToggleAsync(
            CheckBox checkBox,
            bool requested,
            string nome,
            Func<bool?> applyAndVerify,
            Func<bool?> verify,
            System.Action? onSuccess = null)
        {
            if (!_loadCompleted || _isLoading)
            {
                RejectIfLoading(checkBox);
                return;
            }
            checkBox.IsEnabled = false;
            try
            {
                bool? actual = await Task.Run(applyAndVerify);
                if (!actual.HasValue) return;
                checkBox.IsChecked = actual.Value;
                if (actual.Value != requested)
                {
                    ShowConfigError("CONFIGURAÇÕES", $"O Windows não confirmou a alteração de {nome}. O controle foi sincronizado com o estado real.");
                    return;
                }
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.LogError("TraySettingsPage.Toggle", $"{nome}: {ex.Message}");
                bool? actual = null;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx) { Logger.LogWarning("TraySettingsPage.Toggle", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                if (actual.HasValue) checkBox.IsChecked = actual.Value;
                ShowConfigError("CONFIGURAÇÕES", $"Não foi possível alterar {nome}: {ex.Message}");
            }
            finally { checkBox.IsEnabled = true; }
        }

        private void ChkAutoClean_Click(object sender, RoutedEventArgs e)
        {
            bool requested = ChkAutoClean.IsChecked == true;
            var tray = GetTrayService();
            _ = ApplyVerifiedToggleAsync(ChkAutoClean, requested, "limpeza automática",
                () =>
                {
                    if (tray == null) return (bool?)null;
                    tray.AutoCleanEnabled = requested;
                    tray.SaveSettings();
                    return tray.AutoCleanEnabled;
                },
                () => tray?.AutoCleanEnabled);
        }

        private void ChkBackgroundFeature_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is CheckBox cb)) return;
            var tray = GetTrayService();
            bool requested = cb.IsChecked == true;
            string nome = cb == ChkStandbyClean ? "Standby Clean"
                : cb == ChkTurboBoot ? "Turbo Boot" : "Turbo Shutdown";

            _ = ApplyVerifiedToggleAsync(cb, requested, nome,
                () =>
                {
                    if (tray == null) return (bool?)null;
                    if (cb == ChkStandbyClean)
                    {
                        tray.StandbyCleanEnabled = requested;
                        tray.SaveSettings();
                        return tray.StandbyCleanEnabled;
                    }
                    if (cb == ChkTurboBoot)
                    {
                        tray.TurboBootEnabled = requested;
                        tray.SaveSettings();
                        return tray.TurboBootEnabled;
                    }
                    // TurboShutdownEnabled alterna o estado: so chama se diferente do solicitado.
                    if (SystemTweaks.IsFastShutdownEnabled() != requested)
                        SystemTweaks.ToggleFastShutdown();
                    tray.SaveSettings();
                    return SystemTweaks.IsFastShutdownEnabled();
                },
                () =>
                {
                    if (tray == null) return (bool?)null;
                    if (cb == ChkStandbyClean) return tray.StandbyCleanEnabled;
                    if (cb == ChkTurboBoot) return tray.TurboBootEnabled;
                    return SystemTweaks.IsFastShutdownEnabled();
                },
                () =>
                {
                    if (cb == ChkStandbyClean)
                        PnlIslcSettings.Visibility = tray?.StandbyCleanEnabled == true ? Visibility.Visible : Visibility.Collapsed;
                });
        }

        /// <summary>
        /// Badge honesto: mostra os DOIS criterios e por que o purge não rodou.
        /// Antes só comparava standby contra o threshold, o que (julgando por
        /// G9/G12) parecia um medidor saudável de um recurso inerte.
        /// </summary>
        private bool _islcStatusBusy;

        private async void UpdateIslcStatus()
        {
            if (_islcStatusBusy) return;
            _islcStatusBusy = true;
            try
            {
                var tray = GetTrayService();
                if (tray == null) return;

                // Leituras nativas de memoria (NtQuerySystemInformation) fora da UI.
                var sample = await Task.Run(() =>
                {
                    bool okStandby = KitLugia.Core.MemoryOptimizer.TryGetStandbyListSizeMB(out long standbyMB);
                    bool okFree = KitLugia.Core.MemoryOptimizer.TryGetFreePagesMB(out long freeMB);
                    return (OkStandby: okStandby, OkFree: okFree, StandbyMB: standbyMB, FreeMB: freeMB);
                });
                bool okStandby = sample.OkStandby;
                bool okFree = sample.OkFree;
                long standbyMB = sample.StandbyMB;
                long freeMB = sample.FreeMB;

                if (!okStandby || !okFree)
                {
                    TxtIslcBadge.Text = "Indisponível";
                    IslcStatusBadge.Background = Brush(Rgb(40, 35, 10));
                    IslcStatusBadge.BorderBrush = Brush(Rgb(200, 160, 40));
                    TxtIslcBadge.Foreground = Brush(Rgb(255, 200, 60));
                    return;
                }

                bool standbyOk = standbyMB >= tray.IslcThresholdMB;
                bool freeOk = freeMB < tray.IslcFreeThresholdMB;
                bool podeLimpar = standbyOk && freeOk;

                TxtIslcBadge.Text = $"Standby {standbyMB} / livre {freeMB} MB";

                // Cor pelo par de critérios, não só pela standby.
                System.Windows.Media.Color bg, border, fg;
                if (podeLimpar) { bg = Rgb(40, 35, 10); border = Rgb(200, 160, 40); fg = Rgb(255, 200, 60); }
                else if (standbyOk) { bg = Rgb(26, 40, 48); border = Rgb(60, 130, 160); fg = Rgb(140, 210, 240); }
                else { bg = Rgb(26, 48, 32); border = Rgb(48, 128, 80); fg = Rgb(80, 192, 128); }

                IslcStatusBadge.Background = Brush(bg);
                IslcStatusBadge.BorderBrush = Brush(border);
                TxtIslcBadge.Foreground = Brush(fg);

                // Linha de estado: por que não limpou agora (ou o que limpou).
                if (!string.IsNullOrEmpty(tray.IslcLastSkipReason))
                    TxtIslcLastAction.Text = $"Aguardando: {tray.IslcLastSkipReason}";
                else if (tray.IslcCleanCount > 0)
                    TxtIslcLastAction.Text = $"{tray.IslcCleanCount} limpeza(s) nesta sessão · última standby: {tray.IslcLastCleanMB} MB";
                else
                    TxtIslcLastAction.Text = "";
            }
            catch { }
            finally { _islcStatusBusy = false; }
        }

        private static System.Windows.Media.Color Rgb(byte r, byte g, byte b) =>
            System.Windows.Media.Color.FromRgb(r, g, b);

        private static System.Windows.Media.SolidColorBrush Brush(System.Windows.Media.Color c) =>
            new System.Windows.Media.SolidColorBrush(c);

        /// <summary>Mostra os três limites atuais e trava a edição quando o cálculo é automático.</summary>
        private void RefreshIslcFields(TrayIconService tray)
        {
            TxtIslcThreshold.Text = tray.IslcThresholdMB.ToString();
            TxtIslcFreeThreshold.Text = tray.IslcFreeThresholdMB.ToString();
            TxtIslcMinInterval.Text = tray.IslcMinIntervalSeconds.ToString();

            tray.IslcAutoTune = true;
            ChkIslcAuto.IsChecked = true;
            ChkIslcAuto.IsEnabled = false;
            var cor = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x90, 0x9A, 0xA8));
            foreach (var tb in new[] { TxtIslcThreshold, TxtIslcFreeThreshold, TxtIslcMinInterval })
            {
                tb.IsReadOnly = true;
                tb.Foreground = cor;
                tb.ToolTip = "Calculado automaticamente pela quantidade de RAM física instalada.";
            }

            TxtIslcDescription.Text =
                "Cálculo automático pela RAM física: standby = RAM/8 (mín. 1 GB), livre = RAM/16 (mín. 512 MB). " +
                "O intervalo também acompanha a capacidade instalada. Os valores são atualizados pelo monitor em segundo plano. " +
                "Só limpa quando a standby passa do limite E a memória realmente livre fica abaixo do segundo limite.";
        }

        private void ChkIslcAuto_Changed(object sender, RoutedEventArgs e)
        {
            // LoadSettings escreve IsChecked (não é clique do usuário): sem esta
            // guarda, abrir a página regravaria as configurações.
            if (_isLoading) return;
            var tray = GetTrayService();
            if (tray == null) return;
            // O handler pode disparar durante o InitializeComponent (quando os
            // TextBoxes deste painel ainda não existem). Sem esta guarda, um
            // NullReferenceException derrubaria a página na construção.
            if (TxtIslcThreshold == null || TxtIslcFreeThreshold == null ||
                TxtIslcMinInterval == null || TxtIslcDescription == null) return;
            tray.IslcAutoTune = true;
            ChkIslcAuto.IsChecked = true;
            tray.ApplyIslcAutoTuning();
            RefreshIslcFields(tray);
            tray.SaveSettings();
            UpdateIslcStatus();
        }

        private void TxtIslcThreshold_LostFocus(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null) return;
            if (tray.IslcAutoTune) { RefreshIslcFields(tray); return; }
            if (!long.TryParse(((System.Windows.Controls.TextBox)sender).Text, out long mb) || mb < 64)
            { ((System.Windows.Controls.TextBox)sender).Text = tray.IslcThresholdMB.ToString(); return; }
            tray.IslcThresholdMB = mb;
            tray.SaveSettings();
            ((System.Windows.Controls.TextBox)sender).Text = mb.ToString();
            UpdateIslcStatus();
        }

        private void TxtIslcFreeThreshold_LostFocus(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null) return;
            if (tray.IslcAutoTune) { RefreshIslcFields(tray); return; }
            if (!long.TryParse(((System.Windows.Controls.TextBox)sender).Text, out long mb) || mb < 0)
            { ((System.Windows.Controls.TextBox)sender).Text = tray.IslcFreeThresholdMB.ToString(); return; }
            tray.IslcFreeThresholdMB = mb;
            tray.SaveSettings();
            ((System.Windows.Controls.TextBox)sender).Text = mb.ToString();
            UpdateIslcStatus();
        }

        private void TxtIslcMinInterval_LostFocus(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null) return;
            if (tray.IslcAutoTune) { RefreshIslcFields(tray); return; }
            if (!int.TryParse(((System.Windows.Controls.TextBox)sender).Text, out int s) || s < 0 || s > 3600)
            { ((System.Windows.Controls.TextBox)sender).Text = tray.IslcMinIntervalSeconds.ToString(); return; }
            tray.IslcMinIntervalSeconds = s;
            tray.SaveSettings();
            ((System.Windows.Controls.TextBox)sender).Text = s.ToString();
            UpdateIslcStatus();
        }

        private async void ChkIslcRespectForeground_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoading) return;
            var tray = GetTrayService();
            if (tray == null) return;
            bool requested = ChkIslcRespectForeground.IsChecked == true;
            try
            {
                bool actual = await Task.Run(() =>
                {
                    tray.IslcRespectForeground = requested;
                    tray.SaveSettings();
                    return tray.IslcRespectForeground;
                });
                ChkIslcRespectForeground.IsChecked = actual;
                UpdateIslcStatus();
            }
            catch (Exception ex) { Logger.LogWarning("TraySettingsPage.IslcRespectForeground", ex.Message); }
        }

        private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
        {
            if (!_autoStartLoaded)
            {
                RejectIfLoading(ChkAutoStart);
                return;
            }
            bool enable = ChkAutoStart.IsChecked == true;
            _ = ApplyVerifiedToggleAsync(ChkAutoStart, enable, "inicialização com o Windows",
                () =>
                {
                    TrayIconService.SetAutoStart(enable);
                    return TrayIconService.IsAutoStartEnabled();
                },
                () => TrayIconService.IsAutoStartEnabled());
        }

        private void SliderThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || TxtThreshold == null) return;
            int val = (int)SliderThreshold.Value;
            TxtThreshold.Text = $"{val}%";
            var tray = GetTrayService();
            if (tray != null)
            {
                tray.SetAutoCleanThresholdPercent(val);
            }
        }

        private void SliderInterval_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || TxtInterval == null) return;
            int val = (int)SliderInterval.Value;
            TxtInterval.Text = FormatInterval(val);
            var tray = GetTrayService();
            if (tray != null)
            {
                tray.MonitorIntervalSeconds = val;
                tray.SaveSettings();
            }
        }

        private void BtnConfigureAutoClean_Click(object sender, RoutedEventArgs e)
        {
            // 🖱️ Abrir página de configurações avançada de limpeza automática via NavigateToPage
            if (Application.Current.MainWindow is MainWindow mw)
            {
                mw.NavigateToPage("AdvancedRamCleanSettings");
            }
        }

        // --- HELPERS ---

        private static TrayIconService? GetTrayService()
        {
            if (Application.Current.MainWindow is MainWindow mw)
                return mw.TrayService;
            return null;
        }

        private static string FormatInterval(int seconds)
        {
            if (seconds < 60) return $"{seconds}s";
            return $"{seconds / 60}m {seconds % 60}s";
        }

        private struct MemoryInfo
        {
            public int Percent;
            public double TotalGB;
            public double UsedGB;
            public double FreeGB;
        }

        private MemoryInfo GetMemoryStats()
        {
            var stats = MemoryOptimizer.GetMemoryStats();
            return new MemoryInfo
            {
                Percent = stats.Percent,
                TotalGB = stats.TotalGB,
                UsedGB = stats.UsedGB,
                FreeGB = stats.FreeGB
            };
        }

        // LIMITADOR DE RAM POR PROCESSO
        // ═══════════════════════════════════════════════════════════════

        private void LoadProcessLimits()
        {
            var tray = GetTrayService();
            if (tray == null) return;

            // Carrega o intervalo configurado
            if (TxtRamLimiterInterval != null)
                TxtRamLimiterInterval.Text = tray.RamLimiterIntervalMs.ToString();

            // Teto de RAM do proprio Kit (limpeza automatica)
            if (TxtKitMemoryLimit != null)
                TxtKitMemoryLimit.Text = tray.KitMemoryLimitMB.ToString();

            var limits = tray.GetProcessRamLimits().ToList();

            ProcessLimitsPanel.Children.Clear();
            TxtNoLimits.Visibility = limits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var limit in limits)
            {
                // Filtro por estado do processo
                if (_processFilter == 1 && !IsProcessRunning(limit.ProcessName)) continue;
                if (_processFilter == 2 && IsProcessRunning(limit.ProcessName)) continue;

                ProcessLimitsPanel.Children.Add(BuildLimitRow(limit));
            }
        }

        private static bool IsProcessRunning(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            try
            {
                bool found = false;
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(processName))
                {
                    if (!p.HasExited) found = true;
                    p.Dispose();
                }
                return found;
            }
            catch { return false; }
        }

        private void CmbProcessFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ProcessLimitsPanel == null || CmbProcessFilter == null) return; // XAML ainda montando
            _processFilter = CmbProcessFilter.SelectedIndex < 0 ? 0 : CmbProcessFilter.SelectedIndex;
            LoadProcessLimits();
        }

        private void TxtRamLimiterInterval_LostFocus(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null) return;

            if (int.TryParse(TxtRamLimiterInterval.Text?.Trim(), out int ms) && ms >= 500 && ms <= 30000)
            {
                tray.RamLimiterIntervalMs = ms;
                tray.SaveSettings();
                ShowNotification("✅ Intervalo atualizado", $"RAM Limiter verificará a cada {ms}ms");
            }
            else
            {
                // Valor inválido — restaura o atual
                TxtRamLimiterInterval.Text = tray.RamLimiterIntervalMs.ToString();
                ShowNotification("⚠️ Valor inválido", "Digite entre 500 e 30000 ms");
            }
        }

        private void TxtKitMemoryLimit_LostFocus(object sender, RoutedEventArgs e)
        {
            var tray = GetTrayService();
            if (tray == null) return;

            if (long.TryParse(TxtKitMemoryLimit.Text?.Trim(), out long mb) && mb >= 80 && mb <= 1024)
            {
                tray.KitMemoryLimitMB = mb; // setter aplica ao vivo + clamp
                tray.SaveSettings();
                ShowNotification("✅ Teto atualizado", $"Kit vai se limpar ao passar de {tray.KitMemoryLimitMB}MB");
            }
            else
            {
                TxtKitMemoryLimit.Text = tray.KitMemoryLimitMB.ToString();
                ShowNotification("⚠️ Valor inválido", "Digite entre 80 e 1024 MB");
            }
        }

        private Border BuildLimitRow(TrayIconService.ProcessRamLimit limit)
        {
            var row = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(26, 26, 26)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 0: Nome
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1: Limite
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 2: MB
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3: Modo (Gov/Direto)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 4: Gear
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 5: On/Off
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 6: Remove

            // Nome + status
            string displayName = string.IsNullOrEmpty(limit.ProcessName)
                ? "?"
                : char.ToUpper(limit.ProcessName[0]) + limit.ProcessName.Substring(1);

            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock
            {
                Text = displayName,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12
            });

            bool exceeded = limit.LastKnownMB > limit.LimitMB;
            string statusText = BuildStatusText(limit);

            var statusColor = exceeded
                ? System.Windows.Media.Color.FromRgb(255, 85, 85)  // excedido: vermelho
                : limit.IsForeground
                    ? System.Windows.Media.Color.FromRgb(255, 215, 0)  // em foco: dourado
                    : System.Windows.Media.Color.FromRgb(102, 102, 102);  // OK: cinza

            nameStack.Children.Add(new TextBlock
            {
                Text = statusText,
                FontFamily = _emojiFont,
                Foreground = new System.Windows.Media.SolidColorBrush(statusColor),
                FontSize = 10,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });

            // Linha 3: badges do motor por processo (config do gear ⚙️) + governador.
            var engineTb = new TextBlock
            {
                Text = BuildGovText(limit),
                FontFamily = _emojiFont,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(212, 175, 55)),
                FontSize = 9,
                Margin = new Thickness(0, 1, 0, 0),
                Tag = "engineInfo",
                TextWrapping = TextWrapping.Wrap
            };
            nameStack.Children.Add(engineTb);
            Grid.SetColumn(nameStack, 0);
            grid.Children.Add(nameStack);

            // Limite editável inline
            var limitBox = new TextBox
            {
                Text = limit.LimitMB.ToString(),
                Width = 60,
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(37, 37, 37)),
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(255, 215, 0)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(68, 68, 68)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 3, 5, 3),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Tag = limit.ProcessName
            };
            limitBox.LostFocus += LimitBox_LostFocus;
            Grid.SetColumn(limitBox, 1);
            grid.Children.Add(limitBox);

            grid.Children.Add(new TextBlock
            {
                Text = "MB",
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(102, 102, 102)),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            Grid.SetColumn(grid.Children[^1], 2);

            // Ciclo de três motores: Direto (⚡), Cérebro (🧠), Adaptativo (azul).
            var ramMode = GetRamMode(limit);
            var modeBtn = new Button
            {
                Content = GetRamModeIcon(ramMode),
                FontFamily = _emojiFont,
                Width = 24,
                Height = 24,
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    GetRamModeColor(ramMode)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Tag = limit.ProcessName,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = GetRamModeToolTip(ramMode),
                Style = (Style)FindResource("FlatIconButton")
            };
            modeBtn.Click += BtnProcessMode_Click;
            Grid.SetColumn(modeBtn, 3);
            grid.Children.Add(modeBtn);

            // ⚙️ Gear – per-process engine config
            var gearBtn = new Button
            {
                Content = "⚙️",
                FontFamily = _emojiFont,
                Width = 24,
                Height = 24,
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(153, 153, 153)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Tag = limit.ProcessName,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Configurações avançadas do processo",
                Style = (Style)FindResource("FlatIconButton")
            };
            gearBtn.Click += BtnProcessGear_Click;
            Grid.SetColumn(gearBtn, 4);
            grid.Children.Add(gearBtn);

            // Toggle on/off
            var toggle = new CheckBox
            {
                IsChecked = limit.Enabled,
                Style = (Style)FindResource("TrayToggle"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Tag = limit.ProcessName
            };
            toggle.Click += ChkProcessLimitEnabled_Click;
            Grid.SetColumn(toggle, 5);
            grid.Children.Add(toggle);

            // Botao remover
            var removeBtn = new Button
            {
                Content = "✕",
                Width = 24,
                Height = 24,
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(211, 47, 47)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Tag = limit.ProcessName,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource("FlatIconButton")
            };
            removeBtn.Click += BtnRemoveProcessLimit_Click;
            Grid.SetColumn(removeBtn, 6);
            grid.Children.Add(removeBtn);

            row.Child = grid;
            return row;
        }

        /// <summary>
        /// Linha de status da linha de limite (usada na construção E no refresh — o texto
        /// precisa ser idêntico nos dois, senão a linha "pisca" mudando a cada 2 s).
        /// No modo DIRETO mostra só o essencial (o resto é debug do governador).
        /// </summary>
        private static string BuildStatusText(TrayIconService.ProcessRamLimit limit)
        {
            if (limit.LastKnownMB <= 0) return "Processo n\u00E3o est\u00E1 rodando";
            bool exceeded = limit.LastKnownMB > limit.LimitMB;
            string base_ = $"Atual: {limit.LastKnownMB} MB" +
                   $"{(exceeded ? " \u26A0\uFE0F excedido" : " \u2713")}";
            if (limit.AdaptiveMode)
                return base_ + $" · Pico: {Math.Max(limit.PeakRamMB, limit.LastKnownMB)} MB" +
                    (limit.CommitSizeMB > 0 ? $" · Commit: {limit.CommitSizeMB} MB" : "") +
                    (limit.IsForeground ? " 🎯 em foco (sem intervenção)" : "");
            if (limit.DirectMode)
                return base_ + $"{(limit.IsForeground ? " \U0001F3AF em foco (pausado)" : "")}";
            return base_ +
                   $" \u26A1 Pico: {Math.Max(limit.PeakRamMB, limit.LastKnownMB)} MB" +
                   (limit.CommitSizeMB > 0 ? $" \U0001F4BE Commit: {limit.CommitSizeMB} MB" : "") +
                   $"{(limit.IsForeground ? " \U0001F3AF em foco (pausado)" : "")}";
        }

        /// <summary>
        /// Linha 3 da linha de limite: badges do motor (gear) + estado do governador de RAM.
        /// A parte do governador (VERY_LOW/faults/backoff/commit) é debug: só aparece com o
        /// 🧠 ligado. No ⚡ aparece só o badge DIRETO.
        /// </summary>
        private static string BuildGovText(TrayIconService.ProcessRamLimit limit)
        {
            string badges = BuildEngineBadges(limit);
            if (limit.AdaptiveMode)
                return badges + (badges.Length > 0 ? " · " : "") +
                    "🔵 ADAPTATIVO" + (limit.AdaptivePressureActive ? " · prioridade reduzida" : " · aguardando pressão real") +
                    (limit.LastFaultsPerSec > 0 ? $" · {limit.LastFaultsPerSec:F0} faults/s" : "") +
                    (limit.CommitSizeMB > 0 ? $" · commit {limit.CommitSizeMB} MB" : "");
            if (limit.DirectMode)
                return badges + (badges.Length > 0 ? " · " : "") + "⚡ DIRETO";
            string gov = "";
            if (limit.LastFaultsPerSec > 0 || limit.StormBackoffLevel > 0 || limit.MemPriorityApplied)
            {
                gov = "🧠 gov:";
                if (limit.MemPriorityApplied) gov += " VERY_LOW";
                if (limit.LastFaultsPerSec >= 1) gov += $" {limit.LastFaultsPerSec:F0} faults/s";
                if (limit.StormBackoffLevel > 0) gov += $" ⛈ backoff x{1 << limit.StormBackoffLevel}";
                if (limit.CommitSizeMB > 0) gov += $" 💾 commit {limit.CommitSizeMB} MB";
            }
            else if (limit.CommitSizeMB > 0)
            {
                gov = $"💾 commit {limit.CommitSizeMB} MB";
            }
            string mid = (gov.Length > 0 && badges.Length > 0) ? " · " : "";
            return badges + mid + gov;
        }

        /// <summary>
        /// Resumo do motor ativo do processo (prioridade, ProBalance, cap de CPU, EcoQoS, E-cores).
        /// </summary>
        private static string BuildEngineBadges(TrayIconService.ProcessRamLimit limit)
        {
            var cfg = limit.EngineConfig;
            if (cfg == null) return "";

            var parts = new System.Collections.Generic.List<string>
            {
                $"\u26A1 {cfg.CpuPriority}"
            };

            if (cfg.ProBalance)
            {
                parts.Add(cfg.ProBalanceMode switch
                {
                    "EcoQoS" => "\u2696\uFE0F ProBalance EcoQoS",
                    "HardCap" => $"\u2696\uFE0F ProBalance HardCap {cfg.ProBalanceCpuThreshold}%",
                    _ => $"\u2696\uFE0F ProBalance (>{cfg.ProBalanceCpuThreshold}%)"
                });
            }

            if (cfg.CpuLimitEnabled || (cfg.ProBalance && cfg.ProBalanceMode == "HardCap"))
                parts.Add($"\U0001F4C9 {cfg.CpuLimitPercent}% CPU");

            if (cfg.EcoQoSEnabled && cfg.ProBalanceMode != "EcoQoS")
                parts.Add("\U0001F331 EcoQoS");
            if (cfg.ThreadEfficiencyMode)
                parts.Add("\U0001F9E5 E-cores");
            if (cfg.TimerBoost)
                parts.Add("\u23F1 Timer 1ms");
            // MemPrio 5 (NORMAL) é o default — mostrar seria ruído em toda linha.
            if (cfg.ThreadMemoryPriority != 0 && cfg.ThreadMemoryPriority != 5)
                parts.Add($"\U0001F9E0 MemPrio {cfg.ThreadMemoryPriority}");

            return string.Join(" \u00B7 ", parts);
        }

        private void LimitBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox box && box.Tag is string processName)
            {
                var tray = GetTrayService();
                if (long.TryParse(box.Text, out long newLimit) && newLimit >= 50)
                {
                    var existing = tray?.GetProcessRamLimits().FirstOrDefault(l => l.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
                    tray?.SetProcessRamLimit(processName, newLimit, existing?.Enabled ?? true);
                }
                else
                {
                    var existing = tray?.GetProcessRamLimits().FirstOrDefault(l => l.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
                    box.Text = existing?.LimitMB.ToString() ?? "500";
                }
            }
        }

        // Abre o seletor de processos — centralizado na tela via MainWindow OverlayContainer
        private void BtnOpenProcessPicker_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer == null) return;

            // Remove overlay anterior se existir
            var existing = overlayContainer.Children.OfType<KitLugia.GUI.Controls.ProcessPickerOverlay>().FirstOrDefault();
            if (existing != null)
                overlayContainer.Children.Remove(existing);

            var picker = new KitLugia.GUI.Controls.ProcessPickerOverlay();
            picker.ProcessSelected += OnPickerProcessSelected;
            picker.OverlayClosed += OnPickerOverlayClosed;
            _currentPicker = picker;

            overlayContainer.Children.Add(picker);
            overlayContainer.Visibility = Visibility.Visible;
            picker.Open();
        }

        private void OnPickerProcessSelected(List<string> names, long limitMB)
        {
            if (_currentPicker == null) return;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;
            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer != null)
            {
                overlayContainer.Children.Remove(_currentPicker);
                overlayContainer.Visibility = Visibility.Collapsed;
            }
            foreach (var name in names)
                OnProcessSelected(name, limitMB);
            _currentPicker = null;
        }

        private void OnPickerOverlayClosed()
        {
            if (_currentPicker == null) return;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;
            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer != null)
            {
                overlayContainer.Children.Remove(_currentPicker);
                overlayContainer.Visibility = Visibility.Collapsed;
            }
            _currentPicker = null;
        }

        // Adicionar por arquivo .exe diretamente (sem abrir o picker)
        private void BtnAddByFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Selecione o executável do processo",
                Filter = "Executáveis (*.exe)|*.exe",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };

            if (dialog.ShowDialog() != true) return;

            string processName = System.IO.Path.GetFileNameWithoutExtension(dialog.FileName)
                .ToLowerInvariant();

            var tray = GetTrayService();
            if (tray == null) return;

            tray.SetProcessRamLimit(processName, 500);
            LoadProcessLimits();
            ShowNotification($"✅ Processo adicionado", $"{processName} → 500 MB (ajuste conforme necessário)");
        }

        private void OnProcessSelected(string processName, long limitMB)
        {
            var tray = GetTrayService();
            if (tray == null) return;

            tray.SetProcessRamLimit(processName, limitMB);
            LoadProcessLimits();
            // Mostra o mínimo seguro na notificação para o usuário saber que o app não vai quebrar
            var tempLimit = new KitLugia.GUI.Services.TrayIconService.ProcessRamLimit { ProcessName = processName };
            long safeMin = 60; // old default minimum
            ShowNotification("✅ Limite configurado",
                $"{processName} → {limitMB} MB\nMínimo seguro: {safeMin} MB (app não será interrompido abaixo disso)");
        }

        private void BtnProcessMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string? name = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(name)) return;

            var tray = GetTrayService();
            if (tray == null) return;

            var mode = tray.CycleProcessRamMode(name);
            // Atualiza o botão na hora (sem reconstruir a lista inteira).
            btn.Content = GetRamModeIcon(mode);
            btn.Foreground = new System.Windows.Media.SolidColorBrush(GetRamModeColor(mode));
            btn.ToolTip = GetRamModeToolTip(mode);
            // A linha gov (3ª linha) mostra o modo: reconstrói as linhas para refletir.
            LoadProcessLimits();
            ShowNotification(mode switch
            {
                TrayIconService.ProcessRamMode.Direct => "⚡ Modo Direto",
                TrayIconService.ProcessRamMode.Governor => "🧠 Modo Cérebro",
                _ => "🔵 Modo Adaptativo"
            }, mode switch
            {
                TrayIconService.ProcessRamMode.Direct => $"'{name}': intervenção imediata ao exceder o limite.",
                TrayIconService.ProcessRamMode.Governor => $"'{name}': governador com verificações anti-storm.",
                _ => $"'{name}': prioridade reduzida somente sob pressão real de memória do Windows."
            });
        }

        private static TrayIconService.ProcessRamMode GetRamMode(TrayIconService.ProcessRamLimit limit)
            => limit.AdaptiveMode ? TrayIconService.ProcessRamMode.Adaptive :
                limit.DirectMode ? TrayIconService.ProcessRamMode.Direct : TrayIconService.ProcessRamMode.Governor;

        private static string GetRamModeIcon(TrayIconService.ProcessRamMode mode) => mode switch
        {
            TrayIconService.ProcessRamMode.Direct => "⚡",
            TrayIconService.ProcessRamMode.Governor => "🧠",
            _ => "●"
        };

        private static System.Windows.Media.Color GetRamModeColor(TrayIconService.ProcessRamMode mode) => mode switch
        {
            TrayIconService.ProcessRamMode.Direct => System.Windows.Media.Color.FromRgb(255, 213, 79),
            TrayIconService.ProcessRamMode.Governor => System.Windows.Media.Color.FromRgb(153, 153, 153),
            _ => System.Windows.Media.Color.FromRgb(55, 134, 255)
        };

        private static string GetRamModeToolTip(TrayIconService.ProcessRamMode mode) => mode switch
        {
            TrayIconService.ProcessRamMode.Direct => "Modo DIRETO: intervenção imediata ao exceder o limite. Clique para Cérebro.",
            TrayIconService.ProcessRamMode.Governor => "Modo CÉREBRO: verificações de atividade, page faults, cooldown e backoff. Clique para Adaptativo.",
            _ => "Modo ADAPTATIVO (azul): pressão real do Windows e prioridade reversível por PID; não força EmptyWorkingSet. Clique para Direto."
        };

        private void BtnRemoveProcessLimit_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string? name = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(name)) return;

            var tray = GetTrayService();
            if (tray != null && !tray.RemoveProcessRamLimit(name))
                ShowNotification("Restauração pendente", "O limite foi desativado, mas o Windows recusou restaurar uma ou mais instâncias. O Kit continuará tentando; feche o processo ou execute o Kit como administrador e tente remover novamente.");
            LoadProcessLimits();
        }

        private void ChkProcessLimitEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox chk) return;
            string? name = chk.Tag?.ToString();
            if (string.IsNullOrEmpty(name)) return;

            bool requested = chk.IsChecked == true;
            var tray = GetTrayService();
            _ = ApplyVerifiedToggleAsync(chk, requested, $"limite de RAM de {name}",
                () =>
                {
                    if (tray == null) return (bool?)null;
                    var limit = tray.GetProcessRamLimits().FirstOrDefault(l =>
                        l.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (limit == null) return (bool?)null;
                    tray.SetProcessRamLimit(name, limit.LimitMB, requested);
                    return tray.GetProcessRamLimits().FirstOrDefault(l =>
                        l.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Enabled;
                },
                () => tray?.GetProcessRamLimits().FirstOrDefault(l =>
                    l.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Enabled);
        }


        private void BtnProcessGear_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string? name = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(name)) return;

            var tray = GetTrayService();
            if (tray == null) return;

            var limits = tray.GetProcessRamLimits();
            var limit = limits.FirstOrDefault(l =>
                l.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (limit == null) return;

            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            var overlayContainer = mw.FindName("OverlayContainer") as System.Windows.Controls.Grid;
            if (overlayContainer == null) return;

            var config = tray.GetProcessEngineConfig(name) ?? new TrayIconService.ProcessEngineConfig();
            var overlay = new Controls.ProcessEngineConfigOverlay(name, config);
            overlay.ConfigSaved += (savedConfig) =>
            {
                tray.SetProcessEngineConfig(name, savedConfig);
                LoadProcessLimits(); // recarrega as linhas p/ mostrar os badges do motor atualizados
                mw.ShowSuccess("Configuração salva", $"Configurações de '{name}' atualizadas.");
            };
            overlayContainer.Children.Add(overlay);
            overlayContainer.Visibility = Visibility.Visible;
            overlay.Open();
        }

        private void ShowNotification(string title, string message)
        {
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowInfo(title, message);
        }
    }

    /// <summary>
    /// ViewModel para exibir limites de RAM na lista.
    /// </summary>
    public class ProcessLimitViewModel
    {
        private readonly TrayIconService.ProcessRamLimit _limit;

        public ProcessLimitViewModel(TrayIconService.ProcessRamLimit limit)
        {
            _limit = limit;
        }

        public string ProcessName => _limit.ProcessName;
        public bool Enabled => _limit.Enabled;
        public string LimitText => $"{_limit.LimitMB} MB";
        public string StatusText => _limit.LastKnownMB > 0
            ? $"Atual: {_limit.LastKnownMB} MB{(_limit.LastKnownMB > _limit.LimitMB ? " ⚠️ excedido" : "")}"
            : "Aguardando monitoramento...";
        public string StatusColor => _limit.LastKnownMB > _limit.LimitMB ? "#FF5555" : "#888888";
        public string FloorCommitText
        {
            get
            {
                if (_limit.LastKnownMB <= 0) return "";
                return $"Last: {_limit.LastKnownMB} MB | Limit: {_limit.LimitMB} MB" +
                    (_limit.LastKnownMB > _limit.LimitMB ? " (excedido)" : "");
            }
        }
    }
}
