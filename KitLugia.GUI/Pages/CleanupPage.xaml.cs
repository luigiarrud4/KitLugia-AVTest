using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KitLugia.Core;
using KitLugia.GUI.Extensions;
using KitLugia.GUI.Helpers;

using Button = System.Windows.Controls.Button;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;

namespace KitLugia.GUI.Pages
{
    public partial class CleanupPage : Page
    {
        private bool _isCleaning = false;
        private bool _isCleanupOperation;
        private bool _isCleanedUp;
        private List<CleanupBlockedPath> _lastCleanupBlockedPaths = new();
        private List<KitLugia.Core.RegistryCleaner.RegistryIssue>? _registryIssues;
        private List<RegistryIssueViewModel> _registryIssueViewModels = new();

        public CleanupPage()
        {
            InitializeComponent();
            this.Unloaded += CleanupPage_Unloaded;
            this.Loaded += CleanupPage_Loaded;
            InitEvidenceList();
        }

        public void Cleanup()
        {
            if (_isCleanedUp) return;
            _isCleanedUp = true;
            if (InstallMonitor.IsRunning)
            {
                InstallMonitor.OnChange -= OnMonitorChange;
                InstallMonitor.Stop();
            }
            InstallMonitor.OnChange -= OnMonitorChange;
            TxtLog?.Clear();
            this.Unloaded -= CleanupPage_Unloaded;
            this.Loaded -= CleanupPage_Loaded;
            this.DataContext = null;
        }

        private void CleanupPage_Unloaded(object sender, RoutedEventArgs e) => Cleanup();

        private async void CleanupPage_Loaded(object sender, RoutedEventArgs e)
        {
            // Detecta navegadores automaticamente ao abrir a página
            await DetectBrowsersAsync();
        }

        private void AddLog(string message)
        {
            string time = DateTime.Now.ToString("HH:mm:ss");
            TxtLog.AppendText($"\n[{time}] {message}");
            LogScroller.ScrollToBottom();
        }

        private async void BtnDiagnoseBlocked_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning || _isCleanupOperation) return;

            var blockedPaths = _lastCleanupBlockedPaths.ToArray();
            if (blockedPaths.Length == 0)
            {
                AddLog("Nenhum bloqueio de arquivo disponível para diagnóstico. Execute uma limpeza primeiro.");
                return;
            }

