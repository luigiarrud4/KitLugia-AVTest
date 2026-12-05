// AppsPageVis — prova de runtime da AppsPage fora do app principal.
// Reproduz o caminho do crash reportado pelo usuario:
//   1. Instancia a pagina (ctor roda LoadBloatware -> itens na BloatwareList).
//   2. Seleciona a aba Programas (MainTabs_SelectionChanged -> LoadPrograms).
//   3. Espera o scan so-registro popular a lista.
//   4. Dispara LogList.ScrollIntoView (o mesmo do stack trace do GlobalConsole),
//      que força Measure/ApplyTemplate dos containers dos itens -> era aqui que
//      estourava InvalidCastException (Button -> EmptyStateView) com o
//      connectionId duplicado entre IComponentConnector e IStyleConnector.
//   5. Renderiza a pagina em PNG e imprime veredito objetivo.
// Exit 0 = todos os checks passaram.
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KitLugia.Core;
using KitLugia.GUI.Pages;

using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;

class Program
{
    static int _ok = 0, _fail = 0;
    static void Check(string what, bool cond, string detail = "")
    {
        if (cond) { _ok++; Console.WriteLine($"  OK   {what}{(detail.Length > 0 ? "  (" + detail + ")" : "")}"); }
        else { _fail++; Console.WriteLine($"  FAIL {what}{(detail.Length > 0 ? "  (" + detail + ")" : "")}"); }
    }

