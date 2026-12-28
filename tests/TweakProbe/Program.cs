using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using KitLugia.GUI.Pages;

internal static class Program
{
    private static readonly FieldInfo? LoadField =
        typeof(TweaksPage).GetField("_loadCompleted", BindingFlags.Instance | BindingFlags.NonPublic);
    private static int _waitMs = 500;

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        Console.WriteLine("ELEVATED=" + principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/KitLugia.GUI;component/Themes/Generic.xaml")
        });
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.WriteLine("UI_EXCEPTION " + e.Exception.GetType().Name + ": " + e.Exception.Message);
            e.Handled = true;
        };
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var page = new TweaksPage();
        var window = new Window
        {
            Width = 1200,
            Height = 900,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            Content = page,
        };
        window.Show();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 60000 && LoadField?.GetValue(page) is not true)
            Pump(100);
        bool loaded = LoadField?.GetValue(page) is true;
        Console.WriteLine($"LOADED={loaded} after {sw.ElapsedMilliseconds}ms");

        var boxes = FindCheckBoxes(page)
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .OrderBy(c => c.Name)
            .ToList();
        Console.WriteLine($"CHECKBOXES={boxes.Count}");
        foreach (var cb in boxes)
            Console.WriteLine($"  {cb.Name,-32} checked={cb.IsChecked} enabled={cb.IsEnabled}");

        if (args.Contains("--diag-l2"))
        {
            string l2Path = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
            Console.WriteLine("L2 before=" + Microsoft.Win32.Registry.GetValue("HKEY_LOCAL_MACHINE\\" + l2Path, "SecondLevelDataCache", null));
            KitLugia.Core.SystemTweaks.RevertRegistryValue("HKEY_LOCAL_MACHINE\\" + l2Path, "SecondLevelDataCache");
            Console.WriteLine("L2 after=" + Microsoft.Win32.Registry.GetValue("HKEY_LOCAL_MACHINE\\" + l2Path, "SecondLevelDataCache", null));
        }

        int iWait = Array.IndexOf(args, "--wait");
        if (iWait >= 0 && iWait + 1 < args.Length && int.TryParse(args[iWait + 1], out int waitMs))
            _waitMs = waitMs;

        int iTest = Array.IndexOf(args, "--test");
        if (iTest >= 0 && iTest + 1 < args.Length)
        {
            foreach (var name in args[iTest + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cb = boxes.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cb == null) { Console.WriteLine($"TEST {name}: NOT FOUND"); continue; }
                TestToggle(cb, name);
            }
        }

        // Restore any test toggle that stayed changed.
        foreach (var cb in boxes.Where(c => c.Tag as string == "__probe_changed"))
        {
            Console.WriteLine($"RESTORE PENDING {cb.Name} = {cb.IsChecked}");
        }

        window.Close();
        return 0;
    }

    private static void TestToggle(CheckBox cb, string name)
    {
        bool original = cb.IsChecked == true;
        bool desired = !original;
        cb.IsChecked = desired;
        cb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var sw = Stopwatch.StartNew();
        Pump(500);
        while (sw.ElapsedMilliseconds < 15000 && cb.IsEnabled == false)
            Pump(100);
        Pump(_waitMs);
        bool actual = cb.IsChecked == true;
        Console.WriteLine($"TEST {name}: original={original} desired={desired} actual={actual} elapsed={sw.ElapsedMilliseconds}ms -> {(actual == desired ? "STAYED" : "REVERTED")}");
        if (actual != original)
        {
            // Toggle back to the original state.
            cb.IsChecked = original;
            cb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var sw2 = Stopwatch.StartNew();
            Pump(500);
            while (sw2.ElapsedMilliseconds < 15000 && cb.IsEnabled == false)
                Pump(100);
            Pump(_waitMs);
            Console.WriteLine($"  RESTORE {name}: original={original} now={cb.IsChecked} after {sw2.ElapsedMilliseconds}ms -> {(cb.IsChecked == original ? "OK" : "STILL_CHANGED")}");
        }
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<CheckBox> FindCheckBoxes(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is CheckBox cb) yield return cb;
            foreach (var nested in FindCheckBoxes(child)) yield return nested;
        }
    }
}