            _isCleanupOperation = true;
            BtnDiagnoseBlocked.IsEnabled = false;
            AddLog($"Consultando o Windows sobre {blockedPaths.Length} arquivo(s) bloqueado(s)...");
            try
            {
                var analysis = await Task.Run(() => CleanupLockDiagnostics.Analyze(blockedPaths));
                AddLog(analysis.Message);

                foreach (var process in analysis.Processes)
                {
                    string exe = string.IsNullOrWhiteSpace(process.ExecutablePath)
                        ? "caminho do executável indisponível"
                        : process.ExecutablePath;
                    AddLog($"  • {process.ProcessName} (PID {process.ProcessId}, sessão {process.SessionId}) — {exe}");
                }

                if (analysis.Processes.Count > 0)
                    AddLog("Feche o aplicativo normalmente e tente a limpeza novamente. Nenhum processo foi encerrado pelo Kit.");
                else
                    AddLog("O diagnóstico é somente leitura. Bloqueios de permissão/ACL não são resolvidos encerrando processos.");
            }
            catch (Exception ex)
            {
                AddLog($"Falha no diagnóstico de bloqueios: {ex.Message}");
            }
            finally
            {
                _isCleanupOperation = false;
                BtnDiagnoseBlocked.IsEnabled = _lastCleanupBlockedPaths.Count > 0;
            }
        }

        private void RememberBlockedPaths(IReadOnlyList<CleanupBlockedPath> blockedPaths)
        {
            _lastCleanupBlockedPaths = blockedPaths.ToList();
            BtnDiagnoseBlocked.IsEnabled = _lastCleanupBlockedPaths.Count > 0;
            if (_lastCleanupBlockedPaths.Count > 0)
                AddLog($"{_lastCleanupBlockedPaths.Count} caminho(s) com bloqueio de compartilhamento foram guardados para diagnóstico (amostra limitada a 256).");
        }

        // ─── Limpeza de Arquivos Temporários ────────────────────────────────────

        private async void BtnCleanTemp_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpeza de Temporários...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Temporários", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanTemporaryFiles(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var line in result.Log) AddLog(line);
                bool hasWarnings = HasCleanupWarnings(result.Log);
                string freed = $"{result.TotalBytesFreed / 1024 / 1024:N1} MB liberados";
                AddLog($"{(hasWarnings ? "⚠" : "✅")} {(hasWarnings ? "Concluído com avisos" : "Concluído")}. {freed}.");
                // Arquivos recentes/bloqueados são preservados por projeto; isso é
                // uma conclusão parcial válida, não uma falha da tarefa em background.
                Services.BackgroundTaskTracker.Instance.CompleteTask(
                    taskId, true, hasWarnings ? $"Concluída com avisos — {freed}. Alguns itens foram preservados." : $"Concluída — {freed}.");
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCleanUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            var mainWindow = Application.Current.MainWindow as MainWindow;
            if (mainWindow == null || !await mainWindow.ShowConfirmationDialog(
                "Limpar arquivos com mais de 24 horas em C:\\Windows\\SoftwareDistribution\\Download?\n\nSe o Windows Update estiver baixando ou instalando atualizações, adie esta ação. Arquivos bloqueados serão preservados; o Windows poderá baixar novamente os removidos."))
                return;

            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpeza de Windows Update...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Windows Update", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanWindowsUpdateCache(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var line in result.Log) AddLog(line);
                bool hasWarnings = HasCleanupWarnings(result.Log);
                string freed = $"{result.TotalBytesFreed / 1024 / 1024:N1} MB liberados";
                string completion = hasWarnings
                    ? $"Concluída com avisos — {freed}. Arquivos em uso/permissão foram preservados."
                    : $"Concluída — {freed}.";
                AddLog($"{(hasWarnings ? "⚠" : "✅")} {completion}");
                // Arquivos antigos do Windows Update que estiverem em uso são
                // preservados. A remoção parcial continua sendo uma execução
                // concluída com avisos; exceções reais seguem no catch.
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, true, completion);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCleanShaders_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpeza de Cache GPU...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Cache GPU", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanShaderCaches(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var line in result.Log) AddLog(line);
                bool hasWarnings = HasCleanupWarnings(result.Log);
                string freed = $"{result.TotalBytesFreed / 1024 / 1024:N1} MB liberados";
                string completion = hasWarnings
                    ? $"Concluída com avisos — {freed}. Arquivos em uso/permissão foram preservados."
                    : $"Concluída — {freed}.";
                AddLog($"{(hasWarnings ? "⚠" : "✅")} {completion}");
                // Cache de shader é descartável e pode estar parcialmente em uso
                // pela GPU/driver. Arquivos bloqueados são preservados; isso não
                // invalida os demais GB já removidos nem deve marcar a tarefa como
                // Failed (o que induz o usuário a repetir a limpeza sem benefício).
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, true, completion);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnFullClean_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            var mainWindow = Application.Current.MainWindow as MainWindow;
            if (mainWindow == null || !await mainWindow.ShowConfirmationDialog(
                "A Limpeza Padrão altera somente estes alvos:\n\n• TEMP/TMP do usuário e Windows\\Temp (arquivos com mais de 1 hora)\n• Windows Update\\Download (arquivos com mais de 24 horas)\n• Caches NVIDIA/AMD de shaders (arquivos com mais de 1 hora)\n\nNão inclui navegador, Lixeira, Prefetch, thumbnails, histórico ou arquivos pessoais. Se o Windows Update estiver em andamento, adie a limpeza. Continuar?"))
                return;

            _isCleaning = true;
            TxtLog.Text = "=== INICIANDO LIMPEZA PADRÃO ===";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza Padrão", "Cleanup");
            try
            {
                // Limpeza padrão
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.RunFullCleanup(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var line in result.Log) AddLog(line);

                AddLog("Cache de navegadores não entra na Limpeza Padrão. Use a seção própria se quiser limpar.");

                long totalBytes = result.TotalBytesFreed;
                AddLog("==================================");
                bool hasWarnings = HasCleanupWarnings(result.Log);
                AddLog($"{(hasWarnings ? "⚠" : "✅")} TOTAL LIBERADO: {totalBytes / 1024 / 1024:N1} MB{(hasWarnings ? " (com avisos; consulte o log)" : "")}");

                // Arquivos temporários em uso/sem permissão são ignorados por segurança.
                // Isso pode gerar avisos, mas não significa que a operação inteira falhou:
                // o CleanupManager terminou normalmente e removeu os demais arquivos.
                string completionMessage = $"{totalBytes / 1024 / 1024:N1} MB liberados{(hasWarnings ? " com avisos" : "")}";
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, true, completionMessage);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCompactOS_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                var mw = System.Windows.Application.Current.MainWindow as MainWindow;
                if (mw != null && !await mw.ShowConfirmationDialog(
                    "CompactOS comprime arquivos do Windows e pode demorar bastante.\n\nDeseja iniciar agora?"))
                {
                    return;
                }

                await Task.Run(() => Toolbox.CompactOS());
                AddLog("Iniciado processo de CompactOS em janela externa.");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnCompactOS_Click", ex.Message);
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        // ─── Limpeza de Lixeira, Prefetch, Thumbnails ───────────────────────────

        private async void BtnCleanRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            var mainWindow = Application.Current.MainWindow as MainWindow;
            if (mainWindow == null || !await mainWindow.ShowConfirmationDialog(
                "Esvaziar a Lixeira de todas as unidades fixas?\n\nOs arquivos serão excluídos permanentemente e não poderão ser restaurados pela Lixeira."))
                return;

            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpando Lixeira...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Lixeira", "Cleanup");
            try
            {
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanRecycleBin(buf.OnNext));
                buf.Flush();
                bool success = !result.Message.StartsWith("Erro", StringComparison.OrdinalIgnoreCase);
                AddLog($"{(success ? "✅" : "❌")} {result.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, success, result.Message);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCleanPrefetch_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpando Prefetch...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Prefetch", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanPrefetchFiles(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var blocked in result.BlockedFiles) AddLog($"⚠ {blocked}");
                AddLog($"{(result.BlockedFiles.Count == 0 ? "✅" : "⚠")} {result.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.BlockedFiles.Count == 0, result.Message);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCleanThumbnails_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpando Cache de Thumbnails...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Thumbnails", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => Toolbox.CleanThumbnailCacheFiles(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                foreach (var blocked in result.BlockedFiles) AddLog($"⚠ {blocked}");
                AddLog($"{(result.BlockedFiles.Count == 0 ? "✅" : "⚠")} {result.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.BlockedFiles.Count == 0, result.Message);
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        // ─── Cache de Navegadores ────────────────────────────────────────────────

        private async void BtnDetectBrowsers_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                await DetectBrowsersAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnDetectBrowsers_Click", ex.Message);
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        private async Task DetectBrowsersAsync()
        {
            TxtBrowserCacheTotal.Text = "Detectando navegadores...";
            TxtNoBrowsers.Visibility = Visibility.Collapsed;

            var browsers = await Task.Run(() => BrowserCacheManager.GetDetectedBrowsers());

            if (browsers.Count == 0)
            {
                BrowserList.ItemsSource = null;
                TxtNoBrowsers.Visibility = Visibility.Visible;
                TxtBrowserCacheTotal.Text = "Nenhum navegador detectado.";
                return;
            }

            BrowserList.ItemsSource = browsers;
            TxtNoBrowsers.Visibility = Visibility.Collapsed;

            long total = browsers.Sum(b => b.CacheSizeBytes);
            TxtBrowserCacheTotal.Text = $"{browsers.Count} navegador(es) detectado(s) — {FormatBytes(total)} de cache";
        }

        private async void BtnCleanAllBrowsers_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = "[Iniciando] Limpeza de cache de navegadores...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpeza de Navegadores", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => BrowserCacheManager.CleanAllBrowserCaches(buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();

                foreach (var br in result.Results)
                    AddLog($"  {br.BrowserName}: {br.Message}");

                bool success = result.Results.All(br => br.FailedItems == 0);
                AddLog($"{(success ? "✅" : "⚠")} Total: {result.TotalBytes / 1024 / 1024:N1} MB liberados de {result.Results.Count} navegador(es).{(success ? "" : " Consulte os arquivos ignorados no log.")}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, success);

                // Atualiza a lista
                await DetectBrowsersAsync();
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        private async void BtnCleanSingleBrowser_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string? browserName = btn.Tag?.ToString();
            if (string.IsNullOrEmpty(browserName)) return;

            if (_isCleaning) return;
            _isCleaning = true;
            TxtLog.Text = $"[Iniciando] Limpando cache do {browserName}...";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Limpeza do {browserName}", "Cleanup");
            try
            {
                using var lockCapture = CleanupLockDiagnostics.BeginCapture();
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() => BrowserCacheManager.CleanBrowserCache(browserName, buf.OnNext));
                RememberBlockedPaths(lockCapture.GetBlockedPaths());
                buf.Flush();
                bool success = result.Found && result.FailedItems == 0;
                AddLog($"{(success ? "✅" : "⚠")} {result.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, success, result.Message);

                await DetectBrowsersAsync();
            }
            catch (Exception ex)
            {
                AddLog($"❌ ERRO: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                _isCleaning = false;
            }
        }

        // ─── Limpador de Registro ────────────────────────────────────────────────

        private async void BtnScanRegistry_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                TxtRegistryScanResult.Text = "Escaneando registro...";
                TxtRegistryScanResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 165, 0));
                BtnCleanRegistry.IsEnabled = false;
                RegistryIssuesBorder.Visibility = Visibility.Collapsed;

                var buf = new LogBuffer(AddLog);
                _registryIssues = await Task.Run(() =>
                    KitLugia.Core.RegistryCleaner.ScanForIssues(buf.OnNext));
                buf.Flush();

                int cleanableCount = _registryIssues.Count(KitLugia.Core.RegistryCleaner.CanCleanIssue);
                int blockedCount = _registryIssues.Count - cleanableCount;
                TxtRegistryScanResult.Text = $"{_registryIssues.Count} item(ns) encontrado(s) — {cleanableCount} valores nomeados elegíveis, {blockedCount} somente diagnóstico/bloqueados.";
                TxtRegistryScanResult.Foreground = _registryIssues.Count > 0
                    ? new SolidColorBrush(Color.FromRgb(255, 165, 0))
                    : new SolidColorBrush(Color.FromRgb(76, 175, 80));

                // Exibe lista de problemas
                _registryIssueViewModels = _registryIssues.Select(i => new RegistryIssueViewModel(i)).ToList();
                RegistryIssuesList.ItemsSource = _registryIssueViewModels;
                RegistryIssuesBorder.Visibility = _registryIssueViewModels.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

                BtnCleanRegistry.IsEnabled = false;
                BtnCopyRegistryIssues.IsEnabled = _registryIssues.Count > 0;
                AddLog($"Scan de registro: {_registryIssues.Count} itens encontrados ({cleanableCount} selecionaveis).");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnScanRegistry_Click", ex.Message);
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        private async void BtnCleanRegistry_Click(object sender, RoutedEventArgs e)
        {
            if (_registryIssues == null || _registryIssues.Count == 0) return;
            var selectedIssues = _registryIssueViewModels
                .Where(i => i.IsSelected && i.CanClean)
                .Select(i => i.Issue)
                .ToList();

            if (selectedIssues.Count == 0)
            {
                AddLog("Selecione pelo menos um item permitido antes de limpar.");
                return;
            }

            var mw = System.Windows.Application.Current.MainWindow as MainWindow;
            if (mw != null)
            {
                int safeCount = selectedIssues.Count;
                if (!await mw.ShowConfirmationDialog($"Remover {safeCount} entrada(s) segura(s) do registro?\n\nEntradas marcadas como 'não seguras' serão ignoradas."))
                    return;
            }

            BtnCleanRegistry.IsEnabled = false;
            TxtLog.Text = "[Iniciando] Limpeza de registro...";

            try
            {
            var buf = new LogBuffer(AddLog);
            var result = await Task.Run(() =>
                KitLugia.Core.RegistryCleaner.CleanSelectedIssues(selectedIssues, buf.OnNext));
            buf.Flush();

            foreach (var line in result.Log) AddLog(line);
            AddLog($"{(result.IssuesSkipped == 0 ? "✅" : "⚠")} Registro: {result.IssuesCleaned} valores removidos, {result.IssuesSkipped} ignorados/falharam.");

            TxtRegistryScanResult.Text = $"{(result.IssuesSkipped == 0 ? "Concluído" : "Concluído com avisos")}: {result.IssuesCleaned} valores removidos, {result.IssuesSkipped} ignorados/falharam.";
            TxtRegistryScanResult.Foreground = new SolidColorBrush(result.IssuesSkipped == 0 ? Color.FromRgb(76, 175, 80) : Color.FromRgb(255, 165, 0));
            _registryIssues = null;
            RegistryIssuesBorder.Visibility = Visibility.Collapsed;
            BtnCopyRegistryIssues.IsEnabled = false;
            }
            catch (Exception ex)
            {
                AddLog($"❌ Erro na limpeza do registro: {ex.Message}");
                TxtRegistryScanResult.Text = "Erro na limpeza — veja o log.";
                TxtRegistryScanResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 106, 94));
                if (System.Windows.Application.Current.MainWindow is MainWindow mwe)
                    mwe.ShowError("LIMPEZA DE REGISTRO", ex.Message);
            }
            finally
            {
                BtnCleanRegistry.IsEnabled = true;
            }
        }

        private void BtnCopyRegistryIssues_Click(object sender, RoutedEventArgs e)
        {
            if (_registryIssues == null || _registryIssues.Count == 0)
            {
                AddLog("Nenhum item de registro para copiar.");
                return;
            }

            string report = KitLugia.Core.RegistryCleaner.FormatIssuesForResearch(_registryIssues);
            System.Windows.Clipboard.SetText(report);
            AddLog($"📋 {_registryIssues.Count} item(ns) de registro copiado(s) para a área de transferência.");
        }

        private RegistryIssueViewModel? GetIssueFromSender(object sender)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.DataContext is RegistryIssueViewModel vm)
                return vm;
            return null;
        }

        private async void MenuRemoveSingleIssue_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                var vm = GetIssueFromSender(sender);
                if (vm == null) return;

                var mw = Application.Current.MainWindow as MainWindow;
                if (mw == null) return;

                var issue = vm.Issue;
                bool canClean = KitLugia.Core.RegistryCleaner.CanCleanIssue(issue);

                if (!canClean)
                {
                    AddLog("Este item é somente diagnóstico. O auditor não permite remover chaves inteiras ou itens bloqueados.");
                    return;
                }

                if (canClean && !await mw.ShowConfirmationDialog($"Remover:\n{issue.Description}?"))
                    return;

                AddLog($"Removendo manualmente: {issue.Description}...");
                var buf = new LogBuffer(AddLog);
                var result = await Task.Run(() =>
                    KitLugia.Core.RegistryCleaner.CleanSelectedIssues(new[] { issue }, buf.OnNext));
                buf.Flush();

                foreach (var line in result.Log) AddLog(line);
                AddLog($"✅ {result.IssuesCleaned} removido(s).");

                // Re-scan
                BtnScanRegistry_Click(null!, null!);
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuRemoveSingleIssue_Click", ex.Message);
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        private void MenuCopyIssuePath_Click(object sender, RoutedEventArgs e)
        {
            var vm = GetIssueFromSender(sender);
            if (vm == null) return;

            string text = $"{vm.RegistryPath}\n{vm.ValueName}\n{vm.CurrentValue}";
            System.Windows.Clipboard.SetText(text);
            AddLog($"📋 Caminho copiado: {vm.RegistryPath}");
        }

        private void MenuSearchIssue_Click(object sender, RoutedEventArgs e)
        {
            var vm = GetIssueFromSender(sender);
            if (vm == null) return;

            string query = Uri.EscapeDataString($"{vm.Description} registry Windows");
            try
            {
                System.Diagnostics.Process.Start($"https://www.google.com/search?q={query}");
            }
            catch
            {
                AddLog("Não foi possível abrir o navegador.");
            }
        }

        // ─── Helpers ────────────────────────────────────────────────────────────

        private void ChkIssue_Click(object sender, RoutedEventArgs e)
        {
            UpdateCleanButton();
        }

        private void UpdateCleanButton()
        {
            bool hasSelected = _registryIssueViewModels.Any(i => i.IsSelected && i.CanClean);
            BtnCleanRegistry.IsEnabled = hasSelected;
            BtnSelectAuto.IsEnabled = _registryIssueViewModels.Any(i => i.CanClean && !i.IsSelected);
        }

        private void IssueRow_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.CheckBox) return;
            if (e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase) return;
            if (sender is System.Windows.FrameworkElement fe && fe.DataContext is RegistryIssueViewModel vm)
            {
                if (vm.CanClean)
                {
                    vm.IsSelected = !vm.IsSelected;
                    UpdateCleanButton();
                }
            }
        }

        private void BtnSelectAuto_Click(object sender, RoutedEventArgs e)
        {
            foreach (var vm in _registryIssueViewModels)
            {
                if (vm.CanClean) vm.IsSelected = true;
            }
            UpdateCleanButton();
            AddLog($"✅ Selecionados todos os {_registryIssueViewModels.Count(v => v.CanClean)} itens automáticos.");
        }

        private static bool HasCleanupWarnings(IEnumerable<string> lines) =>
            lines.Any(line => line.Contains("🔒", StringComparison.Ordinal) ||
                              line.Contains("⚠", StringComparison.Ordinal) ||
                              line.Contains("erro", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("falha", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("não removido", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("bloqueado", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("link/junction", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("fora dos diretórios permitidos", StringComparison.OrdinalIgnoreCase));

        private static string FormatBytes(long bytes) => bytes switch
        {
            >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:N1} GB",
            >= 1_048_576 => $"{bytes / 1_048_576.0:N1} MB",
            >= 1_024 => $"{bytes / 1_024.0:N1} KB",
            _ => $"{bytes} B"
        };

        private void InitEvidenceList()
        {
            var items = new ObservableCollection<EvidenceItemViewModel>
            {
                new("Recent Documents (MRU)", "Remove valores RecentDocs do Explorer e atalhos da pasta Recent do perfil atual"),
                new("RunMRU (Executar)", "Comandos digitados no Executar (Win+R)"),
                new("Typed URLs (IE/Edge)", "URLs digitadas no histórico de endereços do IE/Edge; não apaga histórico de outros navegadores"),
                new("UserAssist", "Rastro de programas executados via Explorer"),
                new("BagMRU (Pastas)", "Histórico de visualização de pastas; preserva a configuração do layout dos ícones da Área de Trabalho"),
                new("Jump Lists", "Listas de atalhos recentes na taskbar"),
                new("Windows Timeline", "Remove somente ActivitiesCache.db do perfil local; não varre outros bancos .db do ConnectedDevicesPlatform"),
                new("Clipboard History", "Remove arquivos locais do histórico da área de transferência; conteúdo sincronizado na nuvem pode permanecer"),
                new("Prefetch", "Arquivos .pf de pré-carregamento de apps"),
                new("Word MRU (Office)", "Remove a lista de documentos recentes do Word; não limpa MRU de Excel, PowerPoint ou outros apps Office"),
                new("Visual Studio MRU", "Projetos recentes do Visual Studio")
            };
            EvidenceList.ItemsSource = items;
        }

        private void BtnSelectAllEvidence_Click(object sender, RoutedEventArgs e)
        {
            if (EvidenceList.ItemsSource is ObservableCollection<EvidenceItemViewModel> items)
            {
                foreach (var item in items)
                    item.IsSelected = true;
                BtnCleanEvidence.IsEnabled = true;
            }
        }

        private async void BtnCleanEvidence_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                if (EvidenceList.ItemsSource is not ObservableCollection<EvidenceItemViewModel> items) return;

                var selected = items.Where(i => i.IsSelected).ToList();
                if (selected.Count == 0)
                {
                System.Windows.MessageBox.Show("Nenhuma categoria selecionada.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (System.Windows.MessageBox.Show($"Limpar {selected.Count} categoria(s) de privacidade selecionada(s)?\n\nIsso remove históricos e rastros de uso somente das categorias marcadas. A ação não pode ser desfeita.",
                "Limpeza de Evidências", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;

                BtnCleanEvidence.IsEnabled = false;
                BtnCleanEvidence.Content = "⏳";

                int totalItems = 0;
                int failedCategories = 0;

                await Task.Run(() =>
                {
                    // Limpa APENAS as categorias selecionadas (antes rodava CleanAll()
                    // sempre, apagando categorias nem marcadas — e junto, o layout do desktop).
                    var cleaners = new Dictionary<string, Func<int>>
                    {
                        { "Recent Documents (MRU)", EvidenceCleaner.CleanRecentDocs },
                        { "RunMRU (Executar)", EvidenceCleaner.CleanRunMRU },
                        { "Typed URLs (IE/Edge)", EvidenceCleaner.CleanTypedURLs },
                        { "UserAssist", EvidenceCleaner.CleanUserAssist },
                        { "BagMRU (Pastas)", EvidenceCleaner.CleanBagMRU },
                        { "Jump Lists", EvidenceCleaner.CleanJumpLists },
                        { "Windows Timeline", EvidenceCleaner.CleanWindowsTimeline },
                        { "Clipboard History", EvidenceCleaner.CleanClipboardHistory },
                        { "Prefetch", EvidenceCleaner.CleanPrefetch },
                        { "Word MRU (Office)", EvidenceCleaner.CleanOfficeMRU },
                        { "Visual Studio MRU", EvidenceCleaner.CleanVisualStudioMRU }
                    };

                    foreach (var sel in selected)
                    {
                        if (!cleaners.TryGetValue(sel.Name, out var clean)) continue;
                        try
                        {
                            int items = clean();
                            sel.Status = $"{items} itens limpos";
                            totalItems += items;
                        }
                        catch (Exception ex)
                        {
                            failedCategories++;
                            sel.Status = "Falha — consulte o log";
                            Logger.LogError("CleanEvidence", $"{sel.Name}: {ex.Message}");
                        }
                    }
                });

                string msg = $"{(failedCategories == 0 ? "✅ Limpeza concluída!" : "⚠ Limpeza concluída com falhas") }\n\nTotal: {totalItems} itens removidos\nCategorias com falha: {failedCategories}";
                System.Windows.MessageBox.Show(msg, "Limpeza de Evidncias", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnCleanEvidence_Click", ex.Message);
            }
            finally
            {
                BtnCleanEvidence.Content = "🧹 Limpar Selecionados";
                BtnCleanEvidence.IsEnabled = true;
                _isCleanupOperation = false;
            }
        }

        // ─── Portable Apps Scanner ────────────────────────────────────────────

        private List<PortableAppEntry>? _portableApps;

        private async void BtnScanPortable_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                TxtPortableScanResult.Text = "Escaneando...";
                TxtNoPortable.Visibility = Visibility.Collapsed;
                BtnDeletePortable.IsEnabled = false;

                var apps = await Task.Run(() => PortableAppScanner.Scan());
                _portableApps = apps;

                var viewModels = apps.Select(a => new PortableAppViewModel(a)).ToList();
                PortableAppList.ItemsSource = viewModels;
                TxtNoPortable.Visibility = viewModels.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

                if (viewModels.Count > 0)
                {
                    int high = viewModels.Count(v => v.Confidence >= 80);
                    int medium = viewModels.Count(v => v.Confidence >= 50 && v.Confidence < 80);
                    string summary = $"{viewModels.Count} port&#xE1;teis encontrados";
                    if (high > 0) summary += $" ({high} alta confian&#xE7;a";
                    if (medium > 0) summary += $", {medium} m&#xE9;dia";
                    if (high > 0 || medium > 0) summary += ")";
                    TxtPortableScanResult.Text = summary;
                    AddLog($"✅ Portable scan: {viewModels.Count} apps encontrados.");
                }
                else
                {
                    TxtPortableScanResult.Text = "Nenhum aplicativo port&#xE1;til encontrado.";
                    AddLog("Portable scan: nenhum encontrado.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnScanPortable_Click", ex.Message);
                AddLog($"❌ Erro no scan portable: {ex.Message}");
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        private async void BtnDeletePortable_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            if (PortableAppList.ItemsSource is not List<PortableAppViewModel> items) return;

            var selected = items.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                System.Windows.MessageBox.Show("Selecione pelo menos um aplicativo port&#xE1;til para remover.",
                    "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long totalSize = selected.Sum(s => s.TotalSizeBytes);
            string sizeStr = totalSize switch
            {
                >= 1_073_741_824 => $"{totalSize / 1_073_741_824.0:N1} GB",
                >= 1_048_576 => $"{totalSize / 1_048_576.0:N1} MB",
                _ => $"{totalSize / 1_024.0:N1} KB"
            };

            var mw = System.Windows.Application.Current.MainWindow as MainWindow;
            if (mw != null && !await mw.ShowConfirmationDialog(
                $"Remover {selected.Count} aplicativo(s) port&#xE1;teis?\n\n" +
                $"Espa&#xE7;o a ser liberado: {sizeStr}\n\n" +
                $"Isso enviará as pastas para a Lixeira (recuperável)."))
                return;

            _isCleanupOperation = true;
            BtnDeletePortable.IsEnabled = false;
            BtnDeletePortable.Content = "⏳";

            try
            {
                int successCount = 0;
                long freedBytes = 0;

                await Task.Run(() =>
                {
                    foreach (var vm in selected)
                    {
                        var result = PortableAppScanner.DeletePortableApp(vm.Entry);
                        if (result.success)
                        {
                            successCount++;
                            freedBytes += vm.TotalSizeBytes;
                            vm.Status = "Removido";
                        }
                        else
                        {
                            vm.Status = $"Erro: {result.message}";
                        }
                    }
                });

                string freedStr = freedBytes switch
                {
                    >= 1_073_741_824 => $"{freedBytes / 1_073_741_824.0:N1} GB",
                    >= 1_048_576 => $"{freedBytes / 1_048_576.0:N1} MB",
                    _ => $"{freedBytes / 1_024.0:N1} KB"
                };

                AddLog($"✅ Portable: {successCount}/{selected.Count} removidos ({freedStr} liberados).");
                System.Windows.MessageBox.Show(
                    $"{successCount} de {selected.Count} aplicativos removidos.\n" +
                    $"Espa&#xE7;o liberado: {freedStr}",
                    "Remo&#xE7;&#xE3;o Conclu&#xED;da", MessageBoxButton.OK, MessageBoxImage.Information);

                BtnScanPortable_Click(null!, null!);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnDeletePortable_Click", ex.Message);
                AddLog($"❌ Erro: {ex.Message}");
            }
            finally
            {
                BtnDeletePortable.Content = "🗑️ Remover Selecionados";
                BtnDeletePortable.IsEnabled = true;
                _isCleanupOperation = false;
            }
        }

        private void BtnOpenPortableFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
            {
                string folder = tag;
                if (Directory.Exists(folder))
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{folder}\"");
            }
        }

        // ─── Install Monitor ──────────────────────────────────────────────────

        private void BtnToggleMonitor_Click(object sender, RoutedEventArgs e)
        {
            if (InstallMonitor.IsRunning)
            {
                InstallMonitor.OnChange -= OnMonitorChange;
                InstallMonitor.Stop();
                MonitorStatusDot.Background = new SolidColorBrush(Color.FromRgb(85, 85, 85));
                BtnToggleMonitor.Content = "▶ Iniciar Monitor";
                BtnSnapshot.IsEnabled = false;
                BtnCompare.IsEnabled = false;
                BtnClearMonitor.IsEnabled = false;
                BtnExportMonitor.IsEnabled = InstallMonitor.ChangeCount > 0;
                TxtMonitorStatus.Text = $"Monitor parado. {InstallMonitor.ChangeCount} alteraçõe(s) registrada(s).";
                AddLog($"Monitor de instalações parado. {InstallMonitor.ChangeCount} alterações detectadas.");
                RefreshMonitorList();
            }
            else
            {
                _isCleanedUp = false;
                InstallMonitor.OnChange += OnMonitorChange;
                InstallMonitor.Start();
                MonitorStatusDot.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80));
                BtnToggleMonitor.Content = "⏹ Parar Monitor";
                BtnSnapshot.IsEnabled = true;
                BtnClearMonitor.IsEnabled = true;
                BtnExportMonitor.IsEnabled = true;
                TxtMonitorStatus.Text = "Monitorando alterações em arquivos...";
                AddLog("Monitor de instalações iniciado (FileSystemWatcher).");
                RefreshMonitorList();
            }
        }

        private void OnMonitorChange(InstallMonitorChange change)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (_isCleanedUp || dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
            // FileSystemWatcher chama este evento em thread de sistema. Invoke
            // sincrono podia bloquear o callback esperando a UI enquanto a UI
            // desmontava o watcher no Cleanup/Stop.
            try { dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isCleanedUp) return;
                RefreshMonitorList();
            })); }
            catch (InvalidOperationException) { }
        }

        private void RefreshMonitorList()
        {
            var changes = InstallMonitor.GetChanges();
            var viewModels = changes.Select(c => new MonitorChangeViewModel(c)).ToList();
            MonitorChangeList.ItemsSource = viewModels;
            TxtNoMonitorChanges.Visibility = viewModels.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            BtnExportMonitor.IsEnabled = viewModels.Count > 0;

            TxtMonitorStatus.Text = InstallMonitor.IsRunning
                ? $"Monitorando... {viewModels.Count} alteraçõe(s) registrada(s). Snapshot: {InstallMonitor.HasRegistrySnapshot}"
                : $"{viewModels.Count} alteraçõe(s) registrada(s).";
        }

        private void BtnSnapshot_Click(object sender, RoutedEventArgs e)
        {
            InstallMonitor.TakeRegistrySnapshot();
            BtnCompare.IsEnabled = true;
            AddLog("📸 Snapshot do registro tirado. Instale/remova programas e clique em 'Comparar'.");
            TxtMonitorStatus.Text = "Snapshot salvo. Clique em 'Comparar' após instalar/remover programas.";
        }

        private async void BtnCompare_Click(object sender, RoutedEventArgs e)
        {
            int count = await Task.Run(() => InstallMonitor.CompareRegistryWithSnapshot());
            RefreshMonitorList();
            if (count > 0)
            {
                AddLog($"🔄 Comparação concluída: {count} alterações no registro detectadas.");
                TxtMonitorStatus.Text = $"{count} alterações no registro encontradas.";
            }
            else
            {
                AddLog("✅ Nenhuma alteração no registro detectada desde o último snapshot.");
                TxtMonitorStatus.Text = "Nenhuma alteração no registro.";
            }
        }

        private void BtnClearMonitor_Click(object sender, RoutedEventArgs e)
        {
            InstallMonitor.ClearChanges();
            RefreshMonitorList();
            TxtNoMonitorChanges.Visibility = Visibility.Visible;
            BtnExportMonitor.IsEnabled = false;
            AddLog("Lista de alterações limpa.");
        }

        private async void BtnAdvancedStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_isCleanupOperation) return;
            _isCleanupOperation = true;
            try
            {
                AddLog("Escaneando locais avançados de inicialização...");

                var result = await Task.Run(() =>
                {
                    var wl = KitLugia.Core.StartupManager.GetWinlogonItems();
                    var ai = KitLugia.Core.StartupManager.GetAppInitDlls();
                    var bho = KitLugia.Core.StartupManager.GetBHOItems();
                    var be = KitLugia.Core.StartupManager.GetBootExecuteItems();
                    var kd = KitLugia.Core.StartupManager.GetKnownDllsItems();
                    var ssodl = KitLugia.Core.StartupManager.GetShellServiceObjectDelayLoad();
                    var seh = KitLugia.Core.StartupManager.GetShellExecuteHooks();
                    var cmh = KitLugia.Core.StartupManager.GetContextMenuHandlers();
                    return (winlogon: wl, appinit: ai, bho: bho, bootExec: be,
                            knownDlls: kd, ssodl: ssodl, shellExecHooks: seh, contextMenu: cmh);
                });

                int total = result.winlogon.Count + result.appinit.Count + result.bho.Count +
                            result.bootExec.Count + result.knownDlls.Count + result.ssodl.Count +
                            result.shellExecHooks.Count + result.contextMenu.Count;

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("=== Locais Avançados de Inicialização ===\n");

                sb.AppendLine($"── Winlogon ({result.winlogon.Count}) ──");
                foreach (var item in result.winlogon)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── AppInit_DLLs ({result.appinit.Count}) ──");
                foreach (var item in result.appinit)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── BHO ({result.bho.Count}) ──");
                foreach (var item in result.bho)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── BootExecute ({result.bootExec.Count}) ──");
                foreach (var item in result.bootExec)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── KnownDLLs ({result.knownDlls.Count}) ──");
                foreach (var item in result.knownDlls)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── ShellServiceObjectDelayLoad ({result.ssodl.Count}) ──");
                foreach (var item in result.ssodl)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── ShellExecuteHooks ({result.shellExecHooks.Count}) ──");
                foreach (var item in result.shellExecHooks)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                sb.AppendLine($"\n── ContextMenuHandlers ({result.contextMenu.Count}) ──");
                foreach (var item in result.contextMenu)
                    sb.AppendLine($"  {item.Name}: {item.FullCommand}");

                AddLog($"✅ Scan concluído: {total} itens.");
                System.Windows.Clipboard.SetText(sb.ToString());
                System.Windows.MessageBox.Show(
                    $"Winlogon: {result.winlogon.Count}\n" +
                    $"AppInit_DLLs: {result.appinit.Count}\n" +
                    $"BHO: {result.bho.Count}\n" +
                    $"BootExecute: {result.bootExec.Count}\n" +
                    $"KnownDLLs: {result.knownDlls.Count}\n" +
                    $"SSODL: {result.ssodl.Count}\n" +
                    $"ShellExecHooks: {result.shellExecHooks.Count}\n" +
                    $"ContextMenu: {result.contextMenu.Count}\n\n" +
                    $"Total: {total} itens\n\n" +
                    "Resultado copiado para a área de transferência.",
                    "Inicialização Avançada", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnAdvancedStartup_Click", ex.Message);
                AddLog($"❌ Erro: {ex.Message}");
            }
            finally
            {
                _isCleanupOperation = false;
            }
        }

        private void BtnExportMonitor_Click(object sender, RoutedEventArgs e)
        {
            var changes = InstallMonitor.GetChanges();
            if (changes.Count == 0) return;

            var lines = changes.Select(c =>
                $"[{c.Timestamp:yyyy-MM-dd HH:mm:ss}] {c.Type} | {c.Category} | {c.Path}");
            string text = $"=== Relatório do Monitor de Instalações ===\n" +
                          $"Gerado em: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                          $"Total de alterações: {changes.Count}\n\n" +
                          string.Join("\n", lines);

            System.Windows.Clipboard.SetText(text);
            AddLog($"📋 {changes.Count} alteraçõe(s) copiada(s) para a área de transferência.");
        }
    }

    public class MonitorChangeViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public InstallMonitorChange Change { get; }
        public string Path => Change.Path;
        public string Type => Change.Type;
        public string Category => Change.Category;
        public string Details => Change.Details;
        public string TimestampFormatted => Change.Timestamp.ToString("HH:mm:ss");

        public string TypeIcon => Change.Type switch
        {
            "Criado" or "Adicionado" => "➕",
            "Removido" => "➖",
            "Modificado" => "✏️",
            "Renomeado" => "🔄",
            _ => "❓"
        };

        public string TypeColor => Change.Type switch
        {
            "Criado" or "Adicionado" => "#4CAF50",
            "Removido" => "#FF6F61",
            "Modificado" => "#FFA500",
            "Renomeado" => "#2196F3",
            _ => "#888"
        };

        #pragma warning disable CS0067 // exigido por INotifyPropertyChanged; a classe é imutável (nunca dispara)
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        #pragma warning restore CS0067

        public MonitorChangeViewModel(InstallMonitorChange change)
        {
            Change = change;
        }
    }

    public class PortableAppViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public PortableAppEntry Entry { get; }
        public string Name => Entry.Name;
        public string FolderPath => Entry.FolderPath;
        public long TotalSizeBytes => Entry.TotalSizeBytes;
        public string TotalSizeFormatted => Entry.TotalSizeFormatted;
        public int Confidence => Entry.Confidence;
        public string ConfidenceLabel => Entry.ConfidenceLabel;
        public string ConfidenceColor => Entry.Confidence switch
        {
            >= 80 => "#4CAF50",
            >= 50 => "#FFA500",
            _ => "#FF6F61"
        };
        public string LastModifiedFormatted => Entry.LastModified.ToString("dd/MM/yyyy");

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public PortableAppViewModel(PortableAppEntry entry)
        {
            Entry = entry;
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); }
        }

        private string _status = "Pronto";
        public string Status
        {
            get => _status;
            set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); }
        }
    }

    /// <summary>
    /// ViewModel para exibir problemas de registro na lista.
    /// </summary>
    public class RegistryIssueViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly KitLugia.Core.RegistryCleaner.RegistryIssue _issue;

        public RegistryIssueViewModel(KitLugia.Core.RegistryCleaner.RegistryIssue issue)
        {
            _issue = issue;
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public string Description => _issue.Description;
        public KitLugia.Core.RegistryCleaner.RegistryIssue Issue => _issue;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected))); }
        }

        public bool CanClean => KitLugia.Core.RegistryCleaner.CanCleanIssue(_issue);
        public string Category => _issue.Category;
        public string CategoryIcon => _issue.Category switch
        {
            "Inicialização" => "🚀",
            "Programas" => "📦",
            "Histórico" => "📋",
            "Extensões" => "🔗",
            _ => "🔧"
        };
        public string SafeLabel => KitLugia.Core.RegistryCleaner.GetIssueActionLabel(_issue);
        public string SafeColor => CanClean ? "#4CAF50" : "#FFA500";
        public string RiskWarning => KitLugia.Core.RegistryCleaner.GetIssueRiskWarning(_issue);
        public string RegistryPath => _issue.RegistryPath;
        public string ValueName => _issue.ValueName;
        public string CurrentValue => _issue.CurrentValue;
        public string TargetDescription => string.IsNullOrWhiteSpace(_issue.ValueName)
            ? $"Chave inteira: {_issue.RegistryPath}"
            : $"Valor '{_issue.ValueName}' em {_issue.RegistryPath}";
    }

    public class EvidenceItemViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        public string Name { get; }
        public string Description { get; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public EvidenceItemViewModel(string name, string description)
        {
            Name = name;
            Description = description;
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); }
        }

        private string _status = "Pronto";
        public string Status
        {
            get => _status;
            set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); }
        }
    }
}
