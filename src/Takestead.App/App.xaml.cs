using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Takestead.Core;

namespace Takestead.App;

public partial class App : Application
{
    private EventWaitHandle? _show;
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, x) =>
        {
            MessageBox.Show(x.Exception.Message, "Takestead", MessageBoxButton.OK, MessageBoxImage.Error);
            x.Handled = true;
        };
        base.OnStartup(e);
        Overlay.Behind = e.Args.Contains("--behind");
        Overlay.InRecordings = e.Args.Contains("--overlays-in-recordings"); // to look at them in tests
        SessionEnding += (_, _) => { _main?.FinishAtOnce(); EditorWindow.CloseAll(); };
        // The program ends with its last window; an editor stays open when the recorder is closed.
        EditorWindow.AllClosed += () => { if (_main is null) Shutdown(); };

        // "--edit FILE" opens only the editor.
        int file = Array.IndexOf(e.Args, "--edit");
        if (file >= 0 && file + 1 < e.Args.Length) { EditorWindow.Open(e.Args[file + 1]); return; }

        // "--settings FILE" keeps tests away from the user's own settings.
        int i = Array.IndexOf(e.Args, "--settings");
        string settings = Path.GetFullPath(i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : SettingsFile.DefaultPath);

        // Only one at a time: it may be running next to the clock, and the shortcuts can belong to only one.
        string name = "Takestead-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ToUpperInvariant())))[..16];
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
        if (!first)
        {
            AllowSetForegroundWindow(-1);
            _show.Set();
            Shutdown();
            return;
        }

        var own = new SettingsFile(settings);
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(() => ShowMain(own)), null, Timeout.Infinite, executeOnlyOnce: false);
        ShowMain(own);
    }

    private void ShowMain(SettingsFile settings)
    {
        if (_main is not null) { _main.BringBack(); return; }
        MainWindow = _main = new MainWindow(settings);
        _main.Closed += (_, _) => { _main = null; if (!EditorWindow.AnyOpen) Shutdown(); };
        if (Overlay.Behind) _main.ShowActivated = false;
        _main.Show();
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AllowSetForegroundWindow(int process);
}
