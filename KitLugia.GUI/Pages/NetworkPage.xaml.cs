using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KitLugia.Core;
using KitLugia.GUI.Controls;
using KitLugia.GUI.Helpers;

using Color = System.Windows.Media.Color;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

#pragma warning disable CS4014
using Brushes = System.Windows.Media.Brushes;
using ToolTip = System.Windows.Controls.ToolTip;

namespace KitLugia.GUI.Pages
{
    public partial class NetworkPage : Page
    {
        private bool _isLoading = true;
        private bool _dnsRefreshing;      // reentrância do refresh de DNS (timer 10s) - NÃO bloqueia os toggles
        private bool _refreshingAdapters; // guarda anti-reentrância: ListPhysicalAdapters (WMI) pode demorar > 3s
        private bool _timersStarted;      // Loaded pode disparar mais de uma vez: não duplicar timers
        private bool _cleanedUp;
        private readonly CancellationTokenSource _lifetimeCts = new();
        private readonly SolidColorBrush _colorActive = new SolidColorBrush(Color.FromRgb(108, 203, 95));
        private readonly SolidColorBrush _colorDefault = new SolidColorBrush(Color.FromRgb(150, 150, 150));
        private readonly SolidColorBrush _colorWarning = new SolidColorBrush(Color.FromRgb(244, 129, 32));
        private readonly SolidColorBrush _colorError = new SolidColorBrush(Color.FromRgb(244, 67, 54));

        private List<AdapterManager.NetworkAdapterInfo> _physicalAdapters = new();
        private string _generatedMac = "";
        private DispatcherTimer? _refreshTimer; // nullable: Cleanup zera (convenção) + sem CS8618/CS8625
        private DispatcherTimer? _dnsTimer;
        private DateTime _lastRefreshTime = DateTime.MinValue;

        public NetworkPage()
        {
            InitializeComponent();
            NormalizarCampoDnsVazio(TxtCustomDnsPrimary);
            NormalizarCampoDnsVazio(TxtCustomDnsSecondary);
            _ = LoadAllDataAsync();
            this.Loaded += NetworkPage_Loaded;
            this.Unloaded += NetworkPage_Unloaded;
        }

        /// <summary>
        /// Campo de DNS com só espaços é "vazio" para o usuário, mas o placeholder do
        /// DnsPlaceholderTextBoxStyle só aparece com Text vazio — com " " o campo ficava
        /// sem nenhuma dica na tela (parecia quebrado). Ao perder o foco, whitespace vira ""
        /// e o placeholder volta. O texto digitado de verdade nunca é tocado.
        /// </summary>
        private static void NormalizarCampoDnsVazio(System.Windows.Controls.TextBox tb)
        {
            tb.LostFocus += (_, _) =>
            {
                if (!string.IsNullOrEmpty(tb.Text) && string.IsNullOrWhiteSpace(tb.Text))
                    tb.Text = string.Empty;
            };
        }

        private void NetworkPage_Loaded(object sender, RoutedEventArgs e)
        {
            StartRefreshTimers();
        }

