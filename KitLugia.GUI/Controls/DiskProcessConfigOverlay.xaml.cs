using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using KitLugia.Core.TaskManager;

namespace KitLugia.GUI.Controls
{
    /// <summary>
    /// Overlay de configuração do limite de disco de um processo (aberto pelo gear ⚙️
    /// do card "Disco por processo" no Monitor de RAM).
    /// </summary>
    public partial class DiskProcessConfigOverlay : System.Windows.Controls.UserControl
    {
        public event Action<DiskProcessLimitConfig>? ConfigSaved;
        public event Action? OverlayClosed;

        private readonly string _processName;
        private readonly int _pid;

        public DiskProcessConfigOverlay(string processName, int pid, DiskProcessLimitConfig? config)
        {
            InitializeComponent();
            _processName = processName;
            _pid = pid;

            TxtProcessName.Text = pid > 0 ? $"{processName} (PID {pid})" : $"{processName} (não está rodando)";
            BtnKill.IsEnabled = pid > 0;
            BtnOpenLocation.IsEnabled = pid > 0;
            ChkEnabled.IsChecked = config?.Enabled ?? true;
            TxtLimit.Text = (config?.LimitPercent ?? 50).ToString();
            TxtLimit.IsEnabled = true;
            TxtLimit.Opacity = 1;
        }

        public void Open() => Visibility = Visibility.Visible;

        private void Close()
        {
            if (Parent is System.Windows.Controls.Grid overlayContainer)
            {
                overlayContainer.Children.Remove(this);
                if (overlayContainer.Children.OfType<UIElement>().All(c => c.Visibility != Visibility.Visible))
                    overlayContainer.Visibility = Visibility.Collapsed;
            }
            OverlayClosed?.Invoke();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
        private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtLimit.Text?.Trim(), out int pct) || pct < 10 || pct > 90)
            {
                System.Windows.MessageBox.Show("Digite um limite de 10 a 90%.", "Limite inválido",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            bool enabled = ChkEnabled.IsChecked == true;
            ConfigSaved?.Invoke(new DiskProcessLimitConfig
            {
                ProcessName = _processName,
                LimitPercent = pct,
                Enabled = enabled
            });
            Close();
        }

        private void BtnKill_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.MessageBox.Show($"Encerrar {_processName} (PID {_pid})?\n\nDados não salvos serão perdidos.",
                    "Encerrar processo", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                var p = Process.GetProcessById(_pid);
                p.Kill();
                Close();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Não foi possível encerrar: {ex.Message}", "Encerrar processo",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnOpenLocation_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var p = Process.GetProcessById(_pid);
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                if (string.IsNullOrEmpty(path))
                {
                    System.Windows.MessageBox.Show("Não foi possível obter o arquivo deste processo.",
                        "Abrir local", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Não foi possível abrir o local: {ex.Message}", "Abrir local",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
