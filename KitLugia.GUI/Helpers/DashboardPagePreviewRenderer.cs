using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KitLugia.GUI.Pages;
using KitLugia.GUI.Pages.WindowsSettings;

namespace KitLugia.GUI.Helpers
{
    /// <summary>
    /// Renderiza a interface XAML real de cada página sem navegar até ela.
    /// A página fica desconectada da árvore visual: Loaded/Unloaded não disparam,
    /// portanto scanners e operações vinculados à navegação não são iniciados.
    /// </summary>
    internal static class DashboardPagePreviewRenderer
    {
        private const int PreviewWidth = 760;
        private const int MinimumPreviewHeight = 390;
        private const int MaximumPreviewHeight = 6000;

        public static BitmapSource? Render(string title)
        {
            Page? page = null;
            try
            {
                page = CreatePage(title);
                if (page == null) return null;

                // Mede com altura ilimitada para que os ScrollViewers internos
                // entreguem a extensão completa do conteúdo, em vez de capturar
                // somente o viewport que aparece quando a página é aberta.
                page.Width = PreviewWidth;
                page.Height = double.NaN;
                page.Measure(new System.Windows.Size(PreviewWidth, double.PositiveInfinity));
                double measuredHeight = Math.Max(MinimumPreviewHeight, page.DesiredSize.Height);
                int captureHeight = (int)Math.Ceiling(Math.Min(MaximumPreviewHeight, measuredHeight));
                page.Arrange(new Rect(0, 0, PreviewWidth, captureHeight));
                page.UpdateLayout();

                var bitmap = new RenderTargetBitmap(PreviewWidth, captureHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(page);
                bitmap.Freeze();
                KitLugia.Core.Logger.Log($"[DASHBOARD PREVIEW] '{title}': captura {PreviewWidth}x{captureHeight}px (medido {measuredHeight:F0}px).");
                return bitmap;
            }
            catch (Exception ex)
            {
                KitLugia.Core.Logger.Log($"[DASHBOARD PREVIEW] Falha ao renderizar '{title}': {ex.Message}");
                return null;
            }
            finally
            {
                try
                {
                    if (page != null)
                    {
                        page.DataContext = null;
                        page.GetType().GetMethod("Cleanup", System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                            null, Type.EmptyTypes, null)?.Invoke(page, null);
                    }
                }
                catch { }
            }
        }

        private static Page? CreatePage(string title)
        {
            string key = title.ToLowerInvariant();
            // ScreenPage cria uma pasta de perfil e consulta o monitor no construtor;
            // evitamos esses efeitos colaterais no hover.
            if (key.Contains("tela e cores")) return null;

            if (key.Contains("otimizações avançadas")) return new TweaksPage();
            if (key.Contains("armazenamento") || key.Contains("limpeza")) return new CleanupPage();
            if (key.Contains("bloatware") || key.Contains("aplicativos")) return new AppsPage();
            if (key.Contains("gameboost")) return new GameBoostPage();
            if (key.Contains("configurações do windows")) return new WindowsPage();
            if (key.Contains("exm")) return new ExmTweaksPage();
            if (key.Contains("iso editor")) return new IsoEditorPage();
            if (key.Contains("gerenciador de discos")) return new PartitionsPage();
            if (key.Contains("consertar windows via iso")) return new RepairsPage();
            if (key.Contains("winboot")) return new WinbootPage();
            if (key.Contains("quick install")) return new QuickInstallPage();
            if (key.Contains("rufus")) return new RufusPage();
            if (key.Contains("reparos do sistema")) return new RepairsPage();
            if (key.Contains("diagnóstico")) return new DiagnosticPage();
            if (key.Contains("drivers")) return new DriversPage();
            if (key.Contains("rede")) return new NetworkPage();
            if (key.Contains("privacidade")) return new PrivacyPage();
            if (key.Contains("segurança")) return new SecurityPage();
            if (key.Contains("integridade")) return new IntegrityPage();
            if (key.Contains("activation scripts")) return new ActivationPage();
            if (key.Contains("trayicon")) return new TraySettingsPage();
            if (key.Contains("atualizações do kit")) return new UpdatePage();
            if (key.Contains("planos de energia")) return new ToolsPage(0);
            if (key.Contains("wintune")) return new WinTunePage();
            if (key.Contains("shrink")) return new HopsShrinkPage();
            if (key.Contains("winpe")) return new WinpeToolsPage();
            if (key.Contains("fresh install")) return new ReinstallPreservePage();
            if (key.Contains("windows update")) return new WindowsUpdatePage();
            return null;
        }
    }
}
