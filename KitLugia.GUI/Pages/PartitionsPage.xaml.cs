using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.IO;
using KitLugia.Core;
using KitLugia.GUI.Controls;
using System.Windows.Threading;

#pragma warning disable CS4014 // Chamadas async não aguardadas são intencionais para operações em background

// Resolvendo ambiguidades de tipo (WPF vs WinForms)
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using Cursors = System.Windows.Input.Cursors;

namespace KitLugia.GUI.Pages
{
    public partial class PartitionsPage : Page
    {
        private List<DiskInfoEx> _disks = new();
        private PartitionInfoEx? _selectedPartition;
        private TaskCompletionSource<string?>? _inputCompletionSource;

        private long _maxExtendMb = 0;
        private PartitionInfoEx? _neighborPartition;
        private long _maxNeighborMb = 0;
        private long _maxShrinkMb = 0;

        private DispatcherTimer? _realTimeMonitorTimer;
        private bool _isUpdatingDisks = false;
        private bool _isCriticalOperationInProgress = false;
        private bool _pageCleanedUp;
        private CancellationTokenSource? _loadDisksCts;
        private CancellationTokenSource? _autoRefreshCts;
        // RefreshUsage altera os mesmos objetos PartitionInfoEx. O timer e o monitor
        // do overlay precisam compartilhar uma única seção crítica para não disputar
        // consultas/atualizações dos mesmos volumes.
        private readonly SemaphoreSlim _usageRefreshGate = new(1, 1);

        public PartitionsPage()
        {
            InitializeComponent();
            // A enumeracao de discos saiu do construtor: ela compete com o layout da
            // navegacao (anti-pattern 8). Agora roda uma vez no Loaded.
            _realTimeMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(10) // Aumentado de 3s para 10s (menos travamentos)
            };
            _realTimeMonitorTimer.Tick += RealTimeMonitorTimer_Tick;
            // Só inicia no Loaded — não disputa com o layout da navegação
            this.Loaded += PartitionsPage_Loaded;


            this.Unloaded += PartitionsPage_Unloaded;
        }

        private bool _timersStarted;

