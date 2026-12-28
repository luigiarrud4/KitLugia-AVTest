using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using KitLugia.Core;
using KitLugia.GUI.Controls;
using KitLugia.GUI.Helpers;
using Microsoft.Win32; // Para OpenFileDialog

// Resolve conflito de nomes
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Application = System.Windows.Application;

#pragma warning disable CS4014 // Chamadas async não aguardadas são intencionais para operações em background

namespace KitLugia.GUI.Pages
{
    public partial class ServicesPage : Page
    {
        private List<ServiceInfo> _allServices = new();
        private List<StartupAppDetails> _allStartupApps = new();
        private readonly ObservableCollection<StartupAppDetails> _filteredStartupApps = new();
        private readonly object _startupAppsLock = new();
        private int _initialTabIndex = 0;
        private CancellationTokenSource? _cts;
        private bool _cleanedUp;
        private string _addMode = "Normal";
        private bool _isServiceOperation;
        private static readonly System.Windows.Media.Brush RedBrush =
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 107, 107));
        private static readonly SemaphoreSlim StartupIconConcurrency = new(2, 2);
        private static readonly ConcurrentDictionary<string, Lazy<Task<BitmapSource?>>> StartupIconLoads = new(StringComparer.OrdinalIgnoreCase);

        public ServicesPage(int tabIndex = 0)
        {
            InitializeComponent();
            GridStartup.ItemsSource = _filteredStartupApps;
            _initialTabIndex = tabIndex;
            Loaded += ServicesPage_Loaded;

            // Carrega drivers da aba "Drivers (Ligar/Desligar)" sob demanda (só quando selecionada)
            if (MainTabs != null)
                MainTabs.SelectionChanged += MainTabs_SelectionChanged;

            Unloaded += ServicesPage_Unloaded;
        }

        private async void MainTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // Ignora trocas de aba internas de outros TabControls (ex.: nenhum hoje, mas defensivo)
            if (e.OriginalSource != MainTabs) return;
            if (MainTabs.SelectedItem is TabItem tab &&
                tab.Header is string header && header.Contains("Drivers"))
            {
                // Carrega só na primeira vez que abrir a aba (lazy)
                if (_allKernelDrivers.Count == 0 && !_isServiceOperation)
                {
                    _isServiceOperation = true;
                    try { await LoadKernelDriversTab(); }
                    finally { _isServiceOperation = false; }
                }
            }
        }


        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;

            _cts?.Cancel();
            _cts = null;


            _allServices?.Clear();
            _allServices = null!;

            if (GridStartup != null)
            {
                GridStartup.ItemsSource = null;
                GridStartup.Items.Clear();
            }

            if (GridServices != null)
            {
                GridServices.ItemsSource = null;
                GridServices.Items.Clear();
            }

            if (GridTasks != null)
            {
                GridTasks.ItemsSource = null;
                GridTasks.Items.Clear();
            }

            if (GridBootItems != null)
            {
                GridBootItems.ItemsSource = null;
                GridBootItems.Items.Clear();
            }

            if (GridKernelDrivers != null)
            {
                GridKernelDrivers.ItemsSource = null;
                GridKernelDrivers.Items.Clear();
            }
            _allKernelDrivers?.Clear();

            if (MainTabs != null)
                MainTabs.SelectionChanged -= MainTabs_SelectionChanged;

            Loaded -= ServicesPage_Loaded;
            Unloaded -= ServicesPage_Unloaded;


            this.DataContext = null;


            // SEM trim aqui: trim centralizado, adiado e cancelavel no MainWindow.
            // Trim sincrono na troca de aba trava em SSD lento.

        }

        private void ServicesPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private async void ServicesPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_cleanedUp) return;
            if (_cts == null || _cts.IsCancellationRequested)
                _cts = new CancellationTokenSource();
            var loadCts = _cts;

            if (MainTabs != null) MainTabs.SelectedIndex = _initialTabIndex;


            var token = loadCts.Token;

            // Carrega os dados iniciais das abas principais
            try
            {
                await LoadStartupApps(token);
                if (token.IsCancellationRequested || _cleanedUp) return;
                await LoadServices(token);
                if (token.IsCancellationRequested || _cleanedUp) return;
                await LoadScheduledTasks(token);
            }
            finally
            {
                if (ReferenceEquals(_cts, loadCts)) _cts = null;
                loadCts.Dispose();
            }
        }

        // =========================================================
        // ABA 1: INICIALIZAÇÃO (STARTUP)
        // =========================================================
        #region Startup Logic

        // Nunca extrair ícones nem enumerar diretórios dentro do IValueConverter: o WPF chama
        // converters durante Measure/Render na thread da UI. Uma pasta de instalação grande
        // pode bloquear a janela por minutos. O trabalho fica limitado a duas extrações em paralelo.
        private void StartupIcon_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Image image) _ = LoadStartupIconAsync(image);
        }

        private void StartupIcon_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Image image) _ = LoadStartupIconAsync(image);
        }

        private async Task LoadStartupIconAsync(Image image)
        {
            if (image.DataContext is not StartupAppDetails app)
            {
                image.Source = null;
                return;
            }

            string?[] paths = { app.IconFilePath, app.FilePath, app.ExePath };
            string cacheKey = string.Join("|", paths.Select(p => p ?? ""));
            if (paths.All(string.IsNullOrWhiteSpace)) return;

            image.Source = null;
            var lazyLoad = StartupIconLoads.GetOrAdd(cacheKey, _ => new Lazy<Task<BitmapSource?>>(() => Task.Run(() =>
            {
                StartupIconConcurrency.Wait();
                try
                {
                    var icon = ProgramIconHelper.GetIconFromFiles(paths);
                    if (icon != null) return icon;

                    foreach (string? candidate in paths)
                    {
                        if (string.IsNullOrWhiteSpace(candidate)) continue;
                        try
                        {
                            string expanded = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"', '\'', ' '));
                            int exeIndex = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                            if (exeIndex > 0) expanded = expanded[..(exeIndex + 4)].Trim('"', '\'', ' ');
                            string? directory = System.IO.Path.GetDirectoryName(expanded);
                            if (!string.IsNullOrWhiteSpace(directory) && System.IO.Directory.Exists(directory))
                            {
                                icon = ProgramIconHelper.GetIconFromDirectory(directory);
                                if (icon != null) return icon;
                            }
                        }
                        catch { /* caminho inválido; tenta o próximo */ }
                    }

                    return ProgramIconHelper.GetGenericIcon();
                }
                finally { StartupIconConcurrency.Release(); }
            })));
            Task<BitmapSource?> load = lazyLoad.Value;

            try
            {
                BitmapSource? icon = await load;
                // O DataGrid recicla imagens; não aplicar o ícone de uma linha anterior à nova.
                if (image.IsLoaded && ReferenceEquals(image.DataContext, app))
                    image.Source = icon;
            }
            catch { /* ícone é cosmético; falha não pode afetar a lista */ }
            finally
            {
                if (load.IsCompleted) StartupIconLoads.TryRemove(cacheKey, out _);
            }
        }

        private async Task LoadStartupApps(CancellationToken cancellationToken)
        {
            if (_cleanedUp || cancellationToken.IsCancellationRequested) return;
            try
            {
                TxtStartupLoadingStatus.Text = "Carregando...";
                StartupLoadingOverlay.Visibility = Visibility.Visible;

                // FASE 1 (rápida): registro + pastas + tarefas KitLugia — sem Task Scheduler externo
                var fast = await Task.Run(() => StartupManager.GetStartupAppsFast(), cancellationToken);
                if (_cleanedUp || cancellationToken.IsCancellationRequested) return;
                lock (_startupAppsLock) { _allStartupApps = fast; }
                ApplyStartupFilter();

                // FASE 2 (background): enriquecer com tarefas externas + UWP + Active Setup
                TxtStartupLoadingStatus.Text = "Buscando mais apps...";
                var full = await Task.Run(() => StartupManager.GetStartupAppsWithDetails(true), cancellationToken);
                if (_cleanedUp || cancellationToken.IsCancellationRequested) return;
                lock (_startupAppsLock)
                {
                    _allStartupApps = full;
                }
                ApplyStartupFilter();
            }
            catch { Logger.LogWarning("ServicesPage", "Exception suppressed"); }
            finally
            {
                if (!_cleanedUp && IsLoaded) StartupLoadingOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private async Task LoadStartupApps() => await LoadStartupApps(_cts?.Token ?? CancellationToken.None);

        private void ApplyStartupFilter()
        {
            List<StartupAppDetails> snapshot;
            lock (_startupAppsLock)
            {
                snapshot = new List<StartupAppDetails>(_allStartupApps);
            }

            string filter = (TxtSearchStartup.Text ?? "").Trim();

            var filtered = snapshot
                .Where(a =>
                    string.IsNullOrEmpty(filter) ||
                    a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    (a.FullCommand ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    (a.Location ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.Status == StartupStatus.TurboBoot || a.Status == StartupStatus.TurboBootNormal)
                .ThenByDescending(a => a.Status == StartupStatus.Elevated)
                .ThenByDescending(a => a.Status == StartupStatus.Enabled)
                .ThenBy(a => a.Name)
                .ToList();

            // Atualiza somente as linhas que mudaram. Reatribuir ItemsSource em cada filtro/toggle
            // fazia o DataGrid descartar todos os containers, seleção e ícones já carregados.
            var desired = new HashSet<StartupAppDetails>(filtered);
            for (int i = _filteredStartupApps.Count - 1; i >= 0; i--)
                if (!desired.Contains(_filteredStartupApps[i]))
                    _filteredStartupApps.RemoveAt(i);

            for (int i = 0; i < filtered.Count; i++)
            {
                var item = filtered[i];
                if (i < _filteredStartupApps.Count && ReferenceEquals(_filteredStartupApps[i], item))
                    continue;

                int currentIndex = _filteredStartupApps.IndexOf(item);
                if (currentIndex >= 0)
                    _filteredStartupApps.Move(currentIndex, i);
                else
                    _filteredStartupApps.Insert(i, item);
            }

            while (_filteredStartupApps.Count > filtered.Count)
                _filteredStartupApps.RemoveAt(_filteredStartupApps.Count - 1);

            UpdateStartupCount(filtered.Count);
        }

        private void TxtSearchStartup_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyStartupFilter();
        }

        private void UpdateStartupCount(int count)
        {
            if (TxtStartupCount != null)
                TxtStartupCount.Text = $"{count} ite{(count == 1 ? "m" : "ns")}";
        }

        private async void BtnRefreshStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                await LoadStartupApps();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRefreshStartup_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private List<StartupAppDetails> GetSelectedStartupApps()
        {
            var selectedApps = GridStartup.SelectedItems
                .OfType<StartupAppDetails>()
                .Distinct()
                .ToList();
            if (selectedApps.Count == 0 && GridStartup.SelectedItem is StartupAppDetails singleSelected)
                selectedApps.Add(singleSelected);
            return selectedApps;
        }

        private async void BtnEnableStartup_Click(object sender, RoutedEventArgs e) => await SetSelectedStartupEnabled(true);
        private async void BtnDisableStartup_Click(object sender, RoutedEventArgs e) => await SetSelectedStartupEnabled(false);

        private async Task SetSelectedStartupEnabled(bool enable)
        {
            if (_isServiceOperation) return;
            var selectedApps = GetSelectedStartupApps();
            if (selectedApps.Count == 0)
            {
                if (Application.Current.MainWindow is MainWindow emptyMw)
                    emptyMw.ShowInfo("INICIALIZAÇÃO", "Selecione um ou mais itens. Segure Ctrl e clique nas linhas para selecionar vários.");
                return;
            }

            _isServiceOperation = true;
            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask(
                $"Alterando estado de {selectedApps.Count} itens de inicialização", "Services");
            int succeeded = 0;
            int alreadyInState = 0;
            var failures = new List<string>();

            try
            {
                // A ação é explícita: nunca inverte estados mistos nem pode executar a ação oposta.
                // Serializar evita concorrência em operações de Registro e Agendador de Tarefas.
                foreach (var app in selectedApps)
                {
                    if ((app.Status != StartupStatus.Disabled) == enable)
                    {
                        alreadyInState++;
                        continue;
                    }
                    try
                    {
                        Logger.Log($"[STARTUP] Bulk {(enable ? "enable" : "disable")} '{app.Name}' (status={app.Status}, location={app.Location})");
                        var result = await Task.Run(() => StartupManager.SetStartupItemState(app, enable));
                        Logger.Log($"[STARTUP] Bulk state result '{app.Name}': success={result.Success}, msg={result.Message}");

                        if (result.Success)
                        {
                            UpdateStartupItemAfterToggle(app, enable);
                            succeeded++;
                        }
                        else failures.Add($"{app.Name}: {result.Message}");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("BtnToggleStartup_Click " + app.Name, ex.Message);
                        failures.Add($"{app.Name}: {ex.Message}");
                    }
                }

                GridStartup.Items.Refresh();
                ApplyStartupFilter();

                string summary = $"Ação: {(enable ? "habilitar" : "desabilitar")}. Alterados: {succeeded}. Já estavam nesse estado: {alreadyInState}. Selecionados: {selectedApps.Count}.";
                if (failures.Count > 0)
                    summary += "\n\nFalhas:\n" + string.Join("\n", failures.Take(8))
                        + (failures.Count > 8 ? $"\n... e mais {failures.Count - 8}. Consulte os logs." : "");

                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, failures.Count == 0, summary);

                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (failures.Count == 0)
                        mw.ShowSuccess(enable ? "ITENS HABILITADOS" : "ITENS DESABILITADOS", summary);
                    else if (succeeded > 0)
                        mw.ShowInfo("RESULTADO PARCIAL", summary);
                    else
                        mw.ShowError("FALHA NA INICIALIZAÇÃO", summary);
                }
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                Logger.LogError("SetSelectedStartupEnabled", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("ERRO", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private static void UpdateStartupItemAfterToggle(StartupAppDetails app, bool willEnable)
        {
            app.Status = !willEnable
                ? StartupStatus.Disabled
                : app.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase)
                    ? (app.BootTrayRunAsAdmin ? StartupStatus.TurboBoot : StartupStatus.TurboBootNormal)
                    : (app.RunsElevated ? StartupStatus.Elevated : StartupStatus.Enabled);
            app.StateChangeDate = DateTime.Now;

            if (app.Location.Contains("AutorunsDisabled", StringComparison.OrdinalIgnoreCase))
            {
                string disabledFolder = app.Location;
                app.Location = System.IO.Directory.GetParent(disabledFolder)?.FullName ?? disabledFolder;
                app.Name = app.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase);
            }
            else if (!willEnable && (app.Location.StartsWith("HK", StringComparison.OrdinalIgnoreCase)
                || app.Location.Contains("\\Startup", StringComparison.OrdinalIgnoreCase)
                || app.Location.Contains("\\Start Menu", StringComparison.OrdinalIgnoreCase)
                || app.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase)))
            {
                if (!app.Name.EndsWith(" [Desabilitado]", StringComparison.OrdinalIgnoreCase))
                    app.Name += " [Desabilitado]";
                if (app.Location.Contains("\\Startup", StringComparison.OrdinalIgnoreCase))
                    app.Location = System.IO.Path.Combine(app.Location, "AutorunsDisabled");
            }
            else if (willEnable)
            {
                app.Name = app.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase);
            }
        }

        private async void BtnRemoveStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            var selectedApps = GridStartup.SelectedItems.OfType<StartupAppDetails>().Distinct().ToList();
            if (selectedApps.Count == 0 && GridStartup.SelectedItem is StartupAppDetails fallbackApp)
                selectedApps.Add(fallbackApp);
            if (selectedApps.Count == 0) return;

            _isServiceOperation = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    bool multiple = selectedApps.Count > 1;
                    string names = string.Join("\n", selectedApps.Select(a => "• " + a.Name).Take(12));
                    if (selectedApps.Count > 12) names += $"\n... e mais {selectedApps.Count - 12} item(ns).";
                    string warning = multiple
                        ? "\n\nA remoção será tentada individualmente. Para itens do KitLugia Boot Tray, serão removidas as configurações e tarefas auxiliares do Tray, sem restaurar a inicialização padrão do Windows."
                        : "";
                    if (!await mw.ShowConfirmationDialog(
                        $"Excluir permanentemente {(multiple ? selectedApps.Count + " itens" : "'" + selectedApps[0].Name + "'")}?\n\n{names}{warning}")) return;

                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask(
                        $"Removendo {selectedApps.Count} item(ns) da inicialização", "Services");
                    int removed = 0;
                    var failures = new List<string>();

                    foreach (var app in selectedApps)
                    {
                        try
                        {
                            Logger.Log($"[STARTUP] Remove '{app.Name}' (location={app.Location}, command={app.FullCommand})");
                            var result = await Task.Run(() => IsBootTrayItem(app)
                                ? StartupManager.RemoveFromKitLugia(app.Name)
                                : StartupManager.RemoveStartupItem(app));
                            Logger.Log($"[STARTUP] Remove result '{app.Name}': success={result.Success}, msg={result.Message}");
                            if (result.Success) removed++;
                            else failures.Add($"{app.Name}: {result.Message}");
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError("BtnRemoveStartup_Click " + app.Name, ex.Message);
                            failures.Add($"{app.Name}: {ex.Message}");
                        }
                    }

                    string summary = $"Removidos: {removed}/{selectedApps.Count}.";
                    if (failures.Count > 0)
                        summary += "\n\nNão removidos:\n" + string.Join("\n", failures.Take(8))
                            + (failures.Count > 8 ? $"\n... e mais {failures.Count - 8}. Consulte os logs." : "");
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, failures.Count == 0, summary);

                    if (removed > 0) await LoadStartupApps();
                    if (failures.Count == 0) mw.ShowSuccess("REMOVIDOS", summary);
                    else if (removed > 0) mw.ShowInfo("RESULTADO PARCIAL", summary);
                    else mw.ShowError("NÃO REMOVIDOS", summary);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRemoveStartup_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        // --- Abrir Local do Arquivo ---
        private void BtnOpenStartupLocation_Click(object sender, RoutedEventArgs e)
        {
            OpenStartupFileLocation(GridStartup.SelectedItem as StartupAppDetails);
        }

        private void MenuOpenLocation_Click(object sender, RoutedEventArgs e)
        {
            OpenStartupFileLocation(GridStartup.SelectedItem as StartupAppDetails);
        }

        // Botão direito seleciona a linha sob o cursor ANTES de abrir o menu de contexto,
        // evitando que as ações (incluindo "Abrir Local") operem no item errado.
        private void GridStartup_PreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                if (e.OriginalSource is not System.Windows.DependencyObject dep) return;
                var row = ItemsControl.ContainerFromElement(GridStartup, dep) as DataGridRow;
                if (row == null || row.Item is not StartupAppDetails) return;

                // Se clicar com o botão direito em uma linha que já faz parte
                // da seleção múltipla, preserva todas as linhas selecionadas.
                // Se clicar fora da seleção, passa a selecionar somente aquela linha.
                if (!row.IsSelected)
                {
                    GridStartup.SelectedItems.Clear();
                    row.IsSelected = true;
                }
                row.Focus();
            }
            catch (Exception ex)
            {
                Logger.LogError("GridStartup_PreviewMouseRightButtonDown", ex.Message);
            }
        }

        // Método único e totalmente guardado: NUNCA deixa o kit crashar ao abrir o local do arquivo.
        private void OpenStartupFileLocation(StartupAppDetails? app)
        {
            var mw = Application.Current.MainWindow as MainWindow;
            try
            {
                if (app == null)
                {
                    mw?.ShowError("ERRO", "Nenhum item selecionado na lista de inicialização.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(app.FullCommand) && string.IsNullOrWhiteSpace(app.ExePath))
                {
                    mw?.ShowError("ERRO", $"Não foi possível extrair um caminho de arquivo para \"{app.Name}\".");
                    return;
                }

                string path = app.ExePath;
                if (string.IsNullOrWhiteSpace(path))
                {
                    mw?.ShowError("ERRO", $"Não foi possível extrair um caminho de arquivo para \"{app.Name}\".");
                    return;
                }

                // 1) Expandir variáveis de ambiente (ex.: %ProgramFiles%...) e remover aspas residuais
                string full = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"', '\''));

                // 1.5) Itens UWP/MSIX ("StartupTask: FamilyName!TaskId") — resolvem pelo manifest do pacote
                if (full.StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase))
                {
                    OpenPackagedAppLocation(full, app.Name, mw);
                    return;
                }

                // 2) URI web não tem "local" físico — informar em vez de tentar abrir
                if (Uri.TryCreate(full, UriKind.Absolute, out Uri? uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeFtp))
                {
                    mw?.ShowInfo("LINK", $"Este item é um link, não um arquivo local:\n{full}");
                    return;
                }

                // 3) Caminho existe: arquivo -> Explorer selecionando o arquivo; pasta -> abre a pasta
                if (System.IO.File.Exists(full)) { LaunchExplorerSelect(full); return; }
                if (System.IO.Directory.Exists(full)) { LaunchExplorerFolder(full); return; }

                // 4) Nome simples (ex.: "cmd.exe") -> busca no PATH do sistema
                if (!full.Contains('\\') && !full.Contains('/'))
                {
                    string? inPath = FindInEnvironmentPath(full);
                    if (inPath != null)
                    {
                        if (System.IO.File.Exists(inPath)) { LaunchExplorerSelect(inPath); return; }
                        if (System.IO.Directory.Exists(inPath)) { LaunchExplorerFolder(inPath); return; }
                    }
                }

                // 5) Arquivo não existe no disco -> sobe até a pasta pai existente mais próxima
                string? probe = System.IO.Path.GetDirectoryName(full);
                while (!string.IsNullOrEmpty(probe) && !System.IO.Directory.Exists(probe))
                    probe = System.IO.Path.GetDirectoryName(probe);

                if (!string.IsNullOrEmpty(probe) && System.IO.Directory.Exists(probe))
                {
                    LaunchExplorerFolder(probe);
                    mw?.ShowInfo("PASTA PAI", $"O arquivo \"{full}\" não foi encontrado no disco.\nAbrindo a pasta existente mais próxima:\n{probe}");
                    return;
                }

                // 6) Não foi possível resolver nada
                mw?.ShowError("ERRO", $"Não foi possível localizar o arquivo ou a pasta:\n{full}");
            }
            catch (Exception ex)
            {
                Logger.LogError("OpenStartupFileLocation", ex.Message);
                mw?.ShowError("ERRO", $"Erro ao abrir o local do arquivo:\n{ex.Message}");
            }
        }

        // Resolve e abre o local de um item "StartupTask: FamilyName!TaskId" (app UWP/MSIX).
        // Nunca deixa o kit crashar: todo caminho de falha vira toast informativo.
        private static void OpenPackagedAppLocation(string fullCommand, string displayName, MainWindow? mw)
        {
            try
            {
                const string prefix = "StartupTask:";
                string after = fullCommand.Substring(prefix.Length).Trim().Trim('"', '\'');
                int bang = after.IndexOf('!');
                if (bang <= 0)
                {
                    mw?.ShowError("ERRO", $"Identificador de tarefa inválido:\n{fullCommand}");
                    return;
                }

                string familyName = after.Substring(0, bang).Trim();
                string taskId = after.Substring(bang + 1).Trim();
                if (string.IsNullOrWhiteSpace(familyName) || string.IsNullOrWhiteSpace(taskId))
                {
                    mw?.ShowError("ERRO", $"Identificador de tarefa inválido:\n{fullCommand}");
                    return;
                }

                string? install = StartupManager.GetPackagedAppInstallLocation(familyName);
                if (string.IsNullOrWhiteSpace(install))
                {
                    mw?.ShowInfo("NÃO INSTALADO", $"O pacote \"{familyName}\" não está instalado para este usuário.");
                    return;
                }

                // 1) Tenta o executável real do pacote (via AppxManifest.xml)
                string? exe = StartupManager.ResolvePackagedAppExecutable(familyName, taskId);
                if (!string.IsNullOrWhiteSpace(exe) && System.IO.File.Exists(exe))
                {
                    LaunchExplorerSelect(exe);
                    if (IsUnderWindowsApps(exe))
                        mw?.ShowInfo("PACOTE", $"Este app empacotado fica em pasta protegida do sistema.\nSe o Explorer negar acesso, use a guia \"Segurança\" para assumir a propriedade da pasta:\n{exe}");
                    return;
                }

                // 2) Fallback: abre a pasta de instalação do pacote
                if (System.IO.Directory.Exists(install))
                {
                    LaunchExplorerFolder(install);
                    string msg = IsUnderWindowsApps(install)
                        ? $"Executável não resolvido no manifest de \"{displayName}\".\nPasta protegida do sistema — se o Explorer negar acesso, assuma a propriedade (guia Segurança):\n{install}"
                        : $"Executável não resolvido no manifest de \"{displayName}\".\nAbrindo a pasta de instalação:\n{install}";
                    mw?.ShowInfo("PACOTE", msg);
                    return;
                }

                mw?.ShowError("ERRO", $"Não foi possível localizar o aplicativo:\n{fullCommand}");
            }
            catch (Exception ex)
            {
                Logger.LogError("OpenPackagedAppLocation", ex.Message);
                mw?.ShowError("ERRO", $"Erro ao resolver o aplicativo empacotado:\n{ex.Message}");
            }
        }

        private static bool IsUnderWindowsApps(string path)
        {
            try
            {
                // Sem path absoluto: o Windows pode estar em outro volume (D:, etc.).
                string appsRoot = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
                return path.StartsWith(appsRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void LaunchExplorerSelect(string filePath)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.LogError("LaunchExplorerSelect", ex.Message);
            }
        }

        private static void LaunchExplorerFolder(string folder)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.LogError("LaunchExplorerFolder", ex.Message);
            }
        }

        private static string? FindInEnvironmentPath(string fileName)
        {
            try
            {
                string? pathVar = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrWhiteSpace(pathVar)) return null;

                foreach (string dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    try
                    {
                        string candidate = System.IO.Path.Combine(dir.Trim('"'), fileName);
                        if (System.IO.File.Exists(candidate)) return candidate;
                    }
                    catch { /* diretório inválido do PATH — ignora e segue */ }
                }
            }
            catch { }
            return null;
        }

        // --- Adicionar Novo ---
        private void BtnAddStartup_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.ContextMenu != null)
            {
                btn.ContextMenu.PlacementTarget = btn;
                btn.ContextMenu.IsOpen = true;
            }
        }

        private string? PickFile()
        {
            // Adicione "Microsoft.Win32." antes de OpenFileDialog
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Executáveis (*.exe)|*.exe|Todos (*.*)|*.*"
            };

            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        private void MenuAddNormal_Click(object sender, RoutedEventArgs e)
        {
            _addMode = "Normal";
            ShowAddStartupOverlay("Padrão (Sem Admin)");
        }

        private void MenuAddAdmin_Click(object sender, RoutedEventArgs e)
        {
            _addMode = "Admin";
            ShowAddStartupOverlay("Administrador (Elevado)");
        }

        private void MenuAddDelayed_Click(object sender, RoutedEventArgs e)
        {
            _addMode = "Delayed";
            ShowAddStartupOverlay("Atraso (2 min)");
        }

        private void MenuAddAdminDelayed_Click(object sender, RoutedEventArgs e)
        {
            _addMode = "AdminDelayed";
            ShowAddStartupOverlay("Administrador + Atraso (2 min)");
        }

        private void ShowAddStartupOverlay(string modeLabel)
        {
            TxtAddMode.Text = $"Modo: {modeLabel}";
            TxtAddExePath.Text = "";
            TxtAddArgs.Text = "";
            TxtAddPreview.Text = "";
            BtnAddSave.IsEnabled = false;
            AddSuggestionsPanel.Visibility = Visibility.Collapsed;
            EditArgsOverlay.Visibility = Visibility.Collapsed;
            AddStartupOverlay.Visibility = Visibility.Visible;
        }

        private void BtnAddPickFile_Click(object sender, RoutedEventArgs e)
        {
            string? path = PickFile();
            if (path == null) return;
            TxtAddExePath.Text = path;
            UpdateAddPreview();
            BtnAddSave.IsEnabled = true;
            PopulateAddSuggestions(path);
        }

        private void PopulateAddSuggestions(string exePath)
        {
            var suggestions = KnownStartupArgs.SuggestArgs(exePath);
            if (suggestions != null && suggestions.Length > 0)
            {
                AddSuggestionsPanel.ItemsSource = suggestions;
                AddSuggestionsPanel.Visibility = Visibility.Visible;
            }
            else
            {
                AddSuggestionsPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnAddSuggestion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Content is string arg)
            {
                string current = TxtAddArgs.Text.Trim();
                if (string.IsNullOrEmpty(current))
                    TxtAddArgs.Text = arg;
                else if (!current.Contains(arg))
                    TxtAddArgs.Text = current + " " + arg;
            }
        }

        private void TxtAddArgs_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdateAddPreview();
        }

        private void UpdateAddPreview()
        {
            string exePath = TxtAddExePath.Text;
            if (string.IsNullOrEmpty(exePath))
            {
                TxtAddPreview.Text = "";
                return;
            }
            string args = TxtAddArgs.Text.Trim();
            TxtAddPreview.Text = string.IsNullOrEmpty(args) ? exePath : $"\"{exePath}\" {args}";
        }

        private async void BtnAddSave_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                string exePath = TxtAddExePath.Text;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("ERRO", "Selecione um executável primeiro.");
                    return;
                }

                string appName = System.IO.Path.GetFileNameWithoutExtension(exePath);
                string args = TxtAddArgs.Text.Trim();
                string finalCommand = string.IsNullOrEmpty(args) ? exePath : $"\"{exePath}\" {args}";

                // Duplicate detection
                bool exists;
                lock (_startupAppsLock) { exists = _allStartupApps?.Any(a => a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase)) ?? false; }
                if (exists)
                {
                    if (Application.Current.MainWindow is MainWindow mw)
                    {
                        bool overwrite = await mw.ShowConfirmationDialog($"'{appName}' já existe na lista. Sobrescrever?");
                        if (!overwrite) return;
                    }
                }

                if (Application.Current.MainWindow is MainWindow mainWindow)
                {
                    (bool Success, string Message) result = (false, "");
                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Adicionando {appName} à inicialização", "Services");

                    result = await Task.Run(() =>
                    {
                        switch (_addMode)
                        {
                            case "Normal":
                                string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                                string shortcutPath = System.IO.Path.Combine(startupDir, appName + ".lnk");
                                bool created = StartupManager.CreateShortcut(shortcutPath, exePath, args, appName, System.IO.Path.GetDirectoryName(exePath) ?? "");
                                return (created, created ? $"'{appName}' adicionado à inicialização padrão." : $"Erro ao criar atalho para '{appName}'.");
                            case "Admin":
                                return StartupManager.CreateElevatedStartupTask(appName, exePath, args);
                            case "Delayed":
                                return StartupManager.CreateDelayedStartupTask(appName, exePath, args);
                            case "AdminDelayed":
                                return StartupManager.CreateElevatedDelayedStartupTask(appName, exePath, args);
                            default:
                                return (false, "Modo inválido.");
                        }
                    });

                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);

                    if (result.Success)
                    {
                        mainWindow.ShowSuccess("ADICIONADO", result.Message);
                        AddStartupOverlay.Visibility = Visibility.Collapsed;
                        await Task.Delay(800);
                        await LoadStartupApps();
                    }
                    else
                    {
                        mainWindow.ShowError("ERRO", result.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnAddSave_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void BtnAddCancel_Click(object sender, RoutedEventArgs e)
        {
            AddStartupOverlay.Visibility = Visibility.Collapsed;
        }

        private void GridStartup_ContextMenuOpened(object sender, RoutedEventArgs e)
        {
            var selectedApps = GetSelectedStartupApps();

            bool multiple = selectedApps.Count > 1;
            bool anyBootTray = selectedApps.Any(IsBootTrayItem);
            var bulkVisibility = multiple ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            MenuEnableSelected.Visibility = bulkVisibility;
            MenuDisableSelected.Visibility = bulkVisibility;
            MenuEnableSelected.Header = $"✔ Habilitar selecionados ({selectedApps.Count})";
            MenuDisableSelected.Header = $"⛔ Desabilitar selecionados ({selectedApps.Count})";
            MenuBulkActionsSeparator.Visibility = multiple ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            MenuBulkMoveAdmin.Visibility = bulkVisibility;
            MenuBulkMoveNormal.Visibility = MenuBulkMoveAdmin.Visibility;
            MenuBulkMoveAdmin.Header = $"🚀 Mover para KitLugia Boot Tray (Admin) — {selectedApps.Count}";
            MenuBulkMoveNormal.Header = $"🚀 Mover para KitLugia Boot Tray (Normal - Sem Admin) — {selectedApps.Count}";
            MenuBulkRestoreNormal.Visibility = bulkVisibility;
            MenuBulkRestoreNormal.Header = $"⏪ Restaurar para Inicialização Padrão — {selectedApps.Count}";
            MenuBulkConversionSeparator.Visibility = bulkVisibility;
            MenuBulkConvertAdmin.Visibility = bulkVisibility;
            MenuBulkConvertAdminDelayed.Visibility = MenuBulkConvertAdmin.Visibility;
            MenuBulkConvertAdmin.Header = $"🛡️ Converter para Admin Elevado — {selectedApps.Count}";
            MenuBulkConvertAdminDelayed.Header = $"⏳ Converter para Admin Elevado (Atraso 2min) — {selectedApps.Count}";
            MenuBulkActionsRunSeparator.Visibility = bulkVisibility;
            MenuBulkRunNow.Visibility = bulkVisibility;
            MenuBulkRunNow.Header = $"▶ Executar Agora (Testar) — {selectedApps.Count}";
            MenuRemoveSelected.Visibility = bulkVisibility;
            MenuRemoveBootTraySelected.Visibility = multiple && anyBootTray
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            MenuSingleOptionsSeparator.Visibility = multiple ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

            var singleVisibility = multiple || selectedApps.Count == 0
                ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            MenuMoveToTurboBoot_Admin.Visibility = singleVisibility;
            MenuMoveToTurboBoot_Normal.Visibility = singleVisibility;
            MenuRemoveFromTurboBoot.Visibility = System.Windows.Visibility.Collapsed;
            MenuRestoreNormal.Visibility = System.Windows.Visibility.Collapsed;
            MenuConversionSeparator.Visibility = singleVisibility;
            MenuConvertToAdmin.Visibility = singleVisibility;
            MenuConvertToAdminDelayed.Visibility = singleVisibility;
            MenuActionsSeparator.Visibility = singleVisibility;
            MenuRunNow.Visibility = singleVisibility;
            MenuOpenLocation.Visibility = singleVisibility;
            MenuEditArgs.Visibility = singleVisibility;
            MenuRemoveSeparator.Visibility = singleVisibility;
            MenuRemoveSingle.Visibility = singleVisibility;

            if (!multiple && selectedApps.Count == 1)
            {
                var selectedApp = selectedApps[0];
                bool inKitLugia = IsBootTrayItem(selectedApp) || selectedApp.Location.Contains("KitLugia", StringComparison.OrdinalIgnoreCase);
                MenuRestoreNormal.Visibility = inKitLugia ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                MenuConversionSeparator.Visibility = inKitLugia ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

                if (IsBootTrayItem(selectedApp))
                {
                    MenuMoveToTurboBoot_Admin.Visibility = System.Windows.Visibility.Collapsed;
                    MenuMoveToTurboBoot_Normal.Visibility = System.Windows.Visibility.Collapsed;
                    MenuRemoveFromTurboBoot.Visibility = System.Windows.Visibility.Visible;
                    MenuConversionSeparator.Visibility = System.Windows.Visibility.Collapsed;
                    MenuConvertToAdmin.Visibility = System.Windows.Visibility.Collapsed;
                    MenuConvertToAdminDelayed.Visibility = System.Windows.Visibility.Collapsed;
                }
            }

            // "Abrir Local do Arquivo" só fica disponível quando há um caminho extraível
            if (MenuOpenLocation != null)
            {
                var app = selectedApps.Count == 1 ? selectedApps[0] : null;
                MenuOpenLocation.IsEnabled = app != null && !string.IsNullOrWhiteSpace(app.ExePath);
            }
        }

        private static bool IsBootTrayItem(StartupAppDetails app) => app.IsInBootTray
            || (app.Location?.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase) ?? false);

        private async Task RunBulkStartupAction(string title, string confirmation, Func<StartupAppDetails, bool> canProcess,
            Func<StartupAppDetails, Task<(bool Success, string Message)>> action)
        {
            if (_isServiceOperation) return;
            var selected = GetSelectedStartupApps();
            var eligible = selected.Where(canProcess).ToList();
            if (eligible.Count == 0)
            {
                (Application.Current.MainWindow as MainWindow)?.ShowInfo(title, "Nenhum item selecionado é compatível com esta operação.");
                return;
            }

            if (Application.Current.MainWindow is not MainWindow mw) return;
            int skipped = selected.Count - eligible.Count;
            string names = string.Join("\n", eligible.Take(10).Select(a => "• " + a.Name));
            if (eligible.Count > 10) names += $"\n... e mais {eligible.Count - 10} item(ns).";
            string skipText = skipped > 0 ? $"\n\n{skipped} item(ns) incompatível(is) serão ignorados." : "";
            if (!await mw.ShowConfirmationDialog($"{confirmation}\n\n{names}{skipText}")) return;

            _isServiceOperation = true;
            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"{title}: {eligible.Count} item(ns)", "Services");
            int successCount = 0;
            var failures = new List<string>();
            try
            {
                foreach (var app in eligible)
                {
                    try
                    {
                        var result = await action(app);
                        Logger.Log($"[STARTUP] Bulk '{title}' '{app.Name}': success={result.Success}; {result.Message}");
                        if (result.Success) successCount++;
                        else failures.Add($"{app.Name}: {result.Message}");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("RunBulkStartupAction " + title + " / " + app.Name, ex.Message);
                        failures.Add($"{app.Name}: {ex.Message}");
                    }
                }

                string summary = $"Concluídos: {successCount}/{eligible.Count}. Ignorados por incompatibilidade: {skipped}.";
                if (failures.Count > 0)
                    summary += "\n\nFalhas:\n" + string.Join("\n", failures.Take(8))
                        + (failures.Count > 8 ? $"\n... e mais {failures.Count - 8}. Consulte os logs." : "");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, failures.Count == 0, summary);
                if (successCount > 0) await LoadStartupApps();
                if (failures.Count == 0) mw.ShowSuccess(title, summary);
                else if (successCount > 0) mw.ShowInfo("RESULTADO PARCIAL", summary);
                else mw.ShowError(title, summary);
            }
            catch (Exception ex)
            {
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                Logger.LogError("RunBulkStartupAction " + title, ex.Message);
                mw.ShowError(title, ex.Message);
            }
            finally { _isServiceOperation = false; }
        }

        private async void MenuBulkMoveAdmin_Click(object sender, RoutedEventArgs e) => await BulkMoveToBootTray(true);
        private async void MenuBulkMoveNormal_Click(object sender, RoutedEventArgs e) => await BulkMoveToBootTray(false);

        private Task BulkMoveToBootTray(bool runAsAdmin) => RunBulkStartupAction(
            "Mover para KitLugia Boot Tray",
            $"Aplicar o modo {(runAsAdmin ? "Admin" : "Normal - Sem Admin")} do KitLugia Boot Tray a TODOS os itens selecionados?",
            a => true,
            a => Task.Run(() => StartupManager.DelegateToKitLugia(a, runAsAdmin)));

        private async void MenuBulkConvertAdmin_Click(object sender, RoutedEventArgs e) => await BulkConvertToAdmin(false);
        private async void MenuBulkConvertAdminDelayed_Click(object sender, RoutedEventArgs e) => await BulkConvertToAdmin(true);

        private Task BulkConvertToAdmin(bool delayed) => RunBulkStartupAction(
            delayed ? "Converter para Admin com atraso" : "Converter para Admin Elevado",
            delayed ? "Aplicar Admin Elevado com atraso de 2 minutos a TODOS os itens selecionados?" : "Aplicar Admin Elevado a TODOS os itens selecionados?",
            a => true,
            a => Task.Run(() => ConvertStartupItemToAdmin(a, delayed)));

        private static (bool Success, string Message) ConvertStartupItemToAdmin(StartupAppDetails app, bool delayed)
        {
            if (app.Status == StartupStatus.Elevated && !delayed)
                return (true, "Já estava configurado como Admin Elevado.");

            if (app.Status == StartupStatus.Disabled)
            {
                var enable = StartupManager.SetStartupItemState(app, true, true);
                if (!enable.Success) return (false, "Não foi possível reativar antes da conversão: " + enable.Message);
            }

            if (IsBootTrayItem(app))
            {
                var restore = StartupManager.RestoreToNormal(app);
                if (!restore.Success) return (false, "Não foi possível retirar do Boot Tray antes da conversão: " + restore.Message);
            }

            var current = StartupManager.GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                    .Equals(app.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.FullCommand, app.FullCommand, StringComparison.OrdinalIgnoreCase));
            current ??= StartupManager.GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                    .Equals(app.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase));
            if (current == null) return (false, "O item foi alterado, mas não foi localizado novamente.");

            StartupManager.ExtractCommandParts(current.FullCommand, out string? path, out string? args);
            if (string.IsNullOrWhiteSpace(path)) return (false, "Caminho inválido.");
            string targetTaskName = "KitLUGIA_Elevated_" + current.Name;
            string? previousTaskXml = StartupManager.GetKitLugiaStartupTaskXml(targetTaskName);
            bool targetTaskExisted = StartupManager.KitLugiaStartupTaskExists(targetTaskName);
            var result = delayed
                ? StartupManager.CreateElevatedDelayedStartupTask(current, path, args)
                : StartupManager.CreateElevatedStartupTask(current, path, args);
            if (!result.Success) return result;

            // Se a origem já era exatamente esta tarefa, CreateTaskInternal apenas atualizou
            // seu atraso/definição. Removê-la aqui apagaria a própria tarefa recém-configurada.
            if (string.Equals(current.StartupTaskPath, "\\" + targetTaskName, StringComparison.OrdinalIgnoreCase))
                return result;

            // O core não apaga mais entradas Run por nome. Remover somente a origem desta
            // linha após validar a tarefa nova; se falhar, desfazer a tarefa recém-criada.
            var remove = StartupManager.RemoveStartupItem(current);
            if (!remove.Success)
            {
                (bool Success, string Message) rollback;
                if (!string.IsNullOrWhiteSpace(previousTaskXml))
                    rollback = StartupManager.RestoreKitLugiaStartupTaskXml(targetTaskName, previousTaskXml);
                else if (!targetTaskExisted)
                    rollback = StartupManager.RemoveKitLugiaStartupTask(targetTaskName);
                else
                    rollback = (false, "A tarefa anterior existia, mas sua definição XML não pôde ser lida para rollback.");
                return (false, "Tarefa nova criada, mas a origem não foi removida: " + remove.Message
                    + (rollback.Success ? " A tarefa nova foi revertida." : " ATENÇÃO: não foi possível reverter a tarefa nova: " + rollback.Message));
            }
            return result;
        }

        private async void MenuBulkRestoreNormal_Click(object sender, RoutedEventArgs e)
        {
            await RunBulkStartupAction("Restaurar inicialização padrão",
                "Aplicar a inicialização padrão do Windows a TODOS os itens selecionados? Itens que já estiverem no modo padrão serão mantidos.",
                a => true,
                a => Task.Run(() => StartupManager.RestoreToNormal(a)));
        }

        private async void MenuBulkRunNow_Click(object sender, RoutedEventArgs e)
        {
            await RunBulkStartupAction("Executar itens selecionados",
                "Executar agora TODOS os itens selecionados, inclusive os que estão desabilitados?",
                a => true,
                a => Task.Run(() =>
                {
                    if (IsBootTrayItem(a) && !a.BootTrayRunAsAdmin && a.Status != StartupStatus.Disabled)
                    {
                        bool requested = StartupManager.RunNonAdminTask(a.Name);
                        return requested
                            ? (true, "Solicitado ao Agendador como usuário normal.")
                            : (false, "O Agendador não aceitou a solicitação. Consulte os logs.");
                    }
                    StartupManager.ExtractCommandParts(a.FullCommand, out string? path, out string? args);
                    if (string.IsNullOrWhiteSpace(path)) return (false, "Caminho inválido.");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = path, Arguments = args ?? "", UseShellExecute = true,
                        WorkingDirectory = System.IO.Path.GetDirectoryName(path) ?? ""
                    });
                    return (true, "Processo iniciado.");
                }));
        }

        private async Task MoveToBootTray(bool runAsAdmin)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridStartup.SelectedItem is StartupAppDetails selectedApp && Application.Current.MainWindow is MainWindow mw)
                {
                    string mode = runAsAdmin ? "Admin" : "Normal (Sem Admin)";
                    if (!await mw.ShowConfirmationDialog($"Mover '{selectedApp.Name}' para o KitLugia Boot Tray ({mode})?")) return;
                    var resultAdd = await Task.Run(() => StartupManager.DelegateToKitLugia(selectedApp.Name, runAsAdmin));
                    if (resultAdd.Success) { mw.ShowSuccess("BOOT TRAY", resultAdd.Message); await LoadStartupApps(); }
                    else mw.ShowError("ERRO", resultAdd.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MoveToBootTray", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void MenuMoveToTurboAdmin_Click(object sender, RoutedEventArgs e)
        {
            _ = MoveToBootTray(true);
        }

        private void MenuMoveToTurboNormal_Click(object sender, RoutedEventArgs e)
        {
            _ = MoveToBootTray(false);
        }

        private async void MenuRemoveFromTurboBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            var selectedApps = GetSelectedStartupApps();
            if (selectedApps.Count == 0) return;

            _isServiceOperation = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    bool multiple = selectedApps.Count > 1;
                    string names = string.Join("\n", selectedApps.Select(a => "• " + a.Name).Take(12));
                    if (selectedApps.Count > 12) names += $"\n... e mais {selectedApps.Count - 12} item(ns).";
                    if (!await mw.ShowConfirmationDialog(
                        $"Remover {(multiple ? selectedApps.Count + " itens" : "'" + selectedApps[0].Name + "'")} do KitLugia Boot Tray?\n\n{names}\n\nIsso exclui as configurações e os backups desses aplicativos. Não restaura a inicialização padrão do Windows. Para voltar ao modo padrão, use 'Restaurar para Inicialização Padrão'.")) return;

                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask(
                        $"Removendo {selectedApps.Count} item(ns) do Boot Tray", "Services");
                    int removed = 0;
                    int alreadyOutside = 0;
                    var failures = new List<string>();
                    foreach (var app in selectedApps)
                    {
                        try
                        {
                            bool wasInBootTray = IsBootTrayItem(app);
                            var result = wasInBootTray
                                ? await Task.Run(() => StartupManager.RemoveFromKitLugia(app.Name))
                                : (Success: true, Message: "Já estava fora do KitLugia Boot Tray; nenhuma alteração necessária.");
                            Logger.Log($"[STARTUP] Remove Boot Tray '{app.Name}': success={result.Success}, msg={result.Message}");
                            if (result.Success && wasInBootTray) removed++;
                            else if (result.Success) alreadyOutside++;
                            else failures.Add($"{app.Name}: {result.Message}");
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError("MenuRemoveFromTurboBoot_Click " + app.Name, ex.Message);
                            failures.Add($"{app.Name}: {ex.Message}");
                        }
                    }

                    string summary = $"Removidos do Boot Tray: {removed}. Já estavam fora dele: {alreadyOutside}. Total selecionado: {selectedApps.Count}.";
                    if (failures.Count > 0)
                        summary += "\n\nFalhas:\n" + string.Join("\n", failures.Take(8))
                            + (failures.Count > 8 ? $"\n... e mais {failures.Count - 8}. Consulte os logs." : "");
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, failures.Count == 0, summary);
                    if (removed > 0) await LoadStartupApps();
                    if (failures.Count == 0) mw.ShowSuccess("BOOT TRAY", summary);
                    else if (removed > 0) mw.ShowInfo("RESULTADO PARCIAL", summary);
                    else mw.ShowError("BOOT TRAY", summary);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuRemoveFromTurboBoot_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private async void MenuConvertToAdmin_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridStartup.SelectedItem is StartupAppDetails selectedApp && Application.Current.MainWindow is MainWindow mw)
                {
                    var result = await Task.Run(() => ConvertStartupItemToAdmin(selectedApp, delayed: false));

                    if (result.Success)
                    {
                        if (selectedApp.Status == StartupStatus.Elevated) mw.ShowInfo("JÁ ELEVADO", result.Message);
                        else mw.ShowSuccess("ELEVADO COM SUCESSO", result.Message);
                        await LoadStartupApps();
                    }
                    else mw.ShowError("ERRO", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuConvertToAdmin_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private async void MenuConvertToAdminDelayed_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridStartup.SelectedItem is StartupAppDetails selectedApp && Application.Current.MainWindow is MainWindow mw)
                {
                    var result = await Task.Run(() => ConvertStartupItemToAdmin(selectedApp, delayed: true));

                    if (result.Success) { mw.ShowSuccess("ELEVADO (ATRASO) COM SUCESSO", result.Message); await LoadStartupApps(); }
                    else mw.ShowError("ERRO", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuConvertToAdminDelayed_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private async void MenuRestoreNormal_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridStartup.SelectedItem is StartupAppDetails selectedApp && Application.Current.MainWindow is MainWindow mw)
                {
                    if (selectedApp.Status == StartupStatus.Enabled)
                    {
                        mw.ShowInfo("RESTAURAR", "Este aplicativo já está na inicialização padrão.");
                        return;
                    }

                    if (!await mw.ShowConfirmationDialog($"Restaurar '{selectedApp.Name}' para a inicialização padrão do Windows?")) return;

                    var result = await Task.Run(() => StartupManager.RestoreToNormal(selectedApp));
                    if (result.Success)
                    {
                        mw.ShowSuccess("SUCESSO", result.Message);
                        await LoadStartupApps();
                    }
                    else mw.ShowError("ERRO", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuRestoreNormal_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void MenuEditArgs_Click(object sender, RoutedEventArgs e)
        {
            if (GridStartup.SelectedItem is not StartupAppDetails app) return;
            ShowEditArgsOverlay(app);
        }

        private void ShowEditArgsOverlay(StartupAppDetails app)
        {
            TxtEditAppName.Text = app.Name;
            TxtEditExePath.Text = app.ExePath;
            TxtEditArgs.Text = app.Arguments;
            UpdateEditPreview();
            PopulateEditSuggestions(app.ExePath);
            EditArgsOverlay.Visibility = Visibility.Visible;
        }

        private void PopulateEditSuggestions(string exePath)
        {
            var suggestions = KnownStartupArgs.SuggestArgs(exePath);
            if (suggestions != null && suggestions.Length > 0)
            {
                EditSuggestionsPanel.ItemsSource = suggestions;
                EditSuggestionsPanel.Visibility = Visibility.Visible;
            }
            else
            {
                EditSuggestionsPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnSuggestion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Content is string arg)
            {
                string current = TxtEditArgs.Text.Trim();
                if (string.IsNullOrEmpty(current))
                    TxtEditArgs.Text = arg;
                else if (!current.Contains(arg))
                    TxtEditArgs.Text = current + " " + arg;
            }
        }

        private void TxtEditArgs_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdateEditPreview();
        }

        private void UpdateEditPreview()
        {
            string exePath = TxtEditExePath.Text;
            string args = TxtEditArgs.Text.Trim();
            if (string.IsNullOrEmpty(args))
                TxtEditPreview.Text = exePath;
            else
                TxtEditPreview.Text = $"\"{exePath}\" {args}";
        }

        private async void BtnEditArgsSave_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                string appName = TxtEditAppName.Text;
                string newCommand = TxtEditPreview.Text;

                if (string.IsNullOrWhiteSpace(newCommand))
                {
                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("ERRO", "O comando não pode estar vazio.");
                    return;
                }

                if (Application.Current.MainWindow is MainWindow mainWindow)
                {
                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Atualizando argumentos de {appName}", "Services");
                    var result = await Task.Run(() => StartupManager.UpdateStartupArgs(appName, newCommand));
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);

                    if (result.Success)
                    {
                        mainWindow.ShowSuccess("ARGUMENTOS", result.Message);
                        EditArgsOverlay.Visibility = Visibility.Collapsed;
                        await Task.Delay(800);
                        await LoadStartupApps();
                    }
                    else
                    {
                        mainWindow.ShowError("ERRO", result.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnEditArgsSave_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void BtnEditArgsCancel_Click(object sender, RoutedEventArgs e)
        {
            EditArgsOverlay.Visibility = Visibility.Collapsed;
        }

        private async void MenuRunNow_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridStartup.SelectedItem is not StartupAppDetails app) return;
                if (Application.Current.MainWindow is not MainWindow mw) return;

                // Non-admin boot tray: usar tarefa agendada dormente para evitar herdar admin
                if (app.IsInBootTray && !app.BootTrayRunAsAdmin)
                {
                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Executando {app.Name} (sem admin)", "Services");
                    bool success = false;
                    string message = "";
                    await Task.Run(() =>
                    {
                        try
                        {
                            success = StartupManager.RunNonAdminTask(app.Name);
                            message = success
                                ? $"Solicitação para iniciar {app.Name} como NORMAL enviada ao Agendador."
                                : $"Não foi possível solicitar a inicialização de {app.Name}. Consulte os logs.";
                        }
                        catch (Exception ex)
                        {
                            success = false;
                            message = $"Erro ao executar via tarefa: {ex.Message}";
                        }
                    });
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, success, message);
                    if (success) mw.ShowSuccess("EXECUTANDO (NORMAL)", message);
                    else mw.ShowError("ERRO", message);
                    return;
                }

                StartupManager.ExtractCommandParts(app.FullCommand, out string? path, out string? args);
                if (string.IsNullOrWhiteSpace(path))
                {
                    mw.ShowError("ERRO", "Caminho do executável inválido.");
                    return;
                }

                string taskId2 = Services.BackgroundTaskTracker.Instance.RegisterTask($"Executando {app.Name}", "Services");
                bool success2 = false;
                string message2 = "";

                await Task.Run(() =>
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = path,
                            Arguments = args ?? "",
                            UseShellExecute = true,
                            WorkingDirectory = System.IO.Path.GetDirectoryName(path) ?? ""
                        };
                        System.Diagnostics.Process.Start(psi);
                        success2 = true;
                        message2 = $"{app.Name} iniciado com sucesso.";
                    }
                    catch (Exception ex)
                    {
                        success2 = false;
                        message2 = $"Erro ao executar: {ex.Message}";
                    }
                });

                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId2, success2, message2);

                if (success2)
                    mw.ShowSuccess("EXECUTANDO", message2);
                else
                    mw.ShowError("ERRO", message2);
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuRunNow_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        #endregion

        // =========================================================
        // ABA 2: OTIMIZAÇÃO DE SERVIÇOS
        // =========================================================
        #region Services Logic

        private async Task LoadServices(CancellationToken cancellationToken)
        {
            if (_cleanedUp || cancellationToken.IsCancellationRequested) return;
            try
            {
                var services = await Task.Run(() => BackgroundProcessManager.GetAllServices(), cancellationToken);
                if (_cleanedUp || cancellationToken.IsCancellationRequested) return;
                _allServices = services;
                ApplyServiceFilter();
            }
            catch (OperationCanceledException)
            {
                // Navegação rápida cancela o load — normal, não é erro
            }
            catch (Exception ex)
            {
                Logger.LogWarning("ServicesPage", $"Exception suppressed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private async Task LoadServices() => await LoadServices(_cts?.Token ?? CancellationToken.None);

        private void ApplyServiceFilter()
        {
            string filter = TxtSearchService.Text.Trim().ToLower();
            bool showDangerous = ChkShowDangerous.IsChecked == true;
            bool onlyThirdParty = ChkShowThirdParty.IsChecked == true;

            var filtered = _allServices.Where(s =>
            {
                bool matchesText = string.IsNullOrEmpty(filter) || s.DisplayName.ToLower().Contains(filter) || s.Name.ToLower().Contains(filter);
                bool matchesSafety = showDangerous || s.Safety != ServiceSafetyLevel.Dangerous;
                bool matchesManufacturer = !onlyThirdParty || s.Manufacturer == "Terceiros";
                return matchesText && matchesSafety && matchesManufacturer;
            }).ToList();

            GridServices.ItemsSource = filtered;
            if (TxtServiceCount != null) TxtServiceCount.Text = $"{filtered.Count} Serviços";
            EmptyServices?.Update(filtered.Count);

            // Stats ao vivo (sempre sobre a lista COMPLETA, não filtrada)
            UpdateServiceStats();
        }

        private void UpdateServiceStats()
        {
            try
            {
                if (TxtSvcTotal != null) TxtSvcTotal.Text = _allServices.Count.ToString();
                if (TxtSvcRunning != null) TxtSvcRunning.Text = _allServices.Count(s => s.Status == "Executando").ToString();
                if (TxtSvcStopped != null) TxtSvcStopped.Text = _allServices.Count(s => s.Status == "Parado").ToString();
                if (TxtSvcDisabled != null) TxtSvcDisabled.Text = _allServices.Count(s => s.StartMode == "Desativado").ToString();
            }
            catch (Exception ex)
            {
                Logger.LogWarning("UpdateServiceStats", ex.Message);
            }
        }

        private void TxtSearchService_TextChanged(object sender, TextChangedEventArgs e) => ApplyServiceFilter();
        private void ChkShowDangerous_Click(object sender, RoutedEventArgs e) => ApplyServiceFilter();
        private void ChkShowThirdParty_Click(object sender, RoutedEventArgs e) => ApplyServiceFilter();
        private async void BtnRefreshServices_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                await LoadServices();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRefreshServices_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private async Task RunServicePreset(string presetName, string friendlyName)
        {
            if (Application.Current.MainWindow is MainWindow mw)
            {
                if (!await mw.ShowConfirmationDialog($"Aplicar perfil '{friendlyName}'?")) return;
                mw.ShowInfo("AGUARDE", "Aplicando configurações...");
                var result = await Task.Run(() => BackgroundProcessManager.ApplyServicePreset(presetName));
                if (result.Success) mw.ShowSuccess("SERVIÇOS", result.Message);
                else mw.ShowError("SERVIÇOS", result.Message);
                LoadServices();
            }
        }

        // (perfis antigos BtnSafeOpt/BtnGamerOpt/BtnGamerPlusOpt/BtnRestoreServices substituídos
        // pela ComboBox CboServicePreset + BtnApplyPreset — mesma RunServicePreset por baixo)

        // Menu de Contexto
        private async Task ChangeServiceState(string mode)
        {
            if (GridServices.SelectedItem is ServiceInfo svc && Application.Current.MainWindow is MainWindow mw)
            {
                if (svc.Safety == ServiceSafetyLevel.Dangerous && mode == "disabled")
                {
                    if (!await mw.ShowConfirmationDialog($"PERIGO: '{svc.DisplayName}' é crítico. Desativar?")) return;
                }

                mw.ShowInfo("AGUARDE", $"Configurando '{svc.DisplayName}'...");

                var result = mode == "default"
                    ? await Task.Run(() => BackgroundProcessManager.ResetServiceToDefault(svc.Name))
                    : await Task.Run(() => BackgroundProcessManager.ToggleServiceState(svc.Name, mode));

                if (result.Success) mw.ShowSuccess("SUCESSO", result.Message);
                else mw.ShowError("ERRO", result.Message);

                LoadServices();
            }
        }

        private void MenuSvcAuto_Click(object sender, RoutedEventArgs e) => ChangeServiceState("auto");
        private void MenuSvcManual_Click(object sender, RoutedEventArgs e) => ChangeServiceState("demand");
        private void MenuSvcDisabled_Click(object sender, RoutedEventArgs e) => ChangeServiceState("disabled");
        private void MenuSvcDefault_Click(object sender, RoutedEventArgs e) => ChangeServiceState("default");
        private void MenuSvcDelayedAuto_Click(object sender, RoutedEventArgs e) => ChangeServiceState("delayed-auto");

        // --- LIGAR / DESLIGAR SERVIÇO (Iniciar/Parar agora) ---
        private async Task StartStopSelectedService(bool start)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridServices.SelectedItem is ServiceInfo svc && Application.Current.MainWindow is MainWindow mw)
                {
                    // Serviço crítico sendo parado: confirmação dupla com aviso forte
                    if (!start && BackgroundProcessManager.IsCriticalService(svc.Name))
                    {
                        if (!await mw.ShowConfirmationDialog($"PERIGO: '{svc.DisplayName}' é crítico para o Windows.\nParar agora pode desestabilizar o sistema. Continuar?"))
                            return;
                    }

                    mw.ShowInfo("AGUARDE", $"{(start ? "Iniciando" : "Parando")} '{svc.DisplayName}'...");

                    var result = start
                        ? await Task.Run(() => BackgroundProcessManager.StartServiceNow(svc.Name))
                        : await Task.Run(() => BackgroundProcessManager.StopServiceNow(svc.Name));

                    if (result.Success) mw.ShowSuccess(start ? "LIGADO" : "DESLIGADO", result.Message);
                    else mw.ShowError("ERRO", result.Message);

                    await LoadServices();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(start ? "StartSelectedService" : "StopSelectedService", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void MenuSvcStart_Click(object sender, RoutedEventArgs e) => _ = StartStopSelectedService(start: true);
        private void MenuSvcStop_Click(object sender, RoutedEventArgs e) => _ = StartStopSelectedService(start: false);
        private async void BtnStartService_Click(object sender, RoutedEventArgs e) => await StartStopSelectedService(start: true);
        private async void BtnStopService_Click(object sender, RoutedEventArgs e) => await StartStopSelectedService(start: false);
        private async void BtnDelayedAuto_Click(object sender, RoutedEventArgs e) => await ChangeServiceState("delayed-auto");

        // --- PERFIL DE OTIMIZAÇÃO (ComboBox) + services.msc ---
        private void CboServicePreset_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (TxtPresetDescription == null) return; // ainda no InitializeComponent
            TxtPresetDescription.Text = (CboServicePreset.SelectedItem as ComboBoxItem)?.Tag switch
            {
                "Safe" => "Desativa apenas serviços inúteis: Fax, RetailDemo, Spooler e PrintWorkflow (ideal se não usa impressora).",
                "Gamer" => "Desativa telemetria, SysMain, WSearch (indexação), Xbox, Mapas e outros que consomem RAM e CPU.",
                "GamerPlus" => "Gamer + desativa updaters de terceiros (Adobe, Google, Discord, Punkbuster...). Máximo de RAM livre.",
                "Restore" => "Restaura o tipo de inicialização salvo antes do perfil. Itens desmarcados ficam como estão; perfis antigos sem backup usam fallback aproximado do Windows.",
                _ => "Selecione um perfil e clique em Aplicar."
            };
        }

        private async void BtnApplyPreset_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                string preset = (CboServicePreset.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Safe";

                // Janela grande estilo PrivacyPage: lista os serviços do perfil com
                // checkboxes e o 'i' de informação (tooltip) explicando cada um.
                var win = new Windows.ServicePresetWindow(initialPreset: preset) { Owner = Application.Current.MainWindow };
                if (win.ShowDialog() != true || win.ResultItems.Count == 0)
                    return;

                if (Application.Current.MainWindow is not MainWindow mw) return;

                bool restore = win.IsRestore;
                string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask(
                    restore ? "Restaurando serviços" : "Aplicando perfil de serviços", "Services");

                // Executa em background (cada serviço pode levar segundos — sc/registro/PS)
                var result = await Task.Run(() => BackgroundProcessManager.ApplyCustomServicePreset(win.ResultItems, restore));

                string failures = result.Failures.Count > 0
                    ? $"\n\nFalharam ({result.Failures.Count}):\n" + string.Join("\n", result.Failures.Take(5)) + (result.Failures.Count > 5 ? "\n... veja o log para o resto." : "")
                    : "";

                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Failures.Count == 0,
                    $"{result.Success}/{result.Total} serviços processados");

                if (result.Failures.Count == 0 && result.Success == result.Total)
                    mw.ShowSuccess(restore ? "RESTAURADO" : "PERFIL APLICADO",
                        $"{result.Success}/{result.Total} serviços processados. Itens desmarcados foram preservados.");
                else
                    mw.ShowError(restore ? "RESTAURAÇÃO PARCIAL" : "PERFIL PARCIAL",
                        $"{result.Success}/{result.Total} serviços processados; {result.Failures.Count} falhas.{failures}");

                await LoadServices();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnApplyPreset_Click", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw2) mw2.ShowError("ERRO", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void BtnOpenServicesMsc_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "services.msc",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnOpenServicesMsc", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw) mw.ShowError("ERRO", $"Não foi possível abrir o services.msc: {ex.Message}");
            }
        }
        #endregion

        // =========================================================
        // ABA 3: TAREFAS AGENDADAS
        // =========================================================
        #region Scheduled Tasks Logic

        private List<ScheduledTaskInfo> _allTasks = new();

        private async Task LoadScheduledTasks(CancellationToken cancellationToken)
        {
            try
            {
                var tasks = await Task.Run(() => BackgroundProcessManager.GetScheduledTasksStatus(), cancellationToken);
                _allTasks = tasks;
                ApplyTaskFilter();
            }
            catch (OperationCanceledException)
            {
                // Navegação rápida cancela o load — normal, não é erro
            }
            catch (Exception ex)
            {
                Logger.LogError("LoadScheduledTasks", ex.Message);
            }
        }

        private async Task LoadScheduledTasks() => await LoadScheduledTasks(_cts?.Token ?? CancellationToken.None);

        private void ApplyTaskFilter()
        {
            try
            {
                string filter = "";
                if (CboTaskFilter?.SelectedItem is ComboBoxItem item && item.Content is string s)
                    filter = s;

                var source = _allTasks ?? new();
                var filtered = source.Where(t =>
                {
                    if (filter == "Apenas Microsoft") return t.Category == "Microsoft";
                    return true;
                }).ToList();

                if (GridTasks != null)
                    GridTasks.ItemsSource = filtered;
                if (TxtTaskCount != null)
                    TxtTaskCount.Text = $"{filtered.Count} tarefa{(filtered.Count == 1 ? "" : "s")}";
            }
            catch (Exception ex)
            {
                Logger.LogError("ApplyTaskFilter", ex.Message);
            }
        }

        private void CboTaskFilter_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            ApplyTaskFilter();
        }

        private async void BtnToggleTask_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridTasks.SelectedItem is ScheduledTaskInfo task && Application.Current.MainWindow is MainWindow mw)
                {
                    bool newState = !task.IsEnabled;
                    var result = await Task.Run(() => BackgroundProcessManager.ToggleTaskState(task.Path, newState));
                    bool actualEnabled = await Task.Run(() =>
                    {
                        var current = BackgroundProcessManager.GetScheduledTasksStatus()
                            .FirstOrDefault(t => string.Equals(t.Path, task.Path, StringComparison.OrdinalIgnoreCase));
                        return current?.IsEnabled ?? !newState;
                    });
                    await LoadScheduledTasks();

                    if (!result.Success || actualEnabled != newState)
                        mw.ShowError("ERRO", "O Windows não confirmou a alteração da tarefa. O estado real foi relido e a lista foi atualizada.");
                    else
                        mw.ShowSuccess("TAREFA", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnToggleTask_Click", ex.Message);
                if (Application.Current.MainWindow is MainWindow errorWindow)
                    errorWindow.ShowError("ERRO", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private async Task RunTaskPreset(string presetName, string confirmMessage, string successLabel)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (!await mw.ShowConfirmationDialog(confirmMessage)) return;
                    var result = await Task.Run(() => BackgroundProcessManager.ApplyTaskPreset(presetName));
                    if (result.Success) mw.ShowSuccess(successLabel, result.Message);
                    else mw.ShowError(successLabel, result.Message);
                    LoadScheduledTasks();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("RunTaskPreset", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void BtnDisableMSTasks_Click(object sender, RoutedEventArgs e)
        {
            _ = RunTaskPreset("DisableMicrosoft",
                "Desativar todas as tarefas de telemetria e manutenção da Microsoft?",
                "MICROSOFT");
        }

        private async void BtnDisableAllTasks_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (!await mw.ShowConfirmationDialog("Isso desativará TODAS as tarefas monitoradas (Microsoft + Terceiros).\nDeseja continuar?")) return;

                    var result = await Task.Run(() => BackgroundProcessManager.DisableTelemetryTasks());
                    if (result.Success) mw.ShowSuccess("TODAS", result.Message);
                    else mw.ShowError("TODAS", result.Message);
                    await LoadScheduledTasks();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnDisableAllTasks_Click", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void BtnRestoreAllTasks_Click(object sender, RoutedEventArgs e)
        {
            _ = RunTaskPreset("RestoreAll",
                "Restaurar TODAS as tarefas monitoradas ao estado ativo?",
                "RESTAURADO");
        }
        #endregion

        // =========================================================
        // ABA 5: DRIVERS (LIGAR/DESLIGAR)
        // =========================================================
        #region Kernel Drivers Logic (ServicesPage)

        private List<KernelDriverInfo> _allKernelDrivers = new();

        private async Task LoadKernelDriversTab()
        {
            if (_cleanedUp) return;
            try
            {
                var token = _cts?.Token ?? CancellationToken.None;
                var drivers = await Task.Run(() => KernelDriverManager.GetKernelDrivers(includeDisabled: true), token);
                if (_cleanedUp || token.IsCancellationRequested) return;
                _allKernelDrivers = drivers;
                ApplyDriverFilter();
            }
            catch (OperationCanceledException) { /* navegação rápida */ }
            catch (Exception ex)
            {
                Logger.LogError("LoadKernelDriversTab", ex.Message);
            }
        }

        private void ApplyDriverFilter()
        {
            try
            {
                if (GridKernelDrivers == null) return;
                string filter = TxtDriverFilter?.Text?.ToLower().Trim() ?? "";
                bool thirdOnly = ChkDriverThirdOnly?.IsChecked == true;
                bool enabledOnly = ChkDriverEnabled?.IsChecked == true;

                var filtered = _allKernelDrivers.Where(d =>
                    (string.IsNullOrEmpty(filter) ||
                     d.Name.ToLower().Contains(filter) ||
                     (d.DisplayName ?? "").ToLower().Contains(filter) ||
                     (d.ParentSoftware ?? "").ToLower().Contains(filter)) &&
                    (!thirdOnly || d.IsThirdParty) &&
                    (!enabledOnly || d.StartValue != 4))
                    .ToList();

                GridKernelDrivers.ItemsSource = filtered;
                if (TxtDriverCount != null)
                    TxtDriverCount.Text = $"{filtered.Count} driver{(filtered.Count == 1 ? "" : "s")}";
            }
            catch (Exception ex)
            {
                Logger.LogError("ApplyDriverFilter", ex.Message);
            }
        }

        private void TxtDriverFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyDriverFilter();
        private void ChkDriverThirdOnly_Click(object sender, RoutedEventArgs e) => ApplyDriverFilter();
        private void ChkDriverEnabled_Click(object sender, RoutedEventArgs e) => ApplyDriverFilter();

        private async void BtnReloadDrivers_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try { await LoadKernelDriversTab(); }
            finally { _isServiceOperation = false; }
        }

        private async Task ToggleSelectedDriver(bool enable)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (GridKernelDrivers.SelectedItem is KernelDriverInfo drv && Application.Current.MainWindow is MainWindow mw)
                {
                    if (!enable && drv.StartValue <= 1)
                    {
                        mw.ShowError("PROTEGIDO", $"'{drv.Name}' carrega no BOOT do Windows (Start={drv.StartName}).\nDesativar impede o sistema de iniciar — operação bloqueada.");
                        return;
                    }

                    string action = enable ? "LIGAR" : "DESLIGAR";
                    if (!await mw.ShowConfirmationDialog($"{action} o driver '{drv.Name}'?\n\n{drv.DisplayName}\n{drv.ResolvedPath}\n\nO efeito vale após reiniciar o PC."))
                        return;

                    var result = await Task.Run(() => KernelDriverManager.ToggleKernelDriverStart(drv.Name, enable, previousStart: drv.StartValue));

                    if (result.Success)
                    {
                        mw.ShowSuccess(enable ? "LIGADO" : "DESLIGADO", result.Message);
                        await LoadKernelDriversTab();
                    }
                    else mw.ShowError("ERRO", result.Message);
                }
                else if (Application.Current.MainWindow is MainWindow mw2)
                {
                    mw2.ShowError("ERRO", "Selecione um driver na lista primeiro.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(enable ? "BtnDriverEnable" : "BtnDriverDisable", ex.Message);
            }
            finally
            {
                _isServiceOperation = false;
            }
        }

        private void MenuDriverEnable_Click(object sender, RoutedEventArgs e) => _ = ToggleSelectedDriver(enable: true);
        private void MenuDriverDisable_Click(object sender, RoutedEventArgs e) => _ = ToggleSelectedDriver(enable: false);
        private async void BtnDriverEnable_Click(object sender, RoutedEventArgs e) => await ToggleSelectedDriver(enable: true);
        private async void BtnDriverDisable_Click(object sender, RoutedEventArgs e) => await ToggleSelectedDriver(enable: false);

        private void MenuDriverCopyName_Click(object sender, RoutedEventArgs e)
        {
            if (GridKernelDrivers.SelectedItem is KernelDriverInfo d)
                System.Windows.Clipboard.SetText(d.Name);
        }

        private void MenuDriverOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (GridKernelDrivers.SelectedItem is not KernelDriverInfo d) return;
                string path = !string.IsNullOrWhiteSpace(d.ResolvedPath) ? d.ResolvedPath : d.ImagePath;
                if (string.IsNullOrWhiteSpace(path)) return;

                string? folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path)); // pasta pai do arquivo
                string target = System.IO.File.Exists(path) ? path : (folder ?? path);

                if (System.IO.File.Exists(target))
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{target}\"");
                else if (System.IO.Directory.Exists(target))
                    System.Diagnostics.Process.Start("explorer.exe", $"\"{target}\"");
            }
            catch (Exception ex) { Logger.LogError("MenuDriverOpenFolder", ex.Message); }
        }
        #endregion

        // =========================================================
        // ABA 4: ANÁLISE DE BOOT (NOVO)
        // =========================================================
        #region Boot Analysis Logic

        private async void BtnAnalyzeBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_isServiceOperation) return;
            _isServiceOperation = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    TxtBootTime.Text = "Analisando...";
                    TxtBootDate.Text = "";
                    mw.ShowInfo("AGUARDE", "Lendo logs de eventos do sistema...");

                    var result = await Task.Run(() => BootOptimizerManager.AnalyzeBootPerformance());

                    if (result.HasWarning)
                        mw.ShowInfo("AVISO", result.ServiceStatusMessage);

                    if (result.TotalTimeEvent != null)
                    {
                        double seconds = result.TotalTimeEvent.TimeTaken / 1000.0;
                        TxtBootTime.Text = $"{seconds:F2} segundos";
                        TxtBootDate.Text = $"Data: {result.TotalTimeEvent.TimeOfEvent}";
                    }
                    else
                    {
                        TxtBootTime.Text = "Sem dados recentes";
                    }

                    var combinedList = new List<PerformanceEvent>(30);
                    combinedList.AddRange(result.SlowStartupItems);
                    combinedList.AddRange(result.HighImpactApps);

                    GridBootItems.ItemsSource = combinedList;

                    if (combinedList.Count == 0)
                        mw.ShowSuccess("ÓTIMO", "Nenhum atraso significativo (>1s) encontrado no último boot.");
                    else
                        mw.ShowInfo("ANÁLISE", $"Encontrados {combinedList.Count} itens que impactaram o boot.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnAnalyzeBoot_Click", ex.Message);
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("ERRO", ex.Message);
                TxtBootTime.Text = "Erro";
            }
            finally
            {
                _isServiceOperation = false;
            }
        }
        #endregion
    }
}
