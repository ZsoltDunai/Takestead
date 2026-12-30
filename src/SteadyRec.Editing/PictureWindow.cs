using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SteadyRec.Editing;

/// <summary>
/// The place in a WPF window where a <see cref="Player"/> shows its pictures. It lets the mouse through to whatever lies
/// under it. Nothing of WPF can be drawn over it, so the player draws <see cref="Handles"/> itself.
/// </summary>
public sealed partial class PictureWindow : HwndHost
{
    public nint Window { get; private set; }
    public event Action? Ready;
    /// <summary>In real pixels.</summary>
    public event Action<int, int>? Resized;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        Window = CreateWindowExW(0, "static", "", 0x40000000 | 0x10000000 | 0x04000000, 0, 0, 2, 2, parent.Handle, 0, 0, 0); // child, visible, does not paint over its neighbours
        if (Window == 0) throw new System.ComponentModel.Win32Exception();
        Dispatcher.BeginInvoke(() => Ready?.Invoke());
        return new HandleRef(this, Window);
    }

    protected override nint WndProc(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0084: handled = true; return -1;                              // WM_NCHITTEST: the mouse goes to the window under it
            case 0x0014: handled = true; return 1;                               // WM_ERASEBKGND
            case 0x000F: handled = true; ValidateRect(window, 0); return 0;      // WM_PAINT: only the player paints
            case 0x0005: Resized?.Invoke((int)(lParam & 0xFFFF), (int)(lParam >> 16 & 0xFFFF)); break;
        }
        return base.WndProc(window, message, wParam, lParam, ref handled);
    }

    protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint more, string kind, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint program, nint data);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ValidateRect(nint window, nint area);
}
