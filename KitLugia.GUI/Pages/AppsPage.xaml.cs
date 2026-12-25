using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Data;
using System.Windows.Threading;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Microsoft.Win32;
using MessageBox = System.Windows.MessageBox;
using KitLugia.Core;
using KitLugia.Core.UninstallTools;
using KitLugia.GUI.Controls;
using KitLugia.GUI.Helpers;
using KitLugia.GUI.Services;

// --- CORREÇÃO DOS CONFLITOS DE AMBIGUIDADE ---
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using Clipboard = System.Windows.Clipboard;
using ListViewItem = System.Windows.Controls.ListViewItem;
using MenuItem = System.Windows.Controls.MenuItem;
using ContextMenu = System.Windows.Controls.ContextMenu;

#pragma warning disable CS4014 // Chamadas async não aguardadas são intencionais para operações em background

namespace KitLugia.GUI.Pages
{
    public partial class AppsPage : Page
    {
        // Bloatware
        private ObservableCollection<BloatwareApp>? BloatwareCollection;
        private ObservableCollection<BloatwareApp>? FilteredBloatwareCollection;
        private CancellationTokenSource? _bloatwareCts;

        // Programs
        private ObservableCollection<ProgramViewModel>? ProgramsCollection;
        private ObservableCollection<ProgramViewModel>? FilteredProgramsCollection;
        private CancellationTokenSource? _programsCts;
        private bool _programsLoaded = false;
        // Contador incremental de icones carregados: substitui o Count(p => p.Icon != null)
        // que rodava LINQ O(n) na UI thread POR ICONE (travada visivel com ~440+ apps).
        private int _iconsLoaded;
        private bool _junkLoaded = false;

        // Portable
        private ObservableCollection<PortableDetectedViewModel>? PortableCollection;
        private ObservableCollection<PortableDetectedViewModel>? FilteredPortableCollection;
        private CancellationTokenSource? _portableCts;
        private bool _portableLoadInProgress;
        private bool _portableScanCompleted;
        private string _portableSort = "Default";

        private bool _isAppOperation;
        private int _lifecycleGeneration;

        // Junk (leftovers persistence)
        private List<LeftoverJunkItem>? _junkItems;

        public Visibility MaxCleanupTabVisible
        {
            get { return (Visibility)GetValue(MaxCleanupTabVisibleProperty); }
            set { SetValue(MaxCleanupTabVisibleProperty, value); }
        }
        public static readonly DependencyProperty MaxCleanupTabVisibleProperty =
            DependencyProperty.Register(nameof(MaxCleanupTabVisible), typeof(Visibility), typeof(AppsPage), new PropertyMetadata(Visibility.Visible));

        // Inline review panel
        private List<AppCleanupItem> _reviewFileItems = new();
        private List<AppCleanupItem> _reviewRegItems = new();
        private ProgramViewModel? _reviewProgramContext;
        private BloatwareApp? _reviewBloatwareContext;
        private int _reviewFilesDeleted;
        private int _reviewRegDeleted;
        private int _reviewAutoRemovidos;
        private List<string> _reviewAutoMotivos = new();
        private DeepUninstaller.UninstallResult? _reviewResult;
        private TaskCompletionSource<bool>? _confirmTcs;

        // Scans em segundo plano: programas com scan pendente (impede dupla remoção)
        private readonly HashSet<string> _scanningPrograms = new(StringComparer.OrdinalIgnoreCase);
        // Fila de reviews: scans que terminaram enquanto outro review estava aberto
        private readonly Queue<(ProgramViewModel Program, DeepUninstaller.UninstallResult Result)> _pendingReviews = new();

        public AppsPage()
        {
            InitializeComponent();
            // Carrega apenas Bloatware inicialmente (rápido)
            LoadBloatware();
            // Programs carrega apenas quando aba é selecionada (lazy)
            MainTabs.SelectionChanged += MainTabs_SelectionChanged;
            this.Loaded += AppsPage_Loaded;
            this.Unloaded += AppsPage_Unloaded;
        }

        private void AppsPage_Loaded(object sender, RoutedEventArgs e)
        {
            // Cleanup() remove os handlers ao descarregar a página. O WPF pode
            // reutilizar a mesma instância ao navegar de volta; reassocie aqui.
            MainTabs.SelectionChanged -= MainTabs_SelectionChanged;
            MainTabs.SelectionChanged += MainTabs_SelectionChanged;
            this.Unloaded -= AppsPage_Unloaded;
            this.Unloaded += AppsPage_Unloaded;

            if (MainTabs.SelectedItem is TabItem selectedTab &&
                selectedTab.Header?.ToString()?.Contains("Portáteis", StringComparison.OrdinalIgnoreCase) == true &&
                !_portableLoadInProgress && !_portableScanCompleted)
            {
                LoadPortableApps();
            }
        }

        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged e um evento roteado (Bubble). Combos e listas
            // dentro da aba tambem chegam aqui; so a troca do proprio TabControl
            // deve disparar carregamentos lazy ou reabrir o seletor de escopo.
            if (!ReferenceEquals(e.OriginalSource, MainTabs))
                return;