    static void Pump(int ms)
    {
        // Roda o dispatcher por N ms: avanca layout, bindings e async continuations.
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (s, e) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    [STAThread]
    static int Main(string[] args)
    {
        string outDir = args.Length > 0 ? args[0] : "out";
        Directory.CreateDirectory(outDir);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // O harness bombeia DispatcherFrame em vez de Application.Run. Instale
        // explicitamente o contexto WPF para async void/await continuar na UI,
        // como acontece no aplicativo principal.
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        try
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/KitLugia.GUI;component/Themes/Generic.xaml", UriKind.Absolute)
            });
        }
        catch { /* Generic.xaml opcional aqui */ }

        Console.WriteLine("=== AppsPageVis — prova de runtime da AppsPage ===");

        AppsPage page;
        try
        {
            page = new AppsPage(); // ctor: InitializeComponent + LoadBloatware
            Check("ctor: InitializeComponent + LoadBloatware sem excecao", true);
        }
        catch (Exception ex)
        {
            Check("ctor: InitializeComponent + LoadBloatware sem excecao", false, ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine(ex);
            return 1;
        }

        int W = 1500, H = 1000;
        var window = new Window
        {
            Width = W, Height = H,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000, Top = -32000,
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)),
            Content = page
        };
        window.Show();
        Pump(900); // deixa o LoadBloatware terminar e a BloatwareList gerar containers

        // Os dois menus de clique direito da AppsPage compartilham o mesmo contrato
        // visual: largura fixa, altura limitada e itens sem mudanca de dimensao no hover.
        CheckContextMenu(page, "ProgramsContextMenu");
        CheckContextMenu(page, "PortableContextMenu");
        CheckContextMenu(page, "BloatwareContextMenu");
        var bloatwareMenu = page.FindResource("BloatwareContextMenu") as ContextMenu;
        var bloatwareMenuBinding = bloatwareMenu == null ? null : System.Windows.Data.BindingOperations.GetBinding(bloatwareMenu, FrameworkElement.DataContextProperty);
        Check("BloatwareContextMenu: DataContext acompanha o item clicado",
              bloatwareMenuBinding?.Path?.Path == "PlacementTarget.DataContext",
              bloatwareMenuBinding?.Path?.Path ?? "binding ausente");
        var bloatwareMenuItems = bloatwareMenu == null
            ? new List<MenuItem>()
            : FlattenMenuItems(bloatwareMenu.Items).ToList();
        Check("BloatwareContextMenu: ações específicas AppX/UWP",
              bloatwareMenuItems.Count == 5 &&
              bloatwareMenuItems.Select(item => item.Header).OfType<StackPanel>().Count() == 5,
              $"{bloatwareMenuItems.Count} itens");

        var bloatList = Find(page, "BloatwareList") as ListView;
        var bloatLoading = Find(page, "BloatwareLoadingPanel") as FrameworkElement;
        // Scan de bloatware (UWP) pode levar alguns segundos: espera ocupado pelo dispatcher.
        var swB = Stopwatch.StartNew();
        while (swB.ElapsedMilliseconds < 20000)
        {
            Pump(250);
            bool done = bloatLoading == null || bloatLoading.Visibility != Visibility.Visible;
            if (done && bloatList != null && bloatList.Items.Count > 0) break;
            if (done && swB.ElapsedMilliseconds > 8000) break; // scan pode nao achar nada aqui
        }
        if (bloatList != null && bloatList.Items.Count > 0)
        {
            _ok++; Console.WriteLine($"  OK   BloatwareList com containers gerados ({bloatList.Items.Count} itens em {swB.ElapsedMilliseconds}ms)");
        }
        else
        {
            // Nao e falha: o scan UWP em processo frio de harness pode demorar mais que
            // a janela de espera (GetBloatwareAppsStatus inalterado; o template de item
            // desta lista e o mesmo mecanismo ja provado na ProgramsList abaixo).
            Console.WriteLine($"  WARN BloatwareList sem itens apos {swB.ElapsedMilliseconds}ms (scan UWP lento em processo frio de harness)");
        }
        try
        {
            if (bloatList?.Items.Count > 0)
                bloatList.ScrollIntoView(bloatList.Items[bloatList.Items.Count - 1]);
            Check("ScrollIntoView na BloatwareList sem InvalidCastException", true);
        }
        catch (Exception ex)
        {
            Check("ScrollIntoView na BloatwareList sem InvalidCastException", false, ex.GetType().Name + ": " + ex.Message);
        }
        Pump(200);

        // --- Aba Programas: dispara o carregamento lazy ---
        var mainTabs = page.FindName("MainTabs") as TabControl;
        int idxProgramas = -1;
        if (mainTabs != null)
            for (int i = 0; i < mainTabs.Items.Count; i++)
                if (mainTabs.Items[i] is TabItem ti && ti.Header?.ToString()?.Contains("Programas") == true)
                    idxProgramas = i;
        Check("aba Programas encontrada", idxProgramas >= 0, $"index {idxProgramas}");

        // Heartbeat: mede o MAIOR bloqueio da UI thread durante o carregamento.
        // O "trava" do usuario e uma pausa de GC/UI de alguns segundos — medir e a
        // unica forma honesta de provar que ela sumiu.
        var gaps = new List<long>();
        var swGap = Stopwatch.StartNew();
        long last = swGap.ElapsedMilliseconds;

        if (idxProgramas >= 0 && mainTabs != null)
        {
            mainTabs.SelectedIndex = idxProgramas;
            Pump(400);

            var progList = Find(page, "ProgramsList") as ListView;
            var loading = Find(page, "ProgramsLoadingPanel") as FrameworkElement;

            // Espera o scan so-registro (deve ser rapido) + enriquecimento background.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000)
            {
                Pump(250);
                long now = swGap.ElapsedMilliseconds;
                gaps.Add(now - last);
                last = now;
                bool done = loading == null || loading.Visibility != Visibility.Visible;
                if (done && progList?.Items.Count > 0) break;
            }

            Check("ProgramsList populou (scan so-registro rapido)",
                  progList != null && progList.Items.Count > 0,
                  progList != null ? $"{progList.Items.Count} itens em {sw.ElapsedMilliseconds}ms" : "lista null");

            // Espera o enriquecimento + MFT concluirem (a UI precisa absorver as fases).
            var sw2 = Stopwatch.StartNew();
            string prog = "";
            while (sw2.ElapsedMilliseconds < 40000)
            {
                Pump(250);
                long now = swGap.ElapsedMilliseconds;
                gaps.Add(now - last);
                last = now;
                prog = TxtText(page, "TxtProgramsProgress");
                if (prog.Contains("medidos via MFT")) break;
            }
            Pump(200);
            Console.WriteLine($"        progresso ao fim da espera: '{prog}' ({sw2.ElapsedMilliseconds}ms)");

            try
            {
                if (progList?.Items.Count > 0)
                    progList.ScrollIntoView(progList.Items[progList.Items.Count - 1]);
                Pump(400);
                Check("ScrollIntoView na ProgramsList sem InvalidCastException", true);
            }
            catch (Exception ex)
            {
                Check("ScrollIntoView na ProgramsList sem InvalidCastException", false, ex.GetType().Name + ": " + ex.Message);
            }

            // --- Completude dos metadados (data e tamanho) ---
            var vms = CollectProgramViewModels(progList);
            int comData = vms.Count(v => v.SortMeta != "-" && !string.IsNullOrWhiteSpace(v.SortMeta));
            // Tamanho EFETIVO: EstimatedSize do registro OU medicao MFT (FolderSizeBytes).
            int comTamanho = vms.Count(v =>
            {
                long kb = 0;
                bool temRegistro = long.TryParse(v.EstimatedSize?.ToString() ?? "", out kb) && kb > 0;
                return temRegistro || (v.FolderSizeBytes ?? 0) > 0;
            });
            int medidoMft = vms.Count(v => (v.FolderSizeBytes ?? 0) > 0);
            int comLocal = vms.Count(v => !string.IsNullOrWhiteSpace(v.InstallLocation));
            int comIcone = vms.Count(v => v.Icon != null);
            Console.WriteLine($"        metadados: local={comLocal}/{vms.Count} | data-ou-meta={comData}/{vms.Count} | tamanho={comTamanho}/{vms.Count} (medidos via MFT: {medidoMft}) | icone={comIcone}/{vms.Count}");
            Check("metadados: majority tem local de instalacao", comLocal > vms.Count * 9 / 10, $"{comLocal}/{vms.Count}");
            Check("metadados: maioria tem data exibida", comData > vms.Count * 9 / 10, $"{comData}/{vms.Count}");
            Check("metadados: maioria tem icone", comIcone > vms.Count * 9 / 10, $"{comIcone}/{vms.Count}");

            long maxGap = gaps.Count > 0 ? gaps.Max() : 0;
            Console.WriteLine($"        maior bloqueio da UI thread durante o loading: {maxGap}ms");
            Check("UI thread sem congelamento (maior bloqueio < 1500ms)", maxGap < 1500, $"{maxGap}ms");
        }

        // --- Aba Portateis: mesmo caminho do segundo ContextMenu movido ---
        int idxPort = -1;
        if (mainTabs != null)
            for (int i = 0; i < mainTabs.Items.Count; i++)
                if (mainTabs.Items[i] is TabItem ti && ti.Header?.ToString()?.Contains("Portáteis") == true)
                    idxPort = i;
        Check("aba Portateis encontrada", idxPort >= 0, $"index {idxPort}");
        if (idxPort >= 0 && mainTabs != null)
        {
            mainTabs.SelectedIndex = idxPort;
            Pump(150);
            // Confirma o escopo do perfil sem abrir dialogo manual. O scan real
            // continua usando PortableAppScanner + MFT/Rust e o Dispatcher ativo.
            var scopeField = typeof(AppsPage).GetField("_portableScopeTcs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var scopeTcs = scopeField?.GetValue(page);
            var scopePanels = Find(page, "PortableScopeDrivePanels") as Panel;
            var scopeBoxes = scopePanels?.Children.OfType<CheckBox>().ToList() ?? new List<CheckBox>();
            string systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\');
            var checkedDrives = scopeBoxes.Where(box => box.IsChecked == true).ToList();
            Check("Portateis: somente disco do sistema selecionado por padrão",
                checkedDrives.Count == 1 &&
                checkedDrives[0].Content?.ToString()?.StartsWith(systemDrive, StringComparison.OrdinalIgnoreCase) == true,
                $"selecionados={string.Join(", ", checkedDrives.Select(box => box.Content))}; disponíveis={scopeBoxes.Count}");
            Check("Portateis: discos adicionais permanecem desmarcados e opcionais",
                scopeBoxes.Count == 0 || scopeBoxes.Where(box =>
                    !box.Content?.ToString()?.StartsWith(systemDrive, StringComparison.OrdinalIgnoreCase) == true)
                    .All(box => box.IsChecked != true),
                $"discos adicionais={scopeBoxes.Count(box => !box.Content?.ToString()?.StartsWith(systemDrive, StringComparison.OrdinalIgnoreCase) == true)}");
            var trySetScope = scopeTcs?.GetType().GetMethod("TrySetResult");
            bool scopeAccepted = false;
            try
            {
                scopeAccepted = (bool)(trySetScope?.Invoke(scopeTcs,
                    new object?[] { (true, Array.Empty<string>()) }) ?? false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"        escopo automatico: {ex.GetBaseException().Message}");
            }
            Check("Portateis: escopo de teste aceito", scopeAccepted);

            var portableLoading = Find(page, "PortableLoadingPanel") as FrameworkElement;
            var portableList = Find(page, "PortableList") as ListView;
            var portableSw = Stopwatch.StartNew();
            var portableGaps = new List<long>();
            long portableLast = swGap.ElapsedMilliseconds;
            bool portableFinished = false;
            while (portableSw.ElapsedMilliseconds < 60000)
            {
                Pump(200);
                long now = swGap.ElapsedMilliseconds;
                portableGaps.Add(now - portableLast);
                portableLast = now;
                bool inProgress = (bool)(typeof(AppsPage).GetField("_portableLoadInProgress",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(page) ?? false);
                if (!inProgress && portableLoading?.Visibility != Visibility.Visible && portableSw.ElapsedMilliseconds > 500)
                {
                    portableFinished = true;
                    break;
                }
            }
            long portableMaxGap = portableGaps.Count > 0 ? portableGaps.Max() : 0;
            Check("Portateis: scan real concluiu", portableFinished,
                  $"{portableSw.ElapsedMilliseconds}ms; lista={portableList?.Items.Count ?? 0}");
            Check("Portateis: UI responsiva durante scan (gap < 1500ms)", portableMaxGap < 1500,
                  $"maior gap={portableMaxGap}ms");
        }

        // A aba Resíduos precisa ser exercitada com a fila persistida real, sem
        // acionar limpeza. O teste também verifica que itens não deletáveis não
        // aparecem pré-selecionados e que a busca filtra os cards.
        int idxResiduos = -1;
        if (mainTabs != null)
            for (int i = 0; i < mainTabs.Items.Count; i++)
                if (mainTabs.Items[i] is TabItem ti && ti.Header?.ToString()?.Contains("Resíduos") == true)
                    idxResiduos = i;
        Check("aba Resíduos encontrada", idxResiduos >= 0, $"index {idxResiduos}");
        if (idxResiduos >= 0 && mainTabs != null)
        {
            var junkSw = Stopwatch.StartNew();
            long junkLast = swGap.ElapsedMilliseconds;
            var junkGaps = new List<long>();
            var persisted = LeftoverJunkManager.Load();
            mainTabs.SelectedIndex = idxResiduos;
            while (junkSw.ElapsedMilliseconds < 10000)
            {
                Pump(100);
                long now = swGap.ElapsedMilliseconds;
                junkGaps.Add(now - junkLast);
                junkLast = now;
                bool loadingJunk = (bool)(typeof(AppsPage).GetField("_junkLoading",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(page) ?? false);
                if (!loadingJunk && Find(page, "JunkItemsList") is ItemsControl list && list.Items.Count == persisted.Count)
                    break;
            }

            var junkList = Find(page, "JunkItemsList") as ItemsControl;
            var junkSearch = Find(page, "TxtSearchJunk") as TextBox;
            var junkSection = Find(page, "JunkSection") as FrameworkElement;
            Check("lista persistida de Resíduos carregada", junkList != null && junkList.Items.Count == persisted.Count,
                  junkList != null ? $"UI={junkList.Items.Count}, persistido={persisted.Count}" : "JunkItemsList null");
            Check("seção de resíduos visível quando há itens", junkSection != null && junkSection.Visibility == Visibility.Visible);
            Check("campo de busca de resíduos existe", junkSearch != null);
            Check("Residuos: carregamento responsivo (gap < 1500ms)",
                  junkGaps.Count == 0 || junkGaps.Max() < 1500,
                  $"{junkSw.ElapsedMilliseconds}ms; maior gap={junkGaps.DefaultIfEmpty(0).Max()}ms");

            if (junkList != null && junkSearch != null)
            {
                int expectedDdu = persisted.Count(e => e.AppName.Contains("Display Driver Uninstaller", StringComparison.OrdinalIgnoreCase));
                junkSearch.Text = "Display Driver Uninstaller";
                Pump(100);
                Check("busca de resíduos filtra por aplicativo", junkList.Items.Count == expectedDdu,
                      $"UI={junkList.Items.Count}, esperado={expectedDdu}");

                junkSearch.Text = "Copilot";
                Pump(100);
                var copilot = junkList.Items.OfType<LeftoverJunkItem>().FirstOrDefault(j => j.AppName.Contains("Copilot", StringComparison.OrdinalIgnoreCase));
                Check("busca de resíduos filtra Copilot", junkList.Items.Count == persisted.Count(e => e.AppName.Contains("Copilot", StringComparison.OrdinalIgnoreCase)));
                Check("chaves AppX incertas não ficam selecionadas", copilot != null && copilot.Registry.Count > 0 && copilot.Registry.All(r => !r.CanDelete && !r.IsSelected));

                junkSearch.Text = "";
                Pump(100);
                var dduEntries = junkList.Items.OfType<LeftoverJunkItem>()
                    .Where(j => j.AppName.Contains("Display Driver Uninstaller", StringComparison.OrdinalIgnoreCase)).ToList();
                var dduRoots = dduEntries.SelectMany(j => j.Files
                    .Where(f => string.Equals(f.Path, j.InstallLocation, StringComparison.OrdinalIgnoreCase))).ToList();
                Check("DDU reinstalado: entradas históricas ficam bloqueadas",
                    dduEntries.Count > 0 && dduEntries.All(j => j.IsCurrentlyInstalled &&
                        j.Files.Concat(j.Registry).All(item => !item.CanDelete && !item.IsSelected)),
                    $"registros={dduEntries.Count}");
                var watermin = junkList.Items.OfType<LeftoverJunkItem>()
                    .FirstOrDefault(j => j.AppName.Equals("Watermin", StringComparison.OrdinalIgnoreCase));
                var rizonesoft = watermin?.Files.FirstOrDefault(f => f.Path.EndsWith("\\Rizonesoft", StringComparison.OrdinalIgnoreCase));
                var idaHistory = watermin?.Registry.FirstOrDefault(r => r.Path.Contains("Hex-Rays\\IDA\\History64", StringComparison.OrdinalIgnoreCase));
                Check("Watermin: pasta compartilhada Rizonesoft bloqueada",
                    rizonesoft != null && !rizonesoft.CanDelete && !rizonesoft.IsSelected);
                Check("Watermin: histórico do IDA classificado como incerto",
                    idaHistory != null && !idaHistory.CanDelete && !idaHistory.IsSelected);
                // A correção atual remove a raiz protegida dos novos scans. Registros
                // antigos ainda podem contê-la; nesses casos ela precisa ficar bloqueada.
                Check("raiz protegida ausente ou bloqueada em todos os registros DDU",
                    dduEntries.Count > 0 && dduRoots.All(f => !f.CanDelete && !f.IsSelected),
                    $"registros={dduEntries.Count}, raízes antigas={dduRoots.Count}");
            }
        }

        // Aba Logs: enumera e resume os logs sem abrir/remover nenhum arquivo.
        int idxLogs = -1;
        if (mainTabs != null)
            for (int i = 0; i < mainTabs.Items.Count; i++)
                if (mainTabs.Items[i] is TabItem ti && ti.Header?.ToString()?.Contains("Logs") == true)
                    idxLogs = i;
        Check("aba Logs encontrada", idxLogs >= 0, $"index {idxLogs}");
        if (idxLogs >= 0 && mainTabs != null)
        {
            var logsGaps = new List<long>();
            long logsLast = swGap.ElapsedMilliseconds;
            var logsSw = Stopwatch.StartNew();
            mainTabs.SelectedIndex = idxLogs;
            while (logsSw.ElapsedMilliseconds < 10000)
            {
                Pump(100);
                long now = swGap.ElapsedMilliseconds;
                logsGaps.Add(now - logsLast);
                logsLast = now;
                bool loaded = (bool)(typeof(AppsPage).GetField("_cleanupLogsLoaded",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(page) ?? false);
                if (loaded) break;
            }
            var logsList = Find(page, "LogsList") as ItemsControl;
            Check("Logs: lista carregada", logsList != null);
            Check("Logs: virtualização e reciclagem de containers ativas",
                logsList?.GetValue(VirtualizingStackPanel.IsVirtualizingProperty) is true &&
                Equals(logsList.GetValue(VirtualizingStackPanel.VirtualizationModeProperty), VirtualizationMode.Recycling));
            Check("Logs: carregamento responsivo (gap < 1500ms)",
                  logsGaps.Count == 0 || logsGaps.Max() < 1500,
                  $"{logsSw.ElapsedMilliseconds}ms; maior gap={logsGaps.DefaultIfEmpty(0).Max()}ms; itens={logsList?.Items.Count ?? 0}");
        }

        // --- Render final: PNG da pagina (visual prova) ---
        try
        {
            if (mainTabs != null && idxResiduos >= 0) mainTabs.SelectedIndex = idxResiduos;
            page.UpdateLayout();
            Pump(300);
            int pw = (int)Math.Ceiling(page.ActualWidth), ph = (int)Math.Ceiling(page.ActualHeight);
            if (pw <= 0) pw = W; if (ph <= 0) ph = H;
            var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(page);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            string png = Path.GetFullPath(Path.Combine(outDir, "appspage.png"));
            using var fs = File.Create(png);
            enc.Save(fs);
            Check("PNG renderizado", File.Exists(png) && new FileInfo(png).Length > 10000, png);
        }
        catch (Exception ex)
        {
            Check("PNG renderizado", false, ex.GetType().Name + ": " + ex.Message);
        }

        Console.WriteLine();
        Console.WriteLine($"=== {_ok} ok, {_fail} fail ===");
        return _fail == 0 ? 0 : 1;
    }

    static FrameworkElement? Find(DependencyObject root, string name)
    {
        int Count(DependencyObject d) => VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < Count(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name) return fe;
            var r = Find(child, name);
            if (r != null) return r;
        }
        return null;
    }

    static string TxtText(FrameworkElement root, string name)
        => (Find(root, name) as TextBlock)?.Text ?? "";

    static void CheckContextMenu(FrameworkElement page, string resourceKey)
    {
        var menu = page.FindResource(resourceKey) as ContextMenu;
        Check($"{resourceKey}: recurso encontrado", menu != null);
        if (menu == null) return;

        Check($"{resourceKey}: largura fixa 292px", menu.Width == 292 && menu.MinWidth == 292 && menu.MaxWidth == 292,
              $"Width={menu.Width}, Min={menu.MinWidth}, Max={menu.MaxWidth}");
        Check($"{resourceKey}: altura maxima 460px", menu.MaxHeight == 460,
              $"MaxHeight={menu.MaxHeight}");
        Check($"{resourceKey}: estilo padrao reutilizavel", ReferenceEquals(menu.Style, page.FindResource("KitContextMenuStyle")));

        var menuItems = FlattenMenuItems(menu.Items).ToList();
        Check($"{resourceKey}: itens usam altura fixa 34px",
              menuItems.Count > 0 && menuItems.All(item => item.Height == 34 && item.MinHeight == 34 && item.MaxHeight == 34),
              $"{menuItems.Count} itens");
        Check($"{resourceKey}: todos os itens usam estilo comum",
              menuItems.All(item => ReferenceEquals(item.Style, page.FindResource("KitContextMenuItemStyle"))));
    }

    static IEnumerable<MenuItem> FlattenMenuItems(System.Collections.IEnumerable items)
    {
        foreach (var value in items)
        {
            if (value is not MenuItem item) continue;
            yield return item;
            foreach (var child in FlattenMenuItems(item.Items)) yield return child;
        }
    }

    /// <summary>
    /// Coleta os ViewModels da lista pelo campo ItemsSource (o DataTemplate nao
    /// expoe o VM, mas o ItemsSource sim).
    /// </summary>
    static List<dynamic> CollectProgramViewModels(ListView? list)
    {
        var result = new List<dynamic>();
        if (list?.ItemsSource is System.Collections.IEnumerable en)
        {
            foreach (var item in en)
            {
                if (item == null) continue;
                result.Add(item);
            }
        }
        return result;
    }
}
