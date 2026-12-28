using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KitLugia.Core;

using Application = System.Windows.Application;
using MainWindow = KitLugia.GUI.MainWindow;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using MessageBox = System.Windows.MessageBox;
using TextBox = System.Windows.Controls.TextBox;

namespace KitLugia.GUI.Pages.WindowsSettings
{
    public partial class ForceStopUnlockPage : Page
    {
        private bool _isLoading;
        private bool _loadCompleted;
        private int _initialTab = 0;

        public ForceStopUnlockPage(int initialTab = 0)
        {
            _initialTab = initialTab;
            InitializeComponent();
            this.Loaded += async (s, e) =>
            {
                if (MainTabs != null) MainTabs.SelectedIndex = _initialTab;
                UpdateTopToggle();
                await RefreshStatus();
            };
            this.Unloaded += ForceStopUnlockPage_Unloaded;
        }

        // Handler nomeado (e nao lambda): permite desinscrever no Cleanup.
        private void ForceStopUnlockPage_Unloaded(object sender, RoutedEventArgs e) => Cleanup();

        public void Cleanup()
        {
            this.Unloaded -= ForceStopUnlockPage_Unloaded;
            this.DataContext = null;
        }

        /// <summary>
        /// PROVA-DE-TUDO: take ownership / force stop exigem Administrador (SeTakeOwnership/
        /// SeDebugPrivilege). Se o Kit está sem admin, oferece relançar ELEVADO com a mesma
        /// operação (--takeown/--unlock) e não executa aqui (a instância elevada resolve).
        /// Retorna true se deve prosseguir nesta instância.
        /// </summary>
        /// <summary>
        /// Executa a operação pelo pipeline garantido e espelha cada passo na UI.
        ///
        /// NÃO PARA mais para perguntar: antigamente, sem elevação, a página perguntava
        /// "relançar elevado?" e — mesmo com SIM — encerrava o clique (a outra instância
        /// fazia a operação em outro lugar, sem resultado na tela); com NÃO, a operação
        /// rodava sem privilégio e falhava em item protegido.
        ///
        /// Agora: já elevado → roda aqui com progresso ao vivo; sem elevação → o runner sobe
        /// o worker elevado (UM UAC) e o progresso continua chegando nesta página; se o UAC
        /// for cancelado, segue no melhor esforço local e o resultado diz o que exigia admin.
        /// </summary>
        private async Task<KitLugia.Core.GuaranteeResult> RunGuaranteedAsync(
            string path, KitLugia.Core.GuaranteedAction action, bool recursive, bool grantFullControl,
            Action<string> onProgress)
        {
            var (result, ranElevated) = await KitLugia.GUI.Services.ElevatedFileOpRunner.RunGuaranteedAsync(
                path, action, recursive, grantFullControl,
                step => { try { Dispatcher.Invoke(() => onProgress?.Invoke(step.Message)); } catch { } });

            Logger.Log($"[FILE OPS] {action} em {path}: Ok={result.Ok} elevado={ranElevated} " +
                       $"agendadoReboot={result.ScheduledForReboot} precisaAdmin={result.NeedsAdmin} " +
                       $"matou={result.ProcessesKilled} handles={result.HandlesClosed}");
            return result;
        }

