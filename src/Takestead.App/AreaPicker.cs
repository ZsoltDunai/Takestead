using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Takestead.Capture;
using Takestead.Core;

namespace Takestead.App;

/// <summary>Dims all screens and lets the user draw a rectangle on one of them.</summary>
public static class AreaPicker
{
    /// <summary>Null when cancelled.</summary>
    public static async Task<ChosenArea?> Pick(IReadOnlyList<ScreenTile> screens, ChosenArea? current)
    {
        var done = new TaskCompletionSource<ChosenArea?>();
        var windows = new List<AreaWindow>();
        foreach (var tile in screens)
        {
            var start = current?.Screen == tile.Info.DeviceName ? new PixelArea(current.X, current.Y, current.Width, current.Height) : (PixelArea?)null;
            var window = new AreaWindow(tile.Info, start);
            window.Finished += area => done.TrySetResult(area is { } a ? new(tile.Info.DeviceName, a.X, a.Y, a.Width, a.Height) : null);
            window.Started += () => { foreach (var other in windows) if (other != window) other.Clear(); };
            windows.Add(window);
        }
        foreach (var window in windows) window.Open();
        if (!Overlay.Behind) (windows.FirstOrDefault(w => w.HasArea) ?? windows.FirstOrDefault(w => w.Screen.IsPrimary) ?? windows[0]).Activate();
        try { return await done.Task; }
        finally { foreach (var window in windows) window.Close(); }
    }
}

internal sealed partial class AreaWindow : Window
{
    private const double Reach = 8;
    private readonly AreaEditor _editor;
    private readonly Drawing _drawing;
    private readonly Border _buttons;
    private readonly Button _use;

    public ScreenInfo Screen { get; }
    public bool HasArea => _editor.Area is not null;
    public event Action<PixelArea?>? Finished;
    public event Action? Started;

    public AreaWindow(ScreenInfo screen, PixelArea? start)
    {
        Screen = screen;
        _editor = new AreaEditor(screen.Width, screen.Height, start);
        Title = "Takestead: choose an area";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;

        _use = new Button { Content = "Use this area", IsDefault = true, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Arrow };
        _use.SetResourceReference(StyleProperty, "AccentButtonStyle");
        _use.Click += (_, _) => Finish();
        var cancel = new Button { Content = "Cancel", IsCancel = true, Cursor = Cursors.Arrow };
        cancel.Click += (_, _) => Finished?.Invoke(null);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_use);
        row.Children.Add(cancel);
        _buttons = new Border { Child = row, Padding = new Thickness(8), CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)) };
        var canvas = new Canvas();
        _drawing = new Drawing(this);
        AutomationProperties.SetAutomationId(_drawing, "Drawing");
        var grid = new Grid();
        grid.Children.Add(_drawing);
        canvas.Children.Add(_buttons);
        grid.Children.Add(canvas);
        Content = grid;
        SizeChanged += (_, _) => Update();
        Loaded += (_, _) => Update();
    }

    public void Open()
    {
        // Real pixels, and twice: entering a screen with another scaling makes Windows change the size once more.
        nint handle = new WindowInteropHelper(this).EnsureHandle();
        Overlay.KeepBehind(this);
        SetWindowPos(handle, -1, Screen.X, Screen.Y, Screen.Width, Screen.Height, 0x0010);
        Show();
        SetWindowPos(handle, -1, Screen.X, Screen.Y, Screen.Width, Screen.Height, 0x0010);
    }

    public void Clear() { _editor.Clear(); Update(); }

    private double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    private (int X, int Y) Pixel(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        return ((int)Math.Round(p.X * Scale), (int)Math.Round(p.Y * Scale));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var (x, y) = Pixel(e);
        if (e.ClickCount == 2 && _editor.At(x, y, (int)(Reach * Scale)) == Grip.Inside) { Finish(); return; }
        Started?.Invoke();
        _editor.Press(x, y, (int)(Reach * Scale));
        CaptureMouse();
        Update();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var (x, y) = Pixel(e);
        if (IsMouseCaptured) { _editor.Drag(x, y); Update(); return; }
        Cursor = _editor.At(x, y, (int)(Reach * Scale)) switch
        {
            Grip.Inside => Cursors.SizeAll,
            Grip.Left or Grip.Right => Cursors.SizeWE,
            Grip.Top or Grip.Bottom => Cursors.SizeNS,
            Grip.Left | Grip.Top or Grip.Right | Grip.Bottom => Cursors.SizeNWSE,
            Grip.Right | Grip.Top or Grip.Left | Grip.Bottom => Cursors.SizeNESW,
            _ => Cursors.Cross,
        };
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnLostMouseCapture(MouseEventArgs e) { _editor.Release(); Update(); }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) => Finished?.Invoke(null);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 20 : 2;
        (int X, int Y) by = e.Key switch { Key.Left => (-step, 0), Key.Right => (step, 0), Key.Up => (0, -step), Key.Down => (0, step), _ => (0, 0) };
        if (by != (0, 0)) { _editor.Nudge(by.X, by.Y); Update(); }
        else if (e.Key == Key.Enter) Finish();
        else if (e.Key == Key.Escape) Finished?.Invoke(null);
        else return;
        e.Handled = true;
    }

    private void Finish() { if (_editor.Area is { } area && !IsMouseCaptured) Finished?.Invoke(area.FitTo(Screen.Width, Screen.Height)); }

    private void Update()
    {
        _drawing.InvalidateVisual();
        _buttons.Visibility = _editor.Area is null || IsMouseCaptured ? Visibility.Collapsed : Visibility.Visible;
        if (_editor.Area is not { } area) return;
        // Below the area, or inside it when there is no room.
        _buttons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = _buttons.DesiredSize.Width, height = _buttons.DesiredSize.Height;
        double top = area.Bottom / Scale + 12;
        if (top + height > ActualHeight) top = area.Bottom / Scale - height - 12;
        Canvas.SetLeft(_buttons, Math.Clamp(area.Right / Scale - width, 0, Math.Max(0, ActualWidth - width)));
        Canvas.SetTop(_buttons, Math.Max(0, top));
    }

    private sealed class Drawing(AreaWindow owner) : FrameworkElement
    {
        private static readonly Brush Dim = Frozen(Color.FromArgb(120, 0, 0, 0)), AlmostClear = Frozen(Color.FromArgb(1, 0, 0, 0)); // fully clear would let clicks through
        private static readonly Brush Label = Frozen(Color.FromArgb(230, 32, 32, 32)), Accent = Frozen(Color.FromRgb(0x76, 0xB9, 0xED));

        private static SolidColorBrush Frozen(Color colour) { var brush = new SolidColorBrush(colour); brush.Freeze(); return brush; }

        protected override void OnRender(DrawingContext d)
        {
            double s = owner.Scale, w = ActualWidth, h = ActualHeight;
            if (owner._editor.Area is not { } a)
            {
                d.DrawRectangle(Dim, null, new Rect(0, 0, w, h));
                Text(d, "Drag to choose the area to record.  Esc cancels.", 20, w / 2, h / 2);
                return;
            }
            double left = a.X / s, top = a.Y / s, right = a.Right / s, bottom = a.Bottom / s;
            d.DrawRectangle(Dim, null, new Rect(0, 0, w, top));
            d.DrawRectangle(Dim, null, new Rect(0, bottom, w, Math.Max(0, h - bottom)));
            d.DrawRectangle(Dim, null, new Rect(0, top, left, bottom - top));
            d.DrawRectangle(Dim, null, new Rect(right, top, Math.Max(0, w - right), bottom - top));
            d.DrawRectangle(AlmostClear, new Pen(Accent, 2), new Rect(left, top, right - left, bottom - top));
            foreach (double x in new[] { left, (left + right) / 2, right })
                foreach (double y in new[] { top, (top + bottom) / 2, bottom })
                    if (x != (left + right) / 2 || y != (top + bottom) / 2) d.DrawEllipse(Accent, null, new Point(x, y), 5, 5);
            var fit = a.FitTo(owner.Screen.Width, owner.Screen.Height);
            Text(d, $"{fit.Width} × {fit.Height}", 14, (left + right) / 2, top > 44 ? top - 24 : top + 28);
        }

        private void Text(DrawingContext d, string text, double size, double x, double y)
        {
            var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), size, Brushes.White, owner.Scale);
            d.DrawRoundedRectangle(Label, null, new Rect(x - formatted.Width / 2 - 12, y - formatted.Height / 2 - 6, formatted.Width + 24, formatted.Height + 12), 6, 6);
            d.DrawText(formatted, new Point(x - formatted.Width / 2, y - formatted.Height / 2));
        }
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}

