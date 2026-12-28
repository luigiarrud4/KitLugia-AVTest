using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KitLugia.Core;
using KitLugia.GUI.Extensions;
using KitLugia.GUI.Helpers;
using KitLugia.GUI.Pages;
using KitLugia.GUI.Services;
// Resolve ambiguidade
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;
using MainWindow = KitLugia.GUI.MainWindow;
namespace KitLugia.GUI.Pages
{
    public partial class DashboardPage : Page
    {
        private List<CustomMotorProfile> _customProfiles = new();
        private readonly string _profilesFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia",
            "custom_profiles.json");
        private static readonly string SpecsCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia",
            "system_specs.json");
        private static SystemSpecsCache? _sessionSpecs;
        private static readonly object _specsLock = new();
        private bool _pageCleanedUp;
        // true somente depois que a 1a leitura dos estados reais dos tweaks terminou
        private bool _loadCompleted;
        private readonly List<Button> _dashboardPreviewButtons = new();
        private readonly Dictionary<string, BitmapSource> _dashboardPreviewCache = new(StringComparer.Ordinal);
        private readonly Queue<string> _dashboardPreviewCacheOrder = new();
        private const int DashboardPreviewCacheLimit = 2;
        private const int DashboardPreviewDwellMs = 1500;
        private const int DashboardPreviewMovementTolerance = 3;
        private DispatcherTimer? _dashboardPreviewOpenTimer;
        private DispatcherTimer? _dashboardPreviewCloseTimer;
        private DateTime _dashboardPreviewLastMovementUtc;
        private System.Windows.Point _dashboardPreviewLastPointerPosition;
        private Border? _dashboardPreviewBorder;
        private Button? _dashboardPreviewTarget;
        private System.Windows.Controls.Panel? _dashboardPreviewParent;

        public DashboardPage()
        {
            InitializeComponent();
            this.Loaded += DashboardPage_Loaded;
            this.Unloaded += DashboardPage_Unloaded;
        }

        private void DashboardPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_pageCleanedUp) return;
            AttachDashboardPreviews();
            _ = LoadSystemInfo();
            _ = LoadCreatorTweaksAsync();
        }


        public void Cleanup()
        {
            if (_pageCleanedUp) return;
            _pageCleanedUp = true;
            _latencyScanCts?.Cancel();
            _latencyScanCts = null;
            DetachDashboardPreviews();

            this.Loaded -= DashboardPage_Loaded;
            this.Unloaded -= DashboardPage_Unloaded;
            this.DataContext = null;





            // SEM trim aqui: trim centralizado, adiado e cancelavel no MainWindow.
            // Trim sincrono na troca de aba trava em SSD lento.
        }

        private void DashboardPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private void AttachDashboardPreviews()
        {
            if (_dashboardPreviewButtons.Count > 0) return;

            foreach (var button in FindVisualChildren<Button>(this))
            {
                if (!ReferenceEquals(button.Style, TryFindResource("SettingsCardStyle")))
                    continue;

                // A descrição continua no card (TemplateBinding ToolTip), mas o
                // tooltip nativo não deve competir com a prévia em imagem.
                button.MouseEnter += DashboardCard_MouseEnter;
                button.MouseLeave += DashboardCard_MouseLeave;
                button.MouseMove += DashboardCard_MouseMove;
                _dashboardPreviewButtons.Add(button);
            }

            if (_dashboardPreviewButtons.Count == 0) return;

            _dashboardPreviewOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _dashboardPreviewOpenTimer.Tick += DashboardPreviewOpenTimer_Tick;
            _dashboardPreviewCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            _dashboardPreviewCloseTimer.Tick += DashboardPreviewCloseTimer_Tick;
        }

        private void DetachDashboardPreviews()
        {
            _dashboardPreviewOpenTimer?.Stop();
            _dashboardPreviewCloseTimer?.Stop();
            if (_dashboardPreviewOpenTimer != null)
                _dashboardPreviewOpenTimer.Tick -= DashboardPreviewOpenTimer_Tick;
            if (_dashboardPreviewCloseTimer != null)
                _dashboardPreviewCloseTimer.Tick -= DashboardPreviewCloseTimer_Tick;
            _dashboardPreviewOpenTimer = null;
            _dashboardPreviewCloseTimer = null;

            foreach (var button in _dashboardPreviewButtons)
            {
                button.MouseEnter -= DashboardCard_MouseEnter;
                button.MouseLeave -= DashboardCard_MouseLeave;
                button.MouseMove -= DashboardCard_MouseMove;
            }
            _dashboardPreviewButtons.Clear();

            RemoveDashboardPreview();
            _dashboardPreviewBorder = null;
            _dashboardPreviewTarget = null;
            _dashboardPreviewParent = null;
            _dashboardPreviewCache.Clear();
            _dashboardPreviewCacheOrder.Clear();
        }

        private void DashboardCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_pageCleanedUp || sender is not Button button) return;
            _dashboardPreviewCloseTimer?.Stop();
            _dashboardPreviewOpenTimer?.Stop();
            if (!ReferenceEquals(_dashboardPreviewTarget, button)) RemoveDashboardPreview();
            _dashboardPreviewTarget = button;
            _dashboardPreviewLastMovementUtc = DateTime.UtcNow;
            _dashboardPreviewLastPointerPosition = e.GetPosition(button);
            _dashboardPreviewOpenTimer?.Start();
        }

        private void DashboardCard_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is not Button button || !ReferenceEquals(_dashboardPreviewTarget, button) ||
                _dashboardPreviewBorder != null) return;

            System.Windows.Point position = e.GetPosition(button);
            double dx = position.X - _dashboardPreviewLastPointerPosition.X;
            double dy = position.Y - _dashboardPreviewLastPointerPosition.Y;
            if (dx * dx + dy * dy < DashboardPreviewMovementTolerance * DashboardPreviewMovementTolerance)
                return;

            _dashboardPreviewLastPointerPosition = position;
            _dashboardPreviewLastMovementUtc = DateTime.UtcNow;
        }

        private void DashboardCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (ReferenceEquals(_dashboardPreviewTarget, sender))
            {
                _dashboardPreviewOpenTimer?.Stop();
                _dashboardPreviewCloseTimer?.Stop();
                _dashboardPreviewCloseTimer?.Start();
            }
        }

        private void DashboardPreviewOpenTimer_Tick(object? sender, EventArgs e)
        {
            if (_pageCleanedUp || _dashboardPreviewTarget is not Button button || !button.IsMouseOver)
            {
                _dashboardPreviewOpenTimer?.Stop();
                return;
            }
            if (_dashboardPreviewBorder != null && ReferenceEquals(_dashboardPreviewTarget, button))
            {
                _dashboardPreviewOpenTimer?.Stop();
                return;
            }

            double elapsedMs = (DateTime.UtcNow - _dashboardPreviewLastMovementUtc).TotalMilliseconds;
            if (elapsedMs < DashboardPreviewDwellMs) return;

            _dashboardPreviewOpenTimer?.Stop();

            string title = button.Content?.ToString() ?? "Página";
            if (!_dashboardPreviewCache.TryGetValue(title, out var bitmap))
            {
                var rendered = DashboardPagePreviewRenderer.Render(title);
                if (rendered == null)
                {
                    Logger.Log($"[DASHBOARD PREVIEW] Prévia real indisponível para '{title}'.");
                    return;
                }
                bitmap = rendered;
                _dashboardPreviewCache[title] = bitmap;
                _dashboardPreviewCacheOrder.Enqueue(title);
                while (_dashboardPreviewCacheOrder.Count > DashboardPreviewCacheLimit)
                {
                    string expiredTitle = _dashboardPreviewCacheOrder.Dequeue();
                    _dashboardPreviewCache.Remove(expiredTitle);
                }
            }
            if (button.Parent is not System.Windows.Controls.Panel parent) return;
            int index = parent.Children.IndexOf(button);
            if (index < 0) return;

            _dashboardPreviewBorder = new Border
            {
                Height = 0,
                Margin = new Thickness(0, -3, 0, 8),
                Padding = new Thickness(1),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 17, 17)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(92, 76, 24)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0, 0, 8, 8),
                ClipToBounds = true,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    CanContentScroll = false,
                    PanningMode = PanningMode.VerticalOnly,
                    Focusable = true,
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 17, 17)),
                    Content = new System.Windows.Controls.Image
                    {
                        Source = bitmap,
                        Height = bitmap.PixelHeight,
                        Stretch = Stretch.Fill,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Top,
                        SnapsToDevicePixels = true
                    }
                }
            };
            _dashboardPreviewParent = parent;
            parent.Children.Insert(index + 1, _dashboardPreviewBorder);
            _dashboardPreviewBorder.MouseEnter += DashboardPreview_MouseEnter;
            _dashboardPreviewBorder.MouseLeave += DashboardPreview_MouseLeave;
            if (_dashboardPreviewBorder.Child is ScrollViewer previewScrollViewer)
                previewScrollViewer.PreviewMouseWheel += DashboardPreview_PreviewMouseWheel;
            _dashboardPreviewBorder.BeginAnimation(HeightProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 205, TimeSpan.FromMilliseconds(190))
                { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
        }

        private void DashboardPreview_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            // A rolagem sobre a prévia pertence sempre a ela, inclusive nos limites.
            // Isso impede que a roda do mouse mova o Dashboard por baixo da captura.
            if (sender is ScrollViewer scrollViewer)
            {
                double lines = SystemParameters.WheelScrollLines > 0 ? SystemParameters.WheelScrollLines : 3;
                scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - e.Delta / 120.0 * lines * 16.0);
            }
            e.Handled = true;
        }

        private void DashboardPreview_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _dashboardPreviewCloseTimer?.Stop();
        }

        private void DashboardPreview_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _dashboardPreviewCloseTimer?.Stop();
            _dashboardPreviewCloseTimer?.Start();
        }

        private void DashboardPreviewCloseTimer_Tick(object? sender, EventArgs e)
        {
            _dashboardPreviewCloseTimer?.Stop();
            if (_dashboardPreviewTarget?.IsMouseOver == true || _dashboardPreviewBorder?.IsMouseOver == true)
                return;
            RemoveDashboardPreview();
            _dashboardPreviewTarget = null;
        }

        private void RemoveDashboardPreview()
        {
            if (_dashboardPreviewBorder == null) return;
            _dashboardPreviewBorder.MouseEnter -= DashboardPreview_MouseEnter;
            _dashboardPreviewBorder.MouseLeave -= DashboardPreview_MouseLeave;
            if (_dashboardPreviewBorder.Child is ScrollViewer previewScrollViewer)
                previewScrollViewer.PreviewMouseWheel -= DashboardPreview_PreviewMouseWheel;
            _dashboardPreviewBorder.BeginAnimation(HeightProperty, null);
            if (_dashboardPreviewParent != null && _dashboardPreviewParent.Children.Contains(_dashboardPreviewBorder))
                _dashboardPreviewParent.Children.Remove(_dashboardPreviewBorder);
            _dashboardPreviewBorder.Child = null;
            _dashboardPreviewBorder = null;
            _dashboardPreviewParent = null;
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed) yield return typed;
                foreach (var descendant in FindVisualChildren<T>(child))
                    yield return descendant;
            }
        }

        private void BtnPcInfo_Click(object sender, RoutedEventArgs e)
        {
            NavigationHelper.NavigateTo(PageType.SystemInfo);
        }

        private void BtnClosePcInfo_Click(object sender, RoutedEventArgs e)
        {
            OverlayPcInfo.Visibility = Visibility.Collapsed;
        }
        
        private async Task LoadSystemInfo()
        {
            try
            {
                if (_pageCleanedUp) return;
                TxtPCName.Text = Environment.MachineName;

                // Já escaneamos nesta sessão? Usa os dados em memória, sem WMI
                SystemSpecsCache? cached;
                lock (_specsLock) { cached = _sessionSpecs; }
                if (cached != null)
                {
                    TxtSpecs.Text = $"{cached.RamGB:F0} GB de RAM • {cached.OsName} • {cached.CpuName} • {cached.GpuName}";
                    return;
                }

                // Primeira vez nesta sessão: scan WMI e salva em memória + arquivo
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var dashManager = new DashboardManager();
                var snapshot = await dashManager.GetSystemSnapshotAsync(cts.Token);
                if (_pageCleanedUp) return;

                string os = snapshot.OsName ?? "N/A";
                string cpu = snapshot.CpuName ?? "N/A";
                string gpu = snapshot.GpuName ?? "N/A";
                double ram = snapshot.RamTotal;
                TxtSpecs.Text = $"{ram:F0} GB de RAM • {os} • {cpu} • {gpu}";

                var specs = new SystemSpecsCache
                {
                    PcName = Environment.MachineName,
                    RamGB = ram,
                    OsName = os,
                    CpuName = cpu,
                    GpuName = gpu,
                    ScanDate = DateTime.Now
                };

                lock (_specsLock) { _sessionSpecs = specs; }
                SaveSpecsCacheToFile(specs);
            }
            catch (Exception ex)
            {
                if (!_pageCleanedUp) TxtSpecs.Text = "Falha ao ler hardware.";
                Logger.Log($"[DASHBOARD] Erro ao carregar hardware: {ex.Message}");
            }
        }
        private static void SaveSpecsCacheToFile(SystemSpecsCache specs)
        {
            try
            {
                var dir = Path.GetDirectoryName(SpecsCachePath);
                if (dir != null && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(specs, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SpecsCachePath, json);
            }
            catch (Exception ex)
            {
                Logger.Log($"[DASHBOARD] Erro ao salvar arquivo de configuração: {ex.Message}");
            }
        }

        // === PERFORMANCE E OTIMIZACAO ===
        private void BtnGoToTweaks_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Tweaks);
        private void BtnGoToCleanup_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Storage);
        private void BtnGoToBloatware_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Apps);
        private void BtnGoToGameBoost_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.GameBoost);
        private void BtnGoToGames_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Windows);
        private void BtnGoToWinTune_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.WinTune);
        private void BtnGoToShrink_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Shrink);
        private void BtnGoToWinpeTools_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.WinpeTools);
        private void BtnGoToReinstallPreserve_Click(object sender, RoutedEventArgs e) =>
            NavigationHelper.NavigateTo(PageType.ReinstallPreserve);

        private void BtnGoToWindowsUpdate_Click(object sender, RoutedEventArgs e) =>
            NavigationHelper.NavigateTo(PageType.WindowsUpdate);
        private void BtnGoToPowerPlans_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Tools, 0);

        // === REDE E INTERNET ===
        private void BtnGoToNetwork_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Network);
        
        // === PRIVACIDADE E SEGURANCA ===
        private void BtnGoToPrivacy_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Privacy);
        private void BtnGoToSecurity_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Security);
        private void BtnGoToIntegrity_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Integrity);

        // === SISTEMA E REPAROS ===
        private void BtnGoToIsoEditor_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.IsoEditor);
        private void BtnGoToPartitions_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Partitions);

        private async Task<int> RunProcessLiveAsync(string exe, string args, string taskId,
            Action<string>? onOutput = null, CancellationToken ct = default)
        {
            using var p = new Process();
            p.StartInfo.FileName = exe;
            p.StartInfo.Arguments = args;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            p.EnableRaisingEvents = true;

            var lastLine = "";
            var outputLock = new object();
            var progressRegex = new System.Text.RegularExpressions.Regex(@"(\d+)\.\d%");
            int lastProgress = -1;

            DataReceivedEventHandler h = (_, a) =>
            {
                if (a.Data == null) return;
                lock (outputLock) { lastLine = a.Data.Length > 100 ? a.Data[..100] + "..." : a.Data; }
                onOutput?.Invoke(a.Data);

                var m = progressRegex.Match(a.Data);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int pct) && pct != lastProgress)
                {
                    lastProgress = pct;
                    Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, $"{pct}% — {lastLine}");
                }
            };

            p.OutputDataReceived += h;
            p.ErrorDataReceived += h;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // Timer de progresso — atualiza a cada 5s com tempo decorrido + última linha
            using var progressTimer = new System.Timers.Timer(5000);
            progressTimer.AutoReset = true;
            progressTimer.Elapsed += (_, _) =>
            {
                string line;
                lock (outputLock) { line = lastLine; }
                string elapsed = sw.Elapsed.TotalMinutes >= 1
                    ? $"{sw.Elapsed.Minutes}m{sw.Elapsed.Seconds}s"
                    : $"{sw.Elapsed.Seconds}s";
                string msg = string.IsNullOrEmpty(line)
                    ? $"⏱ {elapsed} — aguardando..."
                    : $"⏱ {elapsed} — {line}";
                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, msg);
            };
            progressTimer.Start();

            try
            {
                await p.WaitForExitAsync(ct);
            }
            finally
            {
                progressTimer.Stop();
                sw.Stop();
            }

            return p.ExitCode;
        }

        private async void BtnConsertarViaIso_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Arquivos ISO (*.iso)|*.iso",
                Title = "Selecione a ISO do Windows 11"
            };
            if (dlg.ShowDialog() != true) return;
            string isoPath = dlg.FileName;

            var btn = (Button)sender;
            btn.IsEnabled = false;

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Reparo Windows via ISO", "Dashboard");

            try
            {
                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Montando ISO...");
                var (mountOk, mountMsg, drive) = await Core.IsoManager.MountIso(isoPath);
                if (!mountOk)
                {
                    mw.ShowInfo("ISO", mountMsg);
                    return;
                }

                string sxsPath = $@"{drive}\sources\sxs";
                if (!Directory.Exists(sxsPath))
                {
                    await Core.IsoManager.DismountIso(isoPath);
                    mw.ShowInfo("ISO", "ISO inválida. Use uma ISO original do Windows 11 com a pasta sources\\sxs.");
                    return;
                }

                mw.ShowInfo("ATENÇÃO", "Reparo em andamento — não feche o KitLugia.");
                Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Etapa 1/2: DISM RestoreHealth...");

                using var cts = new CancellationTokenSource(TimeSpan.FromHours(2));
                var dismOutput = new List<string>();
                int dismExit = await RunProcessLiveAsync("dism",
                    $"/Online /Cleanup-Image /RestoreHealth /Source:\"{sxsPath}\" /LimitAccess",
                    taskId, line => dismOutput.Add(line), cts.Token);
                bool dismOk = dismExit == 0;

                int sfcExit = -1;
                if (dismOk)
                {
                    Services.BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, "Etapa 2/2: SFC /scannow...");
                    using var sfcCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                    sfcExit = await RunProcessLiveAsync("sfc", "/scannow", taskId, ct: sfcCts.Token);
                }

                await Core.IsoManager.DismountIso(isoPath);

                bool sfcOk = sfcExit == 0 || sfcExit == 1;
                string result = dismOk
                    ? (sfcOk ? "DISM + SFC concluídos! Pode ser necessário reiniciar." : "DISM OK. SFC precisa ser executado novamente após reboot.")
                    : "DISM falhou. Verifique se a ISO é compatível.";

                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, dismOk && sfcOk, result);

                if (dismOk && sfcOk)
                    mw.ShowSuccess("Reparo Windows", "DISM e SFC concluídos! Reinicie o PC se solicitado.");
                else if (dismOk)
                    mw.ShowInfo("Reparo Windows", "DISM OK. Reinicie e execute SFC manualmente.");
                else
                    mw.ShowInfo("Reparo Windows", "DISM falhou. Tente outra ISO.");
            }
            catch (OperationCanceledException)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, "Tempo limite excedido (2h).");
                mw.ShowInfo("Reparo Windows", "Tempo limite excedido. O processo pode ter travado.");
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                mw.ShowInfo("Reparo Windows", $"Erro: {ex.Message}");
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private void BtnGoToWinBoot_Click(object sender, RoutedEventArgs e) =>
            NavigationHelper.NavigateTo(PageType.Winboot);

        private void BtnGoToQuickInstall_Click(object sender, RoutedEventArgs e) =>
            NavigationHelper.NavigateTo(PageType.QuickInstall);
        private void BtnGoToRufus_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Rufus);
        private void BtnGoToRepairs_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Repairs);

        // A Central de Diagnóstico vive no Gerenciador de Tarefas (junto de Latência/Armazenamento/Áudio,
        // onde o diagnóstico já mora). O card abre a janela já na aba certa e ela começa a coletar sozinha:
        // quem clica aqui quer resposta, não uma tela pedindo outro clique.
        private void BtnGoToDiagnosticCenter_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                KitLugia.GUI.Windows.TaskManager.KitTaskManagerWindow.OpenOnTab(Application.Current.MainWindow, "Diagnostic");
            }
            catch (Exception ex)
            {
                (Application.Current.MainWindow as MainWindow)?.ShowError("ERRO", $"Falha ao abrir o Gerenciador de Tarefas: {ex.Message}");
            }
        }
        private void BtnGoToDrivers_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Drivers);
        private void BtnGoToScreen_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Screen);
        private void BtnGoToExmTweaks_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.ExmTweaks);

        // === ATIVACAO E CONFIGURACOES ===
        private void BtnGoToActivation_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Activation);
        private void BtnGoToTraySettings_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.TraySettings);
        private void BtnGoToUpdate_Click(object sender, RoutedEventArgs e) => NavigationHelper.NavigateTo(PageType.Update);

        // --- AÇÕES DOS BOTÕES GRANDES (1-CLICK) ---

        // --- AÇÕES DOS BOTÕES EXTRAS (1-CLIQUE MODIFICADO) ---

        private async void BtnOpenQuickMenu_Click(object sender, RoutedEventArgs e)
        {
            OverlayQuickMenu.Visibility = Visibility.Visible;
            PopulateGpuList();
            UpdateVramRecommendations();
            await LoadTraySettingsToQuickMenuAsync();
            PopulateEngineComboBox();
        }

        private async Task LoadTraySettingsToQuickMenuAsync()
        {
            try
            {
                // Application.Current.MainWindow e DispatcherObject: ler na UI thread,
                // mas a consulta de auto-start ao Registro vai para background.
                var mw = Application.Current.MainWindow as MainWindow;
                bool gameBoost = mw?.TrayService?.GamePriorityEnabled == true;
                bool autoStart = await Task.Run(Services.TrayIconService.IsAutoStartEnabled);

                // Ícone do tray é sempre visível — sem toggle
                ChkGameBoost.IsChecked = gameBoost;
                ChkStartWithWindows.IsChecked = autoStart;
                ChkCrAutoStart.IsChecked = autoStart;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }


        private void UpdateVramRecommendations()
        {
            try
            {
                double ram = SystemUtils.GetTotalSystemRamGB();
                int recommendedMb = SystemTweaks.GetRecommendedVramMb(ram);

                // Mapeamento: 
                // Item 0: Padrão
                // Item 1: 256
                // Item 2: 512
                // Item 3: 1024
                // Item 4: 2048
                // Item 5: 4096

                foreach (ComboBoxItem item in CmbVram.Items)
                {
                    string content = item.Content.ToString() ?? "";
                    // Limpa recomendações anteriores se houver
                    content = content.Replace(" (Recomendado)", "");

                    bool isRecommended = false;
                    if (content.Contains("256 MB") && recommendedMb == 256) isRecommended = true;
                    else if (content.Contains("512 MB") && recommendedMb == 512) isRecommended = true;
                    else if (content.Contains("1024 MB") && recommendedMb == 1024) isRecommended = true;
                    else if (content.Contains("2048 MB") && recommendedMb == 2048) isRecommended = true;

                    if (isRecommended)
                    {
                        item.Content = content + " (Recomendado)";
                        item.IsSelected = true; // Auto-seleciona o recomendado
                    }
                    else
                    {
                        item.Content = content;
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private void BtnCancelQuickMenu_Click(object sender, RoutedEventArgs e)
        {
            OverlayQuickMenu.Visibility = Visibility.Collapsed;
        }

        private void PopulateGpuList()
        {
            try
            {
                CmbGpu.Items.Clear();
                var gpuNames = SystemTweaks.GetAllGpuNames();
                
                foreach (var name in gpuNames)
                {
                    CmbGpu.Items.Add(name);
                }

                if (CmbGpu.Items.Count > 0) CmbGpu.SelectedIndex = 0;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private async void BtnApplyCustomOptimization_Click(object sender, RoutedEventArgs e)
        {
            OverlayQuickMenu.Visibility = Visibility.Collapsed;

            var settings = new KitLugia.Core.OptimizationSettings
            {
                ApplyRegistryTweaks = ChkSystemTweaks.IsChecked == true,
                ApplyPowerPlan = ChkPowerPlan.IsChecked == true,
                ApplyGamingOptimizations = true, // Sempre ativado no 1-clique
                ApplyVerboseBoot = true,
                ApplyVramTweak = true,
                UseExtremeProfile = ChkExtremeVisuals.IsChecked == true
            };

            // ToggleFastShutdown inverte o estado atual: so chama quando o checkbox
            // pede para ativar e o tweak ainda nao esta aplicado (antes, clicar duas
            // vezes com a caixa marcada DESLIGAVA o turbo shutdown).
            if (ChkTurboShutdown.IsChecked == true && !SystemTweaks.IsFastShutdownEnabled())
            {
                SystemTweaks.ToggleFastShutdown();
            }

            ApplyTraySettingsFromQuickMenu();

            // Configura motor do GameBoost conforme seleção do usuário
            // Se um motor personalizado já está ativo, não sobrescreve
            if (!Services.TrayIconService.IsCustomEngineActive)
            {
                if (CmbGameEngine.SelectedItem is ComboBoxItem selectedEngine && selectedEngine.Tag != null)
                {
                    var tagValue = selectedEngine.Tag.ToString();
                    if (int.TryParse(tagValue, out int engineNumber))
                    {
                        Services.TrayIconService.SetEngine(engineNumber);
                        KitLugia.Core.Logger.Log($"🎮 Dashboard: GameBoost configurado para motor V{engineNumber} via Otimização Inteligente");
                    }
                    else
                    {
                        var customProfile = _customProfiles.FirstOrDefault(p => p.Id == tagValue);
                        if (customProfile != null)
                        {
                            var config = new Services.CustomEngineConfig
                            {
                                CpuPriority = customProfile.CpuPriority,
                                IoPriorityLevel = customProfile.IoPriority,
                                // Indice do ComboBox -> escala real (1=VERY_LOW..5=NORMAL).
                                PagePriorityLevel = Services.TrayIconService.PagePriorityFromIndex(customProfile.PagePriority),
                                TimerBoost = customProfile.TimerResolution,
                                EcoQoSEnabled = customProfile.EcoQoS,
                                ProBalance = customProfile.ProBalanceEnabled,
                                ProBalanceCpuThreshold = customProfile.ProBalanceThreshold,
                                NetworkBoost = customProfile.NetworkBoost,
                                ThreadMemoryPriority = Services.TrayIconService.ThreadMemoryPriorityFromIndex(customProfile.ThreadMemoryPriority),
                                ThreadEfficiencyMode = customProfile.ThreadEfficiencyMode,
                                GameClassInfo = customProfile.GameClassInfo,
                                Win32PrioritySeparation = customProfile.Win32PrioritySeparation
                            };
                            Services.TrayIconService.SetCustomEngine(config);
                            KitLugia.Core.Logger.Log($"🎮 Dashboard: GameBoost configurado para perfil customizado {customProfile.Name}");
                        }
                    }
                }
            }

            // Se um motor personalizado estava ativo, confirma que permanece
            if (Services.TrayIconService.IsCustomEngineActive)
            {
                KitLugia.Core.Logger.Log($"🎮 Dashboard: Motor personalizado mantido ativo via Otimização Inteligente");
            }

            // Detectar RegPath da GPU selecionada - MESMA resolução da TweaksPage
            // (GetAllGpuInfo → PNP DeviceInstance/MatchingDeviceId). Antes usava
            // FindGpuRegistryPathByDescription (DriverDesc fuzzy) que podia resolver uma
            // chave diferente da lida pela TweaksPage → VRAM aplicada mas mostrada como
            // "não aplicada" lá.
            int index = CmbGpu.SelectedIndex;
            var gpuInfos = SystemTweaks.GetAllGpuInfo();
            if (index >= 0 && index < gpuInfos.Count)
            {
                var regPath = gpuInfos[index].RegPath;
                if (!string.IsNullOrWhiteSpace(regPath))
                    settings.TargetGpuRegPath = regPath;
                // PnP e' a identidade usada pela TweaksPage: o orchestrator grava a VRAM
                // por SetVramTweakForGpu (confere o registro e persiste a preferencia individual).
                if (!string.IsNullOrWhiteSpace(gpuInfos[index].PnpDeviceId))
                    settings.TargetGpuPnpDeviceId = gpuInfos[index].PnpDeviceId;
            }

            // Mapear VRAM
            int vramIndex = CmbVram.SelectedIndex;
            settings.VramSizeMb = vramIndex switch
            {
                1 => 256,
                2 => 512,
                3 => 1024,
                4 => 2048,
                5 => 4096,
                _ => 0 // Automatic
            };

            try
            {
                await RunOptimizationFlow(settings);
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"[DASHBOARD] Erro na otimização inteligente: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow mwErr)
                    mwErr.ShowError("ERRO", $"Falha na otimização: {ex.Message}");
            }
        }

        private void PopulateEngineComboBox()
        {
            CmbGameEngine.Items.Clear();
            _customProfiles.Clear();

            // Automatico PRIMEIRO: e o padrao do servico e o recomendado. Os V1-V4 ficam
            // como legado (o rotulo "V4 - RealTime" era mentira: o V4 removeu o RealTime).
            var auto = new ComboBoxItem { Content = "🤖 Automático (RECOMENDADO)", Tag = "5", Foreground = System.Windows.Media.Brushes.LightGreen };
            var v1 = new ComboBoxItem { Content = "🟢 V1 - Original Plus (legado)", Tag = "1", Foreground = System.Windows.Media.Brushes.White };
            var v2 = new ComboBoxItem { Content = "🟡 V2 - FPS Estável Plus (legado)", Tag = "2", Foreground = System.Windows.Media.Brushes.White };
            var v3 = new ComboBoxItem { Content = "🔴 V3 - Extremo Plus (legado)", Tag = "3", Foreground = System.Windows.Media.Brushes.White };
            var v4 = new ComboBoxItem { Content = "💥 V4 - Performance Pro (legado)", Tag = "4", Foreground = System.Windows.Media.Brushes.Orange };
            CmbGameEngine.Items.Add(auto);
            CmbGameEngine.Items.Add(v1);
            CmbGameEngine.Items.Add(v2);
            CmbGameEngine.Items.Add(v3);
            CmbGameEngine.Items.Add(v4);

            try
            {
                if (File.Exists(_profilesFilePath))
                {
                    var json = File.ReadAllText(_profilesFilePath);
                    var profiles = JsonSerializer.Deserialize<List<CustomMotorProfile>>(json);
                    if (profiles != null && profiles.Count > 0)
                    {
                        _customProfiles = profiles;
                        foreach (var profile in _customProfiles)
                        {
                            var item = new ComboBoxItem
                            {
                                Content = $"⚙️ {profile.Name}",
                                Tag = profile.Id,
                                Foreground = System.Windows.Media.Brushes.White
                            };
                            CmbGameEngine.Items.Add(item);
                        }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            var customOption = new ComboBoxItem { Content = "⚙️ Personalizar...", Tag = "custom", Foreground = System.Windows.Media.Brushes.Gold };
            CmbGameEngine.Items.Add(customOption);

            // Restaura a seleção do motor atual
            if (CmbGameEngine.Items.Count > 0)
            {
                string? currentTag = null;
                if (Services.TrayIconService.IsCustomEngineActive)
                {
                    // Procura perfil customizado ativo
                    foreach (var p in _customProfiles)
                    {
                        currentTag = p.Id;
                        break;
                    }
                }
                else
                {
                    currentTag = ((int)Services.TrayIconService.CurrentEngine).ToString();
                }

                if (currentTag != null)
                {
                    for (int i = 0; i < CmbGameEngine.Items.Count; i++)
                    {
                        if (CmbGameEngine.Items[i] is ComboBoxItem item && item.Tag?.ToString() == currentTag)
                        {
                            CmbGameEngine.SelectedIndex = i;
                            return;
                        }
                    }
                }
                CmbGameEngine.SelectedIndex = 0;
            }
        }

        private void CmbGameEngine_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbGameEngine.SelectedItem is ComboBoxItem selected && selected.Tag?.ToString() == "custom")
            {
                CmbGameEngine.SelectedIndex = 0;
                var mw = Application.Current.MainWindow as MainWindow;
                if (mw != null)
                {
                    OverlayQuickMenu.Visibility = Visibility.Collapsed;
                    Pages.GameBoostPage.AutoOpenCustomOverlayOnLoad = true;
                    mw.NavigateToPage(PageType.GameBoost);
                }
            }
        }

        private async void BtnRevertNormal_Click(object sender, RoutedEventArgs e)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            bool confirm = await mw.ShowConfirmationDialog(
                "Isso removerá todas as otimizações de VRAM, planos de energia e modificações de registro do Kit Lugia.\n\n" +
                "Deseja restaurar o padrão do sistema?");

            if (!confirm) return;

            mw.ShowInfo("REVERTENDO", "Restaurando configurações padrão do sistema...");
            
            var progress = new Progress<string>(s => { });
            try
            {
                await OptimizationOrchestrator.RevertAllOptimizationsAsync(progress);
                mw.ShowSuccess("SUCESSO", "Sistema restaurado! Reinicie para concluir a reversão.");
            }
            catch (Exception ex)
            {
                mw.ShowError("ERRO", $"Falha ao reverter: {ex.Message}");
            }
        }

        private void ApplyTraySettingsFromQuickMenu()
        {
            try
            {
                var mw = Application.Current.MainWindow as MainWindow;
                if (mw?.TrayService != null)
                {
                    // Ícone do tray é sempre visível — sem toggle
                    mw.TrayService.GamePriorityEnabled = ChkGameBoost.IsChecked == true;
                    mw.TrayService.SaveSettings();

                    // NÃO grava o auto-start aqui: esta rotina roda no "1-clique Otimizar" e
                    // o ChkStartWithWindows pode ainda estar desmarcado (quick menu nunca
                    // aberto) — isso chamava SetAutoStart(false) e APAGAVA as 3 vias.
                    // O auto-start só muda por clique do usuário (ChkStartWithWindows_Click).

                    KitLugia.Core.Logger.Log($"🎮 Dashboard: GameBoost {(ChkGameBoost.IsChecked == true ? "ativado" : "desativado")}");
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        // Lógica compartilhada de execução
        private async Task RunOptimizationFlow(KitLugia.Core.OptimizationSettings settings)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            if (mw == null) return;

            string taskId = Guid.NewGuid().ToString();
            BackgroundTaskTracker.Instance.RegisterTask(taskId, "Otimização", "Dashboard");

            mw.ShowInfo("PROCESSANDO", "Aplicando otimizações selecionadas...");

            var progress = new Progress<string>(s => { });

            try
            {
                await OptimizationOrchestrator.RunOptimizationAsync(settings, progress);
                BackgroundTaskTracker.Instance.CompleteTask(taskId, true);
                mw.ShowSuccess("SUCESSO", "Otimização concluída com sucesso! Reinicie o computador.");
            }
            catch (Exception ex)
            {
                BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                mw.ShowError("ERRO", $"Falha na otimização: {ex.Message}");
            }
        }

        // --- GAMING LATENCY PROFILE EVENT HANDLERS ---

        private void BtnOpenLatencyMenu_Click(object sender, RoutedEventArgs e)
        {
            OverlayLatencyMenu.Visibility = Visibility.Visible;
            _ = RefreshLatencyStatus();
        }

        private void BtnCancelLatencyMenu_Click(object sender, RoutedEventArgs e)
        {
            OverlayLatencyMenu.Visibility = Visibility.Collapsed;
        }

        private void BtnRevertLatency_Click(object sender, RoutedEventArgs e)
        {
            RevertMeasuredLatencyAdjustment();
        }

        private void BtnRevertLatencyMenu_Click(object sender, RoutedEventArgs e)
        {
            RevertMeasuredLatencyAdjustment();
        }

        private async void RevertMeasuredLatencyAdjustment()
        {
            bool restored = false;
            string message = string.Empty;
            try
            {
                (restored, message) = await Task.Run(() =>
                {
                    bool ok = GamingLatencyPowerProfile.TryRestore(out string msg);
                    return (ok, msg);
                });
                MessageBox.Show(message, restored ? "Ajuste revertido" : "Erro",
                    MessageBoxButton.OK, restored ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                Logger.LogError("RevertMeasuredLatencyAdjustment", ex.Message);
                MessageBox.Show($"Erro ao reverter: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            _ = RefreshLatencyStatus();
        }

        private async void BtnApplyCoreParking_Click(object sender, RoutedEventArgs e)
        {
            bool applied = false, changed = false;
            string message = string.Empty;
            try
            {
                (applied, changed, message) = await Task.Run(() =>
                {
                    bool ok = GamingLatencyPowerProfile.TryApplyAcLowLatency(out bool ch, out string msg);
                    return (ok, ch, msg);
                });
                MessageBox.Show(message, applied ? (changed ? "Ajuste aplicado" : "Sem alteração") : "Ajuste não aplicado",
                    MessageBoxButton.OK, applied ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnApplyCoreParking_Click", ex.Message);
                MessageBox.Show($"Erro ao aplicar: {ex.Message}", "Ajuste não aplicado", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            _ = RefreshLatencyStatus();
        }
        #region Latency Analyzer Event Handlers

        private CancellationTokenSource? _latencyScanCts;

        private async void BtnScanLatency_Click(object sender, RoutedEventArgs e)
        {
            if (_pageCleanedUp || _latencyScanCts != null) return;
            var scanCts = new CancellationTokenSource();
            _latencyScanCts = scanCts;
            try
            {
                // Mostra loading overlay
                LoadingOverlayBenchmark.Visibility = Visibility.Visible;
                ProgressBarBenchmark.Value = 0;
                TxtBenchmarkStatus.Text = "Iniciando medição real e teste A/B...";
                TxtBenchmarkLog.Text = "";
                BtnCancelBenchmark.IsEnabled = true;

                // Progress reporter para atualizar a UI
                var progress = new Progress<string>(msg =>
                {
                    if (_pageCleanedUp || scanCts.IsCancellationRequested) return;
                    TxtBenchmarkStatus.Text = msg;
                    TxtBenchmarkLog.Text += $"[{DateTime.Now:HH:mm:ss}] {msg}\n";
                    ScrollViewerBenchmarkLog.ScrollToBottom();
                    
                    // Atualiza progresso baseado na mensagem
                    if (msg.Contains("estado atual", StringComparison.OrdinalIgnoreCase)) ProgressBarBenchmark.Value = 25;
                    else if (msg.Contains("Teste A/B", StringComparison.OrdinalIgnoreCase)) ProgressBarBenchmark.Value = 65;
                    else if (msg.Contains("validado", StringComparison.OrdinalIgnoreCase) ||
                             msg.Contains("Análise concluída", StringComparison.OrdinalIgnoreCase)) ProgressBarBenchmark.Value = 100;
                });

                // Executa benchmark inteligente completo
                var benchmark = await LatencyAnalyzer.RunIntelligentBenchmarkAsync(progress, scanCts.Token);
                if (_pageCleanedUp || scanCts.IsCancellationRequested) return;

                // Esconde loading
                LoadingOverlayBenchmark.Visibility = Visibility.Collapsed;

                if (benchmark.Success)
                {
                    // Metricas reais do melhor perfil (media / p95 / maximo em ms)
                    var bestM = benchmark.Best.Measurement;
                    TxtLatencyAvg.Text = FormatMs(bestM.AvgLatencyUs);
                    TxtLatencyP95.Text = FormatMs(bestM.P95LatencyUs);
                    TxtLatencyMax.Text = FormatMs(bestM.MaxLatencyUs);
                    TxtLatencyExtra.Text = BuildLatencyExtra(bestM);

                    // Mostra relatório completo
                    TxtLatencyRecommendation.Text = $"Resultado: {benchmark.Best.Profile.Name}\n" +
                        $"Despertar do scheduler: {FormatMs(bestM.AvgLatencyUs)} | " +
                        $"Amostras estáveis: {(benchmark.Best.IsStable ? "Sim" : "Não")}\n\n" +
                        benchmark.Report;
                    
                    PanelLatencyResults.Visibility = Visibility.Visible;
                    bool hasReversibleAdjustment =
                        benchmark.Best.Profile.Name.StartsWith("CORE PARKING", StringComparison.OrdinalIgnoreCase) ||
                        GamingLatencyPowerProfile.HasPendingAdjustment;
                    BtnApplyRecommended.Visibility = hasReversibleAdjustment ? Visibility.Visible : Visibility.Collapsed;
                    BtnApplyRecommended.Content = "REVERTER AJUSTE TESTADO";
                    
                    // Atualiza toggles para refletir o perfil aplicado
                    _ = RefreshLatencyStatus();
                    
                    Logger.Log($"Análise de latência concluída. Resultado: {benchmark.Best.Profile.Name}");
                    
                    // Mostra mensagem de sucesso
                    MessageBox.Show($"Análise concluída.\n\nResultado: {benchmark.Best.Profile.Name}\n" +
                        $"Despertar do scheduler: {FormatMs(bestM.AvgLatencyUs)}\n\n" +
                        "O Kit só manteve o ajuste de Core Parking se a comparação A/B mostrou melhora consistente. " +
                        "Caso contrário, o valor original foi restaurado.",
                        "Análise de Latência", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    TxtLatencyRecommendation.Text = $"Falha na análise: {benchmark.Report}";
                    PanelLatencyResults.Visibility = Visibility.Visible;
                    MessageBox.Show($"Erro na análise: {benchmark.Report}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_pageCleanedUp)
                {
                    LoadingOverlayBenchmark.Visibility = Visibility.Collapsed;
                    TxtLatencyRecommendation.Text = "Análise cancelada pelo usuário.";
                    PanelLatencyResults.Visibility = Visibility.Visible;
                }
                Logger.Log("Análise de latência cancelada pelo usuário");
            }
            catch (Exception ex)
            {
                if (!_pageCleanedUp)
                {
                    LoadingOverlayBenchmark.Visibility = Visibility.Collapsed;
                    MessageBox.Show($"Erro na análise de latência: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                if (ReferenceEquals(_latencyScanCts, scanCts)) _latencyScanCts = null;
                scanCts.Dispose();
                if (!_pageCleanedUp)
                {
                    BtnScanLatency.IsEnabled = true;
                    BtnScanLatency.Content = "MEDIR + AJUSTAR";
                }
            }
        }

        private void BtnCancelBenchmark_Click(object sender, RoutedEventArgs e)
        {
            if (_pageCleanedUp) return;
            _latencyScanCts?.Cancel();
            BtnCancelBenchmark.IsEnabled = false;
            TxtBenchmarkStatus.Text = "Cancelando...";
            Logger.Log("Solicitação de cancelamento do benchmark");
        }

        private async void BtnApplyRecommended_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                BtnApplyRecommended.IsEnabled = false;
                BtnApplyRecommended.Content = "REVERTENDO...";
                var result = await Task.Run(() => GamingLatencyPowerProfile.TryRestore(out string message)
                    ? (Success: true, Message: message)
                    : (Success: false, Message: message));
                MessageBox.Show(result.Message, result.Success ? "Ajuste revertido" : "Erro",
                    MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Error);
                if (result.Success) BtnApplyRecommended.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro ao aplicar: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnApplyRecommended.IsEnabled = true;
                BtnApplyRecommended.Content = "REVERTER AJUSTE TESTADO";
            }
        }

        /// <summary>Analise profunda por driver (ETW): tabela estilo LatencyMon com o pior
        /// tempo de execucao real de DPC/ISR de cada driver. Requer administrador.</summary>
        private async void BtnDeepDrivers_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                BtnDeepDrivers.IsEnabled = false;
                BtnDeepDrivers.Content = "ANALISANDO...";
                PanelLatencyResults.Visibility = Visibility.Visible;
                TxtDriverReport.Text = "Coletando DPC/ISR reais por driver via ETW (5s)...";

                var report = await Task.Run(() => LatencyDriverAnalyzer.MeasureAsync(5));
                TxtDriverReport.Text = BuildDriverReport(report);

                Logger.Log($"Analise por driver concluida: sucesso={report.Success} drivers={report.Drivers.Count}");
            }
            catch (Exception ex)
            {
                TxtDriverReport.Text = $"Falha na analise por driver: {ex.Message}";
                Logger.LogError("BtnDeepDrivers", ex.Message);
            }
            finally
            {
                BtnDeepDrivers.IsEnabled = true;
                BtnDeepDrivers.Content = "DRIVERS (ETW)";
            }
        }

        /// <summary>Monta a tabela de texto dos drivers medidos (top 10 por pior execucao).</summary>
        private static string BuildDriverReport(LatencyDriverAnalyzer.DriverLatencyReport r)
        {
            if (!r.Success || r.Drivers.Count == 0)
                return r.Error ?? "Nenhum driver medido (eventos ETW indisponiveis).";

            var sb = new StringBuilder();
            sb.AppendLine($"🔍 DPC/ISR por driver ({r.Seconds:F0}s de coleta, {r.EventsLost} eventos perdidos):");
            sb.AppendLine(string.Format("  {0,-24} {1,10} {2,10} {3,10} {4,10}", "Driver", "DPC max", "DPC total", "ISR max", "ISR total"));
            foreach (var d in r.Drivers.Take(10))
            {
                sb.AppendLine(string.Format("  {0,-24} {1,10} {2,10} {3,10} {4,10}",
                    d.Name,
                    $"{d.DpcMaxMs * 1000.0:F0}us",
                    $"{d.DpcTotalMs:F1}ms",
                    $"{d.IsrMaxMs * 1000.0:F0}us",
                    $"{d.IsrTotalMs:F1}ms"));
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Formata microssegundos medidos em milissegundos: a sonda de
        /// despertar real fica na casa dos milissegundos, nao de microssegundos.</summary>
        private static string FormatMs(double microseconds) => $"{microseconds / 1000.0:F2} ms";

        /// <summary>Linha de detalhes do kernel: amostras, DPC/ISR e resolucao do timer.</summary>
        private static string BuildLatencyExtra(LatencyAnalyzer.LatencyMeasurement m)
        {
            var parts = new List<string> { $"min {FormatMs(m.MinLatencyUs)}", $"p99 {FormatMs(m.P99LatencyUs)}", $"{m.SampleCount} amostras" };
            if (m.HasDpcData)
            {
                parts.Add($"DPC {m.DpcPercent:F2}%");
                parts.Add($"ISR {m.IsrPercent:F2}%");
                parts.Add($"{m.DpcsPerSec:F0} DPCs/s");
                parts.Add($"pico {m.SpikeWindowMs}ms: DPC {m.WorstDpcWindowPercent:F2}% / ISR {m.WorstIsrWindowPercent:F2}%");
            }
            if (m.HardPageFaultsPerSec > 0)
                parts.Add($"{m.HardPageFaultsPerSec:F0} hard faults/s");
            if (m.Cpus.Count > 0 && m.Cpus[0].MaxMhz > 0)
                parts.Add($"CPU {m.Cpus[0].CurrentMhz:F0}/{m.Cpus[0].MaxMhz:F0} MHz");
            parts.Add($"timer {m.TimerResolutionMs:F2} ms");
            return string.Join(" · ", parts);
        }

        #endregion

        // ============================================================
        // HANDLERS: OTIMIZAÇÃO DO CRIADOR (COLUNA DIREITA)
        // ============================================================

        private void BtnAtivarTodosCriador_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("OTIMIZAÇÕES", "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; nenhum ajuste foi alterado.");
                return;
            }

            // Marcar o CheckBox NAO dispara o Click — antes "ATIVAR TODOS" so mudava
            // o visual e nao aplicava nada. Marca e dispara o handler de cada item.
            var checks = new System.Windows.Controls.CheckBox[]
            {
                ChkCrBgApps, ChkCrDiag, ChkCrGameBar, ChkCrGdi, ChkCrNdu, ChkCrPcie,
                ChkCrBing, ChkCrPowerThrottle, ChkCrVbs, ChkCrDiskTimeout,
                ChkCrTurboShutdown, ChkCrGameBoost, ChkCrNoReboot, ChkCrAutoStart,
                ChkCrExtremeLatency, ChkCrFsutil, ChkCrGameMode, ChkCrUnpark
            };
            foreach (var chk in checks)
            {
                if (chk == null || !chk.IsEnabled) continue; // operação em andamento neste item
                if (chk.IsChecked != true) chk.IsChecked = true;
                chk.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
        }

        /// <summary>Sincroniza os checkboxes da coluna direita com o estado real do
        /// sistema (antes a pagina abria com todos desmarcados mesmo ja aplicados).
        /// Setar IsChecked aqui nao dispara os handlers: eles escutam Click, nao
        /// Checked/Unchecked.</summary>
        private async Task LoadCreatorTweaksAsync()
        {
            _loadCompleted = false;
            bool loadSucceeded = false;
            try
            {
                // Estas consultas leem varias chaves do Registro; não devem bloquear
                // a thread de layout durante a primeira apresentação do Dashboard.
                var state = await Task.Run(() => (
                    BgApps: SystemTweaks.IsBackgroundAppsDisabled(),
                    Diag: SystemTweaks.IsDiagnosticServicesDisabled(),
                    GameBar: IsGameBarPresenceWriterDisabledOnDisk(),
                    Gdi: SystemTweaks.IsGdiScalingDisabled(),
                    Pcie: SystemTweaks.IsPcieLinkStatePowerManagementDisabled(),
                    Bing: SystemTweaks.IsBingDisabled(),
                    PowerThrottle: SystemTweaks.IsPowerThrottlingDisabled(),
                    Vbs: !SystemTweaks.IsVbsEnabled(),
                    DiskTimeout: SystemTweaks.IsHardDiskDisplayTimeoutDisabled(),
                    NoReboot: SystemTweaks.IsNoAutoRebootEnabled(),
                    Fsutil: SystemTweaks.IsMemoryUsageEnabled(),
                    GameMode: SystemTweaks.IsGamingOptimized(),
                    Latency: GamingLatencyPowerProfile.TryReadCurrentState(out var powerState, out _) &&
                             powerState != null && powerState.AcMinCores >= 100));

                if (_pageCleanedUp) return;
                ChkCrBgApps.IsChecked = state.BgApps;
                ChkCrDiag.IsChecked = state.Diag;
                ChkCrGameBar.IsChecked = state.GameBar;
                ChkCrGdi.IsChecked = state.Gdi;
                ChkCrPcie.IsChecked = state.Pcie;
                ChkCrBing.IsChecked = state.Bing;
                ChkCrPowerThrottle.IsChecked = state.PowerThrottle;
                ChkCrVbs.IsChecked = state.Vbs;
                ChkCrDiskTimeout.IsChecked = state.DiskTimeout;
                ChkCrNoReboot.IsChecked = state.NoReboot;
                ChkCrFsutil.IsChecked = state.Fsutil;
                ChkCrGameMode.IsChecked = state.GameMode;
                ChkCrExtremeLatency.IsChecked = state.Latency;
                loadSucceeded = true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("DashboardTweaks", ex.Message);
            }
            finally
            {
                // Libera os cliques somente se a leitura terminou com sucesso:
                // se falhou, os handlers continuam rejeitando cliques para nao
                // gravar sobre estados desconhecidos.
                _loadCompleted = loadSucceeded;
            }
        }

        private static bool IsGameBarPresenceWriterDisabledOnDisk()
        {
            string system32 = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32");
            return !File.Exists(Path.Combine(system32, "GameBarPresenceWriter.exe"))
                && File.Exists(Path.Combine(system32, "GameBarPresenceWriter.exe.bak"));
        }

        private static bool ReadTraySetting(string valueName) =>
            (int?)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\KitLugia\TraySettings", valueName, null) == 1;

        private void RejectCreatorClickWhileLoading(System.Windows.Controls.CheckBox checkBox, string name)
        {
            checkBox.IsChecked = !(checkBox.IsChecked == true);
            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowError(name, "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        // Executa a escrita fora da UI thread, relê o estado real e so sincroniza o
        // CheckBox com o valor confirmado — sem confiar cegamente no clique.
        private async Task ApplyVerifiedCreatorToggleAsync(
            string name,
            System.Windows.Controls.CheckBox checkBox,
            Action<bool> applyOrRevert,
            Func<bool> verify,
            Action<bool>? onSynced = null,
            Action<bool, bool>? onConfirmed = null)
        {
            if (!_loadCompleted)
            {
                RejectCreatorClickWhileLoading(checkBox, name);
                return;
            }
            if (!checkBox.IsEnabled) return; // operação em andamento neste item

            bool requested = checkBox.IsChecked == true;
            checkBox.IsEnabled = false;
            try
            {
                await Task.Run(() => applyOrRevert(requested));
                bool actual = await Task.Run(verify);
                checkBox.IsChecked = actual;
                onSynced?.Invoke(actual);
                if (actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError(name, "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }
                onConfirmed?.Invoke(requested, actual);
            }
            catch (Exception ex)
            {
                Logger.LogError(name, ex.Message);
                bool actual = !requested;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx) { Logger.LogWarning(name, $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                checkBox.IsChecked = actual;
                onSynced?.Invoke(actual);
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError(name, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }

        private async void ChkCrBgApps_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Apps em Segundo Plano", ChkCrBgApps,
                target => { if (target) SystemTweaks.DisableBackgroundApps(); else SystemTweaks.EnableBackgroundApps(); },
                SystemTweaks.IsBackgroundAppsDisabled);
        }

        private async void ChkCrDiag_Click(object sender, RoutedEventArgs e)
        {
            // Mesmo comando do toggle "Serviços de Diagnóstico" da TweaksPage (DPS/Wdi).
            await ApplyVerifiedCreatorToggleAsync("Serviços de Diagnóstico", ChkCrDiag,
                target => { if (target) SystemTweaks.DisableDiagnosticServices(); else SystemTweaks.EnableDiagnosticServices(); },
                SystemTweaks.IsDiagnosticServicesDisabled);
        }

        private async void ChkCrGameBar_Click(object sender, RoutedEventArgs e)
        {
            // O rotulo fala do GameBarPresenceWriter.exe: usa o mesmo caminho da pagina
            // GameBoost (renomeia .exe -> .bak e restaura), nao o antigo DisableGameBar
            // que mexia em Game Mode/GameDVR.
            var tray = (Application.Current.MainWindow as MainWindow)?.TrayService;
            await ApplyVerifiedCreatorToggleAsync("GameBarPresenceWriter", ChkCrGameBar,
                target =>
                {
                    if (tray != null)
                        tray.SetGameBarPresenceWriterDisabled(target);
                    else
                        Logger.LogWarning("DashboardTweaks", "TrayService indisponivel para GameBarPresenceWriter");
                },
                IsGameBarPresenceWriterDisabledOnDisk);
        }

        private async void ChkCrGdi_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("GDI Scaling", ChkCrGdi,
                target => { if (target) SystemTweaks.DisableGdiScaling(); else SystemTweaks.EnableGdiScaling(); },
                SystemTweaks.IsGdiScalingDisabled);
        }

        private async void ChkCrNdu_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("NDU", ChkCrNdu,
                target => { if (target) SystemTweaks.DisableNDU(); else SystemTweaks.EnableNDU(); },
                SystemTweaks.IsNDUDisabled);
        }

        private async void ChkCrPcie_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("PCIe Link State Power Mgmt", ChkCrPcie,
                target => { if (target) SystemTweaks.DisablePcieLinkStatePowerManagement(); else SystemTweaks.EnablePcieLinkStatePowerManagement(); },
                SystemTweaks.IsPcieLinkStatePowerManagementDisabled);
        }

        private async void ChkCrBing_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Pesquisa Web (Bing)", ChkCrBing,
                target => { if (target) SystemTweaks.ApplyBingTweak(); else SystemTweaks.EnableWebSearch(); },
                SystemTweaks.IsBingDisabled);
        }

        private async void ChkCrPowerThrottle_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Power Throttling", ChkCrPowerThrottle,
                target => { if (target) SystemTweaks.DisablePowerThrottling(); else SystemTweaks.EnablePowerThrottling(); },
                SystemTweaks.IsPowerThrottlingDisabled);
        }

        private async void ChkCrVbs_Click(object sender, RoutedEventArgs e)
        {
            // Mesmo ajuste do toggle de VBS da TweaksPage (DeviceGuard\EnableVirtualizationBasedSecurity).
            // SetVbsEnabled e' deterministico: so grava quando o estado real difere do pedido.
            await ApplyVerifiedCreatorToggleAsync("VBS", ChkCrVbs,
                target =>
                {
                    var result = SystemTweaks.SetVbsEnabled(!target);
                    if (!result.Success)
                        Logger.LogWarning("DashboardTweaks", $"VBS: {result.Message}");
                },
                () => !SystemTweaks.IsVbsEnabled());
        }

        private async void ChkCrDiskTimeout_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Timeout de Disco e Tela", ChkCrDiskTimeout,
                target => { if (target) SystemTweaks.DisableHardDiskDisplayTimeout(); else SystemTweaks.EnableHardDiskDisplayTimeout(); },
                SystemTweaks.IsHardDiskDisplayTimeoutDisabled);
        }

        private async void ChkCrTurboShutdown_Click(object sender, RoutedEventArgs e)
        {
            var tray = (Application.Current.MainWindow as MainWindow)?.TrayService;
            await ApplyVerifiedCreatorToggleAsync("Desligamento Turbo", ChkCrTurboShutdown,
                target =>
                {
                    if (tray != null)
                    {
                        tray.TurboShutdownEnabled = target;
                        tray.SaveSettings();
                    }
                },
                () => ReadTraySetting("TurboShutdown"));
        }

        private async void ChkCrGameBoost_Click(object sender, RoutedEventArgs e)
        {
            var tray = (Application.Current.MainWindow as MainWindow)?.TrayService;
            await ApplyVerifiedCreatorToggleAsync("GameBoost Pro", ChkCrGameBoost,
                target =>
                {
                    if (tray != null)
                    {
                        tray.GamePriorityEnabled = target;
                        tray.SaveSettings();
                    }
                },
                () => ReadTraySetting("GamePriority"));
        }

        private async void ChkCrNoReboot_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Impedir Reinício Automático", ChkCrNoReboot,
                target => { if (target) SystemTweaks.EnableNoAutoReboot(); else SystemTweaks.DisableNoAutoReboot(); },
                SystemTweaks.IsNoAutoRebootEnabled);
        }

        private async void ChkCrAutoStart_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Iniciar com Windows", ChkCrAutoStart,
                target => Services.TrayIconService.SetAutoStart(target),
                Services.TrayIconService.IsAutoStartEnabled,
                actual => ChkStartWithWindows.IsChecked = actual);
        }

        /// <summary>
        /// Auto-start do quick menu do Dashboard. Era um CheckBox SEM handler: o usuario
        /// marcava/desmarcava e nada acontecia (a unica escrita vinha do 1-clique, que
        /// ainda agia sobre o estado do checkbox e apagava as 3 vias por engano).
        /// Agora o clique do usuario e a unica coisa que grava — e o estado real volta
        /// para o checkbox (podem haver 3 vias, nem todas exigem admin).
        /// </summary>
        private async void ChkStartWithWindows_Click(object sender, RoutedEventArgs e)
        {
            if (!_loadCompleted)
            {
                RejectCreatorClickWhileLoading(ChkStartWithWindows, "Iniciar com Windows");
                return;
            }
            if (!ChkStartWithWindows.IsEnabled) return;

            bool requested = ChkStartWithWindows.IsChecked == true;
            ChkStartWithWindows.IsEnabled = false;
            try
            {
                await Task.Run(() => Services.TrayIconService.SetAutoStart(requested));
                bool actual = await Task.Run(Services.TrayIconService.IsAutoStartEnabled);
                ChkStartWithWindows.IsChecked = actual;
                ChkCrAutoStart.IsChecked = actual;
                Logger.Log($"⚙️ Dashboard: Auto-start {(actual ? "ativado" : "desativado")}");
                if (actual != requested)
                {
                    if (Application.Current.MainWindow is MainWindow failed)
                        failed.ShowError("Iniciar com Windows", "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("ChkStartWithWindows_Click", ex.Message);
                bool actual = !requested;
                try { actual = await Task.Run(Services.TrayIconService.IsAutoStartEnabled); }
                catch (Exception verifyEx) { Logger.LogWarning("Iniciar com Windows", $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                ChkStartWithWindows.IsChecked = actual;
                ChkCrAutoStart.IsChecked = actual;
                if (Application.Current.MainWindow is MainWindow failed)
                    failed.ShowError("Iniciar com Windows", ex.Message);
            }
            finally
            {
                ChkStartWithWindows.IsEnabled = true;
            }
        }

        private static bool IsCoreParkingAc100()
        {
            return GamingLatencyPowerProfile.TryReadCurrentState(out var state, out _) &&
                   state != null && state.AcMinCores >= 100;
        }

        private async void ChkCrExtremeLatency_Click(object sender, RoutedEventArgs e)
        {
            bool applied = false, changed = false, restored = false;
            string message = string.Empty;
            await ApplyVerifiedCreatorToggleAsync("Core Parking AC (100%)", ChkCrExtremeLatency,
                target =>
                {
                    if (target) applied = GamingLatencyPowerProfile.TryApplyAcLowLatency(out changed, out message);
                    else restored = GamingLatencyPowerProfile.TryRestore(out message);
                },
                IsCoreParkingAc100,
                onSynced: actual => { _ = RefreshLatencyStatus(); },
                onConfirmed: (requested, _) =>
                {
                    if (requested)
                        MessageBox.Show(message, applied ? (changed ? "Core Parking aplicado" : "Sem alteração") : "Ajuste não aplicado",
                            MessageBoxButton.OK, applied ? MessageBoxImage.Information : MessageBoxImage.Warning);
                    else
                        MessageBox.Show(message, restored ? "Ajuste revertido" : "Reversão pendente",
                            MessageBoxButton.OK, restored ? MessageBoxImage.Information : MessageBoxImage.Warning);
                });
        }

        private async void ChkCrFsutil_Click(object sender, RoutedEventArgs e)
        {
            // ToggleMemoryUsage inverte o valor atual: so chama quando o estado
            // desejado difere do real, para o checkbox nao dessincronizar do registry.
            await ApplyVerifiedCreatorToggleAsync("Otimizar Uso de Memória (Fsutil)", ChkCrFsutil,
                target =>
                {
                    if (target != SystemTweaks.IsMemoryUsageEnabled())
                        SystemTweaks.ToggleMemoryUsage();
                },
                SystemTweaks.IsMemoryUsageEnabled);
        }

        private async void ChkCrGameMode_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedCreatorToggleAsync("Game Mode", ChkCrGameMode,
                target => { if (target) SystemTweaks.ApplyGamingOptimizations(); else SystemTweaks.RevertGamingOptimizations(); },
                SystemTweaks.IsGamingOptimized);
        }

        private void ChkCrUnpark_Click(object sender, RoutedEventArgs e)
        {
            // Sem API de leitura confiavel no Core para o estado de Unpark:
            // RevertUnparkCpuPowerConfig apenas oculta atributos no powercfg, sem
            // restaurar valores, entao nao ha verificacao segura para este toggle.
            if (ChkCrUnpark.IsChecked == true)
                SystemTweaks.UnparkCpuPowerConfig();
            else
                SystemTweaks.RevertUnparkCpuPowerConfig();
        }

        private async Task RefreshLatencyStatus()
        {
            try
            {
                var read = await Task.Run(() =>
                {
                    bool ok = GamingLatencyPowerProfile.TryReadCurrentState(out var state, out string message);
                    return (Ok: ok, State: state, Message: message, Pending: GamingLatencyPowerProfile.HasPendingAdjustment);
                });
                if (_pageCleanedUp) return;
                if (!read.Ok || read.State == null)
                {
                    TxtLatencyStatus.Text = read.Message;
                    return;
                }

                string power = read.State.IsOnAcPower ? "Ligado à tomada (AC)" : "Bateria ou alimentação desconhecida";
                string pending = read.Pending
                    ? "Sim — existe backup reversível do Kit"
                    : "Não";
                TxtLatencyStatus.Text =
                    $"Plano ativo: {read.State.Scheme:B}\n" +
                    $"Core Parking mínimo (AC): {read.State.AcMinCores}%\n" +
                    $"Alimentação atual: {power}\n" +
                    $"Ajuste reversível pendente: {pending}\n\n" +
                    "100% desabilita o algoritmo de Core Parking. O Kit não altera o perfil DC/bateria.";
            }
            catch (Exception ex)
            {
                if (!_pageCleanedUp) TxtLatencyStatus.Text = "Erro ao verificar status: " + ex.Message;
            }
        }
    }
}
