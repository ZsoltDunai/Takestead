using System.Runtime.InteropServices;
using System.Windows.Interop;
using Takestead.Core;

namespace Takestead.App;

/// <summary>Shortcuts that work while another program is in front. Needs a window, which may be hidden.</summary>
internal sealed partial class GlobalKeys : IDisposable
{
    private readonly HwndSource _window;
    private readonly HashSet<int> _registered = [];

    public event Action<int>? Pressed;

    public GlobalKeys(nint window)
    {
        _window = HwndSource.FromHwnd(window)!;
        _window.AddHook(OnMessage);
    }

    /// <summary>False when Windows or another program already uses the combination.</summary>
    public bool Set(int id, Shortcut? shortcut)
    {
        if (_registered.Remove(id)) UnregisterHotKey(_window.Handle, id);
        if (shortcut is null) return true;
        const uint noRepeat = 0x4000;
        if (!RegisterHotKey(_window.Handle, id, (uint)shortcut.Modifiers | noRepeat, (uint)shortcut.Key)) return false;
        _registered.Add(id);
        return true;
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0312 || !_registered.Contains((int)wParam)) return 0; // WM_HOTKEY
        handled = true;
        Pressed?.Invoke((int)wParam);
        return 0;
    }

    public void Dispose()
    {
        foreach (int id in _registered) UnregisterHotKey(_window.Handle, id);
        _registered.Clear();
        _window.RemoveHook(OnMessage);
    }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnregisterHotKey(nint window, int id);
}
