using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Navigation;
using System.Windows.Threading;
using KitLugia.Core;
using KitLugia.GUI.Controls;
using KitLugia.GUI.Pages;
using KitLugia.GUI.Pages.WindowsSettings;
using KitLugia.GUI.Services;
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;

// --- CORREÇÃO DOS ERROS DE AMBIGUIDADE ---
// Estas linhas forçam o código a usar os componentes do WPF
using RadioButton = System.Windows.Controls.RadioButton;
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Logger = KitLugia.Core.Logger;

namespace KitLugia.GUI
{
    /// <summary>
    /// Converter para traduzir status de tarefas para português
    /// </summary>
    public class TaskStatusConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is Services.TaskStatus status)
            {
                return status switch
                {
                    Services.TaskStatus.Running => "Em Execução",
                    Services.TaskStatus.ProgressUpdate => "Em Progresso",
                    Services.TaskStatus.Completed => "Concluído",
                    Services.TaskStatus.Failed => "Falhou",
                    Services.TaskStatus.Cancelled => "Cancelado",
                    _ => status.ToString()
                };
            }
            return value?.ToString() ?? "";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>
    /// Converter para formatar duração em segundos
    /// </summary>
    public class DurationConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is TimeSpan duration)
            {
                int totalSeconds = (int)duration.TotalSeconds;
                if (totalSeconds < 60)
                {
                    return $"{totalSeconds}s";
                }
                else if (totalSeconds < 3600)
                {
                    int minutes = totalSeconds / 60;
                    int seconds = totalSeconds % 60;
                    return seconds > 0 ? $"{minutes}m {seconds}s" : $"{minutes}m";
                }
                else
                {
                    int hours = totalSeconds / 3600;
                    int minutes = (totalSeconds % 3600) / 60;
                    return minutes > 0 ? $"{hours}h {minutes}m" : $"{hours}h";
                }
            }
            return "0s";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>
    /// Converter para mostrar badge de stack apenas quando count > 1
    /// </summary>
    public class StackCountVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is int stackCount)
            {
                return stackCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    // Enum para identificação de páginas (sem dependência de emojis)
    public enum PageType
    {
        Dashboard,
        Tweaks,
        Screen,
        Apps,
        Storage,
        Network,
        Windows,
        Tools,
        GameBoost,
        Services,
        Repairs,
        Drivers,
        Partitions,
        Winboot,
        AdvancedTools,
        Integrity,
        Security,
        Privacy,
        Activation,
        TraySettings,
        Update,
        Diagnostic,
        SystemInfo,
        MacSpoof,
        IsoEditor,
        Server,
        Rufus,
        AdvancedRamCleanSettings,
        AllTweaks,
        ExmTweaks,
        Stutter,
        WinTune,
        QuickInstall,
        Shrink,
        ContextMenu,
        ContextMenuPreview,
        ForceStopUnlock,
        ContextMenuManagerPage,
        ContextMenuAddPage,
        WinpeTools,
        HopsShrink,
        ReinstallPreserve,
        BcdRepair,
        DiskConverter,
        WindowsUpdate,
        StoreRemake,
        Optimization,
        ProcessMonitor,
    }

    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        // Mantem os avisos operacionais compactos no canto superior direito.
        // Mensagens completas continuam no historico/log; o toast e apenas uma previa.
        private const int MaxVisibleToasts = 4;

        // =========================================================
        // FIX: janela maximizada nao preenchia a tela (bordas visiveis).
        // Causa: MaxWidth/MaxHeight presos a WorkArea no XAML. Com WindowChrome,
        // o WPF maximiza em (-8,-8) com tamanho WorkArea+16 (borda de resize fora
        // da tela) e o clamp cortava o overhang -> 8px de gap embaixo/direita e
        // 8px cortados em cima/esquerda. Correcao: remover o clamp e tratar
        // WM_GETMINMAXINFO para definir ptMaxSize/ptMaxPosition a partir da
        // area de trabalho do monitor onde a janela esta.
        // =========================================================
        private const int WM_GETMINMAXINFO = 0x0024;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        private const uint MONITOR_DEFAULTTONEAREST = 2;

        /// <summary>
        /// True quando a janela maximizada deve cobrir APENAS a area de trabalho
        /// (nao cobrir a taskbar). Multi-monitor safe: usa o monitor onde a janela esta.
        /// </summary>
        public static bool MaximizeToWorkArea = true;

        private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);

                // Tamanho maximo de arraste: limita a area de trabalho (nao deixa a janela
                // ficar maior que a tela — substitui o antigo MaxWidth/MaxHeight do XAML)
                mmi.ptMaxTrackSize.X = (int)SystemParameters.WorkArea.Width;
                mmi.ptMaxTrackSize.Y = (int)SystemParameters.WorkArea.Height;

                if (MaximizeToWorkArea)
                {
                    IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                    if (monitor != IntPtr.Zero)
                    {
                        var info = new MONITORINFO();
                        info.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(info);
                        if (GetMonitorInfo(monitor, ref info))
                        {
                            // Maximizada = exatamente a area de trabalho do monitor atual
                            // (posicao (0,0) do work area + tamanho do work area).
                            mmi.ptMaxPosition.X = info.rcWork.Left;
                            mmi.ptMaxPosition.Y = info.rcWork.Top;
                            mmi.ptMaxSize.X = info.rcWork.Right - info.rcWork.Left;
                            mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcWork.Top;
                            handled = true;
                        }
                    }
                }

                System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
            }
            return IntPtr.Zero;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = (System.Windows.Interop.HwndSource?)System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            source?.AddHook(WndProcHook);
        }

        // Típico: 1-6 toasts visíveis simultaneamente
        private Dictionary<string, LugiaToast> _activeToasts = new Dictionary<string, LugiaToast>(6, StringComparer.OrdinalIgnoreCase);
        // ⬇️ NOVO: Rastreia toasts de progresso que podem transicionar para Success/Error
        private Dictionary<string, LugiaToast> _progressToasts = new Dictionary<string, LugiaToast>(4, StringComparer.OrdinalIgnoreCase);
        private TaskCompletionSource<bool>? _confirmCompletionSource;


        private Action<string>? _logHandler;
        private Action<string, string>? _logUpsertHandler;
        private Action? _notificationCountHandler;

        // Tray Icon RAM Monitor
        private TrayIconService? _trayService;
        public TrayIconService? TrayService => _trayService;

        // Timer para o Debounce da pesquisa
        private DispatcherTimer? _searchDebounceTimer;


        private DispatcherTimer? _healthCheckTimer;

        // Single-instance show window signaling
        private System.Threading.EventWaitHandle? _showWindowEvent;
        private System.Threading.Thread? _showWindowMonitor;


        private CancellationTokenSource? _backgroundTasksCts;

        private bool _isShuttingDown;

        // GoodbyeDPI
        private Process? _goodbyeDpiProcess;
        private DispatcherTimer? _goodbyeDpiStatusTimer;
        private string _goodbyeDpiMode = "-2"; // -2 = qualquer país, -1 = Rússia, -3 = EUA
        private bool _goodbyeDpiFragmentation = true; // -a flag
        private bool _goodbyeDpiDNS = false; // -d flag
        private bool _goodbyeDpiAutoStart = false; // Iniciar automaticamente
        private readonly string _goodbyeDpiConfigPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia",
            "goodbyedpi_config.json");
        // Cache do scan externo: o timer de status roda a cada 2s, mas o GetProcessesByName
        // só precisa rodar a cada 10s quando inativo (elimina o pico periódico de CPU no tray)
        private DateTime _goodbyeDpiExternalScanTime = DateTime.MinValue;
        private bool _goodbyeDpiExternalScanResult = false;
        // Detalhe caro (StartTime + WorkingSet + string): atualizado no maximo a cada 10s.
        private string _goodbyeDpiStatusText = "Desativado";
        private DateTime _goodbyeDpiStatusTextTime = DateTime.MinValue;
        public bool GoodbyeDPIActive
        {
            get
            {
                // Verifica se o processo está rodando
                if (_goodbyeDpiProcess != null && !_goodbyeDpiProcess.HasExited)
                    return true;

                // Cache: re-scan externo no máximo a cada 10s
                if ((DateTime.Now - _goodbyeDpiExternalScanTime).TotalSeconds < 10)
                    return _goodbyeDpiExternalScanResult;

                // Verifica se há processo goodbyedpi.exe rodando (caso tenha sido iniciado externamente)
                try
                {

                    var processes = Process.GetProcessesByName("goodbyedpi");
                    try
                    {
                        if (processes.Length > 0)
                        {
                            // Se encontrou processo, atualiza referência
                            _goodbyeDpiProcess = processes[0];
                            // Descarta os demais (se houver mais de um)
                            for (int i = 1; i < processes.Length; i++)
                                processes[i].Dispose();
                            _goodbyeDpiExternalScanTime = DateTime.Now;
                            _goodbyeDpiExternalScanResult = true;
                            return true;
                        }
                    }
                    finally
                    {
                        // Se não encontrou nenhum, descarta todos
                        if (processes.Length == 0)
                        {
                            foreach (var p in processes) p.Dispose();
                        }
                    }
                }
                catch
                {
                    // Ignora erros ao verificar processos
                }

                _goodbyeDpiExternalScanTime = DateTime.Now;
                _goodbyeDpiExternalScanResult = false;
                return false;
            }
        }

        // Verifica status detalhado do GoodbyeDPI
        private string GetGoodbyeDPIStatus()
        {
            try
            {
                var processes = Process.GetProcessesByName("goodbyedpi");
                if (processes.Length == 0)
                    return "Não está rodando";

                var process = processes[0];
                try
                {
                    return $"Rodando (PID: {process.Id}, RAM: {process.WorkingSet64 / 1024 / 1024}MB, Tempo: {process.StartTime:HH:mm:ss})";
                }
                finally
                {
                    foreach (var p in processes) p.Dispose();
                }
            }
            catch (Exception ex)
            {
                return $"Erro ao verificar: {ex.Message}";
            }
        }

        // Constrói argumentos do GoodbyeDPI baseados nas configurações
        private string BuildGoodbyeDPIArguments()
        {
            var args = _goodbyeDpiMode;
            if (_goodbyeDpiFragmentation) args += " -a";
            if (_goodbyeDpiDNS) args += " -d";
            return args;
        }

        // Atualiza menu de contexto com configurações atuais
        private void UpdateGoodbyeDPIMenu()
        {
            // Modo
            MenuModeAny.IsChecked = (_goodbyeDpiMode == "-2");
            MenuModeRussia.IsChecked = (_goodbyeDpiMode == "-1");
            MenuModeUSA.IsChecked = (_goodbyeDpiMode == "-3");

            // Fragmentação
            MenuFragmentationOn.IsChecked = _goodbyeDpiFragmentation;
            MenuFragmentationOff.IsChecked = !_goodbyeDpiFragmentation;

            // DNS
            MenuDNSOn.IsChecked = _goodbyeDpiDNS;
            MenuDNSOff.IsChecked = !_goodbyeDpiDNS;

            // Auto Start
            MenuAutoStart.IsChecked = _goodbyeDpiAutoStart;
        }

        // Salva configurações do GoodbyeDPI em JSON
        private void SaveGoodbyeDPIConfig()
        {
            try
            {
                var config = new
                {
                    Mode = _goodbyeDpiMode,
                    Fragmentation = _goodbyeDpiFragmentation,
                    DNS = _goodbyeDpiDNS,
                    AutoStart = _goodbyeDpiAutoStart
                };

                var directory = System.IO.Path.GetDirectoryName(_goodbyeDpiConfigPath);
                if (!string.IsNullOrEmpty(directory) && !System.IO.Directory.Exists(directory))
                    System.IO.Directory.CreateDirectory(directory!);

                System.IO.File.WriteAllText(_goodbyeDpiConfigPath, System.Text.Json.JsonSerializer.Serialize(config, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Logger.LogError("GoodbyeDPI", $"Erro ao salvar configurações: {ex.Message}");
            }
        }

        // Carrega configurações do GoodbyeDPI de JSON
        private void LoadGoodbyeDPIConfig()
        {
            try
            {
                if (System.IO.File.Exists(_goodbyeDpiConfigPath))
                {
                    var json = System.IO.File.ReadAllText(_goodbyeDpiConfigPath);
                    var config = System.Text.Json.JsonSerializer.Deserialize<GoodbyeDPIConfig>(json);
                    if (config != null)
                    {
                        _goodbyeDpiMode = config.Mode ?? "-2";
                        _goodbyeDpiFragmentation = config.Fragmentation ?? true;
                        _goodbyeDpiDNS = config.DNS ?? false;
                        _goodbyeDpiAutoStart = config.AutoStart ?? false;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("GoodbyeDPI", $"Erro ao carregar configurações: {ex.Message}");
            }
        }

        // Classe para desserialização do JSON
        private class GoodbyeDPIConfig
        {
            public string? Mode { get; set; }
            public bool? Fragmentation { get; set; }
            public bool? DNS { get; set; }
            public bool? AutoStart { get; set; }
        }

        // Botão direito - Abre menu de contexto
        private void BtnGoodbyeDPI_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            UpdateGoodbyeDPIMenu();
            GoodbyeDPIContextMenu.IsOpen = true;
            e.Handled = true;
        }

        // Reinicia GoodbyeDPI com novas configurações
        private async void RestartGoodbyeDPIWithNewSettings()
        {
            try
            {
                if (GoodbyeDPIActive)
                {
                    if (_goodbyeDpiProcess != null && !_goodbyeDpiProcess.HasExited)
                    {
                        _goodbyeDpiProcess.Kill();
                        await Task.Run(() => _goodbyeDpiProcess.WaitForExit(5000));
                        _goodbyeDpiProcess.Dispose();
                        _goodbyeDpiProcess = null;
                    }

                    await Task.Delay(500);
                    ActivateGoodbyeDPI();
                }
                else
                {
                    ShowInfo("📶 GoodbyeDPI", "Ative o GoodbyeDPI para aplicar as novas configurações.");
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        // Ativa GoodbyeDPI (método auxiliar)
        private void ActivateGoodbyeDPI()
        {
            string goodbyeDpiPath = System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "Tools",
                "GoodbyeDPI",
                "goodbyedpi.exe");

            if (!System.IO.File.Exists(goodbyeDpiPath))
            {
                MessageBox.Show(
                    $"❌ Erro: Arquivo goodbyedpi.exe não encontrado!\n\nCaminho: {goodbyeDpiPath}",
                    "Erro",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            _goodbyeDpiProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = goodbyeDpiPath,
                    Arguments = BuildGoodbyeDPIArguments(),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            _goodbyeDpiProcess.Start();
            Logger.Log($"GOODBYEDPI: Reiniciado com novas configurações (PID: {_goodbyeDpiProcess.Id})");
        }

        // Handlers do menu de contexto
        private void GoodbyeDPI_ModeAny_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiMode = "-2";
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 Modo Alterado", "Modo: Qualquer País (-2)");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_ModeRussia_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiMode = "-1";
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 Modo Alterado", "Modo: Rússia (-1)");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_ModeUSA_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiMode = "-3";
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 Modo Alterado", "Modo: EUA (-3)");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_FragmentationOn_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiFragmentation = true;
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 Fragmentação", "Fragmentação: Ativada (-a)");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_FragmentationOff_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiFragmentation = false;
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 Fragmentação", "Fragmentação: Desativada");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_DNSOn_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiDNS = true;
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 DNS Redirection", "DNS Redirection: Ativado (-d)");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_DNSOff_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiDNS = false;
            SaveGoodbyeDPIConfig();
            ShowInfo("📶 DNS Redirection", "DNS Redirection: Desativado");
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_About_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show(
                "GoodbyeDPI - Deep Packet Inspection Circumvention Utility\n\n" +
                "Versão: 0.2.3rc3\n" +
                "Autor: ValdikSS\n\n" +
                "GoodbyeDPI é uma ferramenta de código aberto que contorna\n" +
                "sistemas de DPI (Deep Packet Inspection) para desbloquear\n" +
                "acesso a sites e serviços restritos.\n\n" +
                "Configurações Atuais:\n" +
                $"Modo: {_goodbyeDpiMode}\n" +
                $"Fragmentação: {(_goodbyeDpiFragmentation ? "Ativada (-a)" : "Desativada")}\n" +
                $"DNS Redirection: {(_goodbyeDpiDNS ? "Ativado (-d)" : "Desativado")}\n\n" +
                "GitHub: https://github.com/ValdikSS/GoodbyeDPI",
                "Sobre GoodbyeDPI",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void GoodbyeDPI_RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiMode = "-2"; // Qualquer país
            _goodbyeDpiFragmentation = true; // Ativada
            _goodbyeDpiDNS = false; // Desativado
            _goodbyeDpiAutoStart = false; // Desativado

            ShowSuccess("📶 Padrões Restaurados", "Configurações restauradas para os valores padrão:\n\nModo: Qualquer País (-2)\nFragmentação: Ativada (-a)\nDNS Redirection: Desativado\nIniciar Automaticamente: Desativado");
            SaveGoodbyeDPIConfig();
            RestartGoodbyeDPIWithNewSettings();
        }

        private void GoodbyeDPI_AutoStart_Click(object sender, RoutedEventArgs e)
        {
            _goodbyeDpiAutoStart = MenuAutoStart.IsChecked;
            SaveGoodbyeDPIConfig();
            
            if (_goodbyeDpiAutoStart)
            {
                ShowInfo("📶 Auto-Start Ativado", "O GoodbyeDPI será iniciado automaticamente ao abrir o KitLugia.");
            }
            else
            {
                ShowInfo("📶 Auto-Start Desativado", "O GoodbyeDPI não será iniciado automaticamente.");
            }
        }

        public bool StartMinimized => (Application.Current as App)?.StartMinimized ?? false;
        private bool _uiDeferredInit = false;

        private void EnsureUIInitialized()
        {
            if (_uiDeferredInit) return;
            _uiDeferredInit = true;

            // Defer search engine init to Background so the splash screen renders first
            Dispatcher.BeginInvoke(new Action(() => SearchEngine.Initialize()), DispatcherPriority.Background);

            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchDebounceTimer.Tick += SearchDebounce_Tick;

            _goodbyeDpiStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _goodbyeDpiStatusTimer.Tick += (s, e) =>
            {
                // Leitura barata (cache 10s); o detalhe caro (StartTime/WorkingSet)
                // so e recalculado quando o cache do detalhe expira.
                bool active = GoodbyeDPIActive;
                OnPropertyChanged(nameof(GoodbyeDPIActive));
                if (BtnGoodbyeDPI != null)
                {
                    if (!active)
                    {
                        _goodbyeDpiStatusText = "Desativado";
                        _goodbyeDpiStatusTextTime = DateTime.Now;
                    }
                    else if ((DateTime.Now - _goodbyeDpiStatusTextTime).TotalSeconds >= 10)
                    {
                        _goodbyeDpiStatusText = $"Ativado - {GetGoodbyeDPIStatus()}";
                        _goodbyeDpiStatusTextTime = DateTime.Now;
                    }
                    BtnGoodbyeDPI.ToolTip = $"GoodbyeDPI - {_goodbyeDpiStatusText}";
                }
            };
            // Se OnIntroFinished já foi executado (ex: StartMinimized), inicia o timer agora
            if (_introCompleted) _goodbyeDpiStatusTimer.Start();

            MainFrame.Navigate(new DashboardPage());
            if (BtnDashboard != null) BtnDashboard.IsChecked = true;
            while (MainFrame.NavigationService.CanGoBack)
                MainFrame.NavigationService.RemoveBackEntry();

            if (GlobalConsolePanel != null)
                GlobalConsolePanel.RequestClose += (s, e) => { GlobalConsolePanel.Visibility = Visibility.Collapsed; };
            if (LegacyTerminalPanel != null)
                LegacyTerminalPanel.RequestClose += (s, e) => { LegacyTerminalPanel.Visibility = Visibility.Collapsed; };

            UpdateDebugMenuVisibility(false);
        }

        public MainWindow()
        {
            InitializeComponent();

            // GARANTIA DE ELEVAÇÃO: o app.manifest declara requireAdministrator, então
            // o Windows SÓ deixa o Kit abrir elevado (UAC no clique manual, RunLevel.Highest
            // na task de auto-start). Este log é a prova em cada sessão — e o alerta cobre
            // o caso improvável de o exe rodar SEM o manifesto (AV que reempacota, flag de
            // compatibilidade): todo o Kit assume admin (registro, serviços, takeownership)
            // e rodar de-elevado teria que ser tratado como anomalia, não como modo de uso.
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                bool elevated = new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                if (elevated)
                    KitLugia.Core.Logger.Log("🛡️ Sessão elevada (Administrador) — manifest requireAdministrator OK");
                else
                    KitLugia.Core.Logger.LogWarning("Elevação", "⚠️ Kit rodando SEM elevação — manifesto requireAdministrator não foi respeitado (AV/reempacotamento?). Funcionalidades de registro/serviço podem falhar.");
            }
            catch { }

            _backgroundTasksCts = new CancellationTokenSource();

            // Defer GoodbyeDPI config load — not needed for tray icon startup
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { LoadGoodbyeDPIConfig(); }
                catch (Exception ex) { Logger.Log($"⚠️ Erro GoodbyeDPI init: {ex.Message}"); }
            }), DispatcherPriority.Background);

            // FIX "clicou e o kit travou": o gerenciador de tarefas custa 1-3s NA UI THREAD
            // (InitializeComponent de XAML gigante + JIT de todas as partials) na PRIMEIRA
            // abertura. Pré-aquecemos a janela oculta em idle — o clique vira Show()+Activate().
            //
            // O delay era de 30 SEGUNDOS fixos: quem clicava antes disso (o caso comum logo
            // depois de abrir o kit) pegava cold-start e a otimização não valia de nada.
            // Agora o piso é curto e quem manda é a prioridade: ApplicationIdle só roda quando
            // o dispatcher está vazio, então isto NUNCA atrasa o carregamento do kit.
            // Idempotente: se o usuário clicar antes, o Prewarm não faz nada.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(4));
                    await Dispatcher.InvokeAsync(
                        () => Windows.TaskManager.KitTaskManagerWindow.Prewarm(),
                        DispatcherPriority.ApplicationIdle);
                }
                catch { }
            });

            // Conecta o Logger do Core ao Console da GUI
            _logHandler = (msg) => ConsoleManager.WriteLine(msg);
            KitLugia.Core.Logger.OnLogReceived += _logHandler;
            _logUpsertHandler = (key, msg) => ConsoleManager.UpsertLine(key, msg);
            KitLugia.Core.Logger.OnLogUpsertReceived += _logUpsertHandler;

            // Conecta o contador de notificações
            _notificationCountHandler = UpdateNotificationBadge;
            NotificationHistoryManager.OnCountChanged += _notificationCountHandler;


            Services.BackgroundTaskTracker.Instance.TaskStatusChanged += BackgroundTaskTracker_TaskStatusChanged;
            Services.BackgroundTaskTracker.Instance.PropertyChanged += BackgroundTaskTracker_PropertyChanged;

            // (RequestClose subscriptions moved to EnsureUIInitialized)

            // --- TRAY ICON: Inicializa o Monitor de RAM ---
            _trayService = new TrayIconService();
            _trayService.OnOpenMainWindow += () =>
            {
                Dispatcher.Invoke(() =>
                {
                    _trayService?.ResumeMonitoring(); // Retomar timers ao mostrar janela
                    EnsureUIInitialized();
                    // Garante MainFrame visível antes de Show() - mesmo que Window_Loaded
                    // ainda não tenha sido chamado (MainFrame começa Opacity=0 no XAML)
                    if (MainFrame != null)
                    {
                        MainFrame.BeginAnimation(Frame.OpacityProperty, null);
                        MainFrame.Opacity = 1;
                    }
                    Show();
                    WindowState = WindowState.Normal;
                    Activate();
                    Focus();
                });
            };
            _trayService.OnOpenSettings += () =>
            {
                Dispatcher.Invoke(() =>
                {
                    EnsureUIInitialized();
                    if (MainFrame != null)
                    {
                        MainFrame.BeginAnimation(Frame.OpacityProperty, null);
                        MainFrame.Opacity = 1;
                    }
                    Show();
                    WindowState = WindowState.Normal;
                    Activate();
                    Focus();
                    NavigateToPage(PageType.TraySettings);
                });
            };
            // Tray -> abre o Kit Task Manager (mesma defensiva do topbar: uma
            // falha ao abrir o gerenciador NUNCA derruba o kit).
            _trayService.OnOpenTaskManager += () =>
            {
                try
                {
                    var w = Windows.TaskManager.KitTaskManagerWindow.OpenOrActivate(this);
                    w.Show();
                    Logger.Log("[KIT TASK MANAGER] Aberto pelo menu da bandeja.");
                }
                catch (Exception ex)
                {
                    try
                    {
                        Windows.TaskManager.KitTaskManagerWindow.DiscardBrokenInstance();
                        Logger.LogError("TrayTaskManager", $"Falha ao abrir gerenciador: {ex}");
                    }
                    catch { }
                }
            };
            // Tray -> atalhos de navegacao do menu (resolvidos aqui, porque a
            // TAG e' o contrato entre o TrayIconService e a MainWindow).
            _trayService.OnNavigateTo += tag =>
            {
                Dispatcher.Invoke(() =>
                {
                    switch (tag)
                    {
                        case "busca":
                            ShowAndActivateFromTray();
                            FocusGlobalSearch();
                            break;
                        case "diagnostico":
                            ShowAndActivateFromTray();
                            NavigateToPage(PageType.Diagnostic);
                            break;
                        case "aplicativos":
                            ShowAndActivateFromTray();
                            NavigateToPage(PageType.Apps);
                            break;
                        case "reparos":
                            ShowAndActivateFromTray();
                            NavigateToPage(PageType.Repairs);
                            break;
                        case "tweaks":
                            ShowAndActivateFromTray();
                            NavigateToPage(PageType.Tweaks);
                            break;
                        // Config de RAM = pagina do monitor/limitador; Config do Kit
                        // = a mesma que a engrenagem abre (SettingsPage).
                        case "cfg_ram":
                            ShowAndActivateFromTray();
                            NavigateToPage(PageType.TraySettings);
                            break;
                        case "cfg_kit":
                            try
                            {
                                ShowAndActivateFromTray();
                                CleanupAndNavigate(new SettingsPage());
                            }
                            catch (Exception ex)
                            {
                                Logger.LogError("TraySettingsKit", $"Erro: {ex.Message}");
                            }
                            break;
                    }
                });
            };
            // Defer heavy tray init to Background priority so window appears faster
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    _trayService.Initialize();
                }
                catch (Exception ex)
                {
                    Logger.Log($"⚠️ Erro na inicialização do TrayIconService: {ex.Message}");
                }
            }), DispatcherPriority.Background);


            // O GameBoost continua funcionando mesmo com a janela minimizada
            // Logs rotativos de foreground foram removidos para evitar acumulo

            // --- AUTO-START: Garante que o app inicie com o Windows se o Tray estiver ativo ---

            // IsAutoStartEnabled() detecta o mismatch e retorna false. Nesse caso, re-registramos
            // automaticamente com o caminho atual para que o auto-start não suma silenciosamente.
            // Move Process.MainModule.FileName (~10-100ms Win32 query) to background thread.
            var trayActive = TrayIconService.IsTrayEnabledStatic();
            if (trayActive)
            {
                Logger.Log($"Tray ativo: true");

                _ = Task.Run(() =>
                {
                    try
                    {
                        var currentPath = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                        Logger.Log($"KitLugia iniciado: {currentPath}");

                        // BUG CORRIGIDO (04/10/2026): aqui rodava SetAutoStart(true) INCONDICIONAL.
                        // Como o ícone do tray é sempre visível, trayActive é true em TODOS os
                        // starts — inclusive quando o usuário tinha DESLIGADO o auto-start de
                        // propósito. Resultado: o app ressuscitava sozinho o auto-start que o
                        // usuário tinha desligado, um start após o outro.
                        // O método correto é EnsureAutoStartMethods(): ele reconfigura quando
                        // existe entrada viva/preferência ativa, REGISTRA na 1ª execução e
                        // RESPITA a preferência desligada (valor 0 gravado).
                        // É executado uma única vez durante a inicialização da janela e
                        // protegido por lock contra alterações simultâneas feitas pela UI.
                        TrayIconService.EnsureAutoStartMethods();
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });
                

                // Health check deferred to idle priority — don't block tray startup
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _healthCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _healthCheckTimer.Tick += (s, e) =>
                    {
                        _healthCheckTimer?.Stop();
                        if (_trayService != null && !_trayService.IsTrayIconHealthy())
                        {
                            Logger.Log("❌ Tray Icon não está saudável, tentando recuperar...");
                            if (_trayService.RecoverTrayIcon())
                            {
                                Logger.Log("✅ Tray Icon recuperado com sucesso");
                            }
                            else
                            {
                                Logger.Log("❌ Falha na recuperação do Tray Icon");
                            }
                        }
                        else
                        {
                            // LogOnce: o TrayIconService também faz este check — sem a
                            // chave compartilhada a linha saía duplicada no mesmo segundo.
                            Logger.LogOnce("tray|saudavel", "✅ Tray Icon está saudável", heartbeatSeconds: 3600);
                        }
                    };
                    _healthCheckTimer.Start();
                }), DispatcherPriority.Background);
            }


            // O token e' CAPTURADO numa local: o Shutdown/Close zera _backgroundTasksCts
            // (ver OnClosed) e esta task ainda pode estar no Task.Delay -> reler o campo
            // dava NullReferenceException em thread de fundo.
            var startupCts = _backgroundTasksCts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), startupCts.Token); // Espera 10s para iniciar
                    if (!startupCts.Token.IsCancellationRequested)
                    {
                        await GitHubUpdater.StartAutoUpdateCheck();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Task foi cancelada, não fazer nada
                }
                catch (NullReferenceException)
                {
                    // Fechamento no meio da espera.
                }
            }, startupCts.Token);

            // --- RETENÇÃO DE BACKUPS: FileBackup cresce sem limite (chegou a 13 GB —
            // um jogo só). UMA vez por arranque, 60s depois de subir, apaga backups
            // grandes vencidos (padrão: 7 dias) e aplica teto total (padrão 2 GB).
            // RegBackup/.reg e backups pequenos nunca são tocados.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(60), startupCts.Token);
                    if (!startupCts.Token.IsCancellationRequested)
                        DeepUninstaller.CleanupBackupRetention();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Logger.LogError("BackupRetention", ex.ToString());
                }
            }, startupCts.Token);

            // --- INTELLIGENT MEMORY CLEANER: Limpeza baseada em limite de memória ---
            // Teto persistido (TraySettings\KitMemoryLimitMB, padrao 200MB) — ajustavel na
            // pagina TraySettings ("Teto"). Sem ele, o limite era hardcoded.
            AggressiveMemoryCleaner.StartIntelligentMonitoring(30, TrayIconService.GetKitMemoryLimitStatic()); // Verifica a cada 30s
            Logger.Log("🧹 MemoryCleaner inteligente iniciado - Verificação: 30s");

            if (!StartMinimized)
            {
                // --- MODO DESENVOLVEDOR: Inicializa com menu de debug OCULTO por padrão ---
                UpdateDebugMenuVisibility(false);
            }

            // --- NAMED EVENT: Permite que uma segunda instância sinalize para mostrar a janela ---
            _showWindowEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "Global\\KitLugia_ShowWindow");
            // BUG CORRIGIDO (25/10/2026): a condicao do while relia `_backgroundTasksCts`
            // e o OnClosed zera o campo DEPOIS de cancelar. A thread acordava do WaitOne(1s)
            // e estourava NullReferenceException na thread de fundo a cada fechamento —
            // o log real tinha "[APP] UnhandledException (background):
            // System.NullReferenceException at MainWindow.<.ctor>b__62_16()" em 20/10,
            // 22/10 e 24/10 (~01-02h, uma por encerramento). O token fica em local.
            var showWindowToken = _backgroundTasksCts.Token;
            _showWindowMonitor = new System.Threading.Thread(() =>
            {
                // O evento nomeado é o gatilho real. Espera sem timeout evita acordar
                // a thread a cada segundo quando nenhuma segunda instância solicita UI.
                var waits = new System.Threading.WaitHandle[] { _showWindowEvent, showWindowToken.WaitHandle };
                while (!showWindowToken.IsCancellationRequested)
                {
                    try
                    {
                        int signaled = System.Threading.WaitHandle.WaitAny(waits);
                        if (signaled == 1) break;
                        if (signaled == 0 && !showWindowToken.IsCancellationRequested)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                EnsureUIInitialized();
                                Show();
                                WindowState = WindowState.Normal;
                                Activate();
                                Focus();
                            });
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            }) { IsBackground = true, Name = "ShowWindowMonitor" };
            _showWindowMonitor.Start();
        }

        // =========================================================
        // MÉTODO PÚBLICO PARA ABRIR O TERMINAL LEGACY
        // (Chamado pela Dashboard e pela página Sobre)
        // =========================================================
        public void OpenLegacyTerminal()
        {
            if (LegacyTerminalPanel != null)
            {
                LegacyTerminalPanel.Visibility = Visibility.Visible;
                // Opcional: Focar no input se o controle suportar
            }
        }

        #region LIVE SEARCH (PESQUISA GLOBAL)

        private void TxtGlobalSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _searchDebounceTimer?.Stop();
            _searchDebounceTimer?.Start();
        }

        private void SearchDebounce_Tick(object? sender, EventArgs e)
        {
            _searchDebounceTimer?.Stop();
            PerformLiveSearch(TxtGlobalSearch.Text);
        }

        private void PerformLiveSearch(string query)
        {
            // Resultados SEMPRE na pagina cheia (lado direito), nunca no mini-popup.
            if (string.IsNullOrWhiteSpace(query))
            {
                if (SearchPopup != null) SearchPopup.IsOpen = false;
                if (MainFrame.Content is GlobalSearchPage emptyPage)
                    emptyPage.UpdateSearch(query);
                return;
            }

            // Ja na pagina de busca: atualiza in-place (sem recriar a pagina —
            // esse era o freeze ao digitar).
            if (MainFrame.Content is GlobalSearchPage searchPage)
            {
                if (SearchPopup != null) SearchPopup.IsOpen = false;
                searchPage.UpdateSearch(query);
                return;
            }

            // Fora dela: navega UMA vez; as proximas teclas caem no ramo acima.
            // O Navigate e sincrono, entao o proximo debounce ja enxerga a pagina.
            if (SearchPopup != null) SearchPopup.IsOpen = false;
            SearchProviders.EnsureRegistered();
            UncheckAllNavButtons();
            CleanupAndNavigate(new GlobalSearchPage(query));
        }

        private void TxtGlobalSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Navegação por setas no popup de pesquisa
            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                if (SearchPopup == null || !SearchPopup.IsOpen || LstSearchResults == null)
                    return;

                e.Handled = true;
                int count = LstSearchResults.Items.Count;
                if (count == 0) return;

                int current = LstSearchResults.SelectedIndex;
                int next = e.Key == Key.Down
                    ? (current < count - 1 ? current + 1 : 0)
                    : (current > 0 ? current - 1 : count - 1);

                LstSearchResults.SelectedIndex = next;
                LstSearchResults.ScrollIntoView(LstSearchResults.SelectedItem);
                return;
            }

            if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(TxtGlobalSearch.Text))
                return;

            e.Handled = true;
            if (SearchPopup != null) SearchPopup.IsOpen = false;

            if (MainFrame.Content is GlobalSearchPage searchPage)
                searchPage.UpdateSearch(TxtGlobalSearch.Text);
            else
            {
                SearchProviders.EnsureRegistered();
                UncheckAllNavButtons();
                CleanupAndNavigate(new GlobalSearchPage(TxtGlobalSearch.Text));
            }
        }

        // 🎮 Atalhos de teclado globais
        /// <summary>
        /// Foca a barra de busca global. Usado pelo atalho de teclado e pelo
        /// item "Busca Global" do menu da bandeja.
        /// </summary>
        private void FocusGlobalSearch()
        {
            try
            {
                if (SearchPopup != null && SearchPopup.IsOpen) SearchPopup.IsOpen = false;
                TxtGlobalSearch?.Focus();
                TxtGlobalSearch?.SelectAll();
            }
            catch (Exception ex) { Logger.LogWarning("MainWindow.FocusGlobalSearch", ex.Message); }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Ctrl+F / Ctrl+K: focar barra de pesquisa
            // (as mensagens de "página não encontrada" do app citavam Ctrl+K,
            //  mas so o Ctrl+F estava implementado — os dois funcionam agora)
            if ((e.Key == Key.F || e.Key == Key.K) && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                FocusGlobalSearch();
                return;
            }

            // Esc: voltar ao Dashboard (ou fechar popup se aberto)
            if (e.Key == Key.Escape)
            {
                if (SearchPopup != null && SearchPopup.IsOpen)
                {
                    SearchPopup.IsOpen = false;
                    e.Handled = true;
                    return;
                }

                if (MainFrame.Content is not DashboardPage)
                {
                    e.Handled = true;
                    UncheckAllNavButtons();
                    NavigateToPage(PageType.Dashboard);
                }
                return;
            }

            // F5: recarregar página atual
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                if (MainFrame.Content is Page currentPage)
                {
                    var pageType = GetPageTypeFromContent(currentPage);
                    if (pageType.HasValue)
                    {
                        CleanupAndNavigate(GetPageInstance(pageType.Value));
                    }
                }
                return;
            }

            // Ctrl+R: recarregar (alias para F5)
            if (e.Key == Key.R && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                var pageType = MainFrame.Content is Page p ? GetPageTypeFromContent(p) : null;
                if (pageType.HasValue)
                {
                    CleanupAndNavigate(GetPageInstance(pageType.Value));
                }
                return;
            }
        }

        private static PageType? GetPageTypeFromContent(Page page)
        {
            return page switch
            {
                DashboardPage => PageType.Dashboard,
                TweaksPage => PageType.Tweaks,
                AppsPage => PageType.Apps,
                CleanupPage => PageType.Storage,
                NetworkPage => PageType.Network,
                WindowsPage => PageType.Windows,
                ServicesPage => PageType.Services,
                RepairsPage => PageType.Repairs,
                DriversPage => PageType.Drivers,
                PartitionsPage => PageType.Partitions,
                TraySettingsPage => PageType.TraySettings,
                IntegrityPage => PageType.Integrity,
                GameBoostPage => PageType.GameBoost,
                DiagnosticPage => PageType.Diagnostic,
                ContextMenuPage => PageType.ContextMenu,
                ContextMenuPreviewPage => PageType.ContextMenuPreview,
                ContextMenuManagerPage => PageType.ContextMenuManagerPage,
                ContextMenuAddPage => PageType.ContextMenuAddPage,
                ForceStopUnlockPage => PageType.ForceStopUnlock,
                WinpeToolsPage => PageType.WinpeTools,
                HopsShrinkPage => PageType.HopsShrink,
                ReinstallPreservePage => PageType.ReinstallPreserve,
                _ => null
            };
        }

        private static Page GetPageInstance(PageType type)
        {
            return type switch
            {
                PageType.Dashboard => new DashboardPage(),
                PageType.Tweaks => new TweaksPage(),
                PageType.Screen => new ScreenPage(),
                PageType.Apps => new AppsPage(),
                PageType.Storage => new CleanupPage(),
                PageType.Network => new NetworkPage(),
                PageType.Windows => new WindowsPage(),
                PageType.Tools => new ToolsPage(0),
                PageType.Optimization => new OptimizationPage(),
                PageType.Services => new ServicesPage(),
                PageType.Repairs => new RepairsPage(),
                PageType.Drivers => new DriversPage(),
                PageType.Partitions => new PartitionsPage(),
                PageType.Winboot => new WinbootPage(),
                PageType.BcdRepair => new BcdRepairPage(),
                PageType.DiskConverter => new DiskConverterPage(),
                PageType.AdvancedTools => new AdvancedToolsPage(),
                PageType.IsoEditor => new IsoEditorPage(),
                PageType.TraySettings => new TraySettingsPage(),
                PageType.Integrity => new IntegrityPage(),
                PageType.Security => new SecurityPage(),
                PageType.Privacy => new PrivacyPage(),
                PageType.Activation => new ActivationPage(),
                PageType.Update => new UpdatePage(),
                PageType.GameBoost => new GameBoostPage(),
                PageType.Diagnostic => new DiagnosticPage(),
                PageType.SystemInfo => new SystemInfoPage(),
                PageType.MacSpoof => new MacSpoofPage(),
                PageType.Server => new ServerPage(),
                PageType.Rufus => new RufusPage(),
                PageType.AdvancedRamCleanSettings => new AdvancedRamCleanSettingsPage(),
                PageType.AllTweaks => new AllTweaksPage(),
                PageType.ExmTweaks => new ExmTweaksPage(),
                PageType.Stutter => new StutterPage(),
                PageType.WinTune => new WinTunePage(),
                PageType.QuickInstall => new QuickInstallPage(),
                PageType.Shrink => new ShrinkPage(),
                PageType.ContextMenu => new ContextMenuPage(),
                PageType.ContextMenuPreview => new ContextMenuPreviewPage(),
                PageType.ContextMenuManagerPage => new ContextMenuManagerPage(),
                PageType.ContextMenuAddPage => new ContextMenuAddPage(),
                PageType.ForceStopUnlock => new ForceStopUnlockPage(),
                PageType.WinpeTools => new WinpeToolsPage(),
                PageType.HopsShrink => new HopsShrinkPage(),
                PageType.ReinstallPreserve => new ReinstallPreservePage(),
                PageType.WindowsUpdate => new WindowsUpdatePage(),
                PageType.StoreRemake => new Pages.WindowsSettings.StoreRemakePage(),
                PageType.ProcessMonitor => new ProcessMonitorPage(),
                _ => new DashboardPage()
            };
        }

        private async void LstSearchResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstSearchResults.SelectedItem is not GlobalSearchResult result)
                return;

            LstSearchResults.SelectedItem = null;
            TxtGlobalSearch.Text = "";
            if (SearchPopup != null) SearchPopup.IsOpen = false;

            await ExecuteGlobalSearchResultAsync(result);
        }

        /// <summary>
        /// Executa um resultado da pesquisa global (navegação, tweak ou ação).
        /// </summary>
        public async Task ExecuteGlobalSearchResultAsync(GlobalSearchResult item)
        {
            if (item.Type == SearchResultType.Navigation)
            {
                if (!string.IsNullOrEmpty(item.NavigationTag))
                    NavigateToPage(item.NavigationTag);
                return;
            }

            try
            {
                if (item.Title.Contains("Reiniciar", StringComparison.OrdinalIgnoreCase) ||
                    item.Title.Contains("MPO", StringComparison.OrdinalIgnoreCase))
                {
                    if (!await ShowConfirmationDialog($"Executar '{item.Title}'?"))
                        return;
                }

                string taskId = BackgroundTaskTracker.Instance.RegisterTask($"Executando: {item.Title}", "GlobalSearch");

                (bool success, string message) result = (false, "");

                await Task.Run(async () =>
                {
                    if (item.ExecuteActionAsync != null)
                        result = await item.ExecuteActionAsync.Invoke().ConfigureAwait(false);
                    else if (item.ExecuteAction != null)
                        result = item.ExecuteAction.Invoke();

                    if (item.IsToggle)
                    {
                        try
                        {
                            // Invalida o cache e rele pelo StateKey (1 passada TTL);
                            // so cai no CheckState direto se o item nao tem chave.
                            SearchEngine.InvalidateStates();
                            if (!string.IsNullOrEmpty(item.StateKey))
                                item.IsActive = SearchEngine.QueryState(item.StateKey);
                            else if (item.CheckState != null)
                                item.IsActive = item.CheckState.Invoke();
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                });

                BackgroundTaskTracker.Instance.CompleteTask(taskId, result.success, result.message);

                if (result.success)
                    ShowSuccess("CONCLUÍDO", result.message);
                else
                    ShowInfo("ATENÇÃO", result.message);
            }
            catch (Exception ex)
            {
                ShowError("ERRO CRÍTICO", ex.Message);
            }
        }
        #endregion

        #region SISTEMA DE NAVEGAÇÃO

        public bool IsNavigationLocked { get; set; } = false;
        private bool _isCleanedUp;

        // Guarda single-flight: cliques rapidos nao empilham construcoes pesadas de pagina
        // (InitializeComponent + JIT) na UI thread — causa do "travou" em CPU antiga.
        private bool _isNavigating = false;
        // Trim pos-navegacao cancelavel: trocar de aba 2x rapido cancela o trim anterior.
        private System.Threading.CancellationTokenSource? _navTrimCts;

        private static readonly Dictionary<string, PageType> NavTagMap = new()
        {
            ["🏠"] = PageType.Dashboard,
            ["⚡"] = PageType.Tweaks,
            ["📱"] = PageType.Apps,
            ["💿"] = PageType.Storage,
            ["🌐"] = PageType.Network,
            ["🪟"] = PageType.Windows,
            ["🛡️"] = PageType.Services,
            ["🔧"] = PageType.Repairs,
            ["💾"] = PageType.Drivers,
            ["💽"] = PageType.Partitions,
            ["🧰"] = PageType.Integrity,
            ["🛠️"] = PageType.WinpeTools,
            ["🧪"] = PageType.HopsShrink,
            ["🔔"] = PageType.TraySettings,
            ["🚀"] = PageType.GameBoost,
            ["🔬"] = PageType.Diagnostic,
            ["🩺"] = PageType.BcdRepair,
            ["🔀"] = PageType.DiskConverter,
        };

        /// <summary>
        /// Expande/cola o grupo de opcoes de disco na barra lateral.
        /// Criado em 03/10/2026: as 4 paginas de disco (WinPE Tools, Fresh Install, Reparar
        /// Boot/BCD, Conversor MBR/GPT) ficavam sempre abertas e quebravam a barra lateral.
        /// Agora "Gerenciar Discos" fica sempre visivel e as extras ficam sob a seta.
        /// </summary>
        private void BtnDiscosExpand_Click(object sender, RoutedEventArgs e)
        {
            if (PanelDiscosExtras == null || BtnDiscosExpand == null) return;
            bool open = PanelDiscosExtras.Visibility != Visibility.Visible;
            SetDiscosExtrasExpanded(open);
        }

        private void SetDiscosExtrasExpanded(bool open)
        {
            if (PanelDiscosExtras == null || BtnDiscosExpand == null) return;
            PanelDiscosExtras.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            // Tag dirige o RotateTransform do chevron no NavExpandButtonStyle (0=recolhido, 1=aberto)
            BtnDiscosExpand.Tag = open ? "1" : "0";
        }

        private void NavButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsNavigationLocked)
            {
                if (sender is RadioButton rb)
                {
                    rb.IsChecked = false;
                    UpdateNavButtonsSelection();
                }
                ShowError("NAVEGAÇÃO BLOQUEADA", "Uma operação crítica de disco está em curso. Aguarde a conclusão para trocar de página.");
                return;
            }

            if (sender is RadioButton btn && btn.Tag is string tag)
            {
                if (TxtGlobalSearch != null) TxtGlobalSearch.Text = "";
                if (NavTagMap.TryGetValue(tag, out var pageType))
                    NavigateToPage(pageType);
                else
                    ShowInfo("PÁGINA NÃO ENCONTRADA", "Este atalho não corresponde a nenhuma página do kit. Use o menu lateral ou a busca (Ctrl+K).");
            }
        }

        // Troca de pagina instantanea em PC fraco: sem animacao de escala por padrao
        // (UiPerformance.NavigationAnimationEnabled). A animacao concorria com a
        // construcao/layout da pagina nova e gerava jank em CPU antiga + SSD lento.
        private void MainFrame_Navigated(object sender, NavigationEventArgs e)
        {
            if (MainFrame.Content is not Page page)
                return;

            if (!UiPerformance.NavigationAnimationEnabled || !_introCompleted)
            {
                page.RenderTransform = null;
                return;
            }

                // Animação de fade-in com scale leve
                page.RenderTransform = new ScaleTransform(0.98, 0.98, 0.5, 0.5);

                var scaleIn = new DoubleAnimation
                {
                    From = 0.98,
                    To = 1.0,
                    Duration = TimeSpan.FromMilliseconds(250),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                if (page.RenderTransform is ScaleTransform scaleTrans)
                {
                    scaleTrans.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn);
                    scaleTrans.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn);
                }
        }

        private void UpdateNavButtonsSelection()
        {
            if (MainFrame.Content is DashboardPage) BtnDashboard.IsChecked = true;
            else if (MainFrame.Content is TweaksPage) BtnTweaks.IsChecked = true;
            else if (MainFrame.Content is AppsPage) BtnApps.IsChecked = true;
            else if (MainFrame.Content is CleanupPage) BtnStorage.IsChecked = true;
            else if (MainFrame.Content is NetworkPage) BtnNetwork.IsChecked = true;
            else if (MainFrame.Content is WindowsPage) BtnGames.IsChecked = true;
            else if (MainFrame.Content is ServicesPage) BtnServices.IsChecked = true;
            else if (MainFrame.Content is RepairsPage) BtnRepairs.IsChecked = true;
            else if (MainFrame.Content is DriversPage) BtnDrivers.IsChecked = true;
            else if (MainFrame.Content is PartitionsPage) BtnPartitions.IsChecked = true;
            else if (MainFrame.Content is BcdRepairPage) BtnBcdRepair.IsChecked = true;
            else if (MainFrame.Content is DiskConverterPage) BtnDiskConverter.IsChecked = true;
            else if (MainFrame.Content is WinpeToolsPage) { SetDiscosExtrasExpanded(true); BtnWinpeTools.IsChecked = true; }
            else if (MainFrame.Content is HopsShrinkPage) { SetDiscosExtrasExpanded(true); BtnHopsShrink.IsChecked = true; }
            // Fresh Install: sem atalho na sidebar (nao testado), mas se o usuario chegar pelo
            // Dashboard a categoria "Gerenciar Discos" ainda abre, para nao esconder onde ele esta.
            else if (MainFrame.Content is ReinstallPreservePage) { SetDiscosExtrasExpanded(true); }
            else if (MainFrame.Content is TraySettingsPage) { if (BtnTray != null) BtnTray.IsChecked = true; }
            else if (MainFrame.Content is IntegrityPage) { if (BtnIntegrity != null) BtnIntegrity.IsChecked = true; }
            else if (MainFrame.Content is GameBoostPage) { if (BtnGameBoost != null) BtnGameBoost.IsChecked = true; }
            else if (MainFrame.Content is ToolsPage) { }
            else if (MainFrame.Content is WinbootPage) { }
            else if (MainFrame.Content is AdvancedToolsPage) { }
            else if (MainFrame.Content is SecurityPage) { }
            else if (MainFrame.Content is PrivacyPage) { }
            else if (MainFrame.Content is ActivationPage) { }
            else if (MainFrame.Content is UpdatePage) { }
            else if (MainFrame.Content is DiagnosticPage) { if (BtnDiagnostic != null) BtnDiagnostic.IsChecked = true; }
            else if (MainFrame.Content is WinTunePage) { }
            else if (MainFrame.Content is AllTweaksPage) { }
            else if (MainFrame.Content is StutterPage) { }
        }

        private void UncheckAllNavButtons()
        {
            if (BtnDashboard != null) BtnDashboard.IsChecked = false;
            if (BtnTweaks != null) BtnTweaks.IsChecked = false;
                        if (BtnApps != null) BtnApps.IsChecked = false;
            if (BtnStorage != null) BtnStorage.IsChecked = false;
            if (BtnNetwork != null) BtnNetwork.IsChecked = false;
            if (BtnGames != null) BtnGames.IsChecked = false;
            if (BtnServices != null) BtnServices.IsChecked = false;
            if (BtnRepairs != null) BtnRepairs.IsChecked = false;
            if (BtnDrivers != null) BtnDrivers.IsChecked = false;
            if (BtnPartitions != null) BtnPartitions.IsChecked = false;
            if (BtnWinpeTools != null) BtnWinpeTools.IsChecked = false;
            if (BtnHopsShrink != null) BtnHopsShrink.IsChecked = false;
            if (BtnBcdRepair != null) BtnBcdRepair.IsChecked = false;
            if (BtnDiskConverter != null) BtnDiskConverter.IsChecked = false;

            // CORREÇÃO: Garante que o botão de integridade no topo também seja desmarcado
            if (BtnIntegrity != null) BtnIntegrity.IsChecked = false;
            if (BtnTray != null) BtnTray.IsChecked = false;
            if (BtnDiagnostic != null) BtnDiagnostic.IsChecked = false;
        }

        public void NavigateToPage(string? pageTag, object? senderButton = null)
        {
            if (pageTag == null) return;

            int tabIndex = 0;
            if (pageTag.Contains(":"))
            {
                var parts = pageTag.Split(':');
                if (parts.Length > 1) int.TryParse(parts[1], out tabIndex);
                pageTag = parts[0];
            }

            if (Enum.TryParse<PageType>(pageTag, true, out var pageType))
                NavigateToPage(pageType, tabIndex);
            else if (NavTagMap.TryGetValue(pageTag, out var mappedType))
                NavigateToPage(mappedType, tabIndex);
            else
                ShowInfo("PÁGINA NÃO ENCONTRADA", "Este atalho não corresponde a nenhuma página do kit. Use o menu lateral ou a busca (Ctrl+K).");
        }

        /// <summary>
        /// Navegação usando PageType enum (sem dependência de emojis).
        /// Single-flight + cursor de espera + Yield antes de construir a pagina:
        /// o clique pinta primeiro e a construcao pesada (XAML/JIT) nao empilha
        /// em cliques rapidos — o que travava em CPU antiga + SSD lento.
        /// </summary>
        public async void NavigateToPage(PageType pageType, int tabIndex = 0, bool focusQuickAdd = false)
        {
            if (_isNavigating)
                return;
            _isNavigating = true;
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            try
            {
                // Deixa a UI pintar o feedback do clique antes do trabalho pesado.
                await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
            // Store sempre como janela separada igual TaskManager — não prende no Frame (pesquisei TaskManager: BtnKitTaskManager_Click faz new Window {Owner=this}.Show())
            if (pageType == PageType.StoreRemake)
            {
                try
                {
                    var w = new Windows.KitStore.KitStoreWindow { Owner = this };
                    w.Show();
                    KitLugia.Core.Logger.Log("[STORE] KitStore aberta via NavigateToPage (janela separada).");
                }
                catch (Exception ex) { KitLugia.Core.Logger.Log($"[STORE] Erro Navigate Store: {ex.Message}"); }
                return;
            }
            Page? newPage = pageType switch
            {
                PageType.Dashboard => new DashboardPage(),
                PageType.Tweaks => new TweaksPage(),
                PageType.Screen => new ScreenPage(),
                PageType.Apps => new AppsPage(),
                PageType.Storage => new CleanupPage(),
                PageType.Network => new NetworkPage(),
                PageType.Windows => new WindowsPage(),
                PageType.Tools => new ToolsPage(tabIndex),
                PageType.Optimization => new OptimizationPage(),
                PageType.ProcessMonitor => new ProcessMonitorPage(),
                PageType.GameBoost => new GameBoostPage(),
                PageType.Services => new ServicesPage(tabIndex),
                PageType.Repairs => new RepairsPage(),
                PageType.Drivers => new DriversPage(),
                PageType.Partitions => new PartitionsPage(),
                PageType.Winboot => new WinbootPage(),
                PageType.BcdRepair => new BcdRepairPage(),
                PageType.DiskConverter => new DiskConverterPage(),
                PageType.AdvancedTools => new AdvancedToolsPage(),
                PageType.IsoEditor => new IsoEditorPage(),
                PageType.Integrity => new IntegrityPage(),
                PageType.Security => new SecurityPage(),
                PageType.Privacy => new PrivacyPage(),
                PageType.Activation => new ActivationPage(),
                PageType.TraySettings => new TraySettingsPage(),
                PageType.Update => new UpdatePage(),
                PageType.Diagnostic => new DiagnosticPage(),
                PageType.SystemInfo => new SystemInfoPage(),
                PageType.MacSpoof => new MacSpoofPage(),
                PageType.Server => new ServerPage(),
                PageType.Rufus => new RufusPage(),
                PageType.AdvancedRamCleanSettings => new AdvancedRamCleanSettingsPage(),
                PageType.AllTweaks => new AllTweaksPage(),
                PageType.ExmTweaks => new ExmTweaksPage(),
                PageType.Stutter => new StutterPage(),
                PageType.WinTune => new WinTunePage(),
                PageType.QuickInstall => new QuickInstallPage(),
                PageType.Shrink => new ShrinkPage(),
                PageType.ContextMenu => new ContextMenuPage(),
                PageType.ContextMenuPreview => new ContextMenuPreviewPage(),
                PageType.ContextMenuManagerPage => new ContextMenuManagerPage(),
                PageType.ContextMenuAddPage => new ContextMenuAddPage(),
                PageType.ForceStopUnlock => new ForceStopUnlockPage(),
                PageType.WinpeTools => new WinpeToolsPage(),
                PageType.HopsShrink => new HopsShrinkPage(),
                PageType.ReinstallPreserve => new ReinstallPreservePage(),
                PageType.WindowsUpdate => new WindowsUpdatePage(),
                PageType.StoreRemake => new Pages.WindowsSettings.StoreRemakePage(),
                _ => null
            };

            if (newPage != null)
                {
                    CleanupAndNavigate(newPage);

                    // A página de Add já mostra os super comandos em tela cheia — nada a rolar
                    if (focusQuickAdd && newPage is Pages.WindowsSettings.ContextMenuAddPage)
                    {
                        // (página dedicada: os cards já estão visíveis no topo)
                    }
                }
                else
                {
                    ShowInfo("PÁGINA NÃO ENCONTRADA", "Este atalho não corresponde a nenhuma página do kit. Use o menu lateral ou a busca (Ctrl+K).");
                }
            }
            catch (Exception ex)
            {
                // Construtores WPF/XAML podem falhar antes de CleanupAndNavigate.
                // Sem este catch, a exceção escapava de um async void e podia
                // derrubar o Dispatcher inteiro durante uma troca de página.
                Logger.LogError("MainWindow.NavigateToPage", ex.ToString());
                try
                {
                    ShowError("ERRO AO ABRIR PÁGINA", ex.Message);
                }
                catch (Exception uiEx)
                {
                    Logger.LogError("MainWindow.NavigateToPage.ShowError", uiEx.Message);
                }
            }
            finally
            {
                Mouse.OverrideCursor = null;
                _isNavigating = false;
            }
        }

        /// <summary>
        /// Mostra e ativa a janela principal partindo de QUALQUER estado: fechada na
        /// bandeja (Hide), minimizada ou já visível. Reaproveita o mesmo caminho do
        /// duplo-clique no ícone do tray (OnOpenMainWindow): restaura os timers, garante
        /// o MainFrame visível (Opacity=1 — começa em 0 no XAML) e faz Show + Activate.
        ///
        /// (29/09) Sem isto o clique no menu de contexto com o Kit na bandeja parecia
        /// morto: o IPC chamava Activate()/Focus() numa janela HIDDEN, que continuava
        /// invisível. Agora o fluxo --unlock/--takeown SEMPRE traz o Kit para a frente.
        /// </summary>
        public void ShowAndActivateFromTray()
        {
            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    Dispatcher.Invoke(ShowAndActivateFromTray);
                    return;
                }

                try { _trayService?.ResumeMonitoring(); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                EnsureUIInitialized();

                if (MainFrame != null)
                {
                    MainFrame.BeginAnimation(Frame.OpacityProperty, null);
                    MainFrame.Opacity = 1;
                }

                if (!IsVisible) Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                Focus();
            }
            catch (Exception ex)
            {
                Logger.Log($"[NAV] Erro ao mostrar a janela da bandeja: {ex.Message}");
            }
        }

        /// <summary>
        /// Navigate to Force Stop Unlock page and auto-fill path for analysis.
        /// Called from IPC when user right-clicks a file/folder in Explorer.
        /// </summary>
        public void NavigateToUnlock(string path)
        {
            try
            {
                // O Kit pode estar na bandeja — mostra a janela ANTES de navegar
                ShowAndActivateFromTray();

                var page = new Pages.WindowsSettings.ForceStopUnlockPage(0);
                CleanupAndNavigate(page);

                // Highlight the ForceStopUnlock nav button
                HighlightNavItem("ForceStopUnlock");

                // Pre-fill path and trigger analysis after page loads
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    await Task.Delay(300);
                    page.PreFillAndAnalyze(path);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
            }
            catch (Exception ex)
            {
                Logger.Log($"[NAV] Erro ao navegar para unlock: {ex.Message}");
                NavigateToPage(PageType.ForceStopUnlock);
            }
        }

        public void NavigateToTakeOwn(string path)
        {
            try
            {
                // Idem: clique no menu de contexto com o Kit na bandeja precisa ABRIR o Kit
                ShowAndActivateFromTray();

                var page = new Pages.WindowsSettings.ForceStopUnlockPage(1);
                CleanupAndNavigate(page);
                HighlightNavItem("ForceStopUnlock");
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    await Task.Delay(300);
                    page.PreFillAndTakeOwn(path);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
            }
            catch (Exception ex)
            {
                Logger.Log($"[NAV] Erro ao navegar para takeown: {ex.Message}");
                NavigateToPage(PageType.ForceStopUnlock);
            }
        }

        private void HighlightNavItem(string tag)
        {
            try
            {
                // Find and highlight the sidebar button for this page
                if (FindName("SidebarPanel") is StackPanel sidebar)
                {
                    foreach (var child in sidebar.Children)
                    {
                        if (child is Button btn && btn.Tag?.ToString() == tag)
                        {
                            btn.Background = new System.Windows.Media.SolidColorBrush(
                                System.Windows.Media.Color.FromRgb(0x33, 0x55, 0xAA));
                        }
                        else if (child is Button otherBtn)
                        {
                            otherBtn.Background = System.Windows.Media.Brushes.Transparent;
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Navegação simples - apenas navega para a nova página.
        /// </summary>
        private void CleanupAndNavigate(Page newPage)
        {
            try
            {
                // O evento Unloaded de cada página é o único proprietário do Cleanup.
                // Invocá-lo também por reflection aqui executava a limpeza duas vezes:
                // uma antes de Navigate e outra quando o Frame removia a página da árvore.
                // Isso era perigoso para CTS, timers, coleções e recursos descartáveis.
                MainFrame.Navigate(newPage);

                // Remove histórico de navegação em background (sem forçar GC)
                // O GC do .NET gerencia a memória de forma muito mais eficiente que chamadas manuais.
                // GC.Collect() forçado causa micro-freezes e compete com a renderização do WPF.
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        while (MainFrame.NavigationService.CanGoBack)
                            MainFrame.NavigationService.RemoveBackEntry();
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }), System.Windows.Threading.DispatcherPriority.Background);

                // Sem cache de paginas: devolve RAM ao SO de forma ADIADA e CANCELAVEL.
                // Trim/GC imediato despaginava a pagina que acabou de abrir (page-faults
                // em SSD lento = trava). Trocar de aba de novo dentro da janela cancela
                // o trim anterior: cliques rapidos nunca empilham GC + EmptyWorkingSet.
                _navTrimCts?.Cancel();
                _navTrimCts?.Dispose();
                _navTrimCts = new System.Threading.CancellationTokenSource();
                var trimToken = _navTrimCts.Token;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(UiPerformance.PostNavTrimDelayMs, trimToken);
                        if (trimToken.IsCancellationRequested)
                            return;
                        if (Environment.WorkingSet < UiPerformance.PostNavTrimThresholdMb * 1024L * 1024L)
                            return;
                        long before = Environment.WorkingSet;
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, true);
                        GC.WaitForPendingFinalizers();
                        MemoryHelper.TrimWorkingSet();
                        long freedMb = (before - Environment.WorkingSet) / (1024L * 1024L);
                        if (freedMb >= 10)
                            Logger.Log($"RAM devolvida apos navegacao: {freedMb} MB (pagina anterior liberada)");
                    }
                    catch (OperationCanceledException) { }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }, trimToken);
            }
            catch (Exception ex)
            {
                Logger.Log($"⚠️ Erro na navegação: {ex.Message}");
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close(); // Window_Closing trata o CloseToTray / Notificação Wiki:
        }
        private void BtnMaximize_Click(object sender, RoutedEventArgs e) => WindowState = (WindowState == WindowState.Normal) ? WindowState.Maximized : WindowState.Normal;
        private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        #endregion

        #region EVENTOS DO HEADER (Console e Notificações)

        private void BtnNotifications_Click(object sender, RoutedEventArgs e)
        {
            if (NotifPanel != null) NotifPanel.Toggle();
        }

        // =========================================================
        // HAMBURGER MENU — Toggle Sidebar
        // =========================================================
        private bool _sidebarOpen = true;
        private bool _sidebarAnimating = false;

        private void BtnHamburger_Click(object sender, RoutedEventArgs e)
        {
            if (_sidebarAnimating) return;
            _sidebarOpen = !_sidebarOpen;
            _sidebarAnimating = true;

            // FIX: se a animação não completar (janela perde foco/renderização),
            // o flag destrava sozinho em 400ms — senão o botão morre para sempre.
            var safety = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            safety.Tick += (_, __) => { safety.Stop(); _sidebarAnimating = false; };
            safety.Start();

            if (_sidebarOpen)
            {
                // Open sidebar: make visible, fade in
                if (SidebarPanel != null)
                {
                    SidebarPanel.Visibility = Visibility.Visible;
                    SidebarPanel.IsHitTestVisible = true;
                    var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    anim.Completed += (s, ev) => { _sidebarAnimating = false; };
                    SidebarPanel.BeginAnimation(OpacityProperty, anim);
                }
                else
                {
                    _sidebarAnimating = false;
                }
            }
            else
            {
                // Close sidebar: fade out, then collapse
                if (SidebarPanel != null)
                {
                    SidebarPanel.IsHitTestVisible = false;
                    var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                    };
                    anim.Completed += (s, ev) =>
                    {
                        if (!_sidebarOpen)
                            SidebarPanel.Visibility = Visibility.Collapsed;
                        _sidebarAnimating = false;
                    };
                    SidebarPanel.BeginAnimation(OpacityProperty, anim);
                }
                else
                {
                    _sidebarAnimating = false;
                }
            }
        }

        private void BtnKitTaskManager_Click(object sender, RoutedEventArgs e)
        {
            // Abertura DEFENSIVA: falha de inicialização do gerenciador NUNCA pode derrubar
            // o kit (relato histórico: usuários de versões antigas precisavam force-stop do
            // app inteiro). Se o ctor falhar, limpamos o singleton e mostramos erro — MainWindow segue viva.
            try
            {
                // Singleton: reusa janela já aberta (evita N janelas × timers de 1s empilhados
                // em máquinas fracas — causa de congelamento/crash que "levava o app junto").
                var w = Windows.TaskManager.KitTaskManagerWindow.OpenOrActivate(this);
                w.Show();
                KitLugia.Core.Logger.Log("[KIT TASK MANAGER] Janela aberta via topbar (quadrado vermelho).");
            }
            catch (Exception ex)
            {
                try
                {
                    Windows.TaskManager.KitTaskManagerWindow.DiscardBrokenInstance();
                    KitLugia.Core.Logger.LogError("BtnKitTaskManager_Click", $"Falha ao abrir gerenciador: {ex}");
                    ShowError("❌ Gerenciador de Tarefas", "Não foi possível abrir o gerenciador de tarefas. O restante do kit continua funcionando.\n\n" + ex.Message);
                }
                catch { }
            }
        }

        private void BtnConsole_Click(object sender, RoutedEventArgs e)
        {
            // Alterna a visibilidade do console
            if (GlobalConsolePanel != null)
            {
                GlobalConsolePanel.Visibility = GlobalConsolePanel.Visibility == Visibility.Collapsed 
                    ? Visibility.Visible 
                    : Visibility.Collapsed;
            }
        }

        // ⚙️ CONFIGURAÇÕES: Abre página de configurações
        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Logger.Log("⚙️ Abrindo configurações...");
                CleanupAndNavigate(new SettingsPage());
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnSettings_Click", $"Erro: {ex.Message}");
                ShowError("❌ Erro", "Não foi possível abrir configurações");
            }
        }

 // MODO DESENVOLVEDOR: Atualiza visibilidade do menu de debug
        public void UpdateDebugMenuVisibility(bool isDeveloperMode)
        {
            try
            {
                // Mostrar/esconder botão de diagnóstico
                if (BtnDiagnostic != null)
                {
                    BtnDiagnostic.Visibility = isDeveloperMode ? Visibility.Visible : Visibility.Collapsed;
                }

                // Mostrar/esconder console global
                if (GlobalConsolePanel != null)
                {
                    GlobalConsolePanel.Visibility = isDeveloperMode ? Visibility.Visible : Visibility.Collapsed;
                }

                // Logger.Log($"🐛 Modo desenvolvedor: {(isDeveloperMode ? "ATIVADO" : "DESATIVADO")}");
            }
            catch (Exception ex)
            {
                Logger.LogError("UpdateDebugMenuVisibility", $"Erro: {ex.Message}");
            }
        }

 // Limpeza manual do heap gerenciado do próprio KitLugia.
        private async void BtnCleanMemory_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Logger.Log("🧹 Iniciando avaliação do heap gerenciado do KitLugia...");
                
                var result = await AggressiveMemoryCleaner.PerformAggressiveCleanup();
                
                var message = $"""
                    ✅ Avaliação concluída!
                    
                    Heap antes: {result.MemoryBefore / 1024 / 1024:F1} MB
                    Heap depois: {result.MemoryAfter / 1024 / 1024:F1} MB
                    Delta observado: {result.Freed / 1024 / 1024:F1} MB
                    
                    Total acumulado de deltas do heap: {AggressiveMemoryCleaner.TotalMemoryFreed / 1024 / 1024:F1} MB
                    Limpezas realizadas: {AggressiveMemoryCleaner.CleanupCount}
                    Nota: delta do heap gerenciado não significa a mesma quantidade de RAM devolvida ao Windows.
                    """;
                
                Logger.Log(message);
                
                // Mostra notificação de confirmação
                ShowSuccess("🧹 Avaliação concluída", $"Delta observado no heap: {result.Freed / 1024 / 1024:F1} MB");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnCleanMemory", $"Erro na limpeza: {ex.Message}");
                ShowError("❌ Erro", "Falha na limpeza de memória");
            }
        }

        // --- ATUALIZAÇÃO: Botão de Atualizações ---
        private void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            try
            {

                if (sender is Button btn)
                {
                    // FIX: rotação 360° com auto-reverse implícito — antes o botão podia
                    // ficar preso num ângulo intermediário se a navegação congelasse a UI.
                    var rotate = new RotateTransform(0);
                    btn.RenderTransform = rotate;
                    btn.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                    var animation = new DoubleAnimation
                    {
                        From = 0,
                        To = 360,
                        Duration = TimeSpan.FromSeconds(0.8),
                        FillBehavior = FillBehavior.Stop // volta ao estado base ao terminar
                    };
                    animation.Completed += (_, __) => btn.RenderTransform = Transform.Identity;
                    rotate.BeginAnimation(RotateTransform.AngleProperty, animation);
                }


                KitLugia.Core.Logger.Log("🔄 Abrindo página de atualizações...");
                NavigateToPage(PageType.Update);
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"❌ Erro ao abrir atualizações: {ex.Message}");
                MessageBox.Show(
                    $"Erro ao abrir página de atualizações:\n{ex.Message}",
                    "Erro",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        // --- MONITOR DE SEGUNDO PLANO: Botão de Monitoramento ---
        private void BtnBackgroundMonitor_Click(object sender, RoutedEventArgs e)
        {
            BackgroundMonitorPanel.Visibility = Visibility.Visible;
            RefreshBackgroundTasksList();
        }

        // --- GOODBYEDPI: Botão para ativar/desativar ---
        private async void BtnGoodbyeDPI_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (GoodbyeDPIActive)
                {
                    // Desativar GoodbyeDPI
                    if (_goodbyeDpiProcess != null && !_goodbyeDpiProcess.HasExited)
                    {
                        _goodbyeDpiProcess.Kill();
                        await Task.Run(() => _goodbyeDpiProcess.WaitForExit(5000));
                        _goodbyeDpiProcess = null;
                        Logger.Log("GOODBYEDPI: Desativado");
                        ShowInfo("📶 GoodbyeDPI Desativado", $"Status: {GetGoodbyeDPIStatus()}");
                    }
                    else
                    {
                        // Processo externo detectado
                        var result = MessageBox.Show(
                            "GoodbyeDPI está rodando externamente.\n\nDeseja encerrar todos os processos goodbyedpi.exe?",
                            "GoodbyeDPI Externo Detectado",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                        if (result == MessageBoxResult.Yes)
                        {
                            var processes = Process.GetProcessesByName("goodbyedpi");
                            foreach (var proc in processes)
                            {
                                try
                                {
                                    proc.Kill();
                                    proc.WaitForExit(5000);
                                }
                                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                                finally { proc.Dispose(); }
                            }
                            _goodbyeDpiProcess = null;
                            Logger.Log("GOODBYEDPI: Processos externos encerrados");
                            ShowInfo("📶 GoodbyeDPI Encerrado", "Todos os processos goodbyedpi.exe foram encerrados.");
                        }
                    }
                }
                else
                {
                    // Verificar se ESET está instalado (incompatível)
                    string esetPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ESET", "ESET Security", "ekrn.exe");
                    if (System.IO.File.Exists(esetPath))
                    {
                        var result = MessageBox.Show(
                            "⚠️ AVISO: ESET Antivirus detectado!\n\n" +
                            "O ESET Antivirus é incompatível com o GoodbyeDPI (WinDivert driver).\n" +
                            "Isso pode causar conflitos ou o GoodbyeDPI não funcionar corretamente.\n\n" +
                            "Deseja continuar mesmo assim?",
                            "Aviso de Compatibilidade",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);

                        if (result == MessageBoxResult.No)
                        {
                            return;
                        }
                    }

                    // Ativar GoodbyeDPI
                    string goodbyeDpiPath = System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory,
                        "Tools",
                        "GoodbyeDPI",
                        "goodbyedpi.exe");

                    if (!System.IO.File.Exists(goodbyeDpiPath))
                    {
                        MessageBox.Show(
                            $"❌ Erro: Arquivo goodbyedpi.exe não encontrado!\n\n" +
                            $"Caminho: {goodbyeDpiPath}",
                            "Erro",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                        return;
                    }

                    // Iniciar GoodbyeDPI com argumentos baseados nas configurações
                    _goodbyeDpiProcess = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = goodbyeDpiPath,
                            Arguments = BuildGoodbyeDPIArguments(),
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        }
                    };

                    _goodbyeDpiProcess.Start();
                    Logger.Log($"GOODBYEDPI: Ativado (PID: {_goodbyeDpiProcess.Id})");


                    await Task.Delay(500);

                    // Verifica se o processo ainda está rodando
                    if (!_goodbyeDpiProcess.HasExited)
                    {
                        string modeName = _goodbyeDpiMode switch
                        {
                            "-1" => "Rússia",
                            "-2" => "Qualquer País",
                            "-3" => "EUA",
                            _ => "Desconhecido"
                        };
                        string fragText = _goodbyeDpiFragmentation ? "Ativada" : "Desativada";
                        string dnsText = _goodbyeDpiDNS ? "Ativado" : "Desativado";
                        ShowSuccess("📶 GoodbyeDPI Ativado", $"Status: {GetGoodbyeDPIStatus()}\n\nModo: {modeName} ({_goodbyeDpiMode})\nFragmentação: {fragText}\nDNS Redirection: {dnsText}");
                    }
                    else
                    {
                        ShowError("📶 Erro ao Ativar", "O GoodbyeDPI iniciou mas encerrou imediatamente.\n\nVerifique se há conflitos com antivírus ou firewall.");
                        _goodbyeDpiProcess = null;
                        return;
                    }

                    // Notificar mudança de propriedade
                    OnPropertyChanged(nameof(GoodbyeDPIActive));
                }

                // Atualizar UI
                OnPropertyChanged(nameof(GoodbyeDPIActive));
            }
            catch (Exception ex)
            {
                Logger.LogError("GoodbyeDPI", $"Erro ao controlar GoodbyeDPI: {ex.Message}");
                MessageBox.Show(
                    $"❌ Erro ao controlar GoodbyeDPI: {ex.Message}",
                    "Erro",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        // Evento PropertyChanged para atualizar UI
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private void CloseBackgroundMonitor_Click(object sender, RoutedEventArgs e)
        {
            BackgroundMonitorPanel.Visibility = Visibility.Collapsed;
        }

        private void ClearCompletedTasks_Click(object sender, RoutedEventArgs e)
        {
            Services.BackgroundTaskTracker.Instance.ClearCompletedHistory();
            RefreshBackgroundTasksList();
        }

        private void RefreshBackgroundTasksList()
        {
            var tasks = Services.BackgroundTaskTracker.Instance.GetAllTasks();
            Dispatcher.Invoke(() =>
            {
                if (BackgroundTasksList != null)
                {
                    BackgroundTasksList.ItemsSource = null;
                    BackgroundTasksList.ItemsSource = tasks;
                }

                if (MonitorSubtitle != null)
                {
                    int runningCount = tasks.Count(t => t.Status == Services.TaskStatus.Running);
                    MonitorSubtitle.Text = runningCount > 0
                        ? $"{runningCount} tarefa(s) em execução"
                        : "Nenhuma tarefa em execução";

                    // Atualiza badge no botão
                    UpdateBackgroundTaskBadge(runningCount);
                }
            });
        }

        private void UpdateBackgroundTaskBadge(int count)
        {
            if (BtnBackgroundMonitor.Template.FindName("TaskBadge", BtnBackgroundMonitor) is Border badge &&
                BtnBackgroundMonitor.Template.FindName("TxtTaskCount", BtnBackgroundMonitor) is TextBlock txtCount)
            {
                if (count > 0)
                {
                    badge.Visibility = Visibility.Visible;
                    txtCount.Text = count.ToString();

                    // Animação de pulso quando contador muda
                    var pulseStoryboard = new Storyboard();

                    var scaleUp = new DoubleAnimation
                    {
                        From = 1,
                        To = 1.3,
                        Duration = TimeSpan.FromMilliseconds(150),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };

                    var scaleDown = new DoubleAnimation
                    {
                        From = 1.3,
                        To = 1,
                        Duration = TimeSpan.FromMilliseconds(150),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                        BeginTime = TimeSpan.FromMilliseconds(150)
                    };

                    if (badge.RenderTransform == null || !(badge.RenderTransform is ScaleTransform))
                    {
                        badge.RenderTransform = new ScaleTransform { CenterX = 7, CenterY = 7 };
                    }

                    var scaleTransform = (ScaleTransform)badge.RenderTransform;

                    Storyboard.SetTarget(scaleUp, scaleTransform);
                    Storyboard.SetTargetProperty(scaleUp, new PropertyPath(ScaleTransform.ScaleXProperty));

                    Storyboard.SetTarget(scaleDown, scaleTransform);
                    Storyboard.SetTargetProperty(scaleDown, new PropertyPath(ScaleTransform.ScaleXProperty));

                    pulseStoryboard.Children.Add(scaleUp);
                    pulseStoryboard.Children.Add(scaleDown);

                    pulseStoryboard.Begin();
                }
                else
                {
                    badge.Visibility = Visibility.Collapsed;
                }
            }
        }

        #endregion

        #region CONSOLE E NOTIFICAÇÕES (Lógica)

        private void UpdateNotificationBadge()
        {
            Dispatcher.Invoke(() =>
            {
                int count = NotificationHistoryManager.History.Count;
                if (BtnNotifications.Template.FindName("Badge", BtnNotifications) is Border badge &&
                    BtnNotifications.Template.FindName("TxtBadgeCount", BtnNotifications) is TextBlock txtCount)
                {
                    if (count > 0)
                    {
                        badge.Visibility = Visibility.Visible;
                        txtCount.Text = count > 99 ? "99+" : count.ToString();
                    }
                    else
                    {
                        badge.Visibility = Visibility.Collapsed;
                    }
                }
            });
        }


        private void BackgroundTaskTracker_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Services.BackgroundTaskTracker.HasActiveTasks) ||
                e.PropertyName == nameof(Services.BackgroundTaskTracker.ActiveTaskCount))
            {
                UpdateBackgroundTaskIndicator();
                RefreshBackgroundTasksList();
            }
        }

        private bool _backgroundTasksHadFailure = false;

        private void BackgroundTaskTracker_TaskStatusChanged(object? sender, Services.TaskStatusChangedEventArgs e)
        {
            if (e.Status == Services.TaskStatus.Running)
                _backgroundTasksHadFailure = false;
            else if (e.Status == Services.TaskStatus.Failed)
                _backgroundTasksHadFailure = true;

            // MARSHAL + COALESCIMENTO: este evento chega DA THREAD DE FUNDO a cada
            // RegisterTask/UpdateTaskProgress/CompleteTask. Antes eram dois
            // Dispatcher.Invoke SINCRONOS por evento (indicador + rebuild da lista),
            // e durante um carregamento (icones, enriquecimento, MFT, cleanup) os
            // eventos vinham em rajada: a thread de fundo ficava presa esperando a
            // UI, e a UI era interrompida no meio do render/input para rearmar a
            // lista e rodar animacoes — varias vezes por segundo.
            //
            // Agora: InvokeAsync (nao bloqueia o produtor) e progresso coalescido a
            // 1 update visual por 200 ms. Eventos estruturais (registro, conclusao,
            // falha, cancelamento) passam na hora — sao raros e mudam estado visivel.
            bool structural = e.Status != Services.TaskStatus.ProgressUpdate;
            if (!structural)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastIndicatorUiUpdate).TotalMilliseconds < IndicatorUiThrottleMs) return;
                _lastIndicatorUiUpdate = now;
            }

            _ = Dispatcher.InvokeAsync(() =>
            {
                UpdateBackgroundTaskIndicator();
                if (structural)
                    RefreshBackgroundTasksList();
            });
        }

        private const int IndicatorUiThrottleMs = 200;
        private DateTime _lastIndicatorUiUpdate = DateTime.MinValue;

        private bool IsTaskForCurrentPage(string pageName)
        {
            if (string.IsNullOrEmpty(pageName))
                return true; // se não especificou página, mostra sempre

            try
            {
                if (MainFrame?.Content is Page currentPage)
                {
                    var currentName = currentPage.GetType().Name.Replace("Page", "", StringComparison.OrdinalIgnoreCase);
                    return currentName.Equals(pageName, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            return true; // em caso de erro, mostra o toast
        }

        // Dicionário para rastrear toasts ativos com stack
        private Dictionary<string, Border> _activeBackgroundToasts = new Dictionary<string, Border>();
        private Dictionary<string, int> _backgroundToastStackCount = new Dictionary<string, int>();
        private long _lastToastAnimationTick = 0;

        private void ShowBackgroundTaskToast(Services.BackgroundTaskInfo taskInfo, string icon)
        {
            Dispatcher.Invoke(() =>
            {
                string toastKey = $"{taskInfo.TaskName}|{taskInfo.PageName}";

                // Verifica se já existe um toast com a mesma chave
                if (_activeBackgroundToasts.TryGetValue(toastKey, out var existingToast))
                {
                    // Incrementa o contador de stack
                    _backgroundToastStackCount[toastKey]++;
                    int stackCount = _backgroundToastStackCount[toastKey];

                    // Atualiza o badge do contador
                    if (existingToast.Child is Grid existingGrid && existingGrid.Children.Count > 1)
                    {
                        // Procura pelo badge de stack
                        var badge = existingGrid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "StackBadge");
                        if (badge != null)
                        {
                            var countText = badge.Child as TextBlock;
                            if (countText != null)
                            {
                                countText.Text = $"x{stackCount}";
                                badge.Visibility = Visibility.Visible;

                                // Animação de "pop" no badge
                                long currentTick = DateTime.Now.Ticks;
                                if (currentTick - _lastToastAnimationTick > 1000000) // 100ms
                                {
                                    _lastToastAnimationTick = currentTick;
                                    var scaleTrans = new ScaleTransform(1, 1);
                                    badge.RenderTransform = scaleTrans;
                                    badge.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);

                                    var anim = new DoubleAnimation(1.3, 1.0, TimeSpan.FromMilliseconds(150));
                                    scaleTrans.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                                    scaleTrans.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
                                }
                            }
                        }
                    }

                    // Reinicia o timer para o toast ficar mais tempo na tela
                    var existingTimer = existingToast.Tag as DispatcherTimer;
                    if (existingTimer != null)
                    {
                        existingTimer.Stop();
                        existingTimer.Start();
                    }

                    return;
                }

                // Cria novo toast
                var toast = new Border
                {
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(128, 42, 42, 42)),
                    BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(128, 51, 51, 51)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(15, 10, 15, 10),
                    Margin = new Thickness(0, 0, 0, 10),
                    Width = 300,
                    MaxHeight = 92,
                    Effect = new System.Windows.Media.Effects.DropShadowEffect
                    {
                        Color = System.Windows.Media.Colors.Black,
                        BlurRadius = 15,
                        ShadowDepth = 5,
                        Opacity = 0.5
                    }
                };

                var toastGrid = new Grid();
                toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                // Container para ícone e badge
                var iconContainer = new Grid();
                iconContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                iconContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var iconText = new TextBlock
                {
                    Text = icon,
                    FontSize = 18,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 215, 0)),
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(iconText, 0);

                // Badge de stack
                var stackBadge = new Border
                {
                    Name = "StackBadge",
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(64, 255, 255, 255)),
                    CornerRadius = new CornerRadius(10),
                    MinWidth = 20,
                    Height = 20,
                    Margin = new Thickness(0, -6, -6, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    Visibility = Visibility.Collapsed
                };
                Grid.SetColumn(stackBadge, 1);

                var stackCountText = new TextBlock
                {
                    Text = "x1",
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(5, 0, 5, 0)
                };
                stackBadge.Child = stackCountText;

                iconContainer.Children.Add(iconText);
                iconContainer.Children.Add(stackBadge);
                Grid.SetColumn(iconContainer, 0);

                var stackPanel = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center
                };

                var titleText = new TextBlock
                {
                    Text = taskInfo.TaskName,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 18
                };

                var pageText = new TextBlock
                {
                    Text = taskInfo.PageName,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(136, 136, 136)),
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 16
                };

                stackPanel.Children.Add(titleText);
                stackPanel.Children.Add(pageText);
                Grid.SetColumn(stackPanel, 1);

                toastGrid.Children.Add(iconContainer);
                toastGrid.Children.Add(stackPanel);
                toast.Child = toastGrid;

                // Animação de entrada
                toast.Opacity = 0;
                toast.RenderTransform = new TranslateTransform { X = 50 };

                var storyboard = new Storyboard();

                var fadeIn = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(300),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                var slideIn = new DoubleAnimation
                {
                    From = 50,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(300),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                Storyboard.SetTarget(fadeIn, toast);
                Storyboard.SetTargetProperty(fadeIn, new PropertyPath("Opacity"));

                Storyboard.SetTarget(slideIn, toast.RenderTransform);
                Storyboard.SetTargetProperty(slideIn, new PropertyPath("X"));

                storyboard.Children.Add(fadeIn);
                storyboard.Children.Add(slideIn);

                // Adiciona ao dicionário
                _activeBackgroundToasts[toastKey] = toast;
                _backgroundToastStackCount[toastKey] = 1;

                BackgroundTaskToasts?.Children.Add(toast);
                storyboard.Begin();

                // Remove após 3 segundos
                var timer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(3)
                };

                timer.Tick += (s, args) =>
                {
                    timer.Stop();

                    var fadeOut = new DoubleAnimation
                    {
                        From = 1,
                        To = 0,
                        Duration = TimeSpan.FromMilliseconds(300),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                    };

                    var slideOut = new DoubleAnimation
                    {
                        From = 0,
                        To = 50,
                        Duration = TimeSpan.FromMilliseconds(300),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                    };

                    Storyboard.SetTarget(fadeOut, toast);
                    Storyboard.SetTargetProperty(fadeOut, new PropertyPath("Opacity"));

                    Storyboard.SetTarget(slideOut, toast.RenderTransform);
                    Storyboard.SetTargetProperty(slideOut, new PropertyPath("X"));

                    var exitStoryboard = new Storyboard();
                    exitStoryboard.Children.Add(fadeOut);
                    exitStoryboard.Children.Add(slideOut);

                    exitStoryboard.Completed += (es, ea) =>
                    {
                        BackgroundTaskToasts?.Children.Remove(toast);
                        _activeBackgroundToasts.Remove(toastKey);
                        _backgroundToastStackCount.Remove(toastKey);
                    };

                    exitStoryboard.Begin();
                };

                toast.Tag = timer;
                timer.Start();
            });
        }

        private void UpdateBackgroundTaskIndicator()
        {
            Dispatcher.Invoke(() =>
            {
                var tracker = Services.BackgroundTaskTracker.Instance;
                if (tracker.HasActiveTasks)
                {
                    BackgroundTaskIndicator.Visibility = Visibility.Visible;
                    BackgroundTaskIndicator.BorderThickness = new Thickness(0);
                    BackgroundTaskIndicator.BorderBrush = System.Windows.Media.Brushes.Transparent;
                    TaskStatusIcon.StartSpinning();
                    BackgroundTaskCount.Text = $"{tracker.ActiveTaskCount} {(tracker.ActiveTaskCount == 1 ? "tarefa" : "tarefas")} em execução";

                    // ⬇️ NOVO: Mostra nome da tarefa com progresso + calcula média
                    double totalProgress = 0;
                    int progressCount = 0;
                    string? activeTaskName = null;
                    foreach (var task in tracker.GetAllTasks())
                    {
                        if (task.Status == Services.TaskStatus.Running || task.Status == Services.TaskStatus.ProgressUpdate)
                        {
                            var progressStr = task.Progress?.Trim() ?? "";
                            if (!string.IsNullOrEmpty(progressStr))
                            {
                                var numStr = System.Text.RegularExpressions.Regex.Replace(progressStr, @"[^0-9.]", "");
                                if (double.TryParse(numStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                                {
                                    totalProgress += pct;
                                    progressCount++;
                                    if (activeTaskName == null) activeTaskName = task.TaskName;
                                }
                            }
                        }
                    }

                    // Mostra nome da tarefa ativa (ou lista de páginas se não houver progresso)
                    if (activeTaskName != null)
                    {
                        BackgroundTaskPages.Text = activeTaskName;
                    }
                    else
                    {
                        var pages = new System.Collections.Generic.HashSet<string>();
                        foreach (var task in tracker.GetAllTasks())
                            pages.Add(task.PageName);
                        BackgroundTaskPages.Text = string.Join(", ", pages);
                    }

                    // Barra de progresso: visível se QUALQUER tarefa tiver progresso reportado
                    if (progressCount > 0 && BackgroundTaskProgressBar != null)
                    {
                        double avg = totalProgress / progressCount;
                        BackgroundTaskProgressBar.Value = avg;
                        BackgroundTaskProgressBar.Visibility = Visibility.Visible;
                    }
                    else if (BackgroundTaskProgressBar != null)
                    {
                        BackgroundTaskProgressBar.Value = 0;
                        BackgroundTaskProgressBar.Visibility = Visibility.Collapsed;
                    }

                    // Animação de "pop" no badge e ícone do botão de monitor
                    if (BtnBackgroundMonitor != null && BtnBackgroundMonitor.Template != null)
                    {
                        BtnBackgroundMonitor.ApplyTemplate();

                        // Animação no badge
                        if (BtnBackgroundMonitor.Template.FindName("TaskBadge", BtnBackgroundMonitor) is Border badge &&
                            badge.RenderTransform is ScaleTransform badgeScale)
                        {
                            var anim = new System.Windows.Media.Animation.DoubleAnimation(1.3, 1.0, TimeSpan.FromMilliseconds(150));
                            badgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                            badgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
                        }

                        // Animação no ícone da engrenagem
                        if (BtnBackgroundMonitor.Template.FindName("monitorIcon", BtnBackgroundMonitor) is TextBlock icon &&
                            icon.RenderTransform is ScaleTransform iconScale)
                        {
                            var iconAnim = new System.Windows.Media.Animation.DoubleAnimation(1.2, 1.0, TimeSpan.FromMilliseconds(150));
                            iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, iconAnim);
                            iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, iconAnim);
                        }
                    }
                }
                else
                {
                    // Mostra ícone de resultado (✓ ou ✗) por alguns segundos antes de recolher
                    bool allOk = !_backgroundTasksHadFailure;
                    TaskStatusIcon.Complete(allOk);

                    // Borda colorida ao redor da notificação
                    BackgroundTaskIndicator.BorderBrush = allOk
                        ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0x4C, 0xAF, 0x50))
                        : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0xF4, 0x43, 0x36));
                    BackgroundTaskIndicator.BorderThickness = new Thickness(1);

                    if (BackgroundTaskProgressBar != null)
                    {
                        BackgroundTaskProgressBar.Value = allOk ? 100 : 0;
                        BackgroundTaskProgressBar.Visibility = Visibility.Collapsed;
                    }

                    var timer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(1.5)
                    };
                    timer.Tick += (s, args) =>
                    {
                        timer.Stop();
                        TaskStatusIcon.Reset();
                        BackgroundTaskIndicator.BorderThickness = new Thickness(0);
                        BackgroundTaskIndicator.BorderBrush = System.Windows.Media.Brushes.Transparent;
                        BackgroundTaskIndicator.Visibility = Visibility.Collapsed;
                    };
                    timer.Start();
                }
            });
        }

        private void CloseBackgroundTaskIndicator_Click(object sender, RoutedEventArgs e)
        {
            BackgroundTaskIndicator.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region OVERLAYS E TOASTS (Helpers)

        public async Task<bool> ShowConfirmationDialog(string message)
        {
            TxtConfirmMessage.Text = message;
            OverlayContainer.Visibility = Visibility.Visible;
            OverlayConfirm.Visibility = Visibility.Visible;
            _confirmCompletionSource?.TrySetResult(false);
            _confirmCompletionSource = new TaskCompletionSource<bool>();
            return await _confirmCompletionSource.Task;
        }

        private void BtnConfirmYes_Click(object sender, RoutedEventArgs e)
        {
            OverlayConfirm.Visibility = Visibility.Collapsed;
            OverlayContainer.Visibility = Visibility.Collapsed;
            _confirmCompletionSource?.SetResult(true);
        }

        private void BtnConfirmNo_Click(object sender, RoutedEventArgs e)
        {
            OverlayConfirm.Visibility = Visibility.Collapsed;
            OverlayContainer.Visibility = Visibility.Collapsed;
            _confirmCompletionSource?.SetResult(false);
        }

        public void ShowSuccess(string title, string message) => ShowNotification(title, message, NotificationType.Success);
        public void ShowError(string title, string message) => ShowNotification(title, message, NotificationType.Error);
        public void ShowInfo(string title, string message) => ShowNotification(title, message, NotificationType.Info);

        public void ShowActionNotification(string title, string message, Action? onAction = null)
        {
            // BeginInvoke, nao Invoke: este metodo e chamado de threads de fundo.
            // O Invoke sincrono bloqueava o produtor e enfileirava trabalho na UI
            // com prioridade de enviar — o mesmo padrao que travava a UI durante
            // carregamentos. A ordem na fila do dispatcher preserva o resultado.
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                var notif = new Controls.UpdateNotification();
                notif.SetContent(title, message, onAction);
                notif.Dismissed += (n) => ActionNotificationContainer.Children.Remove(n);
                ActionNotificationContainer.Children.Clear();
                ActionNotificationContainer.Children.Add(notif);
            });
        }

        private int GetPriorityValue(NotificationType type)
        {
            return type switch { NotificationType.Error => 3, NotificationType.Info => 2, NotificationType.Success => 1, _ => 0 };
        }

        // Nunca descarta um toast de progresso ativo: ele mantém o taskId necessário
        // para receber CompleteProgressToast e registrar o resultado no histórico.
        // Se todos os visíveis forem progresso, permite exceder temporariamente o limite.
        private void MakeRoomForToast()
        {
            if (ToastContainer.Children.Count < MaxVisibleToasts) return;
            for (int i = ToastContainer.Children.Count - 1; i >= 0; i--)
            {
                if (ToastContainer.Children[i] is LugiaToast candidate && !candidate.IsProgress)
                {
                    candidate.Dismiss();
                    return;
                }
            }
        }

        private void ShowNotification(string title, string message, NotificationType type)
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                // "AGUARDE"/"PROCESSANDO" sao progresso (instalacoes, loja) e erros sao
                // criticos — os dois continuam aparecendo mesmo com "Notificações" desligado.
                bool isProgressToast = title == "AGUARDE" || title == "PROCESSANDO";
                if (!Pages.AppSettingsHelper.ShowNotifications && !isProgressToast && type != NotificationType.Error)
                {
                    ConsoleManager.WriteLine($"NOTIFICAÇÃO (silenciada nas opções): [{title}] {message}");
                    return;
                }

                ConsoleManager.WriteLine($"NOTIFICAÇÃO: [{title}] {message}");

                if (!isProgressToast)
                    NotificationHistoryManager.Add(title, message, type);

                string searchId = (type == NotificationType.Info) ? "GENERIC_INFO" : $"{type}|{title}|{message}";

                if (_activeToasts.TryGetValue(searchId, out LugiaToast? existingToast))
                {
                    if (type == NotificationType.Info) existingToast.UpdateMessage(message);
                    else existingToast.IncrementCounter();
                    return;
                }

                var toast = new LugiaToast();
                toast.SetContent(title, message, type);
                _activeToasts[searchId] = toast;

                MakeRoomForToast();

                ToastContainer.Children.Insert(0, toast);

                void OnToastDismissed(LugiaToast t)
                {
                    t.Dismissed -= OnToastDismissed;
                    if (_activeToasts.ContainsKey(searchId)) _activeToasts.Remove(searchId);
                    ToastContainer.Children.Remove(t);
                }
                toast.Dismissed += OnToastDismissed;
            });
        }

        // ⬇️ NOVO: Toast de progresso que transiciona de Info (amarelo) → Success (verde) ou Error (vermelho)
        // O tipo pode ser Neutral (cinza): acao informativa sem veredito de sucesso/erro.
        public void ShowProgressToast(string taskId, string title, string initialMessage, NotificationType toastType = NotificationType.Info)
        {
            // BeginInvoke: ver ShowActionNotification — chamado de thread de fundo,
            // o Invoke sincrono travava o produtor e martelava a UI a cada progresso.
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                // Se já existe um toast para essa tarefa, só atualiza
                if (_progressToasts.TryGetValue(taskId, out var existing))
                {
                    existing.UpdateMessage(initialMessage);
                    return;
                }

                // Cria novo toast do tipo pedido (Info = amarelo, Neutral = cinza)
                var toast = new LugiaToast();
                toast.SetContent(title, initialMessage, toastType);
                toast.NotificationId = $"PROGRESS|{taskId}";
                toast.IsProgress = true;
                toast.SetProgress(0);

                _progressToasts[taskId] = toast;

                // Insere no container
                MakeRoomForToast();
                ToastContainer.Children.Insert(0, toast);

                toast.Dismissed += (t) =>
                {
                    _progressToasts.Remove(taskId);
                    ToastContainer.Children.Remove(t);
                };
            });
        }

        public void UpdateProgressToast(string taskId, string message)
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (_progressToasts.TryGetValue(taskId, out var toast))
                {
                    toast.UpdateMessage(message);
                }
            });
        }

        /// <summary>Preenchimento da barrinha de progresso do toast (0..100).</summary>
        public void UpdateProgressToastValue(string taskId, double percent)
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (_progressToasts.TryGetValue(taskId, out var toast))
                {
                    toast.SetProgress(percent);
                }
            });
        }

        public void CompleteProgressToast(string taskId, bool success, string finalMessage)
            => CompleteProgressToast(taskId, success, finalMessage, null, null);

        /// <summary>
        /// Fecha o toast de progresso. Com <paramref name="finalType"/> = Neutral o
        /// toast continua cinza (nem verde nem vermelho) — usado nas acoes que so'
        /// informam que o processo rodou (ex.: ponto de restauracao).
        /// </summary>
        public void CompleteProgressToast(string taskId, bool success, string finalMessage, NotificationType? finalType, string? finalTitle)
        {
            // BeginInvoke: mesmo padrao dos outros toasts — chamado de thread de fundo.
            // A fila do dispatcher preserva a ordem Update -> Complete.
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (!_progressToasts.TryGetValue(taskId, out var toast)) return;

                // ⭐ MÁGICA: transiciona o toast para o tipo final com animação
                var newType = finalType ?? (success ? NotificationType.Success : NotificationType.Error);
                string title = finalTitle ?? (success ? "CONCLUÍDO" : "FALHA");
                toast.TransitionToType(newType, title, finalMessage);

                // Adiciona ao histórico de notificações
                NotificationHistoryManager.Add(title, finalMessage, newType);

                // Remove do dicionário de progresso (agora é um toast normal com seu próprio ciclo de vida)
                _progressToasts.Remove(taskId);
            });
        }
        #endregion

        #region Loading Overlay Methods

        /// <summary>
        /// Mostra o overlay de carregamento com mensagem personalizada
        /// </summary>
        public void ShowLoading(string message = "Processando...")
        {
            if (LoadingOverlay != null)
            {
                LoadingOverlay.Message = message;
                LoadingOverlay.Visibility = Visibility.Visible;
            }
        }

        /// <summary>
        /// Esconde o overlay de carregamento
        /// </summary>
        public void HideLoading()
        {
            if (LoadingOverlay != null)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// Executa uma operação pesada em background mostrando loading
        /// </summary>
        public async Task<T> ExecuteWithLoadingAsync<T>(string message, Func<T> operation)
        {
            ShowLoading(message);
            try
            {
                return await Task.Run(() => operation());
            }
            finally
            {
                HideLoading();
            }
        }

        /// <summary>
        /// Executa uma operação pesada em background mostrando loading (void)
        /// </summary>
        public async Task ExecuteWithLoadingAsync(string message, Action operation)
        {
            ShowLoading(message);
            try
            {
                await Task.Run(() => operation());
            }
            finally
            {
                HideLoading();
            }
        }

        /// <summary>
        /// Cleanup de recursos e handlers para evitar memory leaks
        /// </summary>
        private void Cleanup()
        {
            if (_isCleanedUp) return;
            _isCleanedUp = true;
            try
            {

                if (_backgroundTasksCts != null)
                {
                    _backgroundTasksCts.Cancel();
                    _backgroundTasksCts.Dispose();
                    _backgroundTasksCts = null;
                }

                if (_navTrimCts != null)
                {
                    _navTrimCts.Cancel();
                    _navTrimCts.Dispose();
                    _navTrimCts = null;
                }


                AggressiveMemoryCleaner.StopIntelligentMonitoring();


                if (_logHandler != null)
                {
                    KitLugia.Core.Logger.OnLogReceived -= _logHandler;
                    _logHandler = null;
                }
                if (_logUpsertHandler != null)
                {
                    KitLugia.Core.Logger.OnLogUpsertReceived -= _logUpsertHandler;
                    _logUpsertHandler = null;
                }
                if (_notificationCountHandler != null)
                {
                    NotificationHistoryManager.OnCountChanged -= _notificationCountHandler;
                    _notificationCountHandler = null;
                }

                Services.BackgroundTaskTracker.Instance.TaskStatusChanged -= BackgroundTaskTracker_TaskStatusChanged;
                Services.BackgroundTaskTracker.Instance.PropertyChanged -= BackgroundTaskTracker_PropertyChanged;

                // Limpa o timer de debounce
                _searchDebounceTimer?.Stop();


                _healthCheckTimer?.Stop();

                // Parar timer de status do GoodbyeDPI
                _goodbyeDpiStatusTimer?.Stop();


                _trayService?.SaveProcessLimits();
                
                // Limpa o serviço de tray
                _trayService?.Dispose();

                // Limpa GoodbyeDPI
                if (_goodbyeDpiProcess != null && !_goodbyeDpiProcess.HasExited)
                {
                    try
                    {
                        _goodbyeDpiProcess.Kill();
                        if (!_goodbyeDpiProcess.WaitForExit(2000))
                            Logger.Log("GOODBYEDPI: Processo nao encerrou a tempo");
                        else
                            Logger.Log("GOODBYEDPI: Processo encerrado no cleanup");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("GoodbyeDPI.Cleanup", ex.Message);
                    }
                    _goodbyeDpiProcess.Dispose();
                    _goodbyeDpiProcess = null;
                }

                // Limpa toasts ativos
                _activeToasts.Clear();


                _showWindowEvent?.Dispose();
                _showWindowEvent = null;
            }
            catch (Exception ex)
            {
                Logger.LogError("MainWindow.Cleanup", ex.Message);
            }
        }

        // 📍 ANIMAÇÃO 21: Splash Screen de Intro (controlada por configuração) - MainWindow.xaml.cs linha ~1451-1650
        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (StartMinimized)
            {
                // Tray mode: skip intro animation, finish init immediately
                if (SplashScreen != null) SplashScreen.Visibility = Visibility.Collapsed;
                OnIntroFinished();
            }
            else
            {
                // Splash visível (Opacity=1, Z=99999) cobre MainFrame + sidebar.
                // MainFrame já fica pronto atrás; OnIntroFinished só ativa a sidebar.
                if (SplashScreen != null) SplashScreen.Opacity = 1;
                EnsureUIInitialized();
                _ = LoadIntroSettingsAndPlay();
            }
            _ = CheckForUpdateNotificationAsync();
            _ = CheckShrinkCompletionAsync();
            _ = CheckForAvailableUpdateOnStartupAsync();
        }

        private async Task CheckShrinkCompletionAsync()
        {
            try
            {
                await Task.Delay(3000);
                Logger.Log("[SHRINK] Verificando conclusão do shrink...");
                bool completed = await RefindManager.IsPreBootCompletedAsync();

                if (completed)
                {
                    Logger.Log("[SHRINK] Shrink concluído! Restaurando bootmgfw.efi...");
                    var (ok, msg) = await EmergencyBcdBootManager.CleanupAsync();
                    if (ok)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            ShowSuccess("SHRINK CONCLUÍDO",
                                "A partição foi reduzida com sucesso!\n\n" +
                                "O Windows Boot Manager foi restaurado.");
                        });
                    }
                    else
                    {
                        Logger.Log($"[SHRINK] Cleanup: {msg}");
                    }
                }
                else
                {
                    // Sem marcador: verifica se o bootmgfw.efi foi substituído
                    // (caso o reboot não tenha completado o shrink)
                    Logger.Log("[SHRINK] Nenhum marcador encontrado.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[SHRINK] Erro na verificação pós-reboot: {ex.Message}");
            }
        }

        /// <summary>
        /// Verifica se há atualização disponível no GitHub ao iniciar o app.
        /// Se houver: envia toast Windows (visível mesmo com app fechado) + banner in-app.
        /// Usa flag de disco para não repetir a mesma versão.
        /// </summary>
        private async Task CheckForAvailableUpdateOnStartupAsync()
        {
            try
            {
                // Espera 8s para não competir com a intro animation e carregamento inicial.
                // Token em local: o app pode fechar nesses 8 s (o campo vira null).
                var cts = _backgroundTasksCts;
                if (cts == null) return;
                await Task.Delay(8000, cts.Token);

                var release = await GitHubUpdater.GetLatestReleaseAsync();
                if (release == null) return;

                var latestVersion = ParseVersionSafe(release.TagName);
                var currentVersion = GetCurrentVersionSafe();

                if (latestVersion == null || currentVersion == null || latestVersion <= currentVersion)
                    return;

                // Verificar se já notificamos esta versão (flag de disco)
                var flagDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KitLugia");
                var flagFile = System.IO.Path.Combine(flagDir, $"update_notified_{release.TagName}.txt");

                if (System.IO.File.Exists(flagFile))
                {
                    Logger.Log($"🔔 Update notification já enviada para {release.TagName} — pulando");
                    return;
                }

                Logger.Log($"🔔 Nova versão disponível: {release.TagName} (atual: {currentVersion})");

                // 1. Toast Windows nativo (Action Center) — aparece mesmo com app fechado
                string toastTitle = "KitLugia - Atualização Disponível";
                string toastMsg = $"Nova versão {release.TagName} disponível!";
                if (!string.IsNullOrEmpty(release.Name))
                    toastMsg += $" {release.Name}";
                WindowsToastNotifier.Show(toastTitle, toastMsg);

                // 2. Banner in-app (só aparece se o usuário estiver dentro do app)
                string bannerTitle = "🚀 Atualização Disponível";
                string bannerMsg = $"Nova versão {release.TagName}";
                if (!string.IsNullOrEmpty(release.Name))
                    bannerMsg += $" - {release.Name}";
                bannerMsg += $"\n\nSua versão: {currentVersion}\nNova versão: {latestVersion}";
                if (!string.IsNullOrWhiteSpace(release.Body))
                {
                    const int maxUpdatePreviewChars = 1800;
                    string releasePreview = release.Body.Trim();
                    if (releasePreview.Length > maxUpdatePreviewChars)
                        releasePreview = releasePreview[..maxUpdatePreviewChars].TrimEnd() +
                            "\n\n… descrição resumida nesta notificação. Abra a página Atualizar para ler as notas completas.";
                    else
                        releasePreview += "\n\nAbra a página Atualizar para ver as notas completas.";
                    bannerMsg += $"\n\n{releasePreview}";
                }

                Dispatcher.Invoke(() =>
                {
                    ShowActionNotification(bannerTitle, bannerMsg, () =>
                    {
                        // Ao clicar: navegar para a aba de atualização
                        MainFrame?.Navigate(new Uri("/Pages/UpdatePage.xaml", UriKind.Relative));
                    });
                });

                // Salvar flag para não repetir
                if (!System.IO.Directory.Exists(flagDir)) System.IO.Directory.CreateDirectory(flagDir);
                System.IO.File.WriteAllText(flagFile, $"{DateTime.Now:O}");

                // Limpar flags de versões anteriores (manter só as últimas 5)
                try
                {
                    var oldFlags = System.IO.Directory.GetFiles(flagDir, "update_notified_v*.txt")
                        .OrderByDescending(f => f)
                        .Skip(5)
                        .ToList();
                    foreach (var old in oldFlags) System.IO.File.Delete(old);
                }
                catch { }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Log($"⚠️ Erro na verificação de update no startup: {ex.Message}");
            }
        }

        private static Version? ParseVersionSafe(string tag)
        {
            try
            {
                var cleanTag = tag.StartsWith("v") ? tag[1..] : tag;
                return Version.Parse(cleanTag);
            }
            catch { return null; }
        }

        private static Version? GetCurrentVersionSafe()
        {
            try
            {
                return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            }
            catch { return null; }
        }

        private async Task CheckForUpdateNotificationAsync()
        {
            var notificationFile = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UPDATE_COMPLETE.txt");
            if (System.IO.File.Exists(notificationFile))
            {
                try
                {
                    string json = System.IO.File.ReadAllText(notificationFile);
                    var info = System.Text.Json.JsonSerializer.Deserialize<UpdateCompleteInfo>(json);
                    if (info != null)
                    {
                        bool isReinstall = info.OldVersion == info.NewVersion;
                        string versionLine = $"{info.OldVersion}  --->  {info.NewVersion}";
                        if (isReinstall)
                            versionLine += "  Reinstalado";
                        string message = $"{versionLine}\n\nO KitLugia foi {(isReinstall ? "reinstalado" : "atualizado")} com sucesso.";

                        await Dispatcher.InvokeAsync(() =>
                        {
                            var notif = new Controls.UpdateNotification();
                            notif.SetUpdateContent("Atualização Concluída", message, info.NewVersion, info.OldVersion);
                            notif.Dismissed += (n) => ActionNotificationContainer.Children.Remove(n);
                            ActionNotificationContainer.Children.Clear();
                            ActionNotificationContainer.Children.Add(notif);
                        });
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                System.IO.File.Delete(notificationFile);
            }
        }

        private class UpdateCompleteInfo
        {
            public string OldVersion { get; set; } = "";
            public string NewVersion { get; set; } = "";
        }

        private async Task LoadIntroSettingsAndPlay()
        {
            // Garante que o layout WPF terminou de renderizar antes de iniciar qualquer animação
            await Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => { }));

            bool introEnabled = true;
            double introDuration = 2.2;

            try
            {
                (introEnabled, introDuration) = await Task.Run(() => ReadIntroSettingsWithTimeout())
                    .WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch (Exception ex)
            {
                Logger.Log($"WinTune: Erro ao carregar configurações de intro: {ex.Message}, usando valores padrão");
            }

            if (introEnabled)
            {
                PlayIntroAnimation(introDuration);
                // Safety: garante OnIntroFinished mesmo se o Storyboard Completed falhar
                var safetyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(introDuration + 1.5) };
                safetyTimer.Tick += (s, args) => { safetyTimer.Stop(); if (!_introCompleted) OnIntroFinished(); };
                safetyTimer.Start();
            }
            else
            {
                SkipIntroAnimation();
            }
        }

        private (bool enabled, double duration) ReadIntroSettingsWithTimeout()
        {
            try
            {
                string configDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KitLugia");
                string configPath = System.IO.Path.Combine(configDir, "settings.json");

                if (!System.IO.Directory.Exists(configDir))
                    System.IO.Directory.CreateDirectory(configDir);

                if (!System.IO.File.Exists(configPath))
                {
                    var defaultSettings = new AppSettings();
                    string json = System.Text.Json.JsonSerializer.Serialize(defaultSettings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    System.IO.File.WriteAllText(configPath, json);
                    return (defaultSettings.IntroAnimationEnabled, defaultSettings.IntroDuration);
                }

                string existingJson = System.IO.File.ReadAllText(configPath);
                var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(existingJson);
                if (settings != null)
                    return (settings.IntroAnimationEnabled, settings.IntroDuration);
            }
            catch (Exception ex)
            {
                Logger.LogError("MainWindow.ReadIntroSettings", ex.Message);
            }

            return (true, 2.2);
        }

        // Classe auxiliar local para ler settings.json (apenas propriedades necessárias para intro)
        private class AppSettings
        {
            public bool IntroAnimationEnabled { get; set; } = true;
            public double IntroDuration { get; set; } = 3.0;
        }

        // Flag para garantir que SkipIntroAnimation só seja chamado uma vez
        private bool _introCompleted = false;

        // Intro — restaurada com fade-in, scale, glow, translate, fade-out (animação completa)
        private void PlayIntroAnimation(double duration)
        {
            double fadeInT = duration * 0.23;
            double delayT = duration * 0.23;
            double moveT = duration * 0.27;
            double fadeOutT = duration * 0.09;
            double menuT = duration * 0.14;
            double moveStart = fadeInT + delayT;
            double fadeOutStart = moveStart + moveT;
            double menuStart = fadeOutStart + fadeOutT;

            var sb = new Storyboard();
            if (SplashScreen != null)
            {
                // Sem fade-in de opacidade: o splash já está em Opacity=1 para cobrir
                // o MainFrame desde o primeiro frame (setado em Window_Loaded).
                A(sb, SplashScale, "ScaleX", 0.5, 1.0, fadeInT, 0, new CubicEase { EasingMode = EasingMode.EaseOut });
                A(sb, SplashScale, "ScaleY", 0.5, 1.0, fadeInT, 0, new CubicEase { EasingMode = EasingMode.EaseOut });
                if (SplashGlow != null) A(sb, SplashGlow, "BlurRadius", 30, 50, fadeInT * 0.5, 0, new CubicEase { EasingMode = EasingMode.EaseOut });
                if (SplashSubtext != null) A(sb, SplashSubtext, "Opacity", 0, 1, fadeInT, fadeInT * 0.6, new CubicEase { EasingMode = EasingMode.EaseOut });
                P(sb, fadeInT);
                A(sb, SplashTranslate, "X", 0, -400, moveT, moveStart, new CubicEase { EasingMode = EasingMode.EaseInOut });
                A(sb, SplashTranslate, "Y", 0, -300, moveT, moveStart, new CubicEase { EasingMode = EasingMode.EaseInOut });
                A(sb, SplashScale, "ScaleX", 1.0, 0.25, moveT, moveStart, new CubicEase { EasingMode = EasingMode.EaseInOut });
                A(sb, SplashScale, "ScaleY", 1.0, 0.25, moveT, moveStart, new CubicEase { EasingMode = EasingMode.EaseInOut });
                A(sb, SplashScreen, "Opacity", 1, 0, fadeOutT, fadeOutStart, new CubicEase { EasingMode = EasingMode.EaseIn });
            }
            if (SidebarPanel != null) A(sb, SidebarPanel, "Opacity", 0, 1, menuT, menuStart, new CubicEase { EasingMode = EasingMode.EaseOut });
            // MainFrame já está visível (Opacity=1) atrás do splash.
            // Apenas a sidebar é animada aqui; aparece suave quando o splash sumir.
            sb.Completed += (_, _) => { OnIntroFinished(); };
            sb.Begin();
        }

        private static void A(Storyboard sb, DependencyObject t, string p, double from, double to, double dur, double begin, IEasingFunction? easing = null)
        {
            var anim = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromSeconds(dur), BeginTime = TimeSpan.FromSeconds(begin), EasingFunction = easing };
            Storyboard.SetTarget(anim, t); Storyboard.SetTargetProperty(anim, new PropertyPath(p)); sb.Children.Add(anim);
        }

        private void P(Storyboard sb, double fadeInTime)
        {
            var ps = new[] { Particle1, Particle2, Particle3, Particle4, Particle5, Particle6 };
            var rng = new Random();
            foreach (var p in ps)
            {
                if (p == null) continue;
                double d = rng.NextDouble() * 0.3;
                A(sb, p, "Opacity", 0, 0.6, fadeInTime, d, new CubicEase { EasingMode = EasingMode.EaseOut });
                A(sb, p, "(UIElement.RenderTransform).(TranslateTransform.X)", 0, rng.Next(-50, 50), fadeInTime, d, new CubicEase { EasingMode = EasingMode.EaseOut });
                A(sb, p, "(UIElement.RenderTransform).(TranslateTransform.Y)", 0, rng.Next(-50, 50), fadeInTime, d, new CubicEase { EasingMode = EasingMode.EaseOut });
            }
        }



        // Pular animação de intro e mostrar menu diretamente
        private void SkipIntroAnimation()
        {
            if (_introCompleted) return;

            if (SplashScreen != null)
            {
                SplashScreen.BeginAnimation(FrameworkElement.OpacityProperty, null);
                SplashScreen.Opacity = 0;
                SplashScreen.IsHitTestVisible = false;
                SplashScreen.Visibility = Visibility.Collapsed;
            }

            // Fade-in do menu lateral
            var menuFadeInStoryboard = new Storyboard();

            if (SidebarPanel != null)
            {
                var sidebarOpacityAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(0.3),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(sidebarOpacityAnimation, SidebarPanel);
                Storyboard.SetTargetProperty(sidebarOpacityAnimation, new PropertyPath("Opacity"));
                menuFadeInStoryboard.Children.Add(sidebarOpacityAnimation);
            }

            // MainFrame já está visível atrás do splash. Só a sidebar é animada.

            menuFadeInStoryboard.Completed += (_, _) => { OnIntroFinished(); };
            menuFadeInStoryboard.Begin();

            // Safety: garante OnIntroFinished mesmo se o Storyboard Completed falhar
            var safetyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0) };
            safetyTimer.Tick += (s, args) => { safetyTimer.Stop(); if (!_introCompleted) OnIntroFinished(); };
            safetyTimer.Start();
        }

        private void OnIntroFinished()
        {
            if (_introCompleted) return;
            _introCompleted = true;

            // Garante que a Sidebar fique visível (fallback caso a storyboard não tenha completado)
            // MainFrame já está em Opacity=1, coberto pelo splash até agora.
            if (SidebarPanel != null)
            {
                SidebarPanel.BeginAnimation(FrameworkElement.OpacityProperty, null);
                SidebarPanel.Opacity = 1;
                SidebarPanel.Visibility = Visibility.Visible;
            }

            if (SplashScreen != null)
            {
                SplashScreen.BeginAnimation(FrameworkElement.OpacityProperty, null);
                SplashScreen.Opacity = 0;
                SplashScreen.IsHitTestVisible = false;
                SplashScreen.Visibility = Visibility.Collapsed;
            }

            // GoodbyeDPI timer só inicia agora (não compete com a intro)
            _goodbyeDpiStatusTimer?.Start();

            // Auto-start do GoodbyeDPI (adiado para não competir com animações)
            if (_goodbyeDpiAutoStart && !GoodbyeDPIActive)
            {
                DispatcherTimer autoStartTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                autoStartTimer.Tick += (s, args) =>
                {
                    autoStartTimer.Stop();
                    ActivateGoodbyeDPI();
                    Logger.Log("GOODBYEDPI: Auto-start ativado");
                };
                autoStartTimer.Start();
            }

            // Dashboard já carregou via Loaded com delay de 80ms; não precisa fazer nada aqui
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isShuttingDown) return;

            // Verificar se deve minimizar para tray em vez de fechar
            if (TrayService != null && TrayService.CloseToTray && TrayService.IsTrayEnabled)
            {
                e.Cancel = true; // Cancelar o fechamento
                this.Hide(); // Minimizar para tray
                try { _trayService?.ShowMinimizedNotification(); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                KitLugia.Core.Logger.Log("🔔 Janela minimizada para Tray (Close to Tray ativado)");
            }
            else
            {
                KitLugia.Core.Logger.Log("👋 Fechando aplicação (Close to Tray desativado ou Tray desativado)");
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            Cleanup();
            base.OnClosed(e);
        }

        /// <summary>
        /// Encerra o aplicativo corretamente, respeitando ou bypassando CloseToTray.
        /// </summary>
        public void ForceShutdown()
        {
            _isShuttingDown = true;
            // OnClosed chama Cleanup(), que é o proprietário do Dispose do tray.
            // Não descartar aqui também: Shutdown() dispara OnClosed logo em seguida.
            Application.Current.Shutdown();
        }

        #endregion
    }
}
