using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/KitLugia.GUI;component/Themes/Generic.xaml")
        });
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var tipo = Type.GetType("KitLugia.GUI.Pages.TraySettingsPage, KitLugia.GUI")!;
        var pagina = (FrameworkElement)Activator.CreateInstance(tipo)!;
        var janela = new Window { Width = 1100, Height = 900, Left = -32000, Top = -32000, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Content = pagina };
        janela.Show();
        Pump(1500);

        var tgl = pagina.FindName("TglDiskSection") as ToggleButton;
        var panel = pagina.FindName("PanelDiskSection") as StackPanel;
        var list = pagina.FindName("DiskProcessPanel") as StackPanel;
        var summary = pagina.FindName("TxtDiskSummary") as TextBlock;
        Console.WriteLine($"antes: tgl={(tgl != null)} panel={(panel != null)} vis={panel?.Visibility}");

        tgl!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(2500);
        tgl.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(2200);
        Console.WriteLine($"depois: vis={panel!.Visibility} itens={list!.Children.Count} resumo=\"{summary!.Text}\"");
        janela.Close();
        return 0;
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }
}