            try
            {
                if (MainTabs.SelectedItem is TabItem selectedTab)
                {
                    // Se aba de Programs foi selecionada e ainda não carregou
                    if (selectedTab.Header?.ToString()?.Contains("Programas") == true && !_programsLoaded)
                    {
                        _programsLoaded = true;
                        LoadPrograms();
                    }
                    // Aba de Portáteis carrega lazy também
                    if (selectedTab.Header?.ToString()?.Contains("Portáteis", StringComparison.OrdinalIgnoreCase) == true &&
                        !_portableLoadInProgress && !_portableScanCompleted)
                    {
                        Logger.Log("[Portatil] Aba selecionada sem resultado valido; abrindo seletor de escopo.");
                        LoadPortableApps();
                    }
                    // Aba de Resíduos carrega lazy também
                    if (selectedTab.Header?.ToString()?.Contains("Resíduos") == true && !_junkLoaded)
                    {
                        _junkLoaded = true;
                        LoadJunkItems();
                    }
                    // Aba de Logs carrega lazy também
                    if (selectedTab.Header?.ToString()?.Contains("Logs") == true && !_cleanupLogsLoaded)
                    {
                        LoadCleanupLogs();
                    }
                }
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"Erro ao trocar aba: {ex.Message}");
                // Tentar recuperar gracefully
                try
                {
                    if (MainTabs?.Items.Count > 0)
                    {
                        MainTabs.SelectedIndex = 0; // Voltar para primeira aba
                    }
                }
                catch
                {
                    KitLugia.Core.Logger.Log("Erro crítico ao recuperar de falha de aba");
                }
            }
        }

        public void Cleanup()
        {
            try
            {
                _lifecycleGeneration++;
                // Desbloquear continuations que aguardam overlays; caso contrário,
                // navegar com um diálogo aberto mantinha a página viva indefinidamente.
                _confirmTcs?.TrySetResult(false);
                _confirmTcs = null;
                _portableScopeTcs?.TrySetResult(null);
                _portableScopeTcs = null;
                _scanningPrograms.Clear();
                _pendingReviews.Clear();
                _reviewFileItems.Clear();
                _reviewRegItems.Clear();
                _reviewAutoMotivos.Clear();
                _reviewResult = null;
                _portableScopeItems.Clear();
                // Parar a animação da barrinha do ponto de restauração
                StopRestoreProgressAnimation();

                // Cancelar tokens ANTES de limpar collections
                _bloatwareCts?.Cancel();
                _programsCts?.Cancel();
                _portableCts?.Cancel();
                
                // Tokens already cancelled — background tasks will observe them asynchronously
                // Note: Do NOT add Thread.Sleep here (it would freeze UI during tab navigation)
                
                // Limpar UI de forma segura na UI thread
                Dispatcher.Invoke(() =>
                {
                    try
                    {
                        // Cleanup Bloatware UI
                        BloatwareList.ItemsSource = null;
                        BloatwareList.Items.Clear();
                        
                        // Cleanup Programs UI
                        ProgramsList.ItemsSource = null;
                        ProgramsList.Items.Clear();
                        if (ConfirmOverlay != null) ConfirmOverlay.Visibility = Visibility.Collapsed;
                        if (PortableScopeOverlay != null) PortableScopeOverlay.Visibility = Visibility.Collapsed;
                        PortableScopeDrivePanels?.Children.Clear();
                    }
                    catch (Exception ex)
                    {
                        KitLugia.Core.Logger.Log($"Erro ao limpar UI: {ex.Message}");
                    }
                });
                
                // Cleanup Bloatware Data
                BloatwareCollection?.Clear();
                FilteredBloatwareCollection?.Clear();
                BloatwareCollection = null;
                FilteredBloatwareCollection = null;

                // Cleanup Programs Data
                ProgramsCollection?.Clear();
                FilteredProgramsCollection?.Clear();
                ProgramsCollection = null;
                FilteredProgramsCollection = null;

                // Cleanup Portable Data
                PortableCollection?.Clear();
                FilteredPortableCollection?.Clear();
                PortableCollection = null;
                FilteredPortableCollection = null;
                _portableScanCompleted = false;

                // Dispor resources
                _bloatwareCts?.Dispose();
                _programsCts?.Dispose();
                _bloatwareCts = null;
                _programsCts = null;
                _portableCts = null;

                // Remover event handlers
                this.Unloaded -= AppsPage_Unloaded;
                MainTabs.SelectionChanged -= MainTabs_SelectionChanged;

                // Limpar DataContext
                this.DataContext = null;

                // Forçar GC e liberar memória
                
                KitLugia.Core.Logger.Log("AppsPage cleanup concluído com sucesso");
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"Erro crítico no Cleanup: {ex.Message}");
            }
        }

        private void AppsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        #region BLOATWARE (UWP)

        private async Task LoadBloatware()
        {
            if (BloatwareLoadingPanel != null) BloatwareLoadingPanel.Visibility = Visibility.Visible;
            if (BloatwareList != null) BloatwareList.ItemsSource = null;

            // Spinner só gira enquanto o painel está visível (Loaded-trigger girava para sempre)
            SetSpinnerRunning(BloatwareLoadingPanel?.Spinner, BloatwareLoadingPanel?.Visibility == Visibility.Visible);

            if (BloatwareIconProgressText != null) BloatwareIconProgressText.Text = "Ícones carregados: 0/0";

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Carregando Apps Bloatware", "Apps");
            bool success = true;
            string message = "Apps bloatware carregados com sucesso";

            var oldIcons = new Dictionary<string, object?>(200, StringComparer.OrdinalIgnoreCase);
            if (BloatwareCollection != null)
            {
                foreach (var app in BloatwareCollection)
                {
                    if (app.Icon != null)
                    {
                        oldIcons[app.PackageName.Split('_')[0]] = app.Icon;
                    }
                }
            }

            BloatwareCollection = new ObservableCollection<BloatwareApp>();

            _bloatwareCts = new CancellationTokenSource();
            var token = _bloatwareCts.Token;

            try
            {
                var apps = await Task.Run(() => SystemTweaks.GetBloatwareAppsStatus(), token);

                // A lista ainda nao esta vinculada ao controle. Monte o snapshot
                // de uma vez em vez de disparar CollectionChanged para cada pacote.
                foreach (var app in apps)
                {
                    string packageName = app.PackageName.Split('_')[0];
                    if (oldIcons.TryGetValue(packageName, out var oldIcon))
                        app.Icon = oldIcon;
                }
                BloatwareCollection = new ObservableCollection<BloatwareApp>(apps);

                FilteredBloatwareCollection = new ObservableCollection<BloatwareApp>(BloatwareCollection ?? Enumerable.Empty<BloatwareApp>());
                if (BloatwareList != null) BloatwareList.ItemsSource = FilteredBloatwareCollection;

                if (apps.Any())
                    _ = Task.Run(() => LoadBloatwareIconsAsync(token));
            }
            catch (OperationCanceledException)
            {
                success = false;
                message = "Carregamento cancelado";
            }
            finally
            {
                if (BloatwareLoadingPanel != null) BloatwareLoadingPanel.Visibility = Visibility.Collapsed;
                SetSpinnerRunning(BloatwareLoadingPanel?.Spinner, false); // para a rotação do spinner
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, success, message);
            }
        }

        /// <summary>
        /// Liga/desliga a animação de um spinner em runtime. Storyboards com
        /// RepeatBehavior=Forever disparados no Loaded continuam consumindo CPU
        /// mesmo invisíveis; aqui a animação só existe enquanto necessário.
        /// </summary>
        private static void SetSpinnerRunning(System.Windows.Controls.ContentControl? spinner, bool running)
        {
            if (spinner?.RenderTransform is RotateTransform rt)
            {
                if (running)
                {
                    var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1400)) { RepeatBehavior = RepeatBehavior.Forever };
                    rt.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
                }
                else
                {
                    rt.BeginAnimation(RotateTransform.AngleProperty, null);
                    rt.Angle = 0;
                }
            }
        }

        private async Task LoadBloatwareIconsAsync(CancellationToken token)
        {
            if (BloatwareCollection == null) return;

            int totalIcons = BloatwareCollection.Count;

            var items = BloatwareCollection
                .Select((app, idx) => (App: app, Index: idx, Pkg: app.PackageName.Split('_')[0]))
                .Where(x => x.App.Icon == null)
                .ToList();

            int loadedIcons = totalIcons - items.Count;

            if (items.Count == 0) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (BloatwareIconProgressText != null)
                    BloatwareIconProgressText.Text = $"Ícones carregados: {loadedIcons}/{totalIcons}";
            });

            var results = new (int Index, object? Icon)[items.Count];
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = 5,
                CancellationToken = token
            };

            Parallel.For(0, items.Count, parallelOptions, i =>
            {
                if (token.IsCancellationRequested) return;
                try
                {
                    var icon = AppIconHelper.GetAppIcon(items[i].Pkg, 64, items[i].App.Aumid) ?? AppIconHelper.GetGenericStoreIcon();
                    results[i] = (items[i].Index, icon);
                }
                catch
                {
                    results[i] = (items[i].Index, null);
                }
            });

            if (token.IsCancellationRequested) return;

            await Dispatcher.InvokeAsync(() =>
            {
                foreach (var (idx, icon) in results)
                {
                    if (icon != null && idx < BloatwareCollection.Count)
                        BloatwareCollection[idx].Icon = icon;
                }

                if (BloatwareList != null)
                    BloatwareList.Items.Refresh();

                if (BloatwareIconProgressText != null)
                    BloatwareIconProgressText.Text = $"Ícones carregados: {BloatwareCollection.Count(a => a.Icon != null)}/{totalIcons}";
            });
        }

        private Task<bool> ShowConfirmAsync(string message, string title)
        {
            _confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ConfirmTitle.Text = title;
            ConfirmMessage.Text = message;
            ConfirmOverlay.Visibility = Visibility.Visible;
            BtnConfirmYes.Focus();
            return _confirmTcs.Task;
        }

        private void BtnConfirmYes_Click(object sender, RoutedEventArgs e)
        {
            ConfirmOverlay.Visibility = Visibility.Collapsed;
            _confirmTcs?.TrySetResult(true);
        }

        private void BtnConfirmNo_Click(object sender, RoutedEventArgs e)
        {
            ConfirmOverlay.Visibility = Visibility.Collapsed;
            _confirmTcs?.TrySetResult(false);
        }

        private async void BtnBloatwareAction_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            Button? actionButton = sender as Button;
            try
            {
                if (actionButton?.Tag is BloatwareApp app)
                {
                    if (!app.IsInstalled) return;

                    // Feedback visual IMEDIATO: botão mostra "⏳" antes de qualquer bloqueio
                    actionButton.Content = "⏳";
                    actionButton.IsEnabled = false;

                    // Confirmação simples
                    if (!await ShowConfirmAsync(
                        $"Remover {app.DisplayName}?\n\n" +
                        "O app será desinstalado e os resíduos ficarão disponíveis na aba \"Resíduos\" para limpeza posterior.",
                        "Remover App"))
                    {
                        return;
                    }

                    if (BloatwareLoadingPanel != null) BloatwareLoadingPanel.Visibility = Visibility.Visible;
                    IProgress<string> bloatProgress = new Progress<string>(msg =>
                    {
                        if (BloatwareLoadingPanel != null)
                            BloatwareLoadingPanel.Progress = msg;
                    });

                    bloatProgress.Report($"Removendo {app.DisplayName}...");
                    // DeepRemoveBloatwareAppAsync also performs WMI and filesystem work.
                    // Keep the entire method off the Dispatcher to prevent a frozen page.
                    var result = await Task.Run(() => SystemTweaks.DeepRemoveBloatwareAppAsync(app.PackageName, app.DisplayName, bloatProgress));

                    if (result.Success)
                    {
                        bloatProgress.Report($"Verificando resíduos de {app.DisplayName}...");
                        var (leftFiles, leftReg) = await Task.Run(() => DeepUninstaller.ScanUwpLeftovers(app.PackageName, app.DisplayName));

                        // O scanner UWP roda somente após a remoção confirmada; como não
                        // existe pre-scan completo do AppX, estes candidatos são heurísticos.
                        if (leftFiles.Count > 0 || leftReg.Count > 0)
                        {
                            LeftoverJunkManager.Add(new LeftoverJunkEntry
                            {
                                AppName = app.DisplayName,
                                InstallLocation = "",
                                Date = DateTime.Now,
                                HeuristicFiles = leftFiles,
                                HeuristicRegistry = leftReg
                            });
                        }
                    }

                    if (result.Success)
                        MessageBox.Show($"✅ {app.DisplayName} removido com sucesso!", "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
                    else
                        MessageBox.Show($"⚠️ Falha ao remover {app.DisplayName}.\n\n{result.Message}",
                            "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);

                    await Task.Delay(500);
                    await LoadBloatware();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnBloatwareAction_Click", ex.Message);
                MessageBox.Show($"Não foi possível concluir a remoção do aplicativo.\n\n{ex.Message}",
                    "Falha na desinstalação", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (BloatwareLoadingPanel != null) BloatwareLoadingPanel.Visibility = Visibility.Collapsed;
                if (actionButton != null)
                {
                    actionButton.Content = "REMOVER";
                    actionButton.IsEnabled = true;
                }
                _isAppOperation = false;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  PONTO DE RESTAURAÇÃO — tela com barra de progresso + notificação
        // ══════════════════════════════════════════════════════════════════
        private const string RestorePointTaskId = "RESTORE_POINT";
        private bool _restorePointBusy;
        private DispatcherTimer? _restoreProgressTimer;
        private double _restoreProgress;

        private async void BtnCreateRestorePoint_Click(object sender, RoutedEventArgs e)
        {
            if (_restorePointBusy) return;
            _restorePointBusy = true;

            // 1) TELA: overlay com a barrinha enchendo
            ShowRestorePointScreen("Preparando o ponto de restauração...");
            StartRestoreProgressAnimation();

            // 2) NOTIFICAÇÃO: toast CINZA (neutro) de progresso — não verde/vermelho
            ShowRestorePointToast("Criando ponto de restauração...");

            try
            {
                // SRSetRestorePointW inicializa o VSS na primeira chamada: pode levar
                // segundos. Rodar na thread da UI travava a janela inteira.
                bool created = await Task.Run(() => DeepUninstaller.TryCreateRestorePoint("KitLugia: Manual Restore Point"));

                // 3) fecha a barra em 100% antes de mostrar o resultado
                await FillRestoreProgressTo(100);

                if (created)
                {
                    SetRestorePointResult(true,
                        "Ponto de restauração criado com sucesso!",
                        "O Windows registrou o ponto de restauração. Ele pode ser usado para desfazer alterações do sistema.");
                    CompleteRestorePointToast(true, "Ponto de restauração criado com sucesso.");
                }
                else
                {
                    SetRestorePointResult(false,
                        "Não foi possível criar o ponto de restauração.",
                        "Verifique se o serviço 'Volume Shadow Copy' está ativo e se há espaço em disco suficiente.");
                    CompleteRestorePointToast(false, "Não foi possível criar o ponto de restauração. Verifique o serviço 'Volume Shadow Copy'.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnCreateRestorePoint_Click", ex.Message);
                await FillRestoreProgressTo(100);
                SetRestorePointResult(false, "Falha ao criar o ponto de restauração.", ex.Message);
                CompleteRestorePointToast(false, "Falha ao criar o ponto de restauração: " + ex.Message);
            }
        }

        private void BtnRestorePointClose_Click(object sender, RoutedEventArgs e)
        {
            StopRestoreProgressAnimation();
            if (RestorePointOverlay != null) RestorePointOverlay.Visibility = Visibility.Collapsed;
            _restorePointBusy = false;
        }

        /// <summary>Abre a tela do ponto de restauração (overlay + barrinha zerada).</summary>
        private void ShowRestorePointScreen(string status)
        {
            if (RestorePointOverlay == null) return;
            RestorePointOverlay.Visibility = Visibility.Visible;
            if (RestorePointSpinner != null) RestorePointSpinner.Visibility = Visibility.Visible;
            if (TxtRestorePointStatus != null) TxtRestorePointStatus.Text = status;
            if (TxtRestorePointHint != null)
                TxtRestorePointHint.Text = "O Windows pode levar alguns segundos para registrar o ponto de restauração. Não feche o KitLugia.";
            if (BtnRestorePointClose != null) BtnRestorePointClose.IsEnabled = false;
            SetRestoreProgress(0);
        }

        /// <summary>Estado final da tela (some com o spinner e libera o botão Fechar).</summary>
        private void SetRestorePointResult(bool success, string status, string detail)
        {
            try
            {
                if (TxtRestorePointStatus != null) TxtRestorePointStatus.Text = status;
                if (TxtRestorePointHint != null) TxtRestorePointHint.Text = detail;
                if (RestorePointSpinner != null) RestorePointSpinner.Visibility = Visibility.Collapsed;
                if (BtnRestorePointClose != null) BtnRestorePointClose.IsEnabled = true;
            }
            catch (Exception ex) { Logger.LogError("SetRestorePointResult", ex.Message); }
        }

        /// <summary>
        /// Animação da barrinha: enche sozinha com ease-out até ~92% (a API do Windows não
        /// devolve progresso real). Depois, em vez de travar, o medidor rasteja 0,1 por vez
        /// (cerca de 0,1 a cada ~2s) até ~98,9% — quando o resultado real aparece, a barra vai
        /// direto para 100%.
        /// </summary>
        private void StartRestoreProgressAnimation()
        {
            StopRestoreProgressAnimation();
            _restoreProgress = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) =>
            {
                if (_restoreProgress < 92)
                {
                    // enche com slowdown (ease-out) e para o encher rápido em 92%
                    _restoreProgress += (92 - _restoreProgress) * 0.06 + 0.15;
                    if (_restoreProgress > 92) _restoreProgress = 92;
                }
                else if (_restoreProgress < 98.9)
                {
                    // rasteja lento: 0,1 a cada ~2s (a cada 20 ticks), ate o resultado real chegar
                    _restoreProgress += 0.005;
                }
                SetRestoreProgress(_restoreProgress);
            };
            timer.Start();
            _restoreProgressTimer = timer;
        }

        private void StopRestoreProgressAnimation()
        {
            if (_restoreProgressTimer == null) return;
            _restoreProgressTimer.Stop();
            _restoreProgressTimer = null;
        }

        /// <summary>Corre da barra até o alvo (usado para fechar em 100%).</summary>
        private async Task FillRestoreProgressTo(double target)
        {
            StopRestoreProgressAnimation();
            double start = _restoreProgress;
            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                _restoreProgress = start + (target - start) * (i / (double)steps);
                SetRestoreProgress(_restoreProgress);
                await Task.Delay(30);
            }
            _restoreProgress = target;
            SetRestoreProgress(target);
        }

        /// <summary>Atualiza a barrinha da TELA e a do TOAST ao mesmo tempo.</summary>
        private void SetRestoreProgress(double percent)
        {
            double p = percent < 0 ? 0 : (percent > 100 ? 100 : percent);
            try
            {
                if (ColRestoreFill != null && ColRestoreRest != null)
                {
                    ColRestoreFill.Width = new GridLength(p, GridUnitType.Star);
                    ColRestoreRest.Width = new GridLength(100 - p, GridUnitType.Star);
                }
                if (TxtRestorePointPercent != null)
                    TxtRestorePointPercent.Text = $"{p:F1}%";
            }
            catch { }
            UpdateRestorePointToastProgress(p);
        }

        // --- Notificação (toast) do ponto de restauração ---------------------

        private void ShowRestorePointToast(string message)
        {
            try
            {
                if (System.Windows.Application.Current.MainWindow is MainWindow w)
                    w.ShowProgressToast(RestorePointTaskId, "PONTO DE RESTAURAÇÃO", message, NotificationType.Neutral);
            }
            catch (Exception ex) { Logger.LogError("ShowRestorePointToast", ex.Message); }
        }

        private void UpdateRestorePointToastProgress(double percent)
        {
            try
            {
                if (System.Windows.Application.Current.MainWindow is MainWindow w)
                    w.UpdateProgressToastValue(RestorePointTaskId, percent);
            }
            catch { }
        }

        private void CompleteRestorePointToast(bool success, string message)
        {
            try
            {
                if (System.Windows.Application.Current.MainWindow is MainWindow w)
                    w.CompleteProgressToast(RestorePointTaskId, success, message, NotificationType.Neutral,
                        success ? "PONTO DE RESTAURAÇÃO CRIADO" : "PONTO DE RESTAURAÇÃO FALHOU");
            }
            catch (Exception ex) { Logger.LogError("CompleteRestorePointToast", ex.Message); }
        }

        private void BtnSelectAllBloatware_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredBloatwareCollection == null) return;
            foreach (var app in FilteredBloatwareCollection)
                app.IsSelected = true;
        }

        private void BtnDeselectAllBloatware_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredBloatwareCollection == null) return;
            foreach (var app in FilteredBloatwareCollection)
                app.IsSelected = false;
        }

        private void BtnSelectAllPrograms_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredProgramsCollection == null) return;
            foreach (var program in FilteredProgramsCollection)
                program.IsSelected = true;
        }

        private void BtnDeselectAllPrograms_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredProgramsCollection == null) return;
            foreach (var program in FilteredProgramsCollection)
                program.IsSelected = false;
        }

        private void BtnHunterMode_Click(object sender, RoutedEventArgs e)
        {
            var hunter = new KitLugia.GUI.Windows.HunterWindow();
            hunter.Show();
        }

        private void BtnDeepUninstallSettings_Click(object sender, RoutedEventArgs e)
        {
            var wnd = new KitLugia.GUI.Windows.DeepUninstallSettingsWindow();
            wnd.Owner = Window.GetWindow(this);
            wnd.ShowDialog();
        }

        private void BtnUninstallHistory_Click(object sender, RoutedEventArgs e)
        {
            var wnd = new KitLugia.GUI.Windows.UninstallHistoryWindow();
            wnd.Owner = Window.GetWindow(this);
            wnd.ShowDialog();
        }

        private async void BtnRefreshBloatware_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                await LoadBloatware();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRefreshBloatware_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private void TxtSearchBloatware_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox textBox && BloatwareCollection != null)
            {
                string searchText = textBox.Text.ToLower();

                if (string.IsNullOrWhiteSpace(searchText))
                {
                    FilteredBloatwareCollection = new ObservableCollection<BloatwareApp>(BloatwareCollection);
                }
                else
                {
                    var filtered = BloatwareCollection.Where(app =>
                        app.DisplayName.ToLower().Contains(searchText) ||
                        app.PackageName.ToLower().Contains(searchText)).ToList();
                    FilteredBloatwareCollection = new ObservableCollection<BloatwareApp>(filtered);
                }

                if (BloatwareList != null)
                {
                    BloatwareList.ItemsSource = FilteredBloatwareCollection;
                }
            }
        }

        private async void BtnRemoveBloatwareSelected_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                if (FilteredBloatwareCollection == null) return;

                var selectedApps = FilteredBloatwareCollection.Where(app => app.IsSelected && app.IsInstalled).ToList();

                if (selectedApps.Count == 0)
                {
                    MessageBox.Show("Nenhum app selecionado para remoção.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string appNames = string.Join("\n", selectedApps.Select(a => a.DisplayName));
                if (!await ShowConfirmAsync(
                    $"Remover {selectedApps.Count} app(s) selecionado(s)?\n\n{appNames}\n\nOs resíduos ficarão na aba \"Resíduos\" para limpeza posterior.",
                    "Remover Apps"))
                {
                    return;
                }
                {
                    int total = selectedApps.Count;
                    int successCount = 0;
                    int failCount = 0;
                    int completedCount = 0;

                    BloatwareLoadingPanel.Visibility = Visibility.Visible;

                    // Pós-scan LEVE e focado por pacote (localizações determinísticas)
                    IProgress<string> batchProgress = new Progress<string>(msg =>
                    {
                        if (BloatwareLoadingPanel != null)
                            BloatwareLoadingPanel.Progress = msg;
                    });

                    batchProgress.Report($"Removendo 0/{total}...");

                    int maxConcurrent = Math.Min(3, Environment.ProcessorCount);
                    var semaphore = new SemaphoreSlim(maxConcurrent);
                    var removeTasks = selectedApps.Select(async app =>
                    {
                        await semaphore.WaitAsync();
                        try
                        {
                            bool ok = await Task.Run(() => SystemTweaks.DeepRemoveBloatwareAppAsync(app.PackageName, app.DisplayName, batchProgress)) is { Success: true };

                            int completed = Interlocked.Increment(ref completedCount);
                            batchProgress.Report($"Removendo {completed}/{total}...");

                            return (app, ok);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }).ToArray();

                    var removeResults = await Task.WhenAll(removeTasks);
                    successCount = removeResults.Count(r => r.ok);
                    failCount = removeResults.Count(r => !r.ok);
                    var removed = removeResults.Where(r => r.ok).Select(r => r.app).ToList();
                    foreach (var app in removed)
                        app.IsInstalled = false;

                    // Pós-scan LEVE e focado para apps removidos (paralelo)
                    if (removed.Count > 0)
                    {
                        var postScanTasks = removed.Select(async app =>
                        {
                            batchProgress.Report($"Verificando resíduos de {app.DisplayName}...");
                            var (leftFiles, leftReg) = await Task.Run(() => DeepUninstaller.ScanUwpLeftovers(app.PackageName, app.DisplayName));
                            return new { App = app, LeftFiles = leftFiles, LeftReg = leftReg };
                        });
                        var postScanResults = await Task.WhenAll(postScanTasks);

                        foreach (var ps in postScanResults)
                        {
                            if (ps.LeftFiles.Count > 0 || ps.LeftReg.Count > 0)
                            {
                                LeftoverJunkManager.Add(new LeftoverJunkEntry
                                {
                                    AppName = ps.App.DisplayName,
                                    InstallLocation = "",
                                    Date = DateTime.Now,
                                    HeuristicFiles = ps.LeftFiles,
                                    HeuristicRegistry = ps.LeftReg
                                });
                            }
                        }
                    }

                    BloatwareLoadingPanel?.Visibility = Visibility.Collapsed;
                    string message = $"Remoção concluída:\n\n✅ {successCount} app(s) removidos";
                    if (failCount > 0) message += $"\n⚠️ {failCount} falharam";
                    message += "\n\nOs resíduos podem ser limpos na aba \"Resíduos\".";
                    MessageBox.Show(message, "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);

                    await Task.Delay(1000);
                    await LoadBloatware();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRemoveBloatwareSelected_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        #endregion

        #region PROGRAMS (REGISTRY)

        // ─── Overlay de loading (painel escuro com rodela girando estilo Windows 11) ───
        private void ShowProgramsLoading()
        {
            if (ProgramsLoadingPanel != null) ProgramsLoadingPanel.Visibility = Visibility.Visible;
        }

        private void HideProgramsLoading()
        {
            if (ProgramsLoadingPanel != null) ProgramsLoadingPanel.Visibility = Visibility.Collapsed;
        }

        private async void LoadPrograms()
        {
            // Pode ser chamado fora de uma operação do dispatcher (página criada antes do loop
            // de mensagens / chamada vinda de background). Aí SynchronizationContext é null, todo
            // `await` continua na ThreadPool e a escrita na UI estoura "O thread de chamada não
            // pode acessar este objeto". Nesses casos despacha a chamada inteira para a UI thread.
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(LoadPrograms);
                return;
            }

            ShowProgramsLoading();
            if (ProgramsList != null) ProgramsList.ItemsSource = null;

            try
            {
                _programsCts?.Cancel();
                var cts = new CancellationTokenSource();
                _programsCts = cts;

                // Token capturado em LOCAL. Depois de qualquer `await` o campo pode ter sido
                // descartado pelo Cleanup (pagina desanexada): reler `_programsCts.Token`
                // dava NullReferenceException ou "The CancellationTokenSource has been
                // disposed" no dialogo do usuario.
                var token = cts.Token;

                var programs = await Task.Run(() => RegistryProgramFactory.GetInstalledPrograms(), token);
                token.ThrowIfCancellationRequested();

                // Pós-await SEMPRE via dispatcher: não depende do SynchronizationContext ambiental.
                await Dispatcher.InvokeAsync(() =>
                {
                    ProgramsCollection = new ObservableCollection<ProgramViewModel>(
                        programs.Select(p => new ProgramViewModel(p)));

                    // Nova carga: zera o contador incremental de icones.
                    _iconsLoaded = 0;

                    if (ProgramsIconProgressText != null)
                        ProgramsIconProgressText.Text = $"Ícones carregados: 0/{ProgramsCollection.Count}";

                    // Mostra a lista aplicando a ordenacao atual
                    RefreshProgramsView();
                });

                // Lista já está na tela (scan rápido, só registro). Em background, completa
                // os metadados que exigem I/O de disco (InstallLocation real, versão/
                // fabricante do binário, data de instalação) e, ao final, mede os tamanhos
                // que o registro não declara via MFT.
                Task metadataTask = EnrichProgramsMetadataAsync(programs, token);

                // Carrega ícones em paralelo após delay para lista aparecer rápido
                await Task.Delay(100, token);
                await LoadProgramsIconsAsync(token);

                // As datas continuam sendo enriquecidas em background. Nao segure o
                // overlay/lista por causa delas: cada linha sem data tem seu proprio
                // spinner e passa a exibir a data assim que seu enriquecimento termina.
                _ = metadataTask;
            }
            // Sair da pagina (Cleanup cancela/descarta o CTS) e fluxo NORMAL: sem dialogo.
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                // Stack completo no log do kit: sem isso o diálogo só mostra a mensagem e não
                // é possível saber qual linha cruzou as threads.
                Logger.LogError("AppsPage.LoadPrograms", ex.ToString());
                MessageBox.Show($"Erro ao carregar programas: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (Dispatcher.CheckAccess()) HideProgramsLoading();
                else await Dispatcher.InvokeAsync(HideProgramsLoading);
            }
        }

        private async Task LoadProgramsIconsAsync(CancellationToken cancellationToken)
        {
            // Snapshot em LOCAL: o Cleanup zera este campo concorrentemente.
            var collection = ProgramsCollection;
            if (collection == null) return;

            var dispatcher = Dispatcher;
            var semaphore = new SemaphoreSlim(5, 5); // Limite de 5 ícones simultâneos (mais responsivo)
            var tasks = new List<Task>(collection.Count);
            var pendingIcons = new System.Collections.Concurrent.ConcurrentQueue<(ProgramViewModel Program, BitmapSource Icon)>();
            var flushGate = new SemaphoreSlim(1, 1);
            int pendingCount = 0;

            async Task FlushIconBatchAsync(bool flushAll)
            {
                await flushGate.WaitAsync(cancellationToken);
                try
                {
                    do
                    {
                        int limit = flushAll ? int.MaxValue : 32;
                        var batch = new List<(ProgramViewModel Program, BitmapSource Icon)>(Math.Min(limit, 64));
                        while (batch.Count < limit && pendingIcons.TryDequeue(out var entry))
                            batch.Add(entry);
                        if (batch.Count == 0) break;

                        Interlocked.Add(ref pendingCount, -batch.Count);
                        await dispatcher.InvokeAsync(() =>
                        {
                            foreach (var entry in batch)
                                entry.Program.Icon = entry.Icon;

                            _iconsLoaded += batch.Count;
                            if (ProgramsIconProgressText != null)
                                ProgramsIconProgressText.Text = $"Ícones carregados: {_iconsLoaded}/{collection.Count}";
                        }, System.Windows.Threading.DispatcherPriority.Background);
                    }
                    while (flushAll && Volatile.Read(ref pendingCount) > 0);
                }
                finally
                {
                    flushGate.Release();
                }
            }

            foreach (var program in collection)
            {
                if (cancellationToken.IsCancellationRequested) break;

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        if (cancellationToken.IsCancellationRequested) return;

                        BitmapSource? icon = null;

                        try
                        {
                            if (!string.IsNullOrEmpty(program.DisplayIcon))
                                icon = ProgramIconHelper.GetIconFromFile(program.DisplayIcon.Trim().Trim('"'));

                            if (icon == null && !string.IsNullOrEmpty(program.UninstallString))
                                icon = ProgramIconHelper.GetIconFromFile(ExtractPathFromUninstallString(program.UninstallString));

                            if (icon == null && !string.IsNullOrEmpty(program.InstallLocation))
                                icon = ProgramIconHelper.GetIconFromDirectory(program.InstallLocation);

                            icon ??= ProgramIconHelper.GetGenericIcon();
                        }
                        catch
                        {
                            icon = ProgramIconHelper.GetGenericIcon();
                        }

                        if (icon != null && !cancellationToken.IsCancellationRequested)
                        {
                            pendingIcons.Enqueue((program, icon));
                            if (Interlocked.Increment(ref pendingCount) >= 32)
                                await FlushIconBatchAsync(flushAll: false);
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancellationToken));
            }

            // WhenAll pode estourar se o token for cancelado/descartado no meio.
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }

            await FlushIconBatchAsync(flushAll: true);

            await dispatcher.InvokeAsync(() =>
            {
                // Sem Items.Refresh(): cada Icon raises PropertyChanged, entao os
                // containers ja refletem o novo icone. O Refresh re-renderizava a
                // lista inteira (1100+ itens) e era parte da travada.
                if (ProgramsIconProgressText != null)
                {
                    ProgramsIconProgressText.Text = "Ícones carregados!";
                }
            });
        }

        private string? ExtractPathFromUninstallString(string uninstallString)
        {
            try
            {
                uninstallString = uninstallString.Trim('"');

                if (uninstallString.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(uninstallString))
                {
                    return uninstallString;
                }

                if (uninstallString.Contains(" "))
                {
                    var parts = uninstallString.Split(new[] { ' ' }, 2);
                    if (parts.Length > 0 && File.Exists(parts[0]))
                    {
                        return parts[0];
                    }
                }

                return null;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        // Ordenacao atual da lista de programas (combobox no canto superior direito).
        // Padrao = "Registry": mesma ordem em que o registro/Windows devolve os programas.
        private string _programSort = "Registry";
        private static readonly SolidColorBrush MetaValueBrush = new(System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
        private static readonly SolidColorBrush MetaEmptyBrush = new(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));

        private void CmbProgramSort_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (CmbProgramSort?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _programSort = tag;
            RefreshProgramsView();
        }

        private static readonly string[] DateFormats = new[]
        {
            "yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "dd-MM-yyyy", "MM/dd/yyyy", "yyyyMMddHHmmss",
            // Formatos que alguns instaladores gravam em InstallDate (registro):
            // "Tue Aug 18 15:08:04 2026" (LocalDateTime do .NET serializado em ingles),
            // "2026-08-18T15:08:04", "08/18/2026 15:08:04".
            "ddd MMM dd HH:mm:ss yyyy", "ddd MMM d HH:mm:ss yyyy",
            "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-dd HH:mm:ss",
            "MM/dd/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss"
        };

        private static bool TryParseInstallDate(string? raw, out DateTime date)
        {
            date = default;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            raw = raw.Trim();

            // Registro as vezes grava a data ja como DateTime/DateTimeOffset em string
            // ("Tue Aug 18 15:08:04 2026") — o parse generico do .NET entende, mas
            // so com a cultura certa. Tenta antes dos formatos exatos.
            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date))
                return true;
            if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out date))
                return true;

            foreach (var fmt in DateFormats)
            {
                if (DateTime.TryParseExact(raw, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                    return true;
            }

            return false;
        }

        private static string FormatInstallDate(string? raw)
            => TryParseInstallDate(raw, out var d) ? d.ToString("dd/MM/yyyy") : "-";

        private static long EffectiveSizeBytes(ProgramViewModel p)
        {
            if (p.FolderSizeBytes is long b && b > 0) return b;
            return long.TryParse(p.EstimatedSize, NumberStyles.Any, CultureInfo.InvariantCulture, out long kb) && kb > 0 ? kb * 1024 : 0;
        }

        private static string FormatSizeBytes(long bytes)
        {
            if (bytes <= 0) return "-";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb >= 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} GB", mb / 1024.0);
            if (mb >= 1) return string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB", mb);
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} KB", bytes / 1024.0);
        }

        private void RefreshProgramsView()
        {
            if (ProgramsCollection == null) return;

            // Meta dinamica: data ou tamanho conforme o filtro ativo. Sem dado valido
            // mostra traco cinza, sem legenda e sem ruido visual.
            bool showSize = _programSort is "SizeDesc" or "SizeAsc";
            foreach (var p in ProgramsCollection)
            {
                long bytes = EffectiveSizeBytes(p);
                string metaDate = FormatInstallDate(p.InstallDate);
                string metaSize = bytes > 0 ? FormatSizeBytes(bytes) : "-";
                string meta = showSize ? metaSize : metaDate;
                bool hasMeta = meta != "-";

                // App desinstalado (registro orfao): "-" sem explicacao vira "removido".
                if (!hasMeta && p.MissingOnDisk)
                {
                    p.SortMeta = "removido";
                    p.SortMetaLabel = "";
                    p.SortMetaTooltip = "Instalacao nao encontrada no disco (app removido ou pasta apagada)";
                    p.SortMetaBrush = MetaEmptyBrush;
                    continue;
                }

                p.SortMeta = meta;
                p.SortMetaLabel = hasMeta ? (showSize ? "TAMANHO" : GetInstallDateLabel(p.InstallDateSource)) : "";
                string src = bytes > 0 && p.SizeSource == "mft" ? " (medido no disco)" : "";
                p.SortMetaTooltip = bytes > 0
                    ? GetInstallDateTooltip(p.InstallDate, p.InstallDateSource) + "  |  Tamanho: " + FormatSizeBytes(bytes) + src
                    : GetInstallDateTooltip(p.InstallDate, p.InstallDateSource);
                p.SortMetaBrush = hasMeta ? MetaValueBrush : MetaEmptyBrush;
            }

            string searchText = TxtSearchPrograms?.Text?.Trim().ToLowerInvariant() ?? "";
            IEnumerable<ProgramViewModel> query = ProgramsCollection;
            if (!string.IsNullOrWhiteSpace(searchText))
            {
                query = query.Where(p =>
                    (p.DisplayName?.ToLowerInvariant().Contains(searchText) ?? false) ||
                    (p.Publisher?.ToLowerInvariant().Contains(searchText) ?? false));
            }

            query = _programSort switch
            {
                "Registry" => query,
                "NameAsc" => query.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
                "NameDesc" => query.OrderByDescending(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
                "Publisher" => query.OrderBy(p => p.Publisher, StringComparer.OrdinalIgnoreCase),
                "DateAsc" => query.OrderBy(p => TryParseInstallDate(p.InstallDate, out var d) ? d : DateTime.MaxValue),
                "SizeDesc" => query.OrderByDescending(EffectiveSizeBytes),
                "SizeAsc" => query.OrderBy(p => EffectiveSizeBytes(p) is long kb && kb > 0 ? kb : long.MaxValue),
                _ => query.OrderByDescending(p => TryParseInstallDate(p.InstallDate, out var d) ? d : DateTime.MinValue),
            };

            // Preserva a selecao do usuario ao recriar a colecao filtrada.
            HashSet<string>? selected = FilteredProgramsCollection?.Where(p => p.IsSelected).Select(p => p.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var filtered = query.ToList();
            FilteredProgramsCollection = new ObservableCollection<ProgramViewModel>(filtered);
            if (selected != null && selected.Count > 0)
            {
                foreach (var p in FilteredProgramsCollection.Where(p => selected.Contains(p.DisplayName)))
                    p.IsSelected = true;
            }
            if (ProgramsList != null) ProgramsList.ItemsSource = FilteredProgramsCollection;
            if (TxtProgramsCount != null)
                TxtProgramsCount.Text = filtered.Count + (filtered.Count == 1 ? " programa" : " programas");

            if (EmptyProgramsTab != null)
            {
                EmptyProgramsTab.Hint = string.IsNullOrWhiteSpace(searchText)
                    ? "Nenhum programa instalado foi reconhecido. Clique em Atualizar."
                    : "Nada encontrado para \"" + (TxtSearchPrograms?.Text?.Trim() ?? "") + "\".";
                EmptyProgramsTab.Update(FilteredProgramsCollection.Count);
            }
        }

        private void TxtSearchPrograms_TextChanged(object sender, TextChangedEventArgs e)
            => RefreshProgramsView();

        /// <summary>
        /// Apps cujo registro não declara EstimatedSize (ficavam “-”) tem o tamanho
        /// medido no disco via MFT — uma varredura por volume, independente de quantos
        /// apps são medidos. Atualiza a lista preservando a seleção do usuário.
        /// </summary>
        private async Task ComputeMissingFolderSizesAsync()
        {
            try
            {
                // Pode ser chamada de qualquer thread (a fase de enriquecimento e
                // fire-and-forget e sua continuacao pode nao ter SynchronizationContext).
                // TODO acesso a UI (ProgramsLoadingPanel.Progress, VMs com INotifyPropertyChanged)
                // acontece DENTRO do Dispatcher — fora dele o WPF lanca
                // "O thread de chamada nao pode acessar este objeto" e a fase morre
                // silenciosamente (apps ficavam sem tamanho).
                var paths = await Dispatcher.InvokeAsync(() =>
                {
                    var candidates = ProgramsCollection?
                        .Where(p => !HasUsableRegistrySize(p) && !string.IsNullOrWhiteSpace(p.InstallLocation))
                        .ToList();
                    if (candidates == null || candidates.Count == 0) return (string[]?)null;

                    var list = candidates
                        .Select(p => (p.InstallLocation ?? "").Trim().Trim('"', ' ').TrimEnd('\\'))
                        .Where(s => s.Length > 6)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (list.Count == 0) return (string[]?)null;

                    if (ProgramsLoadingPanel != null)
                        ProgramsLoadingPanel.Progress = $"Medindo tamanhos via MFT ({list.Count} pastas)...";

                    return (string[]?)list.ToArray();
                });

                if (paths == null || paths.Length == 0) return;

                var sizes = await Task.Run(() => KitLugia.Core.FolderSizeMft.Compute(paths));
                await Dispatcher.InvokeAsync(() =>
                {
                    // Atualizacao IN-PLACE: recriar a colecao inteira (1100+ itens)
                    // reconstroi todos os containers e congela a UI por segundos.
                    foreach (var p in ProgramsCollection ?? Enumerable.Empty<ProgramViewModel>())
                    {
                        string key = (p.InstallLocation ?? "").Trim().Trim('"', ' ').TrimEnd('\\');
                        if (sizes.TryGetValue(key, out long bytes) && bytes > 0)
                        {
                            p.FolderSizeBytes = bytes;
                            p.SizeSource = "mft";
                        }
                    }
                    UpdateProgramMetaOnly();
                    if (ProgramsLoadingPanel != null)
                        ProgramsLoadingPanel.Progress = $"Tamanhos medidos via MFT ({sizes.Count} apps).";
                });
            }
            catch (Exception ex)
            {
                // Stack completo: sem ele nao da para saber qual linha cruzou as threads.
                Logger.LogWarning("AppsPage", "ComputeMissingFolderSizes: " + ex.Message + " | " + ex.StackTrace);
            }
        }

        /// <summary>
        /// Segunda fase do carregamento: com a lista já instantânea na tela (scan só-registro),
        /// completa em background os metadados que exigem I/O de disco — InstallLocation real,
        /// versão/fabricante do binário e data de instalação — copiando o resultado para os
        /// ViewModels já exibidos. Ao final dispara a medição de tamanhos via MFT.
        /// </summary>
        private async Task EnrichProgramsMetadataAsync(List<RegistryProgram> programs, CancellationToken token)
        {
            try
            {
                if (programs.Count == 0) return;

                // Indexe os ViewModels uma vez na UI thread. A versao anterior
                // fazia FirstOrDefault (O(n)) para cada programa e ainda enfileirava
                // ate ~1.100 operacoes individuais no Dispatcher.
                var viewModelsByRegistryPath = await Dispatcher.InvokeAsync(() =>
                {
                    var index = new Dictionary<string, ProgramViewModel>(StringComparer.OrdinalIgnoreCase);
                    foreach (var vm in ProgramsCollection ?? Enumerable.Empty<ProgramViewModel>())
                        index[vm.RegistryPath] = vm;
                    return index;
                });

                // Cada programa termina seu proprio enriquecimento antes de a linha
                // correspondente perder o spinner. Assim a lista vai sendo preenchida
                // progressivamente em pequenos lotes, sem esperar os ~1.100 itens.
                await Task.Run(async () =>
                {
                    var pendingDates = programs
                        .Where(p => string.IsNullOrWhiteSpace(p.InstallDate))
                        .Select(p => p.RegistryPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var ready = new List<RegistryProgram>(16);

                    async Task FlushReadyAsync()
                    {
                        if (ready.Count == 0) return;
                        var batch = ready.ToArray();
                        ready.Clear();
                        await Dispatcher.InvokeAsync(() =>
                        {
                            foreach (var program in batch)
                            {
                                if (!viewModelsByRegistryPath.TryGetValue(program.RegistryPath, out var vm))
                                    continue;
                                ApplyProgramMetadata(vm, program);
                                UpdateProgramMetaForItem(vm);
                                vm.InstallDateLoading = false;
                            }
                        }, DispatcherPriority.Background);
                    }

                    foreach (var program in programs)
                    {
                        token.ThrowIfCancellationRequested();
                        RegistryProgramFactory.EnrichProgramMetadataFromDisk(program);

                        // O caminho do Registro pode estar vazio ou obsoleto. Tenta a
                        // descoberta por nome antes de concluir a data desta linha.
                        if (string.IsNullOrWhiteSpace(program.InstallLocation) || !Directory.Exists(program.InstallLocation))
                        {
                            if (RegistryProgramFactory.TryResolveMissingInstallLocation(program))
                                RegistryProgramFactory.EnrichProgramMetadataFromDisk(program);
                        }

                        if (pendingDates.Contains(program.RegistryPath))
                        {
                            ready.Add(program);
                            if (ready.Count >= 16)
                                await FlushReadyAsync();
                        }
                    }
                    await FlushReadyAsync();
                }, token);

                if (token.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (var program in programs)
                    {
                        if (!viewModelsByRegistryPath.TryGetValue(program.RegistryPath, out var vm)) continue;
                        ApplyProgramMetadata(vm, program);
                        vm.InstallDateLoading = false;
                    }

                    // Datas podem alterar a ordenacao cronologica. Reaplica a view
                    // somente nesses modos; nos demais atualiza os itens in-place.
                    if (_programSort is "DateAsc" or "DateDesc")
                        RefreshProgramsView();
                    else
                        UpdateProgramMetaOnly();

                    if (ProgramsLoadingPanel != null)
                        ProgramsLoadingPanel.Progress = "";
                });

                await ComputeMissingFolderSizesAsync();
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.LogWarning("AppsPage", "EnrichProgramsMetadata: " + ex.Message);
            }
        }

        private static void ApplyProgramMetadata(ProgramViewModel vm, RegistryProgram program)
        {
            vm.InstallLocation = program.InstallLocation;
            vm.Publisher = program.Publisher;
            vm.DisplayVersion = program.DisplayVersion;
            vm.InstallDate = program.InstallDate;
            vm.InstallDateSource = program.InstallDateSource;
            vm.EstimatedSize = program.EstimatedSize;
            vm.MissingOnDisk = program.MissingOnDisk;
        }

        /// <summary>
        /// Recalcula a coluna de metadados (data ou tamanho) dos itens JÁ EXIBIDOS,
        /// sem recriar a coleção nem trocar o ItemsSource. Usado pelas fases de
        /// background (enriquecimento e MFT) — recriar a coleção com 1100+ itens
        /// reconstrói todos os containers e produz a travada de alguns segundos.
        /// </summary>
        private void UpdateProgramMetaOnly()
        {
            if (ProgramsCollection == null) return;
            foreach (var p in ProgramsCollection)
                UpdateProgramMetaForItem(p);
        }

        private void UpdateProgramMetaForItem(ProgramViewModel p)
        {
            bool showSize = _programSort is "SizeDesc" or "SizeAsc";
            long bytes = EffectiveSizeBytes(p);
            string metaDate = FormatInstallDate(p.InstallDate);
            string metaSize = bytes > 0 ? FormatSizeBytes(bytes) : "-";
            string meta = showSize ? metaSize : metaDate;
            bool hasMeta = meta != "-";

            // App desinstalado (registro orfao): o "-" nao e falha de leitura, e o
            // arquivo nao estar mais no disco. Dizemos isso em vez de deixar vazio.
            if (!hasMeta && p.MissingOnDisk)
            {
                p.SortMeta = "removido";
                p.SortMetaLabel = "";
                p.SortMetaTooltip = "Instalacao nao encontrada no disco (app removido ou pasta apagada)";
                p.SortMetaBrush = MetaEmptyBrush;
                return;
            }

            p.SortMeta = meta;
            p.SortMetaLabel = hasMeta ? (showSize ? "TAMANHO" : GetInstallDateLabel(p.InstallDateSource)) : "";
            string src = bytes > 0 && p.SizeSource == "mft" ? " (medido no disco)" : "";
            p.SortMetaTooltip = bytes > 0
                ? GetInstallDateTooltip(p.InstallDate, p.InstallDateSource) + "  |  Tamanho: " + FormatSizeBytes(bytes) + src
                : GetInstallDateTooltip(p.InstallDate, p.InstallDateSource);
            p.SortMetaBrush = hasMeta ? MetaValueBrush : MetaEmptyBrush;
        }

        private static string GetInstallDateLabel(string? source) => source switch
        {
            "installer" => "INSTALADO",
            "msi" => "MSI",
            "folder" => "PASTA",
            "executable" => "ARQUIVO",
            "registry-key" => "APROX.",
            _ => "DATA"
        };

        private static string GetInstallDateTooltip(string? rawDate, string? source)
        {
            string date = FormatInstallDate(rawDate);
            return source switch
            {
                "installer" => "Data de instalação informada pelo instalador: " + date,
                "msi" => "Data do Windows Installer (instalação original ou último patch/reparo): " + date,
                "folder" => "Data estimada pela criação da pasta de instalação: " + date,
                "executable" => "Data estimada pela criação do executável: " + date,
                "registry-key" => "Data aproximada pela última modificação da chave de desinstalação (pode refletir atualização/reparo): " + date,
                _ => date == "-" ? "Data de instalação não encontrada" : "Data: " + date
            };
        }

        private static bool HasUsableRegistrySize(ProgramViewModel p) =>
            long.TryParse(p.EstimatedSize, NumberStyles.Any, CultureInfo.InvariantCulture, out long kb) && kb > 0;

        private async void BtnProgramRemove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not ProgramViewModel program) return;
            btn.Content = "⏳";
            btn.IsEnabled = false;
            try
            {
                await UninstallProgramInternal(program, quiet: false);
            }
            finally
            {
                btn.Content = "REMOVER";
                btn.IsEnabled = true;
            }
        }

        /// <summary>
        /// Inicia o escaneamento de resíduos (FASE 2) em segundo plano usando o
        /// BackgroundTaskTracker (notificação com barra de progresso do kit).
        /// A UI fica livre: o usuário pode desinstalar outros apps enquanto escaneia.
        /// </summary>
        private void StartBackgroundScan(ProgramViewModel program, DeepUninstaller.UninstallResult uninstallResult)
        {
            if (uninstallResult.UninstallPending)
            {
                _scanningPrograms.Remove(program.DisplayName);
                string detail = uninstallResult.Errors.FirstOrDefault() ?? "O instalador ainda pode estar em execução.";
                ShowBackgroundTaskToast($"A remoção de {program.DisplayName} ainda não foi confirmada. O programa continua na lista.");
                MessageBox.Show($"A desinstalação de \"{program.DisplayName}\" excedeu o tempo de espera.\n\n{detail}\n\nO KitLugia não encerrou o instalador à força e não iniciou a varredura enquanto ele pode estar ativo. Quando terminar, atualize a lista e tente novamente se necessário.",
                    "Desinstalação ainda em andamento", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (DeepUninstallSettings.DisableScanAfterUninstall)
            {
                // Config "não escanear resíduos": pula o scan e encerra como sucesso.
                _scanningPrograms.Remove(program.DisplayName);
                RemoveProgramAfterSuccessfulScan(program, uninstallResult);
                ShowBackgroundTaskToast($"Desinstalação de {program.DisplayName} concluída (scan desativado).");
                return;
            }

            if (!_scanningPrograms.Add(program.DisplayName)) return;

            string taskId = BackgroundTaskTracker.Instance.RegisterTask($"Escaneando resíduos: {program.DisplayName}", "Apps");

            IProgress<string> scanProgress = new Progress<string>(msg =>
            {
                // Encaminha o progresso PERCENTUAL para o tracker (barra da notificação).
                // O UpdateBackgroundTaskIndicator extrai o número do texto para renderizar a barra.
                if (!string.IsNullOrEmpty(msg))
                {
                    int pct = MapScanStagePercent(msg);
                    BackgroundTaskTracker.Instance.UpdateTaskProgress(taskId, $"{pct}% — {msg}");
                }
            });

            _ = Task.Run(async () =>
            {
                try
                {
                    var scanResult = await DeepUninstaller.RunScanPhaseAsync(
                        uninstallResult, program.DisplayName, program.UninstallString,
                        program.InstallLocation, program.Publisher, program.DisplayIcon, true, scanProgress)
                        .ConfigureAwait(false);

                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        if (FilteredProgramsCollection == null)
                        {
                            // Página foi descarregada enquanto escaneava — só encerra a tarefa.
                            BackgroundTaskTracker.Instance.CompleteTask(taskId, true, "Página fechada — scan concluído.");
                            return;
                        }

                        _scanningPrograms.Remove(program.DisplayName);
                        int leftoversCount = scanResult.LeftoverFiles.Count + scanResult.LeftoverRegistry.Count
                            + scanResult.HeuristicFiles.Count + scanResult.HeuristicRegistry.Count;
                        BackgroundTaskTracker.Instance.CompleteTask(taskId, true, $"Resíduos encontrados: {leftoversCount}");

                        if (leftoversCount > 0)
                            EnqueueOrShowReview(program, scanResult);
                        else
                            RemoveProgramAfterSuccessfulScan(program, scanResult);
                    });
                }
                catch (Exception ex)
                {
                    Logger.LogError($"BackgroundScan:{program.DisplayName}", ex.ToString());
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        _scanningPrograms.Remove(program.DisplayName);
                        BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
                        MessageBox.Show($"Falha ao escanear resíduos de \"{program.DisplayName}\":\n\n{ex}",
                            "Erro no scan", MessageBoxButton.OK, MessageBoxImage.Error);
                    });
                }
            });
        }

        private async void EnqueueOrShowReview(ProgramViewModel program, DeepUninstaller.UninstallResult scanResult)
        {
            // A failed/timeout uninstall must never trigger automatic cleanup. Keep the
            // program visible for retry and explain the failure. Do not put candidates from
            // an app that is still installed in the normal Residues queue.
            if (!scanResult.UninstallSuccess)
            {
                ShowFailedUninstallWindow(program, scanResult);
                ShowBackgroundTaskToast($"A desinstalação de {program.DisplayName} não foi confirmada. O programa continua na lista para nova tentativa.");
                return;
            }

            // ─────────────────────────────────────────────────────────────
            // PASSO 1 — limpeza do que e' 100% CONFIRMADO, sem perguntar.
            // O objetivo e' o utilizador desinstalar e pronto: o que so pode
            // ser residuo DESTE programa (pasta com o nome exato no AppData,
            // ou ficheiros dentro da instalacao dele) vai sozinho. Tudo o que
            // tiver duvida continua no review, como antes.
            //
            // O threshold e' 95 em AutoCleanup.LimiarAutomatico — de proposito
            // altissimo. Passa por backup + Lixeira (fail-closed: se o backup
            // falhar, o ficheiro fica) e o utilizador pode cancelar na Lixeira.
            // ─────────────────────────────────────────────────────────────
            int autoRemovidos = 0;
            int autoFalhas = 0;
            int autoCobertosPorPasta = 0;
            int autoJaAusentes = 0;
            var motivosAuto = new List<string>();
            try
            {
                if (DeepUninstallSettings.AutoCleanConfirmed && scanResult.LeftoverFiles.Count > 0)
                {
                    var (auto, resto) = AutoCleanup.Separar(
                        program.DisplayName, program.InstallLocation, scanResult.LeftoverFiles);

                    if (auto.Count > 0)
                    {
                        var res = new DeepUninstaller.UninstallResult();
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                        // displayName/installLocation vao junto para o log e o
                        // historico registrarem DE QUEM foi a limpeza automatica
                        // (antes o historico gravava "(sem nome)").
                        await Task.Run(() => DeepUninstaller.PerformCleanup(
                            auto, new List<string>(), res,
                            displayName: program.DisplayName,
                            installLocation: program.InstallLocation,
                            ct: cts.Token), cts.Token);

                        autoRemovidos = res.FilesDeleted;
                        autoFalhas = res.DeleteErrors.Count + res.Errors.Count;
                        autoCobertosPorPasta = res.FilesCoveredByParent;
                        autoJaAusentes = res.FilesAlreadyMissing;
                        motivosAuto.AddRange(res.DeleteErrors);
                        motivosAuto.AddRange(res.Errors);

                        // O que NAO saiu entra no review. Se o backup falhou ou o
                        // utilizador cancelou, o item volta para a lista — nunca
                        // desaparece da vista sem o utilizador perceber.
                        var aindaLa = new HashSet<string>(res.FilesKept, StringComparer.OrdinalIgnoreCase);

                        scanResult.LeftoverFiles = resto
                            .Concat(auto.Where(p => aindaLa.Contains(p)))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (auto.Count > 0)
                        {
                            string metodo = DeepUninstallSettings.SendToRecycleBin ? "Lixeira" : "permanente";
                            int candidatosAindaExistentes = Math.Max(0, auto.Count - autoCobertosPorPasta - autoJaAusentes);
                            int preservados = res.FilesKept.Count;
                            KitLugia.Core.Logger.Log(
                                $"🧹 Limpeza automática de '{program.DisplayName}': {autoRemovidos}/{candidatosAindaExistentes} candidato(s) que ainda existiam removidos " +
                                $"(limiar {AutoCleanup.LimiarAutomatico}/100, método: {metodo}); {autoCobertosPorPasta} item(ns) interno(s) abrangido(s) por pasta(s) removida(s); " +
                                $"{autoJaAusentes} já não existiam; {preservados} preservado(s) para revisão.");
                        }
                        if (autoFalhas > 0)
                        {
                            int aindaExistem = res.FilesKept.Count(p => File.Exists(p) || Directory.Exists(p));
                            KitLugia.Core.Logger.LogWarning("AutoCleanup",
                                $"'{program.DisplayName}': {autoFalhas} tentativa(s) de mover itens para a Lixeira falharam; " +
                                $"{aindaExistem} caminho(s) ainda existem e foram preservados para revisão.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Falhou o automatico? mostra TUDO no review. Preferimos fazer o
                // utilizador decidir a falhar a limpeza "automatica".
                KitLugia.Core.Logger.LogError("EnqueueOrShowReview", "AutoClean falhou: " + ex.Message);
                motivosAuto.Add("A limpeza automática falhou — tudo foi enviado para revisão: " + ex.Message);
            }

            // Captura o resultado da limpeza automática para o painel de revisão.
            // Antes estes campos ficavam sempre 0/vazio (CS0649) e a mensagem
            // "N item(ns) 100% confirmados já foram limpos sozinhos" nunca aparecia.
            _reviewAutoRemovidos = autoRemovidos;
            _reviewAutoMotivos = motivosAuto;

            // A revisão manual de resíduos foi movida para uma aba separada:
            // não exibe mais o painel automaticamente após cada desinstalação.
            // Os resíduos (se houver) ficam disponíveis lá para o usuário revisar
            // quando quiser. Aqui apenas removemos o app da lista e notificamos.
            int leftoversCount = scanResult.LeftoverFiles.Count + scanResult.LeftoverRegistry.Count
                + scanResult.HeuristicFiles.Count + scanResult.HeuristicRegistry.Count;
            if (leftoversCount > 0)
            {
                LeftoverJunkManager.Add(new LeftoverJunkEntry
                {
                    AppName = program.DisplayName,
                    InstallLocation = program.InstallLocation,
                    Date = DateTime.Now,
                    LeftoverFiles = scanResult.LeftoverFiles,
                    LeftoverRegistry = scanResult.LeftoverRegistry,
                    HeuristicFiles = scanResult.HeuristicFiles,
                    HeuristicRegistry = scanResult.HeuristicRegistry,
                    BaselineFileCount = scanResult.BaselineFileCount,
                    BaselineRegistryCount = scanResult.BaselineRegistryCount
                });
            }
            FilteredProgramsCollection?.Remove(program);
            ProgramsCollection?.Remove(program);

            string toastMsg = program.DisplayName + " desinstalado"
                + (autoRemovidos > 0 ? " — " + autoRemovidos + " resíduo(s) limpo(s) automaticamente" : "")
                + (autoCobertosPorPasta > 0 ? " (" + autoCobertosPorPasta + " item(ns) interno(s) incluído(s) nas pastas removidas)" : "")
                + (autoFalhas > 0 ? " — " + autoFalhas + " tentativa(s) de limpeza falharam; itens existentes foram preservados" : "")
                + (leftoversCount > 0 ? " — " + leftoversCount + " resíduo(s) disponível(is) na aba de revisão" : " — sem resíduos");
            ShowBackgroundTaskToast(toastMsg);

            // Limpa contexto de review (não usado mais neste fluxo).
            _reviewProgramContext = null;
        }

        private void RemoveProgramAfterSuccessfulScan(ProgramViewModel program, DeepUninstaller.UninstallResult scanResult)
        {
            if (scanResult.UninstallSuccess)
            {
                FilteredProgramsCollection?.Remove(program);
                ProgramsCollection?.Remove(program);
                MessageBox.Show($"\"{program.DisplayName}\" desinstalado com sucesso! Nenhum resíduo encontrado.",
                    "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"\"{program.DisplayName}\" pode não ter sido completamente desinstalado.\nNenhum resíduo foi detectado.",
                    "Atenção", MessageBoxButton.OK, MessageBoxImage.Warning);
                // Mesmo sem resíduo detectado, se a desinstalação falhou mostramos a
                // janela de pós-falha (ela lista o que for 100% confirmado do programa).
                ShowFailedUninstallWindow(program, scanResult);
            }
        }

        /// <summary>
        /// Abre a janela de pós-falha de desinstalação: lista pastas/arquivos e itens
        /// de registro com 100% de certeza de pertencerem ao programa, para o
        /// utilizador limpar manualmente (tudo vai para a Lixeira, com backup).
        /// </summary>
        private void ShowFailedUninstallWindow(ProgramViewModel program, DeepUninstaller.UninstallResult scanResult)
        {
            try
            {
                var candidatesFiles = scanResult.LeftoverFiles.Concat(scanResult.HeuristicFiles).ToList();
                var candidatesReg = scanResult.LeftoverRegistry.Concat(scanResult.HeuristicRegistry).ToList();
                var errors = string.Join("\n", scanResult.Errors.Take(3));

                var wnd = new Windows.FailedUninstallWindow(
                    program.DisplayName,
                    program.InstallLocation,
                    program.RegistryPath,
                    errors,
                    candidatesFiles,
                    candidatesReg,
                    onForceRemoved: () =>
                    {
                        FilteredProgramsCollection?.Remove(program);
                        ProgramsCollection?.Remove(program);
                    });
                wnd.Owner = Window.GetWindow(this);
                wnd.ShowDialog();
            }
            catch (Exception ex)
            {
                Logger.LogError("ShowFailedUninstallWindow", ex.ToString());
            }
        }

        private void ShowBackgroundTaskToast(string message)
        {
            if (System.Windows.Application.Current.MainWindow is MainWindow w)
                w.ShowInfo("Deep Cleanup", message);
        }

        /// <summary>
        /// Mapeia a etapa do scan (mensagens de <see cref="DeepUninstaller.RunScanPhaseAsync"/>)
        /// para um percentual para a barra de progresso da notificação de background.
        /// </summary>
        private static int MapScanStagePercent(string message)
        {
            // Ordem real das etapas no RunScanPhaseAsync:
            //   arquivos -> registro -> tarefas agendadas -> variáveis de ambiente
            if (message.Contains("de arquivos", StringComparison.OrdinalIgnoreCase)) return 20;
            if (message.Contains("do registro", StringComparison.OrdinalIgnoreCase)) return 55;
            if (message.Contains("tarefas agendadas", StringComparison.OrdinalIgnoreCase)) return 75;
            if (message.Contains("variáveis de ambiente", StringComparison.OrdinalIgnoreCase)) return 90;
            if (message.Contains("aplicando exclusões", StringComparison.OrdinalIgnoreCase)) return 95;
            return 5;
        }

        private async void BtnRemoveProgramsSelected_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                if (FilteredProgramsCollection == null) return;

                var selectedPrograms = FilteredProgramsCollection.Where(p => p.IsSelected).ToList();

                if (selectedPrograms.Count == 0)
                {
                    MessageBox.Show("Nenhum programa selecionado para remoção.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Apps com scan de resíduos ainda em andamento (desinstalação individual
                // anterior) NÃO podem ser re-desinstalados: o scan em background já vai
                // abrir o review quando terminar. Remove da seleção com aviso.
                var busy = selectedPrograms.Where(p => _scanningPrograms.Contains(p.DisplayName)).ToList();
                if (busy.Count > 0)
                {
                    foreach (var p in busy) p.IsSelected = false;
                    selectedPrograms = selectedPrograms.Where(p => !_scanningPrograms.Contains(p.DisplayName)).ToList();
                    MessageBox.Show($"{(busy.Count == 1 ? "O programa" : "Os programas")} a seguir está(ao) com scan de resíduos em andamento e foi(foram) ignorado(s):\n\n" +
                        string.Join("\n", busy.Select(p => $"  • {p.DisplayName}")) +
                        "\n\nO review abrirá automaticamente quando o scan terminar.",
                        "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                    if (selectedPrograms.Count == 0)
                        return;
                }

                string programNames = string.Join("\n", selectedPrograms.Select(p => p.DisplayName));
                if (!await ShowConfirmAsync(
                    $"Remover {selectedPrograms.Count} programa(s) selecionado(s)?\n\n{programNames}\n\nOs resíduos ficarão na aba \"Resíduos\" para limpeza posterior.",
                    "Remover Apps"))
                {
                    return;
                }
                {
                    int total = selectedPrograms.Count;
                    var succeeded = new List<ProgramViewModel>();
                    var failed = new List<(ProgramViewModel Program, string Error, DeepUninstaller.UninstallResult Result)>();

                    ShowProgramsLoading();

                    IProgress<string> batchProgress = new Progress<string>(msg =>
                    {
                        if (ProgramsLoadingPanel != null)
                            ProgramsLoadingPanel.Progress = msg;
                    });

                    // SEQUENCIAL: desinstaladores GUI/UAC nunca devem rodar em paralelo
                    // (2 janelas + 2 prompts UAC sobrepostos confundem e podem ser
                    // cancelados um de cada vez). Falha de UM app nunca aborta os outros:
                    // try/catch por app, resultado anotado e fluxo continua.
                    int idx = 0;
                    foreach (var program in selectedPrograms)
                    {
                        idx++;
                        batchProgress.Report($"[{idx}/{total}] {program.DisplayName} — Removendo...");

                        DeepUninstaller.UninstallResult result;
                        string? error = null;
                        try
                        {
                            result = await Task.Run(() => DeepUninstaller.DeepUninstallProgram(
                                program.DisplayName, program.UninstallString,
                                program.InstallLocation, program.Publisher, program.DisplayIcon, false, batchProgress, captureBaseline: true,
                                quietUninstallString: program.QuietUninstallString, preferSilent: false));
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError($"RemovePrograms:{program.DisplayName}", ex.ToString());
                            error = ex.Message;
                            result = new DeepUninstaller.UninstallResult();
                        }

                        if (result.UninstallSuccess && (result.LeftoverFiles.Count > 0 || result.LeftoverRegistry.Count > 0 || result.HeuristicFiles.Count > 0 || result.HeuristicRegistry.Count > 0))
                        {
                            LeftoverJunkManager.Add(new LeftoverJunkEntry
                            {
                                AppName = program.DisplayName,
                                InstallLocation = program.InstallLocation,
                                Date = DateTime.Now,
                                LeftoverFiles = result.LeftoverFiles,
                                LeftoverRegistry = result.LeftoverRegistry,
                                HeuristicFiles = result.HeuristicFiles,
                                HeuristicRegistry = result.HeuristicRegistry,
                                BaselineFileCount = result.BaselineFileCount,
                                BaselineRegistryCount = result.BaselineRegistryCount
                            });
                        }

                        if (result.UninstallSuccess)
                        {
                            succeeded.Add(program);
                        }
                        else
                        {
                            failed.Add((program, error ?? (result.Errors.Count > 0 ? string.Join(" | ", result.Errors) : "exit code não indica sucesso"), result));
                        }
                    }

                    foreach (var program in succeeded)
                    {
                        FilteredProgramsCollection?.Remove(program);
                        ProgramsCollection?.Remove(program);
                    }

                    int successCount = succeeded.Count;
                    int failCount = failed.Count;

                    string message = $"Remoção concluída:\n\n✅ {successCount} programa(s) removidos";
                    if (failCount > 0)
                    {
                        message += $"\n⚠️ {failCount} falharam:\n" +
                                   string.Join("\n", failed.Select(f => $"  • {f.Program.DisplayName} — {f.Error}"));
                        message += "\n\nOs que falharam permanecem na lista para nova tentativa.";
                    }
                    message += "\n\nOs resíduos podem ser limpos na aba \"Resíduos\".";

                    MessageBox.Show(message, "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);

                    // Para cada programa que FALHOU, abre a janela de pós-falha listando
                    // o que o kit achou com 100% de certeza (pastas + registro) para o
                    // utilizador limpar manualmente (Lixeira + backup).
                    foreach (var f in failed)
                    {
                        ShowFailedUninstallWindow(f.Program, f.Result);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRemoveProgramsSelected_Click", ex.Message);
            }
            finally
            {
                HideProgramsLoading();
                _isAppOperation = false;
            }
        }

        private async void BtnRefreshPrograms_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                LoadPrograms();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRefreshPrograms_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        #endregion

        #region PORTABLE APPS (directory-detected)

        // Overlay de escopo do scan (dentro da pagina, mesmo padrao do
        // ConfirmOverlay): null = usuario cancelou.
        private TaskCompletionSource<(bool IncludeProfile, string[] Roots)?>? _portableScopeTcs;
        private readonly List<(System.Windows.Controls.CheckBox Box, bool IsSystem, string Root)> _portableScopeItems = new();
        private int _portableScopeSysIndex = -1;

        private Task<(bool IncludeProfile, string[] Roots)?> ShowPortableScopeAsync()
        {
            _portableScopeTcs = new TaskCompletionSource<(bool, string[])?>(TaskCreationOptions.RunContinuationsAsynchronously);
            PortableScopeDrivePanels.Children.Clear();
            _portableScopeItems.Clear();
            _portableScopeSysIndex = -1;

            string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                string root = d.RootDirectory.FullName;
                bool isSys = root.TrimEnd('\\').Equals(sys, StringComparison.OrdinalIgnoreCase);
                var cb = new System.Windows.Controls.CheckBox
                {
                    // Padrão conservador: apenas o volume do Windows (normalmente
                    // C:) fica selecionado. Outros discos são opcionais e o usuário
                    // pode marcá-los individualmente ou usar "Todos os discos".
                    IsChecked = isSys,
                    Margin = new Thickness(0, 5, 0, 5),
                    FontSize = 13,
                    Foreground = System.Windows.Media.Brushes.White,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Content = isSys
                        ? $"{root} — Perfil do usuário (Desktop, Downloads, Documentos, AppData)"
                        : $"{root} — raiz do disco",
                };
                if (isSys) _portableScopeSysIndex = _portableScopeItems.Count;
                PortableScopeDrivePanels.Children.Add(cb);
                _portableScopeItems.Add((cb, isSys, root));
            }

            PortableScopeOverlay.Visibility = Visibility.Visible;
            return _portableScopeTcs.Task;
        }

        private void PortableScopeSetAll(bool onlySystem)
        {
            for (int i = 0; i < _portableScopeItems.Count; i++)
                _portableScopeItems[i].Box.IsChecked = onlySystem ? i == _portableScopeSysIndex : true;
        }

        private void BtnScopeOnlyC_Click(object sender, RoutedEventArgs e) => PortableScopeSetAll(true);
        private void BtnScopeAll_Click(object sender, RoutedEventArgs e) => PortableScopeSetAll(false);

        private void BtnScopeCancel_Click(object sender, RoutedEventArgs e)
        {
            PortableScopeOverlay.Visibility = Visibility.Collapsed;
            _portableScopeTcs?.TrySetResult(null);
        }

        private void BtnScopeScan_Click(object sender, RoutedEventArgs e)
        {
            bool includeProfile = _portableScopeSysIndex >= 0 &&
                _portableScopeItems[_portableScopeSysIndex].Box.IsChecked == true;
            var roots = new List<string>();
            foreach (var it in _portableScopeItems)
            {
                if (!it.IsSystem && it.Box.IsChecked == true)
                    roots.Add(it.Root);
            }
            PortableScopeOverlay.Visibility = Visibility.Collapsed;
            _portableScopeTcs?.TrySetResult((includeProfile, roots.ToArray()));
        }

        private async void LoadPortableApps()
        {
            if (_portableLoadInProgress) return;
            _portableLoadInProgress = true;
            int generation = _lifecycleGeneration;
            CancellationTokenSource? loadCts = null;
            try
            {
                // O seletor aparece apenas enquanto ainda nao existe resultado
                // valido. Alternar abas internas preserva o scan concluido.
                var scope = await ShowPortableScopeAsync();
                if (generation != _lifecycleGeneration || !IsLoaded) return;
                if (scope == null) return;

                _portableScanCompleted = false;

                if (PortableLoadingPanel != null)
                {
                    PortableLoadingPanel.Message = "Analisando aplicativos port\u00e1teis";
                    PortableLoadingPanel.Subtitle = "Lendo o \u00edndice NTFS e identificando pastas com execut\u00e1veis";
                    PortableLoadingPanel.Progress = "Preparando a leitura dos volumes...";
                    PortableLoadingPanel.Visibility = Visibility.Visible;
                }
                if (PortableList != null) PortableList.ItemsSource = null;

                var previousCts = _portableCts;
                loadCts = new CancellationTokenSource();
                _portableCts = loadCts;
                previousCts?.Cancel();
                var token = loadCts.Token;
        var apps = await Task.Run(() => PortableAppScanner.Scan((done, total) =>
        {
            // InvokeAsync (NAO Invoke): este callback vem de varias threads do pool
            // (o Core usa Parallel.ForEach). O Invoke e BLOQUEANTE — cada thread ficaria
            // presa esperando a fila do Dispatcher. InvokeAsync so enfileira.
            Dispatcher.InvokeAsync(() =>
            {
                if (generation == _lifecycleGeneration && IsLoaded && PortableLoadingPanel != null)
                    PortableLoadingPanel.Progress = $"Varrendo pastas... {done}/{total}";
            });
        }, token, status: msg =>
        {
            // Fases do scan MFT (volume, % de registros, índice, candidatos).
            // Vem do Core já com throttle; InvokeAsync so enfileira.
            Dispatcher.InvokeAsync(() =>
            {
                if (generation == _lifecycleGeneration && IsLoaded && PortableLoadingPanel != null)
                    PortableLoadingPanel.Progress = msg;
            });
        }, scope.Value.IncludeProfile, scope.Value.Roots), token);

                token.ThrowIfCancellationRequested();
                if (generation != _lifecycleGeneration || !IsLoaded) return;

                // Marca a deteccao como concluida antes da extracao dos icones:
                // icones sao enriquecimento visual e nao devem provocar outro scan.
                _portableScanCompleted = true;

                PortableCollection = new ObservableCollection<PortableDetectedViewModel>(
                    apps.Select(a => new PortableDetectedViewModel(a)));

                if (PortableIconProgressText != null)
                    PortableIconProgressText.Text = $"Detectados: {PortableCollection.Count}";

                RefreshPortableView();

                // Load icons for portable apps asynchronously
                if (PortableCollection.Count > 0)
                {
                    // Snapshot na UI e executar a extração em worker: o método usa
                    // I/O de arquivos e leitura de ícones antes do primeiro await.
                    var collectionSnapshot = PortableCollection.ToList();
                    await Task.Run(() => LoadPortableIconsAsync(collectionSnapshot, token, generation), token);
                }
            }
            catch (OperationCanceledException)
            {
                // Scan cancelado pelo usuario (Refresh clicado) — silencioso
            }
            catch (Exception ex)
            {
                Logger.LogError("LoadPortableApps", ex.Message);
                if (generation == _lifecycleGeneration && IsLoaded)
                    MessageBox.Show($"Erro ao detectar apps portáteis: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (loadCts != null)
                {
                    if (ReferenceEquals(_portableCts, loadCts)) _portableCts = null;
                    loadCts.Dispose();
                }
                if (generation == _lifecycleGeneration && IsLoaded && PortableLoadingPanel != null)
                    PortableLoadingPanel.Visibility = Visibility.Collapsed;
                _portableLoadInProgress = false;

                // Se a pagina foi descarregada e reutilizada enquanto o seletor
                // antigo ainda aguardava resposta, Loaded pode ter ocorrido antes
                // deste finally. Nesse caso, retome uma unica vez agora que a
                // tentativa antiga liberou o estado de carregamento.
                if (generation != _lifecycleGeneration && IsLoaded &&
                    MainTabs.SelectedItem is TabItem selectedTab &&
                    selectedTab.Header?.ToString()?.Contains("Portáteis", StringComparison.OrdinalIgnoreCase) == true &&
                    !_portableScanCompleted)
                {
                    Dispatcher.BeginInvoke(new Action(LoadPortableApps), DispatcherPriority.Loaded);
                }
            }
        }

        private async Task LoadPortableIconsAsync(
            IReadOnlyList<PortableDetectedViewModel> collection,
            CancellationToken token,
            int generation)
        {
            if (generation != _lifecycleGeneration || token.IsCancellationRequested) return;

            int totalIcons = collection.Count;
            var items = collection
                .Where(p => p.Icon == null && !string.IsNullOrEmpty(p.MainExecutable))
                .ToList();

            if (items.Count == 0) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (generation == _lifecycleGeneration && IsLoaded && PortableIconProgressText != null)
                    PortableIconProgressText.Text = $"Ícones: 0/{items.Count}";
            });

            using var semaphore = new System.Threading.SemaphoreSlim(5, 5);
            var tasks = items.Select(async app =>
            {
                await semaphore.WaitAsync(token);
                try
                {
                    if (token.IsCancellationRequested) return;
                    string? iconPath = null;
                    try
                    {
                        if (!string.IsNullOrEmpty(app.MainExecutable) && File.Exists(app.MainExecutable))
                            iconPath = app.MainExecutable;
                        else if (!string.IsNullOrEmpty(app.FolderPath))
                        {
                            // Try to find .exe in the folder
                            var exes = Directory.GetFiles(app.FolderPath, "*.exe", SearchOption.TopDirectoryOnly);
                            if (exes.Length > 0) iconPath = exes[0];
                        }
                    }
                    catch { }

                    var icon = !string.IsNullOrEmpty(iconPath) ? ProgramIconHelper.GetIconFromFile(iconPath) : null;

                    if (icon != null && !token.IsCancellationRequested)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (generation != _lifecycleGeneration || !IsLoaded) return;
                            app.Icon = icon;
                            if (PortableIconProgressText != null)
                            {
                                int loaded = collection.Count(p => p.Icon != null);
                                PortableIconProgressText.Text = $"Ícones: {loaded}/{items.Count}";
                            }
                        }, System.Windows.Threading.DispatcherPriority.Background);
                    }
                }
                finally { semaphore.Release(); }
            });

            await Task.WhenAll(tasks);
            token.ThrowIfCancellationRequested();

            await Dispatcher.InvokeAsync(() =>
            {
                if (generation != _lifecycleGeneration || !IsLoaded) return;
                if (PortableList != null) PortableList.Items.Refresh();
                if (PortableIconProgressText != null)
                    PortableIconProgressText.Text = "Ícones carregados!";
            });
        }

        private async void BtnPortableRemove_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                if (sender is Button btn && btn.Tag is PortableDetectedViewModel app)
                {
                    if (!await ShowConfirmAsync(
                        $"Deletar {app.Name}?\n\n" +
                        $"Pasta: {app.FolderPath}\n" +
                        $"Tamanho: {app.TotalSizeFormatted}\n\n" +
                        $"A pasta irá para a Lixeira (poderá ser restaurada).",
                        "Deletar App Portátil"))
                    {
                        return;
                    }

                    var (success, message) = await Task.Run(() => PortableAppScanner.DeletePortableApp(
                        new PortableAppEntry
                        {
                            Name = app.Name,
                            FolderPath = app.FolderPath,
                            MainExecutable = app.MainExecutable,
                            TotalSizeBytes = app.TotalSizeBytes
                        }));

                    if (success)
                    {
                        FilteredPortableCollection?.Remove(app);
                        PortableCollection?.Remove(app);
                        if (PortableIconProgressText != null && PortableCollection != null)
                            PortableIconProgressText.Text = $"Detectados: {PortableCollection.Count}";
                        MessageBox.Show($"✅ {app.Name} removido com sucesso!", "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        MessageBox.Show($"⚠️ {message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnPortableRemove_Click", ex.ToString());
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private async void BtnRefreshPortable_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                LoadPortableApps();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnRefreshPortable_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private void CmbPortableSort_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (CmbPortableSort?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _portableSort = tag;
            RefreshPortableView();
        }

        private void RefreshPortableView()
        {
            if (PortableCollection == null) return;

            string searchText = TxtSearchPortable?.Text?.Trim().ToLowerInvariant() ?? "";
            IEnumerable<PortableDetectedViewModel> query = PortableCollection;
            if (!string.IsNullOrWhiteSpace(searchText))
            {
                query = query.Where(p =>
                    (p.Name?.ToLowerInvariant().Contains(searchText) ?? false) ||
                    (p.FolderPath?.ToLowerInvariant().Contains(searchText) ?? false));
            }

            query = _portableSort switch
            {
                "NameAsc" => query.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
                "NameDesc" => query.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase),
                "SizeDesc" => query.OrderByDescending(p => p.TotalSizeBytes),
                "SizeAsc" => query.OrderBy(p => p.TotalSizeBytes),
                "DateDesc" => query.OrderByDescending(p => p.LastModified),
                "DateAsc" => query.OrderBy(p => p.LastModified),
                // "Default": mantem a ordem do scan (confianca desc, tamanho desc).
                _ => query,
            };

            // Preserva a selecao do usuario ao recriar a colecao filtrada.
            HashSet<string>? selected = FilteredPortableCollection?
                .Where(p => p.IsSelected)
                .Select(p => p.FolderPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var filtered = query.ToList();
            FilteredPortableCollection = new ObservableCollection<PortableDetectedViewModel>(filtered);
            if (selected != null && selected.Count > 0)
            {
                foreach (var p in FilteredPortableCollection.Where(p => selected.Contains(p.FolderPath)))
                    p.IsSelected = true;
            }
            if (PortableList != null) PortableList.ItemsSource = FilteredPortableCollection;
            if (TxtPortableCount != null)
                TxtPortableCount.Text = filtered.Count + (filtered.Count == 1 ? " app" : " apps");
        }

        private void TxtSearchPortable_TextChanged(object sender, TextChangedEventArgs e)
            => RefreshPortableView();

        #endregion

        #region JUNK (leftover persistence with detailed selection)

        private void RefreshJunkList()
        {
            if (_junkItems == null) return;

            var visibleItems = GetVisibleJunkItems();
            // Trocar ItemsSource diretamente evita desmontar e recriar todos os
            // cards/controles filhos em cada filtro ou refresh.
            JunkItemsList.ItemsSource = visibleItems;

            bool hasItems = _junkItems.Count > 0;
            if (JunkSection != null) JunkSection.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            if (JunkEmptySection != null) JunkEmptySection.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            if (TxtMaxCleanupInfo != null)
                TxtMaxCleanupInfo.Text = hasItems
                    ? $"{visibleItems.Count} de {_junkItems.Count} app(s) • {_junkItems.Sum(j => j.Files.Count)} arquivo(s) • {_junkItems.Sum(j => j.Registry.Count)} chave(s)/valor(es)"
                    : "Nenhum resíduo pendente";
            UpdateJunkCleanCount();
        }

        private List<LeftoverJunkItem> GetVisibleJunkItems()
        {
            if (_junkItems == null) return new List<LeftoverJunkItem>();
            string query = TxtSearchJunk?.Text?.Trim() ?? "";
            return string.IsNullOrWhiteSpace(query)
                ? _junkItems.ToList()
                : _junkItems.Where(j => j.AppName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || j.Files.Any(f => f.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                    || j.Registry.Any(r => r.Path.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        private void TxtSearchJunk_TextChanged(object sender, TextChangedEventArgs e) => RefreshJunkList();

        private async void BtnJunkOpenLocation_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not JunkDetailItem item) return;
            try
            {
                if (item.IsFile)
                {
                    if (Directory.Exists(item.Path))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Path}\"") { UseShellExecute = true });
                    else if (File.Exists(item.Path))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
                    else
                        MessageBox.Show("Este caminho não existe mais. Atualize a lista de resíduos.", "Localização indisponível", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                bool copied = await TrySetClipboardTextAsync(item.DisplayPath);
                Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
                if (TxtMaxCleanupStatus != null)
                    TxtMaxCleanupStatus.Text = copied
                        ? "Caminho do Registro copiado. O Editor do Registro foi aberto."
                        : "O Editor do Registro foi aberto, mas a área de transferência estava ocupada. Copie o caminho manualmente: " + item.DisplayPath;
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnJunkOpenLocation_Click", ex.Message);
                MessageBox.Show($"Não foi possível abrir a localização.\n\n{ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static Task<bool> TrySetClipboardTextAsync(string text)
        {
            // Clipboard.SetText pode bloquear a thread WPF enquanto outro processo
            // mantém o clipboard aberto. Tenta em uma STA descartável, com backoff.
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        try
                        {
                            Clipboard.SetText(text);
                            completion.TrySetResult(true);
                            return;
                        }
                        catch (COMException ex) when (unchecked((uint)ex.HResult) == 0x800401D0)
                        {
                            if (attempt == 5) break;
                            Thread.Sleep(100 + attempt * 100);
                        }
                    }
                    completion.TrySetResult(false);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            })
            {
                IsBackground = true,
                Name = "KitLugia-Clipboard-STA"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }

        private void PersistJunkItems()
        {
            if (_junkItems == null) return;
            LeftoverJunkManager.Save(_junkItems.Select(j => new LeftoverJunkEntry
            {
                AppName = j.AppName,
                InstallLocation = j.InstallLocation,
                Date = j.Date,
                LeftoverFiles = j.Files.Where(f => !f.IsHeuristic).Select(f => f.Path).ToList(),
                LeftoverRegistry = j.Registry.Where(r => !r.IsHeuristic).Select(r => r.Path).ToList(),
                HeuristicFiles = j.Files.Where(f => f.IsHeuristic).Select(f => f.Path).ToList(),
                HeuristicRegistry = j.Registry.Where(r => r.IsHeuristic).Select(r => r.Path).ToList(),
                BaselineFileCount = j.BaselineFileCount,
                BaselineRegistryCount = j.BaselineRegistryCount
            }).ToList());
        }

        private void UpdateJunkCleanCount()
        {
            if (_junkItems == null || BtnMaxClean == null) return;
            int totalSelected = GetVisibleJunkItems().Sum(j => j.SelectedCount);
            BtnMaxClean.Content = totalSelected > 0
                ? $"\U0001F5D1 Limpar Selecionados ({totalSelected})"
                : "\U0001F5D1 Limpar Selecionados (0)";
            BtnMaxClean.IsEnabled = totalSelected > 0;
        }

        private bool _junkLoading;

        private async void LoadJunkItems()
        {
            if (_junkLoading) return;
            _junkLoading = true;
            int generation = _lifecycleGeneration;
            if (TxtMaxCleanupInfo != null) TxtMaxCleanupInfo.Text = "Carregando...";
            try
            {
                // JSON, montagem dos detalhes e classificação de segurança não
                // precisam ocupar a thread WPF. Só a publicação da lista fica na UI.
                var items = await Task.Run(() =>
                {
                    var loaded = new List<LeftoverJunkItem>();
                    var entries = LeftoverJunkManager.Load();
                    // Um app pode ter sido reinstalado depois de gerar um registro
                    // de resíduos. Nunca ofereça para apagar arquivos/chaves que
                    // agora pertencem a uma instalação ativa (caso DDU encontrado
                    // na auditoria de 04/12).
                    var installedPrograms = RegistryProgramFactory.GetInstalledPrograms();
                    var installedNames = installedPrograms
                        .Select(p => p.DisplayName)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var installedLocations = installedPrograms
                        .Select(p => NormalizeInstallPath(p.InstallLocation))
                        .Where(p => p.Length > 0)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in entries)
                    {
                        string entryLocation = NormalizeInstallPath(e.InstallLocation);
                        bool currentlyInstalled = installedNames.Contains(e.AppName) ||
                            (entryLocation.Length > 0 && installedLocations.Contains(entryLocation));
                        var item = new LeftoverJunkItem
                        {
                            AppName = e.AppName,
                            InstallLocation = e.InstallLocation,
                            Date = e.Date,
                            IsCurrentlyInstalled = currentlyInstalled,
                            BaselineFileCount = e.BaselineFileCount,
                            BaselineRegistryCount = e.BaselineRegistryCount,
                            Files = e.LeftoverFiles.Select(f => new JunkDetailItem
                            {
                                Path = f,
                                IsFile = true,
                                CanDelete = true,
                                Safety = CleanupSafety.Moderate,
                                IsSelected = true
                            }).ToList(),
                            Registry = e.LeftoverRegistry.Select(r => new JunkDetailItem
                            {
                                Path = r,
                                IsFile = false,
                                CanDelete = true,
                                Safety = CleanupSafety.Moderate,
                                IsSelected = true
                            }).ToList()
                        };
                        // Heuristic items são pós-scan e permanecem desmarcados.
                        foreach (var hf in e.HeuristicFiles)
                        {
                            item.Files.Add(new JunkDetailItem
                            {
                                Path = hf, IsFile = true, CanDelete = true,
                                Safety = CleanupSafety.Moderate, IsSelected = false,
                                IsHeuristic = true
                            });
                        }
                        foreach (var hr in e.HeuristicRegistry)
                        {
                            item.Registry.Add(new JunkDetailItem
                            {
                                Path = hr, IsFile = false, CanDelete = true,
                                Safety = CleanupSafety.Moderate, IsSelected = false,
                                IsHeuristic = true
                            });
                        }
                        ReclassifyJunkItem(item);
                        if (currentlyInstalled)
                        {
                            foreach (var detail in item.Files.Concat(item.Registry))
                            {
                                detail.CanDelete = false;
                                detail.Safety = CleanupSafety.Uncertain;
                                detail.IsSelected = false;
                            }
                        }
                        loaded.Add(item);
                    }
                    return loaded;
                });

                if (generation != _lifecycleGeneration || !IsLoaded)
                {
                    _junkLoaded = false;
                    return;
                }
                _junkItems = items;
                RefreshJunkList();
            }
            catch (Exception ex)
            {
                Logger.LogError("LoadJunkItems", ex.Message);
                if (TxtMaxCleanupInfo != null) TxtMaxCleanupInfo.Text = $"Erro: {ex.Message}";
                _junkLoaded = false;
            }
            finally
            {
                _junkLoading = false;
            }
        }

        private static string NormalizeInstallPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/'); }
            catch { return ""; }
        }

        private static void ReclassifyJunkItem(LeftoverJunkItem item)
        {
            foreach (var f in item.Files)
            {
                f.Safety = DeepUninstaller.ClassifyFileSafety(item.AppName, item.InstallLocation, f.Path);
                // Pastas-pai do fornecedor podem conter dados de vários produtos
                // (ex.: Roaming\Rizonesoft com Chromin, Edgemin e Firemin). Mesmo
                // que o caminho esteja em Roaming, não permita apagar o contêiner
                // inteiro como se fosse exclusivo do app desinstalado.
                if (Directory.Exists(f.Path) && IsSharedAppDataContainer(item.AppName, f.Path))
                    f.Safety = CleanupSafety.Uncertain;
                f.CanDelete = f.Safety != CleanupSafety.Uncertain;
                f.IsSelected = !f.IsHeuristic && f.Safety == CleanupSafety.Safe
                    && DeepUninstallSettings.SelectLeftoversByDefault;
            }

            foreach (var r in item.Registry)
            {
                r.Safety = DeepUninstaller.ClassifyRegistrySafety(item.AppName, item.InstallLocation, r.Path);
                r.CanDelete = r.Safety != CleanupSafety.Uncertain;
                r.IsSelected = !r.IsHeuristic && r.Safety == CleanupSafety.Safe
                    && DeepUninstallSettings.SelectLeftoversByDefault;
            }
        }

        private static bool IsSharedAppDataContainer(string appName, string path)
        {
            try
            {
                string leaf = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (leaf.Length > 0 && (leaf.Contains(appName, StringComparison.OrdinalIgnoreCase) ||
                    appName.Contains(leaf, StringComparison.OrdinalIgnoreCase)))
                    return false;

                // Basta confirmar dois diretórios filhos: o caminho é um
                // contêiner compartilhado, não um resíduo exclusivo.
                return Directory.EnumerateDirectories(path).Take(2).Count() >= 2;
            }
            catch { return false; }
        }

        private void JunkCardHeader_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is LeftoverJunkItem item)
                item.IsExpanded = !item.IsExpanded;
        }

        private void BtnMaxSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (_junkItems == null) return;
            var visibleItems = GetVisibleJunkItems();
            bool anyUnselected = visibleItems.Any(j => j.SelectedCount < j.TotalSelectableCount);
            foreach (var item in visibleItems)
            {
                foreach (var f in item.Files) { if (f.CanDelete) f.IsSelected = anyUnselected; }
                foreach (var r in item.Registry) { if (r.CanDelete) r.IsSelected = anyUnselected; }
            }
            RefreshJunkList();
        }

        private async void BtnMaxClean_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation || _junkItems == null) return;
            _isAppOperation = true;
            try
            {
                var visibleItems = GetVisibleJunkItems();
                var toDeleteFiles = visibleItems
                    .SelectMany(j => j.Files.Where(f => f.IsSelected && f.CanDelete))
                    .Select(f => f.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var toDeleteReg = visibleItems
                    .SelectMany(j => j.Registry.Where(r => r.IsSelected && r.CanDelete))
                    .Select(r => r.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int total = toDeleteFiles.Count + toDeleteReg.Count;
                if (total == 0) return;

                if (!await ShowConfirmAsync(
                    $"Limpar {total} item(ns) de resíduos?\n\n" +
                    $"{toDeleteFiles.Count} arquivo(s) → Lixeira (recuperável)\n" +
                    $"{toDeleteReg.Count} registro(s) → backup .reg + remoção permanente",
                    "Limpar Resíduos"))
                    return;

                if (TxtMaxCleanupStatus != null) TxtMaxCleanupStatus.Text = "Limpando...";

                var result = new DeepUninstaller.UninstallResult();
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                // A limpeza em lote cobre varios apps, entao o nome vai resumido
                // em vez de vazio — o historico mostrava "(sem nome)" e ficava
                // impossivel saber o que tinha sido limpo.
                var nomes = visibleItems
                    .Select(j => j.AppName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string rotuloLote = nomes.Count switch
                {
                    0 => "Resíduos (limpeza em lote)",
                    1 => nomes[0],
                    _ => $"{nomes.Count} aplicativos (limpeza em lote)",
                };

                await Task.Run(() => DeepUninstaller.PerformCleanup(toDeleteFiles, toDeleteReg, result, displayName: rotuloLote, ct: cleanupCts.Token, forceToRecycleBin: true));

                // Remove deleted paths from junk entries and persist
                for (int i = _junkItems.Count - 1; i >= 0; i--)
                {
                    var item = _junkItems[i];
                    item.Files.RemoveAll(f => toDeleteFiles.Contains(f.Path, StringComparer.OrdinalIgnoreCase)
                        && f.CanDelete && !File.Exists(f.Path) && !Directory.Exists(f.Path));
                    item.Registry.RemoveAll(r => toDeleteReg.Contains(r.Path, StringComparer.OrdinalIgnoreCase)
                        && r.CanDelete && !DeepUninstaller.RegistryItemStillExists(r.Path));

                    if (item.Files.Count == 0 && item.Registry.Count == 0)
                        _junkItems.RemoveAt(i);
                }

                // Persist updated junk list (only items with remaining leftovers)
                PersistJunkItems();

                RefreshJunkList();

                if (TxtMaxCleanupStatus != null)
                    TxtMaxCleanupStatus.Text = $"{result.FilesDeleted + result.RegistryDeleted} item(ns) limpos";

                if (result.Errors.Count > 0 || result.DeleteErrors.Count > 0 || result.FilesKept.Count > 0)
                    MessageBox.Show($"Erros ao limpar:\n{string.Join("\n", result.Errors.Take(5))}",
                        "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show($"{total} item(ns) limpos com sucesso.",
                        "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnMaxClean_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private void BtnMaxRefresh_Click(object sender, RoutedEventArgs e)
        {
            LoadJunkItems();
        }

        private async void BtnJunkClean_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LeftoverJunkItem item && _junkItems != null)
            {
                int index = _junkItems.IndexOf(item);
                if (index < 0) return;

                try
                {
                    btn.IsEnabled = false;
                    btn.Content = "⏳";

                    var selectedFiles = item.Files.Where(f => f.IsSelected && f.CanDelete).Select(f => f.Path).ToList();
                    var selectedReg = item.Registry.Where(r => r.IsSelected && r.CanDelete).Select(r => r.Path).ToList();

                    if (selectedFiles.Count == 0 && selectedReg.Count == 0) return;

                    var result = new DeepUninstaller.UninstallResult();
                    using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    IProgress<string> junkProgress = new Progress<string>(msg =>
                    {
                        if (BloatwareLoadingPanel != null)
                            BloatwareLoadingPanel.Progress = msg;
                    });
                    await Task.Run(() => DeepUninstaller.PerformCleanup(selectedFiles, selectedReg, result, displayName: item.AppName, ct: cleanupCts.Token, progress: junkProgress, forceToRecycleBin: true));

                    // Remove from the UI only after verifying the item really disappeared.
                    // Cancelled Recycle Bin operations, backup failures and ACL errors remain
                    // visible so the user can retry or inspect them.
                    item.Files.RemoveAll(f => selectedFiles.Contains(f.Path, StringComparer.OrdinalIgnoreCase)
                        && !File.Exists(f.Path) && !Directory.Exists(f.Path));
                    item.Registry.RemoveAll(r => selectedReg.Contains(r.Path, StringComparer.OrdinalIgnoreCase)
                        && !DeepUninstaller.RegistryItemStillExists(r.Path));

                    if (item.Files.Count == 0 && item.Registry.Count == 0)
                        _junkItems.RemoveAt(index);

                    // Persist
                    PersistJunkItems();

                    RefreshJunkList();

                    int removed = selectedFiles.Count + selectedReg.Count
                        - item.Files.Count(f => selectedFiles.Contains(f.Path, StringComparer.OrdinalIgnoreCase))
                        - item.Registry.Count(r => selectedReg.Contains(r.Path, StringComparer.OrdinalIgnoreCase));
                    MessageBox.Show($"{item.AppName}: {removed} item(ns) removido(s). Os itens que falharam ou foram cancelados continuam na lista.",
                        removed > 0 ? "Limpeza concluída" : "Nenhum item removido", MessageBoxButton.OK,
                        removed > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
                }
                catch (Exception ex)
                {
                    Logger.LogError("BtnJunkClean_Click", ex.Message);
                }
                finally
                {
                    btn.IsEnabled = true;
                    btn.Content = "\U0001F5D1 Limpar";
                }
            }
        }

        private void BtnJunkDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LeftoverJunkItem item && _junkItems != null)
            {
                int index = _junkItems.IndexOf(item);
                if (index < 0) return;

                _junkItems.RemoveAt(index);
                LeftoverJunkManager.RemoveAt(index);
                RefreshJunkList();
            }
        }

        private void BtnJunkSelectAllFiles_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LeftoverJunkItem item)
            {
                bool anyUnselected = item.Files.Any(f => f.CanDelete && !f.IsSelected);
                foreach (var f in item.Files)
                    if (f.CanDelete) f.IsSelected = anyUnselected;
                RefreshJunkList();
            }
        }

        private void BtnJunkSelectAllReg_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LeftoverJunkItem item)
            {
                bool anyUnselected = item.Registry.Any(r => r.CanDelete && !r.IsSelected);
                foreach (var r in item.Registry)
                    if (r.CanDelete) r.IsSelected = anyUnselected;
                RefreshJunkList();
            }
        }

        #endregion

        // ── Inline Review Panel (flat list — no ObservableCollection) ─

        private static List<AppCleanupItem> BuildFileItems(IEnumerable<string> paths, IEnumerable<ScanEntry>? classified = null)
        {
            var safetyMap = classified?.ToDictionary(e => e.Path, e => e.Safety, StringComparer.OrdinalIgnoreCase) ?? new();
            var items = new List<AppCleanupItem>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fullPath in paths)
            {
                if (string.IsNullOrEmpty(fullPath)) continue;
                string normalized = fullPath.TrimEnd('\\', '/');
                var parts = normalized.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    bool isLast = i == parts.Length - 1;
                    string part = parts[i];
                    string itemPath = string.Join("\\", parts.Take(i + 1));
                    if (seen.Add(itemPath)) // Add returns false if already present — O(1)
                    {
                        bool isNavigational = !isLast && !safetyMap.ContainsKey(itemPath);
                        items.Add(new AppCleanupItem
                        {
                            DisplayPath = part,
                            FullPath = itemPath,
                            IconChar = isLast ? "\uD83D\uDCC4" : "\uD83D\uDCC1",
                            Depth = i,
                            IsFolder = !isLast,
                            IsNavigational = isNavigational,
                            SafetyLevel = safetyMap.TryGetValue(itemPath, out var s) ? s : CleanupSafety.Moderate
                        });
                    }
                }
            }
            foreach (var item in items)
                if (item.IsNavigational || item.SafetyLevel == CleanupSafety.Uncertain
                    || !KitLugia.Core.DeepUninstallSettings.SelectLeftoversByDefault)
                    item.IsSelected = false;
            return items;
        }

        private static List<AppCleanupItem> BuildRegistryItems(IEnumerable<string> paths, IEnumerable<ScanEntry>? classified = null)
        {
            var safetyMap = classified?.ToDictionary(e => e.Path, e => e.Safety, StringComparer.OrdinalIgnoreCase) ?? new();
            var items = new List<AppCleanupItem>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var regPath in paths)
            {
                if (string.IsNullOrEmpty(regPath)) continue;
                string normalized = regPath.TrimEnd('\\', '/');
                var parts = normalized.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                int n = parts.Length;
                // Keep only: first part (hive), second-to-last, and last — skip deep intermediate paths
                var keep = new List<int> { 0 };
                if (n > 3) keep.Add(n - 2);
                else if (n == 3) keep.Add(1);
                if (n >= 2) keep.Add(n - 1);
                keep = keep.Distinct().OrderBy(i => i).ToList();
                for (int ki = 0; ki < keep.Count; ki++)
                {
                    int i = keep[ki];
                    bool isLast = i == n - 1;
                    string part = parts[i];
                    // Condensed path for navigation items; leaf uses real full path for deletion
                    var keptParts = keep.Take(ki + 1).Select(idx => parts[idx]).ToArray();
                    string displayKey = string.Join("\\", keptParts);
                    if (seen.Add(displayKey)) // Add returns false if already present — O(1)
                    {
                        string realPathSoFar = string.Join("\\", parts.Take(i + 1));
                        bool isNavigational = !isLast && !safetyMap.ContainsKey(realPathSoFar);
                        items.Add(new AppCleanupItem
                        {
                            DisplayPath = part,
                            FullPath = isLast ? regPath : displayKey,
                            IconChar = isLast ? "\uD83D\uDCD1" : "\uD83D\uDDC2\uFE0F",
                            Depth = ki,
                            IsFolder = !isLast,
                            IsNavigational = isNavigational,
                            SafetyLevel = safetyMap.TryGetValue(realPathSoFar, out var s) ? s : CleanupSafety.Moderate
                        });
                    }
                }
            }
            foreach (var item in items)
                if (item.IsNavigational || item.SafetyLevel == CleanupSafety.Uncertain
                    || !KitLugia.Core.DeepUninstallSettings.SelectLeftoversByDefault)
                    item.IsSelected = false;
            return items;
        }

