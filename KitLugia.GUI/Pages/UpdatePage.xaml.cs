using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KitLugia.Core;
using MessageBox = System.Windows.MessageBox;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Thickness = System.Windows.Thickness;

namespace KitLugia.GUI.Pages
{
    public partial class UpdatePage : Page
    {
        private GitHubUpdater.ReleaseInfo? _latestRelease;
        private bool _isUpdateOperation;
        private readonly CancellationTokenSource _lifetimeCts = new();
        private bool _initialLoadStarted;
        private bool _cleanedUp;
        private bool? _empilhado;   // null = layout ainda não ajustado

        /// <summary>Largura mínima para manter os dois cartões lado a lado.</summary>
        // A página é exibida dentro do frame (não ocupa a largura total da janela).
        // 760 permite manter Atual/Recente lado a lado no layout padrão sem esmagar os cards.
        private const double LarguraMinimaDuasColunas = 760;

        public UpdatePage()
        {
            InitializeComponent();
            Loaded += UpdatePage_Loaded;

            Unloaded += UpdatePage_Unloaded;

            // Layout responsivo: prioriza os dois cartões lado a lado; só empilha em janelas
            // realmente estreitas, quando a largura interna já não comporta os dois cards.
            SizeChanged += (_, e) => AjustarColunas(e.NewSize.Width);

            // NOTA: aqui rodava Task.Run(() => Confidence.Benchmark()) a cada abertura da pagina.
            // Aquele benchmark executa 10.000 iteracoes x 25 pares x 2 implementacoes
            // (500.000 chamadas, P/Invoke incluso) so para escrever uma linha no log —
            // o resultado nunca era lido pela pagina. Removido do construtor: abrir
            // "Atualizacoes" nao deve custar CPU.
        }


        /// <summary>
        /// Duas colunas quando há espaço; uma coluna (empilhada) em janelas estreitas.
        /// O limite considera o padding externo + margem interna do cartão (~60 px) e o vão de 20 px.
        /// </summary>
        private void AjustarColunas(double larguraPagina)
        {
            if (larguraPagina <= 0) return;

            bool empilhado = larguraPagina < LarguraMinimaDuasColunas;
            if (_empilhado == empilhado) return;   // já está nesse layout (evita reflow a cada pixel)
            _empilhado = empilhado;

            GridInterno.ColumnDefinitions.Clear();
            GridInterno.RowDefinitions.Clear();

            if (empilhado)
            {
                GridInterno.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                GridInterno.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                GridInterno.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetColumn(CardEsquerda, 0);
                Grid.SetRow(CardEsquerda, 0);
                CardEsquerda.Margin = new Thickness(0);

                Grid.SetColumn(CardDireita, 0);
                Grid.SetRow(CardDireita, 1);
                CardDireita.Margin = new Thickness(0, 15, 0, 0);
            }
            else
            {
                GridInterno.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                GridInterno.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                GridInterno.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetColumn(CardEsquerda, 0);
                Grid.SetRow(CardEsquerda, 0);
                CardEsquerda.Margin = new Thickness(0, 0, 10, 0);

                Grid.SetColumn(CardDireita, 1);
                Grid.SetRow(CardDireita, 0);
                CardDireita.Margin = new Thickness(10, 0, 0, 0);
            }
        }

        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            _lifetimeCts.Cancel();
            // Limpar panel de info e desregistrar eventos
            CurrentInfoPanel?.Children?.Clear();
            Loaded -= UpdatePage_Loaded;
            Unloaded -= UpdatePage_Unloaded;


            this.DataContext = null;




        }