        private void UpdateTopToggle()
        {
            if (BtnModeUnlock == null || BtnModeTakeOwn == null || MainTabs == null) return;
            bool isUnlock = MainTabs.SelectedIndex == 0;
            BtnModeUnlock.Background = isUnlock ? new SolidColorBrush(Color.FromRgb(0x33, 0x55, 0xAA)) : new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x32));
            BtnModeUnlock.Foreground = isUnlock ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
            BtnModeTakeOwn.Background = !isUnlock ? new SolidColorBrush(Color.FromRgb(0xAA, 0x99, 0x33)) : new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x32));
            BtnModeTakeOwn.Foreground = !isUnlock ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
        }

        private void BtnModeUnlock_Click(object sender, RoutedEventArgs e)
        {
            if (MainTabs != null) MainTabs.SelectedIndex = 0;
        }

        private void BtnModeTakeOwn_Click(object sender, RoutedEventArgs e)
        {
            if (MainTabs != null) MainTabs.SelectedIndex = 1;
        }

        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateTopToggle();
            // Sync path between tabs so the same path is available in both modes
            try
            {
                if (TxtQuickPath != null && TxtTakeOwnPath != null)
                {
                    if (MainTabs.SelectedIndex == 1 && !string.IsNullOrWhiteSpace(TxtQuickPath.Text) && string.IsNullOrWhiteSpace(TxtTakeOwnPath.Text))
                        TxtTakeOwnPath.Text = TxtQuickPath.Text;
                    else if (MainTabs.SelectedIndex == 0 && !string.IsNullOrWhiteSpace(TxtTakeOwnPath.Text) && string.IsNullOrWhiteSpace(TxtQuickPath.Text))
                        TxtQuickPath.Text = TxtTakeOwnPath.Text;
                }
            }
            catch { }
        }

        private async Task RefreshStatus()
        {
            _isLoading = true;
            bool loadSucceeded = false;
            try
            {
                await Task.Run(() =>
                {
                    bool isAdded = SystemTweaks.IsForceStopUnlockAdded();
                    bool isTakeOwnAdded = SystemTweaks.IsTakeOwnershipKitAdded();
                    string handlePath = Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory,
                        "External", "ForceStopUnlock", "handle64.exe");
                    bool handleExists = File.Exists(handlePath);

                    Dispatcher.Invoke(() =>
                    {
                        if (ChkEnable != null)
                            ChkEnable.IsChecked = isAdded;
                        if (TxtMenuStatus != null)
                        {
                            TxtMenuStatus.Text = isAdded ? "✅ Ativo no menu de contexto" : "❌ Inativo";
                            TxtMenuStatus.Foreground = isAdded ? Brushes.LightGreen : Brushes.Gray;
                        }

                        if (ChkTakeOwnEnable != null)
                            ChkTakeOwnEnable.IsChecked = isTakeOwnAdded;
                        if (TxtTakeOwnMenuStatus != null)
                        {
                            TxtTakeOwnMenuStatus.Text = isTakeOwnAdded ? "✅ Ativo no menu de contexto" : "❌ Inativo";
                            TxtTakeOwnMenuStatus.Foreground = isTakeOwnAdded ? Brushes.LightGreen : Brushes.Gray;
                        }

                        TxtHandleStatus.Text = handleExists ? "✅ Incluso no Kit" : "⚠️ Não encontrado";
                        TxtHandleStatus.Foreground = handleExists
                            ? Brushes.LightGreen
                            : new SolidColorBrush(Color.FromRgb(255, 200, 100));
                    });
                });
                loadSucceeded = true;
            }
            catch { Logger.LogWarning("ForceStopUnlock", "Exception suppressed"); }
            finally
            {
                _isLoading = false;
                // Libera os toggles somente apos a 1a leitura bem-sucedida
                if (!_loadCompleted) _loadCompleted = loadSucceeded;
            }
        }

        private void RejectToggleWhileLoading(System.Windows.Controls.CheckBox checkBox, string name)
        {
            checkBox.IsChecked = !(checkBox.IsChecked == true);
            (Application.Current.MainWindow as MainWindow)?.ShowError(name,
                "A página ainda está carregando os estados reais. Aguarde o carregamento e tente novamente; o controle não foi alterado.");
        }

        private void UpdateMenuStatus(TextBlock status, bool isAdded)
        {
            if (status == null) return;
            status.Text = isAdded ? "✅ Ativo no menu de contexto" : "❌ Inativo";
            status.Foreground = isAdded ? Brushes.LightGreen : Brushes.Gray;
        }

        // Aplica/reverte em background, relê o registro real e so persiste/anuncia
        // sucesso quando o Windows confirma o estado solicitado.
        private async Task ApplyVerifiedContextMenuToggleAsync(
            string name,
            string prefKey,
            System.Windows.Controls.CheckBox checkBox,
            TextBlock status,
            Action<bool> applyOrRevert,
            Func<bool> verify,
            string successActive,
            string successInactive)
        {
            if (!_loadCompleted || _isLoading)
            {
                RejectToggleWhileLoading(checkBox, name);
                return;
            }
            if (!checkBox.IsEnabled) return;

            bool target = checkBox.IsChecked == true;
            checkBox.IsEnabled = false;
            try
            {
                await Task.Run(() => applyOrRevert(target));
                bool actual = await Task.Run(verify);
                checkBox.IsChecked = actual;
                UpdateMenuStatus(status, actual);
                if (actual != target)
                {
                    (Application.Current.MainWindow as MainWindow)?.ShowError(name,
                        "O Windows não confirmou a alteração. O controle foi sincronizado com o estado real.");
                    return;
                }

                // Persiste para o startup reaplicar somente a config confirmada
                await Task.Run(() => SystemTweaks.SaveContextMenuPref(prefKey, target));
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (target) mw.ShowSuccess(name, successActive);
                    else mw.ShowInfo(name, successInactive);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(name, ex.Message);
                bool actual = !target;
                try { actual = await Task.Run(verify); }
                catch (Exception verifyEx) { Logger.LogWarning(name, $"Falha ao reler estado após erro: {verifyEx.Message}"); }
                checkBox.IsChecked = actual;
                UpdateMenuStatus(status, actual);
                (Application.Current.MainWindow as MainWindow)?.ShowError(name, ex.Message);
            }
            finally
            {
                checkBox.IsEnabled = true;
            }
        }

        private async void ChkEnable_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedContextMenuToggleAsync("FORCE STOP UNLOCK", "forcestopunlock",
                ChkEnable, TxtMenuStatus,
                target => { if (target) SystemTweaks.AddForceStopUnlock(); else SystemTweaks.RemoveForceStopUnlock(); },
                SystemTweaks.IsForceStopUnlockAdded,
                "Opção adicionada ao menu de contexto do Explorer.",
                "Opção removida do menu de contexto.");
        }

        private async void ChkTakeOwnEnable_Click(object sender, RoutedEventArgs e)
        {
            await ApplyVerifiedContextMenuToggleAsync("TAKE OWNERSHIP", "kittakeown",
                ChkTakeOwnEnable, TxtTakeOwnMenuStatus,
                target => { if (target) SystemTweaks.AddTakeOwnershipKit(); else SystemTweaks.RemoveTakeOwnershipKit(); },
                SystemTweaks.IsTakeOwnershipKitAdded,
                "Opção 'Take Ownership (KitLugia)' adicionada ao menu de contexto.",
                "Opção removida do menu de contexto.");
        }

        /// <summary>
        /// Called by MainWindow when user right-clicks a file/folder for unlock.
        /// Pre-fills the path and triggers analysis automatically (aba 0).
        /// </summary>
        public void PreFillAndAnalyze(string path)
        {
            if (MainTabs != null) MainTabs.SelectedIndex = 0;
            if (TxtQuickPath != null) TxtQuickPath.Text = path;
            if (TxtTakeOwnPath != null) TxtTakeOwnPath.Text = path;
            if (BtnQuickAnalyze != null)
            {
                BtnQuickAnalyze.RaiseEvent(new RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent, BtnQuickAnalyze));
            }
        }

        /// <summary>
        /// Called by MainWindow / IPC when --takeown arrives. Abre na aba 1 e pré-preenche.
        /// </summary>
        public void PreFillAndTakeOwn(string path)
        {
            if (MainTabs != null) MainTabs.SelectedIndex = 1;
            if (TxtTakeOwnPath != null) TxtTakeOwnPath.Text = path;
            if (TxtQuickPath != null) TxtQuickPath.Text = path;
            // Auto-analisa permissões
            if (BtnTakeOwnAnalyze != null)
            {
                BtnTakeOwnAnalyze.RaiseEvent(new RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent, BtnTakeOwnAnalyze));
            }
        }

        // ─── Take Ownership logic ────────────────────────────────

        private async void BtnTakeOwnAnalyze_Click(object sender, RoutedEventArgs e)
        {
            string path = (TxtTakeOwnPath?.Text ?? TxtQuickPath?.Text ?? "").Trim();
            if (string.IsNullOrEmpty(path))
            {
                TakeOwnResultPanel.Visibility = Visibility.Visible;
                TxtTakeOwnResult.Text = "❌ Cole um caminho primeiro.";
                TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                TxtTakeOwnDetail.Text = "";
                return;
            }

            // Sync to other box
            if (TxtQuickPath != null) TxtQuickPath.Text = path;
            if (TxtTakeOwnPath != null) TxtTakeOwnPath.Text = path;

            TakeOwnResultPanel.Visibility = Visibility.Visible;
            TxtTakeOwnResult.Text = "🔍 Verificando permissões...";
            TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170));
            TxtTakeOwnDetail.Text = "";
            TakeOwnProgress.Visibility = Visibility.Visible;

            try
            {
                var info = await Task.Run(() => GetAclSummary(path));
                TakeOwnProgress.Visibility = Visibility.Collapsed;

                if (info.Exists)
                {
                    TxtTakeOwnResult.Text = $"📋 {info.Name} — dono atual: {info.Owner}";
                    TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 215, 0));
                    TxtTakeOwnDetail.Text = info.Detail + "\n\nClique em 'Assumir' para alterar o proprietário e aplicar as permissões solicitadas. ACLs que não puderem ser lidas serão preservadas; o Kit informará se o acesso continuar bloqueado.";
                }
                else
                {
                    TxtTakeOwnResult.Text = "❌ Caminho não encontrado.";
                    TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                    TxtTakeOwnDetail.Text = path;
                }
            }
            catch (Exception ex)
            {
                TakeOwnProgress.Visibility = Visibility.Collapsed;
                TxtTakeOwnResult.Text = $"❌ Erro: {ex.Message}";
                TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
            }
        }

        private async void BtnTakeOwnExecute_Click(object sender, RoutedEventArgs e)
        {
            string path = (TxtTakeOwnPath?.Text ?? TxtQuickPath?.Text ?? "").Trim();
            if (string.IsNullOrEmpty(path))
            {
                TakeOwnResultPanel.Visibility = Visibility.Visible;
                TxtTakeOwnResult.Text = "❌ Cole um caminho primeiro.";
                TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                return;
            }

            bool recursive = ChkRecursive?.IsChecked == true;
            bool grantFullControl = ChkTakeOwnFullControl?.IsChecked == true;
            bool isDir = Directory.Exists(path);
            if (!isDir)
            {
                int probe = FileTakeOwnership.ProbePath(path, out bool pExists, out bool pIsDir, out _);
                isDir = pExists ? pIsDir : false;
            }

            BtnTakeOwnExecute.IsEnabled = false;
            BtnTakeOwnExecute.Content = "⏳ Assumindo...";
            TakeOwnResultPanel.Visibility = Visibility.Visible;
            TakeOwnProgress.Visibility = Visibility.Visible;
            TakeOwnProgress.IsIndeterminate = true;
            TakeOwnProgress.Value = 0;
            TxtTakeOwnProgress.Visibility = Visibility.Visible;
            TxtTakeOwnProgress.Text = "Coletando arquivos...";
            TxtTakeOwnCurrentFile.Visibility = Visibility.Collapsed;
            TxtTakeOwnCurrentFile.Text = "";
            TxtTakeOwnResult.Text = $"👑 Assumindo {(isDir ? "pasta" : "arquivo")} {(recursive && isDir ? "(recursivo)" : "")} {(grantFullControl ? "(completo)" : "(rápido)")}...";
            TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 215, 0));
            TxtTakeOwnDetail.Text = $"{path}\nIsso pode levar alguns segundos em pastas grandes.";

            try
            {
                // Pipeline garantido: privilégios → ownership com preservação da DACL →
                // verificação de acesso. Fallback recursivo icacls não é automático.
                var result = await RunGuaranteedAsync(path, KitLugia.Core.GuaranteedAction.TakeOwnership,
                    recursive, grantFullControl, msg =>
                    {
                        TakeOwnProgress.IsIndeterminate = true;
                        TxtTakeOwnProgress.Text = msg;
                        TxtTakeOwnCurrentFile.Visibility = Visibility.Visible;
                        TxtTakeOwnCurrentFile.Text = "→ " + msg;
                    });
                TakeOwnProgress.Visibility = Visibility.Collapsed;

                if (result.Ok)
                {
                    TxtTakeOwnResult.Text = $"✅ {result.ItemsOwned} item(ns) agora são seus!";
                    TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(100, 220, 100));
                    TxtTakeOwnDetail.Text = isDir && recursive ? "Recursivo — incluiu todas as subpastas e arquivos." : "Pronto para editar/deletar.";
                    TxtTakeOwnProgress.Visibility = Visibility.Collapsed;
                    TxtTakeOwnCurrentFile.Visibility = Visibility.Collapsed;

                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowSuccess("TAKE OWNERSHIP", $"✅ {Path.GetFileName(path)}: {result.ItemsOwned} item(ns) assumidos.");
                }
                else
                {
                    TxtTakeOwnResult.Text = $"⚠️ {result.ItemsOwned} item(ns) ok, {result.Failed} falha(s)";
                    TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                    TxtTakeOwnDetail.Text = (result.NeedsAdmin
                        ? "⚠️ Precisa de administrador para itens protegidos (TrustedInstaller/System).\n"
                        : "") + string.Join("\n", result.Errors.Take(5));
                    TxtTakeOwnProgress.Visibility = Visibility.Collapsed;
                    TxtTakeOwnCurrentFile.Visibility = Visibility.Collapsed;

                    if (Application.Current.MainWindow is MainWindow mw)
                        mw.ShowError("TAKE OWNERSHIP", $"{Path.GetFileName(path)}: {result.Failed} falha(s).\n" + string.Join("\n", result.Errors.Take(3)));
                }
            }
            catch (Exception ex)
            {
                TakeOwnProgress.Visibility = Visibility.Collapsed;
                TxtTakeOwnResult.Text = $"❌ Erro: {ex.Message}";
                TxtTakeOwnResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                TxtTakeOwnDetail.Text = "";
            }
            finally
            {
                BtnTakeOwnExecute.IsEnabled = true;
                BtnTakeOwnExecute.Content = "👑 Assumir";
                // mantém progresso visível no sucesso/erro, esconde só no catch
            }
        }

        private static (bool Exists, string Name, string Owner, string Detail) GetAclSummary(string path)
        {
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    // .NET Exists retorna FALSE em caminhos com ACL negada (Windows.old) —
                    // o probe nativo distingue "negado" de "não existe".
                    int probe = FileTakeOwnership.ProbePath(path, out bool pExists, out bool pIsDir, out int errCode);
                    if (!pExists && probe != 5 && probe != 21)
                        return (false, "", "", "");
                    return (true,
                        Path.GetFileName(path.TrimEnd('\\')) ?? path,
                        "(acesso negado)",
                        $"A pasta/arquivo EXISTE mas a ACL nega leitura (erro {errCode}) — dono provável: TrustedInstaller/System (ex: Windows.old).\nClique em 'Assumir': o Kit usa SeTakeOwnershipPrivilege e preserva a DACL quando não consegue lê-la. Pode ser necessário ajustar permissões manualmente se a ACL continuar bloqueando o acesso.");
                }

                string name = Path.GetFileName(path.TrimEnd('\\')) ?? path;
                string owner = "?";
                string detail = "";

                try
                {
                    if (Directory.Exists(path))
                    {
                        var di = new DirectoryInfo(path);
                        var sec = di.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access | AccessControlSections.Group);
                        owner = sec.GetOwner(typeof(NTAccount))?.ToString() ?? "?";
                        var rules = sec.GetAccessRules(true, false, typeof(NTAccount));
                        detail = $"Tipo: Pasta  |  Regras: {rules.Count}  |  Dono: {owner}";
                    }
                    else
                    {
                        var fi = new FileInfo(path);
                        var sec = fi.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access | AccessControlSections.Group);
                        owner = sec.GetOwner(typeof(NTAccount))?.ToString() ?? "?";
                        var rules = sec.GetAccessRules(true, false, typeof(NTAccount));
                        detail = $"Tipo: Arquivo  |  Tamanho: {fi.Length} bytes  |  Regras: {rules.Count}  |  Dono: {owner}";
                    }
                }
                catch (Exception ex)
                {
                    detail = $"Não foi possível ler ACL: {ex.Message}";
                }

                return (true, name, owner, detail);
            }
            catch { return (false, "", "", ""); }
        }

        private List<KitLugia.Core.BlockingProcessInfo> _quickResults = new();

        private async void BtnQuickAnalyze_Click(object sender, RoutedEventArgs e)
        {
            string? path = TxtQuickPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path)) path = TxtTakeOwnPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path)) return;

            // sync
            if (TxtTakeOwnPath != null) TxtTakeOwnPath.Text = path;

            Logger.Log($"[FORCE STOP UI] === Analisar clicado para: {path}");
            Logger.Log($"[FORCE STOP UI] Admin: {SystemUtils.IsRunningAsAdministrator()}");

            string folderContents = ListFolderContents(path);
            Logger.Log($"[FORCE STOP UI] Conteudo do caminho:\n{folderContents}");

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                int probe = FileTakeOwnership.ProbePath(path, out bool pExists, out bool pIsDir, out int errCode);
                if (!pExists && probe != 5 && probe != 21)
                {
                    Logger.Log($"[FORCE STOP UI] Caminho nao encontrado no sistema!");
                    QuickResultPanel.Visibility = Visibility.Visible;
                    TxtQuickResult.Text = "❌ Caminho não encontrado no sistema.";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                    TxtQuickDetail.Text = folderContents;
                    QuickProcessList.ItemsSource = null;
                    BtnQuickRelease.Visibility = Visibility.Collapsed;
                    return;
                }
                if (pExists)
                    Logger.Log($"[FORCE STOP UI] Caminho existe mas ACL nega leitura (erro {errCode}) — continuando scan nativo.");
            }

            BtnQuickAnalyze.IsEnabled = false;
            TxtQuickResult.Text = "🔍 Analisando...";
            TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170));
            TxtQuickDetail.Text = folderContents;
            QuickResultPanel.Visibility = Visibility.Visible;
            QuickProcessList.ItemsSource = null;
            BtnQuickRelease.Visibility = Visibility.Collapsed;

            try
            {
                Logger.Log($"[FORCE STOP UI] Chamando FindBlockingProcesses...");
                _quickResults = await Task.Run(() => ForceStopUnlockService.FindBlockingProcesses(path));
                Logger.Log($"[FORCE STOP UI] FindBlockingProcesses retornou: {_quickResults.Count} resultado(s)");

                if (_quickResults.Count == 0)
                {
                    TxtQuickResult.Text = "✅ Nenhum processo bloqueador encontrado!";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(100, 220, 100));
                    TxtQuickDetail.Text = $"O arquivo/pasta esta livre para uso.\n\n{folderContents}";
                }
                else
                {
                    foreach (var r in _quickResults)
                        Logger.Log($"[FORCE STOP UI] Bloqueador: {r.DisplayLabel} | {r.DetailLabel}");
                    TxtQuickResult.Text = $"⚠️ {_quickResults.Count} processo(s) bloqueando este caminho:";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                    TxtQuickDetail.Text = "Selecione o que deseja liberar e clique no botão abaixo:";

                    QuickProcessList.ItemsSource = _quickResults;
                    BtnQuickRelease.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[FORCE STOP UI] ERRO na analise: {ex.GetType().Name}: {ex.Message}");
                TxtQuickResult.Text = $"❌ Erro: {ex.Message}";
                TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                TxtQuickDetail.Text = folderContents;
            }
            finally
            {
                BtnQuickAnalyze.IsEnabled = true;
            }
        }

        private async void BtnTryDelete_Click(object sender, RoutedEventArgs e)
        {
            string? path = TxtQuickPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path)) path = TxtTakeOwnPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path)) return;

            Logger.Log($"[FORCE STOP UI] === Tentar Deletar clicado para: {path}");
            Logger.Log($"[FORCE STOP UI] Admin: {SystemUtils.IsRunningAsAdministrator()}");

            string folderContents = ListFolderContents(path);
            Logger.Log($"[FORCE STOP UI] Conteudo do caminho:\n{folderContents}");

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                int probe = FileTakeOwnership.ProbePath(path, out bool pExists, out bool pIsDir, out int errCode);
                if (!pExists && probe != 5 && probe != 21)
                {
                    Logger.Log($"[FORCE STOP UI] Caminho nao encontrado no sistema!");
                    QuickResultPanel.Visibility = Visibility.Visible;
                    TxtQuickResult.Text = "❌ Caminho não encontrado no sistema.";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
                    TxtQuickDetail.Text = folderContents;
                    QuickProcessList.ItemsSource = null;
                    BtnQuickRelease.Visibility = Visibility.Collapsed;
                    return;
                }
                if (pExists)
                    Logger.Log($"[FORCE STOP UI] Caminho existe mas ACL nega leitura (erro {errCode}) — continuando.");
            }

            BtnTryDelete.IsEnabled = false;
            BtnTryDelete.Content = "⏳ Deletando...";
            TxtQuickResult.Text = "🔍 Tentando deletar...";
            TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170));
            TxtQuickDetail.Text = folderContents;
            QuickResultPanel.Visibility = Visibility.Visible;
            QuickProcessList.ItemsSource = null;
            BtnQuickRelease.Visibility = Visibility.Collapsed;

            try
            {
                // Pipeline garantido primeiro: assume propriedade quando a ACL nega, libera
                // bloqueadores e tenta os 6 métodos de deleção. Se nada conseguir agora, o
                // próprio pipeline agenda a remoção para o próximo boot — o usuário nunca
                // fica sem saída. Sem elevação, tudo roda num worker elevado (1 UAC).
                Logger.Log($"[FORCE STOP UI] Executando pipeline garantido de deleção...");
                var gDel = await RunGuaranteedAsync(path, KitLugia.Core.GuaranteedAction.Delete,
                    recursive: true, grantFullControl: false, msg => TxtQuickDetail.Text = msg);
                if (gDel.Ok)
                {
                    TxtQuickResult.Text = gDel.ScheduledForReboot
                        ? "🗑 Ainda em uso — remoção agendada para o próximo boot."
                        : "✅ Arquivo/pasta deletado com sucesso!";
                    TxtQuickResult.Foreground = new SolidColorBrush(gDel.ScheduledForReboot
                        ? Color.FromRgb(255, 200, 100)
                        : Color.FromRgb(100, 220, 100));
                    TxtQuickDetail.Text = gDel.Summary;
                    QuickProcessList.ItemsSource = null;
                    BtnQuickRelease.Visibility = Visibility.Collapsed;
                    return;
                }

                Logger.Log($"[FORCE STOP UI] Pipeline garantido não removeu — caindo no fluxo de bloqueadores.");
                var (deleted, errorMsg) = await Task.Run(() => ForceDeleteViaCmd(path));
                Logger.Log($"[FORCE STOP UI] Resultado do delete: Success={deleted}, Error={errorMsg}");

                bool stillExists = File.Exists(path) || Directory.Exists(path);
                Logger.Log($"[FORCE STOP UI] Arquivo ainda existe apos delete: {stillExists}");

                if (deleted)
                {
                    TxtQuickResult.Text = "\u2705 Arquivo/pasta deletado com sucesso!";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(100, 220, 100));
                    TxtQuickDetail.Text = "";
                    QuickProcessList.ItemsSource = null;
                    BtnQuickRelease.Visibility = Visibility.Collapsed;
                    return;
                }

                TxtQuickResult.Text = "\U0001f512 Arquivo bloqueado - identificando bloqueadores...";
                TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                TxtQuickDetail.Text = $"Windows nao conseguiu deletar: {errorMsg}";
                await Task.Delay(300);
                Logger.Log($"[FORCE STOP UI] Chamando FindBlockingProcesses...");
                _quickResults = await Task.Run(() => ForceStopUnlockService.FindBlockingProcesses(path));
                Logger.Log($"[FORCE STOP UI] FindBlockingProcesses retornou: {_quickResults.Count} resultado(s)");

                if (_quickResults.Count == 0)
                {
                    Logger.Log($"[FORCE STOP UI] Nenhum processo encontrado, tentando driver scan especifico...");
                    _quickResults = await Task.Run(() =>
                    {
                        var drivers = DriverUnlockService.FindBlockingDrivers(path);
                        Logger.Log($"[FORCE STOP UI] Driver scan direto retornou: {drivers.Count} driver(es)");
                        return drivers.Select(d => new KitLugia.Core.BlockingProcessInfo
                        {
                            Pid = d.Pid,
                            ProcessName = d.DriverName,
                            ExecutablePath = d.DriverPath,
                            HandleId = $"DRV:{d.ServiceName}",
                            HandleType = "Driver (.sys)",
                            AccessRights = d.CurrentState,
                            LockedPath = path,
                            IsSystemProcess = false,
                            IsSelected = true
                        }).ToList();
                    });
                }

                if (_quickResults.Count == 0)
                {
                    Logger.Log($"[FORCE STOP UI] NENHUM bloqueador encontrado em todas as tentativas.");
                    TxtQuickResult.Text = "\u26a0\ufe0f Delete falhou mas nenhum bloqueador encontrado.";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                    TxtQuickDetail.Text = $"Tente como Administrador ou aguarde o Windows liberar o arquivo.\n\n{folderContents}";
                }
                else
                {
                    Logger.Log($"[FORCE STOP UI] {_quickResults.Count} bloqueador(es) encontrado(s): {_quickResults[0].ProcessName} (PID {_quickResults[0].Pid})");
                    TxtQuickResult.Text = $"\U0001f512 {_quickResults.Count} bloqueador(es) encontrado(s):";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                    TxtQuickDetail.Text = "Selecione e clique Liberar, depois o delete sera retryado automaticamente:";
                    QuickProcessList.ItemsSource = _quickResults;
                    BtnQuickRelease.Visibility = Visibility.Visible;
                    _pendingDeletePath = path;
                    _retryDeleteAfterRelease = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[FORCE STOP UI] ERRO inesperado: {ex.GetType().Name}: {ex.Message}");
                TxtQuickResult.Text = $"\u274c Erro inesperado: {ex.Message}";
                TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
            }
            finally
            {
                BtnTryDelete.IsEnabled = true;
                BtnTryDelete.Content = "\U0001f5d1 Tentar Deletar";
            }

        }

        private static (bool Success, string Error) ForceDeleteViaCmd(string path)
        {
            Logger.Log($"[FORCE DELETE] Iniciado para: {path}");
            Logger.Log($"[FORCE DELETE] Admin: {SystemUtils.IsRunningAsAdministrator()}");

            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    Logger.Log($"[FORCE DELETE] Arquivo/pasta ja nao existe.");
                    return (true, "");
                }

                bool isDir = Directory.Exists(path);
                string cmd = isDir
                    ? $"cmd /c rmdir /s /q \"{path}\""
                    : $"cmd /c del /f /q \"{path}\"";

                Logger.Log($"[FORCE DELETE] Comando: {cmd}");

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c {cmd}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null)
                {
                    Logger.Log($"[FORCE DELETE] FALHA: Nao foi possivel iniciar cmd.exe");
                    return (false, "Nao foi possivel iniciar cmd.exe");
                }

                proc.WaitForExit(10000);
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                Logger.Log($"[FORCE DELETE] cmd.exe exit code: {proc.ExitCode}");
                if (!string.IsNullOrEmpty(stdout))
                    Logger.Log($"[FORCE DELETE] stdout: {stdout.Trim()}");
                if (!string.IsNullOrEmpty(stderr))
                    Logger.Log($"[FORCE DELETE] stderr: {stderr.Trim()}");

                bool gone = !File.Exists(path) && !Directory.Exists(path);
                Logger.Log($"[FORCE DELETE] Arquivo existe apos comando: {!gone}");
                if (gone) return (true, "");

                string reason = proc.ExitCode == 0
                    ? "Arquivo segurado por driver ou processo do sistema (del retornou 0 mas arquivo ainda existe)"
                    : $"cmd.exe exit code: {proc.ExitCode}";
                Logger.Log($"[FORCE DELETE] Falha: {reason}");
                return (false, reason);
            }
            catch (System.ComponentModel.Win32Exception w32)
            {
                Logger.Log($"[FORCE DELETE] Win32Exception: {w32.Message} (NativeErrorCode={w32.NativeErrorCode})");
                return (false, w32.Message);
            }
            catch (Exception ex)
            {
                Logger.Log($"[FORCE DELETE] Exception: {ex.GetType().Name}: {ex.Message}");
                return (false, ex.Message);
            }
        }

        private static string ListFolderContents(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    return $"Arquivo: {path}\nTamanho: {fi.Length} bytes\nModificado: {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}\nCriado: {fi.CreationTime:yyyy-MM-dd HH:mm:ss}";
                }

                if (!Directory.Exists(path))
                    return $"Caminho nao existe: {path}";

                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"Pasta: {path}");
                sb.AppendLine($"---");

                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(path))
                    {
                        var dirInfo = new DirectoryInfo(dir);
                        sb.AppendLine($"[DIR]  {dirInfo.Name}/");
                    }
                }
                catch (Exception ex) { sb.AppendLine($"Erro ao listar pastas: {ex.Message}"); }

                try
                {
                    foreach (var file in Directory.EnumerateFiles(path))
                    {
                        var fi = new FileInfo(file);
                        string sizeStr = fi.Length > 1024 * 1024
                            ? $"{fi.Length / (1024.0 * 1024.0):F1} MB"
                            : $"{fi.Length / 1024.0:F1} KB";
                        string sysMark = fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase) ? " [DRIVER]" : "";
                        sb.AppendLine($"[FILE] {fi.Name} ({sizeStr}, {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}){sysMark}");
                    }
                }
                catch (Exception ex) { sb.AppendLine($"Erro ao listar arquivos: {ex.Message}"); }

                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(path))
                    {
                        try
                        {
                            foreach (var file in Directory.EnumerateFiles(dir))
                            {
                                var fi = new FileInfo(file);
                                string sizeStr = fi.Length > 1024 * 1024
                                    ? $"{fi.Length / (1024.0 * 1024.0):F1} MB"
                                    : $"{fi.Length / 1024.0:F1} KB";
                                string sysMark = fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase) ? " [DRIVER]" : "";
                                sb.AppendLine($"  {fi.Name} ({sizeStr}){sysMark}");
                            }
                        }
                        catch { }
                    }
                }
                catch { }

                return sb.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                return $"Erro ao listar conteudo: {ex.Message}";
            }
        }

        private string? _pendingDeletePath;
        private bool _retryDeleteAfterRelease;

        private async void BtnQuickRelease_Click(object sender, RoutedEventArgs e)
        {
            string? path = TxtQuickPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path)) path = TxtTakeOwnPath?.Text?.Trim();
            if (string.IsNullOrEmpty(path) || _quickResults.Count == 0) return;

            var selected = _quickResults.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                TxtQuickDetail.Text = "Nenhum processo selecionado.";
                return;
            }

            Logger.Log($"[FORCE STOP UI] === Liberar Selecionados para: {path}");
            foreach (var s in selected)
                Logger.Log($"[FORCE STOP UI] Selecionado: {s.DisplayLabel} | {s.DetailLabel}");

            // O SHELL (explorer.exe) precisa ser AVISADO: reiniciar o shell e a acao que o
            // proprio Windows oferece (Gerenciador de Tarefas > Reiniciar), mas a barra de
            // tarefas, a area de trabalho e os icones somem por ~1-2 s e as janelas abertas
            // do Explorador de Arquivos fecham. O usuario tem que saber disso antes.
            if (selected.Any(s => s.IsShellBlocker)
                && Application.Current.MainWindow is MainWindow mwShell)
            {
                var aviso = await mwShell.ShowConfirmationDialog(
                    "O Windows Explorer esta segurando o arquivo\n\n" +
                    "Para soltar o handle e preciso REINICIAR o shell (exatamente o que o " +
                    "Gerenciador de Tarefas faz em \"Reiniciar\"):\n\n" +
                    "• A barra de tarefas, a area de trabalho e os icones somem por 1-2 segundos e voltam.\n" +
                    "• As janelas abertas do Explorador de Arquivos SERAO fechadas.\n" +
                    "• Os outros programas nao sao afetados.\n" +
                    "• Nao e reboot: nao mexe em driver, servico nem configuracao.\n\n" +
                    "Deseja continuar?");
                if (!aviso)
                {
                    Logger.Log("[FORCE STOP UI] Usuario cancelou: nao vai reiniciar o Explorer.");
                    TxtQuickDetail.Text = "Cancelado — o Explorer nao foi reiniciado.";
                    return;
                }
            }

            BtnQuickRelease.IsEnabled = false;
            BtnQuickRelease.Content = "⏳ Liberando...";
            TxtQuickDetail.Text = "Liberando processos...";

            try
            {
                // Pipeline garantido: privilégios → ownership quando a ACL nega → fecha
                // handles/mata processos/descarrega driver → confere. Se ainda houver handle
                // ativo (processo/driver de sistema que não pode ser finalizado), reporta que
                // continua travado — e NÃO agenda remoção (Liberar não pode apagar nada).
                // Sem elevação, tudo isso roda num worker elevado (1 UAC).
                var result = await RunGuaranteedAsync(path, KitLugia.Core.GuaranteedAction.ForceStop,
                    recursive: true, grantFullControl: false, msg => TxtQuickDetail.Text = msg);

                if (result.Ok)
                {
                    TxtQuickResult.Text = $"✅ {result.Summary}";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(100, 220, 100));
                }
                else
                {
                    TxtQuickResult.Text = $"⚠️ {result.Summary}";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                }

                TxtQuickDetail.Text = result.Errors.Count > 0
                    ? "Erros: " + string.Join("; ", result.Errors.Take(3))
                    : "Re-analisando...";

                await Task.Delay(500);
                _quickResults = await Task.Run(() => ForceStopUnlockService.FindBlockingProcesses(path));

                if (_quickResults.Count == 0)
                {
                    TxtQuickResult.Text = "✅ Liberado com sucesso!";
                    TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(100, 220, 100));
                    QuickProcessList.ItemsSource = null;
                    BtnQuickRelease.Visibility = Visibility.Collapsed;

                    if (_retryDeleteAfterRelease && !string.IsNullOrEmpty(_pendingDeletePath))
                    {
                        TxtQuickDetail.Text = "Re-tentando delete...";
                        try
                        {
                            var (retryOk, retryErr) = await Task.Run(() => ForceDeleteViaCmd(_pendingDeletePath));
                            if (retryOk)
                            {
                                TxtQuickResult.Text = "Arquivo/pasta deletado com sucesso!";
                                TxtQuickResult.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 220, 100));
                                TxtQuickDetail.Text = "";
                            }
                            else
                            {
                                TxtQuickResult.Text = "Liberado mas delete ainda falhou:";
                                TxtQuickResult.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 200, 100));
                                TxtQuickDetail.Text = retryErr;
                            }

                        }
                        catch (Exception deleteEx)
                        {
                            TxtQuickResult.Text = "⚠️ Liberado mas delete ainda falhou:";
                            TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 100));
                            TxtQuickDetail.Text = deleteEx.Message;
                        }
                        _retryDeleteAfterRelease = false;
                        _pendingDeletePath = null;
                    }
                    else
                    {
                        TxtQuickDetail.Text = "Nenhum processo bloqueador restante.";
                    }
                }
                else
                {
                    TxtQuickDetail.Text = $"Ainda bloqueado: {_quickResults.Count} processo(s) restante(s).";
                    QuickProcessList.ItemsSource = _quickResults;
                }
            }
            catch (Exception ex)
            {
                TxtQuickResult.Text = $"❌ Erro: {ex.Message}";
                TxtQuickResult.Foreground = new SolidColorBrush(Color.FromRgb(255, 120, 120));
            }
            finally
            {
                BtnQuickRelease.IsEnabled = true;
                BtnQuickRelease.Content = "⚡ Liberar Selecionados";
            }
        }

        private void BtnOpenWindow_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new KitLugia.GUI.Windows.ForceStopUnlockWindow
                {
                    Owner = Window.GetWindow(this)
                };
                string? path = TxtQuickPath?.Text?.Trim();
                if (string.IsNullOrEmpty(path)) path = TxtTakeOwnPath?.Text?.Trim();
                if (!string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path)))
                {
                    win.Loaded += (s, ev) =>
                    {
                        var txtPath = win.FindName("TxtPath") as TextBox;
                        if (txtPath != null)
                            txtPath.Text = path;
                    };
                }
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Não foi possível abrir a janela: {ex.Message}",
                    "Force Stop Unlock", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ─── Inline Context Menu Manager ──────────────────────────────

        private List<ForceStopUnlockService.ContextMenuEntry> _menuEntries = new();

        private async void BtnScanMenu_Click(object sender, RoutedEventArgs e)
        {
            TxtMenuEmpty.Text = "Escaneando...";
            TxtMenuEmpty.Visibility = Visibility.Visible;
            MenuEntryList.Visibility = Visibility.Collapsed;
            MenuFilterBar.Visibility = Visibility.Collapsed;
            MenuActionBar.Visibility = Visibility.Collapsed;

            try
            {
                _menuEntries = await System.Threading.Tasks.Task.Run(() =>
                    ForceStopUnlockService.ScanContextMenuEntries());

                ApplyMenuFilter();
                MenuFilterBar.Visibility = Visibility.Visible;
                MenuActionBar.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                TxtMenuEmpty.Text = $"Erro: {ex.Message}";
            }
        }

        private void MenuFilter_Changed(object sender, RoutedEventArgs e)
        {
            ApplyMenuFilter();
        }

        private void ApplyMenuFilter()
        {
            var filtered = _menuEntries.AsEnumerable();

            if (RdMenuKit?.IsChecked == true)
                filtered = filtered.Where(e => e.IsKitEntry);
            else if (RdMenuThird?.IsChecked == true)
                filtered = filtered.Where(e => !e.IsKitEntry);

            var list = filtered.ToList();
            MenuEntryList.ItemsSource = list;
            TxtMenuCount.Text = $"{list.Count} entrada(s)";

            if (list.Count == 0)
            {
                TxtMenuEmpty.Text = "Nenhuma entrada encontrada com este filtro";
                TxtMenuEmpty.Visibility = Visibility.Visible;
                MenuEntryList.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtMenuEmpty.Visibility = Visibility.Collapsed;
                MenuEntryList.Visibility = Visibility.Visible;
            }
        }

        private async void BtnRemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = _menuEntries.Where(e => e.IsSelected).ToList();
            if (selected.Count == 0) return;

            var names = string.Join("\n", selected.Take(10).Select(s => $"\u2022 {s.Label} ({s.Root})"));
            if (selected.Count > 10) names += $"\n... e mais {selected.Count - 10}";

            var confirm = MessageBox.Show(
                $"Remover {selected.Count} entrada(s)?\n\n{names}",
                "Gerenciador de Menu de Contexto",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            try
            {
                var (removed, failed) = await System.Threading.Tasks.Task.Run(() =>
                    ForceStopUnlockService.RemoveSelectedEntries(selected));

                if (Application.Current.MainWindow is MainWindow mw)
                {
                    if (removed > 0)
                        mw.ShowSuccess("MENU DE CONTEXTO", $"{removed} entrada(s) removida(s).{(failed > 0 ? $" {failed} falhou." : "")}");
                    else
                        mw.ShowInfo("MENU DE CONTEXTO", "Nenhuma entrada foi removida.");
                }

                await System.Threading.Tasks.Task.Run(() =>
                {
                    _menuEntries = ForceStopUnlockService.ScanContextMenuEntries();
                });
                ApplyMenuFilter();
            }
            catch (Exception ex)
            {
                TxtMenuEmpty.Text = $"Erro: {ex.Message}";
            }
        }
    }
}