private void ShowReviewPanel(string appName, DeepUninstaller.UninstallResult scanResult, List<ScanEntry>? classifiedFiles = null, List<ScanEntry>? classifiedReg = null, string? installLocation = null)
        {
        _reviewResult = scanResult;
        _reviewFileItems = BuildFileItems(scanResult.LeftoverFiles, classifiedFiles);
            _reviewRegItems = BuildRegistryItems(scanResult.LeftoverRegistry, classifiedReg);
            _reviewFilesDeleted = 0;
            _reviewRegDeleted = 0;

            ReviewFileList.ItemsSource = null;
            ReviewFileList.ItemsSource = _reviewFileItems;
            ReviewRegList.ItemsSource = null;
            ReviewRegList.ItemsSource = _reviewRegItems;

            ReviewTitle.Text = $"Deep Cleanup — {appName}";
            ReviewSubtitle.Text = "Revise os resíduos encontrados após a desinstalação";

            // Diz o que ja foi feito SOZINHO. Sem isto o utilizador nao tem
            // como saber que o lixeira/workset levou com o resto — e ele foi
            // o unico que pediu para o lixo 100% confirmado sumir sem perguntar.
            if (_reviewAutoRemovidos > 0)
            {
                ReviewSubtitle.Text =
                    $"🧹 {_reviewAutoRemovidos} item(ns) 100% confirmados já foram limpos sozinhos "
                    + $"(limiar {AutoCleanup.LimiarAutomatico}/100). Abaixo só o que ainda tem dúvida.";
            }
            if (_reviewAutoMotivos.Count > 0)
            {
                ReviewInfoText.Text = "⚠️ Parte da limpeza automática não ficou resolvida:\n"
                    + string.Join("\n", _reviewAutoMotivos.Take(3));
            }

            ReviewInfoText.Text = scanResult.UninstallSuccess
                ? "Desinstalação concluída. Resíduos encontrados:"
                : "Desinstalação pode não ter sido totalmente bem-sucedida. Resíduos encontrados:";
            ReviewInfoCount.Text = $"{_reviewFileItems.Count} arquivo(s), {_reviewRegItems.Count} registro(s)";

            if (scanResult.DataFoldersCaptured.Count > 0)
                ReviewInfoText.Text += $"\nPasta(s) de dados capturadas (padrão ADCU/ADAU): {scanResult.DataFoldersCaptured.Count} (ex.: {scanResult.DataFoldersCaptured.FirstOrDefault()})";

            UpdateReviewCounts();
            NormalContent.Visibility = Visibility.Collapsed;
            ReviewPanel.Visibility = Visibility.Visible;
        }

        private void UpdateReviewCounts()
        {
            // Only leaf items (actual scan results) count — folders are visual context only
            int fSel = _reviewFileItems.Count(f => f.IsSelected && !f.IsFolder);
            int fDel = _reviewFileItems.Count(f => f.IsSelected && f.CanDelete && !f.IsFolder);
            int rSel = _reviewRegItems.Count(r => r.IsSelected && !r.IsFolder);
            int rDel = _reviewRegItems.Count(r => r.IsSelected && r.CanDelete && !r.IsFolder);

            ReviewFileCount.Text = $"{_reviewFileItems.Count} item(ns) — {fSel} sel. ({fDel} deletáveis)";
            ReviewRegCount.Text = $"{_reviewRegItems.Count} item(ns) — {rSel} sel. ({rDel} deletáveis)";

            BtnReviewDeleteFiles.Content = $"\U0001F5D1 Remover Selecionados ({fDel})";
            BtnReviewDeleteReg.Content = $"\U0001F5D1 Remover Selecionados ({rDel})";
            BtnReviewDeleteFiles.IsEnabled = fDel > 0;
            BtnReviewDeleteReg.IsEnabled = rDel > 0;
            BtnReviewRestore.IsEnabled = _reviewResult != null &&
                (_reviewResult.BackupFiles.Count > 0 || _reviewResult.BackupRegistryFiles.Count > 0);

            int totalDel = fDel + rDel;
            int totalInfo = (fSel - fDel) + (rSel - rDel);
            ReviewStatusText.Text = totalDel > 0
                ? $"{totalDel} item(ns) serão deletados" + (totalInfo > 0 ? $" | {totalInfo} informativo(s) ignorado(s)" : "")
                : totalInfo > 0
                    ? $"{totalInfo} informativo(s) — não podem ser deletados"
                    : "Nenhum item selecionado";
        }

        private async void BtnReviewDeleteFiles_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                var toDelete = _reviewFileItems.Where(f => f.IsSelected && f.CanDelete && !f.IsNavigational).ToList();
                var infoItems = _reviewFileItems.Where(f => f.IsSelected && !f.CanDelete && !f.IsNavigational).ToList();
                if (toDelete.Count == 0)
                {
                    if (infoItems.Count > 0)
                        MessageBox.Show("Itens informativos não podem ser deletados.\nUse 'Marcar como Criado' se tiver certeza.",
                            "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var msg = $"Enviar para a Lixeira {toDelete.Count} arquivo(s)/pasta(s)?";
                if (infoItems.Count > 0)
                    msg += $"\n\n⚠️ {infoItems.Count} item(ns) informativo(s) ignorado(s) — não serão deletados.";
                if (MessageBox.Show(msg + "\n\nOs itens irão para a Lixeira e poderão ser restaurados.",
                    "Confirmar Envio para a Lixeira", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;

                this.Cursor = System.Windows.Input.Cursors.Wait;
                BtnReviewDeleteFiles.IsEnabled = false;

                var selectedFullPaths = toDelete.Select(f => f.FullPath).ToList();
                var result = new DeepUninstaller.UninstallResult();
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await Task.Run(() => DeepUninstaller.PerformCleanup(
                    selectedFullPaths, new List<string>(), result, ct: cleanupCts.Token, forceToRecycleBin: true));

                // O QUE FICOU DE PÉ decide o que sai da lista. Antes o codigo
                // usava selectedFullPaths.Count: quando o backup falhava, a
                // lixeira estava indisponivel ou o usuario cancelava, o Core
                // NAO incrementava FilesDeleted, mas a GUI removia o item da
                // lista assim mesmo e - como a falha ia para DeleteErrors e
                // nao para Errors - ainda mostrava "removido com sucesso".
                // O arquivo continuava no disco e sumia da tela, sem como repetir.
                var (removidos, preservados) = SepararPorExistencia(selectedFullPaths);
                _reviewFilesDeleted += removidos.Count;

                _reviewFileItems = _reviewFileItems
                    .Where(f => !removidos.Contains(f.FullPath, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                ReviewFileList.ItemsSource = null;
                ReviewFileList.ItemsSource = _reviewFileItems;

                UpdateReviewCounts();
                this.Cursor = System.Windows.Input.Cursors.Arrow;
                BtnReviewDeleteFiles.IsEnabled = _reviewFileItems.Any(f => f.IsSelected && f.CanDelete);

                MostrarResultadoExclusao(
                    "arquivo(s)/pasta(s)",
                    selectedFullPaths.Count,
                    removidos.Count,
                    preservados,
                    result);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnReviewDeleteFiles_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        /// <summary>
        /// Depois da exclusao, o que REALMENTAINDA sumiu do disco? O Core é
        /// fail-closed (backup/lixeira/usuário podem recusar), então confiar em
        /// uma contagem ou em Exceptions esconderia item preservado.
        /// </summary>
        private static (List<string> removidos, List<string> preservados) SepararPorExistencia(IEnumerable<string> paths)
        {
            var removidos = new List<string>();
            var preservados = new List<string>();
            foreach (var p in paths)
            {
                bool existe;
                try { existe = File.Exists(p) || Directory.Exists(p); }
                catch { existe = true; } // não conseguir provar que sumiu = presume que ficou
                if (existe) preservados.Add(p); else removidos.Add(p);
            }
            return (removidos, preservados);
        }

        private static (List<string> removidos, List<string> preservados) SepararChavesPorExistencia(IEnumerable<string> paths)
        {
            var removidos = new List<string>();
            var preservados = new List<string>();
            foreach (var p in paths)
            {
                bool existe;
                try { existe = DeepUninstaller.RegistryItemStillExists(p); }
                catch { existe = true; }
                if (existe) preservados.Add(p); else removidos.Add(p);
            }
            return (removidos, preservados);
        }

        /// <summary>
        /// Mensagem honesta: quantos saíram, quantos ficaram e POR QUE.
        /// Reúne as 3 listas do Core — Errors (exceções), DeleteErrors
        /// (backup/lixeira) e FilesKept (usuário recusou) — porque cada uma
        /// carregava um motivo diferente e a GUI só olhava Errors.
        /// </summary>
        private void MostrarResultadoExclusao(
            string nouns, int pedidos, int removidos, List<string> preservados,
            DeepUninstaller.UninstallResult result)
        {
            var motivos = new List<string>();
            motivos.AddRange(result.DeleteErrors);
            motivos.AddRange(result.FilesKept.Select(k => $"{k}: o usuário recusou / preservado"));
            motivos.AddRange(result.Errors);

            if (removidos == pedidos && motivos.Count == 0)
            {
                MessageBox.Show($"{removidos} {nouns} removido(s) com sucesso.",
                    "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var msg = new System.Text.StringBuilder();
            msg.AppendLine($"{removidos} de {pedidos} {nouns} removido(s).");
            if (preservados.Count > 0)
            {
                msg.AppendLine();
                msg.AppendLine($"⚠️ {preservados.Count} item(ns) continuam no lugar e seguem na lista (dá para tentar de novo):");
                foreach (var p in preservados.Take(5))
                    msg.AppendLine("   • " + Shorten(p, 70));
                if (preservados.Count > 5)
                    msg.AppendLine($"   ... e mais {preservados.Count - 5}.");
            }

            if (motivos.Count > 0)
            {
                msg.AppendLine();
                msg.AppendLine("Motivos:");
                foreach (var m in motivos.Take(8))
                    msg.AppendLine("   • " + m);
                if (motivos.Count > 8)
                    msg.AppendLine($"   ... e mais {motivos.Count - 8}.");
            }

            MessageBox.Show(msg.ToString(),
                preservados.Count > 0 ? "Parcialmente concluído" : "Aviso",
                MessageBoxButton.OK,
                preservados.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private static string Shorten(string s, int max)
            => s.Length <= max ? s : s[..max] + "...";

        private async void BtnReviewDeleteReg_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            _isAppOperation = true;
            try
            {
                var toDelete = _reviewRegItems.Where(r => r.IsSelected && r.CanDelete && !r.IsNavigational).ToList();
                var infoItems = _reviewRegItems.Where(r => r.IsSelected && !r.CanDelete && !r.IsNavigational).ToList();
                if (toDelete.Count == 0)
                {
                    if (infoItems.Count > 0)
                        MessageBox.Show("Itens informativos não podem ser deletados.\nUse 'Marcar como Criado' se tiver certeza.",
                            "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var msg = $"Excluir permanentemente {toDelete.Count} chave(s) de registro?";
                if (infoItems.Count > 0)
                    msg += $"\n\n⚠️ {infoItems.Count} item(ns) informativo(s) ignorado(s) — não serão deletados.";
                if (MessageBox.Show(msg + "\n\nEsta ação não pode ser desfeita.",
                    "Confirmar Exclusão", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;

                this.Cursor = System.Windows.Input.Cursors.Wait;
                BtnReviewDeleteReg.IsEnabled = false;

                var selectedFullPaths = toDelete.Select(r => r.FullPath).ToList();
                var result = new DeepUninstaller.UninstallResult();
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await Task.Run(() => DeepUninstaller.PerformCleanup(
                    new List<string>(), selectedFullPaths, result, ct: cleanupCts.Token));

                // Mesma regra dos arquivos: quem some de verdade sai da lista.
                var (removidos, preservados) = SepararChavesPorExistencia(selectedFullPaths);
                _reviewRegDeleted += removidos.Count;

                _reviewRegItems = _reviewRegItems
                    .Where(r => !removidos.Contains(r.FullPath, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                ReviewRegList.ItemsSource = null;
                ReviewRegList.ItemsSource = _reviewRegItems;

                UpdateReviewCounts();
                this.Cursor = System.Windows.Input.Cursors.Arrow;
                BtnReviewDeleteReg.IsEnabled = _reviewRegItems.Any(r => r.IsSelected && r.CanDelete);

                MostrarResultadoExclusao(
                    "chave(s) de registro",
                    selectedFullPaths.Count,
                    removidos.Count,
                    preservados,
                    result);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnReviewDeleteReg_Click", ex.Message);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private void BtnReviewExcludeFiles_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            var selected = _reviewFileItems.Where(f => f.IsSelected && !f.IsNavigational).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Selecione ao menos um item para adicionar à lista de exclusões.",
                    "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (MessageBox.Show($"Adicionar {selected.Count} caminho(s) à lista de exclusões?\n\nEles nunca mais aparecerão no deep scan deste app (e de nenhum outro).",
                "Ignorar Sempre", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var selectedSet = new HashSet<string>(selected.Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
            foreach (var p in selectedSet)
                DeepUninstaller.AddUserExclusion(p);

            _reviewFileItems = _reviewFileItems.Where(f => !selectedSet.Contains(f.FullPath)).ToList();
            ReviewFileList.ItemsSource = null;
            ReviewFileList.ItemsSource = _reviewFileItems;
            UpdateReviewCounts();
            BtnReviewDeleteFiles.IsEnabled = _reviewFileItems.Any(f => f.IsSelected && f.CanDelete);
        }

        private void BtnReviewExcludeReg_Click(object sender, RoutedEventArgs e)
        {
            if (_isAppOperation) return;
            var selected = _reviewRegItems.Where(r => r.IsSelected && !r.IsNavigational).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Selecione ao menos uma chave para adicionar à lista de exclusões.",
                    "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (MessageBox.Show($"Adicionar {selected.Count} chave(s) de registro à lista de exclusões?\n\nElas nunca mais aparecerão no deep scan deste app (e de nenhum outro).",
                "Ignorar Sempre", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var selectedSet = new HashSet<string>(selected.Select(r => r.FullPath), StringComparer.OrdinalIgnoreCase);
            foreach (var p in selectedSet)
                DeepUninstaller.AddUserExclusion(p);

            _reviewRegItems = _reviewRegItems.Where(r => !selectedSet.Contains(r.FullPath)).ToList();
            ReviewRegList.ItemsSource = null;
            ReviewRegList.ItemsSource = _reviewRegItems;
            UpdateReviewCounts();
            BtnReviewDeleteReg.IsEnabled = _reviewRegItems.Any(r => r.IsSelected && r.CanDelete);
        }

        private void ToggleKeep_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is AppCleanupItem item)
            {
                item.IsKept = !item.IsKept;
                UpdateReviewCounts();
            }
        }

        private void BtnReviewSelectDeletableFiles_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _reviewFileItems)
                item.IsSelected = item.CanDelete;
            UpdateReviewCounts();
        }

        private void BtnReviewSelectDeletableReg_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _reviewRegItems)
                item.IsSelected = item.CanDelete;
            UpdateReviewCounts();
        }

        private async void BtnReviewRestore_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_reviewResult == null) return;
                int regCount = _reviewResult.BackupRegistryFiles.Count;
                int fileCount = _reviewResult.BackupFiles.Count;

                if (MessageBox.Show($"Restaurar backup?\n\n" +
                    $"{regCount} registro(s) (.reg)\n" +
                    $"{fileCount} arquivo(s)/pasta(s)\n\n" +
                    "Isso irá reimportar os backups de registro e copiar de volta os arquivos.\n" +
                    "Itens enviados para a Lixeira podem não estar disponíveis.",
                    "Restaurar Backup", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;

                this.Cursor = System.Windows.Input.Cursors.Wait;
                BtnReviewRestore.IsEnabled = false;


                var regFiles = _reviewResult.BackupRegistryFiles.ToList();
                var backupEntries = _reviewResult.BackupFiles.ToList();

                var (restoredReg, restoredFiles) = await Task.Run(() =>
                {
                    int rReg = 0;
                    foreach (var regFile in regFiles)
                    {
                        DeepUninstaller.RestoreRegistryBackup(regFile);
                        rReg++;
                    }

                    int rFiles = 0;
                    foreach (var entry in backupEntries)
                    {
                        int sep = entry.IndexOf('|');
                        if (sep > 0)
                        {
                            string origPath = entry[..sep];
                            string backupPath = entry[(sep + 1)..];
                            DeepUninstaller.RestoreFileBackup(backupPath, origPath);
                            rFiles++;
                        }
                    }
                    return (rReg, rFiles);
                });

                this.Cursor = System.Windows.Input.Cursors.Arrow;
                BtnReviewRestore.IsEnabled = true;

                MessageBox.Show($"Restauração concluída:\n" +
                    $"{restoredReg} registro(s) restaurados\n" +
                    $"{restoredFiles} arquivo(s)/pasta(s) restaurados",
                    "Restauração", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                this.Cursor = System.Windows.Input.Cursors.Arrow;
                Logger.LogError("BtnReviewRestore_Click", ex.Message);
            }
        }

        private void BtnReviewCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("=== ARQUIVOS E PASTAS ===");
                foreach (var f in _reviewFileItems)
                {
                    sb.AppendLine(DescribeReviewRow(f));
                }
                sb.AppendLine();
                sb.AppendLine("=== REGISTRO ===");
                foreach (var r in _reviewRegItems)
                {
                    sb.AppendLine(DescribeReviewRow(r));
                }

                System.Windows.Clipboard.SetText(sb.ToString());
                int markedCount = _reviewFileItems.Count(f => f.IsSelected && f.CanDelete && !f.IsNavigational) +
                                  _reviewRegItems.Count(r => r.IsSelected && r.CanDelete && !r.IsNavigational);
                ReviewStatusText.Text = $"📋 {_reviewFileItems.Count + _reviewRegItems.Count} caminho(s) copiados ({markedCount} marcados para deletar)!";
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnReviewCopy_Click", ex.Message);
            }
        }

        /// <summary>
        /// Renders one review row for the copy-to-clipboard log with an explicit
        /// eligibility prefix so it is clear what the kit will delete:
        ///   [DELETAR] item selected and deletable
        ///   [SELECIONAR] item exists but not selected (unchecked)
        ///   [INFO] real leftover not deletable by default
        ///   [NAV] tree navigation node (folder path, never deleted)
        /// </summary>
        private static string DescribeReviewRow(AppCleanupItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.FullPath)) return "";
            if (item.IsNavigational)
                return "[NAV] " + item.FullPath;
            bool selected = item.IsSelected && item.CanDelete;
            if (selected)
                return "[DELETAR] " + item.FullPath;
            if (item.CanDelete)
                return "[SELECIONAR] " + item.FullPath;  // unchecked but eligible
            return "[INFO] " + item.FullPath;            // not eligible (mark as Kept to bypass)
        }

        private void BtnReviewBack_Click(object sender, RoutedEventArgs e)
        {
            ReviewPanel.Visibility = Visibility.Collapsed;
            NormalContent.Visibility = Visibility.Visible;

            bool filesDone = _reviewFileItems.Count == 0;
            bool regDone = _reviewRegItems.Count == 0;

            string appName = _reviewProgramContext?.DisplayName ?? _reviewBloatwareContext?.DisplayName ?? "";
            int fDeleted = _reviewFilesDeleted;
            int rDeleted = _reviewRegDeleted;

            // Save remaining leftovers as junk entry for the Max Cleanup tab
            var remainingFiles = _reviewFileItems
                .Where(f => !f.IsNavigational && !f.IsFolder)
                .Select(f => f.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var remainingReg = _reviewRegItems
                .Where(r => !r.IsNavigational && !r.IsFolder)
                .Select(r => r.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if ((remainingFiles.Count > 0 || remainingReg.Count > 0) && !string.IsNullOrEmpty(appName))
            {
                var entry = new LeftoverJunkEntry
                {
                    AppName = appName,
                InstallLocation = _reviewProgramContext?.InstallLocation ?? "",
                    Date = DateTime.Now,
                    LeftoverFiles = remainingFiles,
                    LeftoverRegistry = remainingReg
                };
                LeftoverJunkManager.Add(entry);
            }

            if (fDeleted > 0 || rDeleted > 0)
                MessageBox.Show($"{appName}: {fDeleted} arquivo(s) e {rDeleted} registro(s) removidos.",
                    "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);

            if (filesDone && regDone && _reviewProgramContext != null)
            {
                FilteredProgramsCollection?.Remove(_reviewProgramContext);
                ProgramsCollection?.Remove(_reviewProgramContext);
                _reviewProgramContext = null;
            }

            if (filesDone && _reviewBloatwareContext != null)
            {
                _reviewBloatwareContext.IsInstalled = false;
                _ = LoadBloatware();
                _reviewBloatwareContext = null;
            }

            // Fila de reviews (scans em background): mostra o próximo pendente em vez de fechar.
            if (_pendingReviews.Count > 0)
            {
                var (nextProgram, nextResult) = _pendingReviews.Dequeue();
                EnqueueOrShowReview(nextProgram, nextResult);
            }
        }

        // ─── Browser Extensions ────────────────────────────────────────────────

        private List<BrowserDetected> _detectedBrowsers = new();

        private void RefreshBrowserList()
        {
            _detectedBrowsers = BrowserExtensionManager.DetectInstalledBrowsers();
            BrowserList.ItemsSource = null;
            BrowserList.ItemsSource = _detectedBrowsers;

            var names = _detectedBrowsers.Where(b => b.HasUserData).Select(b => b.Name).ToList();
            names.Insert(0, "(selecione)");
            CboSourceBrowser.ItemsSource = null;
            CboSourceBrowser.ItemsSource = names;
            CboSourceBrowser.SelectedIndex = 0;
            CboTargetBrowser.ItemsSource = null;
            CboTargetBrowser.ItemsSource = names;
            CboTargetBrowser.SelectedIndex = 0;

            BtnExportExtensions.IsEnabled = false;
            BtnImportExtensions.IsEnabled = false;
            BtnTransferExtensions.IsEnabled = false;
        }

        private void BtnRefreshBrowsers_Click(object sender, RoutedEventArgs e)
        {
            RefreshBrowserList();
            ExtensionsList.ItemsSource = null;
            TxtExtCount.Text = "0 extensões";
            TxtExtTotalSize.Text = "0 B";
            TxtExtBrowserStatus.Text = "Navegador fechado ✓";
        }

        private async void BtnScanExtensions_Click(object sender, RoutedEventArgs e)
        {
            string src = CboSourceBrowser.SelectedItem as string ?? "";
            if (src == "" || src == "(selecione)")
            {
                MessageBox.Show("Selecione um navegador de origem.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnScanExtensions.IsEnabled = false;

            var exts = await Task.Run(() => BrowserExtensionManager.ScanExtensions(src));
            ExtensionsList.ItemsSource = exts;

            long totalSize = exts.Sum(e => e.SizeBytes);
            TxtExtCount.Text = $"{exts.Count} extensões";
            TxtExtTotalSize.Text = totalSize < 1024 ? $"{totalSize} B" :
                totalSize < 1024 * 1024 ? $"{totalSize / 1024.0:N1} KB" :
                $"{totalSize / (1024.0 * 1024.0):N1} MB";

            bool running = BrowserExtensionManager.IsBrowserRunning(src);
            TxtExtBrowserStatus.Text = running ? "⚠ Navegador aberto — feche para importar" : "Navegador fechado ✓";

            BtnExportExtensions.IsEnabled = exts.Count > 0;
            BtnTransferExtensions.IsEnabled = exts.Count > 0 && CboTargetBrowser.SelectedIndex > 0;
            BtnScanExtensions.IsEnabled = true;
        }

        private async void BtnExportExtensions_Click(object sender, RoutedEventArgs e)
        {
            string src = CboSourceBrowser.SelectedItem as string ?? "";
            if (src == "" || src == "(selecione)") return;

            var dlg = new System.Windows.Forms.FolderBrowserDialog();
            dlg.Description = $"Selecione a pasta para exportar extensões de {src}";
            dlg.ShowNewFolderButton = true;
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            BtnExportExtensions.IsEnabled = false;
            TxtExtBrowserStatus.Text = $"Exportando extensões de {src}...";
            // Cópia de centenas de MB de arquivos: só pode rodar fora da thread da UI.
            bool ok = await Task.Run(() => BrowserExtensionManager.ExportExtensions(src, dlg.SelectedPath));
            BtnExportExtensions.IsEnabled = true;
            MessageBox.Show(ok
                ? $"Extensões de {src} exportadas com sucesso para:\n{dlg.SelectedPath}"
                : $"Falha ao exportar extensões de {src}.",
                ok ? "Exportado" : "Erro", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        }

        private async void BtnImportExtensions_Click(object sender, RoutedEventArgs e)
        {
            string target = CboTargetBrowser.SelectedItem as string ?? "";
            if (target == "" || target == "(selecione)") return;

            bool running = await Task.Run(() => BrowserExtensionManager.IsBrowserRunning(target));
            if (running)
            {
                MessageBox.Show($"Feche {target} antes de importar extensões.", "Navegador Aberto",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new System.Windows.Forms.FolderBrowserDialog();
            dlg.Description = $"Selecione a pasta com o backup das extensões para {target}";
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            BtnImportExtensions.IsEnabled = false;
            TxtExtBrowserStatus.Text = $"Importando extensões para {target}...";
            // RegisterExtensionsViaCdpPipe fecha o browser com WaitForExit(3000) por
            // processo: bloquear a UI aqui deixava o app "travado" sem resposta.
            bool ok = await Task.Run(() =>
            {
                bool imported = BrowserExtensionManager.ImportExtensions(dlg.SelectedPath, target);
                if (imported)
                {
                    try { BrowserExtensionManager.RegisterExtensionsViaCdpPipe(target); }
                    catch (Exception ex) { Logger.LogWarning("AppsPage", $"RegisterExtensionsViaCdpPipe falhou: {ex.Message}"); }
                }
                return imported;
            });
            BtnImportExtensions.IsEnabled = true;
            MessageBox.Show(ok
                ? $"Extensões importadas para {target} com sucesso!"
                : $"Falha ao importar extensões para {target}. Verifique se a pasta contém o formato correto.",
                ok ? "Importado" : "Erro", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        }

        private async void BtnTransferExtensions_Click(object sender, RoutedEventArgs e)
        {
            string src = CboSourceBrowser.SelectedItem as string ?? "";
            string target = CboTargetBrowser.SelectedItem as string ?? "";
            if (src == "" || src == "(selecione)" || target == "" || target == "(selecione)") return;

            if (src == target)
            {
                MessageBox.Show("Selecione navegadores diferentes.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (BrowserExtensionManager.IsBrowserRunning(target))
            {
                MessageBox.Show($"Feche {target} antes de transferir extensões.", "Navegador Aberto",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnTransferExtensions.IsEnabled = false;
            var progress = new Progress<string>(msg =>
            {
                TxtExtBrowserStatus.Text = msg;
            });

            bool ok = await Task.Run(() => BrowserExtensionManager.TransferExtensions(src, target, progress));
            BtnTransferExtensions.IsEnabled = true;

            if (ok)
            {
                var exts = await Task.Run(() => BrowserExtensionManager.ScanExtensions(target));
                ExtensionsList.ItemsSource = exts;
                long totalSize = exts.Sum(e => e.SizeBytes);
                TxtExtCount.Text = $"{exts.Count} extensões";
                TxtExtTotalSize.Text = totalSize < 1024 ? $"{totalSize} B" :
                    totalSize < 1024 * 1024 ? $"{totalSize / 1024.0:N1} KB" :
                    $"{totalSize / (1024.0 * 1024.0):N1} MB";
            }

            MessageBox.Show(ok
                ? $"Extensões transferidas de {src} → {target} com sucesso!"
                : $"Falha ao transferir extensões de {src} para {target}.",
                ok ? "Transferido" : "Erro", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        }

        private void BtnRemoveExtension_Click(object sender, RoutedEventArgs e)
        {
            var ext = (sender as FrameworkElement)?.DataContext as ExtensionInfo;
            if (ext == null) return;

            var result = MessageBox.Show(
                $"Remover extensão \"{ext.Name}\"? A pasta vai para a Lixeira.",
                "Remover Extensão", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;

            // Remoção manual -> vai para a Lixeira (recuperável), com guards + backup,
            // igual aos outros botões de limpeza. Antes era Directory.Delete direto.
            if (Directory.Exists(ext.SourcePath))
            {
                var r = new DeepUninstaller.UninstallResult();
                DeepUninstaller.PerformCleanup(
                    new List<string> { ext.SourcePath }, new List<string>(), r,
                    displayName: ext.Name, installLocation: ext.SourcePath, forceToRecycleBin: true);
            }

            var current = ExtensionsList.ItemsSource as IList<ExtensionInfo>;
            if (current != null)
            {
                var list = current.ToList();
                list.Remove(ext);
                ExtensionsList.ItemsSource = list;
                TxtExtCount.Text = $"{list.Count} extensões";
                long totalSize = list.Sum(e => e.SizeBytes);
                TxtExtTotalSize.Text = totalSize < 1024 ? $"{totalSize} B" :
                    totalSize < 1024 * 1024 ? $"{totalSize / 1024.0:N1} KB" :
                    $"{totalSize / (1024.0 * 1024.0):N1} MB";
            }
        }

        #region Context Menu & Action Handlers

        private void ListViewItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListViewItem item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private void PortableListViewItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListViewItem item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private void BloatwareListViewItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListViewItem item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private BloatwareApp? GetSelectedBloatware(object sender)
        {
            if (sender is MenuItem menuItem)
            {
                if (menuItem.DataContext is BloatwareApp vm) return vm;
                if (menuItem.Tag is BloatwareApp tagVm) return tagVm;
                if (menuItem.Parent is ContextMenu cm && cm.PlacementTarget is FrameworkElement fe && fe.DataContext is BloatwareApp placementVm)
                    return placementVm;
            }
            return BloatwareList?.SelectedItem as BloatwareApp;
        }

        private void MenuBloatwareRun_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedBloatware(sender);
            if (app == null) return;

            if (string.IsNullOrWhiteSpace(app.Aumid))
            {
                MessageBox.Show($"O pacote de \"{app.DisplayName}\" não expõe um identificador de aplicativo (AUMID) para inicialização.",
                    "Aplicativo não inicializável", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                // Apps empacotados devem ser iniciados pelo AppsFolder/AUMID; não
                // tente adivinhar um .exe dentro do WindowsApps (permissões/alias).
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{app.Aumid}") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuBloatwareRun_Click", ex.ToString());
                MessageBox.Show($"Não foi possível abrir {app.DisplayName}.\n\n{ex.Message}",
                    "Falha ao abrir aplicativo", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void MenuBloatwareCopyName_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedBloatware(sender);
            if (app != null && !string.IsNullOrWhiteSpace(app.DisplayName))
                Clipboard.SetDataObject(app.DisplayName);
        }

        private void MenuBloatwareCopyPackage_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedBloatware(sender);
            if (app != null && !string.IsNullOrWhiteSpace(app.PackageName))
                Clipboard.SetDataObject(app.PackageName);
        }

        private void MenuBloatwareCopyAumid_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedBloatware(sender);
            if (app == null) return;
            if (string.IsNullOrWhiteSpace(app.Aumid))
            {
                MessageBox.Show($"Não há AUMID disponível para {app.DisplayName}.",
                    "Identificador indisponível", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Clipboard.SetDataObject(app.Aumid);
        }

        private void MenuBloatwareRemove_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedBloatware(sender);
            if (app == null || !app.IsInstalled) return;

            // Reutiliza exatamente o fluxo de confirmação, remoção profunda,
            // verificação de resíduos e atualização da lista do botão REMOVER.
            BtnBloatwareAction_Click(new Button { Tag = app }, new RoutedEventArgs());
        }

        private ProgramViewModel? GetSelectedProgram(object sender)
        {
            if (sender is MenuItem menuItem)
            {
                if (menuItem.DataContext is ProgramViewModel vm) return vm;
                if (menuItem.Tag is ProgramViewModel tagVm) return tagVm;
                if (menuItem.Parent is ContextMenu cm && cm.PlacementTarget is FrameworkElement fe && fe.DataContext is ProgramViewModel pvm)
                    return pvm;
            }
            return ProgramsList?.SelectedItem as ProgramViewModel;
        }

        private PortableDetectedViewModel? GetSelectedPortable(object sender)
        {
            if (sender is MenuItem menuItem)
            {
                if (menuItem.DataContext is PortableDetectedViewModel vm) return vm;
                if (menuItem.Tag is PortableDetectedViewModel tagVm) return tagVm;
                if (menuItem.Parent is ContextMenu cm && cm.PlacementTarget is FrameworkElement fe && fe.DataContext is PortableDetectedViewModel pvm)
                    return pvm;
            }
            return PortableList?.SelectedItem as PortableDetectedViewModel;
        }

        private async Task UninstallProgramInternal(ProgramViewModel program, bool quiet = false)
        {
            if (_isAppOperation) return;

            if (_scanningPrograms.Contains(program.DisplayName))
            {
                MessageBox.Show($"O scan de resíduos de \"{program.DisplayName}\" ainda está em andamento em segundo plano.\nQuando terminar, a revisão será aberta automaticamente.",
                    "Scan em andamento", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isAppOperation = true;
            try
            {
                string actionName = quiet ? "Desinstalação Silenciosa" : "Remover App";
                string prompt = quiet
                    ? $"Executar desinstalação silenciosa de {program.DisplayName}?\n\nO processo tentará rodar em segundo plano sem diálogos interativos."
                    : $"Remover {program.DisplayName}?\n\nO app será desinstalado e os resíduos ficarão disponíveis na revisão de limpeza posterior.";

                if (!await ShowConfirmAsync(prompt, actionName))
                {
                    return;
                }

                ShowProgramsLoading();

                IProgress<string> progress = new Progress<string>(msg =>
                {
                    if (ProgramsLoadingPanel != null)
                        ProgramsLoadingPanel.Progress = msg;
                });

                progress.Report($"Desinstalando {program.DisplayName}...");

                var result = await Task.Run(() =>
                {
                    var r = new DeepUninstaller.UninstallResult();
                    string uninstCmd = quiet && !string.IsNullOrWhiteSpace(program.QuietUninstallString)
                        ? program.QuietUninstallString
                        : program.UninstallString;

                    return DeepUninstaller.RunUninstallPhaseAsync(
                        r, program.DisplayName, uninstCmd,
                        program.InstallLocation, program.Publisher, program.DisplayIcon, createRestorePoint: false, progress: progress, captureBaseline: true,
                        quietUninstallString: program.QuietUninstallString, preferSilent: quiet);
                });

                if (ProgramsLoadingPanel != null) ProgramsLoadingPanel.Progress = "";
                HideProgramsLoading();

                StartBackgroundScan(program, result);
            }
            catch (Exception ex)
            {
                Logger.LogError("UninstallProgramInternal", ex.ToString());
                MessageBox.Show($"Erro ao desinstalar:\n\n{ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        private void MenuProgramOpenFileLocation_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p == null) return;

            string? targetPath = null;
            if (!string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation))
            {
                targetPath = p.InstallLocation;
            }
            else if (!string.IsNullOrWhiteSpace(p.DisplayIcon))
            {
                string clean = RegistryProgramFactory.CleanPathString(p.DisplayIcon);
                if (File.Exists(clean) || Directory.Exists(clean)) targetPath = clean;
            }

            if (targetPath == null && !string.IsNullOrWhiteSpace(p.UninstallString))
            {
                string? exe = RegistryProgramFactory.ExtractExecutablePath(p.UninstallString);
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) targetPath = exe;
            }

            if (!string.IsNullOrEmpty(targetPath))
            {
                try
                {
                    if (File.Exists(targetPath))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetPath}\"") { UseShellExecute = true });
                    }
                    else if (Directory.Exists(targetPath))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{targetPath}\"") { UseShellExecute = true });
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError("MenuProgramOpenFileLocation_Click", ex.ToString());
                    MessageBox.Show($"Não foi possível abrir o local: {ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else
            {
                MessageBox.Show($"Não foi possível determinar a pasta de instalação de \"{p.DisplayName}\".", "Local não encontrado", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void MenuProgramRun_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p == null) return;

            string? exe = null;
            if (!string.IsNullOrWhiteSpace(p.DisplayIcon))
            {
                string clean = RegistryProgramFactory.CleanPathString(p.DisplayIcon);
                if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(clean))
                    exe = clean;
            }

            if (exe == null && !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation))
            {
                try
                {
                    var files = Directory.GetFiles(p.InstallLocation, "*.exe", SearchOption.TopDirectoryOnly);
                    if (files.Length > 0)
                    {
                        exe = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).IndexOf(p.DisplayName.Split(' ')[0], StringComparison.OrdinalIgnoreCase) >= 0) ?? files[0];
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Falha ao iniciar o aplicativo:\n{ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else
            {
                MessageBox.Show($"Não foi possível localizar o executável principal de \"{p.DisplayName}\".", "Executável não encontrado", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void ProgramsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2 ||
                e.OriginalSource is not DependencyObject source)
                return;

            // Duplo clique nos controles da linha (checkbox/REMOVER) mantém a ação deles.
            for (DependencyObject? current = source; current != null && current != ProgramsList;)
            {
                if (current is System.Windows.Controls.Primitives.ButtonBase)
                    return;

                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : current is FrameworkContentElement contentElement
                        ? contentElement.Parent
                        : current is ContentElement content
                            ? ContentOperations.GetParent(content)
                            : LogicalTreeHelper.GetParent(current);
            }

            if (ProgramsList.SelectedItem is not ProgramViewModel)
                return;

            MenuProgramRun_Click(ProgramsList, new RoutedEventArgs());
            e.Handled = true;
        }

        private void MenuProgramOpenRegedit_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p == null) return;

            try
            {
                if (!string.IsNullOrWhiteSpace(p.RegistryPath))
                {
                    using (var regKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit"))
                    {
                        regKey?.SetValue("LastKey", "Computer\\" + p.RegistryPath);
                    }
                }
                Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuProgramOpenRegedit_Click", ex.ToString());
                MessageBox.Show($"Erro ao abrir o Editor do Registro:\n{ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MenuProgramSearchWeb_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p == null) return;

            try
            {
                string query = Uri.EscapeDataString(p.DisplayName + " " + (p.Publisher ?? ""));
                Process.Start(new ProcessStartInfo($"https://www.google.com/search?q={query}") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuProgramSearchWeb_Click", ex.ToString());
            }
        }

        private void MenuProgramCopyName_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null && !string.IsNullOrEmpty(p.DisplayName))
                Clipboard.SetDataObject(p.DisplayName);
        }

        private void MenuProgramCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null)
            {
                string val = !string.IsNullOrEmpty(p.InstallLocation) ? p.InstallLocation : (p.DisplayIcon ?? "");
                if (!string.IsNullOrEmpty(val)) Clipboard.SetDataObject(val);
            }
        }

        private void MenuProgramCopyVersion_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null && !string.IsNullOrEmpty(p.DisplayVersion))
                Clipboard.SetDataObject(p.DisplayVersion);
        }

        private void MenuProgramCopyRegistryKey_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null && !string.IsNullOrEmpty(p.RegistryPath))
                Clipboard.SetDataObject(p.RegistryPath);
        }

        private async void MenuProgramUninstall_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null)
                await UninstallProgramInternal(p, quiet: false);
        }

        private async void MenuProgramQuietUninstall_Click(object sender, RoutedEventArgs e)
        {
            var p = GetSelectedProgram(sender);
            if (p != null)
                await UninstallProgramInternal(p, quiet: true);
        }

        private void MenuPortableOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedPortable(sender);
            if (app == null) return;

            try
            {
                if (Directory.Exists(app.FolderPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{app.FolderPath}\"") { UseShellExecute = true });
                }
                else if (File.Exists(app.MainExecutable))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{app.MainExecutable}\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro ao abrir pasta: {ex.Message}", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void MenuPortableRun_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedPortable(sender);
            if (app == null) return;

            if (File.Exists(app.MainExecutable))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(app.MainExecutable)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(app.MainExecutable) ?? ""
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Falha ao iniciar app portátil:\n{ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private void MenuPortableCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedPortable(sender);
            if (app != null && !string.IsNullOrEmpty(app.FolderPath))
                Clipboard.SetDataObject(app.FolderPath);
        }

        private void MenuPortableCopyExe_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedPortable(sender);
            if (app != null && !string.IsNullOrEmpty(app.MainExecutable))
                Clipboard.SetDataObject(app.MainExecutable);
        }

        private async void MenuPortableRemove_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedPortable(sender);
            if (app == null || _isAppOperation) return;

            _isAppOperation = true;
            try
            {
                if (!await ShowConfirmAsync(
                    $"Deletar {app.Name}?\n\n" +
                    $"Pasta: {app.FolderPath}\n" +
                    $"Tamanho: {app.TotalSizeFormatted}\n\n" +
                    "A pasta irá para a Lixeira (poderá ser restaurada).",
                    "Deletar App Portátil"))
                {
                    return;
                }

                var (success, message) = await Task.Run(() => PortableAppScanner.DeletePortableApp(
                    new PortableAppEntry
                    {
                        Name = app.Name,
                        FolderPath = app.FolderPath,
                        MainExecutable = app.MainExecutable,
                        TotalSizeBytes = app.TotalSizeBytes
                    }));

                if (success)
                {
                    FilteredPortableCollection?.Remove(app);
                    PortableCollection?.Remove(app);
                    if (PortableIconProgressText != null && PortableCollection != null)
                        PortableIconProgressText.Text = $"Detectados: {PortableCollection.Count}";
                    MessageBox.Show($"✅ {app.Name} removido com sucesso!", "Concluído", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show($"⚠️ {message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("MenuPortableRemove_Click", ex.ToString());
                MessageBox.Show($"Erro ao remover: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isAppOperation = false;
            }
        }

        #region Logs de Limpeza (aba Logs)

        private bool _cleanupLogsLoaded;
        private bool _cleanupLogsLoading;

        private sealed class CleanupLogItem
        {
            public string FileName { get; set; } = "";
            public string FullPath { get; set; } = "";
            public string DateString { get; set; } = "";
            public string SizeString { get; set; } = "";
            public string AppSummary { get; set; } = "";
        }

        private static string CleanupLogsDir => Path.Combine(DeepUninstallSettings.PersistentRoot, "Logs");

        private async void LoadCleanupLogs()
        {
            if (_cleanupLogsLoading) return;
            _cleanupLogsLoading = true;
            int generation = _lifecycleGeneration;
            TxtLogsInfo.Text = "Carregando logs...";
            try
            {
                // Listagem, FileInfo e leitura das primeiras 60 linhas de cada
                // log são I/O; faça tudo fora da UI thread.
                var result = await Task.Run(() =>
                {
                    var items = new List<CleanupLogItem>();
                    long totalBytes = 0;
                    if (Directory.Exists(CleanupLogsDir))
                    {
                        // O nome ja e yyyyMMdd_HHmmss: ordenacao lexicografica = cronologica
                        foreach (var path in Directory.GetFiles(CleanupLogsDir, "cleanup_*.log")
                                                     .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase))
                        {
                            try
                            {
                                var fi = new FileInfo(path);
                                totalBytes += fi.Length;
                                items.Add(BuildCleanupLogItem(path, fi));
                            }
                            catch { /* arquivo sumiu no meio do listing — ignora */ }
                        }
                    }
                    return (Items: items, TotalBytes: totalBytes);
                });

                if (generation != _lifecycleGeneration || !IsLoaded)
                {
                    _cleanupLogsLoaded = false;
                    return;
                }
                var items = result.Items;
                long totalBytes = result.TotalBytes;

                LogsList.ItemsSource = items;
                TxtLogsInfo.Text = items.Count == 0
                    ? "Nenhum log ainda — aparecem após a primeira limpeza do Deep Uninstall."
                    : $"{items.Count} log(s) · {FormatLogBytes(totalBytes)} · {CleanupLogsDir}";
                _cleanupLogsLoaded = true;

                if (items.Count == 0)
                {
                    LogsList.SelectedIndex = -1;
                    TxtLogViewerTitle.Text = "Selecione um log acima";
                    TxtLogContent.Text = "";
                    BtnLogsDelete.IsEnabled = false;
                    BtnLogsCopy.IsEnabled = false;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("LoadCleanupLogs", ex.ToString());
                TxtLogsInfo.Text = "Erro ao listar logs: " + ex.Message;
                _cleanupLogsLoaded = false;
            }
            finally
            {
                _cleanupLogsLoading = false;
            }
        }

        private static CleanupLogItem BuildCleanupLogItem(string path, FileInfo fi)
        {
            var item = new CleanupLogItem
            {
                FileName = fi.Name,
                FullPath = fi.FullName,
                SizeString = FormatLogBytes(fi.Length)
            };

            // Data do proprio nome de arquivo (cleanup_yyyyMMdd_HHmmss.log)
            string stem = Path.GetFileNameWithoutExtension(fi.Name);
            if (stem.StartsWith("cleanup_", StringComparison.OrdinalIgnoreCase) &&
                DateTime.TryParseExact(stem[8..], "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var dt))
            {
                item.DateString = dt.ToString("dd/MM/yyyy HH:mm");
            }
            else
            {
                item.DateString = fi.LastWriteTime.ToString("dd/MM/yyyy HH:mm");
            }

            // Resumo das primeiras linhas: nome do app (novo formato) + contagem de resultados
            try
            {
                using var sr = new StreamReader(fi.FullName);
                string? appLine = null;
                int removed = 0, failed = 0, skipped = 0, scanned = 60;
                string? line;
                while (scanned-- > 0 && (line = sr.ReadLine()) != null)
                {
                    if (appLine == null && line.StartsWith("App: ", StringComparison.Ordinal))
                        appLine = line[5..];
                    if (line.StartsWith("REMOVED", StringComparison.Ordinal)) removed++;
                    else if (line.StartsWith("FAILED", StringComparison.Ordinal)) failed++;
                    else if (line.StartsWith("SKIPPED", StringComparison.Ordinal)) skipped++;
                }
                string who = string.IsNullOrWhiteSpace(appLine) ? "(log antigo, sem app)" : appLine;
                item.AppSummary = $"{who} — {removed} removido(s), {failed} falha(s), {skipped} ignorado(s)";
            }
            catch
            {
                item.AppSummary = "";
            }

            return item;
        }

        private async void LogsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogsList.SelectedItem is not CleanupLogItem item) return;

            BtnLogsDelete.IsEnabled = true;
            BtnLogsCopy.IsEnabled = true;
            TxtLogViewerTitle.Text = item.FullPath;
            TxtLogContent.Text = "Carregando...";

            try
            {
                string path = item.FullPath;
                string[] lines = await Task.Run(() => File.ReadAllLines(path));
                const int maxLines = 8000;
                if (lines.Length > maxLines)
                {
                    TxtLogContent.Text = string.Join(Environment.NewLine, lines.Take(maxLines)) +
                        $"\n\n... ({lines.Length - maxLines:N0} linhas restantes — use 'Abrir Pasta' para o arquivo completo)";
                }
                else
                {
                    TxtLogContent.Text = string.Join(Environment.NewLine, lines);
                }
            }
            catch (Exception ex)
            {
                TxtLogContent.Text = "Erro ao ler o log: " + ex.Message;
            }
        }

        private void BtnLogsRefresh_Click(object sender, RoutedEventArgs e)
        {
            LoadCleanupLogs();
        }

        private void BtnLogsOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Directory.Exists(CleanupLogsDir))
                    Directory.CreateDirectory(CleanupLogsDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{CleanupLogsDir}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnLogsOpenFolder_Click", ex.ToString());
                MessageBox.Show($"Erro ao abrir a pasta: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnLogsDelete_Click(object sender, RoutedEventArgs e)
        {
            if (LogsList.SelectedItem is not CleanupLogItem item) return;
            var confirm = MessageBox.Show(
                $"Excluir o log \"{item.FileName}\"?\n\nO histórico de desinstalação continua intacto — isso apaga apenas este arquivo de log.",
                "Excluir log", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            try
            {
                File.Delete(item.FullPath);
                TxtLogContent.Text = "";
                TxtLogViewerTitle.Text = "Selecione um log acima";
                BtnLogsDelete.IsEnabled = false;
                BtnLogsCopy.IsEnabled = false;
                LoadCleanupLogs();
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnLogsDelete_Click", ex.ToString());
                MessageBox.Show($"Erro ao excluir: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnLogsCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(TxtLogContent.Text))
                    Clipboard.SetText(TxtLogContent.Text);
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnLogsCopy_Click", ex.ToString());
            }
        }

        private static string FormatLogBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        #endregion

        #endregion
    }

    /// <summary>
    /// ViewModel para programas instalados
    /// </summary>
    public class DepthToMarginConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            int depth = value is int d ? d : 0;
            return new System.Windows.Thickness(depth * 20, 0, 0, 0);
        }
        public object ConvertBack(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new System.NotImplementedException();
    }

    /// <summary>
    /// Subtrai uma constante (em dips) da largura — usado para reservar espaco da barra de rolagem.
    /// </summary>
    public class WidthMinusConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            double w = value is double d ? d : 0;
            double minus = 20;
            if (parameter is string s && double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double m))
                minus = m;
            return System.Math.Max(0, w - minus);
        }
        public object ConvertBack(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new System.NotImplementedException();
    }

    /// <summary>
    /// Flat cleanup item for the review panel (no ObservableCollection - avoids Collection was modified error)
    /// </summary>
    public class AppCleanupItem : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private bool _isKept;
        public string DisplayPath { get; set; } = "";
        public string FullPath { get; set; } = "";
        public string IconChar { get; set; } = "";
        public int Depth { get; set; }
        public bool IsFolder { get; set; }
        public bool IsNavigational { get; set; }
        public CleanupSafety SafetyLevel { get; set; } = CleanupSafety.Safe;

        /// <summary>
        /// Collapsed version of FullPath for the second line of each review row:
        /// keeps drive + first segment and the last two segments, replacing the
        /// middle with "..." so long paths don't stretch the row. Hovering shows
        /// the full path via ToolTip="{Binding FullPath}".
        /// </summary>
        public string ShortPath
        {
            get
            {
                string p = FullPath;
                if (p.Length <= 52) return p;
                var segs = p.Split('\\');
                if (segs.Length <= 3) return p;
                string tail = segs[segs.Length - 2] + "\\" + segs[segs.Length - 1];
                string head = segs[0] + (segs.Length > 1 ? "\\" + segs[1] : "");
                return head + "\\...\\" + tail;
            }
        }

        public bool IsBold => !IsNavigational && SafetyLevel != CleanupSafety.Uncertain;
        public bool CanDelete => !IsNavigational && SafetyLevel != CleanupSafety.Uncertain && !_isKept;
        public bool IsKept
        {
            get => _isKept;
            set { _isKept = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanDelete)); OnPropertyChanged(nameof(KeepIcon)); OnPropertyChanged(nameof(KeepTooltip)); }
        }
        public string KeepIcon => (!IsNavigational && _isKept) ? "\U0001F512" : "";
        public string KeepTooltip => IsNavigational ? "" : (_isKept ? "Marcado como Mantido — clique para desmarcar" : "Clique para marcar como Mantido (não será deletado)");
        public string SafetyIcon => IsNavigational ? "\U0001F536" : SafetyLevel switch
        {
            CleanupSafety.Safe => "\U0001F7E2",
            CleanupSafety.Moderate => "\U0001F7E1",
            _ => "\U0001F534"
        };
        public string SafetyTooltip => IsNavigational
            ? "Apenas navegação — não será deletado"
            : SafetyLevel switch
            {
                CleanupSafety.Safe => "Seguro — pertence ao programa",
                CleanupSafety.Moderate => "Provável — será deletado",
                _ => "Informativo — não será deletado. Marcado como Mantido por padrão"
            };

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? n = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public class JunkDetailItem : INotifyPropertyChanged
    {
        private bool _isSelected = true;

        public string Path { get; set; } = "";
        public string DisplayPath
        {
            get
            {
                const string sharedPrefix = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs\#VALUE#";
                return Path.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase)
                    ? "SharedDLLs value: " + Path[sharedPrefix.Length..]
                    : Path;
            }
        }
        public bool IsFile { get; set; }
        public bool CanDelete { get; set; } = true;
        public CleanupSafety Safety { get; set; } = CleanupSafety.Moderate;
        public bool IsHeuristic { get; set; }

        public string SafetyIcon => IsHeuristic ? "\u26D4" : Safety switch
        {
            CleanupSafety.Safe => "\U0001F7E2",
            CleanupSafety.Moderate => "\U0001F7E1",
            _ => "\U0001F534"
        };
        public string SafetyTooltip => IsHeuristic
            ? "Heurístico — encontrado apenas após desinstalação (menor confiança)"
            : Safety switch
            {
                CleanupSafety.Safe => "Vínculo forte com o aplicativo; caminho específico",
                CleanupSafety.Moderate => "Correspondência provável; revise antes de remover",
                _ => "Informativo — não recomendado deletar"
            };

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? n = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public class LeftoverJunkItem : INotifyPropertyChanged
    {
        private bool _isExpanded;

        public string AppName { get; set; } = "";
        public string InstallLocation { get; set; } = "";
        public DateTime Date { get; set; }
        public bool IsCurrentlyInstalled { get; set; }
        public string DateString => Date.ToString("g");
        public string ExpandIcon => IsExpanded ? "\u25BC" : "\u25B6";

        public List<JunkDetailItem> Files { get; set; } = new();
        public List<JunkDetailItem> Registry { get; set; } = new();
        public int BaselineFileCount { get; set; }
        public int BaselineRegistryCount { get; set; }

        public string SelectionSummary
        {
            get
            {
                int fSel = Files.Count(f => f.IsSelected && f.CanDelete);
                int rSel = Registry.Count(r => r.IsSelected && r.CanDelete);
                int fTotal = Files.Count(f => f.CanDelete);
                int rTotal = Registry.Count(r => r.CanDelete);
                int confirmed = Files.Count(f => !f.IsHeuristic) + Registry.Count(r => !r.IsHeuristic);
                int heuristic = Files.Count(f => f.IsHeuristic) + Registry.Count(r => r.IsHeuristic);
                return $"{fSel + rSel}/{fTotal + rTotal} sel | {confirmed} conf, {heuristic} heur";
            }
        }

        public int SelectedCount => Files.Count(f => f.IsSelected && f.CanDelete) + Registry.Count(r => r.IsSelected && r.CanDelete);
        public int TotalSelectableCount => Files.Count(f => f.CanDelete) + Registry.Count(r => r.CanDelete);
        public string ItemsCount => $"{Files.Count} arquivo(s), {Registry.Count} registro(s)";

        public bool IsExpanded
        {
            get => _isExpanded;
            set { _isExpanded = value; OnPropertyChanged(); OnPropertyChanged(nameof(ExpandIcon)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? n = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public class ProgramViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public ProgramViewModel(RegistryProgram program)
        {
            DisplayName = program.DisplayName;
            Publisher = program.Publisher;
            DisplayVersion = program.DisplayVersion;
            InstallLocation = program.InstallLocation;
            UninstallString = program.UninstallString;
            QuietUninstallString = program.QuietUninstallString;
            InstallDate = program.InstallDate;
            InstallDateSource = program.InstallDateSource;
            InstallDateLoading = string.IsNullOrWhiteSpace(program.InstallDate);
            EstimatedSize = program.EstimatedSize;
            DisplayIcon = program.DisplayIcon;
            AboutUrl = program.AboutUrl;
            IsProtected = program.IsProtected;
            IsSystemComponent = program.IsSystemComponent;
            Is64Bit = program.Is64Bit;
            RegistryPath = program.RegistryPath;
            RegistryKeyName = program.RegistryKeyName;
            Icon = null;
        }

        private string _publisher = "";
        private string _displayVersion = "";
        private string _installLocation = "";
        private string _installDate = "";
        private string _installDateSource = "";
        private bool _installDateLoading;
        private string _estimatedSize = "";
        private BitmapSource? _icon;
        private string _sortMeta = "";
        private string _sortMetaLabel = "";
        private string _sortMetaTooltip = "";
        private SolidColorBrush _sortMetaBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
        private long? _folderSizeBytes;
        private string _sizeSource = "";
        private bool _missingOnDisk;

        /// <summary>
        /// Registro aponta para uma pasta que nao existe mais (app desinstalado).
        /// A UI mostra "nao encontrado" em vez de um "-" sem explicacao.
        /// </summary>
        public bool MissingOnDisk
        {
            get => _missingOnDisk;
            set { if (_missingOnDisk == value) return; _missingOnDisk = value; OnPropertyChanged(nameof(MissingOnDisk)); }
        }

        public string DisplayName { get; set; }

        public string Publisher
        {
            get => _publisher;
            set { if (_publisher == value) return; _publisher = value; OnPropertyChanged(nameof(Publisher)); }
        }

        public string DisplayVersion
        {
            get => _displayVersion;
            set { if (_displayVersion == value) return; _displayVersion = value; OnPropertyChanged(nameof(DisplayVersion)); }
        }

        public string InstallLocation
        {
            get => _installLocation;
            set { if (_installLocation == value) return; _installLocation = value; OnPropertyChanged(nameof(InstallLocation)); }
        }

        public string UninstallString { get; set; }
        public string QuietUninstallString { get; set; }

        public string InstallDate
        {
            get => _installDate;
            set { if (_installDate == value) return; _installDate = value; OnPropertyChanged(nameof(InstallDate)); }
        }

        public string InstallDateSource
        {
            get => _installDateSource;
            set { if (_installDateSource == value) return; _installDateSource = value; OnPropertyChanged(nameof(InstallDateSource)); }
        }

        public bool InstallDateLoading
        {
            get => _installDateLoading;
            set { if (_installDateLoading == value) return; _installDateLoading = value; OnPropertyChanged(nameof(InstallDateLoading)); }
        }

        public string EstimatedSize
        {
            get => _estimatedSize;
            set { if (_estimatedSize == value) return; _estimatedSize = value; OnPropertyChanged(nameof(EstimatedSize)); }
        }

        public string DisplayIcon { get; set; }
        public string AboutUrl { get; set; }
        public bool IsProtected { get; set; }
        public bool IsSystemComponent { get; set; }
        public bool Is64Bit { get; set; }
        public string RegistryPath { get; set; }
        public string RegistryKeyName { get; set; }

        public BitmapSource? Icon
        {
            get => _icon;
            set { if (ReferenceEquals(_icon, value)) return; _icon = value; OnPropertyChanged(nameof(Icon)); }
        }

        public bool IsSelected { get; set; }

        // Ordenacao atual: o valor (tamanho/data) exibido logo antes do nome.
        public string SortMeta
        {
            get => _sortMeta;
            set { if (_sortMeta == value) return; _sortMeta = value; OnPropertyChanged(nameof(SortMeta)); }
        }

        public string SortMetaLabel
        {
            get => _sortMetaLabel;
            set { if (_sortMetaLabel == value) return; _sortMetaLabel = value; OnPropertyChanged(nameof(SortMetaLabel)); }
        }

        public string SortMetaTooltip
        {
            get => _sortMetaTooltip;
            set { if (_sortMetaTooltip == value) return; _sortMetaTooltip = value; OnPropertyChanged(nameof(SortMetaTooltip)); }
        }

        public SolidColorBrush SortMetaBrush
        {
            get => _sortMetaBrush;
            set { if (ReferenceEquals(_sortMetaBrush, value)) return; _sortMetaBrush = value; OnPropertyChanged(nameof(SortMetaBrush)); }
        }

        // Tamanho medido no disco via MFT (quando o registro nao declara EstimatedSize).
        public long? FolderSizeBytes
        {
            get => _folderSizeBytes;
            set { if (_folderSizeBytes == value) return; _folderSizeBytes = value; OnPropertyChanged(nameof(FolderSizeBytes)); }
        }

        public string SizeSource
        {
            get => _sizeSource;
            set { if (_sizeSource == value) return; _sizeSource = value; OnPropertyChanged(nameof(SizeSource)); }
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class PortableDetectedViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public PortableDetectedViewModel(PortableAppEntry entry)
        {
            Name = entry.Name;
            FolderPath = entry.FolderPath;
            MainExecutable = entry.MainExecutable;
            TotalSizeBytes = entry.TotalSizeBytes;
            TotalSizeFormatted = entry.TotalSizeFormatted;
            LastModified = entry.LastModified;
            Confidence = entry.Confidence;
            ConfidenceLabel = entry.ConfidenceLabel;
        }

        public string Name { get; set; }
        public string FolderPath { get; set; }
        public string MainExecutable { get; set; }
        public long TotalSizeBytes { get; set; }
        public string TotalSizeFormatted { get; set; }
        public DateTime LastModified { get; set; }
        public int Confidence { get; set; }
        public string ConfidenceLabel { get; set; }
        public bool IsSelected { get; set; }

        private object? _icon;
        public object? Icon
        {
            get => _icon;
            set { _icon = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon))); }
        }

        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