        private async void RefreshAdapterStatusTimer_Tick(object? sender, EventArgs e)
        {
            try { await RefreshAdapterStatus(cancellationToken: _lifetimeCts.Token); }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private async void RefreshDnsStatusTimer_Tick(object? sender, EventArgs e)
        {
            try { await RefreshDnsStatus(_lifetimeCts.Token); }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }
        private async Task LoadAllDataAsync()
        {
            var cancellationToken = _lifetimeCts.Token;
            try
            {
                SetRefreshIndicator("Carregando...");
                var adapterTask = LoadAdapterInfoAsync(cancellationToken);
                var dnsTask = LoadStatus(cancellationToken);
                var settingsTask = LoadNetworkSettingsAsync(cancellationToken);
                await Task.WhenAll(adapterTask, dnsTask, settingsTask);
                cancellationToken.ThrowIfCancellationRequested();
                SetRefreshIndicator("OK");

                // Benchmark automático UMA vez ao abrir a página (sem esperar clique).
                // O benchmark e independente do carregamento dos toggles: nao manter
                // _isLoading=true enquanto os 26 provedores DNS terminam de responder.
                _ = RunBenchmarkAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Navegação para outra página: descarta o carregamento sem exibir erro.
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                Logger.Log($"[NETWORK] Erro ao carregar dados da página: {ex.Message}");
                SetRefreshIndicator("Erro");
            }
            finally
            {
                // SEMPRE libera os toggles: sem o finally, uma exceção deixaria
                // _isLoading=true para sempre e todos os toggles mortos.
                _isLoading = false;
            }
        }

        /// <summary>Benchmark DNS compartilhado (load automático + botão "Testar Novamente").</summary>
        private async Task RunBenchmarkAsync(CancellationToken cancellationToken)
        {
            if (_benchmarkRunning || cancellationToken.IsCancellationRequested) return; // single-flight
            _benchmarkRunning = true;
            try
            {
                BtnBenchmarkDns.IsEnabled = false;
                PgbBenchmark.Visibility = Visibility.Visible;
                TxtBenchmarkStatus.Text = "Testando provedores DNS (melhor de 3 pings)...";

                var providers = DnsBenchmark.GetDefaultProviders();
                DnsProviderList.ItemsSource = providers;

                // SPINNER INDIVIDUAL: BenchmarkAsync atualiza TestState por item ao vivo
                // (INotifyPropertyChanged). A lista NÃO é reordenada durante o teste —
                // só ao final, quando os resultados são reatribuídos.
                var results = await DnsBenchmark.BenchmarkAsync(providers, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                // Marca o provedor atual ANTES de exibir (badge "EM USO" na linha).
                var dnsInfo = await Task.Run(() => Toolbox.GetActiveDnsInfo());
                cancellationToken.ThrowIfCancellationRequested();
                DnsBenchmark.MarkCurrentProvider(results, dnsInfo.DnsIp);

                // Reordena (verde -> vermelho) só AGORA, com fade suave.
                DnsProviderList.ItemsSource = null;
                DnsProviderList.ItemsSource = results;
                PgbBenchmark.Visibility = Visibility.Collapsed;

                // Ranking final usa RESOLUÇÃO REAL quando disponível, senão ICMP.
                var fastest = results
                    .OrderBy(p => p.ResolveMs >= 0 ? p.ResolveMs : (p.LatencyMs >= 0 ? p.LatencyMs : double.MaxValue))
                    .FirstOrDefault(p => p.ResolveMs >= 0 || p.LatencyMs >= 0);
                var failedCount = results.Count(p => p.LatencyMs < 0 && p.ResolveMs < 0);
                if (fastest != null)
                {
                    double bestMs = fastest.ResolveMs >= 0 ? fastest.ResolveMs : fastest.LatencyMs;
                    string kind = fastest.ResolveMs >= 0 ? "resolução real" : "ICMP";
                    TxtBenchmarkStatus.Text = $"Teste conclu\u00eddo! Mais r\u00e1pido: {fastest.Name} ({bestMs:F0} ms, por {kind})" +
                        (failedCount > 0 ? $" · {failedCount} sem resposta" : "");
                }
                else
                    TxtBenchmarkStatus.Text = "Nenhum DNS respondeu ao teste (verifique a conex\u00e3o).";
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                Logger.Log($"[NETWORK] Erro no benchmark DNS: {ex.Message}");
                TxtBenchmarkStatus.Text = $"Erro: {ex.Message}";
                if (Application.Current.MainWindow is MainWindow mwErr)
                    mwErr.ShowError("BENCHMARK DNS", ex.Message);
            }
            finally
            {
                if (!cancellationToken.IsCancellationRequested && !_cleanedUp)
                {
                    PgbBenchmark.Visibility = Visibility.Collapsed;
                    BtnBenchmarkDns.IsEnabled = true;
                }
                _benchmarkRunning = false;
            }
        }

        private bool _benchmarkRunning;

        private void StartRefreshTimers()
        {
            if (_timersStarted) return; // evita timers duplicados se Loaded disparar de novo
            _timersStarted = true;

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _refreshTimer.Tick += RefreshAdapterStatusTimer_Tick;
            _refreshTimer.Start();

            _dnsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _dnsTimer.Tick += RefreshDnsStatusTimer_Tick;
            _dnsTimer.Start();
        }

        private void SetRefreshIndicator(string message)
        {
            try
            {
                if (TxtRefreshStatus == null) return;
                TxtRefreshStatus.Text = message;
                if (message == "OK")
                    TxtRefreshStatus.Foreground = _colorDefault;
                else if (message == "Carregando..." || message.Contains("..."))
                    TxtRefreshStatus.Foreground = _colorWarning;
                else
                    TxtRefreshStatus.Foreground = _colorDefault;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private async Task RefreshDnsStatus(CancellationToken cancellationToken = default)
        {
            if (_dnsRefreshing || cancellationToken.IsCancellationRequested) return;
            _dnsRefreshing = true;
            try
            {
                var dnsInfo = await Task.Run(() => Toolbox.GetActiveDnsInfo());
                cancellationToken.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!cancellationToken.IsCancellationRequested && !_cleanedUp)
                        UpdateDnsUi(dnsInfo.Provider, dnsInfo.DnsIp);
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            finally { _dnsRefreshing = false; }
        }

        private async Task LoadAdapterInfoAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var (adapterName, adapterType, description, adapterGuid) = await Task.Run(() => Toolbox.GetAdapterWithHighestUsage());
                cancellationToken.ThrowIfCancellationRequested();

                if (TxtAdapterInfo != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (cancellationToken.IsCancellationRequested || _cleanedUp) return;
                        if (adapterName == "Erro" || adapterName == "Desconhecido")
                            TxtAdapterInfo.Text = "N\u00e3o foi poss\u00edvel detectar adaptador de rede";
                        else
                            TxtAdapterInfo.Text = $"{adapterType}: {adapterName}\n{description}\n\U0001f4e1 Adaptador principal detectado";
                    });
                }

                _physicalAdapters = await Task.Run(() => AdapterManager.ListPhysicalAdapters());
                cancellationToken.ThrowIfCancellationRequested();

                if (CmbNetworkAdapter != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (cancellationToken.IsCancellationRequested || _cleanedUp) return;
                        CmbNetworkAdapter.Items.Clear();
                        PopulateAdapterComboBox();
                        // Sempre ≥ 1 item (placeholder "Nenhum adaptador..." quando vazio) —
                        // selecionar o placeholder dispara o else do SelectionChanged e
                        // zera os labels (antes ficavam "Verificando..." para sempre).
                        CmbNetworkAdapter.SelectedIndex = 0;
                    });
                }
            }
            catch
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (TxtAdapterInfo != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtAdapterInfo.Text = "Erro ao carregar adaptadores de rede";
                    });
                }
            }
        }

        private void PopulateAdapterComboBox()
        {
            CmbNetworkAdapter.Items.Clear();
            if (_physicalAdapters.Count == 0)
            {
                CmbNetworkAdapter.Items.Add("Nenhum adaptador f\u00edsico encontrado");
            }
            else
            {
                foreach (var adp in _physicalAdapters)
                {
                    var statusIcon = adp.IsUp ? "\u25CF" : "\u25CB";
                    var macDisplay = !string.IsNullOrEmpty(adp.CurrentMac)
                        ? $" [{FormatMacDisplay(adp.CurrentMac)}]" : "";
                    CmbNetworkAdapter.Items.Add($"{statusIcon} {adp.Description}{macDisplay}");
                }
            }
        }

        private void UpdateAdapterInfoDisplay(int index)
        {
            if (index < 0 || index >= _physicalAdapters.Count)
            {
                TxtAdapterStatus.Text = "N\u00e3o dispon\u00edvel";
                AdapterStatusIndicator.Background = _colorDefault;
                TxtCurrentMac.Text = "---";
                BtnApplyMac.IsEnabled = false;
                BtnRestoreMac.IsEnabled = false;
                if (TxtSelectedAdapterForControl != null)
                    TxtSelectedAdapterForControl.Text = "Selecione um adaptador de rede";
                return;
            }

            var adp = _physicalAdapters[index];

            AdapterStatusIndicator.Background = adp.IsUp ? _colorActive : _colorError;
            TxtAdapterStatus.Text = adp.IsUp ? "Ativo" : "Inativo";
            TxtAdapterStatus.Foreground = adp.IsUp ? _colorActive : _colorError;

            if (!string.IsNullOrEmpty(adp.CurrentMac))
            {
                TxtCurrentMac.Text = FormatMacDisplay(adp.CurrentMac);
                TxtCurrentMac.Foreground = _colorActive;
            }
            else
            {
                TxtCurrentMac.Text = "N\u00e3o detectado (padr\u00e3o da placa)";
                TxtCurrentMac.Foreground = _colorDefault;
            }

            var info = $"MAC: {(string.IsNullOrEmpty(adp.CurrentMac) ? "---" : FormatMacDisplay(adp.CurrentMac))}";
            if (!string.IsNullOrEmpty(adp.PermanentMac))
                info += $"  |  F\u00e1brica: {FormatMacDisplay(adp.PermanentMac)}";
            if (adp.SupportsSpoofing)
                info += "  |  \u2705 Suporta spoof";
            else
                info += "  |  \u26A0\uFE0F Pode n\u00e3o aceitar spoof";
            TxtAdapterMac.Text = info;

            if (TxtSelectedAdapterForControl != null)
            {
                var statusEmoji = adp.IsUp ? "\u2705" : "\u274C";
                TxtSelectedAdapterForControl.Text = $"{statusEmoji} {adp.Description}  |  {adp.ConnectionName}";
                TxtSelectedAdapterForControl.Foreground = adp.IsUp ? _colorActive : _colorError;
            }
        }

        private void SetProcessingState(string message)
        {
            AdapterStatusIndicator.Background = _colorWarning;
            TxtAdapterStatus.Text = message;
            TxtAdapterStatus.Foreground = _colorWarning;
        }

        private string FormatMacDisplay(string mac)
        {
            var clean = mac.Replace("-", "").Replace(":", "").ToUpper();
            if (clean.Length != 12) return mac;
            return string.Join(":", Enumerable.Range(0, 6).Select(i => clean.Substring(i * 2, 2)));
        }

        private async Task LoadNetworkSettingsAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var (ctcp, rss, taskOffload, networkThrottling, interruptModeration, nagle, tcpRegistry) = await Task.Run(() =>
                (
                    Toolbox.IsCTCPConfigured(),
                    Toolbox.IsRSSEnabled(),
                    Toolbox.IsTaskOffloadEnabled(),
                    SystemTweaks.IsNetworkThrottlingDisabled(),
                    Toolbox.IsInterruptModerationDisabled(),
                    Toolbox.IsNagleAlgorithmDisabled(),
                    Toolbox.IsTcpRegistryTweaksApplied()
                ));
                cancellationToken.ThrowIfCancellationRequested();

                await Dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || _cleanedUp) return;
                    ChkCTCP.IsChecked = ctcp;
                    UpdateLabel(StatusCTCP, ctcp, "Ativo", "Padr\u00e3o");

                    ChkRSS.IsChecked = rss;
                    UpdateLabel(StatusRSS, rss, "Ativo", "Padr\u00e3o");

                    ChkTaskOffload.IsChecked = taskOffload;
                    UpdateLabel(StatusTaskOffload, taskOffload, "Ativo", "Padr\u00e3o");

                    ChkNetworkThrottling.IsChecked = networkThrottling;
                    UpdateLabel(StatusNetworkThrottling, networkThrottling, "Desativado", "Padr\u00e3o");

                    ChkInterruptModeration.IsChecked = interruptModeration;
                    UpdateLabel(StatusInterruptModeration, interruptModeration, "Desativado", "Padr\u00e3o");

                    ChkNagle.IsChecked = nagle;
                    UpdateLabel(StatusNagle, nagle, "Desativado", "Padr\u00e3o");

                    ChkTcpRegistry.IsChecked = tcpRegistry;
                    UpdateLabel(StatusTcpRegistry, tcpRegistry, "Ativo", "Padr\u00e3o");
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private void UpdateLabel(TextBlock label, bool isActive, string activeText, string defaultText)
        {
            if (label == null) return;
            label.Text = isActive ? activeText : defaultText;
            label.Foreground = isActive ? _colorActive : _colorDefault;
        }

        private void CmbNetworkAdapter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbNetworkAdapter == null || CmbNetworkAdapter.SelectedIndex < 0) return;

            var idx = CmbNetworkAdapter.SelectedIndex;
            if (idx >= 0 && idx < _physicalAdapters.Count)
            {
                var adp = _physicalAdapters[idx];
                if (TxtAdapterInfo != null)
                {
                    var statusIcon = adp.IsUp ? "\u2705" : "\u274C";
                    TxtAdapterInfo.Text = $"{statusIcon} {adp.Description}\n\U0001F4E1 Conex\u00e3o: {adp.ConnectionName}";
                }
                UpdateAdapterInfoDisplay(idx);
            }
            else
            {
                if (TxtAdapterInfo != null)
                    TxtAdapterInfo.Text = "\u26A0\uFE0F Nenhum adaptador f\u00edsico encontrado\nVerifique seus adaptadores de rede";
                UpdateAdapterInfoDisplay(-1); // placeholder: zera status/MAC/botões em vez de deixar "Verificando..."
            }
        }

        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            _lifetimeCts.Cancel();
            _refreshTimer?.Stop();
            if (_refreshTimer != null)
                _refreshTimer.Tick -= RefreshAdapterStatusTimer_Tick;
            _refreshTimer = null;
            _dnsTimer?.Stop();
            if (_dnsTimer != null)
                _dnsTimer.Tick -= RefreshDnsStatusTimer_Tick;
            _dnsTimer = null;
            _timersStarted = false; // página reativada pode recriar os timers
            this.Loaded -= NetworkPage_Loaded;
            this.Unloaded -= NetworkPage_Unloaded;
            this.DataContext = null;
        }

        private void NetworkPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private async Task LoadStatus(CancellationToken cancellationToken = default)
        {
            try
            {
                var dnsInfo = await Task.Run(() => Toolbox.GetActiveDnsInfo());
                cancellationToken.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!cancellationToken.IsCancellationRequested && !_cleanedUp)
                        UpdateDnsUi(dnsInfo.Provider, dnsInfo.DnsIp);
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private void UpdateDnsUi(string provider, string ip)
        {
            if (BtnCloudflare == null) return;

            BtnCloudflare.Tag = null;
            BtnGoogle.Tag = null;
            BtnDhcp.Tag = null;

            // Nome amigável direto do Core (reconhece TODOS os provedores do benchmark).
            bool isDhcp = provider.StartsWith("Autom", StringComparison.OrdinalIgnoreCase) || ip == "N/A";
            TxtCurrentDnsIp.Text = isDhcp ? "Automático / DHCP" : $"{provider} ({ip})";
            TxtCurrentDnsIp.Foreground = _colorDefault;

            if (isDhcp) { BtnDhcp.Tag = "Selected"; TxtCurrentDnsIp.Foreground = _colorActive; }
            else if (provider.ToUpper().Contains("CLOUDFLARE")) { BtnCloudflare.Tag = "Selected"; TxtCurrentDnsIp.Foreground = _colorActive; }
            else if (provider.ToUpper().Contains("GOOGLE")) { BtnGoogle.Tag = "Selected"; TxtCurrentDnsIp.Foreground = _colorActive; }
            else { TxtCurrentDnsIp.Foreground = _colorWarning; }

            // Reflete o provedor em uso na lista do benchmark (badge "EM USO").
            if (DnsProviderList?.ItemsSource is List<DnsProvider> list)
            {
                DnsBenchmark.MarkCurrentProvider(list, ip);
                DnsProviderList.Items.Refresh();
            }
        }

        // UpdateLabel(label, bool) genérico removido: só a versão com textos
        // (label, isActive, activeText, defaultText) é usada — a antiga era dead code.

        // =========================================================
        // SEÇÃO: DNS
        // =========================================================
        private async Task ApplyDns(string provider)
        {
            if (!(Application.Current.MainWindow is MainWindow mw)) return;

            string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"Configurando DNS {provider}", "Network");

            mw.ShowInfo("DNS", $"Configurando {provider}...");
            var result = await Task.Run(() => Toolbox.SetDns(provider));

            Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);

            if (result.Success) mw.ShowSuccess("SUCESSO", result.Message);
            else mw.ShowError("ERRO", result.Message);

            LoadStatus(_lifetimeCts.Token);
        }

        private void BtnDnsCloudflare_Click(object sender, RoutedEventArgs e) => ApplyDns("Cloudflare");
        private void BtnDnsGoogle_Click(object sender, RoutedEventArgs e) => ApplyDns("Google");
        private void BtnDnsReset_Click(object sender, RoutedEventArgs e) => ApplyDns("DHCP");

        private void BtnBenchmarkDns_Click(object sender, RoutedEventArgs e) => _ = RunBenchmarkAsync(_lifetimeCts.Token);

        private async void BtnApplyDnsProvider_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is System.Windows.Controls.Button btn && btn.Tag is DnsProvider provider)
                {
                    if (!(Application.Current.MainWindow is MainWindow mainWin)) return;
                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask($"DNS: {provider.Name}", "Network");
                    mainWin.ShowInfo("DNS", $"Aplicando {provider.Name} ({provider.Primary})...");
                    var result = await Task.Run(() => Toolbox.SetCustomDns(provider.Primary, provider.Secondary));
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);
                    if (result.Success) mainWin.ShowSuccess("SUCESSO", result.Message);
                    else mainWin.ShowError("ERRO", result.Message);
                    LoadStatus(_lifetimeCts.Token);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnApplyDnsProvider_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        private async void BtnApplyCustomDns_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var primary = TxtCustomDnsPrimary.Text?.Trim();
                var secondary = TxtCustomDnsSecondary.Text?.Trim();

                if (string.IsNullOrEmpty(primary))
                {
                    if (Application.Current.MainWindow is MainWindow m)
                        m.ShowError("DNS", "Digite o IP do DNS primário.");
                    return;
                }
                // Validação ANTES de chamar o Core (o Core valida de novo — defesa em profundidade).
                if (!System.Net.IPAddress.TryParse(primary, out _))
                {
                    if (Application.Current.MainWindow is MainWindow m)
                        m.ShowError("DNS", $"IP inválido: '{primary}'. Use um IPv4/IPv6 válido (ex: 1.1.1.1).");
                    return;
                }
                if (!string.IsNullOrEmpty(secondary) && !System.Net.IPAddress.TryParse(secondary, out _))
                {
                    if (Application.Current.MainWindow is MainWindow m)
                        m.ShowError("DNS", $"IP secundário inválido: '{secondary}'. Deixe vazio ou use um IP válido.");
                    return;
                }

                if (!(Application.Current.MainWindow is MainWindow mw)) return;
                string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("DNS Customizado", "Network");
                mw.ShowInfo("DNS", $"Aplicando DNS customizado ({primary})...");
                var result = await Task.Run(() => Toolbox.SetCustomDns(primary, secondary));
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);
                if (result.Success) mw.ShowSuccess("SUCESSO", result.Message);
                else mw.ShowError("ERRO", result.Message);
                LoadStatus(_lifetimeCts.Token);
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnApplyCustomDns_Click: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow mwErr)
                    mwErr.ShowError("DNS CUSTOMIZADO", ex.Message);
            }
        }

        private async void BtnFlushDns_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    string taskId = Services.BackgroundTaskTracker.Instance.RegisterTask("Limpando Cache DNS", "Network");
                    var result = await Task.Run(() => Toolbox.FlushDnsCache());
                    Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, result.Success, result.Message);
                    if (result.Success)
                        mw.ShowSuccess("CACHE", result.Message);
                    else
                        mw.ShowError("CACHE", result.Message); // antes mostrava SUCESSO mesmo falhando
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnFlushDns_Click: {ex.Message}");
            }
        }

        private async void BtnCleanNetworkSafe_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (!await mw.ShowConfirmationDialog(
                    "Limpeza Segura de Rede\n\n" +
                    "Isso ir\u00e1 executar:\n" +
                    "\u2022 ipconfig /flushdns (limpar cache DNS)\n" +
                    "\u2022 netsh winsock reset (resetar Winsock)\n" +
                    "\u2022 netsh int ip reset (resetar TCP/IP)\n" +
                    "\u2022 arp -d * (esvaziar tabela ARP)\n" +
                    "\u2022 netsh winhttp reset proxy (remover proxy)\n" +
                    "\u2022 cmdkey /delete:* (limpar credenciais salvas)\n" +
                    "\u2022 certutil -urlcache * delete (limpar cache SSL)\n\n" +
                    "Reverte a rede ao padr\u00e3o do Windows (Winsock/TCP-IP s\u00e3o\n" +
                    "reescritos - reinicie o PC para efeito completo).\n" +
                    "Deseja continuar?"))
                    return;

                mw.ShowInfo("LIMPEZA", "Executando limpeza segura de rede...");
                var (ok, msg) = await Task.Run(() => Toolbox.CleanNetworkSafe());
                if (ok) mw.ShowSuccess("LIMPEZA", msg);
                else mw.ShowError("LIMPEZA", msg);
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnCleanNetworkSafe_Click: {ex.Message}");
            }
        }

        private async void BtnCleanNetworkFull_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (!await mw.ShowConfirmationDialog(
                    "\u26A0\uFE0F LIMPEZA COMPLETA DE REDE \u26A0\uFE0F\n\n" +
                    "Isso ir\u00e1 executar TUDO da limpeza segura, MAIS:\n\n" +
                    "\u2022 netsh advfirewall reset\n" +
                    "   \u2192 RESTAURA O FIREWALL DO ZERO\n" +
                    "   \u2192 Remove TODAS as regras personalizadas\n" +
                    "   \u2192 Regras de apps, jogos, antiv\u00edrus, VPNs ser\u00e3o PERDIDAS\n" +
                    "   \u2192 Firewall volta ao estado original de f\u00e1brica\n\n" +
                    "Recomendado apenas para casos extremos (ex: captcha infinito,\n" +
                    "rede muito suja, problemas persistentes ap\u00f3s limpeza segura).\n\n" +
                    "Tem certeza que deseja continuar?"))
                    return;

                if (!await mw.ShowConfirmationDialog(
                    "\u26A0\uFE0F CONFIRMA\u00c7\u00c3O FINAL \u26A0\uFE0F\n\n" +
                    "VOC\u00ca EST\u00c1 PRESTES A RESETAR COMPLETAMENTE O FIREWALL.\n\n" +
                    "Isso pode afetar programas que dependem de regras de firewall\n" +
                    "personalizadas (jogos, servidores, VPNs, emuladores).\n\n" +
                    "Deseja realmente prosseguir?"))
                    return;

                mw.ShowInfo("LIMPEZA TOTAL", "Executando limpeza completa de rede...");
                var (okFull, msgFull) = await Task.Run(() => Toolbox.CleanNetworkFull());
                if (okFull) mw.ShowSuccess("LIMPEZA TOTAL", msgFull);
                else mw.ShowError("LIMPEZA TOTAL", msgFull);
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnCleanNetworkFull_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        // =========================================================
        // SEÇÃO: CONTROLE DO ADAPTADOR (LIGAR/DESLIGAR/RESTART)
        // =========================================================
        private async void BtnEnableAdapter_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var (name, success) = GetSelectedAdapterConnectionName();
                if (!success) return;
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (!await mw.ShowConfirmationDialog(
                    $"Tem certeza que deseja ATIVAR o adaptador '{name}'?\n\n" +
                    $"Isso pode restaurar sua conex\u00e3o de rede."))
                    return;

                SetProcessingState("Ativando...");
                mw.ShowInfo("ATIVANDO", $"Ativando adaptador '{name}'...");
                var result = await Task.Run(() => AdapterManager.SetAdapterState(name, true));
                if (result.Success)
                {
                    mw.ShowSuccess("ATIVO", result.Message);
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);
                }
                else
                {
                    mw.ShowError("ERRO", result.Message);
                    SetProcessingState("Falha");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnEnableAdapter_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        private async void BtnDisableAdapter_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var (name, success) = GetSelectedAdapterConnectionName();
                if (!success) return;
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (!await mw.ShowConfirmationDialog(
                    $"Tem certeza que deseja DESLIGAR o adaptador '{name}'?\n\n" +
                    $"Voc\u00ea perder\u00e1 a conex\u00e3o de rede at\u00e9 reativ\u00e1-lo manualmente ou clicar em 'Ligar'."))
                    return;

                SetProcessingState("Desativando...");
                mw.ShowInfo("DESLIGANDO", $"Desativando adaptador '{name}'...");
                var result = await Task.Run(() => AdapterManager.SetAdapterState(name, false));
                if (result.Success)
                {
                    mw.ShowSuccess("DESATIVADO", result.Message);
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);
                }
                else
                {
                    mw.ShowError("ERRO", result.Message);
                    SetProcessingState("Falha");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnDisableAdapter_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        private async void BtnRestartAdapter_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var (name, success) = GetSelectedAdapterConnectionName();
                if (!success) return;
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (!await mw.ShowConfirmationDialog(
                    $"Tem certeza que deseja REINICIAR o adaptador '{name}'?\n\n" +
                    $"A conex\u00e3o ser\u00e1 interrompida por alguns segundos.\n" +
                    $"Aplicativos online podem ser temporariamente afetados."))
                    return;

                SetProcessingState("Reiniciando...");
                mw.ShowInfo("REINICIANDO", $"Reiniciando adaptador '{name}'...\nA conex\u00e3o ser\u00e1 interrompida por alguns segundos.");
                var result = await AdapterManager.RestartAdapterAsync(name);
                if (result.Success)
                {
                    mw.ShowSuccess("REINICIADO", result.Message);
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);
                }
                else
                {
                    mw.ShowError("ERRO", result.Message);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnRestartAdapter_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        private (string Name, bool Success) GetSelectedAdapterConnectionName()
        {
            if (CmbNetworkAdapter.SelectedIndex < 0 || CmbNetworkAdapter.SelectedIndex >= _physicalAdapters.Count)
            {
                if (Application.Current.MainWindow is MainWindow mw)
                    mw.ShowError("ATEN\u00c7\u00c3O", "Selecione um adaptador de rede f\u00edsico primeiro.");
                return ("", false);
            }
            return (_physicalAdapters[CmbNetworkAdapter.SelectedIndex].ConnectionName, true);
        }

        private async Task RefreshAdapterStatus(bool forceDelay = false, CancellationToken cancellationToken = default)
        {
            if (forceDelay)
                await Task.Delay(2000, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (_physicalAdapters.Count == 0) return;
            if (_refreshingAdapters) return; // tick anterior ainda rodando: não empilha

            _refreshingAdapters = true;
            try
            {
                var refreshed = await Task.Run(() => AdapterManager.ListPhysicalAdapters());
                cancellationToken.ThrowIfCancellationRequested();
                if (refreshed.Count == 0) return;

                await Dispatcher.InvokeAsync(() =>
                {
                var prevIndex = CmbNetworkAdapter.SelectedIndex;
                var prevName = prevIndex >= 0 && prevIndex < _physicalAdapters.Count
                    ? _physicalAdapters[prevIndex].ConnectionName : "";

                _physicalAdapters = refreshed;
                PopulateAdapterComboBox();

                // Tenta manter o mesmo adaptador selecionado pelo nome
                var newIndex = 0;
                if (!string.IsNullOrEmpty(prevName))
                {
                    for (int i = 0; i < _physicalAdapters.Count; i++)
                    {
                        if (_physicalAdapters[i].ConnectionName == prevName)
                        { newIndex = i; break; }
                    }
                }
                CmbNetworkAdapter.SelectedIndex = newIndex < _physicalAdapters.Count ? newIndex : 0;
                UpdateAdapterInfoDisplay(CmbNetworkAdapter.SelectedIndex);
                SetRefreshIndicator(DateTime.Now.ToString("HH:mm:ss"));
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            finally { _refreshingAdapters = false; }
        }

        // =========================================================
        // SEÇÃO: MAC SPOOFING
        // =========================================================
        private void BtnGenerateMac_Click(object sender, RoutedEventArgs e)
        {
            // Comportamento ORIGINAL/fallback: MAC aleatorio generico (02 + 5 bytes),
            // sem OUI de vendor — maxima compatibilidade.
            _generatedMac = AdapterManager.GenerateRandomMacPlain();
            var formatted = FormatMacDisplay(_generatedMac);
            TxtNewMac.Text = formatted;
            TxtNewMac.Foreground = _colorActive;
            BtnApplyMac.IsEnabled = true;
            BtnApplyMacText.Text = "\u2705  Aplicar MAC + Reiniciar"; // limpa "MAC detectado!" de auto-detect anterior

            if (Application.Current.MainWindow is MainWindow mw)
                mw.ShowSuccess("MAC GERADO", $"Novo MAC: {formatted}");
        }

        private async void BtnApplyMac_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (string.IsNullOrEmpty(_generatedMac))
                {
                    mw.ShowError("ATEN\u00c7\u00c3O", "Clique em 'Gerar Novo MAC' primeiro.");
                    return;
                }

                if (CmbNetworkAdapter.SelectedIndex < 0 || CmbNetworkAdapter.SelectedIndex >= _physicalAdapters.Count)
                {
                    mw.ShowError("ATEN\u00c7\u00c3O", "Selecione um adaptador de rede f\u00edsico primeiro.");
                    return;
                }

                var adp = _physicalAdapters[CmbNetworkAdapter.SelectedIndex];
                var formattedMac = FormatMacDisplay(_generatedMac);
                var currentMacBefore = FormatMacDisplay(adp.CurrentMac);

                if (!await mw.ShowConfirmationDialog(
                    $"Voc\u00ea est\u00e1 prestes a alterar o MAC address do adaptador:\n\n" +
                    $"{adp.Description}\n" +
                    $"MAC Atual: {currentMacBefore}\n" +
                    $"Novo MAC:  {formattedMac}\n\n" +
                    $"O adaptador ser\u00e1 reiniciado automaticamente.\n" +
                    $"A conex\u00e3o ser\u00e1 interrompida por alguns segundos.\n\n" +
                    $"Continuar?"))
                    return;

                if (!adp.SupportsSpoofing)
                {
                    var tryWorkaround = await mw.ShowConfirmationDialog(
                        $"Este adaptador N\u00c3O possui suporte oficial a NetworkAddress.\n\n" +
                        $"Driver: {adp.Description}\n\n" +
                        $"O Kit pode tentar adicionar o suporte manualmente no registro.\n" +
                        $"Deseja tentar este workaround?");

                    if (tryWorkaround)
                    {
                        mw.ShowInfo("WORKAROUND", "Adicionando suporte a NetworkAddress no registro...");
                        await Task.Run(() => AdapterManager.EnsureNetworkAddressSupport(adp.Id));
                        (adp.SupportsSpoofing, _) = await Task.Run(() => AdapterManager.CheckNetworkAddressSupport(adp.Id));
                    }

                    if (!adp.SupportsSpoofing)
                    {
                        if (!await mw.ShowConfirmationDialog(
                            $"O driver pode n\u00e3o aceitar o novo MAC.\n\n" +
                            $"Mesmo assim, o valor ser\u00e1 escrito no registro — se o driver ignorar,\n" +
                            $"o MAC n\u00e3o ser\u00e1 alterado.\n\n" +
                            $"Tentar mesmo assim?"))
                            return;
                    }
                }

                mw.ShowInfo("APLICANDO MAC", $"Aplicando MAC {formattedMac} em '{adp.Description}'...");

                var setResult = await Task.Run(() => AdapterManager.SetMacAddress(adp.Id, _generatedMac));
                if (!setResult.Success)
                {
                    mw.ShowError("ERRO", setResult.Message);
                    return;
                }

                mw.ShowInfo("REINICIANDO", "MAC aplicado no registro. Reiniciando adaptador...");

                var restartResult = await AdapterManager.RestartAdapterAsync(adp.ConnectionName);
                await Task.Delay(1000);

                var (changed, liveMac) = await Task.Run(() =>
                    AdapterManager.VerifyMacChange(adp.ConnectionName, _generatedMac));

                if (restartResult.Success)
                {
                    BtnRestoreMac.IsEnabled = true;
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);

                    if (changed)
                    {
                        mw.ShowSuccess("SUCESSO", $"MAC alterado para {formattedMac}\n{restartResult.Message}");
                    }
                    else
                    {
                        var liveDisplay = !string.IsNullOrEmpty(liveMac) ? FormatMacDisplay(liveMac) : "N/A";
                        mw.ShowInfo("VERIFICA\u00c7\u00c3O",
                            $"MAC pode n\u00e3o ter sido alterado.\n" +
                            $"Esperado: {formattedMac}\n" +
                            $"Atual:    {liveDisplay}\n\n" +
                            $"O driver deste adaptador pode n\u00e3o suportar NetworkAddress.\n" +
                            $"Tente: 1) Reiniciar o PC  2) Verificar no Gerenciador de Dispositivos\n" +
                            $"(Propriedades > Avan\u00e7ado > Network Address)");
                    }

                    _generatedMac = "";
                    BtnApplyMac.IsEnabled = false;
                    TxtNewMac.Text = "Clique em 'Gerar' para criar um novo";
                    TxtNewMac.Foreground = _colorWarning;
                    BtnApplyMacText.Text = "\u2705  Aplicar MAC + Reiniciar"; // volta ao rótulo padrão
                }
                else
                {
                    var msg = $"MAC foi aplicado no registro, mas houve um problema ao reiniciar o adaptador:\n{restartResult.Message}\n\n";
                    msg += changed
                        ? "O MAC j\u00e1 est\u00e1 ativo mesmo assim."
                        : "Reinicie o adaptador manualmente ou reinicie o PC para aplicar.";

                    mw.ShowInfo("ATEN\u00c7\u00c3O", msg);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnApplyMac_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        private void BtnOpenMacSpoof_Click(object sender, RoutedEventArgs e)
        {
            var mw = Window.GetWindow(this) as MainWindow;
            if (mw != null) NavigationHelper.NavigateTo(PageType.MacSpoof);
        }

        private async void BtnRestoreMac_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (CmbNetworkAdapter.SelectedIndex < 0 || CmbNetworkAdapter.SelectedIndex >= _physicalAdapters.Count)
                {
                    mw.ShowError("ATEN\u00c7\u00c3O", "Selecione um adaptador de rede f\u00edsico primeiro.");
                    return;
                }

                var adp = _physicalAdapters[CmbNetworkAdapter.SelectedIndex];

                if (!await mw.ShowConfirmationDialog(
                    $"Restaurar o MAC original de f\u00e1brica do adaptador:\n\n" +
                    $"{adp.Description}\n" +
                    $"MAC Atual: {FormatMacDisplay(adp.CurrentMac)}\n\n" +
                    $"O adaptador ser\u00e1 reiniciado automaticamente.\n" +
                    $"Continuar?"))
                    return;

                mw.ShowInfo("RESTAURANDO", $"Removendo MAC personalizado de '{adp.Description}'...");

                var restoreResult = await Task.Run(() => AdapterManager.RestoreOriginalMac(adp.Id, adp.NetCfgInstanceId, adp.ConnectionName));
                if (!restoreResult.Success)
                {
                    mw.ShowError("ERRO", restoreResult.Message);
                    return;
                }

                mw.ShowInfo("REINICIANDO", "MAC original restaurado. Reiniciando adaptador...");

                var restartResult = await AdapterManager.RestartAdapterAsync(adp.ConnectionName);
                await Task.Delay(1000);

                var (changed, _) = await Task.Run(() =>
                    AdapterManager.VerifyMacChange(adp.ConnectionName, ""));

                if (restartResult.Success)
                {
                    BtnRestoreMac.IsEnabled = false;
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);
                    mw.ShowSuccess("RESTAURADO", $"MAC original restaurado com sucesso.\n{restartResult.Message}");
                }
                else
                {
                    mw.ShowSuccess("RESTAURADO",
                        $"MAC original restaurado no registro.\n{restartResult.Message}\n\n" +
                        $"Reinicie o adaptador manualmente ou o PC para aplicar.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnRestoreMac_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
        }

        // =========================================================
        // AUTO-DETECT MAC
        // =========================================================
        private async void BtnAutoDetectMac_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (CmbNetworkAdapter.SelectedIndex < 0 || CmbNetworkAdapter.SelectedIndex >= _physicalAdapters.Count)
                {
                    mw.ShowError("ATENÇÃO", "Selecione um adaptador de rede físico primeiro.");
                    return;
                }

                if (!await mw.ShowConfirmationDialog(
                    "Auto-detect MAC\n\n" +
                    "Este processo irá testar até 40 MACs diferentes até encontrar um que funcione " +
                    "no seu adaptador. O adaptador será reiniciado a cada tentativa.\n\n" +
                    "Deseja continuar?"))
                    return;

                var adp = _physicalAdapters[CmbNetworkAdapter.SelectedIndex];
                BtnAutoDetectMac.IsEnabled = false;
                TxtAutoDetectProgress.Visibility = Visibility.Visible;
                TxtAutoDetectProgress.Text = "Iniciando auto-detect...";

                // InvokeAsync (NAO Invoke): este callback roda numa thread de trabalho. O
                // Dispatcher.Invoke e BLOQUEANTE — se a UI estiver ocupada, o worker trava
                // esperando a UI e a UI pode esperar o worker: serializa e produz stall de
                // segundos. InvokeAsync so enfileira e devolve controle na hora.
                var result = await AdapterManager.AutoDetectMacAsync(
                    adp.Id, adp.ConnectionName,
                    progress => Dispatcher.InvokeAsync(() => TxtAutoDetectProgress.Text = progress));

                if (result != null)
                {
                    TxtNewMac.Text = FormatMacDisplay(result);
                    BtnApplyMac.IsEnabled = true;
                    BtnApplyMacText.Text = "✅ MAC detectado! Aplicar?";
                    await RefreshAdapterStatus(forceDelay: true, cancellationToken: _lifetimeCts.Token);
                    mw.ShowSuccess("AUTO-DETECT",
                        $"MAC funcional encontrado: {FormatMacDisplay(result)}\n\n" +
                        $"O MAC já foi aplicado no registro e está ativo no adaptador.");
                }
                else
                {
                    mw.ShowError("AUTO-DETECT",
                        "Nenhum MAC funcionou após 40 tentativas.\n\n" +
                        "Isso pode ocorrer em adaptadores muito restritivos. " +
                        "Tente um adaptador diferente ou reinicie o PC e tente novamente.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnAutoDetectMac_Click: {ex.Message}");
                Logger.Log($"[NETWORK] Erro no handler: {ex.Message}");
            }
            finally
            {
                // Sempre reabilita: sem o finally, uma exceção deixava o botão travado.
                BtnAutoDetectMac.IsEnabled = true;
            }
        }

        // =========================================================
        // SEÇÃO: TCP/IP GLOBAL
        // =========================================================
        private async void ChkCTCP_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkCTCP.IsEnabled = false;
            StatusCTCP.Text = "Aplicando...";
            StatusCTCP.Foreground = _colorWarning;

            try
            {
                if (ChkCTCP.IsChecked == true)
                {
                    var result = await Task.Run(() => Toolbox.ApplyLatencyCongestionControl());
                    if (result.Success)
                    {
                        mw.ShowSuccess("CTCP", "Algoritmo CTCP aplicado para jogos.");
                        StatusCTCP.Text = "Ativo";
                        StatusCTCP.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkCTCP.IsChecked = false;
                        StatusCTCP.Text = "Erro";
                        StatusCTCP.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => Toolbox.RevertLatencyCongestionControl());
                    if (result.Success)
                    {
                        mw.ShowSuccess("CTCP", "CTCP revertido para padr\u00e3o.");
                        StatusCTCP.Text = "Padr\u00e3o";
                        StatusCTCP.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkCTCP.IsChecked = true;
                        StatusCTCP.Text = "Erro";
                        StatusCTCP.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkCTCP_Click: {ex.Message}");
                StatusCTCP.Text = "Erro";
                StatusCTCP.Foreground = _colorError;
                mw.ShowError("CTCP", ex.Message);
            }
            finally
            {
                ChkCTCP.IsEnabled = true;
            }
        }

        private async void ChkRSS_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkRSS.IsEnabled = false;
            StatusRSS.Text = "Aplicando...";
            StatusRSS.Foreground = _colorWarning;

            try
            {
                if (ChkRSS.IsChecked == true)
                {
                    var result = await Task.Run(() => Toolbox.EnableRSS());
                    if (result.Success)
                    {
                        mw.ShowSuccess("RSS", "RSS habilitado para multi-core.");
                        StatusRSS.Text = "Ativo";
                        StatusRSS.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkRSS.IsChecked = false;
                        StatusRSS.Text = "Erro";
                        StatusRSS.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => Toolbox.DisableRSS());
                    if (result.Success)
                    {
                        mw.ShowSuccess("RSS", "RSS desabilitado.");
                        StatusRSS.Text = "Desativado";
                        StatusRSS.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkRSS.IsChecked = true;
                        StatusRSS.Text = "Erro";
                        StatusRSS.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkRSS_Click: {ex.Message}");
                StatusRSS.Text = "Erro";
                StatusRSS.Foreground = _colorError;
                mw.ShowError("RSS", ex.Message);
            }
            finally
            {
                ChkRSS.IsEnabled = true;
            }
        }

        private async void ChkTaskOffload_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkTaskOffload.IsEnabled = false;
            StatusTaskOffload.Text = "Aplicando...";
            StatusTaskOffload.Foreground = _colorWarning;

            try
            {
                if (ChkTaskOffload.IsChecked == true)
                {
                    var result = await Task.Run(() => Toolbox.EnableTaskOffload());
                    if (result.Success)
                    {
                        mw.ShowSuccess("TaskOffload", "TaskOffload habilitado para reduzir carga CPU.");
                        StatusTaskOffload.Text = "Ativo";
                        StatusTaskOffload.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkTaskOffload.IsChecked = false;
                        StatusTaskOffload.Text = "Erro";
                        StatusTaskOffload.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => Toolbox.DisableTaskOffload());
                    if (result.Success)
                    {
                        mw.ShowSuccess("TaskOffload", "TaskOffload desabilitado.");
                        StatusTaskOffload.Text = "Desativado";
                        StatusTaskOffload.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkTaskOffload.IsChecked = true;
                        StatusTaskOffload.Text = "Erro";
                        StatusTaskOffload.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkTaskOffload_Click: {ex.Message}");
                StatusTaskOffload.Text = "Erro";
                StatusTaskOffload.Foreground = _colorError;
                mw.ShowError("TaskOffload", ex.Message);
            }
            finally
            {
                ChkTaskOffload.IsEnabled = true;
            }
        }

        private async void ChkNetworkThrottling_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkNetworkThrottling.IsEnabled = false;
            StatusNetworkThrottling.Text = "Aplicando...";
            StatusNetworkThrottling.Foreground = _colorWarning;

            try
            {
                if (ChkNetworkThrottling.IsChecked == true)
                {
                    var result = await Task.Run(() => Toolbox.DisableNetworkThrottling());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Network Throttling", "Network Throttling desativado para m\u00e1ximo desempenho.");
                        StatusNetworkThrottling.Text = "Desativado";
                        StatusNetworkThrottling.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkNetworkThrottling.IsChecked = false;
                        StatusNetworkThrottling.Text = "Erro";
                        StatusNetworkThrottling.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => Toolbox.EnableNetworkThrottling());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Network Throttling", "Network Throttling habilitado (padr\u00e3o).");
                        StatusNetworkThrottling.Text = "Ativo";
                        StatusNetworkThrottling.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkNetworkThrottling.IsChecked = true;
                        StatusNetworkThrottling.Text = "Erro";
                        StatusNetworkThrottling.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkNetworkThrottling_Click: {ex.Message}");
                StatusNetworkThrottling.Text = "Erro";
                StatusNetworkThrottling.Foreground = _colorError;
                mw.ShowError("Network Throttling", ex.Message);
            }
            finally
            {
                ChkNetworkThrottling.IsEnabled = true;
            }
        }

        // =========================================================
        // SEÇÃO: ADAPTADOR DE REDE (NIC)
        // =========================================================
        private async void ChkInterruptModeration_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkInterruptModeration.IsEnabled = false;
            StatusInterruptModeration.Text = "Aplicando...";
            StatusInterruptModeration.Foreground = _colorWarning;

            try
            {
                if (ChkInterruptModeration.IsChecked == true)
                {
                    var result = await Task.Run(() => SystemTweaks.OptimizeNetworkAdapterForGaming());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Interrupt Moderation", "Interrupt Moderation desabilitado para reduzir lat\u00eancia.");
                        StatusInterruptModeration.Text = "Desativado";
                        StatusInterruptModeration.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkInterruptModeration.IsChecked = false;
                        StatusInterruptModeration.Text = "Erro";
                        StatusInterruptModeration.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => SystemTweaks.RevertNetworkAdapterSettings());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Interrupt Moderation", "Interrupt Moderation revertido para padr\u00e3o.");
                        StatusInterruptModeration.Text = "Padr\u00e3o";
                        StatusInterruptModeration.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkInterruptModeration.IsChecked = true;
                        StatusInterruptModeration.Text = "Erro";
                        StatusInterruptModeration.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkInterruptModeration_Click: {ex.Message}");
                StatusInterruptModeration.Text = "Erro";
                StatusInterruptModeration.Foreground = _colorError;
                mw.ShowError("Interrupt Moderation", ex.Message);
            }
            finally
            {
                ChkInterruptModeration.IsEnabled = true;
            }
        }

        private async void ChkNagle_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkNagle.IsEnabled = false;
            StatusNagle.Text = "Aplicando...";
            StatusNagle.Foreground = _colorWarning;

            try
            {
                if (ChkNagle.IsChecked == true)
                {
                    var result = await Task.Run(() => SystemTweaks.DisableNagleAlgorithm());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Nagle's Algorithm", "Nagle's Algorithm desabilitado para reduzir lat\u00eancia.");
                        StatusNagle.Text = "Desativado";
                        StatusNagle.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkNagle.IsChecked = false;
                        StatusNagle.Text = "Erro";
                        StatusNagle.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => SystemTweaks.RevertNagleAlgorithm());
                    if (result.Success)
                    {
                        mw.ShowSuccess("Nagle's Algorithm", "Nagle's Algorithm revertido para padr\u00e3o.");
                        StatusNagle.Text = "Padr\u00e3o";
                        StatusNagle.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkNagle.IsChecked = true;
                        StatusNagle.Text = "Erro";
                        StatusNagle.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkNagle_Click: {ex.Message}");
                StatusNagle.Text = "Erro";
                StatusNagle.Foreground = _colorError;
                mw.ShowError("Nagle's Algorithm", ex.Message);
            }
            finally
            {
                ChkNagle.IsEnabled = true;
            }
        }

        // =========================================================
        // SEÇÃO: REGISTRY TWEAKS
        // =========================================================
        private async void ChkTcpRegistry_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || !(Application.Current.MainWindow is MainWindow mw)) return;

            ChkTcpRegistry.IsEnabled = false;
            StatusTcpRegistry.Text = "Aplicando...";
            StatusTcpRegistry.Foreground = _colorWarning;

            try
            {
                if (ChkTcpRegistry.IsChecked == true)
                {
                    var result = await Task.Run(() => Toolbox.ApplyTcpRegistryTweaks());
                    if (result.Success)
                    {
                        mw.ShowSuccess("TCP Registry", "Registry tweaks de TCP aplicados para gaming.");
                        StatusTcpRegistry.Text = "Ativo";
                        StatusTcpRegistry.Foreground = _colorActive;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkTcpRegistry.IsChecked = false;
                        StatusTcpRegistry.Text = "Erro";
                        StatusTcpRegistry.Foreground = _colorError;
                    }
                }
                else
                {
                    var result = await Task.Run(() => Toolbox.RevertTcpRegistryTweaks());
                    if (result.Success)
                    {
                        mw.ShowSuccess("TCP Registry", "Registry tweaks de TCP revertidos para padr\u00e3o.");
                        StatusTcpRegistry.Text = "Padr\u00e3o";
                        StatusTcpRegistry.Foreground = _colorDefault;
                    }
                    else
                    {
                        mw.ShowError("ERRO", result.Message);
                        ChkTcpRegistry.IsChecked = true;
                        StatusTcpRegistry.Text = "Erro";
                        StatusTcpRegistry.Foreground = _colorError;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em ChkTcpRegistry_Click: {ex.Message}");
                StatusTcpRegistry.Text = "Erro";
                StatusTcpRegistry.Foreground = _colorError;
                mw.ShowError("TCP Registry", ex.Message);
            }
            finally
            {
                ChkTcpRegistry.IsEnabled = true;
            }
        }

        // =========================================================
        // BOTÃO: RESETAR PILHA DE REDE
        // =========================================================
        private async void BtnResetNetwork_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!(Application.Current.MainWindow is MainWindow mw)) return;

                if (await mw.ShowConfirmationDialog("Deseja resetar TODAS as configura\u00e7\u00f5es de rede para o padr\u00e3o do Windows?\n\nIsso ir\u00e1 reverter todas as otimiza\u00e7\u00f5es aplicadas.\nReinicie o PC ap\u00f3s o reset para efeito completo."))
                {
                    mw.ShowInfo("RESETANDO", "Resetando pilha de rede...");
                    var (okReset, msgReset) = await Task.Run(() => SystemTweaks.ResetEthernetSettings());
                    if (okReset) mw.ShowSuccess("RESETADO", msgReset);
                    else mw.ShowError("RESETAR REDE", msgReset);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[NETWORK] Erro em BtnResetNetwork_Click: {ex.Message}");
                if (Application.Current.MainWindow is MainWindow mwErr)
                    mwErr.ShowError("RESETAR REDE", ex.Message);
            }
        }

    }

    /// <summary>
    /// Fundo da linha da lista de DNS quando o provedor é o atualmente em uso.
    /// </summary>
    public class BoolToBrushConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => value is true ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0x43, 0xA0, 0x47)) : System.Windows.Media.Brushes.Transparent;
        public object ConvertBack(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new System.NotImplementedException();
    }

    /// <summary>
    /// Mostra o spinner individual apenas quando TestState == Testing.
    /// </summary>
    public class DnsTestStateToVisibilityConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => value is DnsTestState.Testing ? Visibility.Visible : Visibility.Collapsed;
        public object ConvertBack(object value, System.Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new System.NotImplementedException();
    }
}
