using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using SteadyRec.Core;

namespace SteadyRec.App;

public partial class App : Application
{
    private EventWaitHandle? _show;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, x) =>
        {
            MessageBox.Show(x.Exception.Message, "SteadyRec", MessageBoxButton.OK, MessageBoxImage.Error);
            x.Handled = true;
        };
        base.OnStartup(e);

        // "--settings FILE" keeps tests away from the user's own settings.
        int i = Array.IndexOf(e.Args, "--settings");
        string settings = Path.GetFullPath(i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : SettingsFile.DefaultPath);

        // Only one at a time: it may be running next to the clock, and the shortcuts can belong to only one.
        string name = "SteadyRec-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ToUpperInvariant())))[..16];
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
        if (!first)
        {
            AllowSetForegroundWindow(-1);
            _show.Set();
            Shutdown();
            return;
        }

        var window = new MainWindow(new SettingsFile(settings));
        MainWindow = window;
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(window.BringBack), null, Timeout.Infinite, executeOnlyOnce: false);
        SessionEnding += (_, _) => window.FinishAtOnce();
        if (e.Args.Contains("--behind")) // so that tests do not get in the way of whoever uses the PC
        {
            window.ShowActivated = false;
            window.SourceInitialized += (_, _) => window.StayBehind();
        }
        Overlay.InRecordings = e.Args.Contains("--overlays-in-recordings"); // to look at them in tests
        window.Show();
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AllowSetForegroundWindow(int process);
}
