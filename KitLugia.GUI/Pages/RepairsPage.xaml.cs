using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using KitLugia.Core;
using KitLugia.GUI.Controls;
using KitLugia.GUI.Services;

// Resolve conflito se houver (WPF vs Forms)
using Button = System.Windows.Controls.Button;
using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    /// <summary>
    /// Item do menu de categorias (nome + quantos reparos existem nela).
    /// Antes a lista era de string; a contagem evita categoria "sem noção de tamanho".
    /// </summary>
    public sealed class RepairCategoryItem
    {
        public string Name { get; init; } = "";
        public int Count { get; init; }
    }

    /// <summary>
    /// Envolve um <see cref="RepairAction"/> só para guardar o estado visual da checagem
    /// (o modelo do Core é compartilhado e não notifica a UI).
    /// </summary>
    public sealed class RepairCard : INotifyPropertyChanged
    {
        public RepairAction Action { get; }

        public RepairCard(RepairAction action) => Action = action;

        public string Name => Action.Name;
        public string Description => Action.Description;
        public string Icon => Action.Icon;
        public string Category => Action.Category;
        public bool IsDangerous => Action.IsDangerous;
        public bool IsSlow => Action.IsSlow;
        public bool TemVerificacao => Action.Verify != null;

        private bool _verificado;
        private string? _problema;

        /// <summary>Tweak: a checagem só diz se está aplicado, não se algo está quebrado.</summary>
        public bool IsTweak => Action.VerifyTweak;

        /// <summary>True quando a verificação encontrou um problema REAL (não um tweak pendente).</summary>
        public bool HasProblem => _verificado && _problema != null && !IsTweak;

        /// <summary>Tweak verificado e ainda não aplicado (selo neutro, não alarme).</summary>
        public bool TweakPendente => _verificado && _problema != null && IsTweak;

        public string StatusText => !_verificado
            ? ""
            : IsTweak
                ? (_problema == null ? "\u2713 Aplicado" : "\u25CB N\u00E3o aplicado")
                : (_problema == null ? "\u2713 OK" : "\u26A0 Revisar");

        public string StatusToolTip => !_verificado
            ? ""
            : _problema ?? (IsTweak
                ? "Tweak já aplicado neste sistema."
                : "Checagem automática: nenhum problema encontrado.");

        public Visibility StatusVisibility => _verificado ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Grava o resultado da checagem. null = sem problema.</summary>
        public void SetVerificacao(string? problema)
        {
            _verificado = true;
            _problema = problema;
            Notificar();
        }

        public void LimparVerificacao()
        {
            _verificado = false;
            _problema = null;
            Notificar();
        }

        private void Notificar()
        {
            OnPropertyChanged(nameof(HasProblem));
            OnPropertyChanged(nameof(TweakPendente));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusToolTip));
            OnPropertyChanged(nameof(StatusVisibility));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string nome) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nome));
    }

    public partial class RepairsPage : Page
    {
        /// <summary>Largura do cartão, recalculada em <see cref="ItemsRepairs_SizeChanged"/>
        /// para a grade preencher a largura da janela em vez de deixar um terço vazio.</summary>
        public static readonly DependencyProperty CardWidthProperty =
            DependencyProperty.Register(nameof(CardWidth), typeof(double), typeof(RepairsPage),
                new PropertyMetadata(450.0));

        public double CardWidth
        {
            get => (double)GetValue(CardWidthProperty);
            set => SetValue(CardWidthProperty, value);
        }

        private const double CartaoMinimo = 380;
        private const double Espaco = 15;
        private const int MaxColunas = 3;

        // Todos os cartões (fonte do filtro). Nunca é anulada: ApplyFilters pode ser
        // chamado pelo TextChanged durante o Cleanup.
        private readonly List<RepairCard> _allCards = new();
        private readonly ObservableCollection<RepairCard> _filteredCards = new();

        // Verificação é cancelável ao sair da página; a execução de um reparo NÃO é
        // (o usuário pediu a ação — ela termina mesmo se ele trocar de aba).
        private CancellationTokenSource? _verifyCts;

        private ValorantDiagnosticOverlay? _currentOverlay;
        private bool _isRunningRepair;
        private bool _autoVerificando;
        private bool _cleanedUp;

        /// <summary>Texto-base do contador (ex.: "109 de 109 reparos • 16 com verificação").
        /// Guardado à parte porque os sufixos de pendência são recalculados.</summary>
        private string _contadorBase = string.Empty;

        /// <summary>
        /// Cache curtinho das checagens: abrir a página, sair e voltar em seguida não repete
        /// o custo (algumas checagens chamam winmgmt/consultam serviços). O botão "Verificar"
        /// sempre força uma checagem nova.
        /// </summary>
        private static readonly Dictionary<string, (string? Problema, DateTime Quando)> _cacheVerificacao = new();
        private static readonly TimeSpan ValidadeCache = TimeSpan.FromMinutes(2);

        public RepairsPage()
        {
            InitializeComponent();
            _verifyCts = new CancellationTokenSource();
            LoadData();

            this.Unloaded += RepairsPage_Unloaded;

            // Checagem automática ao abrir: os selos ✓/⚠ já aparecem sem o usuário clicar.
            // Dispatcher em Background = depois da primeira pintura (não atrasa os cartões).
            Dispatcher.BeginInvoke(new Action(() => _ = VerificarAoAbrirAsync()),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        public void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            // Só a verificação é cancelada: os reparos em execução continuam em background.
            try { _verifyCts?.Cancel(); } catch { }
            _verifyCts?.Dispose();
            _verifyCts = null;

            if (ItemsRepairs != null)
                ItemsRepairs.ItemsSource = null;

            if (LstCategories != null)
                LstCategories.ItemsSource = null;

            _filteredCards.Clear();

            this.DataContext = null;

            if (TxtFilter != null)
                TxtFilter.Text = string.Empty;

            if (_currentOverlay != null)
                _currentOverlay.Closed -= OnDiagnosticOverlayClosed;

            this.Unloaded -= RepairsPage_Unloaded;
        }

        private void RepairsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }

        private void LoadData()
        {
            // 1. Pega TUDO do Core (GeneralRepairManager)
            var repairs = GeneralRepairManager.GetAllRepairs();

            _allCards.Clear();
            foreach (var r in repairs) _allCards.Add(new RepairCard(r));

            // 2. Categorias únicas + contagem (categoria nova no Core aparece sozinha aqui)
            var categorias = _allCards
                .GroupBy(c => c.Category)
                .OrderBy(g => g.Key)
                .Select(g => new RepairCategoryItem { Name = g.Key, Count = g.Count() })
                .ToList();

            categorias.Insert(0, new RepairCategoryItem { Name = "Todos", Count = _allCards.Count });

            LstCategories.ItemsSource = categorias;

            // 3. A lista de cartões é a MESMA instância (só troca o conteúdo): o selo de
            //    verificação sobrevive a uma troca de filtro.
            ItemsRepairs.ItemsSource = _filteredCards;

            LstCategories.SelectedIndex = 0; // dispara ApplyFilters
            AplicarLarguraCartoes();
        }

        private void ApplyFilters()
        {
            if (_cleanedUp || _filteredCards == null || LstCategories == null) return;

            string searchText = (TxtFilter?.Text ?? string.Empty).ToLower().Trim();
            string selectedCat = (LstCategories.SelectedItem as RepairCategoryItem)?.Name ?? "Todos";

            var filtrados = _allCards.Where(c =>
            {
                bool catMatch = selectedCat == "Todos" || c.Category == selectedCat;

                bool textMatch = string.IsNullOrEmpty(searchText) ||
                                 c.Name.ToLower().Contains(searchText) ||
                                 c.Description.ToLower().Contains(searchText) ||
                                 c.Category.ToLower().Contains(searchText);

                return catMatch && textMatch;
            }).ToList();

            _filteredCards.Clear();
            foreach (var c in filtrados) _filteredCards.Add(c);

            // Contador + estado vazio (antes: área em branco sem explicação)
            int comChecagem = filtrados.Count(c => c.TemVerificacao);
            _contadorBase = $"{filtrados.Count} de {_allCards.Count} reparos" +
                            (comChecagem > 0 ? $"  \u2022  {comChecagem} com verificação automática" : string.Empty);
            if (TxtCount != null) TxtCount.Text = _contadorBase;

            if (PainelVazio != null)
                PainelVazio.Visibility = filtrados.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (BtnVerify != null)
                BtnVerify.IsEnabled = filtrados.Any(c => c.TemVerificacao);

            // Reaplica o sufixo de pendências (o filtro troca o texto base acima).
            AtualizarContadorComPendencias();
        }

        /// <summary>
        /// Distribui os cartões na largura disponível: 2 colunas em telas normais,
        /// 3 em janelas largas (antes eram 2 fixas de 460px com um terço da tela sobrando).
        /// </summary>
        private void AplicarLarguraCartoes()
        {
            double disponivel = ItemsRepairs?.ActualWidth ?? 0;
            if (disponivel <= 0) return;

            // Descontar o padding direito da lista e a barra de rolagem (~17px) — sem isso
            // o WrapPanel quebra para 1 coluna porque cada cartão carrega 15px de margem.
            disponivel -= 30;
            if (disponivel < CartaoMinimo) { CardWidth = CartaoMinimo; return; }

            int colunas = (int)Math.Floor((disponivel + Espaco) / (CartaoMinimo + Espaco));
            colunas = Math.Clamp(colunas, 1, MaxColunas);

            // O WrapPanel mede cartão + margem: n cartões ocupam n*(largura+15).
            double largura = (disponivel - Espaco * colunas) / colunas;
            CardWidth = Math.Floor(Math.Max(largura, CartaoMinimo));
        }

        private void ItemsRepairs_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged) AplicarLarguraCartoes();
        }

        // --- EVENTOS DE INTERFACE ---

        private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilters();
        }

        private void LstCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ApplyFilters();
        }

        private void BtnLimparFiltro_Click(object sender, RoutedEventArgs e)
        {
            if (TxtFilter != null) TxtFilter.Text = string.Empty;
            if (LstCategories != null) LstCategories.SelectedIndex = 0;
        }

        // --- VERIFICAÇÃO (só leitura, não altera nada) ---

        /// <summary>Roda as checagens em background. Só lê registro/serviços, então é seguro.</summary>
        private static async Task<List<(RepairCard Card, string? Problema)>> RodarVerificacaoAsync(
            List<RepairCard> alvos, CancellationToken ct)
        {
            return await Task.Run(() =>
            {
                var saida = new List<(RepairCard, string?)>(alvos.Count);
                foreach (var card in alvos)
                {
                    if (ct.IsCancellationRequested) break;
                    string? problema;
                    try { problema = card.Action.Verify!.Invoke(); }
                    catch (Exception ex) { problema = $"Falha na checagem: {ex.Message}"; }
                    saida.Add((card, problema));
                }
                return saida;
            }, ct);
        }

        /// <summary>Grava no cache e nos selos. Chamar na thread da UI.</summary>
        private static void AplicarResultados(List<(RepairCard Card, string? Problema)> resultados)
        {
            var agora = DateTime.UtcNow;
            foreach (var (card, problema) in resultados)
            {
                card.SetVerificacao(problema);
                _cacheVerificacao[card.Name] = (problema, agora);
            }
        }

        /// <summary>Checagem silenciosa disparada ao abrir a página (sem toast, sem travar a UI).</summary>
        private async Task VerificarAoAbrirAsync()
        {
            if (_cleanedUp || _autoVerificando) return;

            var alvos = _allCards.Where(c => c.TemVerificacao).ToList();
            if (alvos.Count == 0) return;

            var cts = _verifyCts;
            if (cts == null) return;

            // 1. O que está no cache entra na hora, sem custo (voltar à página não repete tudo).
            var pendentes = new List<RepairCard>();
            var agora = DateTime.UtcNow;
            foreach (var card in alvos)
            {
                if (_cacheVerificacao.TryGetValue(card.Name, out var item) &&
                    agora - item.Quando < ValidadeCache)
                {
                    card.SetVerificacao(item.Problema);
                }
                else
                {
                    pendentes.Add(card);
                }
            }

            AtualizarContadorComPendencias();
            if (pendentes.Count == 0) return;

            _autoVerificando = true;
            if (TxtCount != null) TxtCount.Text = $"{_contadorBase}  \u2022  verificando {pendentes.Count}...";
            if (BtnVerify != null) BtnVerify.IsEnabled = false;

            try
            {
                var resultados = await RodarVerificacaoAsync(pendentes, cts.Token);
                if (_cleanedUp) return;
                AplicarResultados(resultados);
            }
            catch (OperationCanceledException) { /* saiu da página: nada a fazer */ }
            catch (Exception ex) { Logger.Log($"[REPAROS] Falha na verificação automática: {ex.Message}"); }
            finally
            {
                _autoVerificando = false;
                if (!_cleanedUp)
                {
                    if (BtnVerify != null) BtnVerify.IsEnabled = true;
                    AtualizarContadorComPendencias();
                }
            }
        }

        /// <summary>Acrescenta "• N pendência(s)" ao contador quando há problema real.</summary>
        private void AtualizarContadorComPendencias()
        {
            if (TxtCount == null) return;

            int problemas = _filteredCards.Count(c => c.HasProblem);
            int pendentes = _filteredCards.Count(c => c.TweakPendente);

            var texto = new System.Text.StringBuilder(_contadorBase);
            if (problemas > 0) texto.Append($"  \u2022  {problemas} pend\u00EAncia(s)");
            if (pendentes > 0) texto.Append($"  \u2022  {pendentes} tweak(s) n\u00E3o aplicado(s)");

            TxtCount.Text = texto.ToString();
        }

        private async void BtnVerify_Click(object sender, RoutedEventArgs e)
        {
            if (_cleanedUp) return;
            var alvos = _filteredCards.Where(c => c.TemVerificacao).ToList();
            if (alvos.Count == 0)
            {
                (Application.Current.MainWindow as MainWindow)?.ShowInfo(
                    "SEM CHECAGEM", "Os reparos visíveis não têm verificação automática — execute e confira o resultado.");
                return;
            }

            var mainWindow = Application.Current.MainWindow as MainWindow;
            BtnVerify.IsEnabled = false;
            mainWindow?.ShowInfo("VERIFICANDO", $"Checando {alvos.Count} reparo(s)...");

            var cts = _verifyCts;
            try
            {
                var resultados = cts == null
                    ? new List<(RepairCard Card, string? Problema)>()
                    : await RodarVerificacaoAsync(alvos, cts.Token);

                if (_cleanedUp) return;

                AplicarResultados(resultados);

                int comProblema = resultados.Count(r => r.Problema != null && !r.Card.IsTweak);
                int tweaksPendentes = resultados.Count(r => r.Problema != null && r.Card.IsTweak);

                if (comProblema == 0)
                {
                    mainWindow?.ShowSuccess("TUDO CERTO",
                        $"{resultados.Count} reparo(s) checados: nenhum problema detectado." +
                        (tweaksPendentes > 0 ? $" {tweaksPendentes} tweak(s) não aplicado(s) (selo cinza)." : ""));
                }
                else
                {
                    mainWindow?.ShowInfo("PROBLEMAS ENCONTRADOS",
                        $"{comProblema} de {resultados.Count} reparo(s) com problema. Veja o selo \u26A0 em cada cartão.");
                }
            }
            catch (OperationCanceledException) when (_cleanedUp)
            {
                // Navegação cancelou a checagem; não é uma falha apresentada ao usuário.
            }
            catch (Exception ex)
            {
                if (!_cleanedUp)
                    mainWindow?.ShowError("FALHA", $"Erro na verificação: {ex.Message}");
            }
            finally
            {
                if (!_cleanedUp && BtnVerify != null) BtnVerify.IsEnabled = true;
            }
        }

        // --- LÓGICA DE CLIQUE NO BOTÃO (Executar Reparo) ---
        private async void BtnRunRepair_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not RepairCard card) return;
            var action = card.Action;

            if (_isRunningRepair) return;
            _isRunningRepair = true;

            var mainWindow = Application.Current.MainWindow as MainWindow;

            if (action.Name == "Correção VALORANT (VAN9005)")
            {
                // Painel de diagnóstico é um overlay próprio; o flag não pode ficar preso
                _isRunningRepair = false;
                ShowValorantDiagnosticPanel();
                return;
            }

            // 1. CHECAGEM DE SEGURANÇA
            if (action.IsDangerous && mainWindow != null)
            {
                bool confirm = await mainWindow.ShowConfirmationDialog(
                    $"ATENÇÃO: A ação '{action.Name}' altera configurações críticas.\nIsso pode afetar a conectividade ou sistema.\n\nDeseja realmente continuar?");

                if (!confirm)
                {
                    _isRunningRepair = false;
                    return;
                }
            }

            string taskId = Guid.NewGuid().ToString();
            Services.BackgroundTaskTracker.Instance.RegisterTask(taskId, action.Name, "Repairs");

            // 3. FEEDBACK VISUAL (Início)
            btn.IsEnabled = false;
            btn.Opacity = 0.6;
            mainWindow?.ShowInfo("PROCESSANDO", $"Executando: {action.Name}...");

            try
            {
                // 4. EXECUÇÃO EM BACKGROUND (o Action do Core é síncrono e bloqueante)
                await Task.Run(() => action.Execute?.Invoke());

                // 5. RESULTADO HONESTO: se existe checagem, roda de novo antes de dizer "sucesso"
                string? problema = null;
                if (action.Verify != null)
                {
                    try { problema = await Task.Run(() => action.Verify.Invoke()); }
                    catch (Exception ex) { problema = $"Falha na checagem: {ex.Message}"; }
                    card.SetVerificacao(problema);
                }

                if (problema == null)
                {
                    if (action.IsSlow)
                        mainWindow?.ShowSuccess("INICIADO", $"{action.Name}: processo demorado rodando em segundo plano.");
                    else
                        mainWindow?.ShowSuccess("CONCLUÍDO",
                            action.Verify != null
                                ? $"{action.Name} — verificado, sem problemas."
                                : $"{action.Name} finalizado.");
                }
                else
                {
                    mainWindow?.ShowInfo("AINDA COM PROBLEMA", $"{action.Name}: {problema}");
                }

                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, problema == null, problema);
            }
            catch (Exception ex)
            {
                // 6. ERRO
                mainWindow?.ShowError("FALHA", $"Erro ao executar: {ex.Message}");
                Services.BackgroundTaskTracker.Instance.CompleteTask(taskId, false, ex.Message);
            }
            finally
            {
                // 7. LIMPEZA (Destrava o botão)
                _isRunningRepair = false;
                if (!_cleanedUp)
                {
                    btn.IsEnabled = true;
                    btn.Opacity = 1.0;
                    AtualizarContadorComPendencias();   // o selo mudou: atualiza "• N pendência(s)"
                }
            }
        }

        // --- DIAGNÓSTICO DO VALORANT (OVERLAY) ---

        private void OnDiagnosticOverlayClosed(object? s, EventArgs e)
        {
            var mainWindow = Application.Current.MainWindow as MainWindow;
            if (mainWindow == null) return;

            var overlayContainer = mainWindow.FindName("OverlayContainer") as Grid;
            if (overlayContainer == null) return;

            if (_currentOverlay != null)
            {
                overlayContainer.Children.Remove(_currentOverlay);
                _currentOverlay.Closed -= OnDiagnosticOverlayClosed;
                _currentOverlay = null;
            }

            if (overlayContainer.Children.Count == 0)
                overlayContainer.Visibility = Visibility.Collapsed;
        }

        private void ShowValorantDiagnosticPanel()
        {
            var mainWindow = Application.Current.MainWindow as MainWindow;
            if (mainWindow == null) return;

            var overlayContainer = mainWindow.FindName("OverlayContainer") as Grid;
            if (overlayContainer == null) return;

            var overlay = new ValorantDiagnosticOverlay();
            _currentOverlay = overlay;
            overlay.Closed += OnDiagnosticOverlayClosed;

            overlayContainer.Children.Add(overlay);
            overlayContainer.Visibility = Visibility.Visible;
        }
    }
}