        private void UpdatePage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_initialLoadStarted || _cleanedUp) return;
            _initialLoadStarted = true;
            _ = InitializePageAsync(_lifetimeCts.Token);
        }

        private async Task InitializePageAsync(CancellationToken cancellationToken)
        {
            try
            {
                // A consulta começa somente quando a página está realmente visível.
                // O token evita que a continuação atualize controles depois da navegação.
                await Task.WhenAll(
                    LoadCurrentVersionInfoAsync(cancellationToken),
                    RunCheckAsync(forceRefresh: false, cancellationToken: cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"UpdatePage: Error loading version info: {ex.Message}");
            }
        }

        private void UpdatePage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private async Task LoadCurrentVersionInfoAsync(CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // ✅. Mostrar status de carregamento
                CurrentVersionText.Text = "🔄 Carregando...";
                
                // Informações da versão atual
                var assembly = Assembly.GetExecutingAssembly();
                var assemblyVersion = assembly.GetName().Version?.ToString() ?? "1.0.0.0";

                // Timeout de 10 s REAL: WaitAsync interrompe a espera; o token passado ao Task.Run
                // só cancelava antes de iniciar e não limitava a requisição HTTP.
                var versionInfo = await KitLugia.Core.SmartVersionDetector.GetVersionInfoAsync()
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                
                var buildLocal = GetLocalBuildDate();
                var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";

                // A versão exibida vem do assembly DESTA página (o app), não do
                // RealVersion do SmartVersionDetector: lá ele usa GetEntryAssembly(), que
                // devolve 1.0.0 quando o processo não é o exe do kit (host/harness). A caixa
                // "Versão Atual" chegava a mostrar v1.0.0 enquanto o banner dizia 2.0.62.
                var versaoExibida = GetCurrentVersion();
                CurrentVersionText.Text = $"v{KitLugia.Core.UpdateDecision.Normalizar(versaoExibida).ToString(3)}";


                CurrentBuildDateText.Text = $"📅 Versão: {assemblyVersion}";
                CurrentNowDateText.Text = buildLocal.HasValue
                    ? $"🕐 Build: {buildLocal.Value:dd/MM/yyyy HH:mm}"
                    : "🕐 Build: não disponível";
                
                // Informações do sistema
                var runtimeVersion = Environment.Version.ToString();
                var platform = Environment.Is64BitOperatingSystem ? "x64" : "x86";
                var timezone = TimeZoneInfo.Local.DisplayName;
                var utcOffset = DateTimeOffset.Now.Offset;
                

                CurrentTimezoneText.Text = $"🌍 Timezone: {timezone} ({utcOffset})";
                
                // Limpa e adiciona informações técnicas atualizadas
                CurrentInfoPanel.Children.Clear();
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"🔨 Build: {GetBuildType()}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"⚙️ Runtime: .NET {runtimeVersion}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"💻 Plataforma: Windows {platform}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"📄 Executável: {Path.GetFileName(exePath)}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                

                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"🔩 Assembly: {assemblyVersion}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"🔍 Detecção: {versionInfo.DetectionMethod}", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = versionInfo.TotalReleases > 0 ? $"📦 Releases Online: {versionInfo.TotalReleases}" : "📦 Releases Online: indisponível (sem conexão)", FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 2) });
                

                KitLugia.Core.Logger.Log($"📦 Versão DIN,MICA: Real={versionInfo.RealVersion}, Assembly={assemblyVersion}, Exibida={versaoExibida}, Build={buildLocal:dd/MM/yyyy HH:mm}, Método={versionInfo.DetectionMethod}, Total={versionInfo.TotalReleases}");
            }
            catch (UnauthorizedAccessException ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                // ✅. Erro de permissão - mostrar fallback
                CurrentVersionText.Text = $"v{KitLugia.Core.SmartVersionDetector.GetCurrentAssemblyVersion()}";
                CurrentBuildDateText.Text = $"📅 Compilado: {DateTime.Now:dd/MM/yyyy HH:mm}";
                CurrentNowDateText.Text = $"🕐 Agora: {DateTimeOffset.Now:dd/MM/yyyy HH:mm}";
                CurrentTimezoneText.Text = $"🌍 Timezone: {TimeZoneInfo.Local.DisplayName}";
                
                CurrentInfoPanel.Children.Clear();
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "❌ Erro: Permissão de Administrador", FontSize = 12, Foreground = Brushes.Red, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "✅ Solução: Executar como Administrador", FontSize = 12, Foreground = Brushes.Red, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "📊 Status: Fallback Local", FontSize = 12, Foreground = Brushes.Orange, Margin = new Thickness(0, 2, 0, 2) });
                
                KitLugia.Core.Logger.Log($"✅ Erro de permissão: {ex.Message}");
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is TimeoutException)
            {
                if (cancellationToken.IsCancellationRequested) return;
                // ✅. Timeout - mostrar fallback
                CurrentVersionText.Text = $"v{KitLugia.Core.SmartVersionDetector.GetCurrentAssemblyVersion()}";
                CurrentBuildDateText.Text = $"📅 Compilado: {DateTime.Now:dd/MM/yyyy HH:mm}";
                CurrentNowDateText.Text = $"🕐 Agora: {DateTimeOffset.Now:dd/MM/yyyy HH:mm}";
                CurrentTimezoneText.Text = $"🌍 Timezone: {TimeZoneInfo.Local.DisplayName}";
                
                CurrentInfoPanel.Children.Clear();
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "🔍 Detecção: Timeout (10s)", FontSize = 12, Foreground = Brushes.Orange, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "📊 Status: Modo Offline", FontSize = 12, Foreground = Brushes.Orange, Margin = new Thickness(0, 2, 0, 2) });
                
                KitLugia.Core.Logger.Log("⏰ Timeout na detecção de versão - usando fallback");
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                // ✅. Erro - mostrar fallback
                CurrentVersionText.Text = $"v{KitLugia.Core.SmartVersionDetector.GetCurrentAssemblyVersion()}";
                CurrentBuildDateText.Text = $"📅 Compilado: {DateTime.Now:dd/MM/yyyy HH:mm}";
                CurrentNowDateText.Text = $"🕐 Agora: {DateTimeOffset.Now:dd/MM/yyyy HH:mm}";
                CurrentTimezoneText.Text = $"🌍 Timezone: {TimeZoneInfo.Local.DisplayName}";
                
                CurrentInfoPanel.Children.Clear();
                CurrentInfoPanel.Children.Add(new TextBlock { Text = $"❌ Erro: {ex.Message}", FontSize = 12, Foreground = Brushes.Red, Margin = new Thickness(0, 2, 0, 2) });
                CurrentInfoPanel.Children.Add(new TextBlock { Text = "📊 Status: Fallback Local", FontSize = 12, Foreground = Brushes.Red, Margin = new Thickness(0, 2, 0, 2) });
                
                KitLugia.Core.Logger.Log($"✅ Erro na detecção de versão: {ex.Message}");
            }
        }

        private string GetBuildType()
        {
#if DEBUG
            return "Debug";
#else
            return "Release";
#endif
        }

        private async Task CheckForUpdatesAsync(bool forceRefresh, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                StatusText.Text = "Verificando atualizações...";
                StatusBorder.Background = new SolidColorBrush(Color.FromRgb(255, 167, 38)); // Laranja forte
                StatusText.Foreground = Brushes.White;
                CheckButton.IsEnabled = false;
                UpdateButton.IsEnabled = false;


                await GetReleaseDetails(forceRefresh, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                
                if (_latestRelease == null)
                {
                    // Antes: sem release (offline/rate limit) o status ficava preso em "Verificando...".
                    StatusText.Text = $"❌ {GitHubUpdater.LastError ?? "Não foi possível consultar o GitHub."}";
                    StatusBorder.Background = new SolidColorBrush(Color.FromRgb(229, 57, 53));
                    StatusText.Foreground = Brushes.White;
                    UpdateButton.IsEnabled = false;
                    ManualDownloadLink.Visibility = Visibility.Visible;
                }
                else
                {
                    var currentVersion = GetCurrentVersion();
                    var buildLocal = GetLocalBuildDate();
                    var releaseDate = _latestRelease.PublishedAt == DateTime.MinValue
                        ? (DateTime?)null
                        : _latestRelease.PublishedAt.ToLocalTime();

                    // Toda a regra vive em KitLugia.Core.UpdateDecision (pura e testada em
                    // tests/UpdateProbe). Aqui só traduzimos o estado para cores/botões.
                    var decisao = KitLugia.Core.UpdateDecision.Avaliar(
                        currentVersion, _latestRelease.TagName, buildLocal, releaseDate, _latestRelease.Name);

                    KitLugia.Core.Logger.Log($"📦 Versão atual: {currentVersion} | tag '{_latestRelease.TagName}' | estado {decisao.Estado}");
                    KitLugia.Core.Logger.Log($"📦 Build local: {buildLocal?.ToString("dd/MM/yyyy HH:mm") ?? "?"} | Release: {releaseDate?.ToString("dd/MM/yyyy HH:mm") ?? "?"}");

                    StatusText.Text = decisao.Mensagem;
                    UpdateButton.IsEnabled = decisao.HabilitaAtualizar;
                    ReinstallButton.IsEnabled = true;
                    ReinstallButton.Visibility = decisao.HabilitaReinstalar ? Visibility.Visible : Visibility.Collapsed;
                    ManualDownloadLink.Visibility = decisao.MostraLinkManual ? Visibility.Visible : Visibility.Collapsed;

                    switch (decisao.Estado)
                    {
                        case KitLugia.Core.UpdateState.Atualizar:
                            StatusBorder.Background = new SolidColorBrush(Color.FromRgb(255, 215, 0)); // Dourado KitLugia
                            StatusText.Foreground = Brushes.Black;
                            break;
                        case KitLugia.Core.UpdateState.Atualizado:
                            StatusBorder.Background = new SolidColorBrush(Color.FromRgb(67, 160, 71)); // Verde
                            StatusText.Foreground = Brushes.White;
                            break;
                        case KitLugia.Core.UpdateState.LocalMaisNovo:
                            StatusBorder.Background = new SolidColorBrush(Color.FromRgb(69, 90, 100)); // Cinza-azulado
                            StatusText.Foreground = Brushes.White;
                            break;
                        default: // TagIlegivel / ReleasePosteriorAoBuild = algo exige atenção
                            StatusBorder.Background = new SolidColorBrush(Color.FromRgb(255, 167, 38)); // Laranja
                            StatusText.Foreground = Brushes.Black;
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                StatusText.Text = $"❌ Erro: {ex.Message}";
                StatusBorder.Background = new SolidColorBrush(Color.FromRgb(229, 57, 53)); // Vermelho forte
                StatusText.Foreground = Brushes.White;
                KitLugia.Core.Logger.Log($"Erro na verificação: {ex.Message}");
            }
            finally
            {
                if (!cancellationToken.IsCancellationRequested && !_cleanedUp)
                    CheckButton.IsEnabled = true;
            }
        }

        private void OpenDownloadLink_Click(object sender, RoutedEventArgs? e)
        {
            try
            {
                if (_latestRelease?.HtmlUrl != null)
                {
                    // Abrir link do GitHub no navegador padrão
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = _latestRelease.HtmlUrl,
                        UseShellExecute = true
                    });
                    
                    KitLugia.Core.Logger.Log($"🔗 Link de atualização aberto: {_latestRelease.HtmlUrl}");
                }
                else
                {
                    // Sem release carregada (offline/rate limit): abre a página de releases mesmo assim.
                    OpenUrl(GitHubUpdater.ReleasesUrl);
                }
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"Erro ao abrir link de download: {ex.Message}");
                MessageBox.Show($"Não foi possível abrir o link: {ex.Message}", 
                    "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task GetReleaseDetails(bool forceRefresh, CancellationToken cancellationToken)
        {
            try
            {
                KitLugia.Core.Logger.Log("Buscando detalhes do release GitHub...");

                _latestRelease = await GitHubUpdater.GetLatestReleaseAsync(forceRefresh)
                    .WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                
                if (_latestRelease != null)
                {
                    KitLugia.Core.Logger.Log($"📦 TagName: '{_latestRelease.TagName}'");
                    KitLugia.Core.Logger.Log($"📦 Name: '{_latestRelease.Name}'");
                    KitLugia.Core.Logger.Log($"📦 Body: '{_latestRelease.Body}'");
                    KitLugia.Core.Logger.Log($"📦 PublishedAt: {_latestRelease.PublishedAt}");
                    KitLugia.Core.Logger.Log($"📦 Assets: {_latestRelease.Assets.Length}");
                    

                    var displayVersion = !string.IsNullOrEmpty(_latestRelease.TagName) ? _latestRelease.TagName : "Update";
                    LatestVersionText.Text = displayVersion;
                    

                    var displayDate = _latestRelease.PublishedAt != DateTime.MinValue 
                        ? _latestRelease.PublishedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm") + " (local)"
                        : "09/03/2026 01:49"; // Data do JSON
                    LatestDateText.Text = displayDate;
                    
                    // Tamanho do arquivo
                    if (_latestRelease.Assets?.Length > 0)
                    {
                        var sizeInMB = _latestRelease.Assets[0].Size / 1024.0 / 1024.0;
                        LatestSizeText.Text = $"Tamanho: {sizeInMB:F1} MB";
                        KitLugia.Core.Logger.Log($"📦 Asset: {_latestRelease.Assets[0].Name} - {sizeInMB:F1} MB");
                    }
                    else
                    {
                        LatestSizeText.Text = "N/A";
                        KitLugia.Core.Logger.Log("✅ Nenhum asset encontrado");
                    }
                    
                    // Notas da versão
                    ReleaseNotesText.Text = string.IsNullOrEmpty(_latestRelease.Body) 
                        ? "Nenhuma nota de versão disponível." 
                        : _latestRelease.Body;
                        
                    KitLugia.Core.Logger.Log($"Título: {_latestRelease.Name}");
                }
                else
                {
                    KitLugia.Core.Logger.Log("❌ Nenhum release disponível (offline e sem cache)");
                    LatestVersionText.Text = "Offline";
                    LatestDateText.Text = "--/--/---- --:--";
                    LatestSizeText.Text = "N/A";
                    ReleaseNotesText.Text = GitHubUpdater.LastError ?? "Sem conexão com GitHub e nenhum cache disponível.";
                }
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                KitLugia.Core.Logger.Log($"✅ Erro ao buscar detalhes do release: {ex.Message}");
                LatestVersionText.Text = "Erro";
                LatestDateText.Text = "--/--/---- --:--";
                LatestSizeText.Text = "N/A";
                ReleaseNotesText.Text = $"Erro ao carregar informações: {ex.Message}";
            }
        }

        /// <summary>
        /// Data do build que está rodando, tirada do LastWriteTime do próprio exe (o zip da
        /// release preserva as datas dos arquivos, então isto reflete QUANDO o build foi gerado).
        /// Null quando o caminho não está disponível (ex.: rodando em memória).
        /// </summary>
        private static DateTime? GetLocalBuildDate()
        {
            try
            {
                var caminho = Environment.ProcessPath;
                if (string.IsNullOrEmpty(caminho))
                    caminho = Assembly.GetExecutingAssembly().Location;
                if (string.IsNullOrEmpty(caminho) || !System.IO.File.Exists(caminho)) return null;
                return System.IO.File.GetLastWriteTime(caminho);
            }
            catch { return null; }
        }

        private System.Version GetCurrentVersion()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var assemblyVersion = assembly.GetName().Version ?? new System.Version("2.0.5");
                KitLugia.Core.Logger.Log($"📦 Versão atual: {assemblyVersion}");
                return assemblyVersion;
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"❌ Erro ao obter versão atual: {ex.Message}");
                return new System.Version("2.0.5"); // Fallback seguro
            }
        }


        /// <summary>
        /// Executa a verificação com guarda anti-reentrância (clique duplo / abertura + clique).
        /// </summary>
        private async Task RunCheckAsync(bool forceRefresh, CancellationToken cancellationToken)
        {
            if (_isUpdateOperation || cancellationToken.IsCancellationRequested) return;
            _isUpdateOperation = true;
            try
            {
                await CheckForUpdatesAsync(forceRefresh, cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError("UpdatePage.RunCheckAsync", ex.Message);
            }
            finally
            {
                _isUpdateOperation = false;
            }
        }

        // "Verificar Agora" ignora o cache de 1 h: o usuário quer saber se saiu release nova AGORA.
        private async void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            await RunCheckAsync(forceRefresh: true, cancellationToken: _lifetimeCts.Token);
        }

        private void BtnOpenRepo_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl(GitHubUpdater.RepoUrl);
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                KitLugia.Core.Logger.Log($"🔗 Abrindo: {url}");
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"Erro ao abrir link: {ex.Message}");
                MessageBox.Show($"Não foi possível abrir o navegador.\n\nEndereço: {url}\n\n{ex.Message}",
                    "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdateOperation) return;
            _isUpdateOperation = true;
            try
            {
                TxtProgressStatus.Text = "Baixando atualização...";
                OverlayBusy.Visibility = Visibility.Visible;
                StatusText.Text = "⏳ Baixando atualização...";
                UpdateButton.IsEnabled = false;
                CheckButton.IsEnabled = false;

                // Fluxo: download ZIP + updater visível + shutdown
                var success = await DownloadAndLaunchUpdaterAsync();

                if (success)
                {
                    StatusText.Text = "🚀 Atualização em andamento! O updater abrirá uma janela.";
                    await Task.Delay(2000);
                    System.Windows.Application.Current.Shutdown();
                }
                else
                {
                    OverlayBusy.Visibility = Visibility.Collapsed;
                    StatusText.Text = "❌ Falha na atualização automática"
                        + (string.IsNullOrEmpty(GitHubUpdater.LastError) ? "" : $": {GitHubUpdater.LastError}")
                        + " Tente o download manual.";
                    ManualDownloadLink.Visibility = Visibility.Visible;
                    UpdateButton.IsEnabled = true;
                    CheckButton.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                OverlayBusy.Visibility = Visibility.Collapsed;
                StatusText.Text = $"❌ Erro: {ex.Message}";
                UpdateButton.IsEnabled = true;
                CheckButton.IsEnabled = true;
                Logger.Log($"Erro na atualização: {ex.Message}");
            }
            finally
            {
                _isUpdateOperation = false;
            }
        }

        private void ManualDownload_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            OpenDownloadLink_Click(sender, null);
        }

        private async void ReinstallButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdateOperation) return;
            _isUpdateOperation = true;
            try
            {
                TxtProgressStatus.Text = "Baixando versão atual para reinstalação...";
                OverlayBusy.Visibility = Visibility.Visible;
                StatusText.Text = "⏳ Reinstalando versão atual...";
                ReinstallButton.IsEnabled = false;
                CheckButton.IsEnabled = false;

                var success = await DownloadAndLaunchUpdaterAsync();

                if (success)
                {
                    StatusText.Text = "🚀 Reinstalação em andamento! O updater abrirá uma janela.";
                    await Task.Delay(2000);
                    System.Windows.Application.Current.Shutdown();
                }
                else
                {
                    OverlayBusy.Visibility = Visibility.Collapsed;
                    StatusText.Text = "❌ Falha na reinstalação. Tente o download manual.";
                    ReinstallButton.IsEnabled = true;
                    CheckButton.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                OverlayBusy.Visibility = Visibility.Collapsed;
                StatusText.Text = $"❌ Erro: {ex.Message}";
                ReinstallButton.IsEnabled = true;
                CheckButton.IsEnabled = true;
                Logger.Log($"Erro na reinstalação: {ex.Message}");
            }
            finally
            {
                _isUpdateOperation = false;
            }
        }

        private async Task<bool> DownloadAndLaunchUpdaterAsync()
        {
            try
            {
                if (_latestRelease?.Assets == null || _latestRelease.Assets.Length == 0)
                {
                    KitLugia.Core.Logger.Log("❌ Nenhum asset disponível");
                    return false;
                }

                var asset = Array.Find(_latestRelease.Assets, a =>
                    a.Name.Equals("KITLUGIA2.zip", StringComparison.OrdinalIgnoreCase));
                if (asset == null)
                {
                    KitLugia.Core.Logger.Log("❌ Asset KITLUGIA2.zip não encontrado");
                    return false;
                }

                KitLugia.Core.Logger.Log($"Baixando {asset.Name} ({asset.Size / 1024 / 1024}MB)");

                var totalSizeMB = asset.Size / 1024.0 / 1024.0;
                var stopwatch = Stopwatch.StartNew();
                long lastBytes = 0;
                double lastTime = 0;
                double smoothSpeedMBps = 0;

                var progress = new Progress<(long bytesReceived, long totalBytes)>(p =>
                {
                    var percent = p.totalBytes > 0 ? (double)p.bytesReceived / p.totalBytes * 100 : 0.0;
                    var elapsed = stopwatch.Elapsed.TotalSeconds;
                    var deltaTime = elapsed - lastTime;

                    if (deltaTime > 0.1)
                    {
                        var instantSpeedMBps = (p.bytesReceived - lastBytes) / 1024.0 / 1024.0 / deltaTime;
                        smoothSpeedMBps = smoothSpeedMBps * 0.7 + instantSpeedMBps * 0.3;
                        lastBytes = p.bytesReceived;
                        lastTime = elapsed;
                    }

                    var pct = Math.Min(percent, 100);
                    ProgressFill.Width = (pct / 100.0) * 360;
                    TxtProgressPercent.Text = $"{pct:F0}%";
                    TxtProgressSpeed.Text = $"{smoothSpeedMBps:F1} MB/s";
                    TxtProgressSize.Text = $"{p.bytesReceived / 1024.0 / 1024.0:F1} MB / {p.totalBytes / 1024.0 / 1024.0:F1} MB";
                    TxtProgressStatus.Text = $"Baixando... {p.bytesReceived / 1024 / 1024:F0} de {p.totalBytes / 1024 / 1024:F0} MB";
                });

                var zipPath = await GitHubUpdater.DownloadUpdateFileAsync(asset, progress);

                if (zipPath == null)
                {
                    KitLugia.Core.Logger.Log("❌ Falha no download do arquivo");
                    return false;
                }

                stopwatch.Stop();
                KitLugia.Core.Logger.Log($"✅ Download concluído em {stopwatch.Elapsed.TotalSeconds:F1}s (média: {totalSizeMB / stopwatch.Elapsed.TotalSeconds:F1} MB/s)");

                // Extract ZIP in C# — avoids PowerShell in the batch (antivirus false positive)
                var extractDir = Path.Combine(Path.GetTempPath(), $"KitLugia_Extract_{DateTime.Now.Ticks}");
                KitLugia.Core.Logger.Log($"📂 Extraindo arquivos para {extractDir}...");
                try
                {
                    // Task.Run: a extração de um zip de dezenas de MB travava a UI (continuação roda na thread de UI).
                    await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, extractDir));
                    KitLugia.Core.Logger.Log("✅ Extração concluída!");
                }
                catch (Exception ex)
                {
                    KitLugia.Core.Logger.Log($"❌ Falha ao extrair ZIP: {ex.Message}");
                    File.Delete(zipPath);
                    return false;
                }

                int currentPid = Process.GetCurrentProcess().Id;
                string currentExePath = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(currentExePath))
                    currentExePath = KitLugia.Core.AppPaths.GetRunningExePath();
                if (string.IsNullOrEmpty(currentExePath))
                    currentExePath = KitLugia.Core.AppPaths.ResolveAppExePath(AppDomain.CurrentDomain.BaseDirectory) ?? "";

                string currentVersion = GetCurrentVersion().ToString();
                string newVersion = _latestRelease.TagName ?? currentVersion;
                if (newVersion.StartsWith("v"))
                    newVersion = newVersion.Substring(1);

                string? batchPath = GitHubUpdater.GenerateUpdateBatch(extractDir, currentPid, currentExePath, currentVersion, newVersion, zipPath);
                if (batchPath == null)
                {
                    KitLugia.Core.Logger.Log("❌ Falha ao gerar script de atualização!");
                    File.Delete(zipPath);
                    return false;
                }

                KitLugia.Core.Logger.Log($"🚀 Iniciando KitLugia_Update.cmd (visível)...");

                var psi = new ProcessStartInfo
                {
                    FileName = batchPath,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal,
                };
                Process.Start(psi);

                return true;
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"❌ Erro no download/updater: {ex.Message}");
                return false;
            }
        }
    }
}