        private void PartitionsPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_timersStarted) return; // evita timers duplicados se Loaded disparar de novo
            _timersStarted = true;
            _realTimeMonitorTimer?.Start();

            // Enumera discos no background DEPOIS do primeiro layout da pagina.
            LoadDisks();
            if (HopOfflineShrinkManager.HasPendingOperation)
                _ = CheckPendingHopShrinkAsync();
        }

        private async Task CheckPendingHopShrinkAsync()
        {
            try
            {
                var result = await HopOfflineShrinkManager.CompletePendingAsync();
                if (!result.Found || !IsLoaded || _pageCleanedUp) return;
                if (result.Success)
                    ShowSuccess("Resultado do Hop offline", result.Message);
                else if (result.Message.StartsWith("Ainda não há resultado do hop", StringComparison.OrdinalIgnoreCase))
                {
                    bool cancel = await ShowConfirm("Hop offline sem resultado",
                        result.Message + "\n\nSe o computador voltou ao Windows sem executar o ambiente hop, posso remover a entrada temporária somente se o tamanho e o início da partição continuarem exatamente iguais. Isso não desfaz uma eventual alteração parcial no NTFS. Deseja verificar e cancelar a preparação?");
                    if (cancel)
                    {
                        var cancelled = await HopOfflineShrinkManager.CancelPendingWithoutResultAsync();
                        if (cancelled.Ok) ShowSuccess("Preparação hop cancelada", cancelled.Message);
                        else ShowError("Não foi possível cancelar o hop", cancelled.Message);
                    }
                    else
                        ShowError("Verificação do Hop offline", result.Message);
                }
                else
                    ShowError("Verificação do Hop offline", result.Message);
                LoadDisks();
            }
            catch (Exception ex)
            {
                if (IsLoaded && !_pageCleanedUp)
                    ShowError("Hop offline", ex.Message);
            }
        }


        public void Cleanup()
        {
            if (_pageCleanedUp) return;
            _pageCleanedUp = true;
            _loadDisksCts?.Cancel();
            _loadDisksCts = null;
            var autoRefreshCts = _autoRefreshCts;
            _autoRefreshCts = null;
            autoRefreshCts?.Cancel();
            _realTimeMonitorTimer?.Stop();
            _realTimeMonitorTimer = null;
            var usageMonitorCts = _usageMonitorCts;
            _usageMonitorCts = null;
            usageMonitorCts?.Cancel();
            _isMonitoringUsage = false;

            this.Loaded -= PartitionsPage_Loaded;
            this.Unloaded -= PartitionsPage_Unloaded;
            _timersStarted = false;


            _disks?.Clear();
            _disks = null!;
            _selectedPartition = null;


            this.DataContext = null;

            // SEM trim aqui: trim centralizado, adiado e cancelavel no MainWindow.
        }

        private void PartitionsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private void LoadDisks()
        {
            _ = LoadDisksAsync();
        }

        private Task LoadDisksAsync()
        {
            if (_pageCleanedUp) return Task.CompletedTask;
            _loadDisksCts?.Cancel();
            var cts = new CancellationTokenSource();
            _loadDisksCts = cts;
            return LoadDisksCoreAsync(cts);
        }

        private async Task LoadDisksCoreAsync(CancellationTokenSource cts)
        {
            var cancellationToken = cts.Token;
            try
            {
                var disks = await Task.Run(PartitionManager.GetAllDisks, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || !IsLoaded || _pageCleanedUp) return;
                    _disks = disks;
                    if (CmbDisk != null)
                    {
                        int oldIdx = CmbDisk.SelectedIndex;
                        CmbDisk.Items.Clear();
                        foreach (var disk in _disks)
                            CmbDisk.Items.Add(DiskComboLabel(disk));

                        if (CmbDisk.Items.Count > 0)
                            CmbDisk.SelectedIndex = (oldIdx >= 0 && oldIdx < CmbDisk.Items.Count) ? oldIdx : 0;
                    }
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) 
            { 
                if (cancellationToken.IsCancellationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!cancellationToken.IsCancellationRequested && IsLoaded && !_pageCleanedUp)
                            ShowError("Falha ao carregar discos", ex.Message);
                    });
                }
                catch (InvalidOperationException) { }
            }
            finally
            {
                if (ReferenceEquals(_loadDisksCts, cts))
                    _loadDisksCts = null;
                // Cada operação é dona da própria CTS; só a descarta quando terminou.
                cts.Dispose();
            }
        }

        /// <summary>Rótulo do combo: identifica o disco (tipo de bus + espaço livre é o que diferencia NVMe de USB).
        /// Inclui saúde REAL (SMART via MSFT_PhysicalDisk) e o tipo de mídia (SSD/HDD) quando conhecidos.</summary>
        private static string DiskComboLabel(DiskInfoEx disk)
        {
            decimal unalloc = disk.Partitions.Where(p => p.IsUnallocated).Sum(p => (decimal)p.Size);
            string unallocTxt = unalloc > 0 ? $" • {(double)unalloc / (1024.0 * 1024 * 1024):F1} GB livres" : "";
            string sys = disk.IsSystemDisk ? " • SISTEMA" : "";
            string media = string.IsNullOrWhiteSpace(disk.MediaType) ? "" : $" • {disk.MediaType}";
            // Percentual estilo HDS tem prioridade sobre o veredito grosseiro do Windows
            string health;
            if (disk.HealthPercent.HasValue)
            {
                int hp = disk.HealthPercent.Value;
                health = hp >= 90 ? $" • 🟢 {hp}%"
                       : hp >= 50 ? $" • 🟡 {hp}%"
                       : $" • 🔴 {hp}% SAÚDE BAIXA";
            }
            else
            {
                health = string.IsNullOrWhiteSpace(disk.Health) ? ""
                    : disk.HealthIsBad ? $" • ⚠️ SAÚDE: {disk.Health.ToUpper()}" : " • 🟢 Saudável";
            }
            return $"{disk.DisplayName} • {disk.Interface}{media}{unallocTxt}{sys}{health}";
        }

        private void CmbDisk_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var disks = _disks;
            int index = CmbDisk?.SelectedIndex ?? -1;
            if (disks == null || index < 0 || index >= disks.Count) return;
            var disk = disks[index];

            decimal unalloc = disk.Partitions.Where(p => p.IsUnallocated).Sum(p => (decimal)p.Size);
            int parts = disk.Partitions.Count(p => !p.IsUnallocated);
            string healthTxt;
            if (disk.HealthPercent.HasValue)
            {
                int hp = disk.HealthPercent.Value;
                string emoji = hp >= 90 ? "🟢" : hp >= 50 ? "🟡" : "🔴";
                healthTxt = $"\n{emoji} Saúde do disco: {hp}% ({disk.HealthSource})";
                if (!string.IsNullOrWhiteSpace(disk.HealthDetail))
                    healthTxt += $"\n   ├─ Problemas: {disk.HealthDetail}";
                if (hp < 90)
                    healthTxt += "\n   └─ Recomendado: backup dos dados importantes e teste de superfície antes de qualquer operação destrutiva.";
            }
            else
            {
                healthTxt = string.IsNullOrWhiteSpace(disk.Health) ? ""
                    : $"\n{(!disk.HealthIsBad ? "🟢" : "🔴")} Saúde do disco: {disk.Health}"
                      + (disk.HealthIsBad ? " — faça backup AGORA e rode um diagnóstico SMART antes de qualquer operação destrutiva neste disco." : " (SMART sem alertas)");
            }
            TxtDiskInfo.Text = $"{disk.Model} - {disk.SizeString} - {disk.PartitionStyle} - Interface: {disk.Interface}"
                             + (string.IsNullOrWhiteSpace(disk.MediaType) ? "" : $" - {disk.MediaType}")
                             + $" • {parts} partição(ões)"
                             + $" • {(double)unalloc / (1024.0 * 1024 * 1024):F1} GB não alocados"
                             + (disk.IsSystemDisk ? "  [DISCO DO SISTEMA — não use Excluir/Limpar]" : "")
                             + healthTxt;

            GridPartitions.ItemsSource = disk.Partitions;
            _selectedPartition = null;
            UpdateButtons();
            RenderPartitionBar(disk, null, null);
        }

        private void RenderPartitionBar(DiskInfoEx disk, PartitionInfoEx? activePart = null, PartitionInfoEx? targetPart = null)
        {
            try
            {
                if (PanelPartBar == null || disk == null) return;
                PanelPartBar.Children.Clear();
                PanelPartBar.ColumnDefinitions.Clear();

                foreach (var part in disk.Partitions)
                {
                    PanelPartBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)part.Size, GridUnitType.Star) });
                    int colIndex = PanelPartBar.ColumnDefinitions.Count - 1;

                    var partGrid = new Grid();
                    Grid.SetColumn(partGrid, colIndex);
                    PanelPartBar.Children.Add(partGrid);

                    Color baseColor = (Color)ColorConverter.ConvertFromString(part.BarColor);
                    var glassBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                    glassBrush.GradientStops.Add(new GradientStop(Color.FromArgb(200, baseColor.R, baseColor.G, baseColor.B), 0.0));
                    glassBrush.GradientStops.Add(new GradientStop(Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B), 0.4));
                    glassBrush.GradientStops.Add(new GradientStop(Color.FromArgb(180, baseColor.R, baseColor.G, baseColor.B), 1.0));

                    var partBorder = new Border
                    {
                        Background = glassBrush,
                        BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(colIndex == 0 ? 10 : 0, colIndex == disk.Partitions.Count - 1 ? 10 : 0, colIndex == disk.Partitions.Count - 1 ? 10 : 0, colIndex == 0 ? 10 : 0),
                        ToolTip = $"{part.DisplayName}\n{part.SizeString} | {part.FileSystem}"
                    };
                    partGrid.Children.Add(partBorder);

                    if (!part.IsUnallocated && part.Size > 0 && part.UsedPercent > 0)
                    {
                        var usedGrid = new Grid();
                        usedGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, part.UsedPercent), GridUnitType.Star) });
                        usedGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, part.FreePercent), GridUnitType.Star) });
                        var freeShadow = new Border { Background = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), CornerRadius = partBorder.CornerRadius };
                        Grid.SetColumn(freeShadow, 1);
                        usedGrid.Children.Add(freeShadow);
                        partBorder.Child = usedGrid;
                    }

                    if (part == activePart || part == targetPart || part == _selectedPartition)
                    {
                        var glowColor = (part == targetPart || (part == _selectedPartition && targetPart == null)) ? Color.FromRgb(255, 215, 0) : Color.FromRgb(255, 255, 255);
                        partBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = glowColor, BlurRadius = 25, ShadowDepth = 0, Opacity = 0.8 };
                        var glowOverlay = new Border { Background = new SolidColorBrush(Color.FromArgb(50, glowColor.R, glowColor.G, glowColor.B)), CornerRadius = partBorder.CornerRadius, IsHitTestVisible = false };
                        partGrid.Children.Add(glowOverlay);
                        (TryFindResource("GlowPulseStoryboard") as System.Windows.Media.Animation.Storyboard)?.Begin(glowOverlay);
                    }

                    if (part == activePart || part == targetPart)
                    {
                        var flowRect = new System.Windows.Shapes.Rectangle { Stroke = Brushes.White, StrokeThickness = 2.5, StrokeDashArray = new DoubleCollection { 4, 4 }, RadiusX = partBorder.CornerRadius.TopLeft, RadiusY = partBorder.CornerRadius.TopLeft, Opacity = 0.9, IsHitTestVisible = false };
                        partGrid.Children.Add(flowRect);
                        string sbName = (targetPart == null && activePart != null) ? "MarchingAntsLeftStoryboard" : "MarchingAntsRightStoryboard";
                        (TryFindResource(sbName) as System.Windows.Media.Animation.Storyboard)?.Begin(flowRect);
                    }

                    var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                    double diskShare = (double)part.Size / disk.Size;
                    if (diskShare > 0.04)
                    {
                        stack.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(part.DriveLetter) ? part.Label : $"{part.DriveLetter} {part.Label}", Foreground = IsDarkColor(part.BarColor) ? Brushes.White : Brushes.Black, FontSize = 11, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 180 });
                        if (diskShare > 0.08) stack.Children.Add(new TextBlock { Text = part.SizeString, Foreground = IsDarkColor(part.BarColor) ? Brushes.White : Brushes.Black, FontSize = 9, Opacity = 0.8, HorizontalAlignment = HorizontalAlignment.Center });
                    }
                    else if (diskShare > 0.015)
                    {
                        stack.Children.Add(new TextBlock { Text = !string.IsNullOrEmpty(part.DriveLetter) ? part.DriveLetter : "?", Foreground = IsDarkColor(part.BarColor) ? Brushes.White : Brushes.Black, FontSize = 9, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
                    }
                    var overlayGrid = new Grid { IsHitTestVisible = false };
                    overlayGrid.Children.Add(stack);
                    Grid.SetColumn(overlayGrid, colIndex);
                    PanelPartBar.Children.Add(overlayGrid);

                    partBorder.Cursor = Cursors.Hand;
                    partBorder.MouseDown += (s, e) => { _selectedPartition = part; GridPartitions.SelectedItem = part; UpdateButtons(); };
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Render Error: {ex.Message}"); }
        }

        private bool IsDarkColor(string hex)
        {
            try {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                double lum = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
                return lum < 0.5;
            } catch { Logger.LogWarning("Unknown", "Exception suppressed"); return true; }
        }

        private void GridPartitions_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedPartition = GridPartitions.SelectedItem as PartitionInfoEx;
            UpdateButtons();
            if (CmbDisk.SelectedIndex >= 0) RenderPartitionBar(_disks[CmbDisk.SelectedIndex], null, _selectedPartition);
            CheckDirtyBitAsync(_selectedPartition);
        }

        /// <summary>
        /// Checa o dirty bit do volume selecionado (fsutil) e acrescenta o resultado à linha
        /// de info. Antes o Status de toda partição era "Saudável" HARDCODED — nunca dizia
        /// nada real. Volume sujo = Windows detectou inconsistência; chkdsk é recomendado.
        /// </summary>
        private async void CheckDirtyBitAsync(PartitionInfoEx? part)
        {
            if (part == null || part.IsUnallocated || string.IsNullOrEmpty(part.DriveLetter)) return;
            bool? dirty = await PartitionManager.IsVolumeDirtyAsync(part.DriveLetter);
            // O usuário pode ter trocado de seleção enquanto o fsutil rodava
            if (dirty == null || part != _selectedPartition || !IsLoaded || _pageCleanedUp) return;
            if (dirty == true)
            {
                TxtDiskInfo.Text += $"\n⚠️ Volume {part.DriveLetter} está SUJO (dirty bit marcado) — rode 🛡️ VERIFICAR ERROS para reparar.";
            }
        }

        private void UpdateButtons()
        {
            if (BtnExperimentalMft != null) BtnExperimentalMft.IsEnabled = false;
            if (CmbDisk == null || CmbDisk.SelectedIndex < 0 || _disks == null || CmbDisk.SelectedIndex >= _disks.Count) return;
            var disk = _disks[CmbDisk.SelectedIndex];
            bool hasSel = _selectedPartition != null;
            bool isUnallocated = hasSel && _selectedPartition!.IsUnallocated;
            bool isProtected = hasSel && _selectedPartition!.IsProtected;

            BtnFormat.IsEnabled = hasSel && !isProtected; 
            BtnResize.IsEnabled = hasSel && !isUnallocated;
            BtnExtend.IsEnabled = hasSel && !isUnallocated;
            BtnDelete.IsEnabled = hasSel && !isProtected && !isUnallocated;
            BtnAssignLetter.IsEnabled = hasSel && !isUnallocated;
            BtnRename.IsEnabled = hasSel && !isUnallocated && !string.IsNullOrEmpty(_selectedPartition?.DriveLetter);
            BtnCheckFS.IsEnabled = hasSel && !isUnallocated && !string.IsNullOrEmpty(_selectedPartition?.FileSystem);
            BtnMove.IsEnabled = hasSel && !isUnallocated;
            if (BtnExperimentalMft != null)
                BtnExperimentalMft.IsEnabled = hasSel && !isUnallocated &&
                    string.Equals(_selectedPartition!.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(_selectedPartition.DriveLetter) &&
                    !disk.HealthIsBad;

            BtnSetActive.Visibility = disk.PartitionStyle == "MBR" ? Visibility.Visible : Visibility.Collapsed;
            BtnSetActive.IsEnabled = hasSel && !isUnallocated;
            BtnFormat.Content = isUnallocated ? "➕ Criar" : "🔄 Formatar";
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingDisks) return; // single-flight: evita WMI/IOCTL storm de cliques rápidos
            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Carregando Discos", "Partitions");

            try
            {
                _isUpdatingDisks = true;
                await LoadDisksAsync();
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, true, "Discos carregados com sucesso");
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isUpdatingDisks = false;
            }
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            mw?.NavigateToPage(PageType.AdvancedTools);
        }

        private void StartCriticalOperation()
        {
            _isCriticalOperationInProgress = true;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw != null)
            {
                mw.IsNavigationLocked = true;
                mw.ShowSuccess("AVISO CRÍTICO", "OPERAÇÃO DE DISCO EM CURSO.\nNAVEGAÇÃO BLOQUEADA PARA SUA SEGURANÇA.");
            }
        }

        private void EndCriticalOperation()
        {
            _isCriticalOperationInProgress = false;
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw != null)
            {
                mw.IsNavigationLocked = false;
            }
        }

        private async void RealTimeMonitorTimer_Tick(object? sender, EventArgs e)
        {
            if (_pageCleanedUp || ChkAutoRefresh?.IsChecked != true || _isCriticalOperationInProgress || _isUpdatingDisks) return;
            var disks = _disks;
            int index = CmbDisk?.SelectedIndex ?? -1;
            if (disks == null || index < 0 || index >= disks.Count) return;
            var selectedDisk = disks[index];
            var selectedPartition = _selectedPartition;
            var cts = new CancellationTokenSource();
            _autoRefreshCts = cts;
            var token = cts.Token;
            _isUpdatingDisks = true;
            try
            {
                // RefreshUsage consulta informações dos volumes e pode fazer I/O.
                // Executar no worker evita bloquear a thread WPF a cada tick do timer.
                await _usageRefreshGate.WaitAsync(token);
                try
                {
                    await Task.Run(() =>
                    {
                        foreach (var partition in selectedDisk.Partitions)
                        {
                            token.ThrowIfCancellationRequested();
                            PartitionManager.RefreshUsage(partition);
                        }
                    }, token);
                }
                finally
                {
                    _usageRefreshGate.Release();
                }
                token.ThrowIfCancellationRequested();
                if (!IsLoaded || _pageCleanedUp || !ReferenceEquals(_disks, disks)) return;
                RenderPartitionBar(selectedDisk, null, selectedPartition);
                GridPartitions?.Items.Refresh();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Erro timer: {ex.Message}"); }
            finally
            {
                if (ReferenceEquals(_autoRefreshCts, cts)) _autoRefreshCts = null;
                cts.Dispose();
                _isUpdatingDisks = false;
            }
        }

        private void ChkAutoRefresh_CheckedChanged(object sender, RoutedEventArgs e)
        {
            if (ChkAutoRefresh?.IsChecked == true) _realTimeMonitorTimer?.Start();
            else _realTimeMonitorTimer?.Stop();
        }

        private void SetActionBusy(bool busy, string title = "PROCESSANDO", string desc = "Aguarde...", PartitionInfoEx? active = null, PartitionInfoEx? target = null)
        {
            Dispatcher.Invoke(() =>
            {
                if (OverlayAction == null) return;
                OverlayAction.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                if (busy) { TxtOpTitle.Text = title; TxtOpDesc.Text = desc; PanelProgress.Visibility = Visibility.Visible; PanelOpFooter.Visibility = Visibility.Collapsed; StartUsageMonitor(active, target); }
                else StopUsageMonitor();
            });
            SetGearSpin(busy);
        }

        /// <summary>Liga/desliga a rotação do engrenagem ⚙️ do overlay (economiza CPU quando fechado).</summary>
        private void SetGearSpin(bool running)
        {
            try
            {
                if (RotationTransform is not System.Windows.Media.RotateTransform rt) return;
                if (running)
                {
                    var spin = new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(2000)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
                    rt.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, spin, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
                }
                else
                {
                    rt.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                    rt.Angle = 0;
                }
            }
            catch { }
        }

        private bool _isMonitoringUsage = false;
        private CancellationTokenSource? _usageMonitorCts;

        private async Task StartUsageMonitor(PartitionInfoEx? active, PartitionInfoEx? target)
        {
            if (_isMonitoringUsage) return;
            _isMonitoringUsage = true;


            // sem esperar os 3 segundos do Task.Delay. Evita NullReferenceException quando
            // _disks é nulificado pelo Cleanup() enquanto o loop ainda está rodando.
            var cts = new CancellationTokenSource();
            _usageMonitorCts = cts;
            var token = cts.Token;

            Dispatcher.Invoke(() => BdrLiveBadge.Visibility = Visibility.Visible);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(3000, token);
                    if (token.IsCancellationRequested) break;
                    await _usageRefreshGate.WaitAsync(token);
                    try
                    {
                        await Task.Run(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            if (active != null) PartitionManager.RefreshUsage(active);
                            token.ThrowIfCancellationRequested();
                            if (target != null) PartitionManager.RefreshUsage(target);
                        }, token);
                    }
                    finally
                    {
                        _usageRefreshGate.Release();
                    }
                    token.ThrowIfCancellationRequested();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (IsLoaded && !_pageCleanedUp && CmbDisk != null && CmbDisk.SelectedIndex >= 0 && _disks != null && CmbDisk.SelectedIndex < _disks.Count)
                            RenderPartitionBar(_disks[CmbDisk.SelectedIndex], active, target);
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelamento esperado — não fazer nada
            }
            finally
            {
                if (ReferenceEquals(_usageMonitorCts, cts))
                {
                    _usageMonitorCts = null;
                    _isMonitoringUsage = false;
                }
                cts.Dispose();
            }
        }

        private void StopUsageMonitor()
        {
            var cts = _usageMonitorCts;
            _usageMonitorCts = null;
            cts?.Cancel();
            _isMonitoringUsage = false;
            Dispatcher.Invoke(() => BdrLiveBadge.Visibility = Visibility.Collapsed);
        }

        private void UpdateProgress(double pct, string? status = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                // Callbacks de progresso vêm de operações de disco em workers. Enfileirar
                // a atualização evita bloquear o worker esperando a thread da interface.
                Dispatcher.BeginInvoke(new Action(() => UpdateProgress(pct, status)));
                return;
            }
            if (ProgOp == null) return;
            if (pct >= 0) { ProgOp.IsIndeterminate = false; ProgOp.Value = pct; }
            if (status != null) { TxtOpStatus.Text = status; TxtStatusBar.Text = status; }
        }

        private async Task<bool> ShowConfirm(string title, string msg)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw != null) return await mw.ShowConfirmationDialog(msg);
            return MessageBox.Show(msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }

        private void ShowSuccess(string t, string m) { var mw = Application.Current.MainWindow as MainWindow; if (mw != null) mw.ShowSuccess(t, m); else MessageBox.Show(m, t, MessageBoxButton.OK, MessageBoxImage.Information); }
        private void ShowError(string t, string m) { var mw = Application.Current.MainWindow as MainWindow; if (mw != null) mw.ShowError(t, m); else MessageBox.Show(m, t, MessageBoxButton.OK, MessageBoxImage.Error); }

        /// <summary>
        /// Erro de operação com CAUSA REAL: usa o LastError do PartitionManager (que explica
        /// espaço não contíguo, limite de redução, BitLocker, VDS...) e cai no texto genérico
        /// apenas quando o Core nãoiebenha nada. Antes o usuário só via "Não foi possível".
        /// </summary>
        private void ShowOpError(string fallback)
        {
            string detail = PartitionManager.LastError;
            ShowError("Operação não concluída", string.IsNullOrWhiteSpace(detail) ? fallback : detail);
        }

        /// <summary>Junta linhas de diagnóstico (bloqueios/avisos) em texto para overlay ou toast.</summary>
        private static string JoinLines(IEnumerable<string> lines) => string.Join("\n", lines.Select(l => "• " + l.Trim()));

        private async Task<string?> ShowInputOverlay(string title, string msg, string def = "")
        {
            Dispatcher.Invoke(() => {
                TxtInputTitle.Text = title; TxtInputMessage.Text = msg; TxtInputField.Text = def;
                OverlayInput.Visibility = Visibility.Visible; TxtInputField.Focus();
            });
            _inputCompletionSource = new TaskCompletionSource<string?>();
            return await _inputCompletionSource.Task;
        }

        private async void BtnFormat_Click(object sender, RoutedEventArgs e)
        {
            string? taskId = null;
            try
            {
                if (_selectedPartition == null) return;
                StartCriticalOperation();
                if (_selectedPartition.IsUnallocated)
                {
                    string? input = await ShowInputOverlay("CRIAR PARTIÇÃO", "Digite o tamanho em MB (deixe vazio para usar tudo):", "");
                    int sizeMb = 0;
                    if (input == null) { EndCriticalOperation(); return; }
                    if (!string.IsNullOrEmpty(input) && !int.TryParse(input, out sizeMb)) { ShowError("Valor Inválido", "Digite um número válido."); EndCriticalOperation(); return; }
                    SetActionBusy(true, "Criando Partição...", target: _selectedPartition);

                    taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Criando Partição", "Partitions");

                    bool ok = await PartitionManager.CreatePartition(_selectedPartition.DiskIndex, sizeMb, "ntfs", "Novo Volume");
                    SetActionBusy(false);

                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, ok, ok ? "Partição criada com sucesso" : "Falha ao criar partição");

                    if (ok) ShowSuccess("Sucesso", "Partição criada.");
                    else ShowOpError("Não foi possível criar a partição.");
                }
                else
                {
                    if (!await ShowConfirm("FORMATAR", $"⚠️ TODOS OS DADOS em {_selectedPartition.DriveLetter} serão APAGADOS.\nContinuar?")) { EndCriticalOperation(); return; }
                    SetActionBusy(true, "Formatando...");

                    taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Formatando {_selectedPartition.DriveLetter}", "Partitions");

                    bool ok = await PartitionManager.FormatPartition(_selectedPartition.DiskIndex, _selectedPartition.Index, _selectedPartition.DriveLetter, "ntfs", _selectedPartition.Label);
                    SetActionBusy(false);

                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, ok, ok ? "Partição formatada com sucesso" : "Falha ao formatar partição");

                    if (ok) ShowSuccess("Formatada", "A partição foi limpa.");
                    else ShowOpError("Não foi possível formatar a partição.");
                }
                LoadDisks();
            }
            catch (Exception ex)
            {
                SetActionBusy(false);
                ShowError("Erro", ex.Message);
                if (taskId != null) Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally { EndCriticalOperation(); }
        }

        private void BtnResize_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null) return;
            if (string.IsNullOrEmpty(_selectedPartition.DriveLetter))
            {
                ShowError("Sem letra", $"{(_selectedPartition.Label ?? "Esta partição")} não tem letra de unidade. Atribua uma letra antes de reduzir.");
                return;
            }

            // Diagnóstico ANTES: pagefile/hiberfil/BitLocker são as causas reais de "reduz só X MB".
            var (blockers, _) = PartitionManager.GetResizeDiagnostics(_selectedPartition, forExtend: false);
            if (blockers.Count > 0) { ShowError("Não é possível reduzir", JoinLines(blockers)); return; }

            // O Hop reduz offline; não usamos o limite do Storage API do Windows.
            // Reservamos 512 MB do espaço livre para metadados e margem operacional do NTFS.
            long freeMb = (long)(_selectedPartition.FreeSpace / (1024 * 1024));
            _maxShrinkMb = Math.Max(0, freeMb - 512);
            TxtShrinkTitle.Text = $"REDUZIR VOLUME [{_selectedPartition.DriveLetter}]";
            TxtMaxShrinkInfo.Text = $"Máximo estimado Hop (reserva de 512 MB): {_maxShrinkMb} MB";
            TxtShrinkMb.Text = (_maxShrinkMb / 2).ToString();

            TxtShrinkWarning.Visibility = Visibility.Visible;
            TxtShrinkWarning.Text = "O Hop trabalha fora do Windows. Pagefile, hibernação e pontos de restauração são preservados; não é necessário desativá-los.";

            OverlayShrink.Visibility = Visibility.Visible;
            TxtShrinkMb.Focus();
        }

        private async void BtnConfirmShrink_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedPartition;
            if (selected == null) { ShowError("Inválido", "Selecione uma partição antes de continuar."); return; }
            if (!int.TryParse(TxtShrinkMb.Text, out int shrinkMb) || shrinkMb <= 0) { ShowError("Inválido", "Digite um valor positivo em MB."); return; }
            OverlayShrink.Visibility = Visibility.Collapsed;

            var confirmHop = MessageBox.Show(
                $"REDUÇÃO OFFLINE NTFS — HOP\n\n" +
                $"Alvo: {selected.DriveLetter}:\\\nRedução solicitada: {shrinkMb:N0} MB\n\n" +
                "O KitLugia usará o Linux mínimo integrado para realocar os arquivos NTFS fora do Windows. " +
                "O processo cria uma entrada UEFI temporária e reinicia uma vez. " +
                "Não desativa hibernação, não altera pagefile e não remove snapshots/pontos de restauração.\n\n" +
                "Requisitos: UEFI, GPT, NTFS totalmente descriptografado e alimentação estável. " +
                "Faça backup antes de continuar e não desligue o PC durante o processo.\n\nDeseja continuar?",
                "Redução offline — Hop", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirmHop != MessageBoxResult.Yes) return;

            StartCriticalOperation();
            SetActionBusy(true, "Preparando redução offline Hop...", active: selected);
            string hopTaskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Redução Hop {selected.DriveLetter}", "Partitions");
            try
            {
                var (ok, message) = await HopOfflineShrinkManager.PrepareAsync(
                    selected.DriveLetter, shrinkMb, UpdateProgress);
                Services.BackgroundTaskTracker.Instance.CompleteTask(hopTaskId, ok, message);
                if (ok) ShowSuccess("Redução Hop preparada", message);
                else ShowError("Não foi possível preparar a redução Hop", message);
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(hopTaskId, false, ex.Message);
                ShowError("Falha na redução Hop", ex.Message);
            }
            finally
            {
                SetActionBusy(false);
                EndCriticalOperation();
                LoadDisks();
            }
        }

        private void BtnOpenWinpeTools_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current.MainWindow is MainWindow mainWindow)
                mainWindow.NavigateToPage(PageType.WinpeTools);
        }

        private async void BtnExperimentalMft_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedPartition;
            if (selected == null || selected.IsUnallocated ||
                !string.Equals(selected.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(selected.DriveLetter))
            {
                ShowError("Alvo inválido", "Selecione uma partição NTFS montada com letra de unidade.");
                return;
            }

            var disk = _disks?.FirstOrDefault(d => d.Index == selected.DiskIndex);
            if (disk == null || disk.HealthIsBad)
            {
                ShowError("Experimento bloqueado", disk == null
                    ? "Não foi possível confirmar o disco físico da partição."
                    : $"O disco reporta saúde '{disk.Health}'. Não é seguro tentar movimentar metadados NTFS.");
                return;
            }

            char drive = char.ToUpperInvariant(selected.DriveLetter.TrimEnd(':')[0]);
            string target = $"{drive}: (Disco {selected.DiskIndex}, partição {selected.Index})";
            var first = MessageBox.Show(
                $"⚠️ EXPERIMENTO DE ALTO RISCO\n\nAlvo: {target}\n\n" +
                "O KitLugia tentará mover clusters de $MFT::$BITMAP com o Windows em execução. " +
                "Uma falha, travamento ou desligamento pode corromper o NTFS, deixar a unidade inacessível " +
                "ou causar perda de dados. Não há rollback seguro e o método não garante aumentar o limite de redução.\n\n" +
                "Use SOMENTE em VM descartável com snapshot restaurável e backup integral. Não execute no disco de produção.\n\nDeseja continuar?",
                "⚠️ Movimento experimental de metadados NTFS", MessageBoxButton.YesNo, MessageBoxImage.Error, MessageBoxResult.No);
            if (first != MessageBoxResult.Yes) return;

            string? typed = await ShowInputOverlay(
                "CONFIRMAÇÃO DE ALTO RISCO",
                $"Para confirmar que selecionou {target} e aceita o risco de perda de dados, digite exatamente:\n\nMOVER {drive}:",
                "");
            if (!string.Equals(typed?.Trim(), $"MOVER {drive}:", StringComparison.OrdinalIgnoreCase))
            {
                ShowError("Experimento cancelado", "A confirmação digitada não corresponde ao volume selecionado.");
                return;
            }

            StartCriticalOperation();
            SetActionBusy(true, $"Movendo $MFT::$BITMAP em {drive}: — não interrompa...", active: selected);
            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Experimento $MFT {drive}:", "Partitions");
            try
            {
                var result = await Task.Run(() =>
                {
                    long moved = NtfsMover.MoveDown(drive.ToString(), "$Mft::$BITMAP", 0.5, 900);
                    return (Moved: moved, Failure: NtfsMover.LastFailure);
                });
                string message = $"Experimento em {target} concluído.\nClusters movidos: {result.Moved:N0}\n" +
                    $"Detalhes/recusas: {(string.IsNullOrWhiteSpace(result.Failure) ? "nenhuma informada" : result.Failure)}\n\n" +
                    "O método não remove VSS intencionalmente. Porém, uma corrupção do NTFS pode tornar arquivos e pontos de restauração inacessíveis. " +
                    "O número de clusters movidos não garante que o limite de redução aumentou.";
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, true, message);
                ShowSuccess("Experimento $MFT finalizado", message);
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                ShowError("Falha no experimento $MFT", ex.Message);
            }
            finally
            {
                SetActionBusy(false);
                EndCriticalOperation();
                LoadDisks();
            }
        }
        private void BtnShrinkPercent_Click(object sender, RoutedEventArgs e) { if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int percent)) { long targetMb = (_maxShrinkMb * percent) / 100; TxtShrinkMb.Text = targetMb.ToString(); } }
        private void BtnShrinkMax_Click(object sender, RoutedEventArgs e) => TxtShrinkMb.Text = _maxShrinkMb.ToString();
        private void BtnCancelShrink_Click(object sender, RoutedEventArgs e) => OverlayShrink.Visibility = Visibility.Collapsed;private void BtnExtend_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null) return;
            if (string.IsNullOrEmpty(_selectedPartition.DriveLetter))
            {
                ShowError("Sem letra", $"{(_selectedPartition.Label ?? "Esta partição")} não tem letra de unidade — atribua uma letra antes de estender.");
                return;
            }

            var disk = _disks.FirstOrDefault(d => d.Index == _selectedPartition.DiskIndex);
            if (disk == null) return;

            // Diagnóstico ANTES: é aqui que se descobre o motivo real de "estender falhou"
            // (FAT32, espaço não contíguo, limite MBR 2 TB...).
            var (blockers, warnings) = PartitionManager.GetResizeDiagnostics(_selectedPartition, forExtend: true);
            if (blockers.Count > 0) { ShowError("Não é possível estender", JoinLines(blockers)); return; }

            var parts = disk.Partitions.OrderBy(p => p.StartingOffset).ToList();
            int myIdx = parts.IndexOf(_selectedPartition);

            _maxExtendMb = 0;
            _neighborPartition = null;
            _maxNeighborMb = 0;

            RadioUnallocatedRight.IsEnabled = false;
            RadioNeighborRight.IsEnabled = false;
            ChkMergeMode.Visibility = Visibility.Collapsed;
            ChkMergeMode.IsChecked = false;
            TxtExtendWarning.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (warnings.Count > 0) TxtExtendWarning.Text = "⚠️ " + JoinLines(warnings);
            TxtExtendMb.Text = "0";

            if (myIdx >= 0 && myIdx < parts.Count - 1)
            {
                var next = parts[myIdx + 1];
                if (next.IsUnallocated)
                {
                    _maxExtendMb = (long)(next.Size / (1024 * 1024));
                    RadioUnallocatedRight.Content = $"Espaço Não Alocado ({next.SizeString})";
                    RadioUnallocatedRight.IsEnabled = true;
                    RadioUnallocatedRight.IsChecked = true;
                    TxtExtendMb.Text = _maxExtendMb.ToString();
                }
                else
                {
                    _neighborPartition = next;
                    _maxNeighborMb = (long)Math.Max(1, (next.Size / (1024 * 1024)));
                    RadioNeighborRight.Content = $"Vizinha ({next.DriveLetter} {next.Label})";
                    RadioNeighborRight.IsEnabled = true;

                    if (!RadioUnallocatedRight.IsEnabled)
                    {
                        RadioNeighborRight.IsChecked = true;
                        TxtExtendMb.Text = _maxNeighborMb.ToString();
                    }

                    // Mesclar é DESTRUTIVO (copia tudo da vizinha para cá): fica opt-in.
                    ChkMergeMode.Visibility = Visibility.Visible;
                    ChkMergeMode.IsChecked = false;

                    if (!string.IsNullOrEmpty(next.DriveLetter))
                    {
                        _ = Task.Run(async () =>
                        {
                            long realMax = await PartitionManager.GetMaxShrinkMb(next.DriveLetter);
                            Dispatcher.Invoke(() =>
                            {
                                // Em modo merge (DISM) a vizinha inteira é movida — não usa o shrink máximo.
                                if (_neighborPartition == next && ChkMergeMode.IsChecked != true)
                                    _maxNeighborMb = realMax;
                            });
                        });
                    }
                }
            }

            if (!RadioUnallocatedRight.IsEnabled && !RadioNeighborRight.IsEnabled)
            {
                ShowError("Indisponível", "Não há espaço livre contíguo à direita.\n\n" +
                    "O Windows só estende uma partição para o lado DIREITO. Se o espaço não alocado estiver no meio " +
                    "ou à esquerda, é preciso mexer antes na partição que está entre as duas.");
                return;
            }

            OverlayExtend.Visibility = Visibility.Visible;

            // Máximo real pela Storage API (instantâneo): agrupa blocos não alocados contíguos
            // que a barra pode mostrar como entradas separadas.
            string letter = _selectedPartition.DriveLetter;
            _ = Task.Run(async () =>
            {
                long realMax = await PartitionManager.GetMaxExtendMb(letter);
                Dispatcher.Invoke(() =>
                {
                    if (RadioUnallocatedRight.IsChecked == true && realMax > _maxExtendMb)
                    {
                        _maxExtendMb = realMax;
                        TxtExtendMb.Text = realMax.ToString();
                    }
                });
            });
        }


        private async void BtnConfirmExtend_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedPartition;
            if (selected == null) { ShowError("Inválido", "Selecione uma partição antes de continuar."); return; }
            var neighbor = _neighborPartition;
            if (neighbor == null && RadioNeighborRight.IsChecked == true) { ShowError("Inválido", "Selecione uma partição vizinha."); return; }
            if (!int.TryParse(TxtExtendMb?.Text, out int extendMb) || extendMb <= 0) return;
            OverlayExtend.Visibility = Visibility.Collapsed;
            StartCriticalOperation();
            string? taskId = null;
            try {
                if (RadioUnallocatedRight.IsChecked == true)
                {
                    SetActionBusy(true, "Estendendo volume...", target: _selectedPartition);

                    taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Estendendo {selected.DriveLetter}", "Partitions");

                    // Escada do Core: Storage API -> IOCTL nativo -> diskpart (com verificação real).
                    // Task.Run OBRIGATÓRIO (03/10/2026): ExtendPartition é async, mas o caminho
                    // rápido (Storage API via WMI: GetPartitionSizeLimits + ResizeStoragePartition)
                    // roda 100% SÍNCRONO antes do primeiro await. Chamado direto do handler ele
                    // executava inteiro na thread de UI -> [UI-FREEZE] de ~5,5 s e janela "Nao
                    // Respondendo". UpdateProgress ja e thread-safe (faz Dispatcher.Invoke).
                    bool ok = await Task.Run(() => PartitionManager.ExtendPartition(
                        selected.DriveLetter, extendMb, UpdateProgress,
                        selected.DiskIndex, selected.Index));

                    if (!ok)
                    {
                        UpdateProgress(-1, "Extensão nativa recusou. Tentando modo atômico (wimlib: snapshot + recria)...");
                        ok = await Task.Run(() => PartitionManager.AtomicExtendDISM(
                            selected.DiskIndex, selected.Index,
                            selected.DriveLetter, UpdateProgress));
                    }

                    SetActionBusy(false);

                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, ok, ok ? "Volume estendido com sucesso" : "Falha ao estender volume");

                    if (ok) ShowSuccess("Sucesso", "Volume estendido com sucesso.");
                    else ShowOpError($"Não foi possível estender {selected.DriveLetter}:.");
                }
                else if (RadioNeighborRight.IsChecked == true && neighbor != null)
                {
                    if (ChkMergeMode.IsChecked == true)
                    {
                        if (!await ShowConfirm("MESCLAR VIZINHA",
                            $"A partição {neighbor.DriveLetter} será EXCLUÍDA e o conteúdo dela copiado para " +
                            $"{selected.DriveLetter}:\\Arquivos_Mesclados.\n\n" +
                            "A Engine Atômica ignora o limite de redução do Windows, mas é mais lenta (imagem WIM temporária).\n" +
                            $"Deseja continuar?")) { EndCriticalOperation(); return; }

                        SetActionBusy(true, "Mesclando (Engine Atômica)...", active: neighbor, target: selected);

                        taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Mesclando {neighbor.DriveLetter}", "Partitions");

                        bool mergeOk = await Task.Run(() => PartitionManager.AtomicMergeDISM(
                            neighbor.DiskIndex, neighbor.Index,
                            neighbor.DriveLetter, selected.DriveLetter, UpdateProgress));

                        SetActionBusy(false);

                        Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, mergeOk, mergeOk ? "Mesclagem concluída com sucesso" : "Falha na mesclagem");

                        if (mergeOk) ShowSuccess("Sucesso", "Mesclagem concluída com sucesso!");
                        else ShowOpError("Falha na mesclagem atômica. Os dados podem estar em uso severo.");
                    }
                    else
                    {
                        SetActionBusy(true, "Transferindo Espaço...", active: neighbor);

                        taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Transferindo Espaço", "Partitions");

                        if (await Task.Run(() => PartitionManager.ShrinkPartition(neighbor.DiskIndex, neighbor.Index, neighbor.DriveLetter, extendMb, UpdateProgress)))
                        {
                            bool extOk = await Task.Run(() => PartitionManager.ExtendPartition(
                                selected.DriveLetter, extendMb, UpdateProgress,
                                selected.DiskIndex, selected.Index));
                            SetActionBusy(false);

                            Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, extOk, extOk ? "Espaço transferido com sucesso" : "Falha ao estender partição principal");

                            if (extOk) ShowSuccess("Sucesso", "Espaço transferido entre partições.");
                            else ShowOpError("A partição vizinha foi reduzida, mas a principal não estendeu até o fim.");
                        }
                        else
                        {
                    UpdateProgress(-1, "A vizinha não pode ser reduzida além do limite do Windows. Selecione a partição e use a redução offline Hop.");
                            SetActionBusy(false);

                            Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, "Falha ao transferir espaço");

                            ShowOpError($"Não foi possível reduzir {neighbor.DriveLetter} em {extendMb} MB.");
                        }
                    }
                }
                LoadDisks();
            }
            catch (Exception ex)
            {
                SetActionBusy(false);
                ShowError("Erro", ex.Message);
                if (taskId != null) Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally {
                EndCriticalOperation();
            }
        }

        private void BtnExtendPercent_Click(object sender, RoutedEventArgs e) { if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int percent)) { long max = RadioUnallocatedRight.IsChecked == true ? _maxExtendMb : _maxNeighborMb; TxtExtendMb.Text = ((max * percent) / 100).ToString(); } }
        private void BtnExtendMax_Click(object sender, RoutedEventArgs e) => TxtExtendMb.Text = (RadioUnallocatedRight.IsChecked == true ? _maxExtendMb : _maxNeighborMb).ToString();
        private void BtnCancelExtend_Click(object sender, RoutedEventArgs e) => OverlayExtend.Visibility = Visibility.Collapsed;

        private async void BtnMove_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null || !await ShowConfirm("MOVER", "Mover partição via Imaging?")) return;
            SetActionBusy(true, "Movendo...", active: _selectedPartition);
            try
            {
                bool ok = await PartitionManager.MovePartition(_selectedPartition.DiskIndex, _selectedPartition.Index, _selectedPartition.DriveLetter, UpdateProgress);
                SetActionBusy(false);
                if (ok) ShowSuccess("Sucesso", "Movida.");
                else ShowOpError("Falha ao mover a partição (veja o log do terminal: [MOVE] nn.Falha).");
                LoadDisks();
            }
            catch (Exception ex)
            {
                SetActionBusy(false);
                ShowError("Erro", ex.Message);
            }
        }

        private async void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null || !await ShowConfirm("DELETAR", "Confirmar exclusão?")) return;
            SetActionBusy(true, "Deletando...");
            try
            {
                bool ok = await PartitionManager.DeletePartition(_selectedPartition.DiskIndex, _selectedPartition.Index, _selectedPartition.DriveLetter);
                if (ok) ShowSuccess("Removida", "Partição deletada.");
                else ShowOpError("Falha ao deletar partição.");
            }
            catch (Exception ex)
            {
                ShowError("Erro", ex.Message);
            }
            finally
            {
                SetActionBusy(false); // garante overlay fechado mesmo se diskpart explodir
                LoadDisks();
            }
        }

        private async void BtnAssignLetter_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null) return;
            string? l = await ShowInputOverlay("LETRA", "Nova letra:", "");
            if (string.IsNullOrEmpty(l)) return;
            l = l.Trim().ToUpperInvariant().Replace(":", "");
            if (l.Length != 1 || l[0] < 'A' || l[0] > 'Z') { ShowError("Letra Inválida", "Digite uma única letra de A a Z."); return; }
            if (l == "C") { ShowError("Protegido", "C: é a partição do sistema. Não é possível reatribuí-la."); return; }
            var selected = _selectedPartition;
            if (selected == null) return;
            SetActionBusy(true, "Alterando...");
            bool ok = await PartitionManager.ChangeDriveLetter(selected.DriveLetter, l, selected.DiskIndex, selected.Index);
            SetActionBusy(false);
            if (ok) ShowSuccess("Sucesso", $"Letra alterada para {l}:.");
            else ShowOpError($"Não foi possível alterar a letra de {_selectedPartition?.DriveLetter}.");
            LoadDisks();
        }

        private async void BtnRename_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedPartition;
            if (selected == null || string.IsNullOrEmpty(selected.DriveLetter)) return;
            string? newName = await ShowInputOverlay("RENOMEAR VOLUME", $"Novo nome do volume {selected.DriveLetter}:", selected.Label);
            if (string.IsNullOrWhiteSpace(newName)) return;
            newName = newName.Trim();
            if (newName.Length > 32) { ShowError("Nome Muito Longo", "O rótulo do volume aceita no máximo 32 caracteres."); return; }
            SetActionBusy(true, "Renomeando...");
            bool ok = await PartitionManager.SetVolumeLabelAsync(selected.DriveLetter, newName);
            SetActionBusy(false);
            if (ok) { ShowSuccess("Sucesso", $"Volume {selected.DriveLetter} renomeado para '{newName}'."); LoadDisks(); }
            else ShowOpError($"Não foi possível renomear {selected.DriveLetter}.");
        }

        private async void BtnCheckFS_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null) return;
            SetActionBusy(true, "Verificando...");
            var (success, output) = await PartitionManager.CheckFileSystem(_selectedPartition.DriveLetter);
            TxtOpTitle.Text = success ? "OK" : "ERROS"; TxtOpDesc.Text = "Resultado:"; TxtOpStatus.Text = output;
            PanelProgress.Visibility = Visibility.Collapsed; PanelOpFooter.Visibility = Visibility.Visible;
        }

        private async void BtnSetActive_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedPartition == null || !await ShowConfirm("ATIVAR", "Marcar como ativa?")) return;
            SetActionBusy(true, "Ativando...");
            await PartitionManager.SetActivePartition(_selectedPartition.DiskIndex, _selectedPartition.Index);
            SetActionBusy(false); LoadDisks();
        }

        private async void BtnCleanDisk_Click(object sender, RoutedEventArgs e)
        {
            if (CmbDisk?.SelectedIndex < 0) return;
            if (!await ShowConfirm("LIMPAR DISCO", "APAGAR TUDO?")) return;
            SetActionBusy(true, "Limpando...");
            try
            {
                var disks = _disks;
                int index = CmbDisk?.SelectedIndex ?? -1;
                if (disks == null || index < 0 || index >= disks.Count) return;
                bool ok = await PartitionManager.CleanDisk(disks[index].Index);
                if (ok) ShowSuccess("Limpo", "Disco limpo com sucesso.");
                else ShowError("Erro", "Falha ao limpar o disco.");
            }
            catch (Exception ex)
            {
                ShowError("Erro", ex.Message);
            }
            finally
            {
                SetActionBusy(false); // nunca deixa overlay preso
                LoadDisks();
            }
        }

        private async void BtnConvert_Click(object sender, RoutedEventArgs e)
        {
            var disks = _disks;
            int index = CmbDisk?.SelectedIndex ?? -1;
            if (disks == null || index < 0 || index >= disks.Count) return;
            string t = disks[index].PartitionStyle == "GPT" ? "MBR" : "GPT";
            if (!await ShowConfirm("CONVERTER", $"Converter para {t}?")) return;
            SetActionBusy(true, "Convertendo...");
            try
            {
                await PartitionManager.ConvertDiskStyle(disks[index].Index, t);
            }
            catch (Exception ex)
            {
                ShowError("Erro", ex.Message);
            }
            finally
            {
                SetActionBusy(false);
                LoadDisks();
            }
        }

        private async void BtnDiskDetail_Click(object sender, RoutedEventArgs e)
        {
            var disks = _disks;
            int index = CmbDisk?.SelectedIndex ?? -1;
            if (disks == null || index < 0 || index >= disks.Count) return;
            SetActionBusy(true, "Carregando detalhes...");
            try
            {
                string d = await PartitionManager.GetDiskDetail(disks[index].Index);
                TxtOpTitle.Text = "📄 DETALHES DO DISCO";
                TxtOpDesc.Text = d;
                PanelProgress.Visibility = Visibility.Collapsed;
                BdrSafetyWarning.Visibility = Visibility.Collapsed;
                PanelLiveActivity.Visibility = Visibility.Collapsed;
                PanelOpFooter.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                ShowError("Erro", ex.Message);
                SetActionBusy(false);
            }
        }

        private void BtnCloseOverlay_Click(object sender, RoutedEventArgs e)
        {
            // Fecha e reseta completamente o overlay para o estado padrão
            OverlayAction.Visibility = Visibility.Collapsed;
            PanelOpFooter.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Visible;
            BdrSafetyWarning.Visibility = Visibility.Visible;
            PanelLiveActivity.Visibility = Visibility.Visible;
            TxtOpTitle.Text = "EXECUTANDO OPERACAO";
            TxtOpDesc.Text = "Aguarde enquanto as alteracoes sao aplicadas...";
            TxtOpStatus.Text = "Status: Processando...";
        }

        private void BtnConfirmInput_Click(object sender, RoutedEventArgs e) { if (_inputCompletionSource != null) { _inputCompletionSource.SetResult(TxtInputField.Text); _inputCompletionSource = null; } OverlayInput.Visibility = Visibility.Collapsed; }
        private void BtnCancelInput_Click(object sender, RoutedEventArgs e) { if (_inputCompletionSource != null) { _inputCompletionSource.SetResult(null); _inputCompletionSource = null; } OverlayInput.Visibility = Visibility.Collapsed; }
        private void TxtInputField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) BtnConfirmInput_Click(sender, e); else if (e.Key == Key.Escape) BtnCancelInput_Click(sender, e); }

        // ══════════════════════════════════════════════════════════════════
        // ANÁLISE DE SHRINK — somente leitura (técnica do evento 259)
        // Não altera nada: só consulta o limite e lê o Event Log.
        // ══════════════════════════════════════════════════════════════════
        private string _lastShrinkReport = "";
        private char _shrinkDiagDrive = 'C';
        private bool _shrinkDiagBusy;

        private async void BtnShrinkDiag_Click(object sender, RoutedEventArgs e)
        {
            if (_shrinkDiagBusy) return;

            // Usa a partição selecionada se for um volume com letra
            char drive = 'C';
            if (GridPartitions.SelectedItem != null)
            {
                var prop = GridPartitions.SelectedItem.GetType().GetProperty("DriveLetter");
                var raw = prop?.GetValue(GridPartitions.SelectedItem)?.ToString() ?? "";
                raw = raw.Trim().TrimEnd(':');
                if (raw.Length == 1 && char.IsLetter(raw[0])) drive = char.ToUpperInvariant(raw[0]);
            }
            _shrinkDiagDrive = drive;

            _shrinkDiagBusy = true;
            BtnShrinkDiag.IsEnabled = false;
            BtnShrinkDiag.Content = "🔍 ANALISANDO...";
            TxtShrinkBlockerLabel.Text = "Bloqueador: analisando...";
            TxtShrinkMaxLabel.Text = "Limite online do Windows: analisando...";
            TxtStatusBar.Text = $"Analisando o volume {drive}: pelo Windows (somente leitura)...";

            try
            {
                var rep = await Task.Run(() => ShrinkDiagnostics.AnalyzeAsync(drive));
                _lastShrinkReport = rep.ToText();

                if (!rep.Ok)
                {
                    TxtShrinkBlockerLabel.Text = "Bloqueador: análise falhou";
                    TxtShrinkMaxLabel.Text = rep.Error.Length > 60 ? rep.Error.Substring(0, 60) + "..." : rep.Error;
                    TxtStatusBar.Text = $"Análise falhou: {rep.Error}";
                    return;
                }

                string blk = rep.Blocker == null || string.IsNullOrEmpty(rep.Blocker.FilePath)
                    ? "nenhum arquivo bloqueador reportado"
                    : $"{rep.Blocker.FilePath}  ({rep.Blocker.Kind}{(rep.Blocker.ClearableOnline ? "" : " — só offline")})";
                TxtShrinkBlockerLabel.Text = "Bloqueador: " + blk;
                TxtShrinkMaxLabel.Text = $"Limite online do Windows: {rep.MaxShrinkMb:N0} MB   |   Livre: {rep.FreePercent}";

                BtnSaveShrinkReport.IsEnabled = true;
                BtnCopyShrinkReport.IsEnabled = true;
                TxtStatusBar.Text = $"Diagnóstico de {drive}: concluído — o limite online do Windows é {rep.MaxShrinkMb:N0} MB. O Hop usa o redimensionamento offline.";
                Logger.Log($"[SHRINK-DIAG] {drive}: bloqueador={blk} maxMb={rep.MaxShrinkMb} " +
                           $"hiberfil={rep.HiberfilBytes} pagefile={rep.PagefileBytes}");
            }
            catch (Exception ex)
            {
                TxtShrinkBlockerLabel.Text = "Bloqueador: erro";
                TxtShrinkMaxLabel.Text = ex.Message.Length > 60 ? ex.Message.Substring(0, 60) + "..." : ex.Message;
                Logger.Log($"[SHRINK-DIAG] Exceção: {ex}");
            }
            finally
            {
                _shrinkDiagBusy = false;
                BtnShrinkDiag.IsEnabled = true;
                BtnShrinkDiag.Content = "🔍 DIAGNOSTICAR VOLUME";
            }
        }

        private void BtnSaveShrinkReport_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_lastShrinkReport)) return;
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string file = Path.Combine(desktop,
                    $"diagnostico-shrink-{_shrinkDiagDrive}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(file, _lastShrinkReport, new System.Text.UTF8Encoding(true));
                TxtStatusBar.Text = $"Relatório salvo em: {file}";
                Logger.Log($"[SHRINK-DIAG] Relatório salvo: {file}");
            }
            catch (Exception ex)
            {
                TxtStatusBar.Text = $"Não foi possível salvar: {ex.Message}";
            }
        }

        private void BtnCopyShrinkReport_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_lastShrinkReport)) return;
            try
            {
                System.Windows.Clipboard.SetText(_lastShrinkReport);
                TxtStatusBar.Text = "Relatório copiado para a área de transferência.";
            }
            catch (Exception ex)
            {
                TxtStatusBar.Text = $"Não foi possível copiar: {ex.Message}";
            }
        }


        // ══════════════════════════════════════════════════════════════════
    }
}
