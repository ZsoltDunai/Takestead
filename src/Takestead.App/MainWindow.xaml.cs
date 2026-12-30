using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Takestead.Capture;
using Takestead.Core;

namespace Takestead.App;

public partial class MainWindow : Window
{
    private readonly MainModel _model;
    private readonly DispatcherTimer _levels = new() { Interval = TimeSpan.FromMilliseconds(66) };
    private readonly TrayIcon _tray;
    private bool _closing, _picking, _exiting;
    private AreaFrame? _frame;
    private ControlBar? _bar;
    private CountdownWindow? _countdown;
    private bool _wasOpen;
    private GlobalKeys? _keys;

    public MainWindow(SettingsFile settings)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height; // on small screens the middle part scrolls
        _model = new MainModel(settings);
        DataContext = _model;
        _tray = new TrayIcon(BringBack, ToggleRecording, _model.TogglePause, OpenFolder, Exit, _model.Sources, source => _ = _model.SwitchTo(source));
        About.Text = $"Takestead {typeof(MainWindow).Assembly.GetName().Version?.ToString(2)}. Free and open source (MIT licence). No account, no watermark, no time limit, and nothing is sent over the internet.";

        _levels.Tick += (_, _) =>
        {
            // Asked directly: WPF's own IsActive also stays true behind the lock screen.
            bool visible = IsVisible && WindowState != WindowState.Minimized;
            _model.Active = visible && GetForegroundWindow() == new WindowInteropHelper(this).Handle;
            if (!visible) _model.PreviewOn = false; // the camera is never on behind the user's back
            if (visible || !_model.IsIdle) _model.Tick();
            _tray.Show(!_model.IsRecording ? TrayState.Ready : _model.IsPaused ? TrayState.Paused : TrayState.Recording,
                _model.Time, _model.CanPress && !_picking, _model.RecordShortcut, _model.PauseShortcut);
        };
        // No timer for the pictures: taking one can make the whole desktop pause for a moment.
        Loaded += async (_, _) => { _levels.Start(); await _model.RefreshPictures(); await _model.Repair(); };
        Activated += async (_, _) => // something may have been plugged in or opened meanwhile
        {
            if (!_model.IsIdle || !IsLoaded || _picking) return;
            _model.Reload();
            await _model.RefreshPictures();
        };
        _model.PropertyChanged += OnModelChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
    }

    /// <summary>On Windows 10 the title bar does not follow the dark theme by itself.</summary>
    internal static void DarkTitle(Window window)
    {
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        int dark = Registry.GetValue(key, "AppsUseLightTheme", 1) is 0 ? 1 : 0;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Overlay.KeepBehind(this);
        DarkTitle(this);

        _keys = new GlobalKeys(new WindowInteropHelper(this).Handle);
        _keys.Pressed += id =>
        {
            if (id == (int)ShortcutUse.Record) ToggleRecording();
            else _model.TogglePause();
        };
        UseShortcuts();
        Deactivated += (_, _) => StopChoosing();
    }

    private void UseShortcuts()
    {
        var taken = new List<string>();
        foreach (var use in Enum.GetValues<ShortcutUse>())
            if (_model.ShortcutFor(use) is var shortcut && !_keys!.Set((int)use, shortcut)) taken.Add(shortcut!.ToString());
        _model.ShortcutNote = taken.Count == 0 ? "" : $"{string.Join(" and ", taken)} is already used by another program. Click to choose other keys.";
    }

    private void OnChooseShortcut(object sender, RoutedEventArgs e)
    {
        // Released first: otherwise pressing the present combination would start a recording.
        foreach (var use in Enum.GetValues<ShortcutUse>()) _keys!.Set((int)use, null);
        _model.ShortcutNote = "";
        _model.Choosing = Enum.Parse<ShortcutUse>((string)((Button)sender).Tag);
    }

    private void StopChoosing()
    {
        if (_model.Choosing is null) return;
        _model.Choosing = null;
        UseShortcuts();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_model.Choosing is not { } use) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key; // F10 and everything with Alt
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        if (key == Key.Escape) { StopChoosing(); return; }

        Shortcut? chosen = null;
        if (key != Key.Back)
        {
            chosen = new Shortcut((KeyModifiers)(int)Keyboard.Modifiers, KeyInterop.VirtualKeyFromKey(key)); // the same values in both
            string? problem = chosen.Problem;
            foreach (var other in Enum.GetValues<ShortcutUse>())
                if (other != use && _model.ShortcutFor(other) == chosen) problem = "The other shortcut already uses these keys.";
            if (problem is not null) { _model.ShortcutNote = problem; return; } // still waiting for better ones
        }
        _model.SetShortcut(use, chosen);
        StopChoosing();
    }

    private async void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainModel.Kind) && _model.IsIdle && !_picking) await _model.RefreshPictures();
        if (e.PropertyName == nameof(MainModel.IsPaused)) _frame?.ShowPaused(_model.IsPaused);
        if (e.PropertyName == nameof(MainModel.SecondsLeft)) ShowCountdown(_model.SecondsLeft);
        if (e.PropertyName == nameof(MainModel.RecordedTarget)) ShowFrame();
        if (e.PropertyName != nameof(MainModel.IsRecording)) return;
        // Also reached when a recording ends by itself.
        bool ended = _wasRecording && _model.IsIdle, began = !_wasRecording && _model.IsRecording;
        _wasRecording = _model.IsRecording;
        if (began && _model.ControlBar && ScreenOf(_model.Target) is { } screen)
        {
            _bar = new ControlBar(_model, ToggleRecording, screen);
            if (_wasOpen = IsVisible && WindowState != WindowState.Minimized)
            {
                if (IsInFront) WindowState = WindowState.Minimized; // gives the keyboard back to the program that is recorded
                else ShowWindow(new WindowInteropHelper(this).Handle, 7); // leaves the keyboard where it is
            }
        }
        if (!ended) return;
        _bar?.Close();
        _bar = null;
        HideFromRecording(false);
        if (_closing || _exiting) return;
        if (_wasOpen && WindowState == WindowState.Minimized) ShowWindow(new WindowInteropHelper(this).Handle, 4); // back, without taking the keyboard
        else if (!IsInFront) SayStatus();
        _wasOpen = false;
    }

    private void ShowFrame()
    {
        _frame?.Close();
        _frame = _model.RecordedTarget is AreaTarget t ? new AreaFrame(t.Screen, t.Area) : null;
        _frame?.ShowPaused(_model.IsPaused);
    }

    private ScreenInfo? ScreenOf(CaptureTarget? target) => target switch
    {
        ScreenTarget t => t.Screen,
        AreaTarget t => t.Screen,
        WindowTarget t => _model.Screens.FirstOrDefault(s => s.Info.Handle == AppWindows.ScreenOf(t.Window.Handle))?.Info,
        _ => null,
    } ?? _model.Screens.FirstOrDefault()?.Info;

    private void ShowCountdown(int seconds)
    {
        if (seconds == 0) { _countdown?.Close(); _countdown = null; }
        else if (ScreenOf(_model.Target) is { } screen) (_countdown ??= new CountdownWindow(screen, _model.CancelCountdown)).Show(seconds);
    }

    private void OnUseFolder(object sender, RoutedEventArgs e) => _model.UseFolder();

    private void OnNumberKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ((TextBox)sender).GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private bool _wasRecording;
    private bool IsInFront => IsVisible && GetForegroundWindow() == new WindowInteropHelper(this).Handle;

    // Only when nothing is being recorded: the message would be in the video.
    private void SayStatus() { if (_model.Status.Length > 0) _tray.Say(_model.Status, _model.LastFile is null ? BringBack : ShowFile); }

    /// <summary>Shows the window again, wherever it was.</summary>
    public void BringBack()
    {
        if (_picking || _closing) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Exit() { if (_picking) return; _exiting = true; Close(); }

    /// <summary>Windows is shutting down and does not wait long.</summary>
    public void FinishAtOnce() { _exiting = _closing = true; _model.StopAtOnce(); }

    private async void OnChooseArea(object sender, RoutedEventArgs e)
    {
        _picking = true;
        Hide(); // it would cover what is to be chosen
        try
        {
            if (await AreaPicker.Pick(_model.Screens, _model.Area) is { } area) _model.Area = area;
        }
        finally { _picking = false; Show(); if (!Overlay.Behind) Activate(); }
        await _model.RefreshPictures();
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(async () => { _model.Reload(); await _model.RefreshPictures(); });

    private void OnRecord(object sender, RoutedEventArgs e) => ToggleRecording();

    private async void ToggleRecording()
    {
        if (_picking || _closing) return;
        if (_model.IsCounting) { _model.CancelCountdown(); return; }
        if (_model.IsRecording) { await _model.Stop(); return; }
        if (!_model.IsIdle) return;
        HideFromRecording(true);
        await _model.Start();
        if (_model.IsRecording) return;
        HideFromRecording(false);
        if (_model.IsIdle && !IsInFront) SayStatus(); // with a shortcut, nobody would see why nothing happens
    }

    private void OnPause(object sender, RoutedEventArgs e) => _model.TogglePause();

    private void OnIdentify(object sender, RoutedEventArgs e)
    {
        foreach (var tile in _model.Screens)
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
                Background = new SolidColorBrush(Color.FromRgb(20, 20, 20)),
                Content = new Viewbox { Margin = new Thickness(30), Child = new TextBlock { Text = tile.Number.ToString(), Foreground = Brushes.White, FontWeight = FontWeights.SemiBold } },
            };
            // Placed in real pixels: the screens can have different scaling.
            int size = tile.Info.Height / 4;
            var handle = new WindowInteropHelper(window).EnsureHandle();
            SetWindowPos(handle, -1, tile.Info.X + (tile.Info.Width - size) / 2, tile.Info.Y + (tile.Info.Height - size) / 2, size, size, 0x0010);
            window.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => { timer.Stop(); window.Close(); };
            timer.Start();
        }
    }

    private void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Save recordings to", InitialDirectory = Directory.Exists(_model.Folder) ? _model.Folder : "" };
        if (dialog.ShowDialog(this) == true) _model.Folder = dialog.FolderName;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => OpenFolder();

    private void OpenFolder()
    {
        Directory.CreateDirectory(_model.Folder);
        Process.Start(new ProcessStartInfo(_model.Folder) { UseShellExecute = true })?.Dispose();
    }

    private void OnShowFile(object sender, RoutedEventArgs e) => ShowFile();

    private void OnEdit(object sender, RoutedEventArgs e) { if (_model.LastFile is { } file) EditorWindow.Open(file); }

    private void OnEditOther(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Edit a recording", Filter = EditorWindow.FileFilter, InitialDirectory = Directory.Exists(_model.Folder) ? _model.Folder : "" };
        if (dialog.ShowDialog(this) == true) EditorWindow.Open(dialog.FileName);
    }

    private void ShowFile()
    {
        if (_model.LastFile is { } file) Process.Start("explorer.exe", $"/select,\"{file}\"").Dispose();
    }

    private bool _told;

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        if (_model.KeepInTray && !_exiting)
        {
            e.Cancel = true; // a recording simply goes on
            Hide();
            if (!_told && _model.IsIdle) { _told = true; _tray.Say("Takestead is still running here. Right-click the icon to exit.", BringBack); }
            return;
        }
        if (_model.IsIdle) return;
        // Finish the file first: an MP4 that is not completed cannot be played.
        e.Cancel = true;
        _model.CancelCountdown();
        while (_model.IsCounting || !_model.IsIdle && !_model.CanPress) await Task.Delay(50);
        if (_model.IsRecording) await _model.Stop();
        _closing = true;
        _ = Dispatcher.BeginInvoke(Close);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _levels.Stop();
        _keys?.Dispose();
        _tray.Dispose();
        _model.Dispose();
        base.OnClosed(e);
    }

    /// <summary>Keeps this window visible to the user but out of the video.</summary>
    private void HideFromRecording(bool hide) => SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, hide ? 0x11u : 0u);

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint window, int command);
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint window, uint affinity);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
