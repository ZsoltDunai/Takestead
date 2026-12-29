using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SteadyRec.Capture;

namespace SteadyRec.App;

/// <summary>Time, pause, stop and switch while recording. Never takes the keyboard, and is not in the video.</summary>
public partial class ControlBar : Window
{
    private readonly MainModel _model;
    private readonly Action _stop;

    public ControlBar(MainModel model, Action stop, ScreenInfo screen)
    {
        _model = model;
        _stop = stop;
        DataContext = model;
        InitializeComponent();
        Background = SystemColors.WindowBrush;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        Overlay.Prepare(this, clicksPass: false);
        Loaded += (_, _) => Overlay.Place(this, screen, (width, height) => ((screen.Width - width) / 2, screen.Height / 60));
        Show();
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void OnPause(object sender, RoutedEventArgs e) => _model.TogglePause();
    private void OnStop(object sender, RoutedEventArgs e) => _stop();

    // Inside this window instead of a menu, because a menu would be in the video.
    private void OnSwitch(object sender, RoutedEventArgs e)
    {
        bool open = Choices.Visibility != Visibility.Visible;
        if (open) Choices.ItemsSource = _model.Sources();
        Choices.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnChosen(object sender, SelectionChangedEventArgs e)
    {
        if (Choices.SelectedItem is not Source source) return;
        Choices.Visibility = Visibility.Collapsed;
        Choices.SelectedItem = null;
        await _model.SwitchTo(source);
    }
}

/// <summary>The seconds before a recording begins, in the middle of what will be recorded. A click cancels.</summary>
internal sealed class CountdownWindow : Window
{
    private readonly TextBlock _number = new() { FontSize = 84, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };

    public CountdownWindow(ScreenInfo screen, Action cancel)
    {
        Title = "SteadyRec: countdown";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = ShowActivated = false;
        Topmost = true;
        (Width, Height) = (190, 170);
        Background = new SolidColorBrush(Color.FromRgb(32, 32, 32));
        Cursor = Cursors.Hand;
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(_number);
        panel.Children.Add(new TextBlock { Text = "Click to cancel", Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center });
        Content = panel;
        MouseLeftButtonUp += (_, _) => cancel();
        Overlay.Prepare(this, clicksPass: false);
        Loaded += (_, _) => Overlay.Place(this, screen, (width, height) => ((screen.Width - width) / 2, (screen.Height - height) / 2));
    }

    public void Show(int seconds) { _number.Text = seconds.ToString(); if (!IsVisible) Show(); }
}

/// <summary>What windows on top of a recording have in common.</summary>
internal static partial class Overlay
{
    public static bool InRecordings;

    /// <summary>Not in Alt+Tab, never active, and left out of every recording.</summary>
    public static void Prepare(Window window, bool clicksPass, bool hide = true, bool tool = true)
    {
        nint handle = new WindowInteropHelper(window).EnsureHandle();
        SetWindowLongPtrW(handle, -20, GetWindowLongPtrW(handle, -20) | 0x08000000 | (tool ? 0x80 : 0) | (clicksPass ? 0x20 : 0));
        if (hide && !InRecordings) SetWindowDisplayAffinity(handle, 0x11);
    }

    /// <summary>In real pixels, because screens can have different scaling. Twice: the first move can change the size.</summary>
    public static void Place(Window window, ScreenInfo screen, Func<int, int, (int X, int Y)> where)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        for (int i = 0; i < 2; i++)
        {
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            var (x, y) = where((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale));
            SetWindowPos(handle, -1, screen.X + x, screen.Y + y, 0, 0, 0x0011); // keep the size, do not activate
        }
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowDisplayAffinity(nint window, uint affinity);
    [LibraryImport("user32.dll")] private static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32.dll")] private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
}