/// <summary>A thin frame just outside the recorded area, so it never appears in the video: red, or amber while paused. Clicks go through.</summary>
internal sealed partial class AreaFrame : Window
{
    private const int Thickness = 3;

    public void ShowPaused(bool paused) => Background = new SolidColorBrush(paused ? Color.FromRgb(0xFF, 0xB9, 0x00) : Color.FromRgb(0xE8, 0x11, 0x23));

    public AreaFrame(ScreenInfo screen, PixelArea area)
    {
        Title = "Takestead: recorded area";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = ShowActivated = IsHitTestVisible = false;
        Topmost = true;
        ShowPaused(false);
        nint handle = new WindowInteropHelper(this).EnsureHandle();
        SetWindowLongPtrW(handle, -20, GetWindowLongPtrW(handle, -20) | 0x08000000 | 0x80 | 0x20); // never active, not in Alt+Tab, clicks pass
        int width = area.Width + 2 * Thickness, height = area.Height + 2 * Thickness;
        void Place() => SetWindowPos(handle, -1, screen.X + area.X - Thickness, screen.Y + area.Y - Thickness, width, height, 0x0010);
        Place();
        nint outer = CreateRectRgn(0, 0, width, height), inner = CreateRectRgn(Thickness, Thickness, width - Thickness, height - Thickness);
        _ = CombineRgn(outer, outer, inner, 4); // outer without inner
        DeleteObject(inner);
        _ = SetWindowRgn(handle, outer, true); // Windows owns the region from here
        Show();
        Place();
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll")] private static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32.dll")] private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32.dll")] private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [LibraryImport("gdi32.dll")] private static partial nint CreateRectRgn(int left, int top, int right, int bottom);
    [LibraryImport("gdi32.dll")] private static partial int CombineRgn(nint target, nint a, nint b, int mode);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint item);
}
